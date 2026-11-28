using System.Text.Json;
using MailKit;
using Microsoft.Data.Sqlite;
using OttoZampe;
using Spectre.Console;

namespace OttoZampe.Tests;

public class PersistenceAndQueryTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ottozampe-pq-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }

    private static long ScalarLong(string dbPath, string sql)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Fact]
    public void SchemaMigration_CreatesMessagesAndVerdicts_ClearsFolderStateAndKeepsVerdicts()
    {
        var dir = CreateTempDir();
        try
        {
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
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM folder_state;"));

            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='messages';"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='view' AND name='messages_unique';"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='verdicts';"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_messages_sender_address';"));
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_messages_account';"));
            Assert.Equal(StateStore.CurrentSchemaVersion, ScalarLong(dbPath, "PRAGMA user_version;"));

            // Existing verdict survived and migrated to agent provenance with approved_by NULL.
            var qr = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT sender_address, verdict, source, approved_by, approved_at FROM verdicts");
            Assert.Single(qr.Rows);
            Assert.Equal("old@example.com", qr.Rows[0][0]);
            Assert.Equal("junk", qr.Rows[0][1]);
            Assert.Equal("agent", qr.Rows[0][2]);
            Assert.Null(qr.Rows[0][3]);
            Assert.Null(qr.Rows[0][4]);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Messages_WrittenInSameTransactionAsState_FailedReportOrCommitWritesNothing()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var blockingFile = Path.Combine(dir, "not-a-dir");
            File.WriteAllText(blockingFile, "block");

            var msg1 = new ScannedMessage("personal", "INBOX", 10, "Alice@Example.com", "Hello", new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero), "<mailto:u@ex>", "<list.ex>", FromDisplay: "Alice", UidValidity: 100);
            var msg2 = new ScannedMessage("personal", "INBOX", 11, "bob@example.com", "World", new DateTimeOffset(2026, 11, 21, 10, 0, 0, TimeSpan.Zero), null, null, UidValidity: 100);
            var update = new PendingStateUpdate("personal", "INBOX", 100, 10, 11, 2);

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                // 1) Report write fails -> neither folder_state nor messages is persisted.
                Assert.ThrowsAny<IOException>(() =>
                    Reporter.WriteReportAndCommit(
                        blockingFile,
                        DateTimeOffset.UtcNow,
                        [msg1, msg2],
                        [new FolderProgress("personal", "INBOX", 2, 2)],
                        store,
                        [update]));

                Assert.Null(store.Get("personal", "INBOX"));
                Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
            }

            // 2) Mid-transaction failure on second message rolls back BOTH folder_state and first message.
            using (var raw = new SqliteConnection($"Data Source={dbPath}"))
            {
                raw.Open();
                using var trig = raw.CreateCommand();
                trig.CommandText = """
                    CREATE TRIGGER fail_on_uid_11
                    BEFORE INSERT ON messages
                    WHEN NEW.uid = 11
                    BEGIN
                        SELECT RAISE(ABORT, 'simulated failure');
                    END;
                    """;
                trig.ExecuteNonQuery();
            }

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                Assert.Throws<SqliteException>(() => store.ApplyUpdates([update], [msg1, msg2]));
                Assert.Null(store.Get("personal", "INBOX"));
                Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
            }

            // Drop trigger and confirm successful commit writes both atomically.
            using (var raw = new SqliteConnection($"Data Source={dbPath}"))
            {
                raw.Open();
                using var drop = raw.CreateCommand();
                drop.CommandText = "DROP TRIGGER fail_on_uid_11;";
                drop.ExecuteNonQuery();
            }

            var reportsDir = Path.Combine(dir, "reports");
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var reportPath = Reporter.WriteReportAndCommit(
                    reportsDir,
                    new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero),
                    [msg1, msg2],
                    [new FolderProgress("personal", "INBOX", 2, 2)],
                    store,
                    [update]);

                Assert.True(File.Exists(reportPath));
                Assert.NotNull(store.Get("personal", "INBOX"));
                Assert.Equal(2L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Messages_InsertOrReplace_IsIdempotentOnReruns()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var t0 = new DateTimeOffset(2026, 11, 20, 8, 30, 0, TimeSpan.FromHours(2));
            var msgV1 = new ScannedMessage("p", "inbox", 5, "News@Example.COM", "Initial Subject", t0, null, null, GmailMessageId: 9001, FromDisplay: "News", UidValidity: 77, GmailLabels: ["\\Inbox"]);
            var msgV2 = msgV1 with { Subject = "Updated Subject", ListUnsubscribe = "<mailto:unsub@example.com>", GmailLabels = ["\\Inbox", "\\Important"] };
            var update = new PendingStateUpdate("p", "INBOX", 77, 5, 5, 1);

            using var store = new StateStore(dbPath, TextWriter.Null);
            store.ApplyUpdates([update], [msgV1]);
            store.ApplyUpdates([update], [msgV2]);

            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));

            using var conn = DatabaseQuery.OpenReadOnlyConnection(dbPath);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT folder, message_key, sender_address, sender_display, subject, date, has_list_unsubscribe, labels FROM messages;";
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal("INBOX", reader.GetString(0));
            Assert.Equal("9001", reader.GetString(1));
            Assert.Equal("news@example.com", reader.GetString(2));
            Assert.Equal("News", reader.GetString(3));
            Assert.Equal("Updated Subject", reader.GetString(4));
            Assert.Equal("2026-11-20T06:30:00Z", reader.GetString(5));
            Assert.Equal(1L, reader.GetInt64(6));
            Assert.Contains("\\Important", reader.GetString(7));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Messages_UidValidityReset_DeletesOnlyAffectedAccountAndFolder()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var t0 = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

            using var store = new StateStore(dbPath, TextWriter.Null);
            store.ApplyUpdates(
                [
                    new PendingStateUpdate("personal", "INBOX", 100, 1, 2, 2),
                    new PendingStateUpdate("personal", "Archive", 100, 1, 1, 1),
                    new PendingStateUpdate("work", "INBOX", 100, 1, 1, 1)
                ],
                [
                    new ScannedMessage("personal", "INBOX", 1, "old1@ex.com", "Old 1", t0, null, null, UidValidity: 100),
                    new ScannedMessage("personal", "INBOX", 2, "old2@ex.com", "Old 2", t0, null, null, UidValidity: 100),
                    new ScannedMessage("personal", "Archive", 1, "arch@ex.com", "Keep Archive", t0, null, null, UidValidity: 100),
                    new ScannedMessage("work", "INBOX", 1, "work@ex.com", "Keep Work", t0, null, null, UidValidity: 100)
                ]);

            Assert.Equal(4L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));

            // UIDVALIDITY changes on personal/INBOX from 100 -> 200 with one new message.
            store.ApplyUpdates(
                [new PendingStateUpdate("personal", "INBOX", 200, 1, 1, 1)],
                [new ScannedMessage("personal", "INBOX", 1, "new@ex.com", "New after reset", t0, null, null, UidValidity: 200)]);

            Assert.Equal(3L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages WHERE account='personal' AND folder='INBOX' AND uidvalidity=100;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages WHERE account='personal' AND folder='INBOX' AND uidvalidity=200;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages WHERE account='personal' AND folder='Archive';"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages WHERE account='work' AND folder='INBOX';"));

            // Explicit reset-only update (e.g. backfill encountering UIDVALIDITY change) clears rows.
            store.ApplyUpdates([new PendingStateUpdate("work", "INBOX", 300, 0, 0, 0, IsReset: true)]);
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages WHERE account='work' AND folder='INBOX';"));
            Assert.Equal(2L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Messages_StoresEveryFolderCopy_MessagesUniqueDedupesAtReadTimeAndSurvivesUidValidityReset()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var t0 = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

            using var store = new StateStore(dbPath, TextWriter.Null);
            // Run 1: INBOX copy
            store.ApplyUpdates(
                [new PendingStateUpdate("personal", "INBOX", 10, 10, 11, 2)],
                [
                    new ScannedMessage("personal", "INBOX", 10, "promo@shop.com", "Deal", t0, "<mailto:u@shop.com>", null, GmailMessageId: 555001, UidValidity: 10),
                    new ScannedMessage("personal", "INBOX", 11, "bare@shop.com", "No key 1", t0, null, null, UidValidity: 10)
                ]);

            // Run 2: [Gmail]/All Mail copy of same message_key + another message + different account with same message_key
            store.ApplyUpdates(
                [
                    new PendingStateUpdate("personal", "[Gmail]/All Mail", 20, 990, 992, 3),
                    new PendingStateUpdate("work", "INBOX", 30, 1, 1, 1)
                ],
                [
                    new ScannedMessage("personal", "[Gmail]/All Mail", 990, "promo@shop.com", "Deal", t0, "<mailto:u@shop.com>", null, GmailMessageId: 555001, UidValidity: 20),
                    new ScannedMessage("personal", "[Gmail]/All Mail", 991, "other@shop.com", "Only in All", t0, null, null, GmailMessageId: 555002, UidValidity: 20),
                    new ScannedMessage("personal", "[Gmail]/All Mail", 992, "bare@shop.com", "No key 2", t0, null, null, UidValidity: 20),
                    new ScannedMessage("work", "INBOX", 1, "promo@shop.com", "Deal on work", t0, "<mailto:u@shop.com>", null, GmailMessageId: 555001, UidValidity: 30)
                ]);

            // Raw table stores every folder copy (6 rows); messages_unique collapses duplicate 555001 on personal -> 5 rows.
            Assert.Equal(6L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
            Assert.Equal(5L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages_unique;"));

            // Deterministic earliest folder chosen for personal/555001 ('INBOX' < '[Gmail]/All Mail' in ASCII: 'I'=73, '['=91).
            var qr = DatabaseQuery.ExecuteReadOnlyQuery(
                dbPath,
                "SELECT folder, uid FROM messages_unique WHERE account = 'personal' AND message_key = '555001'");
            Assert.Single(qr.Rows);
            Assert.Equal("INBOX", qr.Rows[0][0]);
            Assert.Equal(10L, qr.Rows[0][1]);

            // Summary uses messages_unique: promo@shop.com counted once on personal + once on work = 2 (never 3).
            var summary = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions());
            var promo = Assert.Single(summary.Senders, s => s.Sender == "promo@shop.com");
            Assert.Equal(2, promo.Count);

            // UIDVALIDITY reset on personal/INBOX deletes INBOX rows, but [Gmail]/All Mail copy survives in messages_unique!
            store.ApplyUpdates([new PendingStateUpdate("personal", "INBOX", 11, 0, 0, 0, IsReset: true)]);
            var afterReset = DatabaseQuery.ExecuteReadOnlyQuery(
                dbPath,
                "SELECT folder, uid FROM messages_unique WHERE account = 'personal' AND message_key = '555001'");
            Assert.Single(afterReset.Rows);
            Assert.Equal("[Gmail]/All Mail", afterReset.Rows[0][0]);
            Assert.Equal(990L, afterReset.Rows[0][1]);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void StateStore_WalMode_AllowsCommitWhileReadOnlyReaderIsOpen()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            using var store = new StateStore(dbPath, TextWriter.Null);
            store.ApplyUpdates(
                [new PendingStateUpdate("p", "INBOX", 1, 1, 1, 1)],
                [new ScannedMessage("p", "INBOX", 1, "a@ex.com", "Msg 1", DateTimeOffset.UtcNow, null, null, UidValidity: 1)]);

            // Verify WAL journal mode is persisted.
            using (var checkConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                checkConn.Open();
                using var cmd = checkConn.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode;";
                Assert.Equal("wal", cmd.ExecuteScalar()?.ToString()?.ToLowerInvariant());
            }

            // Hold an open read-only reader mid-iteration while writer commits a new batch.
            using var roConn = DatabaseQuery.OpenReadOnlyConnection(dbPath);
            using var roCmd = roConn.CreateCommand();
            roCmd.CommandText = "SELECT uid FROM messages;";
            using var reader = roCmd.ExecuteReader();
            Assert.True(reader.Read());

            var sw = System.Diagnostics.Stopwatch.StartNew();
            store.ApplyUpdates(
                [new PendingStateUpdate("p", "INBOX", 1, 2, 2, 1)],
                [new ScannedMessage("p", "INBOX", 2, "b@ex.com", "Msg 2", DateTimeOffset.UtcNow, null, null, UidValidity: 1)]);
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"WAL commit took too long while reader open: {sw.Elapsed}");
            Assert.Equal(2L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void SchemaMigration_OldMessagesSchemaVersion_DropsMessagesClearsFolderStateKeepsVerdictsAndPrintsRescanLine()
    {
        var dir = CreateTempDir();
        try
        {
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
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM folder_state;"));
            Assert.Null(store.Get("p", "INBOX"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));
            Assert.Equal(StateStore.CurrentSchemaVersion, ScalarLong(dbPath, "PRAGMA user_version;"));
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_messages_account';"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='view' AND name='messages_unique';"));
            // New columns exist on messages and verdicts
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages WHERE has_in_reply_to = 1 AND gm_thread_id IS NOT NULL;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts WHERE sender_address = 'a@ex.com' AND source = 'agent' AND approved_by IS NULL;"));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void ConversationRule_ExcludesListHeadersDistrustsSpoofedFromAndEvaluatesCrossBatchAtReadTime()
    {
        var t0 = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        var owners = new[] { "me@example.com" };

        var batch = new List<ScannedMessage>
        {
            // GitHub-style notification with References + List-Id -> NOT a conversation
            new("p", "All", 1, "notifications@github.com", "[repo] Issue #1", t0, "<mailto:unsub@github.com>", "<repo.github.com>", GmailThreadId: 500, References: "<issue1@github.com>"),
            // Mailing list reply with In-Reply-To + List-Id (same thread 500) -> NOT a conversation
            new("p", "All", 2, "dev@lists.example", "Re: Patch", t0.AddMinutes(1), null, "<dev.lists.example>", GmailThreadId: 500, InReplyTo: "<m0@lists.example>"),
            // Real personal reply -> IS a conversation
            new("p", "All", 3, "friend@example.com", "Re: Dinner", t0.AddMinutes(2), null, null, GmailThreadId: 600, InReplyTo: "<orig@example.com>"),
            // Spoofed own From with List-Unsubscribe -> NOT a conversation
            new("p", "All", 4, "me@example.com", "Spoofed newsletter", t0.AddMinutes(3), "<https://spam.example/unsub>", null, GmailThreadId: 700),
            // Spoofed own From in Spam/Junk-role folder -> NOT a conversation
            new("p", "[Gmail]/Spam", 5, "me@example.com", "You won a prize", t0.AddMinutes(4), null, null, GmailThreadId: 800, IsJunkFolder: true),
            // Legitimate own-sent in non-Junk folder without list headers -> IS a conversation
            new("p", "All", 6, "me@example.com", "Real note", t0.AddMinutes(5), null, null, GmailThreadId: 900)
        };

        var classified = ImapScanner.ClassifyConversations(batch, owners);
        Assert.False(classified[0].IsConversation); // GitHub notification
        Assert.False(classified[1].IsConversation); // Mailing list reply
        Assert.True(classified[2].IsConversation);  // Real reply
        Assert.False(classified[3].IsConversation); // Spoofed own From + List-Unsubscribe
        Assert.False(classified[4].IsConversation); // Spoofed own From in Junk folder
        Assert.True(classified[5].IsConversation);  // Real own-sent

        // Read-time evaluation across separate batches:
        // Batch 1 scans original email (no In-Reply-To yet, gm_thread_id=777, stored is_conversation=0).
        // Batch 2 scans reply later (has In-Reply-To, gm_thread_id=777).
        // --summary evaluates from stored signals and skips BOTH messages!
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var run1 = ImapScanner.ClassifyConversations(
                [
                    new ScannedMessage("p", "All", 10, "friend@example.com", "Weekend?", t0, null, null, GmailMessageId: 1001, GmailThreadId: 777, UidValidity: 1),
                    new ScannedMessage("p", "All", 11, "notifications@github.com", "[repo] PR #9", t0, "<mailto:unsub@gh>", "<repo.github.com>", GmailMessageId: 1002, GmailThreadId: 500, References: "<r@gh>", UidValidity: 1)
                ], owners);
                Assert.False(run1[0].IsConversation); // Not known to be a thread yet in run 1
                Assert.False(run1[1].IsConversation); // GitHub notification never a conversation
                store.ApplyUpdates([new PendingStateUpdate("p", "All", 1, 10, 11, 2)], run1);

                var run2 = ImapScanner.ClassifyConversations(
                [
                    new ScannedMessage("p", "All", 12, "friend@example.com", "Re: Weekend?", t0.AddHours(1), null, null, GmailMessageId: 1003, GmailThreadId: 777, InReplyTo: "<orig@ex>", UidValidity: 1)
                ], owners);
                Assert.True(run2[0].IsConversation);
                store.ApplyUpdates([new PendingStateUpdate("p", "All", 1, 12, 12, 1)], run2);
            }

            var summary = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions());
            Assert.Equal(2, summary.SkippedConversations);
            Assert.Equal(1, summary.TotalIncludedMessages);
            var remaining = Assert.Single(summary.Senders);
            Assert.Equal("notifications@github.com", remaining.Sender);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void GmailLabels_FetchRequestAndUtf7DecodingAndStorage()
    {
        var gmailReq = ImapScanner.BuildFetchRequest(includeGmailExtensions: true);
        Assert.True(gmailReq.Items.HasFlag(MessageSummaryItems.GMailLabels));

        var nonGmailReq = ImapScanner.BuildFetchRequest(includeGmailExtensions: false);
        Assert.False(nonGmailReq.Items.HasFlag(MessageSummaryItems.GMailLabels));

        // Pure modified UTF-7 decoder cases (RFC 3501 section 5.1.3)
        Assert.Equal("\\Important", ImapScanner.DecodeImapUtf7("\\Important"));
        Assert.Equal("\\Inbox", ImapScanner.DecodeImapUtf7("\\Inbox"));
        Assert.Equal("\\Sent", ImapScanner.DecodeImapUtf7("\\Sent"));
        Assert.Equal("CATEGORY_PROMOTIONS", ImapScanner.DecodeImapUtf7("CATEGORY_PROMOTIONS"));
        Assert.Equal("R&D", ImapScanner.DecodeImapUtf7("R&-D"));
        Assert.Equal("Caff\u00E8", ImapScanner.DecodeImapUtf7("Caff&AOg-"));
        Assert.Equal("\u65E5\u672C\u8A9E", ImapScanner.DecodeImapUtf7("&ZeVnLIqe-"));
        Assert.Equal("\uFFFC", ImapScanner.DecodeImapUtf7("&,,w-"));
        // Already-decoded Unicode and literal ampersands / pluses stay intact
        Assert.Equal("Caff\u00E8", ImapScanner.DecodeImapUtf7("Caff\u00E8"));
        Assert.Equal("A&B", ImapScanner.DecodeImapUtf7("A&B"));
        Assert.Equal("C++", ImapScanner.DecodeImapUtf7("C++"));

        var normalized = ImapScanner.NormalizeGmailLabels(["\\Inbox", "Caff&AOg-", "R&-D", "Caff&AOg-", "  "]);
        Assert.NotNull(normalized);
        Assert.Equal(["\\Inbox", "Caff\u00E8", "R&D"], normalized);

        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var t0 = new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);
            using var store = new StateStore(dbPath, TextWriter.Null);
            store.ApplyUpdates(
                [
                    new PendingStateUpdate("gmailAcc", "All", 1, 1, 1, 1),
                    new PendingStateUpdate("workAcc", "INBOX", 1, 1, 1, 1)
                ],
                [
                    new ScannedMessage("gmailAcc", "All", 1, "news@ex.com", "Subj", t0, null, null, UidValidity: 1, GmailLabels: normalized),
                    new ScannedMessage("workAcc", "INBOX", 1, "work@ex.com", "Subj", t0, null, null, UidValidity: 1, GmailLabels: null)
                ]);

            // Non-Gmail stores NULL
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages WHERE account='workAcc' AND labels IS NULL;"));

            // Gmail labels stored as JSON array queryable with json_each
            var labelQuery = DatabaseQuery.ExecuteReadOnlyQuery(
                dbPath,
                "SELECT j.value AS label, COUNT(*) AS cnt FROM messages m, json_each(m.labels) j WHERE m.labels IS NOT NULL GROUP BY j.value ORDER BY label");
            Assert.Equal(3, labelQuery.Rows.Count);
            Assert.Equal("Caff\u00E8", labelQuery.Rows[0][0]);
            Assert.Equal("R&D", labelQuery.Rows[1][0]);
            Assert.Equal("\\Inbox", labelQuery.Rows[2][0]);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Summary_AggregatesAcrossAccountsAndRuns_AppliesFiltersAndLabelsSeen()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                // Run 1: personal + work
                store.ApplyUpdates(
                    [
                        new PendingStateUpdate("personal", "[Gmail]/All Mail", 1, 1, 4, 4),
                        new PendingStateUpdate("work", "INBOX", 2, 1, 2, 2)
                    ],
                    [
                        new ScannedMessage("personal", "[Gmail]/All Mail", 1, "News@Ex.com", "Newsletter Issue 1", new DateTimeOffset(2026, 1, 10, 9, 0, 0, TimeSpan.Zero), "<mailto:u@ex.com>", null, UidValidity: 1, GmailLabels: ["\\Inbox", "CATEGORY_PROMOTIONS"]),
                        new ScannedMessage("personal", "[Gmail]/All Mail", 2, "news@ex.com", "Newsletter Issue 2 - " + new string('x', 80), new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero), null, null, UidValidity: 1, GmailLabels: ["\\Inbox", "CATEGORY_PROMOTIONS"]),
                        new ScannedMessage("personal", "[Gmail]/All Mail", 3, "friend@ex.com", "Re: Dinner", new DateTimeOffset(2026, 11, 21, 9, 0, 0, TimeSpan.Zero), null, null, UidValidity: 1, GmailLabels: ["\\Inbox", "\\Important"], IsConversation: true),
                        new ScannedMessage("personal", "[Gmail]/All Mail", 4, "alerts@bank.com", "Statement ready", new DateTimeOffset(2026, 11, 26, 15, 0, 0, TimeSpan.Zero), null, null, UidValidity: 1, GmailLabels: ["\\Important"]),
                        new ScannedMessage("work", "INBOX", 1, "news@ex.com", "Newsletter Issue 3", new DateTimeOffset(2026, 11, 25, 9, 0, 0, TimeSpan.Zero), "<mailto:u@ex.com>", null, UidValidity: 2, GmailLabels: null),
                        new ScannedMessage("work", "INBOX", 2, "hr@corp.com", "Policy update", new DateTimeOffset(2026, 11, 24, 9, 0, 0, TimeSpan.Zero), null, null, UidValidity: 2, GmailLabels: null)
                    ]);

                // Run 2: older backfill on personal
                store.ApplyUpdates(
                    [new PendingStateUpdate("personal", "[Gmail]/All Mail", 1, 0, 0, 0)],
                    [new ScannedMessage("personal", "[Gmail]/All Mail", 5, "news@ex.com", "Oldest Issue", new DateTimeOffset(2025, 12, 1, 9, 0, 0, TimeSpan.Zero), null, null, UidValidity: 1, GmailLabels: ["CATEGORY_PROMOTIONS"])]);

                store.SetVerdict("NEWS@EX.COM", "junk", "bulk promo");
                store.SetVerdict("alerts@bank.com", "keep");
            }

            // Default summary: excludes conversations, sorted by count desc
            var summary = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions());
            Assert.Equal(1, summary.SkippedConversations);
            Assert.Equal(6, summary.TotalIncludedMessages);
            Assert.Equal(3, summary.TotalMatchingSenders);
            Assert.Equal(2, summary.AccountTotals.Count);

            var top = summary.Senders[0];
            Assert.Equal("news@ex.com", top.Sender);
            Assert.Equal(4, top.Count);
            Assert.True(top.HasListUnsubscribe);
            Assert.Equal(["personal", "work"], top.Accounts);
            Assert.Equal("2025-12-01T09:00:00Z", top.FirstDate);
            Assert.Equal("2026-11-25T09:00:00Z", top.LastDate);
            Assert.Equal("junk", top.Verdict);
            Assert.Equal("bulk promo", top.Note);
            Assert.Equal(2, top.SampleSubjects.Count);
            Assert.Equal("Newsletter Issue 3", top.SampleSubjects[0]);
            Assert.Equal(60, top.SampleSubjects[1].Length);
            Assert.EndsWith("...", top.SampleSubjects[1]);
            Assert.Equal("CATEGORY_PROMOTIONS", top.TopLabels[0]);

            // Labels seen includes all labels observed on messages (including conversations)
            Assert.Contains(summary.LabelsSeen, l => l.Label == "\\Inbox" && l.Messages == 3);
            Assert.Contains(summary.LabelsSeen, l => l.Label == "CATEGORY_PROMOTIONS" && l.Messages == 3);
            Assert.Contains(summary.LabelsSeen, l => l.Label == "\\Important" && l.Messages == 2);

            // --sort recent puts alerts@bank.com (Nov 26) first
            var recent = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions(Sort: "recent"));
            Assert.Equal("alerts@bank.com", recent.Senders[0].Sender);

            // --unsub-only keeps only news@ex.com
            var unsub = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions(UnsubOnly: true));
            Assert.Single(unsub.Senders);
            Assert.Equal("news@ex.com", unsub.Senders[0].Sender);

            // --account work scopes to work account only
            var workOnly = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions(AccountFilter: "work"));
            Assert.Equal(2, workOnly.TotalIncludedMessages);
            Assert.Single(workOnly.AccountTotals);
            Assert.Equal("work", workOnly.AccountTotals[0].Account);

            // --verdict none shows only hr@corp.com
            var undecided = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions(VerdictFilter: "none"));
            Assert.Single(undecided.Senders);
            Assert.Equal("hr@corp.com", undecided.Senders[0].Sender);

            // --verdict keep shows only alerts@bank.com
            var kept = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions(VerdictFilter: "keep"));
            Assert.Single(kept.Senders);
            Assert.Equal("alerts@bank.com", kept.Senders[0].Sender);

            // --min-count 2 keeps only news@ex.com
            var minCount = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions(MinCount: 2));
            Assert.Single(minCount.Senders);

            // --include-conversations includes friend@ex.com
            var withConv = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions(IncludeConversations: true));
            Assert.Equal(0, withConv.SkippedConversations);
            Assert.Equal(4, withConv.TotalMatchingSenders);
            Assert.Contains(withConv.Senders, s => s.Sender == "friend@ex.com");
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void SummaryFormats_HandleHostileSubjectsWithPipesNewlinesQuotesAndMarkup()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var hostileSubject = "[red]Deal | 50% \"OFF\"[/]\r\nLine2 'quoted'\u202E";
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                store.ApplyUpdates(
                    [new PendingStateUpdate("p", "INBOX", 1, 1, 1, 1)],
                    [new ScannedMessage("p", "INBOX", 1, "bad@ex.com", hostileSubject, new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero), "<mailto:u@ex.com>", null, UidValidity: 1, GmailLabels: ["[bold]Lbl|1[/]"])]);
            }

            var summary = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions());

            // Compact: untrusted header on line 0, single line for sender on line 1, pipes neutralized, no raw newlines
            var compact = DatabaseQuery.FormatSummaryCompact(summary);
            var lines = compact.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
            Assert.Equal(DatabaseQuery.UntrustedCompactHeader, lines[0]);
            var firstLine = lines[1];
            var parts = firstLine.Split(" | ");
            Assert.Equal(8, parts.Length);
            Assert.Equal("bad@ex.com", parts[0]);
            Assert.Contains("\"OFF\"", parts[7]);
            Assert.Contains("'quoted'", parts[7]);
            Assert.DoesNotContain("\r", firstLine, StringComparison.Ordinal);
            Assert.DoesNotContain("\u202E", firstLine, StringComparison.Ordinal);

            // JSON: valid JSON envelope with untrusted marker and rows array
            var json = DatabaseQuery.FormatSummaryJson(summary);
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
            Assert.True(doc.RootElement.GetProperty("untrusted_email_data").GetBoolean());
            Assert.Equal(DatabaseQuery.UntrustedJsonNote, doc.RootElement.GetProperty("note").GetString());
            var rows = doc.RootElement.GetProperty("rows");
            Assert.Equal(JsonValueKind.Array, rows.ValueKind);
            Assert.Equal(1, rows.GetArrayLength());
            var item = rows[0];
            Assert.Equal("bad@ex.com", item.GetProperty("sender").GetString());
            Assert.Contains("\"OFF\"", item.GetProperty("sample_subjects")[0].GetString());

            // Spectre rich table + plain table do not throw on hostile markup
            var richOut = new StringWriter();
            var richConsole = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(richOut)
            });
            richConsole.Profile.Width = 160;
            var richUi = new ConsoleUi(richConsole, richConsole, plain: false);
            richUi.WriteDatabaseSummaryTable(summary);
            Assert.Contains("[red]Deal", richOut.ToString());
            Assert.Contains("Labels Seen", richOut.ToString());

            var plainOut = new StringWriter();
            var plainUi = new ConsoleUi(richConsole, richConsole, plain: true, plainOut: plainOut);
            plainUi.WriteDatabaseSummaryTable(summary);
            Assert.Contains("bad@ex.com", plainOut.ToString());
            Assert.Contains("Labels seen:", plainOut.ToString());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Theory]
    [InlineData("INSERT INTO verdicts VALUES ('a@b.com','keep',NULL,'2026-01-01T00:00:00Z','cli')")]
    [InlineData("UPDATE messages SET subject = 'x'")]
    [InlineData("DELETE FROM messages")]
    [InlineData("DROP TABLE messages")]
    [InlineData("SELECT 1; DROP TABLE messages")]
    [InlineData("SELECT 1 /* ; */ ; DROP TABLE messages")]
    [InlineData("SELECT 1; -- hidden\nDROP TABLE messages")]
    [InlineData("SELECT 1; /* hidden */ SELECT 2")]
    [InlineData("/* comment */ INSERT INTO verdicts VALUES ('a','keep',NULL,'2026','cli')")]
    [InlineData("-- comment\nDELETE FROM messages")]
    [InlineData("ATTACH DATABASE ':memory:' AS aux")]
    [InlineData("PRAGMA table_info(messages)")]
    [InlineData("VACUUM INTO 'out.db'")]
    [InlineData("SELECT 1 /* unclosed comment")]
    [InlineData("SELECT 'unclosed string")]
    [InlineData("   ")]
    public void ReadOnlyQuery_RejectsUnsafeOrMultiStatementSql(string sql)
    {
        Assert.Throws<ArgumentException>(() => DatabaseQuery.ValidateReadOnlySql(sql));
    }

    [Theory]
    [InlineData("SELECT COUNT(*) FROM messages")]
    [InlineData("  -- leading comment\nSELECT sender_address FROM messages;")]
    [InlineData("/* block */ WITH top AS (SELECT sender_address, COUNT(*) c FROM messages GROUP BY sender_address) SELECT * FROM top LIMIT 5; -- trailing")]
    [InlineData("SELECT subject FROM messages WHERE subject LIKE '%;%'")]
    [InlineData("SELECT replace(subject, 'a', 'b') FROM messages")]
    public void ReadOnlyQuery_AcceptsValidSelectAndWith(string sql)
    {
        var ex = Record.Exception(() => DatabaseQuery.ValidateReadOnlySql(sql));
        Assert.Null(ex);
    }

    [Fact]
    public void ReadOnlyQuery_EnforcesRowCapAndCellTruncation()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var longSubject = new string('A', 350);
            var msgs = Enumerable.Range(1, 25)
                .Select(i => new ScannedMessage(
                    "p",
                    "INBOX",
                    (uint)i,
                    $"s{i}@example.com",
                    i == 1 ? longSubject : $"Subj {i}",
                    new DateTimeOffset(2026, 11, 27, 10, 0, i, TimeSpan.Zero),
                    null,
                    null,
                    UidValidity: 1))
                .ToList();

            using (var store = new StateStore(dbPath, TextWriter.Null))
                store.ApplyUpdates([new PendingStateUpdate("p", "INBOX", 1, 1, 25, 25)], msgs);

            var result = DatabaseQuery.ExecuteReadOnlyQuery(
                dbPath,
                "SELECT uid, subject FROM messages ORDER BY uid ASC",
                maxRows: 10);

            Assert.Equal(10, result.Rows.Count);
            Assert.True(result.Truncated);
            Assert.Equal(10, result.RowCap);

            var firstSubject = Assert.IsType<string>(result.Rows[0][1]);
            Assert.Equal(200, firstSubject.Length);
            Assert.EndsWith("...", firstSubject);

            var compact = DatabaseQuery.FormatQueryCompact(result);
            Assert.StartsWith(DatabaseQuery.UntrustedCompactHeader, compact);
            Assert.Contains("truncated at 10 rows", compact);

            var json = DatabaseQuery.FormatQueryJson(result);
            using var doc = JsonDocument.Parse(json);
            Assert.True(doc.RootElement.GetProperty("untrusted_email_data").GetBoolean());
            Assert.Equal(DatabaseQuery.UntrustedJsonNote, doc.RootElement.GetProperty("note").GetString());
            Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
            var jsonRows = doc.RootElement.GetProperty("rows");
            Assert.Equal(10, jsonRows.GetArrayLength());
            Assert.Equal(200, jsonRows[0].GetProperty("subject").GetString()!.Length);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void ReadOnlyConnection_CannotWriteEvenIfValidationBypassed()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                // Initialize schema
            }

            using var readOnlyConn = DatabaseQuery.OpenReadOnlyConnection(dbPath);
            using var cmd = readOnlyConn.CreateCommand();
            cmd.CommandText = "INSERT INTO verdicts (sender_address, verdict, note, decided_at, source) VALUES ('x@ex.com', 'junk', NULL, '2026-11-27T00:00:00Z', 'bypass');";
            Assert.Throws<SqliteException>(() => cmd.ExecuteNonQuery());

            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void SetVerdict_ValidatesLowercasesUpsertsAndIsQueryable()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            using var store = new StateStore(dbPath, TextWriter.Null);

            Assert.Throws<ArgumentException>(() => store.SetVerdict("", "keep"));
            Assert.Throws<ArgumentException>(() => store.SetVerdict("a@ex.com", "spam"));
            Assert.Throws<ArgumentException>(() => store.SetVerdict("a@ex.com", ""));

            // Unknown sender rejected unless force=true.
            Assert.Throws<InvalidOperationException>(() => store.SetVerdict("alice@example.com", "unsure"));

            // Seed a message for alice@example.com; now setting verdict without force succeeds.
            store.ApplyUpdates(
                [new PendingStateUpdate("p", "INBOX", 1, 1, 1, 1)],
                [new ScannedMessage("p", "INBOX", 1, "Alice@Example.com", "Hi", DateTimeOffset.UtcNow, null, null, UidValidity: 1)]);

            var t1 = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.FromHours(1));
            var v1 = store.SetVerdict("  Alice@Example.COM ", "UNSURE", "check later", decidedAt: t1);
            Assert.Equal("alice@example.com", v1.SenderAddress);
            Assert.Equal("unsure", v1.Verdict);
            Assert.Equal("check later", v1.Note);
            Assert.Equal("2026-11-20T09:00:00Z", v1.DecidedAt);
            Assert.Equal("cli", v1.Source);

            var t2 = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
            var v2 = store.SetVerdict("alice@example.com", "keep", "confirmed", decidedAt: t2);
            Assert.Equal("keep", v2.Verdict);
            Assert.Equal("confirmed", v2.Note);
            Assert.Equal("2026-11-27T12:00:00Z", v2.DecidedAt);

            // Force allows unknown sender.
            var forced = store.SetVerdict("future@example.com", "junk", "pre-blocked", decidedAt: t2, force: true);
            Assert.Equal("future@example.com", forced.SenderAddress);

            var qr = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT sender_address, verdict, note, decided_at, source FROM verdicts ORDER BY sender_address");
            Assert.Equal(2, qr.Rows.Count);
            Assert.Equal("alice@example.com", qr.Rows[0][0]);
            Assert.Equal("keep", qr.Rows[0][1]);
            Assert.Equal("confirmed", qr.Rows[0][2]);
            Assert.Equal("2026-11-27T12:00:00Z", qr.Rows[0][3]);
            Assert.Equal("cli", qr.Rows[0][4]);
            Assert.Equal("future@example.com", qr.Rows[1][0]);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void SchemaPrinter_AndCliOptions_CoverNewCommandsAndFlags()
    {
        var schema = DatabaseQuery.RenderSchema();
        Assert.Contains("VIEW messages_unique", schema);
        Assert.Contains("TABLE messages", schema);
        Assert.Contains("has_in_reply_to", schema);
        Assert.Contains("gm_thread_id", schema);
        Assert.Contains("TABLE verdicts", schema);
        Assert.Contains("approved_by", schema);
        Assert.Contains("approved_at", schema);
        Assert.Contains("TABLE folder_state", schema);
        Assert.Contains("json_each", schema);
        Assert.Contains("SELECT", schema);

        var sum = CliOptions.Parse(["--summary", "--account", "personal", "--top", "10", "--min-count", "3", "--unsub-only", "--sort", "recent", "--verdict", "none", "--format", "compact", "--include-conversations"]);
        Assert.Null(sum.Error);
        Assert.True(sum.Summary);
        Assert.Equal("personal", sum.AccountFilter);
        Assert.Equal(10, sum.Top);
        Assert.Equal(3, sum.MinCount);
        Assert.True(sum.UnsubOnly);
        Assert.Equal("recent", sum.Sort);
        Assert.Equal("none", sum.VerdictFilter);
        Assert.Equal("compact", sum.Format);
        Assert.True(sum.IncludeConversations);

        var qry = CliOptions.Parse(["--query=-- leading comment\nSELECT 1", "--rows", "50", "--format", "json"]);
        Assert.Null(qry.Error);
        Assert.Equal("-- leading comment\nSELECT 1", qry.Query);
        Assert.Equal(50, qry.Rows);
        Assert.Equal("json", qry.Format);
        Assert.NotNull(CliOptions.Parse(["--query", "-- leading comment\nSELECT 1"]).Error);

        var sv = CliOptions.Parse(["--set-verdict", "a@b.com", "junk", "--note", "promo"]);
        Assert.Null(sv.Error);
        Assert.Equal("a@b.com", sv.SetVerdictAddress);
        Assert.Equal("junk", sv.SetVerdictValue);
        Assert.Equal("promo", sv.Note);

        Assert.NotNull(CliOptions.Parse(["--rows", "2001"]).Error);
        Assert.NotNull(CliOptions.Parse(["--rows", "0"]).Error);
        Assert.NotNull(CliOptions.Parse(["--query", "SELECT 1", "--format", "md"]).Error);
        Assert.NotNull(CliOptions.Parse(["--set-verdict", "only-address"]).Error);
        Assert.NotNull(CliOptions.Parse(["--verdict", "invalid"]).Error);
        Assert.NotNull(CliOptions.Parse(["--sort", "invalid"]).Error);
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
        var dir = CreateTempDir();
        try
        {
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

            Assert.Equal(2L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM folder_state;"));
            Assert.Equal(StateStore.CurrentSchemaVersion, ScalarLong(dbPath, "PRAGMA user_version;"));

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
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task SchemaVersion_RefusesFutureVersionAndNoMigratePaths_WithoutModifyingDatabase()
    {
        var dir = CreateTempDir();
        try
        {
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

            var outW = new StringWriter();
            var errW = new StringWriter();
            var codeSum = await CliDispatcher.RunAsync(["--summary", "--config", futureCfg], outW, errW, _ => null, isInputRedirected: true);
            Assert.Equal(1, codeSum);
            Assert.Contains("99", errW.ToString());

            var errQry = new StringWriter();
            var codeQry = await CliDispatcher.RunAsync(["--query", "SELECT 1", "--config", futureCfg], new StringWriter(), errQry, _ => null, isInputRedirected: true);
            Assert.Equal(1, codeQry);
            Assert.Contains("99", errQry.ToString());

            var errVer = new StringWriter();
            var codeVer = await CliDispatcher.RunAsync(["--set-verdict", "a@b.com", "junk", "--force", "--config", futureCfg], new StringWriter(), errVer, _ => null, isInputRedirected: false, isOutputRedirected: false, stdin: new StringReader("APPROVE 1\n"));
            Assert.Equal(1, codeVer);
            Assert.Contains("99", errVer.ToString());

            SqliteConnection.ClearAllPools();
            Assert.Equal(futureBytesBefore, File.ReadAllBytes(futureDb));
            Assert.Equal(99L, ScalarLong(futureDb, "PRAGMA user_version;"));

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

            var v2SumErr = new StringWriter();
            Assert.Equal(1, await CliDispatcher.RunAsync(["--summary", "--config", v2Cfg], new StringWriter(), v2SumErr, _ => null, isInputRedirected: true));
            Assert.Contains("schema version", v2SumErr.ToString(), StringComparison.OrdinalIgnoreCase);

            var v2QryErr = new StringWriter();
            Assert.Equal(1, await CliDispatcher.RunAsync(["--query", "SELECT COUNT(*) FROM messages", "--config", v2Cfg], new StringWriter(), v2QryErr, _ => null, isInputRedirected: true));
            Assert.Contains("schema version", v2QryErr.ToString(), StringComparison.OrdinalIgnoreCase);

            var v2AgentVerErr = new StringWriter();
            Assert.Equal(CliDispatcher.AgentBlockedExitCode, await CliDispatcher.RunAsync(["--set-verdict", "news@example.com", "keep"], new StringWriter(), v2AgentVerErr, agentEnv, isInputRedirected: true));
            Assert.Contains("not allowed in agent mode", v2AgentVerErr.ToString(), StringComparison.OrdinalIgnoreCase);

            // --schema works without touching DB.
            var schemaOut = new StringWriter();
            Assert.Equal(0, await CliDispatcher.RunAsync(["--schema"], schemaOut, new StringWriter(), agentEnv, isInputRedirected: true));
            Assert.Contains("approved_by", schemaOut.ToString());

            // File is byte-for-byte unchanged (still v2, no WAL conversion, no ALTER TABLE).
            SqliteConnection.ClearAllPools();
            Assert.Equal(v2BytesBefore, File.ReadAllBytes(v2Db));
            Assert.Equal(2L, ScalarLong(v2Db, "PRAGMA user_version;"));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task VerdictProvenance_AgentAndHumanRules_NoteSanitizationAndCaps_AndSummaryDisplay()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var cfgPath = Path.Combine(dir, "accounts.json");
            var t0 = new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                store.ApplyUpdates(
                    [new PendingStateUpdate("p", "INBOX", 1, 1, 4, 4)],
                    [
                        new ScannedMessage("p", "INBOX", 1, "agent@ex.com", "Promo", t0, "<mailto:u@ex.com>", null, UidValidity: 1),
                        new ScannedMessage("p", "INBOX", 2, "human@ex.com", "Receipt", t0, null, null, UidValidity: 1),
                        new ScannedMessage("p", "INBOX", 3, "approved@ex.com", "Newsletter", t0, null, null, UidValidity: 1),
                        new ScannedMessage("p", "INBOX", 4, "legacycli@ex.com", "Notice", t0, null, null, UidValidity: 1)
                    ]);
            }

            Func<string, string?> agentEnv = name => name switch
            {
                "OTTOZAMPE_AGENT" => "1",
                "OTTOZAMPE_HOME" => dir,
                _ => null
            };
            Func<string, string?> humanEnv = _ => null;

            async Task<(int Code, string Out, string Err)> Run(string[] args, Func<string, string?> env, bool redirected = true, string? stdin = null)
            {
                var o = new StringWriter();
                var e = new StringWriter();
                var code = await CliDispatcher.RunAsync(
                    args, o, e, env,
                    isInputRedirected: redirected,
                    isOutputRedirected: redirected,
                    stdin: stdin is null ? null : new StringReader(stdin));
                return (code, o.ToString(), e.ToString());
            }

            // 1) --import-verdicts (without --approve) records source='agent', approved_by NULL, sanitizes note & caps stored=200.
            var tagA = new System.Text.Rune(0xE0041).ToString();
            var hostileLongNote = "Bad\u200B\u202E" + tagA + "\r\n" + new string('n', 250);
            var csv1Path = Path.Combine(dir, "batch1.csv");
            File.WriteAllText(csv1Path, $"sender_address,verdict,note\nagent@ex.com,junk,\"{hostileLongNote}\"\n");
            var (c1, out1, _) = await Run(["--import-verdicts", csv1Path, "--config", cfgPath], humanEnv);
            Assert.Equal(0, c1);
            Assert.Contains("proposals", out1, StringComparison.OrdinalIgnoreCase);

            var q1 = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT verdict, note, source, approved_by, approved_at FROM verdicts WHERE sender_address='agent@ex.com'");
            Assert.Single(q1.Rows);
            Assert.Equal("junk", q1.Rows[0][0]);
            var storedNote = Assert.IsType<string>(q1.Rows[0][1]);
            Assert.Equal(StateStore.MaxVerdictNoteLength, storedNote.Length);
            Assert.EndsWith("...", storedNote);
            Assert.DoesNotContain("\u200B", storedNote, StringComparison.Ordinal);
            Assert.DoesNotContain(tagA, storedNote, StringComparison.Ordinal);
            Assert.Equal("agent", q1.Rows[0][2]);
            Assert.Null(q1.Rows[0][3]);
            Assert.Null(q1.Rows[0][4]);

            // Re-importing updates an existing agent-proposed verdict.
            var csv1bPath = Path.Combine(dir, "batch1b.csv");
            File.WriteAllText(csv1bPath, "sender_address,verdict,note\nagent@ex.com,unsure,recheck\n");
            var (c1b, _, _) = await Run(["--import-verdicts", csv1bPath, "--config", cfgPath], humanEnv);
            Assert.Equal(0, c1b);

            // Agent mode rejects --set-verdict with exit code 2.
            var (agentSvCode, _, agentSvErr) = await Run(["--set-verdict", "agent@ex.com", "junk"], agentEnv);
            Assert.Equal(CliDispatcher.AgentBlockedExitCode, agentSvCode);
            Assert.Contains("not allowed in agent mode", agentSvErr, StringComparison.OrdinalIgnoreCase);

            // 2) Normal terminal --set-verdict records source='cli', approved_by='human', approved_at=now, sanitizes note (stored=200, echo=80), and can overwrite any row.
            var (c2, out2, _) = await Run(["--set-verdict", "human@ex.com", "keep", "--note", hostileLongNote, "--config", cfgPath], humanEnv, redirected: false);
            Assert.Equal(0, c2);
            var line2 = out2.Trim();
            Assert.StartsWith("Verdict set: human@ex.com -> keep (", line2);
            Assert.DoesNotContain("\u200B", line2, StringComparison.Ordinal);
            Assert.DoesNotContain("\u202E", line2, StringComparison.Ordinal);
            Assert.DoesNotContain(tagA, line2, StringComparison.Ordinal);
            var echoedNote = line2[(line2.IndexOf('(') + 1)..line2.LastIndexOf(')')];
            Assert.Equal(StateStore.MaxVerdictEchoNoteLength, echoedNote.Length);
            Assert.EndsWith("...", echoedNote);

            var q2 = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT source, approved_by, approved_at, note FROM verdicts WHERE sender_address='human@ex.com'");
            Assert.Equal("cli", q2.Rows[0][0]);
            Assert.Equal("human", q2.Rows[0][1]);
            Assert.NotNull(q2.Rows[0][2]);
            Assert.Equal(StateStore.MaxVerdictNoteLength, Assert.IsType<string>(q2.Rows[0][3]).Length);

            // Human can overwrite an agent-proposed row -> becomes human-approved.
            var (c2b, _, _) = await Run(["--set-verdict", "agent@ex.com", "junk", "--note", "human confirmed", "--config", cfgPath], humanEnv, redirected: false, stdin: "APPROVE 1\n");
            Assert.Equal(0, c2b);
            var q2b = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT source, approved_by, approved_at FROM verdicts WHERE sender_address='agent@ex.com'");
            Assert.Equal("cli", q2b.Rows[0][0]);
            Assert.Equal("human", q2b.Rows[0][1]);
            Assert.NotNull(q2b.Rows[0][2]);

            // 3) --import-verdicts without --overwrite-human protects: (a) source='cli' & approved_by='human', (b) source='agent' & approved_by='human', (c) source='cli' & approved_by=NULL.
            using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                raw.Open();
                using var cmd = raw.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO verdicts VALUES ('approved@ex.com', 'keep', 'ok', '2026-11-25T10:00:00Z', 'agent', 'human', '2026-11-25T11:00:00Z');
                    INSERT INTO verdicts VALUES ('legacycli@ex.com', 'keep', 'ok', '2026-11-25T10:00:00Z', 'cli', NULL, NULL);
                    """;
                cmd.ExecuteNonQuery();
            }

            var protectedCsvPath = Path.Combine(dir, "protected.csv");
            File.WriteAllText(protectedCsvPath, """
                sender_address,verdict,note
                human@ex.com,junk,try overwrite 1
                approved@ex.com,junk,try overwrite 2
                legacycli@ex.com,junk,try overwrite 3
                """);

            var (skipCode, skipOut, _) = await Run(["--import-verdicts", protectedCsvPath, "--config", cfgPath], humanEnv);
            Assert.Equal(0, skipCode);
            Assert.Contains("skipped (human-approved): 3", skipOut);

            foreach (var protectedAddr in new[] { "human@ex.com", "approved@ex.com", "legacycli@ex.com" })
            {
                var check = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, $"SELECT verdict FROM verdicts WHERE sender_address='{protectedAddr}'");
                Assert.Equal("keep", check.Rows[0][0]);
            }

            // Re-seed one agent-proposed verdict so --summary has both human-approved and agent-proposed rows.
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                store.ApplyUpdates(
                    [new PendingStateUpdate("p", "INBOX", 1, 5, 5, 1)],
                    [new ScannedMessage("p", "INBOX", 5, "proposed@ex.com", "Ad", t0, "<mailto:u@ex.com>", null, UidValidity: 1)]);
                store.SetVerdict("proposed@ex.com", "junk", "agent guess", source: "agent");
            }

            // 4) --summary displays junk(agent) vs junk across compact, md, plain, rich, and JSON + supports --verdict agent|human.
            var summary = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions());
            var compact = DatabaseQuery.FormatSummaryCompact(summary);
            Assert.Contains("proposed@ex.com | 1 | yes | p | 2026-11-25 | - | junk(agent) |", compact);
            Assert.Contains("agent@ex.com | 1 | yes | p | 2026-11-25 | - | junk |", compact);
            Assert.Contains("human@ex.com | 1 | no | p | 2026-11-25 | - | keep |", compact);

            var md = DatabaseQuery.FormatSummaryMarkdown(summary);
            Assert.Contains(@"junk\(agent\)", md);
            Assert.Contains("| human@ex.com | 1 | no | p | 2026-11-25 |  | keep |", md);

            var json = DatabaseQuery.FormatSummaryJson(summary);
            using (var doc = JsonDocument.Parse(json))
            {
                var rows = doc.RootElement.GetProperty("rows").EnumerateArray().ToList();
                var proposedRow = Assert.Single(rows, r => r.GetProperty("sender").GetString() == "proposed@ex.com");
                Assert.Equal("junk", proposedRow.GetProperty("verdict").GetString());
                Assert.Equal("agent", proposedRow.GetProperty("verdict_source").GetString());
                Assert.Equal(JsonValueKind.Null, proposedRow.GetProperty("approved_by").ValueKind);

                var humanRow = Assert.Single(rows, r => r.GetProperty("sender").GetString() == "human@ex.com");
                Assert.Equal("keep", humanRow.GetProperty("verdict").GetString());
                Assert.Equal("cli", humanRow.GetProperty("verdict_source").GetString());
                Assert.Equal("human", humanRow.GetProperty("approved_by").GetString());
            }

            var plainOut = new StringWriter();
            var dummyConsole = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(plainOut)
            });
            var plainUi = new ConsoleUi(dummyConsole, dummyConsole, plain: true, plainOut: plainOut);
            plainUi.WriteDatabaseSummaryTable(summary);
            Assert.Contains("junk(agent)", plainOut.ToString());

            var richOut = new StringWriter();
            var richConsole = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(richOut)
            });
            richConsole.Profile.Width = 160;
            var richUi = new ConsoleUi(richConsole, richConsole, plain: false);
            richUi.WriteDatabaseSummaryTable(summary);
            Assert.Contains("junk(agent)", richOut.ToString());

            var agentOnly = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions(VerdictFilter: "agent"));
            Assert.Contains(agentOnly.Senders, s => s.Sender == "proposed@ex.com");
            Assert.DoesNotContain(agentOnly.Senders, s => s.Sender == "human@ex.com");

            var humanOnly = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions(VerdictFilter: "human"));
            Assert.Contains(humanOnly.Senders, s => s.Sender == "human@ex.com");
            Assert.DoesNotContain(humanOnly.Senders, s => s.Sender == "proposed@ex.com");
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void ConversationPropagation_UpdatesStoredIsConversationAcrossRuns_SoSchemaQueryMatchesSummary()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var t0 = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);
            var owners = new[] { "me@example.com" };

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                // Run 1: lone message in thread 777 (stored is_conversation=0), list message in same thread,
                // same thread_id on a different account, and a regular newsletter.
                var run1 = ImapScanner.ClassifyConversations(
                [
                    new ScannedMessage("p", "All", 10, "friend@example.com", "Weekend?", t0, null, null, GmailMessageId: 1001, GmailThreadId: 777, UidValidity: 1),
                    new ScannedMessage("p", "All", 11, "list@example.com", "List msg", t0, null, "<list.example.com>", GmailMessageId: 1002, GmailThreadId: 777, UidValidity: 1),
                    new ScannedMessage("work", "All", 1, "colleague@work.com", "Same thread id", t0, null, null, GmailMessageId: 2001, GmailThreadId: 777, UidValidity: 1),
                    new ScannedMessage("p", "All", 12, "news@example.com", "Daily", t0, "<mailto:u@example.com>", null, GmailMessageId: 1003, GmailThreadId: 888, UidValidity: 1)
                ], owners);

                Assert.False(run1[0].IsConversation);
                store.ApplyUpdates(
                    [
                        new PendingStateUpdate("p", "All", 1, 10, 12, 3),
                        new PendingStateUpdate("work", "All", 1, 1, 1, 1)
                    ],
                    run1);

                Assert.Equal(0L, ScalarLong(dbPath, "SELECT is_conversation FROM messages WHERE account='p' AND uid=10;"));

                // Run 2: reply arrives in thread 777 on account 'p' -> flips uid=10 to is_conversation=1 in the same transaction.
                var run2 = ImapScanner.ClassifyConversations(
                [
                    new ScannedMessage("p", "All", 13, "friend@example.com", "Re: Weekend?", t0.AddHours(1), null, null, GmailMessageId: 1004, GmailThreadId: 777, InReplyTo: "<orig@ex>", UidValidity: 1)
                ], owners);
                Assert.True(run2[0].IsConversation);
                store.ApplyUpdates([new PendingStateUpdate("p", "All", 1, 13, 13, 1)], run2);

                // First message's stored flag is now 1; list message and other account remain 0.
                Assert.Equal(1L, ScalarLong(dbPath, "SELECT is_conversation FROM messages WHERE account='p' AND uid=10;"));
                Assert.Equal(0L, ScalarLong(dbPath, "SELECT is_conversation FROM messages WHERE account='p' AND uid=11;"));
                Assert.Equal(0L, ScalarLong(dbPath, "SELECT is_conversation FROM messages WHERE account='work' AND uid=1;"));

                // Run 3 (backfill order): older lone message arrives later in already-conversational thread 777 -> also flipped to 1.
                var run3 = ImapScanner.ClassifyConversations(
                [
                    new ScannedMessage("p", "All", 5, "friend@example.com", "Earlier?", t0.AddHours(-1), null, null, GmailMessageId: 1000, GmailThreadId: 777, UidValidity: 1)
                ], owners);
                Assert.False(run3[0].IsConversation);
                store.ApplyUpdates([new PendingStateUpdate("p", "All", 1, 5, 5, 1)], run3);
                Assert.Equal(1L, ScalarLong(dbPath, "SELECT is_conversation FROM messages WHERE account='p' AND uid=5;"));
            }

            // Example query #1 from --schema agrees with --summary!
            var schemaQuery = DatabaseQuery.ExecuteReadOnlyQuery(
                dbPath,
                """
                SELECT m.sender_address, COUNT(*) AS cnt, MAX(m.has_list_unsubscribe) AS unsub, COALESCE(v.verdict, '-') AS verdict
                FROM messages_unique m
                LEFT JOIN verdicts v ON v.sender_address = m.sender_address
                WHERE m.is_conversation = 0
                GROUP BY m.sender_address
                ORDER BY m.sender_address ASC
                """);
            var summary = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions());

            var querySenders = schemaQuery.Rows
                .Select(r => (Sender: (string)r[0]!, Count: Convert.ToInt32(r[1])))
                .ToList();
            var summarySenders = summary.Senders
                .OrderBy(s => s.Sender, StringComparer.Ordinal)
                .Select(s => (s.Sender, s.Count))
                .ToList();

            Assert.Equal(summarySenders, querySenders);
            Assert.DoesNotContain(querySenders, s => s.Sender == "friend@example.com");
            Assert.Equal(3, querySenders.Count);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void SenderKeyConsistency_ZeroWidthAndLongAddresses_UseIdenticalKeyAcrossWriteVerdictAndSummary()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var t0 = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
            var zwAddr = "News\u200B@Example.COM";
            var bomDisplayAddr = "Promo Team <NEWS\uFEFF@example.com>";
            var over254Raw = new string('a', 260) + "@example.com";
            var expectedCapped = new string('a', StateStore.MaxSenderAddressLength);

            Assert.Equal("news@example.com", StateStore.NormalizeSenderAddress(zwAddr));
            Assert.Equal("news@example.com", StateStore.NormalizeSenderAddress(bomDisplayAddr));
            Assert.Equal(expectedCapped, StateStore.NormalizeSenderAddress(over254Raw));
            Assert.Equal(StateStore.MaxSenderAddressLength, StateStore.NormalizeSenderAddress(over254Raw).Length);

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                store.ApplyUpdates(
                    [new PendingStateUpdate("p", "INBOX", 1, 1, 3, 3)],
                    [
                        new ScannedMessage("p", "INBOX", 1, zwAddr, "Issue 1", t0, "<mailto:u@ex.com>", null, UidValidity: 1),
                        new ScannedMessage("p", "INBOX", 2, bomDisplayAddr, "Issue 2", t0.AddMinutes(1), null, null, UidValidity: 1),
                        new ScannedMessage("p", "INBOX", 3, over254Raw, "Long sender", t0.AddMinutes(2), null, null, UidValidity: 1)
                    ]);

                // Stored sender_address has zero-width/format chars stripped and long address hard-capped at 254.
                Assert.Equal(2L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages WHERE sender_address = 'news@example.com';"));
                Assert.Equal(1L, ScalarLong(dbPath, $"SELECT COUNT(*) FROM messages WHERE sender_address = '{expectedCapped}';"));

                // --set-verdict existence check works WITHOUT --force for both clean and zero-width variants, updating the same key.
                var v1 = store.SetVerdict("news@example.com", "junk", "first", source: "agent");
                Assert.Equal("news@example.com", v1.SenderAddress);

                var v2 = store.SetVerdict(zwAddr, "keep", "confirmed", source: "cli");
                Assert.Equal("news@example.com", v2.SenderAddress);
                Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts WHERE sender_address = 'news@example.com';"));

                // Long >254-char address also matches existence check without --force and links to summary.
                var vLong = store.SetVerdict(over254Raw, "junk", "overlong", source: "agent");
                Assert.Equal(expectedCapped, vLong.SenderAddress);
            }

            var summary = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions());
            var news = Assert.Single(summary.Senders, s => s.Sender == "news@example.com");
            Assert.Equal(2, news.Count);
            Assert.Equal("keep", news.Verdict);
            Assert.Equal("human", news.ApprovedBy);

            // Long sender (>120 chars) still matches its 254-char verdict in summary, while displayed truncated to 120 chars.
            var longRow = Assert.Single(summary.Senders, s => s.Sender.StartsWith("aaaa", StringComparison.Ordinal));
            Assert.Equal(DatabaseQuery.MaxSenderFieldLength, longRow.Sender.Length);
            Assert.Equal("junk", longRow.Verdict);
            Assert.Equal("agent", longRow.VerdictSource);
            Assert.Null(longRow.ApprovedBy);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void MessagesUniqueAndDedupe_CaseInsensitiveAccountAndSenderScopedMessageId_AndSinglePassConversationFilter()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var t0 = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);

            // 1. Same message across different account name casing + different Message-Id casing collapses to ONE.
            var msgCase1 = new ScannedMessage("Personal", "INBOX", 1, "News@Example.COM", "Weekly", t0, null, null, MessageId: "<Issue-42@Example.COM>", UidValidity: 10);
            var msgCase2 = new ScannedMessage("personal", "Archive", 2, "news@example.com", "Weekly", t0, null, null, MessageId: "<issue-42@example.com>", UidValidity: 20);

            // 2. Reused Message-Id from a DIFFERENT sender stays visible (both rows kept).
            var reusedSenderB = new ScannedMessage("personal", "INBOX", 3, "other@example.com", "Different sender same mid", t0, null, null, MessageId: "<issue-42@example.com>", UidValidity: 10);

            // Shared ComputeMessageKey normalizes Message-Id lowercase and includes sender.
            Assert.Equal(StateStore.ComputeMessageKey(msgCase1), StateStore.ComputeMessageKey(msgCase2));
            Assert.NotEqual(StateStore.ComputeMessageKey(msgCase1), StateStore.ComputeMessageKey(reusedSenderB));
            Assert.Equal("mid:news@example.com:<issue-42@example.com>", StateStore.ComputeMessageKey(msgCase1));

            // In-run dedupe agrees with messages_unique view: 3 messages -> 2 unique.
            var inRunDeduped = ImapScanner.DeduplicateMessages([msgCase1, msgCase2, reusedSenderB]);
            Assert.Equal(2, inRunDeduped.Count);
            Assert.Contains(inRunDeduped, m => StateStore.NormalizeSenderAddress(m.FromAddress) == "news@example.com");
            Assert.Contains(inRunDeduped, m => StateStore.NormalizeSenderAddress(m.FromAddress) == "other@example.com");

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                store.ApplyUpdates(
                    [
                        new PendingStateUpdate("Personal", "INBOX", 10, 1, 1, 1),
                        new PendingStateUpdate("personal", "Archive", 20, 2, 2, 1),
                        new PendingStateUpdate("personal", "INBOX", 10, 3, 3, 1)
                    ],
                    [msgCase1, msgCase2, reusedSenderB]);
            }

            // Raw messages table has all 3 rows; messages_unique collapses Personal/personal case difference to 2 rows while keeping reused Message-Id from other@example.com.
            Assert.Equal(3L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
            Assert.Equal(2L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages_unique;"));

            var summary = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions());
            Assert.Equal(2, summary.TotalIncludedMessages);
            var news = Assert.Single(summary.Senders, s => s.Sender == "news@example.com");
            Assert.Equal(1, news.Count);
            var other = Assert.Single(summary.Senders, s => s.Sender == "other@example.com");
            Assert.Equal(1, other.Count);

            // 3. Single-pass classification before dedupe: FilterClassifiedConversations preserves pre-classified IsConversation
            // even if the message carrying the thread signal was deduplicated away.
            var preClassified = new List<ScannedMessage>
            {
                new("p", "INBOX", 10, "friend@example.com", "Hi", t0, null, null, GmailMessageId: 100, GmailThreadId: 500, IsConversation: true),
                new("p", "INBOX", 11, "promo@shop.com", "Sale", t0, null, null, GmailMessageId: 101, GmailThreadId: 600, IsConversation: false)
            };
            var (kept, skipped) = ImapScanner.FilterClassifiedConversations(preClassified, includeConversations: false);
            Assert.Equal(1, skipped);
            Assert.Single(kept);
            Assert.Equal("promo@shop.com", kept[0].FromAddress);

            var (allKept, noneSkipped) = ImapScanner.FilterClassifiedConversations(preClassified, includeConversations: true);
            Assert.Equal(0, noneSkipped);
            Assert.Equal(2, allKept.Count);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }
}
