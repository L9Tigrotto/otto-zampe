using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MailKit;
using Microsoft.Data.Sqlite;
using OttoZampe;
using Spectre.Console;

namespace OttoZampe.Tests;

public class CleanupTests
{
    private const string AllFolder = "[Gmail]/All Mail";
    private static readonly DateTimeOffset NowUtc = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset OldDate = NowUtc.AddDays(-60);
    private static readonly DateTimeOffset RecentDate = NowUtc.AddDays(-5);

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ottozampe-cleanup-{Guid.NewGuid():N}");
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
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private sealed class FakeCredentialStore(bool isAvailable = true) : ICredentialStore
    {
        private readonly Dictionary<string, StoredCredential> _entries = new(StringComparer.Ordinal);
        public bool IsAvailable { get; } = isAvailable;
        public StoredCredential? Get(string accountName) => _entries.TryGetValue(accountName, out var v) ? v : null;
        public void Set(string accountName, string password, string? binding = null) => _entries[accountName] = new StoredCredential(password, binding);
        public bool Delete(string accountName) => _entries.Remove(accountName);
    }

    private sealed class FakeMessageLabeler : IMessageLabeler
    {
        public uint LiveUidValidity { get; set; } = 100;
        public Dictionary<uint, LiveMessageMetadata> LiveMessages { get; } = [];
        public List<string> OpenedFolders { get; } = [];
        public List<string> CreatedLabels { get; } = [];
        public List<(IReadOnlyList<uint> Uids, string Label)> AddedBatches { get; } = [];
        public List<(IReadOnlyList<uint> Uids, string Label)> RemovedBatches { get; } = [];
        public int FetchCallCount { get; private set; }

        public Task<uint> OpenFolderReadWriteAsync(string folderName, CancellationToken cancellationToken = default)
        {
            OpenedFolders.Add(folderName);
            return Task.FromResult(LiveUidValidity);
        }

        public Task<IReadOnlyList<LiveMessageMetadata>> FetchMetadataAsync(
            IReadOnlyList<uint> uids,
            CancellationToken cancellationToken = default)
        {
            FetchCallCount++;
            var list = new List<LiveMessageMetadata>();
            foreach (var uid in uids)
            {
                if (LiveMessages.TryGetValue(uid, out var meta))
                    list.Add(meta);
            }
            return Task.FromResult<IReadOnlyList<LiveMessageMetadata>>(list);
        }

        public Task EnsureLabelExistsAsync(string labelName, CancellationToken cancellationToken = default)
        {
            CreatedLabels.Add(labelName);
            return Task.CompletedTask;
        }

        public Task AddLabelAsync(IReadOnlyList<uint> uids, string labelName, CancellationToken cancellationToken = default)
        {
            AddedBatches.Add((uids.ToList(), labelName));
            foreach (var uid in uids)
            {
                if (LiveMessages.TryGetValue(uid, out var meta)
                    && !meta.GmailLabels.Contains(labelName, StringComparer.OrdinalIgnoreCase))
                {
                    LiveMessages[uid] = meta with { GmailLabels = [.. meta.GmailLabels, labelName] };
                }
            }
            return Task.CompletedTask;
        }

