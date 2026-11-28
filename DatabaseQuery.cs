using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace OttoZampe;

public sealed record SummaryOptions(
    string? AccountFilter = null,
    int Top = 30,
    int MinCount = 1,
    bool UnsubOnly = false,
    string Sort = "count",
    bool IncludeConversations = false,
    string? VerdictFilter = null);

public sealed record SenderAggregateRow(
    [property: JsonPropertyName("sender")] string Sender,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("has_list_unsubscribe")] bool HasListUnsubscribe,
    [property: JsonPropertyName("accounts")] IReadOnlyList<string> Accounts,
    [property: JsonPropertyName("first_date")] string? FirstDate,
    [property: JsonPropertyName("last_date")] string? LastDate,
    [property: JsonPropertyName("labels")] IReadOnlyList<string> TopLabels,
    [property: JsonPropertyName("verdict")] string? Verdict,
    [property: JsonPropertyName("note")] string? Note,
    [property: JsonPropertyName("sample_subjects")] IReadOnlyList<string> SampleSubjects);

public sealed record AccountTotalRow(
    string Account,
    int TotalMessages,
    int IncludedMessages,
    int SkippedConversations);

public sealed record LabelCountRow(string Label, int Messages);

public sealed record SummaryResult(
    IReadOnlyList<SenderAggregateRow> Senders,
    int TotalMatchingSenders,
    int TotalIncludedMessages,
    int SkippedConversations,
    IReadOnlyList<AccountTotalRow> AccountTotals,
    IReadOnlyList<LabelCountRow> LabelsSeen);

public sealed record QueryResult(
    IReadOnlyList<string> Columns,
    IReadOnlyList<object?[]> Rows,
    bool Truncated,
    int RowCap);

