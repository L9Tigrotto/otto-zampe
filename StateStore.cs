using Microsoft.Data.Sqlite;

namespace OttoZampe;

public sealed record FolderState(uint UidValidity, uint FirstUid, uint LastUid, int ScannedCount);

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
            """;
        createCmd.ExecuteNonQuery();
    }

    public static string NormalizeFolder(string folder) =>
        string.Equals(folder, "INBOX", StringComparison.OrdinalIgnoreCase) ? "INBOX" : folder;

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
        Upsert(account, NormalizeFolder(folder), uidValidity, firstUid: 0, lastUid: 0, scannedCount: 0, transaction);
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
        var next = ComputeNextState(stored, uidValidity, batchMinUid, batchMaxUid, scannedInBatch);
        Upsert(account, folder, next.UidValidity, next.FirstUid, next.LastUid, next.ScannedCount, transaction);
    }

    public void ApplyUpdates(IReadOnlyList<PendingStateUpdate> updates)
    {
        if (updates.Count == 0)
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

                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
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