        public Task RemoveLabelAsync(IReadOnlyList<uint> uids, string labelName, CancellationToken cancellationToken = default)
        {
            RemovedBatches.Add((uids.ToList(), labelName));
            foreach (var uid in uids)
            {
                if (LiveMessages.TryGetValue(uid, out var meta))
                {
                    var remaining = meta.GmailLabels
                        .Where(l => !string.Equals(l, labelName, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    LiveMessages[uid] = meta with { GmailLabels = remaining };
                }
            }
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static ScannedMessage MakePromoMessage(
        string account,
        string sender,
        uint uid,
        ulong? gmMsgId = null,
        ulong? gmThreadId = null,
        DateTimeOffset? date = null,
        string subject = "Weekly deals 50% off",
        string folder = AllFolder,
        uint uidValidity = 100,
        string? listUnsub = "<mailto:unsub@promo.example>",
        IReadOnlyList<string>? labels = null,
        bool isConversation = false,
        string? inReplyTo = null) =>
        new(
            Account: account,
            Folder: folder,
            Uid: uid,
            FromAddress: sender,
            Subject: subject,
            Date: date ?? OldDate,
            ListUnsubscribe: listUnsub,
            ListId: null,
            GmailMessageId: gmMsgId ?? (10_000UL + uid),
            GmailThreadId: gmThreadId ?? (20_000UL + uid),
            InReplyTo: inReplyTo,
            UidValidity: uidValidity,
            GmailLabels: labels ?? ["\\Inbox"],
            IsConversation: isConversation);

    private static string WriteAccountsConfig(string dir, string accountName = "personal", string username = "me@gmail.com")
    {
        var cfgPath = Path.Combine(dir, "accounts.json");
        File.WriteAllText(cfgPath, $$"""
            {
              "accounts": [
                {
                  "name": "{{accountName}}",
                  "provider": "gmail",
                  "username": "{{username}}",
                  "folders": ["all"]
                }
              ]
            }
            """);
        return cfgPath;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OttoZampe.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root (OttoZampe.slnx).");
    }

    [Fact]
    public void Policy_DefaultsExampleAndValidationErrors()
    {
        // Repo cleanup-policy.example.json must parse cleanly and match defaults.
        var examplePath = Path.Combine(FindRepoRoot(), "cleanup-policy.example.json");
        Assert.True(File.Exists(examplePath));
        var examplePolicy = CleanupPolicy.LoadOrDefault(examplePath);
        Assert.Equal(30, examplePolicy.MinAgeDays);
        Assert.Equal(5, examplePolicy.MinSenderMessages);
        Assert.Equal(0.80, examplePolicy.MinUnsubscribeShare);
        Assert.Equal(0.10, examplePolicy.MaxImportantShare);
        Assert.Equal(0, examplePolicy.MaxConversationMessages);
        Assert.Equal(0, examplePolicy.MaxTransactionalMessages);
        Assert.Empty(examplePolicy.ProtectedSenders);
        Assert.Contains("gov.it", examplePolicy.ProtectedDomains);
        Assert.Contains("bank", examplePolicy.ProtectedDomains);

        // Missing file falls back to Default.
        var dir = CreateTempDir();
        try
        {
            var missing = Path.Combine(dir, "cleanup-policy.json");
            Assert.Equal(CleanupPolicy.Default, CleanupPolicy.LoadOrDefault(missing));

            // Valid custom overrides.
            var custom = CleanupPolicy.Parse("""
                {
                  "min_age_days": 45,
                  "min_sender_messages": 10,
                  "min_unsubscribe_share": 0.9,
                  "max_important_share": 0.05,
                  "max_conversation_messages": 1,
                  "max_transactional_messages": 0,
                  "protected_domains": ["Custom.Org", "vault"],
                  "protected_senders": ["VIP@Example.com"]
                }
                """);
            Assert.Equal(45, custom.MinAgeDays);
            Assert.Equal(10, custom.MinSenderMessages);
            Assert.Equal(0.9, custom.MinUnsubscribeShare);
            Assert.Equal(0.05, custom.MaxImportantShare);
            Assert.Equal(1, custom.MaxConversationMessages);
            Assert.True(custom.IsProtectedSender("user@sub.custom.org"));
            Assert.True(custom.IsProtectedSender("alerts@myvaultmail.net"));
            Assert.True(custom.IsProtectedSender("vip@example.com"));

            // Strict validation rejections.
            string[] badJsons =
            [
                "",
                "[]",
                "{ invalid",
                """{ "unknown_key": 1 }""",
                """{ "min_age_days": 0 }""",
                """{ "min_age_days": -5 }""",
                """{ "min_age_days": "30" }""",
                """{ "min_sender_messages": 0 }""",
                """{ "min_unsubscribe_share": 1.5 }""",
                """{ "min_unsubscribe_share": -0.1 }""",
                """{ "max_important_share": 2.0 }""",
                """{ "max_conversation_messages": -1 }""",
                """{ "max_transactional_messages": -1 }""",
                """{ "protected_domains": "gov.it" }""",
                """{ "protected_domains": [""] }""",
                """{ "protected_domains": [123] }""",
                """{ "protected_senders": ["not-an-email"] }""",
                """{ "protected_senders": [null] }"""
            ];

            foreach (var bad in badJsons)
                Assert.Throws<InvalidOperationException>(() => CleanupPolicy.Parse(bad));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void SenderGateMatrix_EachRuleAloneBlocks_ProtectedSuffixAndSubstring_AndVerdictRules()
    {
        var policy = CleanupPolicy.Default with { ProtectedSenders = ["boss@shop.example"] };
        var agentJunk = new VerdictRecord("news@shop.example", "junk", null, "2026-11-01T00:00:00Z", "agent", null, null);
        var humanJunk = new VerdictRecord("news@shop.example", "junk", null, "2026-11-01T00:00:00Z", "cli", "human", "2026-11-01T00:00:00Z");
        var humanKeep = new VerdictRecord("news@shop.example", "keep", null, "2026-11-01T00:00:00Z", "cli", "human", "2026-11-01T00:00:00Z");
        var humanMixed = new VerdictRecord("news@shop.example", "mixed", null, "2026-11-01T00:00:00Z", "cli", "human", "2026-11-01T00:00:00Z");
        var humanUnsure = new VerdictRecord("news@shop.example", "unsure", null, "2026-11-01T00:00:00Z", "cli", "human", "2026-11-01T00:00:00Z");
        var agentUnsure = new VerdictRecord("news@shop.example", "unsure", null, "2026-11-01T00:00:00Z", "agent", null, null);

        var passingBase = new SenderGateMetrics("news@shop.example", 10, 9, 1, 0, 0, agentJunk);
        Assert.True(CleanupGate.EvaluateSender(passingBase, policy).Eligible);
        Assert.True(CleanupGate.EvaluateSender(passingBase with { Verdict = humanJunk }, policy).Eligible);

        // Unverdicted / non-junk agent verdict -> ineligible.
        Assert.False(CleanupGate.EvaluateSender(passingBase with { Verdict = null }, policy).Eligible);
        Assert.False(CleanupGate.EvaluateSender(passingBase with { Verdict = agentUnsure }, policy).Eligible);

        // Human keep/mixed/unsure -> blocked with human_verdict.
        foreach (var hv in new[] { humanKeep, humanMixed, humanUnsure })
        {
            var dec = CleanupGate.EvaluateSender(passingBase with { Verdict = hv }, policy);
            Assert.False(dec.Eligible);
            Assert.Equal([CleanupReasons.HumanVerdict], dec.Reasons);
        }

        // Each rule alone blocks with exact reason code.
        var few = CleanupGate.EvaluateSender(passingBase with { TotalMessages = 4, UnsubscribeMessages = 4, ImportantMessages = 0 }, policy);
        Assert.False(few.Eligible);
        Assert.Equal([CleanupReasons.FewMessages], few.Reasons);

        var tx = CleanupGate.EvaluateSender(passingBase with { TransactionalMessages = 1 }, policy);
        Assert.False(tx.Eligible);
        Assert.Equal([CleanupReasons.Transactional], tx.Reasons);

        var lowUnsub = CleanupGate.EvaluateSender(passingBase with { UnsubscribeMessages = 7 }, policy);
        Assert.False(lowUnsub.Eligible);
        Assert.Equal([CleanupReasons.LowUnsub], lowUnsub.Reasons);

        var conv = CleanupGate.EvaluateSender(passingBase with { ConversationMessages = 1 }, policy);
        Assert.False(conv.Eligible);
        Assert.Equal([CleanupReasons.Conversations], conv.Reasons);

        var imp = CleanupGate.EvaluateSender(passingBase with { ImportantMessages = 2 }, policy);
        Assert.False(imp.Eligible);
        Assert.Equal([CleanupReasons.Important], imp.Reasons);

        var exactProt = CleanupGate.EvaluateSender(passingBase with { SenderAddress = "boss@shop.example" }, policy);
        Assert.False(exactProt.Eligible);
        Assert.Equal([CleanupReasons.Protected], exactProt.Reasons);

        // Protected domain suffixes & substrings all block.
        string[] protectedAddresses =
        [
            "alerts@irs.gov",
            "pec@comune.pisa.gov.it",
            "info@mit.edu",
            "segreteria@unipi.it",
            "avvisi@inps.it",
            "fisco@agenziaentrate.gov.it",
            "servizi@poste.it",
            "service@mail.paypal.com",
            "noreply@paypal.it",
            "receipts@stripe.com",
            "help@revolut.com",
            "notify@wise.com",
            "clienti@intesasanpaolo.com",
            "info@ubibanca.it",
            "no-reply@accounts.google.com",
            "security@google.com",
            "noreply@steampowered.com",
            "promo@mybank.com",
            "promo@bancasella.it",
            "promo@bnlmail.it",
            "promo@unicreditgroup.eu",
            "promo@fineco.it"
        ];
        foreach (var addr in protectedAddresses)
        {
            var dec = CleanupGate.EvaluateSender(passingBase with { SenderAddress = addr }, policy);
            Assert.False(dec.Eligible, $"Expected '{addr}' to be protected.");
            Assert.Equal([CleanupReasons.Protected], dec.Reasons);
        }

        // Words containing "gov"/"edu" as non-TLD prefix are NOT falsely blocked by gov/edu suffix rules.
        Assert.False(policy.IsProtectedSender("news@governor.example.com"));
        Assert.False(policy.IsProtectedSender("news@education-deals.example.com"));
    }

    [Fact]
    public void SenderGate_HumanApprovedJunkOverridesStatisticalRules_NeverProtectedOrNonJunk()
    {
        var policy = CleanupPolicy.Default with { ProtectedSenders = ["vip@shop.example"] };
        var agentJunk = new VerdictRecord("news@shop.example", "junk", null, "2026-11-01T00:00:00Z", "agent", null, null);
        var unapprovedCliJunk = new VerdictRecord("news@shop.example", "junk", null, "2026-11-01T00:00:00Z", "cli", null, null);
        var humanJunk = new VerdictRecord("news@shop.example", "junk", null, "2026-11-01T00:00:00Z", "cli", "human", "2026-11-01T00:00:00Z");
        var humanKeep = new VerdictRecord("news@shop.example", "keep", null, "2026-11-01T00:00:00Z", "cli", "human", "2026-11-01T00:00:00Z");
        var humanMixed = new VerdictRecord("news@shop.example", "mixed", null, "2026-11-01T00:00:00Z", "cli", "human", "2026-11-01T00:00:00Z");
        var humanUnsure = new VerdictRecord("news@shop.example", "unsure", null, "2026-11-01T00:00:00Z", "cli", "human", "2026-11-01T00:00:00Z");

        var passingBase = new SenderGateMetrics("news@shop.example", 10, 9, 1, 0, 0, agentJunk);

        // Passing sender with human junk does not need an override.
        var humanPassing = CleanupGate.EvaluateSender(passingBase with { Verdict = humanJunk }, policy);
        Assert.True(humanPassing.Eligible);
        Assert.False(humanPassing.HumanOverride);
        Assert.Empty(humanPassing.Reasons);

        // Each statistical rule alone, plus all five together: agent junk blocked, human junk eligible with override.
        (SenderGateMetrics Metrics, string ExpectedAgentReason)[] failingCases =
        [
            (passingBase with { TotalMessages = 3, UnsubscribeMessages = 3, ImportantMessages = 0 }, CleanupReasons.FewMessages),
            (passingBase with { TransactionalMessages = 1 }, CleanupReasons.Transactional),
            (passingBase with { UnsubscribeMessages = 2 }, CleanupReasons.LowUnsub),
            (passingBase with { ImportantMessages = 5 }, CleanupReasons.Important),
            (passingBase with { ConversationMessages = 2 }, CleanupReasons.Conversations),
            (new SenderGateMetrics("news@shop.example", 2, 0, 2, 1, 1, agentJunk), CleanupReasons.FewMessages)
        ];

        foreach (var (metrics, expectedReason) in failingCases)
        {
            var agentDec = CleanupGate.EvaluateSender(metrics with { Verdict = agentJunk }, policy);
            Assert.False(agentDec.Eligible);
            Assert.False(agentDec.HumanOverride);
            Assert.Contains(expectedReason, agentDec.Reasons);

            // approved_by must be 'human', not merely source='cli' with approved_by=NULL.
            var unapprovedDec = CleanupGate.EvaluateSender(metrics with { Verdict = unapprovedCliJunk }, policy);
            Assert.False(unapprovedDec.Eligible);
            Assert.False(unapprovedDec.HumanOverride);

            var humanDec = CleanupGate.EvaluateSender(metrics with { Verdict = humanJunk }, policy);
            Assert.True(humanDec.Eligible);
            Assert.True(humanDec.HumanOverride);
            Assert.Empty(humanDec.Reasons);
        }

        // Protected domain and protected sender still block human-approved junk (and report only 'protected').
        foreach (var protectedAddr in new[] { "promo@paypal.com", "alerts@comune.pisa.gov.it", "promo@mybank.com", "vip@shop.example" })
        {
            var protHuman = CleanupGate.EvaluateSender(
                new SenderGateMetrics(protectedAddr, 2, 0, 2, 1, 1, humanJunk with { SenderAddress = protectedAddr }),
                policy);
            Assert.False(protHuman.Eligible);
            Assert.False(protHuman.HumanOverride);
            Assert.True(protHuman.IsJunkCandidate);
            Assert.Equal([CleanupReasons.Protected], protHuman.Reasons);
        }

        // Human keep/mixed/unsure still blocks.
        foreach (var hv in new[] { humanKeep, humanMixed, humanUnsure })
        {
            var dec = CleanupGate.EvaluateSender(passingBase with { Verdict = hv }, policy);
            Assert.False(dec.Eligible);
            Assert.False(dec.HumanOverride);
            Assert.Equal([CleanupReasons.HumanVerdict], dec.Reasons);
        }
    }

    [Fact]
    public void Plan_HumanJunkOverride_RespectsProtectedNoAllAndMessageRules_AndTagsPlanOutputs()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = new List<ScannedMessage>();
                uint uid = 1;

                // 1. Human-approved junk sender failing statistical rules (0% unsub, >10% important, has tx, conv, starred, too-recent, unsafe thread):
                //    Only the 2 clean old non-tx non-conv non-starred safe-thread messages must be eligible.
                msgs.Add(MakePromoMessage("gmail1", "override-mix@shop.example", uid++, listUnsub: null, labels: ["\\Inbox", "\\Important"], subject: "Clearance sale #1"));
                msgs.Add(MakePromoMessage("gmail1", "override-mix@shop.example", uid++, listUnsub: null, labels: ["\\Inbox", "\\Important"], subject: "Clearance sale #2"));
                msgs.Add(MakePromoMessage("gmail1", "override-mix@shop.example", uid++, listUnsub: null, subject: "Your invoice #999"));
                msgs.Add(MakePromoMessage("gmail1", "override-mix@shop.example", uid++, listUnsub: null, isConversation: true, subject: "Re: quick question"));
                msgs.Add(MakePromoMessage("gmail1", "override-mix@shop.example", uid++, listUnsub: null, labels: ["\\Inbox", "\\Starred"], subject: "Starred promo"));
                msgs.Add(MakePromoMessage("gmail1", "override-mix@shop.example", uid++, listUnsub: null, date: RecentDate, subject: "Recent promo"));
                msgs.Add(MakePromoMessage("gmail1", "override-mix@shop.example", uid++, listUnsub: null, gmThreadId: 77_777UL, subject: "Thread with other sender"));
                msgs.Add(MakePromoMessage("gmail1", "other@personal.example", uid++, listUnsub: null, gmThreadId: 77_777UL, folder: "INBOX", uidValidity: 200, subject: "Reply in thread"));

                // 2. Human-approved junk sender failing min_sender_messages (only 2 clean messages) -> eligible via override.
                msgs.Add(MakePromoMessage("gmail1", "override-few@shop.example", uid++, subject: "Small sender deal #1"));
                msgs.Add(MakePromoMessage("gmail1", "override-few@shop.example", uid++, subject: "Small sender deal #2"));

                // 3. Human-approved junk sender failing min_sender_messages where ALL messages are too recent -> skipped only as too_recent.
                msgs.Add(MakePromoMessage("gmail1", "override-recent@shop.example", uid++, date: RecentDate, subject: "Brand new #1"));
                msgs.Add(MakePromoMessage("gmail1", "override-recent@shop.example", uid++, date: RecentDate, subject: "Brand new #2"));

                // 4. Agent-proposed junk sender failing min_sender_messages + low_unsub -> blocked by statistical rules.
                msgs.Add(MakePromoMessage("gmail1", "agent-small@shop.example", uid++, listUnsub: null, subject: "Agent small #1"));
                msgs.Add(MakePromoMessage("gmail1", "agent-small@shop.example", uid++, listUnsub: null, subject: "Agent small #2"));

                // 5. Human-approved junk sender on protected domain failing stats -> blocked with ONLY 'protected'.
                msgs.Add(MakePromoMessage("gmail1", "promo@paypal.com", uid++, listUnsub: null, subject: "Protected promo #1"));
                msgs.Add(MakePromoMessage("gmail1", "promo@paypal.com", uid++, listUnsub: null, subject: "Protected promo #2"));

                // 6. Human-approved junk sender that already passes all statistical rules -> eligible, NOT tagged as override.
                for (int i = 0; i < 6; i++)
                    msgs.Add(MakePromoMessage("gmail1", "normal-pass@shop.example", uid++, subject: $"Regular newsletter #{i + 1}"));

                // 7. Human keep / mixed / unsure senders -> still blocked.
                foreach (var (addr, verdict) in new[]
                {
                    ("human-keep@shop.example", "keep"),
                    ("human-mixed@shop.example", "mixed"),
                    ("human-unsure@shop.example", "unsure")
                })
                {
                    for (int i = 0; i < 6; i++)
                        msgs.Add(MakePromoMessage("gmail1", addr, uid++, subject: $"{verdict} msg #{i + 1}"));
                }

                // 8. Account without Gmail all folder with a human-approved junk sender -> still refused with no_all_folder.
                for (int i = 0; i < 3; i++)
                    msgs.Add(MakePromoMessage("imaponly", "override-few@shop.example", uid++, folder: "INBOX", gmThreadId: null, gmMsgId: null, subject: $"No all #{i + 1}"));

                store.ApplyUpdates([new PendingStateUpdate("gmail1", AllFolder, 100, 1, uid, msgs.Count)], msgs);

                store.SetVerdict("override-mix@shop.example", "junk", "human approved", source: "cli");
                store.SetVerdict("override-few@shop.example", "junk", "human approved", source: "cli");
                store.SetVerdict("override-recent@shop.example", "junk", "human approved", source: "cli");
                store.SetVerdict("agent-small@shop.example", "junk", "agent proposal", source: "agent");
                store.SetVerdict("promo@paypal.com", "junk", "human approved", source: "cli");
                store.SetVerdict("normal-pass@shop.example", "junk", "human approved", source: "cli");
                store.SetVerdict("human-keep@shop.example", "keep", null, source: "cli");
                store.SetVerdict("human-mixed@shop.example", "mixed", null, source: "cli");
                store.SetVerdict("human-unsure@shop.example", "unsure", null, source: "cli");
            }

            var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            Assert.True(plan.Persisted);
            Assert.Equal(3, plan.TotalEligibleSenders);
            Assert.Equal(2, plan.TotalHumanOverrideSenders);
            Assert.Equal(10, plan.TotalEligibleMessages); // 6 normal-pass + 2 override-mix + 2 override-few

            var gmailAcc = Assert.Single(plan.Accounts, a => a.Account == "gmail1");
            Assert.False(gmailAcc.Refused);
            Assert.Equal(3, gmailAcc.TotalEligibleSenders);
            Assert.Equal(2, gmailAcc.HumanOverrideSenders);

            var mixRow = Assert.Single(gmailAcc.EligibleSenders, s => s.Sender == "override-mix@shop.example");
            Assert.True(mixRow.HumanOverride);
            Assert.Equal(2, mixRow.EligibleMessages);
            Assert.Equal(7, mixRow.TotalMessages);

            var fewRow = Assert.Single(gmailAcc.EligibleSenders, s => s.Sender == "override-few@shop.example");
            Assert.True(fewRow.HumanOverride);
            Assert.Equal(2, fewRow.EligibleMessages);

            var normalRow = Assert.Single(gmailAcc.EligibleSenders, s => s.Sender == "normal-pass@shop.example");
            Assert.False(normalRow.HumanOverride);
            Assert.Equal(6, normalRow.EligibleMessages);

            // Message-level rules excluded tx, conversation, starred, too_recent, and thread_unsafe for override-mix.
            Assert.Equal(1, gmailAcc.ExcludedMessagesByReason[CleanupReasons.TransactionalSubject]);
            Assert.Equal(1, gmailAcc.ExcludedMessagesByReason[CleanupReasons.Conversation]);
            Assert.Equal(1, gmailAcc.ExcludedMessagesByReason[CleanupReasons.Starred]);
            Assert.Equal(3, gmailAcc.ExcludedMessagesByReason[CleanupReasons.TooRecent]); // 1 override-mix + 2 override-recent
            Assert.Equal(1, gmailAcc.ExcludedMessagesByReason[CleanupReasons.ThreadUnsafe]);

            // Skipped senders accuracy for human-approved vs agent-proposed junk.
            var skippedRecent = Assert.Single(gmailAcc.SkippedSenders, s => s.Sender == "override-recent@shop.example");
            Assert.Equal([CleanupReasons.TooRecent], skippedRecent.Reasons);

            var skippedProt = Assert.Single(gmailAcc.SkippedSenders, s => s.Sender == "promo@paypal.com");
            Assert.Equal([CleanupReasons.Protected], skippedProt.Reasons);

            var skippedAgent = Assert.Single(gmailAcc.SkippedSenders, s => s.Sender == "agent-small@shop.example");
            Assert.Contains(CleanupReasons.FewMessages, skippedAgent.Reasons);
            Assert.Contains(CleanupReasons.LowUnsub, skippedAgent.Reasons);

            Assert.DoesNotContain(gmailAcc.EligibleSenders, s => s.Sender.StartsWith("human-", StringComparison.Ordinal));

            // imaponly still refused with no_all_folder even for human-approved junk.
            var imapAcc = Assert.Single(plan.Accounts, a => a.Account == "imaponly");
            Assert.True(imapAcc.Refused);
            var skippedNoAll = Assert.Single(imapAcc.SkippedSenders, s => s.Sender == "override-few@shop.example");
            Assert.Equal([CleanupReasons.NoAllFolder], skippedNoAll.Reasons);

            // Compact output tags override senders, does not tag non-override senders, and reports override count in totals.
            var compact = CleanupPlanner.FormatPlanCompact(plan);
            Assert.Contains("override-mix@shop.example (human) | 2 | 7 |", compact);
            Assert.Contains("override-few@shop.example (human) | 2 | 2 |", compact);
            Assert.Contains("normal-pass@shop.example | 6 | 6 |", compact);
            Assert.DoesNotContain("normal-pass@shop.example (human)", compact);
            Assert.Contains("Totals (gmail1): 10 eligible message(s) across 3 eligible sender(s) (2 via human override)", compact);
            Assert.Contains("Overall totals: 10 eligible message(s) across 3 eligible sender(s) (2 via human override)", compact);

            // Rich Spectre table output tags override senders and reports override count.
            var richOut = new StringWriter();
            var richConsole = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(richOut)
            });
            richConsole.Profile.Width = 220;
            var richUi = new ConsoleUi(richConsole, richConsole, plain: false);
            richUi.WritePlanTable(plan);
            var richText = richOut.ToString();
            Assert.Contains("override-mix@shop.example (human)", richText);
            Assert.Contains("override-few@shop.example (human)", richText);
            Assert.DoesNotContain("normal-pass@shop.example (human)", richText);
            Assert.Contains("(2 via human override)", richText);

            // JSON output exposes human_override and human_override_senders counts.
            var json = CleanupPlanner.FormatPlanJson(plan);
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(2, doc.RootElement.GetProperty("total_human_override_senders").GetInt32());
            var jsonGmail = doc.RootElement.GetProperty("accounts").EnumerateArray()
                .Single(a => a.GetProperty("account").GetString() == "gmail1");
            Assert.Equal(2, jsonGmail.GetProperty("human_override_senders").GetInt32());
            var jsonSenders = jsonGmail.GetProperty("eligible_senders").EnumerateArray().ToList();
            Assert.True(jsonSenders.Single(s => s.GetProperty("sender").GetString() == "override-mix@shop.example").GetProperty("human_override").GetBoolean());
            Assert.False(jsonSenders.Single(s => s.GetProperty("sender").GetString() == "normal-pass@shop.example").GetProperty("human_override").GetBoolean());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Plan_MessageRules_ThreadSafety_AllFolderPrecondition_SnapshotAndDeterminism()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = new List<ScannedMessage>();
                uint uid = 1;

                // Account 1 ("gmail1"): valid Gmail all folder.
                // Sender A: 10 messages total; 5 eligible, 5 excluded for distinct reasons.
                // 1-5: clean old messages (one has \Important -> still allowed at message level since share = 1/10 <= 0.10).
                for (int i = 0; i < 5; i++)
                {
                    msgs.Add(MakePromoMessage(
                        "gmail1", "promo@shop.example", uid++,
                        subject: $"Summer promo deal #{i + 1}",
                        labels: i == 0 ? ["\\Inbox", "\\Important"] : ["\\Inbox"]));
                }
                // 6: too recent
                msgs.Add(MakePromoMessage("gmail1", "promo@shop.example", uid++, date: RecentDate, subject: "Fresh promo"));
                // 7: \Starred
                msgs.Add(MakePromoMessage("gmail1", "promo@shop.example", uid++, labels: ["\\Inbox", "\\Starred"], subject: "Starred deal"));
                // 8: \Sent
                msgs.Add(MakePromoMessage("gmail1", "promo@shop.example", uid++, labels: ["\\Sent"], subject: "Sent promo"));
                // 9: \Drafts
                msgs.Add(MakePromoMessage("gmail1", "promo@shop.example", uid++, labels: ["\\Drafts"], subject: "Draft promo"));
                // 10: mixed-sender thread (thread 99999 also has another sender in INBOX copy!)
                msgs.Add(MakePromoMessage("gmail1", "promo@shop.example", uid++, gmThreadId: 99_999UL, subject: "Shared thread promo"));
                msgs.Add(MakePromoMessage("gmail1", "friend@personal.example", uid++, gmThreadId: 99_999UL, folder: "INBOX", uidValidity: 200, subject: "Hey check this out", listUnsub: null));

                // Sender B: 5 messages, all in a thread containing an owner-sent reply -> entire thread excluded -> skipped as thread_unsafe.
                for (int i = 0; i < 5; i++)
                    msgs.Add(MakePromoMessage("gmail1", "replied@shop.example", uid++, gmThreadId: 88_888UL, subject: $"Promo thread msg {i + 1}"));
                msgs.Add(MakePromoMessage("gmail1", "me@gmail.com", uid++, gmThreadId: 88_888UL, labels: ["\\Sent"], listUnsub: null, subject: "Re: Promo thread"));

                // Sender C: 5 messages, one transactional -> sender gate blocks with tx.
                for (int i = 0; i < 4; i++)
                    msgs.Add(MakePromoMessage("gmail1", "mixedtx@shop.example", uid++, subject: $"Big discount {i}"));
                msgs.Add(MakePromoMessage("gmail1", "mixedtx@shop.example", uid++, subject: "Your invoice #12345"));

                // Sender D: human keep verdict -> never eligible.
                for (int i = 0; i < 6; i++)
                    msgs.Add(MakePromoMessage("gmail1", "kept@shop.example", uid++, subject: $"Newsletter {i}"));

                // Account 2 ("imaponly"): only INBOX (no Gmail all folder) -> refused!
                for (int i = 0; i < 6; i++)
                    msgs.Add(MakePromoMessage("imaponly", "promo@shop.example", uid++, folder: "INBOX", gmThreadId: null, gmMsgId: null, subject: $"No all folder {i}"));

                store.ApplyUpdates([new PendingStateUpdate("gmail1", AllFolder, 100, 1, uid, msgs.Count)], msgs);

                store.SetVerdict("promo@shop.example", "junk", "promos", source: "agent");
                store.SetVerdict("replied@shop.example", "junk", "promos", source: "agent");
                store.SetVerdict("mixedtx@shop.example", "junk", "promos", source: "agent");
                store.SetVerdict("kept@shop.example", "keep", "human kept", source: "cli");
            }

            var owners = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["gmail1"] = new HashSet<string>(StringComparer.Ordinal) { "me@gmail.com" }
            };

