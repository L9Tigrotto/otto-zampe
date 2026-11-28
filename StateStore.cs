using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace OttoZampe;

public sealed record FolderState(uint UidValidity, uint FirstUid, uint LastUid, int ScannedCount);

public sealed record VerdictRecord(
    string SenderAddress,
    string Verdict,
    string? Note,
    string DecidedAt,
    string Source,
    string? ApprovedBy = null,
    string? ApprovedAt = null)
{
    public bool IsHumanApproved =>
        string.Equals(ApprovedBy, "human", StringComparison.OrdinalIgnoreCase);
}

public sealed class StateStore : IDisposable
{
    public const int CurrentSchemaVersion = 3;
    public const int MaxSenderAddressLength = 254;
    public const int MaxVerdictNoteLength = 200;
    public const int MaxVerdictEchoNoteLength = 80;

    private readonly SqliteConnection _connection;
    // Serializes access to the single SQLite connection across parallel account tasks.
    private readonly Lock _sync = new();

    public StateStore(string dbPath = "state.db", TextWriter? log = null, bool allowMigrate = true)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = allowMigrate ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite
        };
        _connection = new SqliteConnection(builder.ToString());
        try
        {
            _connection.Open();

            int schemaVersion = ReadSchemaVersion(_connection);
            ValidateSchemaVersion(schemaVersion, allowMigrate);

            if (!allowMigrate)
            {
                using var busyCmd = _connection.CreateCommand();
                busyCmd.CommandText = "PRAGMA busy_timeout=5000;";
                busyCmd.ExecuteNonQuery();
                return;
            }

            using (var walCmd = _connection.CreateCommand())
            {
                walCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
                walCmd.ExecuteNonQuery();
            }

            EnsureSchema(schemaVersion, log ?? Console.Out);
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    public static int ReadSchemaVersion(SqliteConnection connection)
    {
        using var verCmd = connection.CreateCommand();
        verCmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(verCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public static void ValidateSchemaVersion(int schemaVersion, bool allowMigrate)
    {
        if (schemaVersion > CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Database schema version ({schemaVersion}) is newer than supported version ({CurrentSchemaVersion}). Upgrade OttoZampe to open this database.");
        }

        if (!allowMigrate && schemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Database schema version ({schemaVersion}) is not current (expected {CurrentSchemaVersion}). Run a scan or non-agent --set-verdict to migrate state.db.");
        }
    }

    private HashSet<string> GetTableColumns(string tableName, SqliteTransaction transaction)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var infoCmd = _connection.CreateCommand();
        infoCmd.Transaction = transaction;
        infoCmd.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = infoCmd.ExecuteReader();
        while (reader.Read())
            columns.Add(reader.GetString(1));
        return columns;
    }

    private bool TableExists(string tableName, SqliteTransaction transaction)
    {
        using var existsCmd = _connection.CreateCommand();
        existsCmd.Transaction = transaction;
        existsCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name;";
        existsCmd.Parameters.AddWithValue("$name", tableName);
        return existsCmd.ExecuteScalar() is not null;
    }

    private void EnsureSchema(int schemaVersion, TextWriter log)
    {
        using var tx = _connection.BeginTransaction();
        try
        {
            var folderStateColumns = GetTableColumns("folder_state", tx);
            bool hadFolderState = folderStateColumns.Count > 0;

            if (hadFolderState && (!folderStateColumns.Contains("first_uid") || !folderStateColumns.Contains("scanned_count")))
            {
                using var dropCmd = _connection.CreateCommand();
                dropCmd.Transaction = tx;
                dropCmd.CommandText = "DROP TABLE folder_state;";
                dropCmd.ExecuteNonQuery();
                hadFolderState = false;
                log.WriteLine("State schema changed (missing first_uid); state was reset.");
            }

            bool hadMessagesTable = TableExists("messages", tx);
            bool hadVerdictsTable = TableExists("verdicts", tx);

            // Pre-v2 databases either lack messages or have an incompatible messages schema;
            // clear folder_state whenever messages is dropped or recreated so scan positions match messages, while keeping verdicts.
            if (schemaVersion < 2 && (hadMessagesTable || hadFolderState))
            {
                using var migrateCmd = _connection.CreateCommand();
                migrateCmd.Transaction = tx;
                var sql = """
                    DROP VIEW IF EXISTS messages_unique;
                    DROP INDEX IF EXISTS idx_messages_account;
                    DROP TABLE IF EXISTS messages;
                    """;
                if (hadFolderState)
                    sql += "\nDELETE FROM folder_state;";
                migrateCmd.CommandText = sql;
                migrateCmd.ExecuteNonQuery();

                log.WriteLine(hadMessagesTable
                    ? $"Schema version changed (v{schemaVersion} -> v{CurrentSchemaVersion}); messages table recreated and folder_state cleared (verdicts kept). Rescan to repopulate messages."
                    : $"Schema version changed (v{schemaVersion} -> v{CurrentSchemaVersion}); messages table created and folder_state cleared (verdicts kept). Rescan to populate messages.");
            }

            // Additive v2 -> v3 migration: add verdict provenance columns without touching messages or folder_state.
            if (schemaVersion < 3 && hadVerdictsTable)
            {
                var verdictColumns = GetTableColumns("verdicts", tx);
                if (!verdictColumns.Contains("approved_by"))
                {
                    using var alterBy = _connection.CreateCommand();
                    alterBy.Transaction = tx;
                    alterBy.CommandText = "ALTER TABLE verdicts ADD COLUMN approved_by TEXT NULL;";
                    alterBy.ExecuteNonQuery();
                }

                if (!verdictColumns.Contains("approved_at"))
                {
                    using var alterAt = _connection.CreateCommand();
                    alterAt.Transaction = tx;
                    alterAt.CommandText = "ALTER TABLE verdicts ADD COLUMN approved_at TEXT NULL;";
                    alterAt.ExecuteNonQuery();
                }

                using var updateVerdicts = _connection.CreateCommand();
                updateVerdicts.Transaction = tx;
                updateVerdicts.CommandText = "UPDATE verdicts SET source = 'agent', approved_by = NULL, approved_at = NULL;";
                updateVerdicts.ExecuteNonQuery();

                if (schemaVersion == 2)
                    log.WriteLine($"Schema migrated (v2 -> v{CurrentSchemaVersion}); added verdict provenance columns (messages and folder_state preserved).");
            }

            using var createCmd = _connection.CreateCommand();
            createCmd.Transaction = tx;
            createCmd.CommandText = $"""
                CREATE TABLE IF NOT EXISTS folder_state (
                    account TEXT NOT NULL,
                    folder TEXT NOT NULL,
                    uid_validity INTEGER NOT NULL,
                    first_uid INTEGER NOT NULL,
                    last_uid INTEGER NOT NULL,
                    scanned_count INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (account, folder)
                );

                CREATE TABLE IF NOT EXISTS messages (
                    account TEXT NOT NULL,
                    folder TEXT NOT NULL,
                    uidvalidity INTEGER NOT NULL,
                    uid INTEGER NOT NULL,
                    message_key TEXT,
                    sender_address TEXT NOT NULL,
                    sender_display TEXT,
                    subject TEXT NOT NULL,
                    date TEXT,
                    has_list_unsubscribe INTEGER NOT NULL,
                    list_id TEXT,
                    has_in_reply_to INTEGER NOT NULL DEFAULT 0,
                    gm_thread_id TEXT,
                    is_conversation INTEGER NOT NULL,
                    labels TEXT,
                    PRIMARY KEY (account, folder, uidvalidity, uid)
                );

                CREATE INDEX IF NOT EXISTS idx_messages_sender_address ON messages (sender_address);

                DROP VIEW IF EXISTS messages_unique;
                CREATE VIEW messages_unique AS
                SELECT
                    account,
                    folder,
                    uidvalidity,
                    uid,
                    message_key,
                    sender_address,
                    sender_display,
                    subject,
                    date,
                    has_list_unsubscribe,
                    list_id,
                    has_in_reply_to,
                    gm_thread_id,
                    is_conversation,
                    labels
                FROM (
                    SELECT
                        *,
                        ROW_NUMBER() OVER (
                            PARTITION BY account COLLATE NOCASE, COALESCE(message_key, folder || ':' || uid)
                            ORDER BY folder ASC, uidvalidity ASC, uid ASC
                        ) AS _rn
                    FROM messages
                )
                WHERE _rn = 1;

                CREATE TABLE IF NOT EXISTS verdicts (
                    sender_address TEXT PRIMARY KEY,
                    verdict TEXT NOT NULL CHECK (verdict IN ('keep', 'junk', 'unsure')),
                    note TEXT,
                    decided_at TEXT NOT NULL,
                    source TEXT NOT NULL DEFAULT 'cli',
                    approved_by TEXT NULL,
                    approved_at TEXT NULL
                );

                PRAGMA user_version = {CurrentSchemaVersion};
                """;
            createCmd.ExecuteNonQuery();

            tx.Commit();
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    public static string NormalizeFolder(string folder) =>
        string.Equals(folder, "INBOX", StringComparison.OrdinalIgnoreCase) ? "INBOX" : folder;

    public static string NormalizeSenderAddress(string? raw)
    {
        var sanitized = ConsoleUi.SanitizeForTerminal(raw);
        if (sanitized.Length == 0)
            return "";

        var extracted = ImapScanner.ExtractEmailAddress(sanitized);
        var normalized = (extracted.Length > 0 ? extracted : sanitized).ToLowerInvariant();
        return HardCapGraphemes(normalized, MaxSenderAddressLength);
    }

    private static string HardCapGraphemes(string value, int maxLength)
    {
        if (value.Length <= maxLength)
            return value;

        var enumerator = StringInfo.GetTextElementEnumerator(value);
        int end = 0;
        while (enumerator.MoveNext())
        {
            var element = enumerator.GetTextElement();
            if (end + element.Length > maxLength)
                break;
            end += element.Length;
        }

        return value[..end].TrimEnd();
    }

    public static string? ComputeMessageKey(ScannedMessage message)
    {
        if (message.GmailMessageId is ulong gmId && gmId != 0)
            return gmId.ToString(CultureInfo.InvariantCulture);

        var mid = ImapScanner.NormalizeHeaderValue(message.MessageId);
        if (mid.Length > 0)
        {
            var sender = NormalizeSenderAddress(message.FromAddress);
            return $"mid:{sender}:{mid.ToLowerInvariant()}";
        }

        return null;
    }

    public static bool IsValidVerdict(string? verdict) =>
        verdict?.Trim().ToLowerInvariant() is "keep" or "junk" or "unsure";

    public static FolderState ComputeNextState(
        FolderState? stored,
        uint uidValidity,
        uint batchMinUid,
        uint batchMaxUid,
        int scannedInBatch)
    {
        if (stored is null || stored.UidValidity != uidValidity || stored.FirstUid == 0 || stored.LastUid == 0)
            return new FolderState(uidValidity, batchMinUid, batchMaxUid, scannedInBatch);

        return new FolderState(
            uidValidity,
            Math.Min(stored.FirstUid, batchMinUid),
            Math.Max(stored.LastUid, batchMaxUid),
            stored.ScannedCount + scannedInBatch);
    }

    public FolderState? Get(string account, string folder)
    {
        lock (_sync)
            return Get(account, folder, transaction: null);
    }

    private FolderState? Get(string account, string folder, SqliteTransaction? transaction)
    {
        folder = NormalizeFolder(folder);
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT uid_validity, first_uid, last_uid, scanned_count
            FROM folder_state
            WHERE account = $account AND folder = $folder;
            """;
        cmd.Parameters.AddWithValue("$account", account);
        cmd.Parameters.AddWithValue("$folder", folder);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;

        return new FolderState(
            (uint)reader.GetInt64(0),
            (uint)reader.GetInt64(1),
            (uint)reader.GetInt64(2),
            reader.GetInt32(3));
    }

    private void Reset(string account, string folder, uint uidValidity, SqliteTransaction? transaction)
    {
        var normalizedFolder = NormalizeFolder(folder);
        DeleteFolderMessages(account, normalizedFolder, transaction);
        Upsert(account, normalizedFolder, uidValidity, firstUid: 0, lastUid: 0, scannedCount: 0, transaction);
    }

    public void RecordScanned(
        string account,
        string folder,
        uint uidValidity,
        uint batchMinUid,
        uint batchMaxUid,
        int scannedInBatch)
    {
        lock (_sync)
            RecordScanned(account, folder, uidValidity, batchMinUid, batchMaxUid, scannedInBatch, transaction: null);
    }

    private void RecordScanned(
        string account,
        string folder,
        uint uidValidity,
        uint batchMinUid,
        uint batchMaxUid,
        int scannedInBatch,
        SqliteTransaction? transaction)
    {
        folder = NormalizeFolder(folder);
        var stored = Get(account, folder, transaction);
        if (stored is not null && stored.UidValidity != uidValidity)
            DeleteFolderMessages(account, folder, transaction);

        var next = ComputeNextState(stored, uidValidity, batchMinUid, batchMaxUid, scannedInBatch);
        Upsert(account, folder, next.UidValidity, next.FirstUid, next.LastUid, next.ScannedCount, transaction);
    }

    public void ApplyUpdates(
        IReadOnlyList<PendingStateUpdate> updates,
        IReadOnlyList<ScannedMessage>? messages = null)
    {
        var messageList = messages ?? [];
        if (updates.Count == 0 && messageList.Count == 0)
            return;

        lock (_sync)
        {
            using var tx = _connection.BeginTransaction();
            try
            {
                foreach (var update in updates)
                {
                    if (update.IsReset)
                        Reset(update.Account, update.Folder, update.UidValidity, tx);
                    else
                        RecordScanned(update.Account, update.Folder, update.UidValidity, update.MinUid, update.MaxUid, update.ScannedCount, tx);
                }

                if (messageList.Count > 0)
                {
                    UpsertMessages(messageList, tx);
                    PropagateConversationThreads(tx);
                }

                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }
    }

    public VerdictRecord SetVerdict(
        string senderAddress,
        string verdict,
        string? note = null,
        string source = "cli",
        DateTimeOffset? decidedAt = null,
        bool force = false,
        bool allowForceHint = true)
    {
        var normalizedAddress = NormalizeSenderAddress(senderAddress);
        if (normalizedAddress.Length == 0)
            throw new ArgumentException("Sender address cannot be empty.", nameof(senderAddress));

        var normalizedVerdict = verdict?.Trim().ToLowerInvariant() ?? "";
        if (!IsValidVerdict(normalizedVerdict))
            throw new ArgumentException($"Invalid verdict '{verdict}'. Use keep, junk, or unsure.", nameof(verdict));

        var sanitizedNote = ConsoleUi.SanitizeForTerminal(note);
        var normalizedNote = sanitizedNote.Length == 0
            ? null
            : ConsoleUi.Truncate(sanitizedNote, MaxVerdictNoteLength);

        var rawSource = string.IsNullOrWhiteSpace(source) ? "cli" : source.Trim().ToLowerInvariant();
        var isAgent = string.Equals(rawSource, "agent", StringComparison.OrdinalIgnoreCase);
        var normalizedSource = isAgent ? "agent" : rawSource;
        var decidedAtUtc = (decidedAt ?? DateTimeOffset.UtcNow).ToUniversalTime()
            .ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var approvedBy = isAgent ? null : "human";
        var approvedAt = isAgent ? null : decidedAtUtc;

        lock (_sync)
        {
            using var tx = _connection.BeginTransaction();
            try
            {
                if (!force)
                {
                    using var existsCmd = _connection.CreateCommand();
                    existsCmd.Transaction = tx;
                    existsCmd.CommandText = "SELECT 1 FROM messages WHERE sender_address = $sender_address LIMIT 1;";
                    existsCmd.Parameters.AddWithValue("$sender_address", normalizedAddress);
                    if (existsCmd.ExecuteScalar() is null)
                    {
                        var message = allowForceHint
                            ? $"Sender '{normalizedAddress}' not found in messages. Pass --force to set a verdict anyway."
                            : $"Sender '{normalizedAddress}' not found in messages.";
                        throw new InvalidOperationException(message);
                    }
                }

                if (isAgent)
                {
                    using var existingCmd = _connection.CreateCommand();
                    existingCmd.Transaction = tx;
                    existingCmd.CommandText = "SELECT source, approved_by FROM verdicts WHERE sender_address = $sender_address;";
                    existingCmd.Parameters.AddWithValue("$sender_address", normalizedAddress);
                    using var reader = existingCmd.ExecuteReader();
                    if (reader.Read())
                    {
                        var existingSource = reader.IsDBNull(0) ? null : reader.GetString(0);
                        var existingApprovedBy = reader.IsDBNull(1) ? null : reader.GetString(1);
                        if (string.Equals(existingSource, "cli", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(existingApprovedBy, "human", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException(
                                $"Cannot overwrite human-approved verdict for '{normalizedAddress}' in agent mode.");
                        }
                    }
                }

                using var cmd = _connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO verdicts (sender_address, verdict, note, decided_at, source, approved_by, approved_at)
                    VALUES ($sender_address, $verdict, $note, $decided_at, $source, $approved_by, $approved_at)
                    ON CONFLICT(sender_address) DO UPDATE SET
                        verdict = excluded.verdict,
                        note = excluded.note,
                        decided_at = excluded.decided_at,
                        source = excluded.source,
                        approved_by = excluded.approved_by,
                        approved_at = excluded.approved_at;
                    """;
                cmd.Parameters.AddWithValue("$sender_address", normalizedAddress);
                cmd.Parameters.AddWithValue("$verdict", normalizedVerdict);
                cmd.Parameters.AddWithValue("$note", (object?)normalizedNote ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$decided_at", decidedAtUtc);
                cmd.Parameters.AddWithValue("$source", normalizedSource);
                cmd.Parameters.AddWithValue("$approved_by", (object?)approvedBy ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$approved_at", (object?)approvedAt ?? DBNull.Value);
                cmd.ExecuteNonQuery();

                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }

        return new VerdictRecord(normalizedAddress, normalizedVerdict, normalizedNote, decidedAtUtc, normalizedSource, approvedBy, approvedAt);
    }

    private void PropagateConversationThreads(SqliteTransaction transaction)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            UPDATE messages
            SET is_conversation = 1
            WHERE is_conversation = 0
              AND has_list_unsubscribe = 0
              AND list_id IS NULL
              AND gm_thread_id IS NOT NULL
              AND (account, gm_thread_id) IN (
                  SELECT account, gm_thread_id
                  FROM messages
                  WHERE is_conversation = 1
                    AND gm_thread_id IS NOT NULL
              );
            """;
        cmd.ExecuteNonQuery();
    }

    private void DeleteFolderMessages(string account, string normalizedFolder, SqliteTransaction? transaction)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            DELETE FROM messages
            WHERE account = $account AND folder = $folder;
            """;
        cmd.Parameters.AddWithValue("$account", account);
        cmd.Parameters.AddWithValue("$folder", normalizedFolder);
        cmd.ExecuteNonQuery();
    }

    private void UpsertMessages(IReadOnlyList<ScannedMessage> messages, SqliteTransaction transaction)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT OR REPLACE INTO messages (
                account,
                folder,
                uidvalidity,
                uid,
                message_key,
                sender_address,
                sender_display,
                subject,
                date,
                has_list_unsubscribe,
                list_id,
                has_in_reply_to,
                gm_thread_id,
                is_conversation,
                labels
            )
            VALUES (
                $account,
                $folder,
                $uidvalidity,
                $uid,
                $message_key,
                $sender_address,
                $sender_display,
                $subject,
                $date,
                $has_list_unsubscribe,
                $list_id,
                $has_in_reply_to,
                $gm_thread_id,
                $is_conversation,
                $labels
            );
            """;

        var pAccount = cmd.Parameters.Add("$account", SqliteType.Text);
        var pFolder = cmd.Parameters.Add("$folder", SqliteType.Text);
        var pUidValidity = cmd.Parameters.Add("$uidvalidity", SqliteType.Integer);
        var pUid = cmd.Parameters.Add("$uid", SqliteType.Integer);
        var pMessageKey = cmd.Parameters.Add("$message_key", SqliteType.Text);
        var pSenderAddress = cmd.Parameters.Add("$sender_address", SqliteType.Text);
        var pSenderDisplay = cmd.Parameters.Add("$sender_display", SqliteType.Text);
        var pSubject = cmd.Parameters.Add("$subject", SqliteType.Text);
        var pDate = cmd.Parameters.Add("$date", SqliteType.Text);
        var pHasUnsub = cmd.Parameters.Add("$has_list_unsubscribe", SqliteType.Integer);
        var pListId = cmd.Parameters.Add("$list_id", SqliteType.Text);
        var pHasInReplyTo = cmd.Parameters.Add("$has_in_reply_to", SqliteType.Integer);
        var pGmThreadId = cmd.Parameters.Add("$gm_thread_id", SqliteType.Text);
        var pIsConv = cmd.Parameters.Add("$is_conversation", SqliteType.Integer);
        var pLabels = cmd.Parameters.Add("$labels", SqliteType.Text);

        foreach (var message in messages)
        {
            pAccount.Value = message.Account;
            pFolder.Value = NormalizeFolder(message.Folder);
            pUidValidity.Value = (long)message.UidValidity;
            pUid.Value = (long)message.Uid;
            pMessageKey.Value = (object?)ComputeMessageKey(message) ?? DBNull.Value;
            pSenderAddress.Value = NormalizeSenderAddress(message.FromAddress);
            pSenderDisplay.Value = string.IsNullOrWhiteSpace(message.FromDisplay) ? DBNull.Value : message.FromDisplay.Trim();
            pSubject.Value = message.Subject ?? "";
            pDate.Value = message.Date is DateTimeOffset dto
                ? dto.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
                : DBNull.Value;
            pHasUnsub.Value = !string.IsNullOrWhiteSpace(message.ListUnsubscribe) ? 1 : 0;
            pListId.Value = string.IsNullOrWhiteSpace(message.ListId) ? DBNull.Value : message.ListId.Trim();
            pHasInReplyTo.Value = (ImapScanner.HasHeaderValue(message.InReplyTo) || ImapScanner.HasHeaderValue(message.References)) ? 1 : 0;
            pGmThreadId.Value = message.GmailThreadId is ulong tid && tid != 0
                ? tid.ToString(CultureInfo.InvariantCulture)
                : DBNull.Value;
            pIsConv.Value = message.IsConversation ? 1 : 0;
            pLabels.Value = message.GmailLabels is null
                ? DBNull.Value
                : JsonSerializer.Serialize(message.GmailLabels);

            cmd.ExecuteNonQuery();
        }
    }

    private void Upsert(
        string account,
        string folder,
        uint uidValidity,
        uint firstUid,
        uint lastUid,
        int scannedCount,
        SqliteTransaction? transaction)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO folder_state (account, folder, uid_validity, first_uid, last_uid, scanned_count)
            VALUES ($account, $folder, $uid_validity, $first_uid, $last_uid, $scanned_count)
            ON CONFLICT(account, folder) DO UPDATE SET
                uid_validity = excluded.uid_validity,
                first_uid = excluded.first_uid,
                last_uid = excluded.last_uid,
                scanned_count = excluded.scanned_count;
            """;
        cmd.Parameters.AddWithValue("$account", account);
        cmd.Parameters.AddWithValue("$folder", folder);
        cmd.Parameters.AddWithValue("$uid_validity", (long)uidValidity);
        cmd.Parameters.AddWithValue("$first_uid", (long)firstUid);
        cmd.Parameters.AddWithValue("$last_uid", (long)lastUid);
        cmd.Parameters.AddWithValue("$scanned_count", scannedCount);
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        lock (_sync)
            _connection.Dispose();
    }
}
