using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace OttoZampe;

public sealed record FolderState(uint UidValidity, uint FirstUid, uint LastUid, int ScannedCount, string? SpecialUse = null);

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

public sealed record PlanMessageRecord(
    string PlanId,
    string Account,
    string Folder,
    uint UidValidity,
    uint Uid,
    string MessageKey,
    string SenderAddress,
    string SubjectHash,
    string? GmThreadId = null,
    uint? SnapshotLastUid = null);

public sealed record StoredPlanRecord(
    string PlanId,
    string CreatedAt,
    string ParamsJson,
    string PolicyJson,
    string AccountTotalsJson,
    IReadOnlyList<PlanMessageRecord> Messages);

public sealed record CleanupActionRecord(
    string RunId,
    string PlanId,
    string Account,
    string Folder,
    uint UidValidity,
    uint Uid,
    string MessageKey,
    string Label,
    string AppliedAt,
    string Status);

public sealed partial class StateStore : IDisposable
{
    public const int CurrentSchemaVersion = 7;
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

            if (schemaVersion < CurrentSchemaVersion)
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
                $"Database schema version ({schemaVersion}) is not current (expected {CurrentSchemaVersion}). Run a scan, --set-verdict, --import-verdicts, --plan, --apply, or --undo to migrate state.db.");
        }
    }

    public static string NormalizeFolder(string folder) =>
        string.Equals(folder, "INBOX", StringComparison.OrdinalIgnoreCase) ? "INBOX" : folder;

    public static string NormalizeSenderAddress(string? raw)
    {
        var sanitized = TerminalText.SanitizeForTerminal(raw);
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
        verdict?.Trim().ToLowerInvariant() is "keep" or "junk" or "unsure" or "mixed";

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
            SELECT uid_validity, first_uid, last_uid, scanned_count, special_use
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
            reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    private void Reset(string account, string folder, uint uidValidity, string? specialUse, SqliteTransaction? transaction)
    {
        var normalizedFolder = NormalizeFolder(folder);
        DeleteFolderMessages(account, normalizedFolder, transaction);
        Upsert(account, normalizedFolder, uidValidity, firstUid: 0, lastUid: 0, scannedCount: 0, specialUse, transaction);
    }

    internal void RecordScanned(
        string account,
        string folder,
        uint uidValidity,
        uint batchMinUid,
        uint batchMaxUid,
        int scannedInBatch,
        string? specialUse = null)
    {
        lock (_sync)
            RecordScanned(account, folder, uidValidity, batchMinUid, batchMaxUid, scannedInBatch, specialUse, transaction: null);
    }

    private void RecordScanned(
        string account,
        string folder,
        uint uidValidity,
        uint batchMinUid,
        uint batchMaxUid,
        int scannedInBatch,
        string? specialUse,
        SqliteTransaction? transaction)
    {
        folder = NormalizeFolder(folder);
        var stored = Get(account, folder, transaction);
        if (stored is not null && stored.UidValidity != uidValidity)
            DeleteFolderMessages(account, folder, transaction);

        var next = ComputeNextState(stored, uidValidity, batchMinUid, batchMaxUid, scannedInBatch);
        Upsert(account, folder, next.UidValidity, next.FirstUid, next.LastUid, next.ScannedCount, specialUse ?? stored?.SpecialUse, transaction);
    }

    private void InTransaction(Action<SqliteTransaction> work, bool commit = true)
    {
        lock (_sync)
        {
            using var tx = _connection.BeginTransaction();
            try
            {
                work(tx);
                if (commit)
                    tx.Commit();
                else
                    tx.Rollback();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }
    }

    public void ApplyUpdates(
        IReadOnlyList<PendingStateUpdate> updates,
        IReadOnlyList<ScannedMessage>? messages = null)
    {
        var messageList = messages ?? [];
        if (updates.Count == 0 && messageList.Count == 0)
            return;

        InTransaction(tx =>
        {
            foreach (var update in updates)
            {
                if (update.IsReset)
                    Reset(update.Account, update.Folder, update.UidValidity, update.SpecialUse, tx);
                else if (!update.IsPruneOnly)
                    RecordScanned(update.Account, update.Folder, update.UidValidity, update.MinUid, update.MaxUid, update.ScannedCount, update.SpecialUse, tx);

                if (update.RemovedUids is { Count: > 0 } removed)
                    DeleteMessages(update.Account, NormalizeFolder(update.Folder), update.UidValidity, removed, tx);
            }

            if (messageList.Count > 0)
            {
                UpsertMessages(messageList, tx);
                PropagateConversationThreads(tx, messageList);
            }
        });
    }

    // SQL conversation propagation (paired with ImapScanner.ClassifyConversations, DatabaseQuery.IsConversation, CleanupPlanner.PlanAccount); tests list_id IS NULL rather than C# HasHeaderValue.
    private void PropagateConversationThreads(SqliteTransaction transaction, IReadOnlyList<ScannedMessage> batchMessages)
    {
        // Restrict propagation to the distinct (account, gm_thread_id) pairs touched by this batch using idx_messages_account_thread.
        var touchedThreads = new HashSet<(string Account, string ThreadId)>();
        foreach (var msg in batchMessages)
        {
            if (msg.GmailThreadId is ulong tid && tid != 0)
                touchedThreads.Add((msg.Account, tid.ToString(CultureInfo.InvariantCulture)));
        }

        if (touchedThreads.Count == 0)
            return;

        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            UPDATE messages
            SET is_conversation = 1
            WHERE account = $account
              AND gm_thread_id = $gm_thread_id
              AND is_conversation = 0
              AND has_list_unsubscribe = 0
              AND list_id IS NULL
              AND EXISTS (
                  SELECT 1
                  FROM messages
                  WHERE account = $account
                    AND gm_thread_id = $gm_thread_id
                    AND is_conversation = 1
              );
            """;
        var pAccount = cmd.Parameters.Add("$account", SqliteType.Text);
        var pThread = cmd.Parameters.Add("$gm_thread_id", SqliteType.Text);

        foreach (var (account, threadId) in touchedThreads)
        {
            pAccount.Value = account;
            pThread.Value = threadId;
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<uint> GetStoredUids(string account, string folder, uint uidValidity, uint upToUid)
    {
        lock (_sync)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT uid FROM messages
                WHERE account = $account AND folder = $folder AND uidvalidity = $uidvalidity AND uid <= $upTo;
                """;
            cmd.Parameters.AddWithValue("$account", account);
            cmd.Parameters.AddWithValue("$folder", NormalizeFolder(folder));
            cmd.Parameters.AddWithValue("$uidvalidity", (long)uidValidity);
            cmd.Parameters.AddWithValue("$upTo", (long)upToUid);
            var uids = new List<uint>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                uids.Add((uint)reader.GetInt64(0));
            return uids;
        }
    }

    private void DeleteMessages(string account, string normalizedFolder, uint uidValidity, IReadOnlyList<uint> uids, SqliteTransaction transaction)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            DELETE FROM messages
            WHERE account = $account AND folder = $folder AND uidvalidity = $uidvalidity AND uid = $uid;
            """;
        cmd.Parameters.AddWithValue("$account", account);
        cmd.Parameters.AddWithValue("$folder", normalizedFolder);
        cmd.Parameters.AddWithValue("$uidvalidity", (long)uidValidity);
        var uidParam = cmd.Parameters.Add("$uid", SqliteType.Integer);
        foreach (var uid in uids)
        {
            uidParam.Value = (long)uid;
            cmd.ExecuteNonQuery();
        }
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
                ? Iso.Utc(dto)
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
        string? specialUse,
        SqliteTransaction? transaction)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO folder_state (account, folder, uid_validity, first_uid, last_uid, scanned_count, special_use)
            VALUES ($account, $folder, $uid_validity, $first_uid, $last_uid, $scanned_count, $special_use)
            ON CONFLICT(account, folder) DO UPDATE SET
                uid_validity = excluded.uid_validity,
                first_uid = excluded.first_uid,
                last_uid = excluded.last_uid,
                scanned_count = excluded.scanned_count,
                special_use = COALESCE(excluded.special_use, folder_state.special_use);
            """;
        cmd.Parameters.AddWithValue("$account", account);
        cmd.Parameters.AddWithValue("$folder", folder);
        cmd.Parameters.AddWithValue("$uid_validity", (long)uidValidity);
        cmd.Parameters.AddWithValue("$first_uid", (long)firstUid);
        cmd.Parameters.AddWithValue("$last_uid", (long)lastUid);
        cmd.Parameters.AddWithValue("$scanned_count", scannedCount);
        cmd.Parameters.AddWithValue("$special_use", (object?)specialUse ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        lock (_sync)
            _connection.Dispose();
    }
}