public static class DatabaseQuery
{
    public const int DefaultQueryTimeoutSeconds = 10;
    public const int MaxCellLength = 200;
    public const int SummarySubjectMaxLength = 60;
    public const int SummaryMaxSampleSubjects = 2;
    public const int SummaryMaxTopLabels = 5;

    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly HashSet<string> ForbiddenSqlTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "ATTACH",
        "DETACH",
        "PRAGMA",
        "LOAD_EXTENSION",
        "INSERT",
        "UPDATE",
        "DELETE",
        "DROP",
        "ALTER",
        "CREATE",
        "VACUUM",
        "REINDEX",
        "BEGIN",
        "COMMIT",
        "ROLLBACK",
        "SAVEPOINT",
        "RELEASE"
    };

    public static SqliteConnection OpenReadOnlyConnection(string dbPath)
    {
        if (!File.Exists(dbPath))
            throw new FileNotFoundException($"Database not found: {dbPath}", dbPath);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly
        };

        var connection = new SqliteConnection(builder.ToString());
        try
        {
            connection.Open();
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA query_only = ON;";
            pragma.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public static IReadOnlyList<string> ParseStoredLabels(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('['))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<List<string>>(trimmed);
                if (parsed is not null)
                    return parsed.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
            }
            catch (JsonException)
            {
            }
        }

        return trimmed
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.Length > 0)
            .ToList();
    }

    public static SummaryResult LoadSummary(string dbPath, SummaryOptions options)
    {
        using var connection = OpenReadOnlyConnection(dbPath);

        var verdicts = LoadVerdicts(connection);
        var hasMessagesTable = TableExists(connection, "messages");
        if (!hasMessagesTable)
        {
            return new SummaryResult([], 0, 0, 0, [], []);
        }

        var accountStats = new Dictionary<string, AccountAccumulator>(StringComparer.OrdinalIgnoreCase);
        var labelTotals = new Dictionary<string, int>(StringComparer.Ordinal);
        var senderBuckets = new Dictionary<string, SenderAccumulator>(StringComparer.Ordinal);
        int skippedConversations = 0;
        int totalIncludedMessages = 0;

        using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = DefaultQueryTimeoutSeconds;
        cmd.CommandText = options.AccountFilter is null
            ? """
              SELECT account, sender_address, subject, date, has_list_unsubscribe, is_conversation, labels
              FROM messages
              ORDER BY COALESCE(date, '') DESC, uid DESC;
              """
            : """
              SELECT account, sender_address, subject, date, has_list_unsubscribe, is_conversation, labels
              FROM messages
              WHERE LOWER(account) = LOWER($account)
              ORDER BY COALESCE(date, '') DESC, uid DESC;
              """;
        if (options.AccountFilter is not null)
            cmd.Parameters.AddWithValue("$account", options.AccountFilter.Trim());

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var account = reader.GetString(0);
            var rawSender = reader.GetString(1);
            var sender = string.IsNullOrWhiteSpace(rawSender) ? "(unknown)" : rawSender.Trim().ToLowerInvariant();
            var subject = reader.IsDBNull(2) ? "" : reader.GetString(2);
            var date = reader.IsDBNull(3) ? null : reader.GetString(3);
            var hasUnsub = reader.GetInt64(4) != 0;
            var isConversation = reader.GetInt64(5) != 0;
            var rawLabels = reader.IsDBNull(6) ? null : reader.GetString(6);

            if (!accountStats.TryGetValue(account, out var accStat))
            {
                accStat = new AccountAccumulator(account);
                accountStats[account] = accStat;
            }
            accStat.TotalMessages++;

            var labels = ParseStoredLabels(rawLabels);
            foreach (var label in labels)
            {
                labelTotals.TryGetValue(label, out var count);
                labelTotals[label] = count + 1;
            }

            if (isConversation && !options.IncludeConversations)
            {
                skippedConversations++;
                accStat.SkippedConversations++;
                continue;
            }

            accStat.IncludedMessages++;
            totalIncludedMessages++;

            if (!senderBuckets.TryGetValue(sender, out var bucket))
            {
                bucket = new SenderAccumulator(sender);
                senderBuckets[sender] = bucket;
            }

            bucket.Count++;
            bucket.Accounts.Add(account);
            if (hasUnsub)
                bucket.HasListUnsubscribe = true;

            if (!string.IsNullOrWhiteSpace(date))
            {
                if (bucket.FirstDate is null || string.CompareOrdinal(date, bucket.FirstDate) < 0)
                    bucket.FirstDate = date;
                if (bucket.LastDate is null || string.CompareOrdinal(date, bucket.LastDate) > 0)
                    bucket.LastDate = date;
            }

            foreach (var label in labels)
            {
                bucket.LabelCounts.TryGetValue(label, out var labelCount);
                bucket.LabelCounts[label] = labelCount + 1;
            }

            if (bucket.SampleSubjects.Count < SummaryMaxSampleSubjects)
            {
                var cleanSubject = ConsoleUi.SanitizeForTerminal(subject);
                if (cleanSubject.Length > 0)
                {
                    var truncated = ConsoleUi.Truncate(cleanSubject, SummarySubjectMaxLength);
                    if (bucket.SeenSubjects.Add(truncated))
                        bucket.SampleSubjects.Add(truncated);
                }
            }
        }

        var rows = new List<SenderAggregateRow>(senderBuckets.Count);
        foreach (var bucket in senderBuckets.Values)
        {
            if (bucket.Count < options.MinCount)
                continue;
            if (options.UnsubOnly && !bucket.HasListUnsubscribe)
                continue;

            verdicts.TryGetValue(bucket.Sender, out var verdictRecord);
            var verdict = verdictRecord?.Verdict;

            if (options.VerdictFilter is not null)
            {
                if (string.Equals(options.VerdictFilter, "none", StringComparison.OrdinalIgnoreCase))
                {
                    if (verdict is not null)
                        continue;
                }
                else if (!string.Equals(verdict, options.VerdictFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            var orderedAccounts = bucket.Accounts.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList();
            var topLabels = bucket.LabelCounts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(SummaryMaxTopLabels)
                .Select(kv => kv.Key)
                .ToList();

            rows.Add(new SenderAggregateRow(
                Sender: bucket.Sender,
                Count: bucket.Count,
                HasListUnsubscribe: bucket.HasListUnsubscribe,
                Accounts: orderedAccounts,
                FirstDate: bucket.FirstDate,
                LastDate: bucket.LastDate,
                TopLabels: topLabels,
                Verdict: verdict,
                Note: verdictRecord?.Note,
                SampleSubjects: bucket.SampleSubjects));
        }

        var sorted = string.Equals(options.Sort, "recent", StringComparison.OrdinalIgnoreCase)
            ? rows
                .OrderByDescending(r => r.LastDate ?? "", StringComparer.Ordinal)
                .ThenByDescending(r => r.Count)
                .ThenBy(r => r.Sender, StringComparer.Ordinal)
                .ToList()
            : rows
                .OrderByDescending(r => r.Count)
                .ThenByDescending(r => r.LastDate ?? "", StringComparer.Ordinal)
                .ThenBy(r => r.Sender, StringComparer.Ordinal)
                .ToList();

        var limited = options.Top > 0 ? sorted.Take(options.Top).ToList() : sorted;

        var accountRows = accountStats.Values
            .OrderBy(a => a.Account, StringComparer.OrdinalIgnoreCase)
            .Select(a => new AccountTotalRow(a.Account, a.TotalMessages, a.IncludedMessages, a.SkippedConversations))
            .ToList();

        var labelRows = labelTotals
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new LabelCountRow(kv.Key, kv.Value))
            .ToList();

        return new SummaryResult(
            Senders: limited,
            TotalMatchingSenders: sorted.Count,
            TotalIncludedMessages: totalIncludedMessages,
            SkippedConversations: skippedConversations,
            AccountTotals: accountRows,
            LabelsSeen: labelRows);
    }

    public static string FormatDateRange(string? firstDate, string? lastDate)
    {
        var first = FormatShortDate(firstDate);
        var last = FormatShortDate(lastDate);
        if (first.Length == 0 && last.Length == 0)
            return "-";
        if (first == last)
            return first;
        return $"{first}..{last}";
    }

    public static string FormatShortDate(string? isoDate)
    {
        if (string.IsNullOrWhiteSpace(isoDate))
            return "";
        return isoDate.Length >= 10 ? isoDate[..10] : isoDate;
    }

    public static string SanitizeCompactCell(string? value, int maxLength = 0)
    {
        var clean = ConsoleUi.SanitizeForTerminal(value).Replace('|', '/');
        return maxLength > 0 ? ConsoleUi.Truncate(clean, maxLength) : clean;
    }

    public static string FormatSummaryCompact(SummaryResult summary)
    {
        var sb = new StringBuilder();
        foreach (var row in summary.Senders)
        {
            var sender = SanitizeCompactCell(row.Sender);
            var unsub = row.HasListUnsubscribe ? "yes" : "no";
            var accounts = SanitizeCompactCell(string.Join(",", row.Accounts));
            var dates = FormatDateRange(row.FirstDate, row.LastDate);
            var labels = row.TopLabels.Count > 0
                ? SanitizeCompactCell(string.Join(",", row.TopLabels))
                : "-";
            var verdict = string.IsNullOrWhiteSpace(row.Verdict) ? "-" : SanitizeCompactCell(row.Verdict);
            var subject1 = row.SampleSubjects.Count > 0
                ? SanitizeCompactCell(row.SampleSubjects[0], SummarySubjectMaxLength)
                : "-";

            sb.AppendLine($"{sender} | {row.Count} | {unsub} | {accounts} | {dates} | {labels} | {verdict} | {subject1}");
        }

        if (summary.Senders.Count > 0)
            sb.AppendLine();

        var accountParts = summary.AccountTotals.Count > 0
            ? string.Join(", ", summary.AccountTotals.Select(a => $"{SanitizeCompactCell(a.Account)}={a.IncludedMessages}"))
            : "none";
        sb.AppendLine($"Accounts: {accountParts} (total {summary.TotalIncludedMessages}, showing {summary.Senders.Count} of {summary.TotalMatchingSenders} senders)");
        sb.AppendLine($"Conversations skipped: {summary.SkippedConversations}");

        if (summary.LabelsSeen.Count > 0)
        {
            var labelParts = string.Join(", ", summary.LabelsSeen.Select(l => $"{SanitizeCompactCell(l.Label)}={l.Messages}"));
            sb.AppendLine($"Labels seen: {labelParts}");
        }

        return sb.ToString();
    }

    public static string FormatSummaryJson(SummaryResult summary) =>
        JsonSerializer.Serialize(summary.Senders, PrettyJsonOptions);

    public static string FormatSummaryMarkdown(SummaryResult summary)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# OttoZampe All-Time Summary");
        sb.AppendLine();

        if (summary.AccountTotals.Count > 0)
        {
            sb.AppendLine("## Account Totals");
            sb.AppendLine();
            foreach (var acc in summary.AccountTotals)
            {
                sb.AppendLine($"- {Reporter.EscapeCell(acc.Account)}: {acc.IncludedMessages} message(s) ({acc.TotalMessages} total, {acc.SkippedConversations} conversation(s) skipped)");
            }
            sb.AppendLine();
        }

        sb.AppendLine($"Messages included: {summary.TotalIncludedMessages} across {summary.TotalMatchingSenders} matching sender(s) (showing {summary.Senders.Count}).");
        sb.AppendLine($"Conversations skipped: {summary.SkippedConversations}");
        sb.AppendLine();

        if (summary.Senders.Count == 0)
        {
            sb.AppendLine("No matching senders.");
        }
        else
        {
            sb.AppendLine("| Sender | Count | Unsub | Accounts | Dates | Labels | Verdict | Sample Subjects |");
            sb.AppendLine("| --- | ---: | :---: | --- | --- | --- | :---: | --- |");

            foreach (var row in summary.Senders)
            {
                var unsub = row.HasListUnsubscribe ? "yes" : "no";
                var accounts = string.Join(", ", row.Accounts.Select(Reporter.EscapeCell));
                var dates = Reporter.EscapeCell(FormatDateRange(row.FirstDate, row.LastDate));
                var labels = row.TopLabels.Count > 0
                    ? string.Join(", ", row.TopLabels.Select(Reporter.EscapeCell))
                    : "";
                var verdict = row.Verdict is null ? "" : Reporter.EscapeCell(row.Verdict);
                var subjects = row.SampleSubjects.Count > 0
                    ? string.Join("; ", row.SampleSubjects.Select(Reporter.EscapeCell))
                    : "(no subject)";

                sb.AppendLine($"| {Reporter.EscapeCell(row.Sender)} | {row.Count} | {unsub} | {accounts} | {dates} | {labels} | {verdict} | {subjects} |");
            }
        }

        if (summary.LabelsSeen.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Labels Seen");
            sb.AppendLine();
            sb.AppendLine("| Label | Messages |");
            sb.AppendLine("| --- | ---: |");
            foreach (var label in summary.LabelsSeen)
            {
                sb.AppendLine($"| {Reporter.EscapeCell(label.Label)} | {label.Messages} |");
            }
        }

        return sb.ToString();
    }

    public static string RenderSchema() =>
        """
        OttoZampe SQLite schema (state.db)

        TABLE messages (PRIMARY KEY: account, folder, uidvalidity, uid)
          account              TEXT NOT NULL     Account name from accounts.json
          folder               TEXT NOT NULL     Resolved real IMAP folder name
          uidvalidity          INTEGER NOT NULL  IMAP folder UIDVALIDITY
          uid                  INTEGER NOT NULL  IMAP message UID within the folder
          message_key          TEXT              X-GM-MSGID (Gmail) or Message-Id header, nullable
          sender_address       TEXT NOT NULL     Lowercased sender email address (indexed)
          sender_display       TEXT              Sender display name, nullable
          subject              TEXT NOT NULL     Message subject
          date                 TEXT              ISO-8601 UTC timestamp (yyyy-MM-ddTHH:mm:ssZ), nullable
          has_list_unsubscribe INTEGER NOT NULL  1 if List-Unsubscribe header present, else 0
          list_id              TEXT              List-Id header value, nullable
          is_conversation      INTEGER NOT NULL  1 if reply, own-sent, or Gmail conversation thread, else 0
          labels               TEXT              JSON array of decoded Gmail labels, or NULL for non-Gmail
          INDEXES: idx_messages_sender_address (sender_address), idx_messages_account (account)

        TABLE verdicts (PRIMARY KEY: sender_address)
          sender_address       TEXT PRIMARY KEY  Lowercased sender email address
          verdict              TEXT NOT NULL     One of: keep, junk, unsure
          note                 TEXT              Optional short rationale, nullable
          decided_at           TEXT NOT NULL     ISO-8601 UTC timestamp when recorded
          source               TEXT NOT NULL     Origin of verdict (default 'cli')

        TABLE folder_state (PRIMARY KEY: account, folder)
          account              TEXT NOT NULL     Account name
          folder               TEXT NOT NULL     Resolved real IMAP folder name
          uid_validity         INTEGER NOT NULL  Last seen IMAP UIDVALIDITY
          first_uid            INTEGER NOT NULL  Oldest scanned UID in this folder
          last_uid             INTEGER NOT NULL  Newest scanned UID in this folder
          scanned_count        INTEGER NOT NULL  Approximate scanned message count

        Example queries (--query "..." --format compact):

        1. Top senders (excluding conversations, with current verdict):
           SELECT m.sender_address, COUNT(*) AS cnt, MAX(m.has_list_unsubscribe) AS unsub, COALESCE(v.verdict, '-') AS verdict
           FROM messages m
           LEFT JOIN verdicts v ON v.sender_address = m.sender_address
           WHERE m.is_conversation = 0
           GROUP BY m.sender_address
           ORDER BY cnt DESC
           LIMIT 30

        2. Unsub-only senders not yet triaged:
           SELECT m.sender_address, COUNT(*) AS cnt, MIN(m.date) AS first_dt, MAX(m.date) AS last_dt
           FROM messages m
           LEFT JOIN verdicts v ON v.sender_address = m.sender_address
           WHERE m.is_conversation = 0 AND m.has_list_unsubscribe = 1 AND v.verdict IS NULL
           GROUP BY m.sender_address
           ORDER BY cnt DESC
           LIMIT 50

        3. Per-label message counts (Gmail JSON labels):
           SELECT j.value AS label, COUNT(*) AS cnt
           FROM messages m, json_each(m.labels) j
           WHERE m.labels IS NOT NULL
           GROUP BY j.value
           ORDER BY cnt DESC

        4. Recent messages from one sender:
           SELECT account, folder, date, subject, labels
           FROM messages
           WHERE sender_address = 'newsletter@example.com'
           ORDER BY date DESC
           LIMIT 20

        5. Per-account volume summary:
           SELECT account, COUNT(*) AS total, SUM(CASE WHEN is_conversation = 0 THEN 1 ELSE 0 END) AS non_conv
           FROM messages
           GROUP BY account
           ORDER BY total DESC
        """;

    public static void ValidateReadOnlySql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            throw new ArgumentException("SQL query cannot be empty.");

        var tokens = new List<string>();
        bool seenSemicolon = false;
        int i = 0;

        while (i < sql.Length)
        {
            char c = sql[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Line comment: -- ... \n
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                i += 2;
                while (i < sql.Length && sql[i] != '\n')
                    i++;
                continue;
            }

            // Block comment: /* ... */
            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                    throw new ArgumentException("Unterminated block comment in SQL query.");
                i = end + 2;
                continue;
            }

            if (seenSemicolon)
                throw new ArgumentException("Multiple SQL statements are not allowed.");

            if (c == ';')
            {
                seenSemicolon = true;
                i++;
                continue;
            }

            // Single-quoted string literal: '...' with '' escape
            if (c == '\'')
            {
                i++;
                bool closed = false;
                while (i < sql.Length)
                {
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '\'')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        closed = true;
                        break;
                    }
                    i++;
                }

                if (!closed)
                    throw new ArgumentException("Unterminated string literal in SQL query.");
                tokens.Add("'literal'");
                continue;
            }

            // Quoted identifier: "...", `...`, or [...]
            if (c is '"' or '`' or '[')
            {
                char closeChar = c == '[' ? ']' : c;
                i++;
                var ident = new StringBuilder();
                bool closed = false;
                while (i < sql.Length)
                {
                    if (sql[i] == closeChar)
                    {
                        if (closeChar != ']' && i + 1 < sql.Length && sql[i + 1] == closeChar)
                        {
                            ident.Append(closeChar);
                            i += 2;
                            continue;
                        }
                        i++;
                        closed = true;
                        break;
                    }
                    ident.Append(sql[i++]);
                }

                if (!closed)
                    throw new ArgumentException("Unterminated quoted identifier in SQL query.");

                var identText = ident.ToString();
                if (string.Equals(identText, "load_extension", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Disallowed SQL function or keyword: load_extension.");

                tokens.Add($"\"{identText}\"");
                continue;
            }

            // Bare word / identifier / keyword
            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                i++;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
                    i++;

                var word = sql[start..i];
                if (ForbiddenSqlTokens.Contains(word))
                    throw new ArgumentException($"Disallowed SQL keyword: {word.ToUpperInvariant()}.");

                tokens.Add(word);
                continue;
            }

            // Numbers and punctuation
            i++;
        }

        if (tokens.Count == 0)
            throw new ArgumentException("SQL query cannot be empty.");

        if (!string.Equals(tokens[0], "SELECT", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(tokens[0], "WITH", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only SELECT or WITH queries are allowed.");
        }
    }

    public static QueryResult ExecuteReadOnlyQuery(string dbPath, string sql, int maxRows = CliOptions.DefaultQueryRows)
    {
        if (maxRows <= 0 || maxRows > CliOptions.MaxQueryRows)
            throw new ArgumentOutOfRangeException(nameof(maxRows), $"Row cap must be between 1 and {CliOptions.MaxQueryRows}.");

        ValidateReadOnlySql(sql);

        using var connection = OpenReadOnlyConnection(dbPath);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = DefaultQueryTimeoutSeconds;

        using var reader = cmd.ExecuteReader();
        int fieldCount = reader.FieldCount;
        var columns = new string[fieldCount];
        for (int c = 0; c < fieldCount; c++)
            columns[c] = reader.GetName(c);

        var rows = new List<object?[]>();
        bool truncated = false;

        while (reader.Read())
        {
            if (rows.Count >= maxRows)
            {
                truncated = true;
                break;
            }

            var values = new object?[fieldCount];
            for (int c = 0; c < fieldCount; c++)
            {
                if (reader.IsDBNull(c))
                {
                    values[c] = null;
                }
                else
                {
                    var raw = reader.GetValue(c);
                    values[c] = raw switch
                    {
                        string s => ConsoleUi.Truncate(s, MaxCellLength),
                        byte[] bytes => ConsoleUi.Truncate(Convert.ToHexString(bytes), MaxCellLength),
                        _ => raw
                    };
                }
            }
            rows.Add(values);
        }

        return new QueryResult(columns, rows, truncated, maxRows);
    }

    public static string FormatCellValue(object? value) => value switch
    {
        null => "",
        IFormattable f => ConsoleUi.Truncate(f.ToString(null, CultureInfo.InvariantCulture), MaxCellLength),
        _ => ConsoleUi.Truncate(value.ToString() ?? "", MaxCellLength)
    };

    public static string FormatQueryCompact(QueryResult result)
    {
        var sb = new StringBuilder();
        if (result.Columns.Count > 0)
            sb.AppendLine(string.Join(" | ", result.Columns.Select(c => SanitizeCompactCell(c, MaxCellLength))));

        foreach (var row in result.Rows)
        {
            var cells = row.Select(v => SanitizeCompactCell(FormatCellValue(v), MaxCellLength));
            sb.AppendLine(string.Join(" | ", cells));
        }

        if (result.Truncated)
            sb.AppendLine($"truncated at {result.RowCap} rows");

        return sb.ToString();
    }

    public static string FormatQueryJson(QueryResult result)
    {
        var objects = new List<Dictionary<string, object?>>(result.Rows.Count);
        foreach (var row in result.Rows)
        {
            var obj = new Dictionary<string, object?>(result.Columns.Count, StringComparer.Ordinal);
            for (int c = 0; c < result.Columns.Count; c++)
            {
                var key = result.Columns[c];
                if (obj.ContainsKey(key))
                    key = $"{key}_{c}";
                obj[key] = row[c];
            }
            objects.Add(obj);
        }

        return JsonSerializer.Serialize(objects, PrettyJsonOptions);
    }

    private static bool TableExists(SqliteConnection connection, string tableName)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name;";
        cmd.Parameters.AddWithValue("$name", tableName);
        return cmd.ExecuteScalar() is not null;
    }

    private static Dictionary<string, VerdictRecord> LoadVerdicts(SqliteConnection connection)
    {
        var result = new Dictionary<string, VerdictRecord>(StringComparer.Ordinal);
        if (!TableExists(connection, "verdicts"))
            return result;

        using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = DefaultQueryTimeoutSeconds;
        cmd.CommandText = "SELECT sender_address, verdict, note, decided_at, source FROM verdicts;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var addr = reader.GetString(0).Trim().ToLowerInvariant();
            result[addr] = new VerdictRecord(
                addr,
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4));
        }

        return result;
    }

    private sealed class AccountAccumulator(string account)
    {
        public string Account { get; } = account;
        public int TotalMessages { get; set; }
        public int IncludedMessages { get; set; }
        public int SkippedConversations { get; set; }
    }

    private sealed class SenderAccumulator(string sender)
    {
        public string Sender { get; } = sender;
        public int Count { get; set; }
        public bool HasListUnsubscribe { get; set; }
        public HashSet<string> Accounts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? FirstDate { get; set; }
        public string? LastDate { get; set; }
        public Dictionary<string, int> LabelCounts { get; } = new(StringComparer.Ordinal);
        public List<string> SampleSubjects { get; } = [];
        public HashSet<string> SeenSubjects { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
