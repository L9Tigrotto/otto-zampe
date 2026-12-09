using Microsoft.Data.Sqlite;
using OttoZampe;
using static OttoZampe.Tests.CleanupFixtures;

namespace OttoZampe.Tests;

[Collection(SqliteTempDirCollection.Name)]
public class SchemaMigrationTests
{
    [Fact]
    public void StateStore_MigratesLegacySchema_ByDroppingAndPrintingResetLine()
    {
        using var tmp = new TempDir("legacy");
        var dbPath = tmp.Combine("legacy.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE folder_state (
                    account TEXT NOT NULL,
                    folder TEXT NOT NULL,
                    uid_validity INTEGER NOT NULL,
                    last_uid INTEGER NOT NULL,
                    PRIMARY KEY (account, folder)
                );
                INSERT INTO folder_state (account, folder, uid_validity, last_uid)
                VALUES ('personal', 'INBOX', 100, 500);
                """;
            cmd.ExecuteNonQuery();
        }

        var log = new StringWriter();
        using (var store = new StateStore(dbPath, log))
        {
            Assert.Contains("reset", log.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Null(store.Get("personal", "INBOX"));

            store.RecordScanned("personal", "INBOX", 100, 10, 20, 11);
            var saved = store.Get("personal", "INBOX")!;
            Assert.Equal(10u, saved.FirstUid);
            Assert.Equal(20u, saved.LastUid);
            Assert.Equal(11, saved.ScannedCount);
        }
    }

    [Fact]
    public void SchemaMigration_CreatesMessagesAndVerdicts_ClearsFolderStateAndKeepsVerdicts()
    {
        using var tmp = new TempDir("pq");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        using (var raw = new SqliteConnection($"Data Source={dbPath}"))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE folder_state (
                    account TEXT NOT NULL,
                    folder TEXT NOT NULL,
                    uid_validity INTEGER NOT NULL,
                    first_uid INTEGER NOT NULL,
                    last_uid INTEGER NOT NULL,
                    scanned_count INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (account, folder)
                );
                INSERT INTO folder_state VALUES ('personal', 'INBOX', 42, 10, 50, 41);

                CREATE TABLE verdicts (
                    sender_address TEXT PRIMARY KEY,
                    verdict TEXT NOT NULL,
                    note TEXT,
                    decided_at TEXT NOT NULL,
                    source TEXT NOT NULL DEFAULT 'cli'
                );
                INSERT INTO verdicts VALUES ('old@example.com', 'junk', 'legacy', '2026-01-01T00:00:00Z', 'cli');
                """;
            cmd.ExecuteNonQuery();
        }

