using Microsoft.Data.Sqlite;

namespace OttoZampe;

public sealed partial class StateStore
{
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

    private const string MessagesUniqueViewSql = """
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
        """;

    private const string VerdictsTableColumnsSql = """
        sender_address TEXT PRIMARY KEY,
        verdict TEXT NOT NULL CHECK (verdict IN ('keep', 'junk', 'unsure', 'mixed')),
        note TEXT,
        decided_at TEXT NOT NULL,
        source TEXT NOT NULL DEFAULT 'cli',
        approved_by TEXT NULL,
        approved_at TEXT NULL
        """;

    private const string CleanupTablesSql = """
        CREATE TABLE IF NOT EXISTS plans (
            plan_id TEXT PRIMARY KEY,
            created_at TEXT NOT NULL,
            params TEXT NOT NULL,
            policy TEXT NOT NULL,
            account_totals TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS plan_messages (
            plan_id TEXT NOT NULL,
            account TEXT NOT NULL,
            folder TEXT NOT NULL,
            uidvalidity INTEGER NOT NULL,
            uid INTEGER NOT NULL,
            message_key TEXT NOT NULL,
            sender_address TEXT NOT NULL,
            subject_hash TEXT NOT NULL,
            gm_thread_id TEXT,
            snapshot_last_uid INTEGER NULL,
            PRIMARY KEY (plan_id, account, folder, uidvalidity, uid)
        );

        CREATE INDEX IF NOT EXISTS idx_plan_messages_plan_account_sender
            ON plan_messages (plan_id, account, sender_address);

        CREATE TABLE IF NOT EXISTS actions (
            run_id TEXT NOT NULL,
            plan_id TEXT NOT NULL,
            account TEXT NOT NULL,
            folder TEXT NOT NULL,
            uidvalidity INTEGER NOT NULL,
            uid INTEGER NOT NULL,
            message_key TEXT NOT NULL,
            label TEXT NOT NULL,
            applied_at TEXT NOT NULL,
            status TEXT NOT NULL CHECK (status IN ('pending', 'applied', 'undone')),
            PRIMARY KEY (run_id, account, folder, uidvalidity, uid)
        );

        CREATE INDEX IF NOT EXISTS idx_actions_plan_account
            ON actions (plan_id, account, status);

        CREATE INDEX IF NOT EXISTS idx_actions_run_account
            ON actions (run_id, account, status);
        """;

