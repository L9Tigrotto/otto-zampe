using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace OttoZampe;

public static partial class DatabaseQuery
{
    private static readonly strdelegate_authorizer ReadOnlyAuthorizer = (_, actionCode, param0, param1, _, _) =>
        actionCode switch
        {
            raw.SQLITE_SELECT or raw.SQLITE_READ or raw.SQLITE_RECURSIVE => raw.SQLITE_OK,
            raw.SQLITE_FUNCTION when !string.Equals(param1, "load_extension", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(param0, "load_extension", StringComparison.OrdinalIgnoreCase) => raw.SQLITE_OK,
            _ => raw.SQLITE_DENY
        };

    private static readonly strdelegate_authorizer ReadOnlyTransactionAuthorizer = (_, actionCode, param0, param1, _, _) =>
        actionCode switch
        {
            raw.SQLITE_SELECT or raw.SQLITE_READ or raw.SQLITE_RECURSIVE or raw.SQLITE_TRANSACTION => raw.SQLITE_OK,
            raw.SQLITE_FUNCTION when !string.Equals(param1, "load_extension", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(param0, "load_extension", StringComparison.OrdinalIgnoreCase) => raw.SQLITE_OK,
            _ => raw.SQLITE_DENY
        };

    public static SqliteConnection OpenReadOnlyConnection(string dbPath, bool allowReadTransaction = false)
    {
        if (!File.Exists(dbPath))
            throw new FileNotFoundException($"Database not found: {dbPath}", dbPath);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };

        var connection = new SqliteConnection(builder.ToString());
        try
        {
            connection.Open();
            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA query_only = ON; PRAGMA temp_store = MEMORY;";
                pragma.ExecuteNonQuery();
            }

            int schemaVersion = StateStore.ReadSchemaVersion(connection);
            StateStore.ValidateSchemaVersion(schemaVersion, allowMigrate: false);

            var handle = connection.Handle
                ?? throw new InvalidOperationException("SQLite connection handle is unavailable.");
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_LENGTH, MaxSqlValueLength);
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_ATTACHED, 0);
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_COLUMN, MaxQueryColumns);
            raw.sqlite3_soft_heap_limit64(SoftHeapLimitBytes);

            var authorizer = allowReadTransaction ? ReadOnlyTransactionAuthorizer : ReadOnlyAuthorizer;
            int authRc = raw.sqlite3_set_authorizer(handle, authorizer, null);
            if (authRc != raw.SQLITE_OK)
                throw new InvalidOperationException($"Failed to configure SQLite read-only authorizer (code {authRc}).");

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public static void ValidateReadOnlySql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            throw new ArgumentException("SQL query cannot be empty.");

        string? firstToken = null;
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

            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                i += 2;
                while (i < sql.Length && sql[i] != '\n')
                    i++;
                continue;
            }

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
                firstToken ??= "'literal'";
                continue;
            }

            if (c is '"' or '`' or '[')
            {
                char closeChar = c == '[' ? ']' : c;
                i++;
                bool closed = false;
                while (i < sql.Length)
                {
                    if (sql[i] == closeChar)
                    {
                        if (closeChar != ']' && i + 1 < sql.Length && sql[i + 1] == closeChar)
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
                    throw new ArgumentException("Unterminated quoted identifier in SQL query.");
                firstToken ??= "\"ident\"";
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                i++;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
                    i++;

                firstToken ??= sql[start..i];
                continue;
            }

            firstToken ??= c.ToString();
            i++;
        }

        if (firstToken is null)
            throw new ArgumentException("SQL query cannot be empty.");

        if (!string.Equals(firstToken, "SELECT", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(firstToken, "WITH", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only SELECT or WITH queries are allowed.");
        }
    }

    private static int GetColumnMaxLength(string columnName) =>
        columnName.Trim().ToLowerInvariant() switch
        {
            "sender_address" or "sender_display" or "list_id" or "sender" => TerminalText.MaxSenderFieldLength,
            _ => MaxCellLength
        };

    public static QueryResult ExecuteReadOnlyQuery(
        string dbPath,
        string sql,
        int maxRows = CliOptions.DefaultQueryRows,
        int timeoutSeconds = DefaultQueryTimeoutSeconds)
    {
        if (maxRows <= 0 || maxRows > CliOptions.MaxQueryRows)
            throw new ArgumentOutOfRangeException(nameof(maxRows), $"Row cap must be between 1 and {CliOptions.MaxQueryRows}.");
        if (timeoutSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds), "Timeout must be positive.");

        ValidateReadOnlySql(sql);

        using var connection = OpenReadOnlyConnection(dbPath);
        var handle = connection.Handle
            ?? throw new InvalidOperationException("SQLite connection handle is unavailable.");

        int finished = 0;
        using var interruptTimer = new Timer(_ =>
        {
            if (Volatile.Read(ref finished) == 0)
            {
                try { raw.sqlite3_interrupt(handle); } catch { }
            }
        }, null, TimeSpan.FromSeconds(timeoutSeconds), Timeout.InfiniteTimeSpan);

        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            // CommandTimeout only bounds SQLite busy waits; interruptTimer enforces wall-clock execution time.
            cmd.CommandTimeout = timeoutSeconds;

            using var reader = cmd.ExecuteReader();
            int fieldCount = reader.FieldCount;
            var columns = new string[fieldCount];
            var colMaxLengths = new int[fieldCount];
            int estimatedChars = TerminalText.UntrustedCompactHeader.Length + 2;
            for (int c = 0; c < fieldCount; c++)
            {
                var rawName = reader.GetName(c);
                colMaxLengths[c] = GetColumnMaxLength(rawName);
                columns[c] = TerminalText.Truncate(TerminalText.SanitizeForTerminal(rawName), MaxCellLength);
                estimatedChars += columns[c].Length + 3;
            }

            var rows = new List<object?[]>();
            bool truncated = false;
            bool truncatedByOutputLimit = false;

            while (reader.Read())
            {
                if (rows.Count >= maxRows)
                {
                    truncated = true;
                    break;
                }

                var values = new object?[fieldCount];
                int rowChars = 2;
                for (int c = 0; c < fieldCount; c++)
                {
                    if (reader.IsDBNull(c))
                    {
                        values[c] = null;
                        rowChars += 3;
                    }
                    else
                    {
                        var rawVal = reader.GetValue(c);
                        var maxLen = colMaxLengths[c];
                        values[c] = rawVal switch
                        {
                            string s => TerminalText.Truncate(TerminalText.SanitizeForTerminal(s), maxLen),
                            byte[] bytes => TerminalText.Truncate(Convert.ToHexString(bytes), maxLen),
                            _ => rawVal
                        };
                        rowChars += (values[c] is string str ? str.Length : FormatCellValue(values[c]).Length) + 3;
                    }
                }

                if (estimatedChars + rowChars > MaxQueryOutputChars)
                {
                    truncated = true;
                    truncatedByOutputLimit = true;
                    break;
                }

                estimatedChars += rowChars;
                rows.Add(values);
            }

            return new QueryResult(columns, rows, truncated, maxRows, truncatedByOutputLimit);
        }
        finally
        {
            Interlocked.Exchange(ref finished, 1);
            using var done = new ManualResetEvent(false);
            if (interruptTimer.Dispose(done))
                done.WaitOne(TimeSpan.FromSeconds(1));
        }
    }
}
