using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace OttoZampe;

public sealed record FolderState(uint UidValidity, uint FirstUid, uint LastUid, int ScannedCount);

public sealed record VerdictRecord(string SenderAddress, string Verdict, string? Note, string DecidedAt, string Source);

public sealed class StateStore : IDisposable
{
    private readonly SqliteConnection _connection;
    // Serializes access to the single SQLite connection across parallel account tasks.
    private readonly Lock _sync = new();

    public StateStore(string dbPath = "state.db", TextWriter? log = null)
    {
        _connection = new SqliteConnection($"Data Source={dbPath}");
        _connection.Open();

        EnsureSchema(log ?? Console.Out);
    }

    private void EnsureSchema(TextWriter log)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var infoCmd = _connection.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(folder_state);";
            using var reader = infoCmd.ExecuteReader();
            while (reader.Read())
                columns.Add(reader.GetString(1));
        }

        if (columns.Count > 0 && (!columns.Contains("first_uid") || !columns.Contains("scanned_count")))
        {
            using var dropCmd = _connection.CreateCommand();
            dropCmd.CommandText = "DROP TABLE folder_state;";
            dropCmd.ExecuteNonQuery();
            log.WriteLine("State schema changed (missing first_uid); state was reset.");
        }

        using var createCmd = _connection.CreateCommand();
        createCmd.CommandText = """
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
                is_conversation INTEGER NOT NULL,
                labels TEXT,
                PRIMARY KEY (account, folder, uidvalidity, uid)
            );

            CREATE INDEX IF NOT EXISTS idx_messages_sender_address ON messages (sender_address);
            CREATE INDEX IF NOT EXISTS idx_messages_account ON messages (account);

            CREATE TABLE IF NOT EXISTS verdicts (
                sender_address TEXT PRIMARY KEY,
                verdict TEXT NOT NULL CHECK (verdict IN ('keep', 'junk', 'unsure')),
                note TEXT,
                decided_at TEXT NOT NULL,
                source TEXT NOT NULL DEFAULT 'cli'
            );
            """;
        createCmd.ExecuteNonQuery();
    }

    public static string NormalizeFolder(string folder) =>
        string.Equals(folder, "INBOX", StringComparison.OrdinalIgnoreCase) ? "INBOX" : folder;

    public static string NormalizeSenderAddress(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        var extracted = ImapScanner.ExtractEmailAddress(raw);
        return (extracted.Length > 0 ? extracted : raw.Trim()).ToLowerInvariant();
    }

    public static string? ComputeMessageKey(ScannedMessage message)
    {
        if (message.GmailMessageId is ulong gmId && gmId != 0)
            return gmId.ToString(CultureInfo.InvariantCulture);

        var mid = ImapScanner.NormalizeHeaderValue(message.MessageId);
        return mid.Length > 0 ? mid : null;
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

    public void Reset(string account, string folder, uint uidValidity)
    {
        lock (_sync)
            Reset(account, folder, uidValidity, transaction: null);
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
                    UpsertMessages(messageList, tx);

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
        DateTimeOffset? decidedAt = null)
    {
        var normalizedAddress = NormalizeSenderAddress(senderAddress);
        if (normalizedAddress.Length == 0)
            throw new ArgumentException("Sender address cannot be empty.", nameof(senderAddress));

        var normalizedVerdict = verdict?.Trim().ToLowerInvariant() ?? "";
        if (!IsValidVerdict(normalizedVerdict))
            throw new ArgumentException($"Invalid verdict '{verdict}'. Use keep, junk, or unsure.", nameof(verdict));

        var normalizedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        var normalizedSource = string.IsNullOrWhiteSpace(source) ? "cli" : source.Trim();
        var decidedAtUtc = (decidedAt ?? DateTimeOffset.UtcNow).ToUniversalTime()
            .ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO verdicts (sender_address, verdict, note, decided_at, source)
                VALUES ($sender_address, $verdict, $note, $decided_at, $source)
                ON CONFLICT(sender_address) DO UPDATE SET
                    verdict = excluded.verdict,
                    note = excluded.note,
                    decided_at = excluded.decided_at,
                    source = excluded.source;
                """;
            cmd.Parameters.AddWithValue("$sender_address", normalizedAddress);
            cmd.Parameters.AddWithValue("$verdict", normalizedVerdict);
            cmd.Parameters.AddWithValue("$note", (object?)normalizedNote ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$decided_at", decidedAtUtc);
            cmd.Parameters.AddWithValue("$source", normalizedSource);
            cmd.ExecuteNonQuery();
        }

        return new VerdictRecord(normalizedAddress, normalizedVerdict, normalizedNote, decidedAtUtc, normalizedSource);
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