    private void ExecuteSql(string sql, SqliteTransaction tx)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void EnsureSchema(int schemaVersion, TextWriter log)
    {
        using var tx = _connection.BeginTransaction();
        try
        {
            bool hadFolderState = TableExists("folder_state", tx);
            bool hadMessagesTable = TableExists("messages", tx);
            bool hadVerdictsTable = TableExists("verdicts", tx);

            if (schemaVersion == 0 && !hadFolderState && !hadMessagesTable && !hadVerdictsTable)
            {
                CreateCurrentSchema(tx);
                ExecuteSql($"PRAGMA user_version = {CurrentSchemaVersion};", tx);
                tx.Commit();
                return;
            }

            // Ordered migration steps: each step advances the stored version by one.
            int version = schemaVersion;
            if (version < 2)
            {
                MigrateToV2(tx, log, hadFolderState, hadMessagesTable, schemaVersion);
                version = 2;
            }

            if (version < 3)
            {
                MigrateV2ToV3(tx, log, originalVersion: schemaVersion);
                version = 3;
            }

            if (version < 4)
            {
                MigrateV3ToV4(tx, log, originalVersion: schemaVersion);
                version = 4;
            }

            if (version < 5)
            {
                MigrateV4ToV5(tx, log, originalVersion: schemaVersion);
                version = 5;
            }

            if (version < 6)
            {
                MigrateV5ToV6(tx, log, originalVersion: schemaVersion);
                version = 6;
            }

            if (version < 7)
            {
                MigrateV6ToV7(tx, log, originalVersion: schemaVersion);
                version = 7;
            }

            ExecuteSql($"PRAGMA user_version = {version};", tx);
            tx.Commit();
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    private void CreateCurrentSchema(SqliteTransaction tx)
    {
        ExecuteSql($"""
            CREATE TABLE IF NOT EXISTS folder_state (
                account TEXT NOT NULL,
                folder TEXT NOT NULL,
                uid_validity INTEGER NOT NULL,
                first_uid INTEGER NOT NULL,
                last_uid INTEGER NOT NULL,
                scanned_count INTEGER NOT NULL DEFAULT 0,
                special_use TEXT NULL,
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
            CREATE INDEX IF NOT EXISTS idx_messages_account_thread ON messages (account, gm_thread_id);

            {MessagesUniqueViewSql}

            CREATE TABLE IF NOT EXISTS verdicts (
                {VerdictsTableColumnsSql}
            );

            {CleanupTablesSql}
            """, tx);
    }

    private void MigrateToV2(SqliteTransaction tx, TextWriter log, bool hadFolderState, bool hadMessagesTable, int originalVersion)
    {
        if (hadFolderState)
        {
            var folderStateColumns = GetTableColumns("folder_state", tx);
            if (!folderStateColumns.Contains("first_uid") || !folderStateColumns.Contains("scanned_count"))
            {
                ExecuteSql("DROP TABLE folder_state;", tx);
                hadFolderState = false;
                log.WriteLine("State schema changed (missing first_uid); state was reset.");
            }
        }

        // Pre-v2 databases either lack messages or have an incompatible messages schema;
        // clear folder_state whenever messages is dropped or recreated so scan positions match messages, while keeping verdicts.
        if (hadMessagesTable || hadFolderState)
        {
            var sql = """
                DROP VIEW IF EXISTS messages_unique;
                DROP INDEX IF EXISTS idx_messages_account;
                DROP TABLE IF EXISTS messages;
                """;
            if (hadFolderState)
                sql += "\nDELETE FROM folder_state;";
            ExecuteSql(sql, tx);

            log.WriteLine(hadMessagesTable
                ? $"Schema version changed (v{originalVersion} -> v{CurrentSchemaVersion}); messages table recreated and folder_state cleared (verdicts kept). Rescan to repopulate messages."
                : $"Schema version changed (v{originalVersion} -> v{CurrentSchemaVersion}); messages table created and folder_state cleared (verdicts kept). Rescan to populate messages.");
        }

        ExecuteSql($"""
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

            {MessagesUniqueViewSql}
            """, tx);
    }

    private void MigrateV2ToV3(SqliteTransaction tx, TextWriter log, int originalVersion)
    {
        if (TableExists("verdicts", tx))
        {
            var verdictColumns = GetTableColumns("verdicts", tx);
            if (!verdictColumns.Contains("approved_by"))
                ExecuteSql("ALTER TABLE verdicts ADD COLUMN approved_by TEXT NULL;", tx);
            if (!verdictColumns.Contains("approved_at"))
                ExecuteSql("ALTER TABLE verdicts ADD COLUMN approved_at TEXT NULL;", tx);

            ExecuteSql("UPDATE verdicts SET source = 'agent', approved_by = NULL, approved_at = NULL;", tx);
        }

        // Refresh view definition on v2 -> v3 so account deduplication uses COLLATE NOCASE without touching messages or folder_state.
        if (originalVersion == 2)
        {
            ExecuteSql(MessagesUniqueViewSql, tx);
            log.WriteLine("Schema migrated (v2 -> v3); added verdict provenance columns (messages and folder_state preserved).");
        }
    }

    private void MigrateV3ToV4(SqliteTransaction tx, TextWriter log, int originalVersion)
    {
        // Verdict-only step: widen CHECK constraint to allow 'mixed' without touching messages or folder_state.
        if (TableExists("verdicts", tx))
        {
            ExecuteSql($"""
                DROP TABLE IF EXISTS verdicts_new;
                CREATE TABLE verdicts_new (
                    {VerdictsTableColumnsSql}
                );
                INSERT INTO verdicts_new (sender_address, verdict, note, decided_at, source, approved_by, approved_at)
                SELECT sender_address, verdict, note, decided_at, source, approved_by, approved_at
                FROM verdicts;
                DROP TABLE verdicts;
                ALTER TABLE verdicts_new RENAME TO verdicts;
                """, tx);
        }
        else
        {
            ExecuteSql($"""
                CREATE TABLE verdicts (
                    {VerdictsTableColumnsSql}
                );
                """, tx);
        }

        if (originalVersion >= 2)
            log.WriteLine("Schema migrated (v3 -> v4); widened verdicts CHECK constraint to include 'mixed' (messages and folder_state preserved).");
    }

    private void MigrateV4ToV5(SqliteTransaction tx, TextWriter log, int originalVersion)
    {
        // Additive cleanup tables only: never touches messages, folder_state, or verdicts.
        ExecuteSql(CleanupTablesSql, tx);

        if (originalVersion >= 2)
            log.WriteLine("Schema migrated (v4 -> v5); added cleanup tables plans, plan_messages, and actions (messages, folder_state, and verdicts preserved).");
    }

    private void MigrateV5ToV6(SqliteTransaction tx, TextWriter log, int originalVersion)
    {
        // Additive index and folder_state.special_use, plus widen actions.status CHECK to include 'pending' while preserving all existing rows.
        ExecuteSql("CREATE INDEX IF NOT EXISTS idx_messages_account_thread ON messages (account, gm_thread_id);", tx);

        if (TableExists("folder_state", tx))
        {
            var folderStateColumns = GetTableColumns("folder_state", tx);
            if (!folderStateColumns.Contains("special_use"))
                ExecuteSql("ALTER TABLE folder_state ADD COLUMN special_use TEXT NULL;", tx);
        }

        if (TableExists("actions", tx))
        {
            ExecuteSql("""
                DROP TABLE IF EXISTS actions_new;
                CREATE TABLE actions_new (
                    run_id TEXT NOT NULL,
                    plan_id TEXT NOT NULL,
                    account TEXT NOT NULL,
                    folder TEXT NOT NULL,
                    uidvalidity INTEGER NOT NULL,
                    uid INTEGER NOT NULL,
                    message_key TEXT NOT NULL,
                    label TEXT NOT NULL,
                    applied_at TEXT NOT NULL,
                    status TEXT NOT NULL CHECK (status IN ('pending', 'applied', 'undone')),
                    PRIMARY KEY (run_id, account, folder, uidvalidity, uid)
                );
                INSERT INTO actions_new (run_id, plan_id, account, folder, uidvalidity, uid, message_key, label, applied_at, status)
                SELECT run_id, plan_id, account, folder, uidvalidity, uid, message_key, label, applied_at, status
                FROM actions;
                DROP TABLE actions;
                ALTER TABLE actions_new RENAME TO actions;
                CREATE INDEX IF NOT EXISTS idx_actions_plan_account
                    ON actions (plan_id, account, status);
                CREATE INDEX IF NOT EXISTS idx_actions_run_account
                    ON actions (run_id, account, status);
                """, tx);
        }

        if (originalVersion >= 2)
            log.WriteLine("Schema migrated (v5 -> v6); added messages(account, gm_thread_id) index, folder_state.special_use, and pending action status (existing data preserved).");
    }

    private void MigrateV6ToV7(SqliteTransaction tx, TextWriter log, int originalVersion)
    {
        // Additive nullable column only; existing plans keep NULL and apply falls back to the per-thread search.
        if (TableExists("plan_messages", tx) && !GetTableColumns("plan_messages", tx).Contains("snapshot_last_uid"))
            ExecuteSql("ALTER TABLE plan_messages ADD COLUMN snapshot_last_uid INTEGER NULL;", tx);

        if (originalVersion >= 2)
            log.WriteLine("Schema migrated (v6 -> v7); added plan_messages.snapshot_last_uid (existing data preserved; plans made before this version apply with the slower per-thread check).");
    }
}