        using var store = new StateStore(dbPath, TextWriter.Null);
        // Creating messages on a pre-messages DB clears folder_state so rescan/backfill populates messages, while keeping verdicts.
        Assert.Null(store.Get("personal", "INBOX"));
        Assert.Equal(0L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM folder_state;"));

        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='messages';"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='view' AND name='messages_unique';"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='verdicts';"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_messages_sender_address';"));
        Assert.Equal(0L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_messages_account';"));
        Assert.Equal(StateStore.CurrentSchemaVersion, TempDir.ScalarLong(dbPath, "PRAGMA user_version;"));

        // Existing verdict survived and migrated to agent provenance with approved_by NULL.
        var qr = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT sender_address, verdict, source, approved_by, approved_at FROM verdicts");
        Assert.Single(qr.Rows);
        Assert.Equal("old@example.com", qr.Rows[0][0]);
        Assert.Equal("junk", qr.Rows[0][1]);
        Assert.Equal("agent", qr.Rows[0][2]);
        Assert.Null(qr.Rows[0][3]);
        Assert.Null(qr.Rows[0][4]);
    }

    [Fact]
    public void SchemaMigration_OldMessagesSchemaVersion_DropsMessagesClearsFolderStateKeepsVerdictsAndPrintsRescanLine()
    {
        using var tmp = new TempDir("pq");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE folder_state (
                    account TEXT NOT NULL,
                    folder TEXT NOT NULL,
                    uid_validity INTEGER NOT NULL,
                    first_uid INTEGER NOT NULL,
                    last_uid INTEGER NOT NULL,
                    scanned_count INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (account, folder)
                );
                INSERT INTO folder_state VALUES ('p', 'INBOX', 1, 1, 50, 50);

                CREATE TABLE messages (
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
                CREATE INDEX idx_messages_account ON messages (account);
                INSERT INTO messages VALUES ('p','INBOX',1,1,'k','a@ex.com',NULL,'s',NULL,0,NULL,0,NULL);

                CREATE TABLE verdicts (
                    sender_address TEXT PRIMARY KEY,
                    verdict TEXT NOT NULL,
                    note TEXT,
                    decided_at TEXT NOT NULL,
                    source TEXT NOT NULL DEFAULT 'cli'
                );
                INSERT INTO verdicts VALUES ('a@ex.com', 'keep', 'important', '2026-10-01T00:00:00Z', 'cli');

                PRAGMA user_version = 0;
                """;
            cmd.ExecuteNonQuery();
        }

        var log = new StringWriter();
        using var store = new StateStore(dbPath, log);
        Assert.Contains("folder_state cleared", log.ToString());
        Assert.Contains("Rescan", log.ToString());
        Assert.Equal(0L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
        Assert.Equal(0L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM folder_state;"));
        Assert.Null(store.Get("p", "INBOX"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));
        Assert.Equal(StateStore.CurrentSchemaVersion, TempDir.ScalarLong(dbPath, "PRAGMA user_version;"));
        Assert.Equal(0L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_messages_account';"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='view' AND name='messages_unique';"));
        // New columns exist on messages and verdicts
        Assert.Equal(0L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM messages WHERE has_in_reply_to = 1 AND gm_thread_id IS NOT NULL;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts WHERE sender_address = 'a@ex.com' AND source = 'agent' AND approved_by IS NULL;"));
    }

    private static void CreateV2Database(string dbPath)
    {
        using var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        raw.Open();
        using var cmd = raw.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE folder_state (
                account TEXT NOT NULL,
                folder TEXT NOT NULL,
                uid_validity INTEGER NOT NULL,
                first_uid INTEGER NOT NULL,
                last_uid INTEGER NOT NULL,
                scanned_count INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (account, folder)
            );
            CREATE TABLE messages (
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
            CREATE INDEX idx_messages_sender_address ON messages (sender_address);
            CREATE VIEW messages_unique AS
            SELECT account, folder, uidvalidity, uid, message_key, sender_address, sender_display, subject, date,
                   has_list_unsubscribe, list_id, has_in_reply_to, gm_thread_id, is_conversation, labels
            FROM (
                SELECT *, ROW_NUMBER() OVER (
                    PARTITION BY account, COALESCE(message_key, folder || ':' || uid)
                    ORDER BY folder ASC, uidvalidity ASC, uid ASC
                ) AS _rn
                FROM messages
            ) WHERE _rn = 1;
            CREATE TABLE verdicts (
                sender_address TEXT PRIMARY KEY,
                verdict TEXT NOT NULL CHECK (verdict IN ('keep', 'junk', 'unsure')),
                note TEXT,
                decided_at TEXT NOT NULL,
                source TEXT NOT NULL DEFAULT 'cli'
            );

            INSERT INTO folder_state VALUES ('personal', 'INBOX', 100, 10, 50, 41);
            INSERT INTO messages VALUES ('personal', 'INBOX', 100, 10, 'k1', 'news@example.com', 'News', 'Issue 1', '2026-11-20T10:00:00Z', 1, NULL, 0, NULL, 0, NULL);
            INSERT INTO messages VALUES ('personal', 'INBOX', 100, 11, 'k2', 'bank@example.com', 'Bank', 'Alert', '2026-11-21T10:00:00Z', 0, NULL, 0, NULL, 0, NULL);
            INSERT INTO verdicts VALUES ('news@example.com', 'junk', 'promo', '2026-11-22T10:00:00Z', 'cli');
            PRAGMA user_version = 2;
            """;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void SchemaMigration_V2ToV3_IsAdditive_PreservesMessagesAndFolderState_AndMigratesVerdicts()
    {
        using var tmp = new TempDir("pq");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        CreateV2Database(dbPath);

        var log = new StringWriter();
        using (var store = new StateStore(dbPath, log))
        {
            // Messages and folder_state are completely preserved.
            var fs = store.Get("personal", "INBOX");
            Assert.NotNull(fs);
            Assert.Equal(100u, fs!.UidValidity);
            Assert.Equal(10u, fs.FirstUid);
            Assert.Equal(50u, fs.LastUid);
            Assert.Equal(41, fs.ScannedCount);
        }

        Assert.Equal(2L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM folder_state;"));
        Assert.Equal(StateStore.CurrentSchemaVersion, TempDir.ScalarLong(dbPath, "PRAGMA user_version;"));

        var qr = DatabaseQuery.ExecuteReadOnlyQuery(
            dbPath,
            "SELECT sender_address, verdict, note, source, approved_by, approved_at FROM verdicts");
        Assert.Single(qr.Rows);
        Assert.Equal("news@example.com", qr.Rows[0][0]);
        Assert.Equal("junk", qr.Rows[0][1]);
        Assert.Equal("promo", qr.Rows[0][2]);
        Assert.Equal("agent", qr.Rows[0][3]);
        Assert.Null(qr.Rows[0][4]);
        Assert.Null(qr.Rows[0][5]);
    }

    [Fact]
    public async Task SchemaVersion_RefusesFutureVersionAndNoMigratePaths_WithoutModifyingDatabase()
    {
        using var tmp = new TempDir("pq");
        var dir = tmp.Path;
        // (a) Future schema version (user_version > CurrentSchemaVersion) refused everywhere with zero changes.
        var futureDir = Path.Combine(dir, "future");
        Directory.CreateDirectory(futureDir);
        var futureDb = Path.Combine(futureDir, "state.db");
        var futureCfg = Path.Combine(futureDir, "accounts.json");
        using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = futureDb, Pooling = false }.ToString()))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "CREATE TABLE marker (id INTEGER); INSERT INTO marker VALUES (7); PRAGMA user_version = 99;";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        var futureBytesBefore = File.ReadAllBytes(futureDb);

        var exFutureMigrate = Assert.Throws<InvalidOperationException>(() => new StateStore(futureDb, TextWriter.Null, allowMigrate: true));
        Assert.Contains("99", exFutureMigrate.Message);
        Assert.Contains(StateStore.CurrentSchemaVersion.ToString(), exFutureMigrate.Message);

        Assert.Throws<InvalidOperationException>(() => new StateStore(futureDb, TextWriter.Null, allowMigrate: false));
        Assert.Throws<InvalidOperationException>(() => DatabaseQuery.LoadSummary(futureDb, new SummaryOptions()));
        Assert.Throws<InvalidOperationException>(() => DatabaseQuery.ExecuteReadOnlyQuery(futureDb, "SELECT 1"));

        var (codeSum, _, errSum) = await Cli.RunAsync(["--summary", "--config", futureCfg]);
        Assert.Equal(1, codeSum);
        Assert.Contains("99", errSum);

        var (codeQry, _, errQry) = await Cli.RunAsync(["--query", "SELECT 1", "--config", futureCfg]);
        Assert.Equal(1, codeQry);
        Assert.Contains("99", errQry);

        var (codeVer, _, errVer) = await Cli.RunAsync(
            ["--set-verdict", "a@b.com", "junk", "--force", "--config", futureCfg],
            isInputRedirected: false, isOutputRedirected: false, stdin: "APPROVE 1\n");
        Assert.Equal(1, codeVer);
        Assert.Contains("99", errVer);

        SqliteConnection.ClearAllPools();
        Assert.Equal(futureBytesBefore, File.ReadAllBytes(futureDb));
        Assert.Equal(99L, TempDir.ScalarLong(futureDb, "PRAGMA user_version;"));

        // (b) Outdated v2 DB refused on read-only paths (--summary, --query) without migrating; agent --set-verdict refused with exit code 2.
        var v2Dir = Path.Combine(dir, "v2");
        Directory.CreateDirectory(v2Dir);
        var v2Db = Path.Combine(v2Dir, "state.db");
        var v2Cfg = Path.Combine(v2Dir, "accounts.json");
        CreateV2Database(v2Db);
        SqliteConnection.ClearAllPools();
        var v2BytesBefore = File.ReadAllBytes(v2Db);

        Func<string, string?> agentEnv = name => name switch
        {
            "OTTOZAMPE_AGENT" => "1",
            "OTTOZAMPE_HOME" => v2Dir,
            _ => null
        };

        var exNoMig = Assert.Throws<InvalidOperationException>(() => new StateStore(v2Db, TextWriter.Null, allowMigrate: false));
        Assert.Contains("2", exNoMig.Message);
        Assert.Contains(StateStore.CurrentSchemaVersion.ToString(), exNoMig.Message);

        var (v2SumCode, _, v2SumErr) = await Cli.RunAsync(["--summary", "--config", v2Cfg]);
        Assert.Equal(1, v2SumCode);
        Assert.Contains("schema version", v2SumErr, StringComparison.OrdinalIgnoreCase);

        var (v2QryCode, _, v2QryErr) = await Cli.RunAsync(["--query", "SELECT COUNT(*) FROM messages", "--config", v2Cfg]);
        Assert.Equal(1, v2QryCode);
        Assert.Contains("schema version", v2QryErr, StringComparison.OrdinalIgnoreCase);

        var (v2AgentVerCode, _, v2AgentVerErr) = await Cli.RunAsync(["--set-verdict", "news@example.com", "keep"], agentEnv);
        Assert.Equal(CliDispatcher.AgentBlockedExitCode, v2AgentVerCode);
        Assert.Contains("not allowed in agent mode", v2AgentVerErr, StringComparison.OrdinalIgnoreCase);

        // --schema works without touching DB.
        var (schemaCode, schemaOut, _) = await Cli.RunAsync(["--schema"], agentEnv);
        Assert.Equal(0, schemaCode);
        Assert.Contains("approved_by", schemaOut);

        // File is byte-for-byte unchanged (still v2, no WAL conversion, no ALTER TABLE).
        SqliteConnection.ClearAllPools();
        Assert.Equal(v2BytesBefore, File.ReadAllBytes(v2Db));
        Assert.Equal(2L, TempDir.ScalarLong(v2Db, "PRAGMA user_version;"));
    }

    private static void CreateV3Database(string dbPath)
    {
        using var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        raw.Open();
        using var cmd = raw.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE folder_state (
                account TEXT NOT NULL,
                folder TEXT NOT NULL,
                uid_validity INTEGER NOT NULL,
                first_uid INTEGER NOT NULL,
                last_uid INTEGER NOT NULL,
                scanned_count INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (account, folder)
            );
            CREATE TABLE messages (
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
            CREATE INDEX idx_messages_sender_address ON messages (sender_address);
            CREATE VIEW messages_unique AS
            SELECT account, folder, uidvalidity, uid, message_key, sender_address, sender_display, subject, date,
                   has_list_unsubscribe, list_id, has_in_reply_to, gm_thread_id, is_conversation, labels
            FROM (
                SELECT *, ROW_NUMBER() OVER (
                    PARTITION BY account COLLATE NOCASE, COALESCE(message_key, folder || ':' || uid)
                    ORDER BY folder ASC, uidvalidity ASC, uid ASC
                ) AS _rn
                FROM messages
            ) WHERE _rn = 1;
            CREATE TABLE verdicts (
                sender_address TEXT PRIMARY KEY,
                verdict TEXT NOT NULL CHECK (verdict IN ('keep', 'junk', 'unsure')),
                note TEXT,
                decided_at TEXT NOT NULL,
                source TEXT NOT NULL DEFAULT 'cli',
                approved_by TEXT NULL,
                approved_at TEXT NULL
            );

            INSERT INTO folder_state VALUES ('personal', 'INBOX', 77, 10, 90, 81);
            INSERT INTO messages VALUES ('personal', 'INBOX', 77, 10, 'k1', 'shop@example.com', 'Shop', 'Promo', '2026-11-20T10:00:00Z', 1, NULL, 0, NULL, 0, NULL);
            INSERT INTO messages VALUES ('personal', 'INBOX', 77, 11, 'k2', 'bank@example.com', 'Bank', 'Alert', '2026-11-21T10:00:00Z', 0, NULL, 0, NULL, 0, NULL);
            INSERT INTO verdicts VALUES ('bank@example.com', 'keep', 'human kept', '2026-11-22T10:00:00Z', 'cli', 'human', '2026-11-22T10:00:00Z');
            INSERT INTO verdicts VALUES ('shop@example.com', 'unsure', 'agent check', '2026-11-22T11:00:00Z', 'agent', NULL, NULL);
            PRAGMA user_version = 3;
            """;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task StepwiseMigration_V3ToV4_KeepsMessagesFolderStateAndProvenanceIntact_AndAgentRefusesBehindDb()
    {
        using var tmp = new TempDir("ev");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        CreateV3Database(dbPath);
        SqliteConnection.ClearAllPools();
        var bytesBefore = File.ReadAllBytes(dbPath);

        // 1. Agent paths refuse v3 DB without modifying it.
        Func<string, string?> agentEnv = name => name switch
        {
            "OTTOZAMPE_AGENT" => "1",
            "OTTOZAMPE_HOME" => dir,
            _ => null
        };

        var (evCode, _, evErr) = await Cli.RunAsync(["--evidence"], agentEnv);
        Assert.Equal(1, evCode);
        Assert.Contains("schema version", evErr, StringComparison.OrdinalIgnoreCase);

        var (svCode, _, svErr) = await Cli.RunAsync(["--set-verdict", "shop@example.com", "mixed"], agentEnv);
        Assert.Equal(CliDispatcher.AgentBlockedExitCode, svCode);
        Assert.Contains("not allowed in agent mode", svErr, StringComparison.OrdinalIgnoreCase);

        SqliteConnection.ClearAllPools();
        Assert.Equal(bytesBefore, File.ReadAllBytes(dbPath));
        Assert.Equal(3L, TempDir.ScalarLong(dbPath, "PRAGMA user_version;"));

        // 2. Non-agent StateStore migrates v3 -> v4 ONLY (does not re-run v2->v3, does not touch messages/folder_state).
        var log = new StringWriter();
        using (var store = new StateStore(dbPath, log))
        {
            var fs = store.Get("personal", "INBOX");
            Assert.NotNull(fs);
            Assert.Equal(77u, fs!.UidValidity);
            Assert.Equal(10u, fs.FirstUid);
            Assert.Equal(90u, fs.LastUid);
            Assert.Equal(81, fs.ScannedCount);

            // Now 'mixed' is accepted by SQLite CHECK constraint!
            var v = store.SetVerdict("shop@example.com", "mixed", "promos + password alerts", source: "cli");
            Assert.Equal("mixed", v.Verdict);
        }

        Assert.Equal(StateStore.CurrentSchemaVersion, TempDir.ScalarLong(dbPath, "PRAGMA user_version;"));
        Assert.Equal(2L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM folder_state;"));

        // Existing human-approved verdict was NOT clobbered by v2->v3 step!
        var qr = DatabaseQuery.ExecuteReadOnlyQuery(
            dbPath,
            "SELECT sender_address, verdict, source, approved_by, approved_at FROM verdicts ORDER BY sender_address");
        Assert.Equal(2, qr.Rows.Count);
        Assert.Equal("bank@example.com", qr.Rows[0][0]);
        Assert.Equal("keep", qr.Rows[0][1]);
        Assert.Equal("cli", qr.Rows[0][2]);
        Assert.Equal("human", qr.Rows[0][3]);
        Assert.Equal("2026-11-22T10:00:00Z", qr.Rows[0][4]);

        Assert.Equal("shop@example.com", qr.Rows[1][0]);
        Assert.Equal("mixed", qr.Rows[1][1]);
    }

    [Fact]
    public async Task SchemaMigration_V4ToV5_IsAdditive_PreservesExistingTables_AndRefusedOnNoMigratePaths()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE folder_state (
                    account TEXT NOT NULL, folder TEXT NOT NULL, uid_validity INTEGER NOT NULL,
                    first_uid INTEGER NOT NULL, last_uid INTEGER NOT NULL, scanned_count INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (account, folder)
                );
                CREATE TABLE messages (
                    account TEXT NOT NULL, folder TEXT NOT NULL, uidvalidity INTEGER NOT NULL, uid INTEGER NOT NULL,
                    message_key TEXT, sender_address TEXT NOT NULL, sender_display TEXT, subject TEXT NOT NULL,
                    date TEXT, has_list_unsubscribe INTEGER NOT NULL, list_id TEXT, has_in_reply_to INTEGER NOT NULL DEFAULT 0,
                    gm_thread_id TEXT, is_conversation INTEGER NOT NULL, labels TEXT,
                    PRIMARY KEY (account, folder, uidvalidity, uid)
                );
                CREATE VIEW messages_unique AS SELECT * FROM messages;
                CREATE TABLE verdicts (
                    sender_address TEXT PRIMARY KEY,
                    verdict TEXT NOT NULL CHECK (verdict IN ('keep', 'junk', 'unsure', 'mixed')),
                    note TEXT, decided_at TEXT NOT NULL, source TEXT NOT NULL DEFAULT 'cli',
                    approved_by TEXT NULL, approved_at TEXT NULL
                );
                INSERT INTO folder_state VALUES ('personal', '[Gmail]/All Mail', 55, 1, 5, 5);
                INSERT INTO messages VALUES ('personal', '[Gmail]/All Mail', 55, 1, '1001', 'promo@shop.example', 'Shop', 'Promo', '2026-09-01T00:00:00Z', 1, NULL, 0, '9001', 0, '["\\Inbox"]');
                INSERT INTO verdicts VALUES ('promo@shop.example', 'junk', 'bulk', '2026-11-01T00:00:00Z', 'cli', 'human', '2026-11-01T00:00:00Z');
                PRAGMA user_version = 4;
                """;
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        var bytesBefore = File.ReadAllBytes(dbPath);

        // Read-only / agent path refuses v4 DB without modifying bytes.
        Assert.Throws<InvalidOperationException>(() => DatabaseQuery.LoadSummary(dbPath, new SummaryOptions()));
        SqliteConnection.ClearAllPools();
        Assert.Equal(bytesBefore, File.ReadAllBytes(dbPath));
        Assert.Equal(4L, TempDir.ScalarLong(dbPath, "PRAGMA user_version;"));

        // Write path migrates v4 -> v5 additively, keeping all existing rows intact.
        var log = new StringWriter();
        using (var store = new StateStore(dbPath, log, allowMigrate: true))
        {
            var fs = store.Get("personal", AllFolder);
            Assert.NotNull(fs);
            Assert.Equal(55u, fs!.UidValidity);
            Assert.False(store.PlanExists("missing"));
        }

        Assert.Equal(StateStore.CurrentSchemaVersion, TempDir.ScalarLong(dbPath, "PRAGMA user_version;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM folder_state;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));
        Assert.Equal(0L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM plans;"));
        Assert.Equal(0L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM plan_messages;"));
        Assert.Equal(0L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM actions;"));
        Assert.Contains("v4 -> v5", log.ToString());

        // --schema documents the new tables.
        var (schemaCode, schemaText, _) = await Cli.RunAsync(["--schema"]);
        Assert.Equal(0, schemaCode);
        Assert.Contains("TABLE plans", schemaText);
        Assert.Contains("TABLE plan_messages", schemaText);
        Assert.Contains("TABLE actions", schemaText);
    }

    [Fact]
    public async Task SchemaMigration_V5ToV6_PreservesAllTables_AddsIndexAndPendingStatus_AndPropagatesScopedThreads()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE folder_state (
                    account TEXT NOT NULL, folder TEXT NOT NULL, uid_validity INTEGER NOT NULL,
                    first_uid INTEGER NOT NULL, last_uid INTEGER NOT NULL, scanned_count INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (account, folder)
                );
                CREATE TABLE messages (
                    account TEXT NOT NULL, folder TEXT NOT NULL, uidvalidity INTEGER NOT NULL, uid INTEGER NOT NULL,
                    message_key TEXT, sender_address TEXT NOT NULL, sender_display TEXT, subject TEXT NOT NULL,
                    date TEXT, has_list_unsubscribe INTEGER NOT NULL, list_id TEXT, has_in_reply_to INTEGER NOT NULL DEFAULT 0,
                    gm_thread_id TEXT, is_conversation INTEGER NOT NULL, labels TEXT,
                    PRIMARY KEY (account, folder, uidvalidity, uid)
                );
                CREATE INDEX idx_messages_sender_address ON messages (sender_address);
                CREATE VIEW messages_unique AS SELECT * FROM messages;
                CREATE TABLE verdicts (
                    sender_address TEXT PRIMARY KEY,
                    verdict TEXT NOT NULL CHECK (verdict IN ('keep', 'junk', 'unsure', 'mixed')),
                    note TEXT, decided_at TEXT NOT NULL, source TEXT NOT NULL DEFAULT 'cli',
                    approved_by TEXT NULL, approved_at TEXT NULL
                );
                CREATE TABLE plans (
                    plan_id TEXT PRIMARY KEY, created_at TEXT NOT NULL, params TEXT NOT NULL, policy TEXT NOT NULL, account_totals TEXT NOT NULL
                );
                CREATE TABLE plan_messages (
                    plan_id TEXT NOT NULL, account TEXT NOT NULL, folder TEXT NOT NULL, uidvalidity INTEGER NOT NULL, uid INTEGER NOT NULL,
                    message_key TEXT NOT NULL, sender_address TEXT NOT NULL, subject_hash TEXT NOT NULL, gm_thread_id TEXT,
                    PRIMARY KEY (plan_id, account, folder, uidvalidity, uid)
                );
                CREATE TABLE actions (
                    run_id TEXT NOT NULL, plan_id TEXT NOT NULL, account TEXT NOT NULL, folder TEXT NOT NULL, uidvalidity INTEGER NOT NULL, uid INTEGER NOT NULL,
                    message_key TEXT NOT NULL, label TEXT NOT NULL, applied_at TEXT NOT NULL,
                    status TEXT NOT NULL CHECK (status IN ('applied', 'undone')),
                    PRIMARY KEY (run_id, account, folder, uidvalidity, uid)
                );
                INSERT INTO folder_state VALUES ('personal', '[Gmail]/All Mail', 55, 1, 5, 5);
                INSERT INTO messages VALUES ('personal', '[Gmail]/All Mail', 55, 1, '1001', 'promo@shop.example', 'Shop', 'Promo', '2026-09-01T00:00:00Z', 1, NULL, 0, '9001', 0, '["\\Inbox"]');
                INSERT INTO verdicts VALUES ('promo@shop.example', 'junk', 'bulk', '2026-11-01T00:00:00Z', 'cli', 'human', '2026-11-01T00:00:00Z');
                INSERT INTO plans VALUES ('p-old', '2026-11-20T00:00:00Z', '{}', '{}', '[]');
                INSERT INTO plan_messages VALUES ('p-old', 'personal', '[Gmail]/All Mail', 55, 1, 'gm:1001', 'promo@shop.example', 'abc', '9001');
                INSERT INTO actions VALUES ('r-old', 'p-old', 'personal', '[Gmail]/All Mail', 55, 1, 'gm:1001', 'OttoZampe/junk-20261120-0000', '2026-11-20T00:00:00Z', 'applied');
                PRAGMA user_version = 5;
                """;
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        var bytesBefore = File.ReadAllBytes(dbPath);

        // Read-only / no-migrate path refuses v5 DB without changing bytes, and migrate hint lists --plan, --apply, --undo.
        var exRo = Assert.Throws<InvalidOperationException>(() => DatabaseQuery.LoadSummary(dbPath, new SummaryOptions()));
        Assert.Contains("--plan", exRo.Message);
        Assert.Contains("--apply", exRo.Message);
        Assert.Contains("--undo", exRo.Message);
        SqliteConnection.ClearAllPools();
        Assert.Equal(bytesBefore, File.ReadAllBytes(dbPath));

        // Write path migrates v5 -> v6 additively while keeping all 6 tables intact.
        var log = new StringWriter();
        using (var store = new StateStore(dbPath, log, allowMigrate: true))
        {
            // Verify actions now accepts 'pending' status.
            store.RecordPendingActions([new CleanupActionRecord("r-new", "p-old", "personal", AllFolder, 55, 2, "gm:1002", "OttoZampe/junk-20261127-1200", "2026-11-27T12:00:00Z", "pending")]);

            // Verify scoped PropagateConversationThreads works in both directions across batches.
            store.ApplyUpdates(
                [new PendingStateUpdate("personal", AllFolder, 55, 10, 12, 3)],
                [
                    MakePromoMessage("personal", "friend@ex.com", 10, gmMsgId: 2010, gmThreadId: 7771, listUnsub: null, uidValidity: 55, isConversation: false),
                    MakePromoMessage("personal", "friend@ex.com", 11, gmMsgId: 2011, gmThreadId: 7772, listUnsub: null, uidValidity: 55, isConversation: true),
                    MakePromoMessage("personal", "promo@ex.com", 12, gmMsgId: 2012, gmThreadId: 7773, listUnsub: "<mailto:u@ex.com>", uidValidity: 55, isConversation: false)
                ]);
            store.ApplyUpdates(
                [new PendingStateUpdate("personal", AllFolder, 55, 13, 14, 2)],
                [
                    MakePromoMessage("personal", "me@example.com", 13, gmMsgId: 2013, gmThreadId: 7771, listUnsub: null, uidValidity: 55, isConversation: true),
                    MakePromoMessage("personal", "friend@ex.com", 14, gmMsgId: 2014, gmThreadId: 7772, listUnsub: null, uidValidity: 55, isConversation: false)
                ]);
        }

        Assert.Equal(StateStore.CurrentSchemaVersion, TempDir.ScalarLong(dbPath, "PRAGMA user_version;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_messages_account_thread';"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM folder_state;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM plans;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM plan_messages;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE run_id='r-old' AND status='applied';"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE run_id='r-new' AND status='pending';"));
        Assert.Contains("v5 -> v6", log.ToString());

        // Both thread 7771 (reply in batch 2) and thread 7772 (older msg in batch 2) propagated is_conversation=1; thread 7773 stayed 0.
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT is_conversation FROM messages WHERE uid = 10;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT is_conversation FROM messages WHERE uid = 14;"));
        Assert.Equal(0L, TempDir.ScalarLong(dbPath, "SELECT is_conversation FROM messages WHERE uid = 12;"));

        var (schemaCode, schemaOut, _) = await Cli.RunAsync(["--schema"]);
        Assert.Equal(0, schemaCode);
        Assert.Contains("idx_messages_account_thread", schemaOut);
        Assert.Contains("special_use", schemaOut);
    }

    [Fact]
    public async Task SchemaMigration_V6ToV7_AddsSnapshotColumn_PreservesAllTables_AndRefusedOnNoMigratePaths()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        // Build a genuine v6 database, then strip it back to the v6 plan_messages shape.
        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
            store.ApplyUpdates(
                [new PendingStateUpdate("personal", AllFolder, 55, 1, 1, 1)],
                [MakePromoMessage("personal", "promo@shop.example", 1, gmMsgId: 1001, gmThreadId: 9001, uidValidity: 55)]);
            store.SetVerdict("promo@shop.example", "junk", "bulk", source: "agent");
        }
        TempDir.ExecSql(dbPath, """
            DROP TABLE plan_messages;
            CREATE TABLE plan_messages (
                plan_id TEXT NOT NULL, account TEXT NOT NULL, folder TEXT NOT NULL, uidvalidity INTEGER NOT NULL, uid INTEGER NOT NULL,
                message_key TEXT NOT NULL, sender_address TEXT NOT NULL, subject_hash TEXT NOT NULL, gm_thread_id TEXT,
                PRIMARY KEY (plan_id, account, folder, uidvalidity, uid)
            );
            CREATE INDEX idx_plan_messages_plan_account_sender ON plan_messages (plan_id, account, sender_address);
            INSERT INTO plans VALUES ('p-old', '2026-11-20T00:00:00Z', '{}', '{}', '[]');
            INSERT INTO plan_messages VALUES ('p-old', 'personal', '[Gmail]/All Mail', 55, 1, 'gm:1001', 'promo@shop.example', 'abc', '9001');
            INSERT INTO actions VALUES ('r-old', 'p-old', 'personal', '[Gmail]/All Mail', 55, 1, 'gm:1001', 'OttoZampe/junk-20261120-0000', '2026-11-20T00:00:00Z', 'applied');
            PRAGMA user_version = 6;
            """);

        SqliteConnection.ClearAllPools();
        var bytesBefore = File.ReadAllBytes(dbPath);

        // Read-only and agent paths refuse the v6 DB and leave it byte-identical.
        Assert.Throws<InvalidOperationException>(() => DatabaseQuery.LoadSummary(dbPath, new SummaryOptions()));
        Assert.Throws<InvalidOperationException>(() => new StateStore(dbPath, TextWriter.Null, allowMigrate: false));
        Func<string, string?> agentEnv = name => name switch { "OTTOZAMPE_AGENT" => "1", "OTTOZAMPE_HOME" => dir, _ => null };
        var (agentCode, _, agentErr) = await Cli.RunAsync(["--summary", "--format", "compact"], agentEnv);
        Assert.NotEqual(0, agentCode);
        Assert.Contains("not current", agentErr);
        SqliteConnection.ClearAllPools();
        Assert.Equal(bytesBefore, File.ReadAllBytes(dbPath));
        Assert.Equal(6L, TempDir.ScalarLong(dbPath, "PRAGMA user_version;"));

        var log = new StringWriter();
        using (var store = new StateStore(dbPath, log, allowMigrate: true))
        {
            var oldPlan = store.GetPlan("p-old");
            Assert.NotNull(oldPlan);
            Assert.Null(Assert.Single(oldPlan!.Messages).SnapshotLastUid);
        }

        Assert.Equal(7L, StateStore.CurrentSchemaVersion);
        Assert.Equal(7L, TempDir.ScalarLong(dbPath, "PRAGMA user_version;"));
        Assert.Contains("v6 -> v7", log.ToString());
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM folder_state;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM plans;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM plan_messages WHERE snapshot_last_uid IS NULL;"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'applied';"));

        var (schemaCode, schemaOut, _) = await Cli.RunAsync(["--schema"]);
        Assert.Equal(0, schemaCode);
        Assert.Contains("snapshot_last_uid", schemaOut);
    }

    [Fact]
    public async Task MigrationNotice_GoesToStderrOnWriteCommands()
    {
        using var tmp = new TempDir("pq");
        var cfgPath = WriteAccountsConfig(tmp.Path);
        CreateV2Database(tmp.Combine("state.db"));

        var (code, stdout, stderr) = await Cli.RunAsync(
            ["--set-verdict", "news@example.com", "keep", "--force", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false);

        Assert.Equal(0, code);
        Assert.Contains("Schema migrated (v2 -> v3)", stderr);
        Assert.DoesNotContain("Schema migrated", stdout);
    }
}
