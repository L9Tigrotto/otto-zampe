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
    public void SchemaMigration_CreatesMessagesAndVerdicts_PreservesExistingFolderState()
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
                    """;
                cmd.ExecuteNonQuery();
            }

            using var store = new StateStore(dbPath, TextWriter.Null);
            var existing = store.Get("personal", "INBOX");
            Assert.NotNull(existing);
            Assert.Equal(42u, existing!.UidValidity);
            Assert.Equal(10u, existing.FirstUid);
            Assert.Equal(50u, existing.LastUid);
            Assert.Equal(41, existing.ScannedCount);

            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='messages';"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='verdicts';"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_messages_sender_address';"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_messages_account';"));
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
    public void Messages_CrossFolderDedupe_StoresSingleRowWithFirstSeenFolder()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var t0 = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

            var rawMessages = new List<ScannedMessage>
            {
                new("personal", "INBOX", 10, "promo@shop.com", "Deal", t0, "<mailto:u@shop.com>", null, GmailMessageId: 555001, UidValidity: 10),
                new("personal", "[Gmail]/All Mail", 990, "promo@shop.com", "Deal", t0, "<mailto:u@shop.com>", null, GmailMessageId: 555001, UidValidity: 20),
                new("personal", "[Gmail]/All Mail", 991, "other@shop.com", "Only in All", t0, null, null, GmailMessageId: 555002, UidValidity: 20)
            };

            var deduped = ImapScanner.DeduplicateMessages(rawMessages);
            Assert.Equal(2, deduped.Count);

            using var store = new StateStore(dbPath, TextWriter.Null);
            store.ApplyUpdates(
                [
                    new PendingStateUpdate("personal", "INBOX", 10, 10, 10, 1),
                    new PendingStateUpdate("personal", "[Gmail]/All Mail", 20, 990, 991, 2)
                ],
                deduped);

            Assert.Equal(2L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
            using var conn = DatabaseQuery.OpenReadOnlyConnection(dbPath);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT folder, uid FROM messages WHERE message_key = '555001';";
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal("INBOX", reader.GetString(0));
            Assert.Equal(10L, reader.GetInt64(1));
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

            // Compact: single line for the sender, pipes inside cells neutralized, no raw newlines, no markdown/backslashes
            var compact = DatabaseQuery.FormatSummaryCompact(summary);
            var firstLine = compact.Split('\n')[0].TrimEnd('\r');
            var parts = firstLine.Split(" | ");
            Assert.Equal(8, parts.Length);
            Assert.Equal("bad@ex.com", parts[0]);
            Assert.Contains("\"OFF\"", parts[7]);
            Assert.Contains("'quoted'", parts[7]);
            Assert.DoesNotContain("\r", firstLine, StringComparison.Ordinal);
            Assert.DoesNotContain("\u202E", firstLine, StringComparison.Ordinal);

            // JSON: valid JSON array with properly escaped quotes and strings
            var json = DatabaseQuery.FormatSummaryJson(summary);
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
            Assert.Equal(1, doc.RootElement.GetArrayLength());
            var item = doc.RootElement[0];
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
    [InlineData("SELECT load_extension('evil')")]
    [InlineData("SELECT \"load_extension\"('evil')")]
    [InlineData("SELECT [load_extension]('evil')")]
    [InlineData("WITH x AS (SELECT 1) DELETE FROM messages")]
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
            Assert.Contains("truncated at 10 rows", compact);

            var json = DatabaseQuery.FormatQueryJson(result);
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(10, doc.RootElement.GetArrayLength());
            Assert.Equal(200, doc.RootElement[0].GetProperty("subject").GetString()!.Length);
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

            var qr = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT sender_address, verdict, note, decided_at, source FROM verdicts");
            Assert.Single(qr.Rows);
            Assert.Equal("alice@example.com", qr.Rows[0][0]);
            Assert.Equal("keep", qr.Rows[0][1]);
            Assert.Equal("confirmed", qr.Rows[0][2]);
            Assert.Equal("2026-11-27T12:00:00Z", qr.Rows[0][3]);
            Assert.Equal("cli", qr.Rows[0][4]);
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
        Assert.Contains("TABLE messages", schema);
        Assert.Contains("TABLE verdicts", schema);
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

        var qry = CliOptions.Parse(["--query", "-- leading comment\nSELECT 1", "--rows", "50", "--format", "json"]);
        Assert.Null(qry.Error);
        Assert.Equal("-- leading comment\nSELECT 1", qry.Query);
        Assert.Equal(50, qry.Rows);
        Assert.Equal("json", qry.Format);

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
}