            var plan1 = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc, owners);
            var plan2 = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc, owners);

            Assert.True(plan1.Persisted);
            Assert.NotNull(plan1.PlanId);
            Assert.False(plan1.AllAccountsRefused);

            // Determinism: identical structure, counts, senders, and suffix collision handled cleanly on second run.
            Assert.Equal(plan1.TotalEligibleMessages, plan2.TotalEligibleMessages);
            Assert.Equal(plan1.TotalEligibleSenders, plan2.TotalEligibleSenders);
            Assert.Equal(plan1.PlanId + "-2", plan2.PlanId);

            // gmail1 checks
            var gmailAcc = Assert.Single(plan1.Accounts, a => a.Account == "gmail1");
            Assert.False(gmailAcc.Refused);
            Assert.Equal(AllFolder, gmailAcc.AllFolder);
            var eligible = Assert.Single(gmailAcc.EligibleSenders);
            Assert.Equal("promo@shop.example", eligible.Sender);
            Assert.Equal(5, eligible.EligibleMessages);
            Assert.Equal(10, eligible.TotalMessages);
            Assert.Equal(3, eligible.SampleSubjects.Count);

            Assert.Equal(1, gmailAcc.ExcludedMessagesByReason[CleanupReasons.TooRecent]);
            Assert.Equal(1, gmailAcc.ExcludedMessagesByReason[CleanupReasons.Starred]);
            Assert.Equal(1, gmailAcc.ExcludedMessagesByReason[CleanupReasons.Sent]);
            Assert.Equal(1, gmailAcc.ExcludedMessagesByReason[CleanupReasons.Drafts]);
            Assert.Equal(6, gmailAcc.ExcludedMessagesByReason[CleanupReasons.ThreadUnsafe]); // 1 from promo + 5 from replied

            Assert.Contains(gmailAcc.SkippedSenders, s => s.Sender == "mixedtx@shop.example" && s.Reasons.Contains(CleanupReasons.Transactional));
            Assert.Contains(gmailAcc.SkippedSenders, s => s.Sender == "replied@shop.example" && s.Reasons.Contains(CleanupReasons.ThreadUnsafe));
            Assert.DoesNotContain(gmailAcc.EligibleSenders, s => s.Sender == "kept@shop.example");

            // imaponly refused
            var imapAcc = Assert.Single(plan1.Accounts, a => a.Account == "imaponly");
            Assert.True(imapAcc.Refused);
            Assert.Contains("all", imapAcc.RefusalReason!, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(imapAcc.SkippedSenders, s => s.Sender == "promo@shop.example" && s.Reasons.Contains(CleanupReasons.NoAllFolder));

            // Persisted snapshot in plans & plan_messages
            using (var store = new StateStore(dbPath, TextWriter.Null, allowMigrate: false))
            {
                var stored1 = store.GetPlan(plan1.PlanId!);
                var stored2 = store.GetPlan(plan2.PlanId!);
                Assert.NotNull(stored1);
                Assert.NotNull(stored2);
                Assert.Equal(5, stored1!.Messages.Count);
                Assert.All(stored1.Messages, m =>
                {
                    Assert.Equal("gmail1", m.Account);
                    Assert.Equal(AllFolder, m.Folder);
                    Assert.Equal(100u, m.UidValidity);
                    Assert.StartsWith("gm:", m.MessageKey);
                    Assert.Equal("promo@shop.example", m.SenderAddress);
                    Assert.Equal(64, m.SubjectHash.Length);
                    Assert.False(string.IsNullOrWhiteSpace(m.GmThreadId));
                });
                // Determinism of planned messages & hashes across runs.
                Assert.Equal(
                    stored1.Messages.Select(m => (m.Account, m.Folder, m.UidValidity, m.Uid, m.MessageKey, m.SubjectHash)),
                    stored2!.Messages.Select(m => (m.Account, m.Folder, m.UidValidity, m.Uid, m.MessageKey, m.SubjectHash)));
            }

            // Plan expiry check (>7 days expired, <=7 days valid)
            Assert.False(CleanupPlanner.IsPlanExpired(plan1.CreatedAt, NowUtc.AddDays(7)));
            Assert.True(CleanupPlanner.IsPlanExpired(plan1.CreatedAt, NowUtc.AddDays(7).AddSeconds(1)));

            // Account-scoped refusal returns all_accounts_refused=true and does not persist empty plan.
            var refusedOnly = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(AccountFilter: "imaponly"), NowUtc);
            Assert.True(refusedOnly.AllAccountsRefused);
            Assert.False(refusedOnly.Persisted);
            Assert.Null(refusedOnly.PlanId);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Apply_LiveChecks_BatchingOf500_Confirmation_DryRun_Idempotency_Expiry_AndUndo()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var cfgPath = WriteAccountsConfig(dir, "personal", "me@gmail.com");
            var account = ConfigLoader.Load(cfgPath)[0];
            var runLabel = CleanupRunner.FormatRunLabel(NowUtc);

            // Seed 6 messages for live-check matrix + 10 more for normal apply/undo.
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = new List<ScannedMessage>();
                for (uint u = 1; u <= 16; u++)
                    msgs.Add(MakePromoMessage("personal", "promo@shop.example", u, gmMsgId: 1000UL + u, gmThreadId: 5000UL + u));
                store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, 16, 16)], msgs);
                store.SetVerdict("promo@shop.example", "junk", "marketing", source: "agent");
            }

            var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            Assert.NotNull(plan.PlanId);
            Assert.Equal(16, plan.TotalEligibleMessages);

            // Build fake live state where UIDs 1..9 fail each distinct live check and UIDs 10..16 pass (incl. tool label on 16).
            FakeMessageLabeler BuildLiveFake(uint uidValidity = 100)
            {
                var fake = new FakeMessageLabeler { LiveUidValidity = uidValidity };
                // 1: message_key mismatch
                fake.LiveMessages[1] = new LiveMessageMetadata(1, 999_999UL, 5001UL, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"]);
                // 2: sender mismatch
                fake.LiveMessages[2] = new LiveMessageMetadata(2, 1002UL, 5002UL, "other@shop.example", OldDate, MessageFlags.None, ["\\Inbox"]);
                // 3: INTERNALDATE too recent (even though stored Date header was old!)
                fake.LiveMessages[3] = new LiveMessageMetadata(3, 1003UL, 5003UL, "promo@shop.example", RecentDate, MessageFlags.None, ["\\Inbox"]);
                // 4: starred/flagged
                fake.LiveMessages[4] = new LiveMessageMetadata(4, 1004UL, 5004UL, "promo@shop.example", OldDate, MessageFlags.Flagged, ["\\Inbox", "\\Starred"]);
                // 5: sent
                fake.LiveMessages[5] = new LiveMessageMetadata(5, 1005UL, 5005UL, "promo@shop.example", OldDate, MessageFlags.None, ["\\Sent"]);
                // 6: drafts
                fake.LiveMessages[6] = new LiveMessageMetadata(6, 1006UL, 5006UL, "promo@shop.example", OldDate, MessageFlags.Draft, ["\\Drafts"]);
                // 7: user-created label
                fake.LiveMessages[7] = new LiveMessageMetadata(7, 1007UL, 5007UL, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox", "Receipts"]);
                // 8: already carrying run label
                fake.LiveMessages[8] = new LiveMessageMetadata(8, 1008UL, 5008UL, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox", runLabel]);
                // 9: live thread id changed
                fake.LiveMessages[9] = new LiveMessageMetadata(9, 1009UL, 99999UL, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"]);
                // 10..15: clean passing
                for (uint u = 10; u <= 15; u++)
                    fake.LiveMessages[u] = new LiveMessageMetadata(u, 1000UL + u, 5000UL + u, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"]);
                // 16: clean passing with an older tool label (allowed!)
                fake.LiveMessages[16] = new LiveMessageMetadata(16, 1016UL, 5016UL, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox", "OttoZampe/junk-20260101-0000"]);
                return fake;
            }

            using var storeOpen = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

            // 1. Plan expired (>7 days) refused before touching IMAP.
            var expiredFake = BuildLiveFake();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CleanupRunner.ApplyAsync(
                    storeOpen, account, expiredFake,
                    new ApplyOptions(plan.PlanId!, "personal"),
                    _ => { }, _ => "LABEL 7",
                    nowUtc: NowUtc.AddDays(8), batchDelay: TimeSpan.Zero));
            Assert.Empty(expiredFake.OpenedFolders);

            // 2. UIDVALIDITY mismatch aborts everything with zero label creations and zero store calls.
            var badUidValFake = BuildLiveFake(uidValidity: 999);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CleanupRunner.ApplyAsync(
                    storeOpen, account, badUidValFake,
                    new ApplyOptions(plan.PlanId!, "personal"),
                    _ => { }, _ => "LABEL 7",
                    nowUtc: NowUtc, batchDelay: TimeSpan.Zero));
            Assert.Empty(badUidValFake.CreatedLabels);
            Assert.Empty(badUidValFake.AddedBatches);

            // 3. --dry-run runs fetches/checks, counts skips, creates NO label, makes ZERO store calls.
            var dryFake = BuildLiveFake();
            ApplyPreview? dryPreview = null;
            var dryRes = await CleanupRunner.ApplyAsync(
                storeOpen, account, dryFake,
                new ApplyOptions(plan.PlanId!, "personal", DryRun: true),
                p => dryPreview = p,
                _ => throw new InvalidOperationException("Dry-run must not prompt."),
                nowUtc: NowUtc, batchDelay: TimeSpan.Zero);
            Assert.True(dryRes.DryRun);
            Assert.Equal(7, dryRes.CandidateCount);
            Assert.Equal(0, dryRes.LabelledCount);
            Assert.True(dryFake.FetchCallCount > 0);
            Assert.Empty(dryFake.CreatedLabels);
            Assert.Empty(dryFake.AddedBatches);
            Assert.NotNull(dryPreview);
            Assert.Equal(1, dryPreview!.SkippedByReason[CleanupReasons.MessageKeyMismatch]);
            Assert.Equal(1, dryPreview.SkippedByReason[CleanupReasons.SenderMismatch]);
            Assert.Equal(1, dryPreview.SkippedByReason[CleanupReasons.TooRecent]);
            Assert.Equal(1, dryPreview.SkippedByReason[CleanupReasons.Starred]);
            Assert.Equal(1, dryPreview.SkippedByReason[CleanupReasons.Sent]);
            Assert.Equal(1, dryPreview.SkippedByReason[CleanupReasons.Drafts]);
            Assert.Equal(1, dryPreview.SkippedByReason[CleanupReasons.UserLabel]);
            Assert.Equal(1, dryPreview.SkippedByReason[CleanupReasons.AlreadyLabelled]);
            Assert.Equal(1, dryPreview.SkippedByReason[CleanupReasons.ThreadChanged]);
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM actions;"));

            // 4. Wrong confirmation token aborts with zero label creation and zero store calls.
            foreach (var badToken in new[] { "", "label 7", "LABEL 8", "YES", "LABEL 7 " })
            {
                var abortFake = BuildLiveFake();
                var abortRes = await CleanupRunner.ApplyAsync(
                    storeOpen, account, abortFake,
                    new ApplyOptions(plan.PlanId!, "personal"),
                    _ => { }, _ => badToken,
                    nowUtc: NowUtc, batchDelay: TimeSpan.Zero);
                Assert.True(abortRes.Aborted);
                Assert.Equal(0, abortRes.LabelledCount);
                Assert.Empty(abortFake.CreatedLabels);
                Assert.Empty(abortFake.AddedBatches);
            }

            // 5. Exact confirmation applies label, creates label ONCE, records actions.
            var applyFake = BuildLiveFake();
            var applyRes = await CleanupRunner.ApplyAsync(
                storeOpen, account, applyFake,
                new ApplyOptions(plan.PlanId!, "personal"),
                _ => { }, expected => expected,
                nowUtc: NowUtc, batchDelay: TimeSpan.Zero);
            Assert.False(applyRes.Aborted);
            Assert.NotNull(applyRes.RunId);
            Assert.Equal(runLabel, applyRes.Label);
            Assert.Equal(7, applyRes.LabelledCount);
            Assert.Single(applyFake.CreatedLabels, runLabel);
            Assert.Single(applyFake.AddedBatches);
            Assert.Equal(new uint[] { 10, 11, 12, 13, 14, 15, 16 }, applyFake.AddedBatches[0].Uids);
            Assert.Equal(7L, ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'applied';"));

            // 6. Idempotent second apply skips all already-recorded (actions) and already-labelled messages, making zero store calls.
            var secondRes = await CleanupRunner.ApplyAsync(
                storeOpen, account, applyFake,
                new ApplyOptions(plan.PlanId!, "personal"),
                _ => { }, _ => throw new InvalidOperationException("Nothing to label; must not prompt."),
                nowUtc: NowUtc, batchDelay: TimeSpan.Zero);
            Assert.Equal(0, secondRes.LabelledCount);
            Assert.Equal(7, secondRes.SkippedByReason[CleanupReasons.AlreadyApplied]);
            Assert.Equal(1, secondRes.SkippedByReason[CleanupReasons.AlreadyLabelled]);
            Assert.Single(applyFake.AddedBatches); // still 1 batch from first run

            // Also verify cross-minute idempotency via actions table (new run label timestamp still skips all 7 recorded messages).
            var laterFake = BuildLiveFake();
            laterFake.LiveMessages[8] = laterFake.LiveMessages[8] with { GmailLabels = ["\\Inbox", CleanupRunner.FormatRunLabel(NowUtc.AddMinutes(5))] };
            var thirdRes = await CleanupRunner.ApplyAsync(
                storeOpen, account, laterFake,
                new ApplyOptions(plan.PlanId!, "personal"),
                _ => { }, _ => throw new InvalidOperationException("Nothing to label; must not prompt."),
                nowUtc: NowUtc.AddMinutes(5), batchDelay: TimeSpan.Zero);
            Assert.Equal(0, thirdRes.LabelledCount);
            Assert.Equal(7, thirdRes.SkippedByReason[CleanupReasons.AlreadyApplied]);
            Assert.Empty(laterFake.AddedBatches);

            // 7. Undo verifies UIDVALIDITY (mismatch aborts), verifies message_key (mismatch skipped), requires UNDO <count>, removes label, marks undone.
            applyFake.LiveUidValidity = 999;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CleanupRunner.UndoAsync(
                    storeOpen, [account], (_, _) => Task.FromResult<IMessageLabeler>(applyFake),
                    new UndoOptions(applyRes.RunId!, "personal"),
                    _ => { }, expected => expected,
                    batchDelay: TimeSpan.Zero));
            applyFake.LiveUidValidity = 100;

            // Tamper UID 10's live message_key so undo skips it and only undoes 6.
            applyFake.LiveMessages[10] = applyFake.LiveMessages[10] with { GmailMessageId = 777_777UL };

            // Wrong undo token aborts without calling RemoveLabelAsync.
            var undoAbort = await CleanupRunner.UndoAsync(
                storeOpen, [account], (_, _) => Task.FromResult<IMessageLabeler>(applyFake),
                new UndoOptions(applyRes.RunId!, "personal"),
                _ => { }, _ => "UNDO 7",
                batchDelay: TimeSpan.Zero);
            Assert.True(undoAbort.AnyAborted);
            Assert.Empty(applyFake.RemovedBatches);

            // Exact token "UNDO 6" succeeds and marks the 6 actions undone.
            var undoOk = await CleanupRunner.UndoAsync(
                storeOpen, [account], (_, _) => Task.FromResult<IMessageLabeler>(applyFake),
                new UndoOptions(applyRes.RunId!, "personal"),
                _ => { }, expected => expected,
                batchDelay: TimeSpan.Zero);
            Assert.False(undoOk.AnyAborted);
            Assert.Equal(6, undoOk.TotalUndone);
            Assert.Equal(1, undoOk.Accounts[0].SkippedByReason[CleanupReasons.MessageKeyMismatch]);
            Assert.Single(applyFake.RemovedBatches);
            Assert.Equal(new uint[] { 11, 12, 13, 14, 15, 16 }, applyFake.RemovedBatches[0].Uids);
            Assert.Equal(6L, ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'undone';"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'applied';"));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Apply_BatchesIn500UidChunks_CreatesLabelOnce_AndRespectsSenderAndLimit()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var cfgPath = WriteAccountsConfig(dir, "personal", "me@gmail.com");
            var account = ConfigLoader.Load(cfgPath)[0];

            // 1250 messages from sender1 + 10 from sender2 -> test --sender + --limit, then full 1250 batching (500, 500, 250).
            const int totalS1 = 1250;
            var fake = new FakeMessageLabeler { LiveUidValidity = 42 };
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = new List<ScannedMessage>(totalS1 + 10);
                for (uint u = 1; u <= totalS1; u++)
                {
                    msgs.Add(MakePromoMessage("personal", "bulk@shop.example", u, gmMsgId: 100_000UL + u, gmThreadId: 200_000UL + u, uidValidity: 42));
                    fake.LiveMessages[u] = new LiveMessageMetadata(u, 100_000UL + u, 200_000UL + u, "bulk@shop.example", OldDate, MessageFlags.None, ["\\Inbox"]);
                }
                for (uint u = totalS1 + 1; u <= totalS1 + 10; u++)
                {
                    msgs.Add(MakePromoMessage("personal", "other@shop.example", u, gmMsgId: 100_000UL + u, gmThreadId: 200_000UL + u, uidValidity: 42));
                    fake.LiveMessages[u] = new LiveMessageMetadata(u, 100_000UL + u, 200_000UL + u, "other@shop.example", OldDate, MessageFlags.None, ["\\Inbox"]);
                }
                store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 42, 1, totalS1 + 10, msgs.Count)], msgs);
                store.SetVerdict("bulk@shop.example", "junk", null, source: "agent");
                store.SetVerdict("other@shop.example", "junk", null, source: "agent");
            }

            var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            using var openStore = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

            // --sender + --limit 4 on other@shop.example
            var limitedRes = await CleanupRunner.ApplyAsync(
                openStore, account, fake,
                new ApplyOptions(plan.PlanId!, "personal", SenderFilter: "other@shop.example", Limit: 4),
                _ => { }, expected => expected,
                nowUtc: NowUtc, batchDelay: TimeSpan.Zero);
            Assert.Equal(4, limitedRes.LabelledCount);
            Assert.Single(fake.CreatedLabels);
            Assert.Single(fake.AddedBatches);
            Assert.Equal(4, fake.AddedBatches[0].Uids.Count);

            // Reset tracking on fake for full 1250 batching test on bulk@shop.example
            fake.CreatedLabels.Clear();
            fake.AddedBatches.Clear();

            var batchRes = await CleanupRunner.ApplyAsync(
                openStore, account, fake,
                new ApplyOptions(plan.PlanId!, "personal", SenderFilter: "bulk@shop.example"),
                _ => { }, expected => expected,
                nowUtc: NowUtc.AddMinutes(1), batchDelay: TimeSpan.Zero);

            Assert.Equal(1250, batchRes.LabelledCount);
            Assert.Single(fake.CreatedLabels); // created ONCE before all batches!
            Assert.Equal(3, fake.AddedBatches.Count);
            Assert.Equal(500, fake.AddedBatches[0].Uids.Count);
            Assert.Equal(500, fake.AddedBatches[1].Uids.Count);
            Assert.Equal(250, fake.AddedBatches[2].Uids.Count);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Cli_ApplyAndUndo_RefuseNonInteractiveTty_EnforceEndpointBinding_AndRefuseAgentMode()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var cfgPath = WriteAccountsConfig(dir, "personal", "me@gmail.com");

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = Enumerable.Range(1, 6)
                    .Select(i => MakePromoMessage("personal", "promo@shop.example", (uint)i))
                    .ToList();
                store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, 6, 6)], msgs);
                store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
            }

            // Create plan via CLI
            var planOut = new StringWriter();
            var planErr = new StringWriter();
            var planCode = await CliDispatcher.RunAsync(
                ["--plan", "--format", "json", "--config", cfgPath],
                planOut, planErr, _ => null,
                isInputRedirected: true, isOutputRedirected: true, clock: () => NowUtc);
            Assert.Equal(0, planCode);
            using var planDoc = JsonDocument.Parse(planOut.ToString());
            var planId = planDoc.RootElement.GetProperty("plan_id").GetString()!;
            Assert.NotNull(planId);

            var credStore = new FakeCredentialStore(isAvailable: true);
            credStore.Set("personal", "app-pw-1234", "imap.gmail.com|993|me@gmail.com");

            var fake = new FakeMessageLabeler { LiveUidValidity = 100 };
            for (uint u = 1; u <= 6; u++)
                fake.LiveMessages[u] = new LiveMessageMetadata(u, 10_000UL + u, 20_000UL + u, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"]);

            // 1. Stdin redirected -> refused, zero store calls.
            var errStdin = new StringWriter();
            var codeStdin = await CliDispatcher.RunAsync(
                ["--apply", planId, "--account", "personal", "--config", cfgPath],
                new StringWriter(), errStdin, _ => null,
                isInputRedirected: true, isOutputRedirected: false,
                credentialStore: credStore, clock: () => NowUtc,
                labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero);
            Assert.Equal(1, codeStdin);
            Assert.Contains("Interactive terminal required", errStdin.ToString());
            Assert.Empty(fake.AddedBatches);

            // 2. Stdout redirected -> refused, zero store calls.
            var errStdout = new StringWriter();
            var codeStdout = await CliDispatcher.RunAsync(
                ["--apply", planId, "--account", "personal", "--config", cfgPath],
                new StringWriter(), errStdout, _ => null,
                isInputRedirected: false, isOutputRedirected: true,
                credentialStore: credStore, clock: () => NowUtc,
                labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero);
            Assert.Equal(1, codeStdout);
            Assert.Contains("Interactive terminal required", errStdout.ToString());
            Assert.Empty(fake.AddedBatches);

            // 3. Mismatched credential binding -> refused!
            var badCreds = new FakeCredentialStore(isAvailable: true);
            badCreds.Set("personal", "app-pw-1234", "evil.example.com|993|me@gmail.com");
            var errBind = new StringWriter();
            var codeBind = await CliDispatcher.RunAsync(
                ["--apply", planId, "--account", "personal", "--config", cfgPath],
                new StringWriter(), errBind, _ => null,
                isInputRedirected: false, isOutputRedirected: false,
                credentialStore: badCreds, clock: () => NowUtc,
                stdin: new StringReader("LABEL 6\n"),
                labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero);
            Assert.Equal(1, codeBind);
            Assert.Contains("mismatch", errBind.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Empty(fake.AddedBatches);

            // 4. Interactive TTY + exact confirmation -> succeeds via CLI, prints run_id, then --undo succeeds via CLI.
            var applyOut = new StringWriter();
            var applyErr = new StringWriter();
            var applyCode = await CliDispatcher.RunAsync(
                ["--apply", planId, "--account", "personal", "--config", cfgPath],
                applyOut, applyErr, _ => null,
                isInputRedirected: false, isOutputRedirected: false,
                credentialStore: credStore, clock: () => NowUtc,
                stdin: new StringReader("LABEL 6\n"),
                labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero);
            Assert.Equal(0, applyCode);
            Assert.Single(fake.AddedBatches);
            var runIdMatch = Regex.Match(applyOut.ToString(), @"run-\d{8}-\d{6}-[0-9a-f]{8}");
            Assert.True(runIdMatch.Success, $"Expected run_id in output: {applyOut}");
            var runId = runIdMatch.Value;

            // --undo refused when non-interactive
            var undoNonTtyErr = new StringWriter();
            Assert.Equal(1, await CliDispatcher.RunAsync(
                ["--undo", runId, "--account", "personal", "--config", cfgPath],
                new StringWriter(), undoNonTtyErr, _ => null,
                isInputRedirected: false, isOutputRedirected: true,
                credentialStore: credStore, labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero));
            Assert.Contains("Interactive terminal required", undoNonTtyErr.ToString());

            // --undo interactive with exact token succeeds
            var undoOut = new StringWriter();
            var undoCode = await CliDispatcher.RunAsync(
                ["--undo", runId, "--account", "personal", "--config", cfgPath],
                undoOut, new StringWriter(), _ => null,
                isInputRedirected: false, isOutputRedirected: false,
                credentialStore: credStore, stdin: new StringReader("UNDO 6\n"),
                labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero);
            Assert.Equal(0, undoCode);
            Assert.Single(fake.RemovedBatches);
            Assert.Contains("removed label from 6", undoOut.ToString());

            // 5. Agent mode refuses --plan, --apply, --undo (exit code 2).
            Func<string, string?> agentEnv = name => name switch
            {
                "OTTOZAMPE_AGENT" => "1",
                "OTTOZAMPE_HOME" => dir,
                _ => null
            };
            string[][] blocked =
            [
                ["--plan"],
                ["--plan", "--format", "json"],
                ["--apply", planId, "--account", "personal"],
                ["--apply"],
                ["--apply=" + planId],
                ["--undo", runId],
                ["--undo"],
                ["--undo=" + runId]
            ];
            foreach (var args in blocked)
            {
                var e1 = new StringWriter();
                Assert.Equal(CliDispatcher.AgentBlockedExitCode, await CliDispatcher.RunAsync(args, new StringWriter(), e1, agentEnv, isInputRedirected: false, isOutputRedirected: false));
                Assert.Contains("not allowed in agent mode", e1.ToString(), StringComparison.OrdinalIgnoreCase);

                var e2 = new StringWriter();
                Assert.Equal(CliDispatcher.AgentBlockedExitCode, await CliDispatcher.RunAsync(["--agent", .. args], new StringWriter(), e2, _ => null, isInputRedirected: false, isOutputRedirected: false));
                Assert.Contains("not allowed in agent mode", e2.ToString(), StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void PlanOutput_HostileSubjectsSanitizedAndEscapedAcrossAllFormats()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var tagA = new Rune(0xE0041).ToString();
            var hostileSubject = $"[red bold]CLICK|NOW[/]\r\nLine2\u200B\u202E{tagA} deal";

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = Enumerable.Range(1, 5)
                    .Select(i => MakePromoMessage("personal", "promo@shop.example", (uint)i, subject: $"{hostileSubject} #{i}"))
                    .ToList();
                store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, 5, 5)], msgs);
                store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
            }

            var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);

            // Compact format
            var compact = CleanupPlanner.FormatPlanCompact(plan);
            Assert.StartsWith(DatabaseQuery.UntrustedCompactHeader, compact);
            Assert.DoesNotContain("\u200B", compact, StringComparison.Ordinal);
            Assert.DoesNotContain("\u202E", compact, StringComparison.Ordinal);
            Assert.DoesNotContain(tagA, compact, StringComparison.Ordinal);
            Assert.Contains("[red bold]CLICK/NOW[/]  Line2 deal #5", compact);

            // JSON format
            var json = CleanupPlanner.FormatPlanJson(plan);
            Assert.DoesNotContain("\u200B", json, StringComparison.Ordinal);
            Assert.DoesNotContain("\u202E", json, StringComparison.Ordinal);
            Assert.DoesNotContain(tagA, json, StringComparison.Ordinal);
            using (var doc = JsonDocument.Parse(json))
            {
                Assert.True(doc.RootElement.GetProperty("untrusted_email_data").GetBoolean());
                Assert.Equal(DatabaseQuery.UntrustedJsonNote, doc.RootElement.GetProperty("note").GetString());
            }

            // Rich Spectre table must NOT crash on Spectre markup tokens and must print untrusted notice.
            var richOut = new StringWriter();
            var richConsole = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(richOut)
            });
            richConsole.Profile.Width = 200;
            var richUi = new ConsoleUi(richConsole, richConsole, plain: false);
            richUi.WritePlanTable(plan);
            var richText = richOut.ToString();
            Assert.StartsWith(DatabaseQuery.UntrustedCompactHeader, richText.TrimStart());
            Assert.Contains("[red bold]CLICK|NOW[/]", richText);
            Assert.DoesNotContain("\u202E", richText, StringComparison.Ordinal);
            Assert.DoesNotContain(tagA, richText, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task SchemaMigration_V4ToV5_IsAdditive_PreservesExistingTables_AndRefusedOnNoMigratePaths()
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
            Assert.Equal(4L, ScalarLong(dbPath, "PRAGMA user_version;"));

            // Write path migrates v4 -> v5 additively, keeping all existing rows intact.
            var log = new StringWriter();
            using (var store = new StateStore(dbPath, log, allowMigrate: true))
            {
                var fs = store.Get("personal", AllFolder);
                Assert.NotNull(fs);
                Assert.Equal(55u, fs!.UidValidity);
                Assert.False(store.PlanExists("missing"));
            }

            Assert.Equal(5L, ScalarLong(dbPath, "PRAGMA user_version;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM folder_state;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM plans;"));
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM plan_messages;"));
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM actions;"));
            Assert.Contains("v4 -> v5", log.ToString());

            // --schema documents the new tables.
            var schemaOut = new StringWriter();
            Assert.Equal(0, await CliDispatcher.RunAsync(["--schema"], schemaOut, new StringWriter(), _ => null, isInputRedirected: true));
            var schemaText = schemaOut.ToString();
            Assert.Contains("TABLE plans", schemaText);
            Assert.Contains("TABLE plan_messages", schemaText);
            Assert.Contains("TABLE actions", schemaText);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void SourceScan_ForbidsDestructiveMailboxApis_AndIsolatesReadWriteToGmailLabeler()
    {
        var srcDir = Path.Combine(FindRepoRoot(), "src");
        var csFiles = Directory.GetFiles(srcDir, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                     && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.NotEmpty(csFiles);

        var forbiddenPatterns = new (string Name, Regex Pattern)[]
        {
            ("ExpungeAsync/Expunge", new Regex(@"\bExpunge(?:Async)?\s*\(", RegexOptions.Compiled)),
            ("MoveToAsync/MoveTo", new Regex(@"\bMoveTo(?:Async)?\s*\(", RegexOptions.Compiled)),
            ("CopyToAsync/CopyTo", new Regex(@"\bCopyTo(?:Async)?\s*\(", RegexOptions.Compiled)),
            ("DeleteAsync", new Regex(@"\bDeleteAsync\s*\(", RegexOptions.Compiled)),
            ("AddFlagsAsync/AddFlags", new Regex(@"\bAddFlags(?:Async)?\s*\(", RegexOptions.Compiled)),
            ("RemoveFlagsAsync/RemoveFlags", new Regex(@"\bRemoveFlags(?:Async)?\s*\(", RegexOptions.Compiled)),
            ("SetFlagsAsync/SetFlags", new Regex(@"\bSetFlags(?:Async)?\s*\(", RegexOptions.Compiled)),
            ("StoreAsync/Store", new Regex(@"\.\s*Store(?:Async)?\s*\(", RegexOptions.Compiled)),
            ("StoreFlagsRequest", new Regex(@"\bStoreFlagsRequest\b", RegexOptions.Compiled)),
            ("AppendAsync", new Regex(@"\bAppendAsync\s*\(", RegexOptions.Compiled)),
            ("SmtpClient", new Regex(@"\bSmtpClient\b", RegexOptions.Compiled))
        };

        var labelerOnlyPatterns = new (string Name, Regex Pattern)[]
        {
            ("FolderAccess.ReadWrite", new Regex(@"\bFolderAccess\s*\.\s*ReadWrite\b", RegexOptions.Compiled)),
            ("AddLabelsAsync", new Regex(@"\bAddLabelsAsync\s*\(", RegexOptions.Compiled)),
            ("RemoveLabelsAsync", new Regex(@"\bRemoveLabelsAsync\s*\(", RegexOptions.Compiled)),
            ("CreateAsync", new Regex(@"\bCreateAsync\s*\(", RegexOptions.Compiled))
        };

        var violations = new List<string>();
        bool foundReadWriteInLabeler = false;

        foreach (var file in csFiles)
        {
            var fileName = Path.GetFileName(file);
            var text = File.ReadAllText(file);

            foreach (var (name, regex) in forbiddenPatterns)
            {
                if (regex.IsMatch(text))
                    violations.Add($"{fileName}: forbidden mailbox API '{name}' referenced.");
            }

            foreach (var (name, regex) in labelerOnlyPatterns)
            {
                if (regex.IsMatch(text))
                {
                    if (!string.Equals(fileName, "GmailLabeler.cs", StringComparison.OrdinalIgnoreCase))
                        violations.Add($"{fileName}: '{name}' is only permitted in GmailLabeler.cs.");
                    else if (name == "FolderAccess.ReadWrite")
                        foundReadWriteInLabeler = true;
                }
            }
        }

        Assert.True(foundReadWriteInLabeler, "Expected FolderAccess.ReadWrite inside GmailLabeler.cs.");
        Assert.True(violations.Count == 0, "Source-scan violations:\n" + string.Join("\n", violations));
    }
}
