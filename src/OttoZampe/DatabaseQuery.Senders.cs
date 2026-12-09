using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace OttoZampe;

public static partial class DatabaseQuery
{
    private static readonly Regex DigitsRegex = new(@"\d+", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    public static IReadOnlyList<string> ParseStoredLabels(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        try
        {
            var parsed = JsonSerializer.Deserialize<List<string>>(raw.Trim());
            return parsed is null
                ? []
                : parsed.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string NormalizeSubjectForDistinct(string? subject)
    {
        var clean = TerminalText.SanitizeForTerminal(subject);
        if (clean.Length == 0)
            return "";
        var collapsedDigits = DigitsRegex.Replace(clean, "#");
        return WhitespaceRegex.Replace(collapsedDigits, " ").Trim().ToLowerInvariant();
    }

    private static int ComputePercent(int part, int total) =>
        total <= 0 ? 0 : (int)Math.Round(100.0 * part / total, MidpointRounding.AwayFromZero);

    private static bool MatchesVerdictFilter(VerdictRecord? verdictRecord, string? filter)
    {
        if (filter is null)
            return true;

        if (string.Equals(filter, "none", StringComparison.OrdinalIgnoreCase))
            return verdictRecord is null;
        if (string.Equals(filter, "human", StringComparison.OrdinalIgnoreCase))
            return verdictRecord is not null && verdictRecord.IsHumanApproved;
        if (string.Equals(filter, "agent", StringComparison.OrdinalIgnoreCase))
            return verdictRecord is not null && !verdictRecord.IsHumanApproved;

        return string.Equals(verdictRecord?.Verdict, filter, StringComparison.OrdinalIgnoreCase);
    }

    private static (List<StoredMessageRow> Rows, HashSet<(string Account, string ThreadId)> ConversationThreads) ReadStoredMessages(
        SqliteConnection connection,
        string? accountFilter)
    {
        var useUniqueView = ObjectExists(connection, "view", "messages_unique");
        if (!useUniqueView && !TableExists(connection, "messages"))
            return ([], new HashSet<(string, string)>(AccountThreadComparer.Instance));

        var sourceName = useUniqueView ? "messages_unique" : "messages";
        var rowsRead = new List<StoredMessageRow>();
        var conversationThreads = new HashSet<(string Account, string ThreadId)>(AccountThreadComparer.Instance);

        using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = DefaultQueryTimeoutSeconds;
        cmd.CommandText = accountFilter is null
            ? $"""
               SELECT account, sender_address, subject, date, has_list_unsubscribe, list_id, has_in_reply_to, gm_thread_id, is_conversation, labels
               FROM {sourceName}
               ORDER BY COALESCE(date, '') DESC, uid DESC;
               """
            : $"""
               SELECT account, sender_address, subject, date, has_list_unsubscribe, list_id, has_in_reply_to, gm_thread_id, is_conversation, labels
               FROM {sourceName}
               WHERE LOWER(account) = LOWER($account)
               ORDER BY COALESCE(date, '') DESC, uid DESC;
               """;
        if (accountFilter is not null)
            cmd.Parameters.AddWithValue("$account", accountFilter.Trim());

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var account = TerminalText.SanitizeForTerminal(reader.GetString(0));
            var rawSender = reader.GetString(1);
            var normalizedSender = StateStore.NormalizeSenderAddress(rawSender);
            var sender = normalizedSender.Length == 0 ? "(unknown)" : normalizedSender;
            var subject = reader.IsDBNull(2) ? "" : reader.GetString(2);
            var date = reader.IsDBNull(3) ? null : TerminalText.SanitizeForTerminal(reader.GetString(3));
            var hasUnsub = reader.GetInt64(4) != 0;
            var listId = reader.IsDBNull(5) ? null : reader.GetString(5);
            var hasInReplyTo = reader.GetInt64(6) != 0;
            var gmThreadId = reader.IsDBNull(7) ? null : reader.GetString(7);
            var storedIsConversation = reader.GetInt64(8) != 0;
            var rawLabels = reader.IsDBNull(9) ? null : reader.GetString(9);

            var hasListSignal = hasUnsub || ImapScanner.HasHeaderValue(listId);
            if (!hasListSignal
                && (hasInReplyTo || storedIsConversation)
                && !string.IsNullOrWhiteSpace(gmThreadId))
            {
                conversationThreads.Add((account, gmThreadId.Trim()));
            }

            rowsRead.Add(new StoredMessageRow(
                account,
                sender,
                subject,
                date,
                hasUnsub,
                hasListSignal,
                hasInReplyTo,
                string.IsNullOrWhiteSpace(gmThreadId) ? null : gmThreadId.Trim(),
                storedIsConversation,
                rawLabels));
        }

        return (rowsRead, conversationThreads);
    }

    public static SummaryResult LoadSummary(string dbPath, SummaryOptions options)
    {
        using var connection = OpenReadOnlyConnection(dbPath);

        var verdicts = LoadVerdicts(connection);
        var (rowsRead, conversationThreads) = ReadStoredMessages(connection, options.AccountFilter);
        if (rowsRead.Count == 0)
            return new SummaryResult([], 0, 0, 0, [], []);

        var accountStats = new Dictionary<string, AccountAccumulator>(StringComparer.OrdinalIgnoreCase);
        var labelTotals = new Dictionary<string, int>(StringComparer.Ordinal);
        var senderBuckets = new Dictionary<string, SenderAccumulator>(StringComparer.Ordinal);
        int skippedConversations = 0;
        int totalIncludedMessages = 0;

        foreach (var m in rowsRead)
        {
            if (!accountStats.TryGetValue(m.Account, out var accStat))
            {
                accStat = new AccountAccumulator(m.Account);
                accountStats[m.Account] = accStat;
            }
            accStat.TotalMessages++;

            var labels = ParseStoredLabels(m.RawLabels)
                .Select(l => TerminalText.Truncate(TerminalText.SanitizeForTerminal(l), MaxLabelLength))
                .Where(l => l.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            foreach (var label in labels)
            {
                labelTotals.TryGetValue(label, out var count);
                labelTotals[label] = count + 1;
            }

            // Evaluate conversations at read time from stored signals so batching across runs cannot change results.
            var isConversation = !m.HasListSignal
                && (m.StoredIsConversation
                    || m.HasInReplyTo
                    || (m.GmThreadId is not null && conversationThreads.Contains((m.Account, m.GmThreadId))));

            if (isConversation && !options.IncludeConversations)
            {
                skippedConversations++;
                accStat.SkippedConversations++;
                continue;
            }

            accStat.IncludedMessages++;
            totalIncludedMessages++;

            if (!senderBuckets.TryGetValue(m.Sender, out var bucket))
            {
                bucket = new SenderAccumulator(m.Sender);
                senderBuckets[m.Sender] = bucket;
            }

            bucket.Count++;
            bucket.Accounts.Add(m.Account);
            if (m.HasListUnsubscribe)
                bucket.HasListUnsubscribe = true;

            if (!string.IsNullOrWhiteSpace(m.Date))
            {
                if (bucket.FirstDate is null || string.CompareOrdinal(m.Date, bucket.FirstDate) < 0)
                    bucket.FirstDate = m.Date;
                if (bucket.LastDate is null || string.CompareOrdinal(m.Date, bucket.LastDate) > 0)
                    bucket.LastDate = m.Date;
            }

            foreach (var label in labels)
            {
                bucket.LabelCounts.TryGetValue(label, out var labelCount);
                bucket.LabelCounts[label] = labelCount + 1;
            }

            if (bucket.SampleSubjects.Count < SummaryMaxSampleSubjects)
            {
                var cleanSubject = TerminalText.SanitizeForTerminal(m.Subject);
                if (cleanSubject.Length > 0)
                {
                    var truncated = TerminalText.Truncate(cleanSubject, SummarySubjectMaxLength);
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
            if (!MatchesVerdictFilter(verdictRecord, options.VerdictFilter))
                continue;
            var verdict = verdictRecord?.Verdict;

            var orderedAccounts = bucket.Accounts.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList();
            var topLabels = bucket.LabelCounts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(SummaryMaxTopLabels)
                .Select(kv => kv.Key)
                .ToList();

            rows.Add(new SenderAggregateRow(
                Sender: TerminalText.FormatSenderForDisplay(bucket.Sender, TerminalText.MaxSenderFieldLength),
                Count: bucket.Count,
                HasListUnsubscribe: bucket.HasListUnsubscribe,
                Accounts: orderedAccounts,
                FirstDate: bucket.FirstDate,
                LastDate: bucket.LastDate,
                TopLabels: topLabels,
                Verdict: verdict is null ? null : TerminalText.SanitizeForTerminal(verdict),
                Note: verdictRecord?.Note is null ? null : TerminalText.Truncate(TerminalText.SanitizeForTerminal(verdictRecord.Note), MaxCellLength),
                SampleSubjects: bucket.SampleSubjects,
                VerdictSource: verdictRecord is null ? null : TerminalText.SanitizeForTerminal(verdictRecord.Source),
                ApprovedBy: verdictRecord?.ApprovedBy is null ? null : TerminalText.SanitizeForTerminal(verdictRecord.ApprovedBy)));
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
            .Take(SummaryMaxLabelsSeen)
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

    public static EvidenceResult LoadEvidence(string dbPath, EvidenceOptions options)
    {
        if (options.Top <= 0 || options.Top > CliOptions.MaxEvidenceTop)
            throw new ArgumentOutOfRangeException(nameof(options), $"--top for --evidence must be between 1 and {CliOptions.MaxEvidenceTop}.");
        if (options.Offset < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "--offset must be a non-negative integer.");
        if (options.MinCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "--min-count must be a positive integer.");

        using var connection = OpenReadOnlyConnection(dbPath);

        var verdicts = LoadVerdicts(connection);
        var (rowsRead, conversationThreads) = ReadStoredMessages(connection, options.AccountFilter);
        if (rowsRead.Count == 0)
            return new EvidenceResult([], 0, options.Offset, options.Top, options.MinCount);

        var senderBuckets = new Dictionary<string, SenderEvidenceAccumulator>(StringComparer.Ordinal);
        foreach (var m in rowsRead)
        {
            if (!senderBuckets.TryGetValue(m.Sender, out var bucket))
            {
                bucket = new SenderEvidenceAccumulator(m.Sender);
                senderBuckets[m.Sender] = bucket;
            }

            bucket.Count++;
            bucket.Accounts.Add(m.Account);
            if (m.HasListUnsubscribe)
                bucket.UnsubCount++;

            var isConversation = !m.HasListSignal
                && (m.StoredIsConversation
                    || m.HasInReplyTo
                    || (m.GmThreadId is not null && conversationThreads.Contains((m.Account, m.GmThreadId))));
            if (isConversation)
                bucket.ConversationCount++;

            if (ParseStoredLabels(m.RawLabels)
                .Any(l => string.Equals(TerminalText.SanitizeForTerminal(l), "\\Important", StringComparison.OrdinalIgnoreCase)))
            {
                bucket.ImportantCount++;
            }

            if (!string.IsNullOrWhiteSpace(m.Date))
            {
                if (bucket.FirstDate is null || string.CompareOrdinal(m.Date, bucket.FirstDate) < 0)
                    bucket.FirstDate = m.Date;
                if (bucket.LastDate is null || string.CompareOrdinal(m.Date, bucket.LastDate) > 0)
                    bucket.LastDate = m.Date;
            }

            var cleanSubject = TerminalText.SanitizeForTerminal(m.Subject);
            var normalizedSubject = NormalizeSubjectForDistinct(cleanSubject);
            if (normalizedSubject.Length > 0)
                bucket.DistinctSubjects.Add(normalizedSubject);

            if (TransactionalSubjectMatcher.IsTransactional(cleanSubject))
            {
                bucket.TransactionalCount++;
                if (bucket.SampleTransactionalSubjects.Count < EvidenceMaxTransactionalSamples && cleanSubject.Length > 0)
                {
                    var truncated = TerminalText.Truncate(cleanSubject, EvidenceSubjectMaxLength);
                    if (bucket.SeenTransactionalSamples.Add(truncated))
                        bucket.SampleTransactionalSubjects.Add(truncated);
                }
            }
            else
            {
                if (TransactionalSubjectMatcher.IsPromotional(cleanSubject))
                    bucket.PromotionalCount++;

                if (bucket.SampleOtherSubjects.Count < EvidenceMaxOtherSamples && cleanSubject.Length > 0)
                {
                    var truncated = TerminalText.Truncate(cleanSubject, EvidenceSubjectMaxLength);
                    if (bucket.SeenOtherSamples.Add(truncated))
                        bucket.SampleOtherSubjects.Add(truncated);
                }
            }
        }

        var effectiveVerdictFilter = options.Unverdicted ? "none" : options.VerdictFilter;
        var matching = new List<(SenderEvidenceAccumulator Bucket, VerdictRecord? Verdict)>();
        foreach (var bucket in senderBuckets.Values)
        {
            if (bucket.Count < options.MinCount)
                continue;

            verdicts.TryGetValue(bucket.Sender, out var verdictRecord);
            if (!MatchesVerdictFilter(verdictRecord, effectiveVerdictFilter))
                continue;

            matching.Add((bucket, verdictRecord));
        }

        var sorted = matching
            .OrderByDescending(x => x.Bucket.Count)
            .ThenBy(x => x.Bucket.Sender, StringComparer.Ordinal)
            .ToList();

        var page = sorted
            .Skip(options.Offset)
            .Take(options.Top)
            .Select(x =>
            {
                var b = x.Bucket;
                var v = x.Verdict;
                return new SenderEvidenceRow(
                    SenderAddress: TerminalText.FormatSenderForDisplay(b.Sender, TerminalText.MaxSenderFieldLength),
                    Count: b.Count,
                    AccountCount: b.Accounts.Count,
                    FirstDate: b.FirstDate,
                    LastDate: b.LastDate,
                    DistinctSubjectCount: b.DistinctSubjects.Count,
                    UnsubscribePercent: ComputePercent(b.UnsubCount, b.Count),
                    ConversationCount: b.ConversationCount,
                    ImportantLabelPercent: ComputePercent(b.ImportantCount, b.Count),
                    TransactionalCount: b.TransactionalCount,
                    PromotionalCount: b.PromotionalCount,
                    SampleTransactionalSubjects: b.SampleTransactionalSubjects,
                    SampleOtherSubjects: b.SampleOtherSubjects,
                    Verdict: v?.Verdict is null ? null : TerminalText.SanitizeForTerminal(v.Verdict),
                    VerdictSource: v is null ? null : TerminalText.SanitizeForTerminal(v.Source),
                    ApprovedBy: v?.ApprovedBy is null ? null : TerminalText.SanitizeForTerminal(v.ApprovedBy));
            })
            .ToList();

        return new EvidenceResult(page, sorted.Count, options.Offset, options.Top, options.MinCount);
    }

    private static bool TableExists(SqliteConnection connection, string tableName) =>
        ObjectExists(connection, "table", tableName);

    private static bool ObjectExists(SqliteConnection connection, string objectType, string name)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = $type AND name = $name;";
        cmd.Parameters.AddWithValue("$type", objectType);
        cmd.Parameters.AddWithValue("$name", name);
        return cmd.ExecuteScalar() is not null;
    }

    private static Dictionary<string, VerdictRecord> LoadVerdicts(SqliteConnection connection)
    {
        var result = new Dictionary<string, VerdictRecord>(StringComparer.Ordinal);
        if (!TableExists(connection, "verdicts"))
            return result;

        using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = DefaultQueryTimeoutSeconds;
        cmd.CommandText = "SELECT sender_address, verdict, note, decided_at, source, approved_by, approved_at FROM verdicts;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var addr = StateStore.NormalizeSenderAddress(reader.GetString(0));
            result[addr] = new VerdictRecord(
                addr,
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6));
        }

        return result;
    }

    private sealed record StoredMessageRow(
        string Account,
        string Sender,
        string Subject,
        string? Date,
        bool HasListUnsubscribe,
        bool HasListSignal,
        bool HasInReplyTo,
        string? GmThreadId,
        bool StoredIsConversation,
        string? RawLabels);

    private sealed class AccountThreadComparer : IEqualityComparer<(string Account, string ThreadId)>
    {
        public static readonly AccountThreadComparer Instance = new();

        public bool Equals((string Account, string ThreadId) x, (string Account, string ThreadId) y) =>
            string.Equals(x.Account, y.Account, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.ThreadId, y.ThreadId, StringComparison.Ordinal);

        public int GetHashCode((string Account, string ThreadId) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Account),
                StringComparer.Ordinal.GetHashCode(obj.ThreadId));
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

    private sealed class SenderEvidenceAccumulator(string sender)
    {
        public string Sender { get; } = sender;
        public int Count { get; set; }
        public HashSet<string> Accounts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? FirstDate { get; set; }
        public string? LastDate { get; set; }
        public HashSet<string> DistinctSubjects { get; } = new(StringComparer.Ordinal);
        public int UnsubCount { get; set; }
        public int ConversationCount { get; set; }
        public int ImportantCount { get; set; }
        public int TransactionalCount { get; set; }
        public int PromotionalCount { get; set; }
        public List<string> SampleTransactionalSubjects { get; } = [];
        public HashSet<string> SeenTransactionalSamples { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> SampleOtherSubjects { get; } = [];
        public HashSet<string> SeenOtherSamples { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
