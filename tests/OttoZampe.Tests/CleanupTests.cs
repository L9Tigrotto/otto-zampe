using System.Globalization;
using System.Runtime.CompilerServices;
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
        public Dictionary<ulong, IReadOnlyList<uint>>? CustomThreadSearch { get; set; }
        public List<string> OpenedFolders { get; } = [];
        public List<string> OpenedReadOnlyFolders { get; } = [];
        public List<string> OpenedReadWriteFolders { get; } = [];
        public List<string> CreatedLabels { get; } = [];
        public List<(IReadOnlyList<uint> Uids, string Label)> AddedBatches { get; } = [];
        public List<(IReadOnlyList<uint> Uids, string Label)> RemovedBatches { get; } = [];
        public int FetchCallCount { get; private set; }
        public int ThreadSearchCount { get; private set; }
        public int MessageIdSearchCount { get; private set; }
        public List<uint> UidFromSearches { get; } = [];
        public List<IReadOnlyList<uint>> FetchedBatches { get; } = [];
        public int FailAfterAddBatchIndex { get; set; } = -1;
        public Action? OnBeforeAddLabel { get; set; }
        private int _addBatchCounter;

        public Task<uint> OpenFolderReadOnlyAsync(string folderName, CancellationToken cancellationToken = default)
        {
            OpenedFolders.Add(folderName);
            OpenedReadOnlyFolders.Add(folderName);
            return Task.FromResult(LiveUidValidity);
        }

        public Task<uint> OpenFolderReadWriteAsync(string folderName, CancellationToken cancellationToken = default)
        {
            OpenedFolders.Add(folderName);
            OpenedReadWriteFolders.Add(folderName);
            return Task.FromResult(LiveUidValidity);
        }

        public Task<IReadOnlyList<LiveMessageMetadata>> FetchMetadataAsync(
            IReadOnlyList<uint> uids,
            CancellationToken cancellationToken = default)
        {
            FetchCallCount++;
            FetchedBatches.Add(uids.ToList());
            var list = new List<LiveMessageMetadata>();
            foreach (var uid in uids)
            {
                if (LiveMessages.TryGetValue(uid, out var meta))
                    list.Add(meta);
            }
            return Task.FromResult<IReadOnlyList<LiveMessageMetadata>>(list);
        }

        public Task<IReadOnlyList<uint>> SearchThreadUidsAsync(ulong gmailThreadId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThreadSearchCount++;
            if (CustomThreadSearch is not null && CustomThreadSearch.TryGetValue(gmailThreadId, out var custom))
                return Task.FromResult(custom);

            var matched = LiveMessages.Values
                .Where(m => m.GmailThreadId == gmailThreadId)
                .Select(m => m.Uid)
                .OrderBy(u => u)
                .ToList();
            return Task.FromResult<IReadOnlyList<uint>>(matched);
        }

        public Task<IReadOnlyList<uint>> SearchMessageIdUidsAsync(ulong gmailMessageId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MessageIdSearchCount++;
            var matched = LiveMessages.Values
                .Where(m => m.GmailMessageId == gmailMessageId)
                .Select(m => m.Uid)
                .OrderBy(u => u)
                .ToList();
            return Task.FromResult<IReadOnlyList<uint>>(matched);
        }

        public Task<IReadOnlyList<uint>> SearchUidsFromAsync(uint minUid, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UidFromSearches.Add(minUid);
            var matched = LiveMessages.Keys.Where(u => u >= minUid).OrderBy(u => u).ToList();
            // Real IMAP quirk: 'N:*' with N above the highest UID still returns the highest UID.
            if (matched.Count == 0 && LiveMessages.Count > 0)
                matched.Add(LiveMessages.Keys.Max());
            return Task.FromResult<IReadOnlyList<uint>>(matched);
        }

        public Task EnsureLabelExistsAsync(string labelName, CancellationToken cancellationToken = default)
        {
            CreatedLabels.Add(labelName);
            return Task.CompletedTask;
        }

        public Task AddLabelAsync(IReadOnlyList<uint> uids, string labelName, CancellationToken cancellationToken = default)
        {
            OnBeforeAddLabel?.Invoke();
            AddedBatches.Add((uids.ToList(), labelName));
            foreach (var uid in uids)
            {
                if (LiveMessages.TryGetValue(uid, out var meta)
                    && !meta.GmailLabels.Contains(labelName, StringComparer.OrdinalIgnoreCase))
                {
                    LiveMessages[uid] = meta with { GmailLabels = [.. meta.GmailLabels, labelName] };
                }
            }

            if (_addBatchCounter++ == FailAfterAddBatchIndex)
                throw new IOException("Simulated connection drop after STORE was applied on server.");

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

    private static string WriteAccountsConfig(string dir, string accountName = "personal", string username = "me@example.com")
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

    private static string FindRepoRoot([CallerFilePath] string callerFilePath = "")
    {
        if (string.IsNullOrWhiteSpace(callerFilePath))
            throw new DirectoryNotFoundException("CallerFilePath was empty; could not locate repository root (OttoZampe.slnx).");

        var startDir = Path.GetDirectoryName(Path.GetFullPath(callerFilePath));
        var dir = startDir is null ? null : new DirectoryInfo(startDir);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OttoZampe.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException($"Could not locate repository root (OttoZampe.slnx) walking up from '{callerFilePath}'.");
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
            "pec@comune.example.gov.it",
            "info@mit.edu",
            "segreteria@ateneo.edu.it",
            "avvisi@inps.it",
            "fisco@agenziaentrate.gov.it",
            "servizi@poste.it",
            "service@mail.paypal.com",
            "noreply@paypal.it",
            "receipts@stripe.com",
            "no-reply@accounts.google.com",
            "security@google.com",
            "noreply@steampowered.com",
            "promo@mybank.com",
            "promo@bancaexample.it",
            "promo@examplebank.it"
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
        foreach (var protectedAddr in new[] { "promo@paypal.com", "alerts@comune.example.gov.it", "promo@mybank.com", "vip@shop.example" })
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
                msgs.Add(MakePromoMessage("gmail1", "me@example.com", uid++, gmThreadId: 88_888UL, labels: ["\\Sent"], listUnsub: null, subject: "Re: Promo thread"));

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
                ["gmail1"] = new HashSet<string>(StringComparer.Ordinal) { "me@example.com" }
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
            var cfgPath = WriteAccountsConfig(dir, "personal", "me@example.com");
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

            // Build fake live state where UIDs 1..9 and 16 fail each distinct live check and UIDs 10..15 pass.
            const string promoSubj = "Weekly deals 50% off";
            FakeMessageLabeler BuildLiveFake(uint uidValidity = 100)
            {
                var fake = new FakeMessageLabeler { LiveUidValidity = uidValidity };
                // 1: message_key mismatch
                fake.LiveMessages[1] = new LiveMessageMetadata(1, 999_999UL, 5001UL, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], promoSubj);
                // 2: sender mismatch
                fake.LiveMessages[2] = new LiveMessageMetadata(2, 1002UL, 5002UL, "other@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], promoSubj);
                // 3: INTERNALDATE too recent (even though stored Date header was old!)
                fake.LiveMessages[3] = new LiveMessageMetadata(3, 1003UL, 5003UL, "promo@shop.example", RecentDate, MessageFlags.None, ["\\Inbox"], promoSubj);
                // 4: starred/flagged
                fake.LiveMessages[4] = new LiveMessageMetadata(4, 1004UL, 5004UL, "promo@shop.example", OldDate, MessageFlags.Flagged, ["\\Inbox", "\\Starred"], promoSubj);
                // 5: sent
                fake.LiveMessages[5] = new LiveMessageMetadata(5, 1005UL, 5005UL, "promo@shop.example", OldDate, MessageFlags.None, ["\\Sent"], promoSubj);
                // 6: drafts
                fake.LiveMessages[6] = new LiveMessageMetadata(6, 1006UL, 5006UL, "promo@shop.example", OldDate, MessageFlags.Draft, ["\\Drafts"], promoSubj);
                // 7: user-created label
                fake.LiveMessages[7] = new LiveMessageMetadata(7, 1007UL, 5007UL, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox", "Receipts"], promoSubj);
                // 8: already carrying run label
                fake.LiveMessages[8] = new LiveMessageMetadata(8, 1008UL, 5008UL, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox", runLabel], promoSubj);
                // 9: live thread id changed
                fake.LiveMessages[9] = new LiveMessageMetadata(9, 1009UL, 99999UL, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], promoSubj);
                // 10..15: clean passing
                for (uint u = 10; u <= 15; u++)
                    fake.LiveMessages[u] = new LiveMessageMetadata(u, 1000UL + u, 5000UL + u, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], promoSubj);
                // 16: carries an older OttoZampe/junk-* label -> skipped as already_labelled (no double labelling across plans!)
                fake.LiveMessages[16] = new LiveMessageMetadata(16, 1016UL, 5016UL, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox", "OttoZampe/junk-20260101-0000"], promoSubj);
                return fake;
            }

            using var storeOpen = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

            // 1. Plan expired (>7 days) refused before touching IMAP.
            var expiredFake = BuildLiveFake();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CleanupRunner.ApplyAsync(
                    storeOpen, account, expiredFake,
                    new ApplyOptions(plan.PlanId!, "personal"),
                    _ => { }, _ => "LABEL 6",
                    nowUtc: NowUtc.AddDays(8), batchDelay: TimeSpan.Zero));
            Assert.Empty(expiredFake.OpenedFolders);

            // 2. UIDVALIDITY mismatch aborts everything with zero label creations and zero store calls.
            var badUidValFake = BuildLiveFake(uidValidity: 999);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CleanupRunner.ApplyAsync(
                    storeOpen, account, badUidValFake,
                    new ApplyOptions(plan.PlanId!, "personal"),
                    _ => { }, _ => "LABEL 6",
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
            Assert.Equal(6, dryRes.CandidateCount);
            Assert.Equal(0, dryRes.LabelledCount);
            Assert.True(dryFake.FetchCallCount > 0);
            Assert.Single(dryFake.OpenedReadOnlyFolders, "[Gmail]/All Mail");
            Assert.Empty(dryFake.OpenedReadWriteFolders);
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
            Assert.Equal(2, dryPreview.SkippedByReason[CleanupReasons.AlreadyLabelled]); // UID 8 + UID 16
            Assert.Equal(1, dryPreview.SkippedByReason[CleanupReasons.ThreadChanged]);
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM actions;"));

            // 4. Wrong confirmation token aborts with zero label creation and zero store calls.
            foreach (var badToken in new[] { "", "label 6", "LABEL 7", "YES", "LABEL 6 " })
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
            Assert.Equal(6, applyRes.LabelledCount);
            Assert.Single(applyFake.OpenedReadWriteFolders, "[Gmail]/All Mail");
            Assert.Empty(applyFake.OpenedReadOnlyFolders);
            Assert.Single(applyFake.CreatedLabels, runLabel);
            Assert.Single(applyFake.AddedBatches);
            Assert.Equal(new uint[] { 10, 11, 12, 13, 14, 15 }, applyFake.AddedBatches[0].Uids);
            Assert.Equal(6L, ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'applied';"));

            // 6. Idempotent second apply skips all already-recorded (actions) and already-labelled messages, making zero store calls.
            var secondRes = await CleanupRunner.ApplyAsync(
                storeOpen, account, applyFake,
                new ApplyOptions(plan.PlanId!, "personal"),
                _ => { }, _ => throw new InvalidOperationException("Nothing to label; must not prompt."),
                nowUtc: NowUtc, batchDelay: TimeSpan.Zero);
            Assert.Equal(0, secondRes.LabelledCount);
            Assert.Equal(6, secondRes.SkippedByReason[CleanupReasons.AlreadyApplied]);
            Assert.Equal(2, secondRes.SkippedByReason[CleanupReasons.AlreadyLabelled]);
            Assert.Single(applyFake.AddedBatches); // still 1 batch from first run

            // Also verify cross-minute idempotency via actions table (new run label timestamp still skips all 6 recorded messages).
            var laterFake = BuildLiveFake();
            laterFake.LiveMessages[8] = laterFake.LiveMessages[8] with { GmailLabels = ["\\Inbox", CleanupRunner.FormatRunLabel(NowUtc.AddMinutes(5))] };
            var thirdRes = await CleanupRunner.ApplyAsync(
                storeOpen, account, laterFake,
                new ApplyOptions(plan.PlanId!, "personal"),
                _ => { }, _ => throw new InvalidOperationException("Nothing to label; must not prompt."),
                nowUtc: NowUtc.AddMinutes(5), batchDelay: TimeSpan.Zero);
            Assert.Equal(0, thirdRes.LabelledCount);
            Assert.Equal(6, thirdRes.SkippedByReason[CleanupReasons.AlreadyApplied]);
            Assert.Empty(laterFake.AddedBatches);

            // 7. Undo verifies message_key (mismatch skipped), requires UNDO <count>, removes label, marks undone.
            // Tamper UID 10's live message_key so undo skips it and only undoes 5.
            applyFake.LiveMessages[10] = applyFake.LiveMessages[10] with { GmailMessageId = 777_777UL };

            // Wrong undo token aborts without calling RemoveLabelAsync.
            var undoAbort = await CleanupRunner.UndoAsync(
                storeOpen, [account], (_, _) => Task.FromResult<IMessageLabeler>(applyFake),
                new UndoOptions(applyRes.RunId!, "personal"),
                _ => { }, _ => "UNDO 6",
                batchDelay: TimeSpan.Zero);
            Assert.True(undoAbort.AnyAborted);
            Assert.Empty(applyFake.RemovedBatches);

            // Exact token "UNDO 5" succeeds and marks the 5 actions undone.
            var undoOk = await CleanupRunner.UndoAsync(
                storeOpen, [account], (_, _) => Task.FromResult<IMessageLabeler>(applyFake),
                new UndoOptions(applyRes.RunId!, "personal"),
                _ => { }, expected => expected,
                batchDelay: TimeSpan.Zero);
            Assert.False(undoOk.AnyAborted);
            Assert.Equal(5, undoOk.TotalUndone);
            Assert.Empty(applyFake.OpenedReadOnlyFolders);
            Assert.Equal(1, undoOk.Accounts[0].SkippedByReason[CleanupReasons.MessageKeyMismatch]);
            Assert.Single(applyFake.RemovedBatches);
            Assert.Equal(new uint[] { 11, 12, 13, 14, 15 }, applyFake.RemovedBatches[0].Uids);
            Assert.Equal(5L, ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'undone';"));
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
            var cfgPath = WriteAccountsConfig(dir, "personal", "me@example.com");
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
                    fake.LiveMessages[u] = new LiveMessageMetadata(u, 100_000UL + u, 200_000UL + u, "bulk@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");
                }
                for (uint u = totalS1 + 1; u <= totalS1 + 10; u++)
                {
                    msgs.Add(MakePromoMessage("personal", "other@shop.example", u, gmMsgId: 100_000UL + u, gmThreadId: 200_000UL + u, uidValidity: 42));
                    fake.LiveMessages[u] = new LiveMessageMetadata(u, 100_000UL + u, 200_000UL + u, "other@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");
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
            var cfgPath = WriteAccountsConfig(dir, "personal", "me@example.com");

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
            credStore.Set("personal", "app-pw-1234", "imap.gmail.com|993|me@example.com");

            var fake = new FakeMessageLabeler { LiveUidValidity = 100 };
            for (uint u = 1; u <= 6; u++)
                fake.LiveMessages[u] = new LiveMessageMetadata(u, 10_000UL + u, 20_000UL + u, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");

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
            badCreds.Set("personal", "app-pw-1234", "evil.example.com|993|me@example.com");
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

            Assert.Equal(StateStore.CurrentSchemaVersion, ScalarLong(dbPath, "PRAGMA user_version;"));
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

    private static readonly (string Name, Regex Pattern)[] ForbiddenSourcePatterns =
    [
        ("ExpungeAsync/Expunge", new Regex(@"\bExpunge(?:Async)?\b", RegexOptions.Compiled)),
        ("MoveToAsync/MoveTo", new Regex(@"\bMoveTo(?:Async)?\b", RegexOptions.Compiled)),
        ("CopyToAsync/CopyTo", new Regex(@"\bCopyTo(?:Async)?\b", RegexOptions.Compiled)),
        ("DeleteAsync", new Regex(@"\bDeleteAsync\b", RegexOptions.Compiled)),
        ("Sync Delete", new Regex(@"(?<!_store)(?<!\bFile)(?<!\bDirectory)\.\s*Delete\b", RegexOptions.Compiled)),
        ("AddFlagsAsync/AddFlags", new Regex(@"\bAddFlags(?:Async)?\b", RegexOptions.Compiled)),
        ("RemoveFlagsAsync/RemoveFlags", new Regex(@"\bRemoveFlags(?:Async)?\b", RegexOptions.Compiled)),
        ("SetFlagsAsync/SetFlags", new Regex(@"\bSetFlags(?:Async)?\b", RegexOptions.Compiled)),
        ("StoreAsync/Store", new Regex(@"(?<=[\w\)\]])\.Store(?:Async)?\b|\.\s*Store(?:Async)?\s*\(", RegexOptions.Compiled)),
        ("StoreFlagsRequest", new Regex(@"\bStoreFlagsRequest\b", RegexOptions.Compiled)),
        ("AppendAsync", new Regex(@"\bAppendAsync\b", RegexOptions.Compiled)),
        ("Sync Append", new Regex(@"\b(?!sb\b)\w+\s*\.\s*Append\b", RegexOptions.Compiled)),
        ("SmtpClient", new Regex(@"\bSmtpClient\b", RegexOptions.Compiled)),
        ("Close(true)/CloseAsync(true)", new Regex(@"\bClose(?:Async)?\s*\(\s*(?:expunge\s*:\s*)?true\b", RegexOptions.Compiled)),
        ("SetLabelsAsync/SetLabels", new Regex(@"\bSetLabels(?:Async)?\b", RegexOptions.Compiled)),
        ("ReplaceAsync", new Regex(@"\bReplaceAsync\b", RegexOptions.Compiled)),
        ("Sync Replace", new Regex(@"(?<!\bpassword)(?<!Regex)(?<!\bSanitizeForTerminal\([^)]*\))\.\s*Replace\b", RegexOptions.Compiled)),
        ("RenameAsync/Rename", new Regex(@"\bRename(?:Async)?\b", RegexOptions.Compiled)),
        ("Subscribe/Unsubscribe", new Regex(@"\.\s*(?:Sub|Unsub)scribe(?:Async)?\b", RegexOptions.Compiled)),
        ("SetMetadata/SetQuota", new Regex(@"\bSet(?:Metadata|Quota)(?:Async)?\b", RegexOptions.Compiled)),
        ("AccessRights/RemoveAccess", new Regex(@"\b(?:(?:Set|Add|Remove)AccessRights|RemoveAccess)(?:Async)?\b", RegexOptions.Compiled)),
        ("GetMessageAsync/GetMessage", new Regex(@"\bGetMessage(?:Async)?\b", RegexOptions.Compiled)),
        ("GetBodyPartAsync/GetBodyPart", new Regex(@"\bGetBodyPart(?:Async)?\b", RegexOptions.Compiled)),
        ("GetStreamAsync/GetStream", new Regex(@"\bGetStream(?:Async)?\b", RegexOptions.Compiled)),
        ("Numeric FolderAccess cast", new Regex(@"\(\s*FolderAccess\s*\)\s*(?:0x[0-9a-fA-F]+|\d+)", RegexOptions.Compiled)),
        ("Dynamic FolderAccess conversion", new Regex(@"\bEnum\s*\.\s*(?:ToObject|Parse)\b[^;\n]*\bFolderAccess\b", RegexOptions.Compiled)),
        ("System.Reflection", new Regex(@"\bSystem\s*\.\s*Reflection\b", RegexOptions.Compiled)),
        ("Reflection method lookup", new Regex(@"\.\s*(?:GetMethod(?:s)?|InvokeMember)\s*\(", RegexOptions.Compiled))
    ];

    private static readonly (string Name, Regex Pattern)[] LabelerOnlySourcePatterns =
    [
        ("FolderAccess.ReadWrite", new Regex(@"\bFolderAccess\s*\.\s*ReadWrite\b", RegexOptions.Compiled)),
        ("AddLabelsAsync/AddLabels", new Regex(@"\bAddLabels(?:Async)?\b", RegexOptions.Compiled)),
        ("RemoveLabelsAsync/RemoveLabels", new Regex(@"\bRemoveLabels(?:Async)?\b", RegexOptions.Compiled)),
        ("CreateAsync", new Regex(@"\bCreateAsync\b", RegexOptions.Compiled)),
        ("Sync Create", new Regex(@"(?<!\bAnsiConsole)(?<!\bstring)\.\s*Create\s*\(", RegexOptions.Compiled))
    ];

    private static readonly (string Name, Regex Pattern, string[] AllowedFiles)[] ScopedSourcePatterns =
    [
        ("IMessageLabeler write method", new Regex(@"\b(?:AddLabel|RemoveLabel|EnsureLabelExists|OpenFolderReadWrite)Async\b", RegexOptions.Compiled), ["GmailLabeler.cs", "CleanupRunner.cs"]),
        ("new GmailLabeler", new Regex(@"\bnew\s+GmailLabeler\s*\(", RegexOptions.Compiled), ["Program.cs"])
    ];

    private static List<string> ScanSourceText(string fileName, string text, out bool foundReadWrite)
    {
        var violations = new List<string>();
        foundReadWrite = false;

        foreach (var (name, regex) in ForbiddenSourcePatterns)
        {
            if (regex.IsMatch(text))
                violations.Add($"{fileName}: forbidden mailbox/reflection API '{name}' referenced.");
        }

        foreach (var (name, regex) in LabelerOnlySourcePatterns)
        {
            if (regex.IsMatch(text))
            {
                if (!string.Equals(fileName, "GmailLabeler.cs", StringComparison.OrdinalIgnoreCase))
                    violations.Add($"{fileName}: '{name}' is only permitted in GmailLabeler.cs.");
                else if (name == "FolderAccess.ReadWrite")
                    foundReadWrite = true;
            }
        }

        foreach (var (name, regex, allowedFiles) in ScopedSourcePatterns)
        {
            if (regex.IsMatch(text) && !allowedFiles.Any(f => string.Equals(fileName, f, StringComparison.OrdinalIgnoreCase)))
                violations.Add($"{fileName}: '{name}' is only permitted in {string.Join(", ", allowedFiles)}.");
        }

        return violations;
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

        var violations = new List<string>();
        bool foundReadWriteInLabeler = false;

        foreach (var file in csFiles)
        {
            var fileName = Path.GetFileName(file);
            var text = File.ReadAllText(file);
            violations.AddRange(ScanSourceText(fileName, text, out var hasRw));
            if (hasRw)
                foundReadWriteInLabeler = true;
        }

        Assert.True(foundReadWriteInLabeler, "Expected FolderAccess.ReadWrite inside GmailLabeler.cs.");
        Assert.True(violations.Count == 0, "Source-scan violations:\n" + string.Join("\n", violations));
    }

    [Fact]
    public async Task CredentialStore_RealWindowsStoreOnlyConstructedByEntryPoint_NullStoreNeverFallsBack()
    {
        var srcDir = Path.Combine(FindRepoRoot(), "src");
        var constructions = Directory.GetFiles(srcDir, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .SelectMany(p => Regex.Matches(File.ReadAllText(p), @"\bnew\s+WindowsCredentialStore\s*\(").Select(_ => Path.GetFileName(p)))
            .ToList();
        Assert.Equal(["Program.cs"], constructions);
        var programText = File.ReadAllText(Path.Combine(srcDir, "OttoZampe", "Program.cs"));
        Assert.Contains("CliDispatcher.RunAsync(args, credentialStore: new WindowsCredentialStore())", programText);

        // Without an injected store, a credential command must fail before any credential lookup or deletion.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => CliDispatcher.RunAsync(
            ["--delete-password", "made-up-test-account"], new StringWriter(), new StringWriter(), _ => null,
            isInputRedirected: false, isOutputRedirected: false));
        Assert.Contains("No credential store configured", ex.Message);
    }

    [Theory]
    [InlineData("await folder.CloseAsync(true, ct);")]
    [InlineData("folder.Close(true);")]
    [InlineData("await folder.SetLabelsAsync(uids, new[]{\"x\"}, true, ct);")]
    [InlineData("folder.SetLabels(uids, labels, true);")]
    [InlineData("await folder.ReplaceAsync(uid, msg, ct);")]
    [InlineData("folder.Replace(uid, msg);")]
    [InlineData("await folder.RenameAsync(parent, \"x\", ct);")]
    [InlineData("folder.Rename(parent, \"x\");")]
    [InlineData("folder.Delete();")]
    [InlineData("folder.Append(msg);")]
    [InlineData("await folder.OpenAsync((FolderAccess)2, ct);")]
    [InlineData("Func<IList<UniqueId>,CancellationToken,Task> f = folder.ExpungeAsync;")]
    [InlineData("using System.Reflection;")]
    [InlineData("typeof(ImapFolder).GetMethod(\"Expu\" + \"ngeAsync\");")]
    [InlineData("folder.AddLabels(uids, labels, true);")]
    [InlineData("folder.RemoveLabels(uids, labels, true);")]
    [InlineData("folder.Create(\"x\", true);")]
    [InlineData("GetFolder(x).Replace(uid, msg);")]
    [InlineData("await folder.SubscribeAsync(ct);")]
    [InlineData("folder.Subscribe();")]
    [InlineData("await folder.UnsubscribeAsync(ct);")]
    [InlineData("folder.Unsubscribe();")]
    [InlineData("await folder.SetMetadataAsync(tags, ct);")]
    [InlineData("folder.SetMetadata(tags);")]
    [InlineData("await folder.SetQuotaAsync(quota, ct);")]
    [InlineData("folder.SetQuota(quota);")]
    [InlineData("await folder.SetAccessRightsAsync(id, rights, ct);")]
    [InlineData("folder.AddAccessRights(id, rights);")]
    [InlineData("await folder.RemoveAccessRightsAsync(id, rights, ct);")]
    [InlineData("folder.RemoveAccess(id);")]
    [InlineData("await labeler.AddLabelAsync(uids, label, ct);")]
    [InlineData("await labeler.RemoveLabelAsync(uids, label, ct);")]
    [InlineData("await labeler.EnsureLabelExistsAsync(label, ct);")]
    [InlineData("await labeler.OpenFolderReadWriteAsync(folder, ct);")]
    [InlineData("using var l = new GmailLabeler(acc, pwd);")]
    [InlineData("await folder.GetMessageAsync(uid, ct);")]
    [InlineData("folder.GetMessage(uid);")]
    [InlineData("await folder.GetBodyPartAsync(uid, part, ct);")]
    [InlineData("folder.GetBodyPart(uid, part);")]
    [InlineData("await folder.GetStreamAsync(uid, part, ct);")]
    [InlineData("folder.GetStream(uid, part);")]
    public void SourceScan_CatchesBypassSnippetsOutsideGmailLabeler(string snippet)
    {
        var violations = ScanSourceText("OtherFile.cs", snippet, out _);
        Assert.NotEmpty(violations);
    }

    [Fact]
    public async Task Apply_RecordBeforeLabel_FailureAfterBatch2Store_UndoRemovesAllAndRerunDoesNotDoubleLabel()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var cfgPath = WriteAccountsConfig(dir, "personal", "me@example.com");
            var account = ConfigLoader.Load(cfgPath)[0];
            const int total = 1200; // 3 batches: 500, 500, 200

            var fake = new FakeMessageLabeler { LiveUidValidity = 100, FailAfterAddBatchIndex = 1 };
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = new List<ScannedMessage>(total);
                for (uint u = 1; u <= total; u++)
                {
                    msgs.Add(MakePromoMessage("personal", "bulk@shop.example", u, gmMsgId: 10_000UL + u, gmThreadId: 50_000UL + u));
                    fake.LiveMessages[u] = new LiveMessageMetadata(u, 10_000UL + u, 50_000UL + u, "bulk@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");
                }
                store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, total, total)], msgs);
                store.SetVerdict("bulk@shop.example", "junk", null, source: "agent");
            }

            var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            using var openStore = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

            // Failure injected AFTER server applied batch 2 (index 1).
            await Assert.ThrowsAsync<IOException>(() =>
                CleanupRunner.ApplyAsync(
                    openStore, account, fake,
                    new ApplyOptions(plan.PlanId!, "personal"),
                    _ => { }, expected => expected,
                    nowUtc: NowUtc, batchDelay: TimeSpan.Zero));

            // Batches 1 and 2 are both recorded: 500 'applied' + 500 'pending' = 1000 rows, matching the 1000 labelled on server.
            Assert.Equal(500L, ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'applied';"));
            Assert.Equal(500L, ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'pending';"));
            var firstRunLabel = CleanupRunner.FormatRunLabel(NowUtc);
            Assert.Equal(1000, fake.LiveMessages.Values.Count(m => m.GmailLabels.Contains(firstRunLabel)));

            // Find run_id from actions table.
            string run1Id;
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT DISTINCT run_id FROM actions;";
                run1Id = (string)cmd.ExecuteScalar()!;
            }

            // Rerun 1 minute later must treat all 1000 (applied + pending) as already_applied and label ONLY the remaining 200 without double-labelling.
            fake.FailAfterAddBatchIndex = -1;
            var rerunRes = await CleanupRunner.ApplyAsync(
                openStore, account, fake,
                new ApplyOptions(plan.PlanId!, "personal"),
                _ => { }, expected => expected,
                nowUtc: NowUtc.AddMinutes(1), batchDelay: TimeSpan.Zero);
            Assert.Equal(200, rerunRes.LabelledCount);
            Assert.Equal(1000, rerunRes.SkippedByReason[CleanupReasons.AlreadyApplied]);
            Assert.Equal(0, fake.LiveMessages.Values.Count(m => m.GmailLabels.Count(CleanupGate.IsJunkRunLabel) > 1));

            // Undo of run 1 removes the first run's label from ALL 1000 messages (both 'applied' batch 1 and 'pending' batch 2).
            var undoRes = await CleanupRunner.UndoAsync(
                openStore, [account], (_, _) => Task.FromResult<IMessageLabeler>(fake),
                new UndoOptions(run1Id, "personal"),
                _ => { }, expected => expected,
                batchDelay: TimeSpan.Zero);
            Assert.False(undoRes.AnyAborted);
            Assert.Equal(1000, undoRes.TotalUndone);
            Assert.Equal(0, fake.LiveMessages.Values.Count(m => m.GmailLabels.Contains(firstRunLabel)));
            Assert.Equal(1000L, ScalarLong(dbPath, $"SELECT COUNT(*) FROM actions WHERE run_id = '{run1Id}' AND status = 'undone';"));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Apply_LiveThreadSearch_SubsetPasses_SupersetSkipsWholeThread_AndPlanRefusesIncompleteBackfill()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var cfgPath = WriteAccountsConfig(dir, "personal", "me@example.com");
            var account = ConfigLoader.Load(cfgPath)[0];

            // Seed with first_uid = 50 (incomplete backfill!)
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = new List<ScannedMessage>
                {
                    // Safe multi-message thread 7001 (UIDs 50 and 51 both planned)
                    MakePromoMessage("personal", "promo@shop.example", 50, gmMsgId: 1050, gmThreadId: 7001),
                    MakePromoMessage("personal", "promo@shop.example", 51, gmMsgId: 1051, gmThreadId: 7001),
                    // Thread 7002 (UIDs 52 and 53 planned, but live server will have extra reply UID 999 in thread 7002!)
                    MakePromoMessage("personal", "promo@shop.example", 52, gmMsgId: 1052, gmThreadId: 7002),
                    MakePromoMessage("personal", "promo@shop.example", 53, gmMsgId: 1053, gmThreadId: 7002),
                    // Safe single-message thread 7003
                    MakePromoMessage("personal", "promo@shop.example", 54, gmMsgId: 1054, gmThreadId: 7003)
                };
                store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 50, 54, 5)], msgs);
                store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
            }

            // Default --plan refuses account with incomplete backfill (first_uid > 1).
            var refusedPlan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            Assert.True(refusedPlan.AllAccountsRefused);
            Assert.False(refusedPlan.Persisted);
            var refusedAcc = Assert.Single(refusedPlan.Accounts);
            Assert.Equal(CleanupReasons.IncompleteBackfill, refusedAcc.RefusalCode);
            Assert.Contains("--backfill", refusedAcc.RefusalReason!, StringComparison.OrdinalIgnoreCase);

            // With --allow-incomplete-backfill, plan succeeds.
            var allowedPlan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(AllowIncompleteBackfill: true), NowUtc);
            Assert.True(allowedPlan.Persisted);
            Assert.Equal(5, allowedPlan.TotalEligibleMessages);

            var fake = new FakeMessageLabeler { LiveUidValidity = 100 };
            fake.LiveMessages[50] = new LiveMessageMetadata(50, 1050, 7001, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");
            fake.LiveMessages[51] = new LiveMessageMetadata(51, 1051, 7001, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");
            fake.LiveMessages[52] = new LiveMessageMetadata(52, 1052, 7002, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");
            fake.LiveMessages[53] = new LiveMessageMetadata(53, 1053, 7002, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");
            fake.LiveMessages[54] = new LiveMessageMetadata(54, 1054, 7003, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");
            // Unplanned owner reply on thread 7002!
            fake.LiveMessages[999] = new LiveMessageMetadata(999, 9999, 7002, "me@example.com", NowUtc.AddDays(-1), MessageFlags.None, ["\\Sent"], "Re: Weekly deals");

            using var openStore = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);
            var res = await CleanupRunner.ApplyAsync(
                openStore, account, fake,
                new ApplyOptions(allowedPlan.PlanId!, "personal"),
                _ => { }, expected => expected,
                nowUtc: NowUtc, batchDelay: TimeSpan.Zero);

            // Thread 7001 (UIDs 50, 51) and thread 7003 (UID 54) pass; whole thread 7002 (UIDs 52, 53) skipped as thread_unsafe!
            Assert.Equal(3, res.LabelledCount);
            Assert.Equal(2, res.SkippedByReason[CleanupReasons.ThreadUnsafe]);
            Assert.Equal(new uint[] { 50, 51, 54 }, fake.AddedBatches[0].Uids);
            // Distinct thread search cached: 3 distinct threads searched (7001, 7002, 7003), not 5!
            Assert.Equal(3, fake.ThreadSearchCount);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Apply_RechecksProtectedDomainsTransactionalLiveSubjectAndSubjectHashMismatch()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var cfgPath = WriteAccountsConfig(dir, "personal", "me@example.com");
            var account = ConfigLoader.Load(cfgPath)[0];

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                // Manually save a plan containing:
                // UID 1: protected domain (paypal.it) even though stored plan says eligible
                // UID 2: sender newly protected by CURRENT policy (not in plan policy)
                // UID 3: live subject is transactional ("Your invoice #99999")
                // UID 4: live subject differs from plan_messages.subject_hash (still promo, but tampered/changed)
                // UID 5: clean passing promo message
                var msgs = new List<PlanMessageRecord>
                {
                    new("plan-recheck", "personal", AllFolder, 100, 1, "gm:2001", "service@paypal.it", CleanupPlanner.ComputeSubjectHash("Promo deal"), "9001"),
                    new("plan-recheck", "personal", AllFolder, 100, 2, "gm:2002", "alerts@newbank.example", CleanupPlanner.ComputeSubjectHash("Promo deal"), "9002"),
                    new("plan-recheck", "personal", AllFolder, 100, 3, "gm:2003", "promo@shop.example", CleanupPlanner.ComputeSubjectHash("Your invoice #99999"), "9003"),
                    new("plan-recheck", "personal", AllFolder, 100, 4, "gm:2004", "promo@shop.example", CleanupPlanner.ComputeSubjectHash("Original promo"), "9004"),
                    new("plan-recheck", "personal", AllFolder, 100, 5, "gm:2005", "promo@shop.example", CleanupPlanner.ComputeSubjectHash("Clean promo 50% off"), "9005")
                };
                var lenientPlanPolicy = CleanupPolicy.Default with { ProtectedDomains = ["paypal.it"] };
                store.SavePlan(new StoredPlanRecord(
                    "plan-recheck",
                    NowUtc.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                    "{}",
                    JsonSerializer.Serialize(lenientPlanPolicy),
                    "[]",
                    msgs));
            }

            var fake = new FakeMessageLabeler { LiveUidValidity = 100 };
            fake.LiveMessages[1] = new LiveMessageMetadata(1, 2001, 9001, "service@paypal.it", OldDate, MessageFlags.None, ["\\Inbox"], "Promo deal");
            fake.LiveMessages[2] = new LiveMessageMetadata(2, 2002, 9002, "alerts@newbank.example", OldDate, MessageFlags.None, ["\\Inbox"], "Promo deal");
            fake.LiveMessages[3] = new LiveMessageMetadata(3, 2003, 9003, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Your invoice #99999");
            fake.LiveMessages[4] = new LiveMessageMetadata(4, 2004, 9004, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Different promo 50% off");
            fake.LiveMessages[5] = new LiveMessageMetadata(5, 2005, 9005, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Clean promo 50% off");

            var currentPolicy = CleanupPolicy.Default with { ProtectedSenders = ["alerts@newbank.example"] };
            using var openStore = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);
            var res = await CleanupRunner.ApplyAsync(
                openStore, account, fake,
                new ApplyOptions("plan-recheck", "personal"),
                _ => { }, expected => expected,
                nowUtc: NowUtc, batchDelay: TimeSpan.Zero,
                currentPolicy: currentPolicy);

            Assert.Equal(1, res.LabelledCount);
            Assert.Equal(new uint[] { 5 }, fake.AddedBatches[0].Uids);
            Assert.Equal(2, res.SkippedByReason[CleanupReasons.Protected]);
            Assert.Equal(1, res.SkippedByReason[CleanupReasons.TransactionalLive]);
            Assert.Equal(1, res.SkippedByReason[CleanupReasons.SubjectMismatch]);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Apply_SkipsMessagesCarryingAnyJunkLabelAcrossPlans()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var cfgPath = WriteAccountsConfig(dir, "personal", "me@example.com");
            var account = ConfigLoader.Load(cfgPath)[0];
            var fake = new FakeMessageLabeler { LiveUidValidity = 100 };

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = Enumerable.Range(1, 5)
                    .Select(i => MakePromoMessage("personal", "promo@shop.example", (uint)i, gmMsgId: 3000UL + (uint)i, gmThreadId: 6000UL + (uint)i))
                    .ToList();
                for (uint u = 1; u <= 5; u++)
                    fake.LiveMessages[u] = new LiveMessageMetadata(u, 3000UL + u, 6000UL + u, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");
                store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, 5, 5)], msgs);
                store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
            }

            var plan1 = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            var plan2 = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc.AddMinutes(10));
            using var openStore = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

            var r1 = await CleanupRunner.ApplyAsync(
                openStore, account, fake, new ApplyOptions(plan1.PlanId!, "personal"),
                _ => { }, expected => expected, nowUtc: NowUtc, batchDelay: TimeSpan.Zero);
            Assert.Equal(5, r1.LabelledCount);

            // Second plan at a different timestamp must skip all 5 as already_labelled (no double labelling across plans).
            var r2 = await CleanupRunner.ApplyAsync(
                openStore, account, fake, new ApplyOptions(plan2.PlanId!, "personal"),
                _ => { }, _ => throw new InvalidOperationException("Must not prompt when nothing to label."),
                nowUtc: NowUtc.AddMinutes(15), batchDelay: TimeSpan.Zero);
            Assert.Equal(0, r2.LabelledCount);
            Assert.Equal(5, r2.SkippedByReason[CleanupReasons.AlreadyLabelled]);
            Assert.Single(fake.AddedBatches);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ApplyAndUndo_PreviewOutputsPlanAgeSenderBreakdownHumanTagAndSkipReasons_AndUndoHandlesUidValidityChange()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var cfgPath = WriteAccountsConfig(dir, "personal", "me@example.com");
            var account = ConfigLoader.Load(cfgPath)[0];
            var fake = new FakeMessageLabeler { LiveUidValidity = 100 };

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = new List<ScannedMessage>();
                // 5 messages from normal passing agent junk sender
                for (uint u = 1; u <= 5; u++)
                {
                    msgs.Add(MakePromoMessage("personal", "normal@shop.example", u, gmMsgId: 4000UL + u, gmThreadId: 8000UL + u));
                    fake.LiveMessages[u] = new LiveMessageMetadata(u, 4000UL + u, 8000UL + u, "normal@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");
                }
                // 2 messages from human-override sender (< 5 messages, no unsub)
                for (uint u = 6; u <= 7; u++)
                {
                    msgs.Add(MakePromoMessage("personal", "override@shop.example", u, gmMsgId: 4000UL + u, gmThreadId: 8000UL + u, listUnsub: null));
                    fake.LiveMessages[u] = new LiveMessageMetadata(u, 4000UL + u, 8000UL + u, "override@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");
                }
                store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, 7, 7)], msgs);
                store.SetVerdict("normal@shop.example", "junk", null, source: "agent");
                store.SetVerdict("override@shop.example", "junk", "human approved", source: "cli");
            }

            var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            using var openStore = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

            // Make UID 5 starred so we have a skip reason in preview.
            fake.LiveMessages[5] = fake.LiveMessages[5] with { Flags = MessageFlags.Flagged };

            ApplyPreview? capturedApplyPreview = null;
            var applyRes = await CleanupRunner.ApplyAsync(
                openStore, account, fake,
                new ApplyOptions(plan.PlanId!, "personal"),
                p => capturedApplyPreview = p,
                expected => expected,
                nowUtc: NowUtc.AddHours(2).AddMinutes(15),
                batchDelay: TimeSpan.Zero);

            Assert.NotNull(capturedApplyPreview);
            Assert.Equal(6, applyRes.LabelledCount);

            // Render apply preview in plain and rich modes.
            var plainOut = new StringWriter();
            var dummyConsole = AnsiConsole.Create(new AnsiConsoleSettings { Ansi = AnsiSupport.No, Out = new AnsiConsoleOutput(plainOut) });
            var plainUi = new ConsoleUi(dummyConsole, dummyConsole, plain: true, plainOut: plainOut, plainErr: new StringWriter());
            plainUi.WriteApplyPreview(capturedApplyPreview!);
            var plainText = plainOut.ToString();
            Assert.Contains("Plan age: 2h 15m ago", plainText);
            Assert.Contains("Account:  personal", plainText);
            Assert.Contains($"Label:    {applyRes.Label}", plainText);
            Assert.Contains("normal@shop.example | 4", plainText);
            Assert.Contains("override@shop.example (human) | 2", plainText);
            Assert.Contains("starred=1", plainText);

            var richOut = new StringWriter();
            var richConsole = AnsiConsole.Create(new AnsiConsoleSettings { Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors, Interactive = InteractionSupport.No, Out = new AnsiConsoleOutput(richOut) });
            richConsole.Profile.Width = 200;
            new ConsoleUi(richConsole, richConsole, plain: false).WriteApplyPreview(capturedApplyPreview!);
            var richText = richOut.ToString();
            Assert.Contains("2h 15m ago", richText);
            Assert.Contains("override@shop.example (human)", richText);
            Assert.Contains("normal@shop.example", richText);

            // Now simulate UIDVALIDITY change (100 -> 200) and shifted server UIDs (1..7 -> 501..507)!
            var shifted = new FakeMessageLabeler { LiveUidValidity = 200 };
            foreach (var kv in fake.LiveMessages)
            {
                var newUid = kv.Key + 500u;
                shifted.LiveMessages[newUid] = kv.Value with { Uid = newUid };
            }

            UndoPreview? capturedUndoPreview = null;
            var undoRes = await CleanupRunner.UndoAsync(
                openStore, [account], (_, _) => Task.FromResult<IMessageLabeler>(shifted),
                new UndoOptions(applyRes.RunId!, "personal"),
                p => capturedUndoPreview = p,
                expected => expected,
                batchDelay: TimeSpan.Zero);

            Assert.False(undoRes.AnyAborted);
            Assert.Equal(6, undoRes.TotalUndone);
            Assert.True(shifted.MessageIdSearchCount == 6);
            Assert.NotNull(capturedUndoPreview);
            Assert.True(capturedUndoPreview!.UidValidityChanged);
            Assert.Single(shifted.RemovedBatches);
            Assert.Equal(new uint[] { 501, 502, 503, 504, 506, 507 }, shifted.RemovedBatches[0].Uids);
            Assert.Equal(6L, ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'undone';"));

            // Render undo preview and verify sender breakdown & UIDVALIDITY note.
            var undoPlainOut = new StringWriter();
            var undoUi = new ConsoleUi(dummyConsole, dummyConsole, plain: true, plainOut: undoPlainOut, plainErr: new StringWriter());
            undoUi.WriteUndoPreview(capturedUndoPreview);
            var undoPlainText = undoPlainOut.ToString();
            Assert.Contains("UIDVALIDITY changed", undoPlainText);
            Assert.Contains("normal@shop.example | 4", undoPlainText);
            Assert.Contains("override@shop.example | 2", undoPlainText);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task SchemaMigration_V5ToV6_PreservesAllTables_AddsIndexAndPendingStatus_AndPropagatesScopedThreads()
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
                store.RecordAppliedActions([new CleanupActionRecord("r-new", "p-old", "personal", AllFolder, 55, 2, "gm:1002", "OttoZampe/junk-20261127-1200", "2026-11-27T12:00:00Z", "pending")]);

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

            Assert.Equal(StateStore.CurrentSchemaVersion, ScalarLong(dbPath, "PRAGMA user_version;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_messages_account_thread';"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM folder_state;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM plans;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM plan_messages;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE run_id='r-old' AND status='applied';"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE run_id='r-new' AND status='pending';"));
            Assert.Contains("v5 -> v6", log.ToString());

            // Both thread 7771 (reply in batch 2) and thread 7772 (older msg in batch 2) propagated is_conversation=1; thread 7773 stayed 0.
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT is_conversation FROM messages WHERE uid = 10;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT is_conversation FROM messages WHERE uid = 14;"));
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT is_conversation FROM messages WHERE uid = 12;"));

            var schemaOut = new StringWriter();
            Assert.Equal(0, await CliDispatcher.RunAsync(["--schema"], schemaOut, new StringWriter(), _ => null, isInputRedirected: true));
            Assert.Contains("idx_messages_account_thread", schemaOut.ToString());
            Assert.Contains("special_use", schemaOut.ToString());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Plan_SingleReadSnapshot_AllMailDetection_AndDoesNotPersistEmptyPlan()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                // 1. Account with ONLY a localized non-All Gmail folder ([Gmail]/Posta indesiderata = Italian Spam) -> MUST NOT be treated as All!
                var spamMsgs = Enumerable.Range(1, 5)
                    .Select(i => MakePromoMessage("itspam", "promo@shop.example", (uint)i, folder: "[Gmail]/Posta indesiderata", gmThreadId: 3000UL + (uint)i))
                    .ToList();
                store.ApplyUpdates([new PendingStateUpdate("itspam", "[Gmail]/Posta indesiderata", 100, 1, 5, 5)], spamMsgs);

                // 2. Account with exotic localized All Mail folder tagged with SPECIAL-USE 'All' -> MUST be accepted!
                var greekAll = "[Gmail]/\u038C\u03BB\u03B1 \u03C4\u03B1 \u03BC\u03B7\u03BD\u03CD\u03BC\u03B1\u03C4\u03B1";
                var greekMsgs = Enumerable.Range(1, 5)
                    .Select(i => MakePromoMessage("greek", "promo@shop.example", (uint)i, folder: greekAll, gmThreadId: 4000UL + (uint)i))
                    .ToList();
                store.ApplyUpdates([new PendingStateUpdate("greek", greekAll, 100, 1, 5, 5, SpecialUse: "All")], greekMsgs);

                // 3. Account whose [Gmail]/All Mail has explicit non-All special_use ('Junk') -> stored role overrides name heuristic!
                var misnamedMsgs = Enumerable.Range(1, 5)
                    .Select(i => MakePromoMessage("misnamed", "promo@shop.example", (uint)i, folder: "[Gmail]/All Mail", gmThreadId: 5000UL + (uint)i))
                    .ToList();
                store.ApplyUpdates([new PendingStateUpdate("misnamed", "[Gmail]/All Mail", 100, 1, 5, 5, SpecialUse: "Junk")], misnamedMsgs);

                // 4. Valid account with 0 junk verdicts -> 0 eligible messages -> empty plan must NOT be persisted!
                var cleanMsgs = Enumerable.Range(1, 5)
                    .Select(i => MakePromoMessage("zeroeligible", "kept@shop.example", (uint)i, folder: AllFolder, gmThreadId: 6000UL + (uint)i))
                    .ToList();
                store.ApplyUpdates([new PendingStateUpdate("zeroeligible", AllFolder, 100, 1, 5, 5, SpecialUse: "All")], cleanMsgs);

                store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
            }

            Assert.False(CleanupPlanner.IsGmailAllFolderName("[Gmail]/Posta indesiderata"));
            Assert.False(CleanupPlanner.IsGmailAllFolderName("[Gmail]/Courrier ind\u00E9sirable"));
            Assert.True(CleanupPlanner.IsGmailAllFolderName("[Gmail]/All Mail"));
            Assert.True(CleanupPlanner.IsGmailAllFolderName("[Gmail]/Tutti i messaggi"));

            // Localized non-All Gmail folder refused with no_all_folder.
            var spamPlan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(AccountFilter: "itspam"), NowUtc);
            Assert.True(spamPlan.AllAccountsRefused);
            Assert.False(spamPlan.Persisted);
            Assert.Equal(CleanupReasons.NoAllFolder, spamPlan.Accounts[0].RefusalCode);

            // Explicit non-All special_use overrides folder name heuristic.
            var misnamedPlan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(AccountFilter: "misnamed"), NowUtc);
            Assert.True(misnamedPlan.AllAccountsRefused);
            Assert.False(misnamedPlan.Persisted);

            // Exotic localized All Mail folder with stored SPECIAL-USE 'All' succeeds.
            var greekPlan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(AccountFilter: "greek"), NowUtc);
            Assert.True(greekPlan.Persisted);
            Assert.Equal(5, greekPlan.TotalEligibleMessages);

            // Empty plans (no matching accounts OR zero eligible rows) are NOT persisted!
            var plansBeforeEmpty = ScalarLong(dbPath, "SELECT COUNT(*) FROM plans;");
            var noAccPlan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(AccountFilter: "nonexistent"), NowUtc);
            Assert.False(noAccPlan.Persisted);
            Assert.Null(noAccPlan.PlanId);
            Assert.Contains("no matching accounts", CleanupPlanner.FormatPlanCompact(noAccPlan));

            var zeroEligiblePlan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(AccountFilter: "zeroeligible"), NowUtc);
            Assert.False(zeroEligiblePlan.Persisted);
            Assert.Null(zeroEligiblePlan.PlanId);
            Assert.Contains("0 eligible messages", CleanupPlanner.FormatPlanCompact(zeroEligiblePlan));
            Assert.Equal(plansBeforeEmpty, ScalarLong(dbPath, "SELECT COUNT(*) FROM plans;"));

            // Verify read-only snapshot transaction isolates concurrent WAL commits (Item 9), while ExecuteReadOnlyQuery still denies BEGIN.
            using (var snapConn = DatabaseQuery.OpenReadOnlyConnection(dbPath, allowReadTransaction: true))
            using (var snapTx = snapConn.BeginTransaction(deferred: true))
            {
                using var c1 = snapConn.CreateCommand();
                c1.Transaction = snapTx;
                c1.CommandText = "SELECT COUNT(*) FROM verdicts;";
                var beforeCount = Convert.ToInt64(c1.ExecuteScalar(), CultureInfo.InvariantCulture);

                // Concurrent writer commits a new verdict while snapshot transaction is open.
                using (var writer = new StateStore(dbPath, TextWriter.Null, allowMigrate: false))
                    writer.SetVerdict("concurrent@shop.example", "keep", null, source: "cli", force: true);

                // Same read transaction still sees the pre-commit snapshot!
                using var c2 = snapConn.CreateCommand();
                c2.Transaction = snapTx;
                c2.CommandText = "SELECT COUNT(*) FROM verdicts;";
                var duringCount = Convert.ToInt64(c2.ExecuteScalar(), CultureInfo.InvariantCulture);
                Assert.Equal(beforeCount, duringCount);
                snapTx.Commit();
            }

            Assert.Throws<ArgumentException>(() => DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "BEGIN; SELECT 1;"));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Plan_PrintsDryRunHintForEveryEligibleAccount()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var cfgPath = Path.Combine(dir, "accounts.json");
            File.WriteAllText(cfgPath, """
                {
                  "accounts": [
                    { "name": "first", "provider": "gmail", "username": "first@example.com", "folders": ["all"] },
                    { "name": "second", "provider": "gmail", "username": "second@example.com", "folders": ["all"] }
                  ]
                }
                """);

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                foreach (var account in new[] { "first", "second" })
                {
                    var msgs = Enumerable.Range(1, 5)
                        .Select(i => MakePromoMessage(account, "promo@shop.example", (uint)i))
                        .ToList();
                    store.ApplyUpdates([new PendingStateUpdate(account, AllFolder, 100, 1, 5, 5)], msgs);
                }
                store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
            }

            var planOut = new StringWriter();
            Assert.Equal(0, await CliDispatcher.RunAsync(
                ["--plan", "--config", cfgPath],
                planOut, new StringWriter(), _ => null, isInputRedirected: true, isOutputRedirected: true, clock: () => NowUtc));
            var text = planOut.ToString();
            Assert.Contains("--account \"first\" --dry-run", text);
            Assert.Contains("--account \"second\" --dry-run", text);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Hints_IgnoredFlagWarnings_AndLauncherMissingDistExitCode3()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var cfgPath = WriteAccountsConfig(dir, "my account", "me@example.com");

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = Enumerable.Range(1, 5)
                    .Select(i => MakePromoMessage("my account", "promo@shop.example", (uint)i))
                    .ToList();
                store.ApplyUpdates([new PendingStateUpdate("my account", AllFolder, 100, 1, 5, 5)], msgs);
                store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
            }

            // --help and credential hints use SelfCommand() and clarify flag scopes.
            var helpOut = new StringWriter();
            Assert.Equal(0, await CliDispatcher.RunAsync(["--help"], helpOut, new StringWriter(), _ => null, isInputRedirected: true));
            var helpText = helpOut.ToString();
            Assert.Contains(CliDispatcher.SelfCommand(), helpText);
            Assert.DoesNotContain("dotnet run --project src/OttoZampe --", helpText);
            Assert.Contains("--sender applies only to --apply", helpText);
            Assert.Contains("--apply --dry-run still requires an interactive terminal", helpText);

            // Credentials error hints use SelfCommand().
            var resolver = new PasswordResolver(new FakeCredentialStore(isAvailable: true), _ => null);
            var missingRes = resolver.Resolve("personal", "gmail", "imap.gmail.com|993|me@example.com");
            Assert.Contains($"{CliDispatcher.SelfCommand()} --set-password", missingRes.ErrorMessage!);

            // Plan table prints a copyable Next (dry run) hint when one eligible account is persisted, and incomplete-backfill hint carries --config.
            var planTableOut = new StringWriter();
            Assert.Equal(0, await CliDispatcher.RunAsync(
                ["--plan", "--config", cfgPath],
                planTableOut, new StringWriter(), _ => null, isInputRedirected: true, isOutputRedirected: true, clock: () => NowUtc));
            Assert.Contains($"Next (dry run): {CliDispatcher.SelfCommand()} --apply plan-", planTableOut.ToString());
            Assert.Contains("--account \"my account\" --dry-run", planTableOut.ToString());

            // Incomplete-backfill refusal message uses SelfCommand() and preserves non-default --config.
            var incDir = CreateTempDir();
            try
            {
                var incDb = Path.Combine(incDir, "state.db");
                var incCfg = Path.Combine(incDir, "custom.json");
                using (var s = new StateStore(incDb, TextWriter.Null))
                {
                    s.ApplyUpdates(
                        [new PendingStateUpdate("personal", AllFolder, 100, 50, 55, 5, SpecialUse: "All")],
                        Enumerable.Range(50, 5).Select(i => MakePromoMessage("personal", "promo@shop.example", (uint)i)).ToList());
                    s.SetVerdict("promo@shop.example", "junk", null, source: "agent");
                }
                var incPlan = CleanupPlanner.CreatePlan(incDb, CleanupPolicy.Default, new PlanOptions(ConfigPath: incCfg), NowUtc);
                var refusal = Assert.Single(incPlan.Accounts).RefusalReason!;
                Assert.Contains($"{CliDispatcher.SelfCommand()} --backfill --account \"personal\" --config \"{incCfg}\"", refusal);
            }
            finally
            {
                TryDeleteDir(incDir);
            }

            // Ignored flags warn clearly on stderr (without doubling "Warning:") and keep --format json stdout valid.
            var planOut = new StringWriter();
            var planErr = new StringWriter();
            var planCode = await CliDispatcher.RunAsync(
                ["--plan", "--sender", "x@y.com", "--approve", "--overwrite-human", "--dry-run", "--format", "json", "--config", cfgPath],
                planOut, planErr, _ => null, isInputRedirected: true, isOutputRedirected: true, clock: () => NowUtc);
            Assert.Equal(0, planCode);
            Assert.Contains("Warning: --sender is ignored", planErr.ToString());
            Assert.Contains("Warning: --approve is ignored", planErr.ToString());
            Assert.Contains("Warning: --overwrite-human is ignored", planErr.ToString());
            Assert.Contains("Warning: --dry-run is ignored", planErr.ToString());
            Assert.DoesNotContain("Warning: Warning:", planErr.ToString());
            using (var planDoc = JsonDocument.Parse(planOut.ToString()))
                Assert.True(planDoc.RootElement.TryGetProperty("accounts", out _));

            // "prune skipped" renders as Skipped (yellow) even when new messages were fetched.
            Assert.Equal((ProgressStatusKind.Skipped, "prune skipped"), ConsoleUi.NormalizeFinishedStatus("prune skipped", fetchedMessages: true));

            // Apply undo hint quotes account name with spaces and points at the running build's OttoZampe.dll.
            var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            var creds = new FakeCredentialStore(isAvailable: true);
            creds.Set("my account", "app-pw", "imap.gmail.com|993|me@example.com");
            var fake = new FakeMessageLabeler { LiveUidValidity = 100 };
            for (uint u = 1; u <= 5; u++)
                fake.LiveMessages[u] = new LiveMessageMetadata(u, 10_000UL + u, 20_000UL + u, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");

            var applyOut = new StringWriter();
            var applyCode = await CliDispatcher.RunAsync(
                ["--apply", plan.PlanId!, "--account", "my account", "--config", cfgPath],
                applyOut, new StringWriter(), _ => null,
                isInputRedirected: false, isOutputRedirected: false,
                credentialStore: creds, clock: () => NowUtc,
                stdin: new StringReader("LABEL 5\n"),
                labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero);
            Assert.Equal(0, applyCode);
            var expectedDll = Path.Combine(AppContext.BaseDirectory, "OttoZampe.dll");
            Assert.Contains($"To undo: dotnet \"{expectedDll}\" --undo run-", applyOut.ToString());
            Assert.Equal($"dotnet \"{expectedDll}\"", CliDispatcher.SelfCommand());
            Assert.DoesNotContain("dotnet run --project src/OttoZampe -- --undo", applyOut.ToString());
            Assert.Contains("--account \"my account\"", applyOut.ToString());
            // Plain mode gains a throttled labelling line; no live widgets or ANSI codes.
            Assert.Contains("Labelling: 5/5", applyOut.ToString());
            Assert.Contains("Applied label 'OttoZampe/junk-", applyOut.ToString());
            Assert.DoesNotContain('\u001b', applyOut.ToString());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Backfill_FullyCoveredWithDeletedLowestUids_RecordsFirstUid1_SoPlanAccepts_AndPartialFirstRunStaysIncomplete()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var liveUids = Enumerable.Range(50, 5).Select(i => (uint)i).ToList(); // UIDs 1-49 deleted on the server
            Task<IReadOnlyList<uint>> Search(uint min, uint max, CancellationToken _) =>
                Task.FromResult<IReadOnlyList<uint>>(liveUids.Where(u => u >= min && u <= max).ToList());
            Task<IReadOnlyList<ScannedMessage>> Fetch(IReadOnlyList<uint> batch, CancellationToken _) =>
                Task.FromResult<IReadOnlyList<ScannedMessage>>(batch
                    .Select(u => MakePromoMessage("personal", "promo@shop.example", u, gmMsgId: 1000UL + u, gmThreadId: 7000UL + u))
                    .ToList());

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                // Legacy state from before the fix: fully scanned, but first_uid stuck at the lowest live UID.
                store.ApplyUpdates(
                    [new PendingStateUpdate("personal", AllFolder, 100, 50, 54, 5, SpecialUse: "All")],
                    liveUids.Select(u => MakePromoMessage("personal", "promo@shop.example", u, gmMsgId: 1000UL + u, gmThreadId: 7000UL + u)).ToList());
                store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
            }

            Assert.Equal(CleanupReasons.IncompleteBackfill,
                Assert.Single(CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc).Accounts).RefusalCode);

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var bf = await ImapScanner.ScanFolderAsync("personal", AllFolder, 100, liveUids.Count, Search, Fetch, store,
                    new ScanOptions(Backfill: true, BackfillSize: 10), TextWriter.Null, specialUse: "All");
                Assert.Empty(bf.Messages);
                store.ApplyUpdates([bf.PendingUpdate!]);
                Assert.Equal(1u, store.Get("personal", AllFolder)!.FirstUid);
                Assert.Equal(54u, store.Get("personal", AllFolder)!.LastUid);
            }

            var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            Assert.True(plan.Persisted);
            Assert.Equal(5, plan.TotalEligibleMessages);

            // A missing folder_state row for the All folder fails closed.
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                conn.Open();
                using var del = conn.CreateCommand();
                del.CommandText = "DELETE FROM folder_state;";
                del.ExecuteNonQuery();
            }
            Assert.Equal(CleanupReasons.IncompleteBackfill,
                Assert.Single(CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc).Accounts).RefusalCode);

            // First run that fetches every UID records 1; a first run capped by --limit keeps the lowest fetched UID.
            using var mem = new StateStore(":memory:", TextWriter.Null);
            var full = await ImapScanner.ScanFolderAsync("personal", "F1", 100, liveUids.Count, Search, Fetch, mem, new ScanOptions(Limit: 10), TextWriter.Null);
            Assert.Equal(1u, full.PendingUpdate!.MinUid);
            var capped = await ImapScanner.ScanFolderAsync("personal", "F2", 100, liveUids.Count, Search, Fetch, mem, new ScanOptions(Limit: 3), TextWriter.Null);
            Assert.Equal(52u, capped.PendingUpdate!.MinUid);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void ResolveAgentStatePath_UsesParentOfAppBaseDirectoryWhenHomeUnset_AndNoCmdLauncherExists()
    {
        // No cmd.exe batch wrapper should exist: cmd re-parses %* and allows command injection.
        Assert.False(File.Exists(Path.Combine(FindRepoRoot(), "scripts", "ottozampe-agent.cmd")));

        // When OTTOZAMPE_HOME is unset and no defaultDir is passed, resolve state.db from the parent of AppContext.BaseDirectory.
        var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        var expectedParent = Path.GetDirectoryName(baseDir) ?? baseDir;
        var resolved = ConfigLoader.ResolveAgentStatePath(_ => null);
        Assert.Equal(Path.Combine(expectedParent, "state.db"), resolved);

        // OTTOZAMPE_HOME still takes precedence when set.
        var customHome = Path.Combine(Path.GetTempPath(), "ottozampe-custom-home");
        Assert.Equal(
            Path.Combine(Path.GetFullPath(customHome), "state.db"),
            ConfigLoader.ResolveAgentStatePath(name => name == "OTTOZAMPE_HOME" ? customHome : null));

        // Explicit defaultDir (used by test harness) takes precedence over AppContext.BaseDirectory when home is unset.
        var overrideDir = Path.Combine(Path.GetTempPath(), "ottozampe-default-dir");
        Assert.Equal(
            Path.Combine(Path.GetFullPath(overrideDir), "state.db"),
            ConfigLoader.ResolveAgentStatePath(_ => null, defaultDir: overrideDir));
    }

    [Fact]
    public async Task Apply_PrintsRunIdAndUndoCommandBeforeFirstLabelStore_SoFailureStillLeavesUndoHint()
    {
        var dir = CreateTempDir();
        try
        {
            var cfgPath = Path.Combine(dir, "accounts.json");
            var dbPath = Path.Combine(dir, "state.db");
            File.WriteAllText(cfgPath, """{"accounts":[{"name":"personal","provider":"gmail","username":"me@example.com","folders":["all"]}]}""");

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = Enumerable.Range(1, 5)
                    .Select(i => MakePromoMessage("personal", "promo@shop.example", (uint)i, gmMsgId: 10_000UL + (ulong)i, gmThreadId: 20_000UL + (ulong)i))
                    .ToList();
                store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, 5, 5, SpecialUse: "All")], msgs);
                store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
            }

            var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            var creds = new FakeCredentialStore(isAvailable: true);
            creds.Set("personal", "app-pw", "imap.gmail.com|993|me@example.com");

            var applyOut = new StringWriter();
            var applyErr = new StringWriter();
            string outputBeforeStore = string.Empty;
            var fake = new FakeMessageLabeler
            {
                LiveUidValidity = 100,
                FailAfterAddBatchIndex = 0,
                OnBeforeAddLabel = () => outputBeforeStore = applyOut.ToString()
            };
            for (uint u = 1; u <= 5; u++)
                fake.LiveMessages[u] = LivePromo(u, 10_000UL + u, 20_000UL + u);

            var code = await CliDispatcher.RunAsync(
                ["--apply", plan.PlanId!, "--account", "personal", "--config", cfgPath],
                applyOut, applyErr, _ => null,
                isInputRedirected: false, isOutputRedirected: false,
                credentialStore: creds, clock: () => NowUtc,
                stdin: new StringReader("LABEL 5\n"),
                labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero);

            Assert.Equal(1, code);
            Assert.Contains("Run ID: run-", outputBeforeStore);
            Assert.Contains($"To undo: {CliDispatcher.SelfCommand()} --undo run-", outputBeforeStore);
            Assert.Contains("--account \"personal\"", outputBeforeStore);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Plan_CachesThreadSafetyPerThread_HandlesLargeCleanAndUnsafeThreads()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            const int cleanCount = 300;
            const int unsafeCount = 20;
            var msgs = new List<ScannedMessage>(cleanCount + unsafeCount);

            // Large clean thread: all 300 messages share one gm_thread_id and pass every rule.
            for (uint u = 1; u <= cleanCount; u++)
                msgs.Add(MakePromoMessage("personal", "promo@shop.example", u, gmMsgId: 100_000UL + u, gmThreadId: 555_001UL));

            // Unsafe thread: 19 clean messages + 1 starred message sharing another gm_thread_id.
            for (uint i = 1; i <= unsafeCount; i++)
            {
                uint u = cleanCount + i;
                var labels = i == unsafeCount ? new[] { "\\Inbox", "\\Starred" } : new[] { "\\Inbox" };
                msgs.Add(MakePromoMessage("personal", "promo@shop.example", u, gmMsgId: 100_000UL + u, gmThreadId: 555_002UL, labels: labels));
            }

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, (uint)(cleanCount + unsafeCount), cleanCount + unsafeCount, SpecialUse: "All")], msgs);
                store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
            }

            var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            Assert.True(plan.Persisted);
            Assert.Equal(cleanCount, plan.TotalEligibleMessages);
            var acc = Assert.Single(plan.Accounts);
            Assert.Equal(unsafeCount - 1, acc.ExcludedMessagesByReason[CleanupReasons.ThreadUnsafe]);
            Assert.Equal(1, acc.ExcludedMessagesByReason[CleanupReasons.Starred]);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task CliUx_ErrorMessagesAndEmptyOutcomes_UndoZeroApplyFilterAuthErrorMissingDbAndPlanUnknownAccount()
    {
        var dir = CreateTempDir();
        try
        {
            var cfgPath = Path.Combine(dir, "accounts.json");
            var dbPath = Path.Combine(dir, "state.db");
            File.WriteAllText(cfgPath, """
                {
                  "accounts": [
                    { "name": "personal", "provider": "gmail", "username": "me@example.com", "folders": ["all"] },
                    { "name": "work", "provider": "gmail", "username": "work@example.com", "folders": ["all"] }
                  ]
                }
                """);

            // S11: Missing database tells the user to scan first or pass --config.
            var missErr = new StringWriter();
            Assert.Equal(1, await CliDispatcher.RunAsync(["--summary", "--config", cfgPath], new StringWriter(), missErr, _ => null, isInputRedirected: true));
            Assert.Contains("Run a scan first, or pass the same --config you scanned with.", missErr.ToString());

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = Enumerable.Range(1, 5)
                    .Select(i => MakePromoMessage("personal", "promo@shop.example", (uint)i, gmMsgId: 10_000UL + (ulong)i, gmThreadId: 20_000UL + (ulong)i))
                    .ToList();
                store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, 5, 5, SpecialUse: "All")], msgs);
                store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
            }

            // S12: --plan --account <typo> exits 1 with a clear message.
            var typoErr = new StringWriter();
            Assert.Equal(1, await CliDispatcher.RunAsync(["--plan", "--account", "nope", "--config", cfgPath], new StringWriter(), typoErr, _ => null, isInputRedirected: true));
            Assert.Contains("Account 'nope' has no scanned messages in state.db", typoErr.ToString());

            var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            var creds = new FakeCredentialStore(isAvailable: true);
            creds.Set("personal", "app-pw", "imap.gmail.com|993|me@example.com");
            creds.Set("work", "app-pw", "imap.gmail.com|993|work@example.com");

            var fake = new FakeMessageLabeler { LiveUidValidity = 100 };
            for (uint u = 1; u <= 5; u++)
                fake.LiveMessages[u] = LivePromo(u, 10_000UL + u, 20_000UL + u);

            // S5: --apply with account or --sender not in plan prints a notice.
            var wrongAccErr = new StringWriter();
            Assert.Equal(0, await CliDispatcher.RunAsync(
                ["--apply", plan.PlanId!, "--account", "work", "--config", cfgPath],
                new StringWriter(), wrongAccErr, _ => null, isInputRedirected: false, isOutputRedirected: false,
                credentialStore: creds, clock: () => NowUtc, labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero));
            Assert.Contains($"Plan '{plan.PlanId}' has no messages for account 'work'", wrongAccErr.ToString());

            var wrongSenderErr = new StringWriter();
            Assert.Equal(0, await CliDispatcher.RunAsync(
                ["--apply", plan.PlanId!, "--account", "personal", "--sender", "typo@shop.example", "--config", cfgPath],
                new StringWriter(), wrongSenderErr, _ => null, isInputRedirected: false, isOutputRedirected: false,
                credentialStore: creds, clock: () => NowUtc, labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero));
            Assert.Contains($"Sender 'typo@shop.example' is not in plan '{plan.PlanId}' for account 'personal'", wrongSenderErr.ToString());

            // S4: --undo when label was already removed in Gmail prints "Nothing to undo" (not green Undone / Removed 0).
            var applyOut = new StringWriter();
            Assert.Equal(0, await CliDispatcher.RunAsync(
                ["--apply", plan.PlanId!, "--account", "personal", "--config", cfgPath],
                applyOut, new StringWriter(), _ => null, isInputRedirected: false, isOutputRedirected: false,
                credentialStore: creds, clock: () => NowUtc, stdin: new StringReader("LABEL 5\n"),
                labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero));
            var runId = Regex.Match(applyOut.ToString(), @"run-\d{8}-\d{6}-[0-9a-f]{8}").Value;
            Assert.NotEmpty(runId);
            // Simulate user already removing the label in Gmail.
            foreach (var uid in fake.LiveMessages.Keys.ToList())
                fake.LiveMessages[uid] = fake.LiveMessages[uid] with { GmailLabels = ["\\Inbox"] };

            var undoOut = new StringWriter();
            Assert.Equal(0, await CliDispatcher.RunAsync(
                ["--undo", runId, "--account", "personal", "--config", cfgPath],
                undoOut, new StringWriter(), _ => null, isInputRedirected: false, isOutputRedirected: false,
                credentialStore: creds, clock: () => NowUtc, labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero));
            Assert.Contains("Nothing to undo; see skipped reasons above.", undoOut.ToString());
            Assert.DoesNotContain("Undo complete", undoOut.ToString());

            // S10: MailKit AuthenticationException appends next-step guidance.
            var scanRes = await ImapScanner.ScanAccountsAsync(
                [new AccountConfig { Name = "personal", Provider = "gmail", Username = "me@example.com" }],
                (_, _, _) => throw new MailKit.Security.AuthenticationException("Invalid credentials (Failure)"),
                maxDegreeOfParallelism: 1);
            Assert.True(scanRes.HadError);
            var scanErr = Assert.Single(scanRes.Errors);
            Assert.Contains("--set-password personal", scanErr.Message);
            Assert.Contains("IMAP is enabled in Gmail", scanErr.Message);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task CliUx_ParseErrorPrintsShortHelpHint_RichUsageDropsPanelBorder_AndAgentPathErrorOmitsFakeStateFlag()
    {
        // S7: Parse error prints error + "Run with --help for usage." instead of dumping the full usage text.
        var badOut = new StringWriter();
        var badErr = new StringWriter();
        var badCode = await CliDispatcher.RunAsync(["--bogus"], badOut, badErr, _ => null, isInputRedirected: true);
        Assert.Equal(1, badCode);
        Assert.Contains("--bogus", badErr.ToString());
        Assert.Contains("Run with --help for usage.", badOut.ToString());
        Assert.DoesNotContain("--rebind-credentials", badOut.ToString());

        // S7: Rich --help omits Panel border characters and separates commands from indented options.
        var (richUi, richOut, richErr) = CreateRichUi(width: 120);
        var helpCode = await CliDispatcher.RunAsync(["--help"], richOut, richErr, _ => null, isInputRedirected: true, consoleUi: richUi);
        Assert.Equal(0, helpCode);
        var richText = StripAnsi(richOut.ToString());
        Assert.Contains("Usage:", richText);
        Assert.Contains("--help | -h", richText);
        Assert.DoesNotContain('│', richText);
        Assert.DoesNotContain('┌', richText);

        // S15: Agent path error does not advertise nonexistent --state option.
        var agErr = new StringWriter();
        var agCode = await CliDispatcher.RunAsync(["--agent", "--config", "other.json", "--summary"], new StringWriter(), agErr, _ => null, isInputRedirected: true);
        Assert.Equal(2, agCode);
        Assert.Contains("not allowed in agent mode", agErr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--state", agErr.ToString());
    }

    private static LiveMessageMetadata LivePromo(uint uid, ulong gmMsgId, ulong threadId, string sender = "promo@shop.example", DateTimeOffset? date = null) =>
        new(uid, gmMsgId, threadId, sender, date ?? OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");

    private static void ExecSql(string dbPath, string sql)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // Threads: 7001 = UIDs 1,2; 7002 = UIDs 3,4; 7003 = UID 5. Snapshot (last_uid) = 5.
    private static (string DbPath, AccountConfig Account, string PlanId, FakeMessageLabeler Fake) SeedFiveMessageThreadPlan(string dir)
    {
        var dbPath = Path.Combine(dir, "state.db");
        var account = ConfigLoader.Load(WriteAccountsConfig(dir, "personal", "me@example.com"))[0];
        ulong[] threads = [7001, 7001, 7002, 7002, 7003];
        var fake = new FakeMessageLabeler { LiveUidValidity = 100 };
        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
            var msgs = new List<ScannedMessage>();
            for (uint u = 1; u <= 5; u++)
            {
                msgs.Add(MakePromoMessage("personal", "promo@shop.example", u, gmMsgId: 1000UL + u, gmThreadId: threads[u - 1]));
                fake.LiveMessages[u] = LivePromo(u, 1000UL + u, threads[u - 1]);
            }
            store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, 5, 5)], msgs);
            store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
        }

        var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
        Assert.Equal(5, plan.TotalEligibleMessages);
        return (dbPath, account, plan.PlanId!, fake);
    }

    [Fact]
    public async Task Apply_FastThreadCheck_NewArrivalBlocksOnlyItsThread_UnrelatedMailBlocksNothing_AndIgnoresUidRangeQuirk()
    {
        var dir = CreateTempDir();
        try
        {
            var (dbPath, account, planId, fake) = SeedFiveMessageThreadPlan(dir);
            Assert.Equal(5L, ScalarLong(dbPath, "SELECT COUNT(*) FROM plan_messages WHERE snapshot_last_uid = 5;"));
            using var openStore = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

            // No new mail: the fake answers '6:*' with UID 5 (IMAP quirk); it must not count as new or be fetched.
            var progress = new List<string>();
            var quiet = await CleanupRunner.ApplyAsync(
                openStore, account, fake, new ApplyOptions(planId, "personal", DryRun: true),
                _ => { }, _ => null, nowUtc: NowUtc, batchDelay: TimeSpan.Zero, onProgress: progress.Add);
            Assert.Equal(5, quiet.CandidateCount);
            Assert.False(quiet.SkippedByReason.ContainsKey(CleanupReasons.ThreadUnsafe));
            Assert.Equal(new uint[] { 6 }, fake.UidFromSearches);
            Assert.Equal(0, fake.ThreadSearchCount);
            Assert.Equal(1, fake.FetchCallCount); // planned metadata only
            Assert.Contains("Checking threads: new messages since the plan: 0", progress);

            // Conservative: a new message from the SAME junk sender in thread 7001 still blocks that thread.
            var sameSender = new FakeMessageLabeler { LiveUidValidity = 100 };
            foreach (var kv in fake.LiveMessages)
                sameSender.LiveMessages[kv.Key] = kv.Value;
            sameSender.LiveMessages[12] = LivePromo(12, 9012, 7001, date: NowUtc);
            var same = await CleanupRunner.ApplyAsync(
                openStore, account, sameSender, new ApplyOptions(planId, "personal", DryRun: true),
                _ => { }, _ => null, nowUtc: NowUtc, batchDelay: TimeSpan.Zero);
            Assert.Equal(3, same.CandidateCount);
            Assert.Equal(2, same.SkippedByReason[CleanupReasons.ThreadUnsafe]);

            // Owner reply in thread 7002 and an unrelated newsletter arrive after the plan.
            var arrivals = new FakeMessageLabeler { LiveUidValidity = 100 };
            foreach (var kv in fake.LiveMessages)
                arrivals.LiveMessages[kv.Key] = kv.Value;
            arrivals.LiveMessages[10] = new LiveMessageMetadata(10, 9010, 7002, "me@example.com", NowUtc, MessageFlags.None, ["\\Sent"], "Re: Weekly deals");
            arrivals.LiveMessages[11] = LivePromo(11, 9011, 424242, "other@news.example", NowUtc);
            var blocked = await CleanupRunner.ApplyAsync(
                openStore, account, arrivals, new ApplyOptions(planId, "personal"),
                _ => { }, expected => expected, nowUtc: NowUtc, batchDelay: TimeSpan.Zero);
            Assert.Equal(3, blocked.LabelledCount);
            Assert.Equal(2, blocked.SkippedByReason[CleanupReasons.ThreadUnsafe]);
            Assert.Equal(new uint[] { 1, 2, 5 }, arrivals.AddedBatches[0].Uids);
            Assert.Equal(0, arrivals.ThreadSearchCount);
            Assert.Equal(new uint[] { 10, 11 }, arrivals.FetchedBatches[0]); // only the new UIDs, fetched before planned metadata

        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Apply_PlanWithoutSnapshot_OrNewMailWithoutThreadId_FallsBackToPerThreadSearch_WithNotice_AndThoroughFlagForcesIt()
    {
        var dir = CreateTempDir();
        try
        {
            var (dbPath, account, planId, fake) = SeedFiveMessageThreadPlan(dir);
            fake.LiveMessages[10] = new LiveMessageMetadata(10, 9010, 7002, "me@example.com", NowUtc, MessageFlags.None, ["\\Sent"], "Re: Weekly deals");

            // --thorough-threads: per-thread searches (3 distinct threads), no UID-range search, same verdict.
            using (var openStore = new StateStore(dbPath, TextWriter.Null, allowMigrate: false))
            {
                var thoroughProgress = new List<string>();
                var thorough = await CleanupRunner.ApplyAsync(
                    openStore, account, fake, new ApplyOptions(planId, "personal", DryRun: true, ThoroughThreads: true),
                    _ => { }, _ => null, nowUtc: NowUtc, batchDelay: TimeSpan.Zero, onProgress: thoroughProgress.Add);
                Assert.Equal(3, thorough.CandidateCount);
                Assert.Equal(2, thorough.SkippedByReason[CleanupReasons.ThreadUnsafe]);
                Assert.Equal(3, fake.ThreadSearchCount);
                Assert.Empty(fake.UidFromSearches);
                Assert.Contains(thoroughProgress, l => l.Contains("--thorough-threads", StringComparison.Ordinal));
            }

            // New mail whose thread id is missing: fail closed to the per-thread path with a notice.
            var noTid = new FakeMessageLabeler { LiveUidValidity = 100 };
            foreach (var kv in fake.LiveMessages)
                noTid.LiveMessages[kv.Key] = kv.Value;
            noTid.LiveMessages[11] = new LiveMessageMetadata(11, 9011, null, "x@news.example", NowUtc, MessageFlags.None, ["\\Inbox"], "Hi");
            var noTidNotices = new List<string>();
            using (var openStore = new StateStore(dbPath, TextWriter.Null, allowMigrate: false))
            {
                var res = await CleanupRunner.ApplyAsync(
                    openStore, account, noTid, new ApplyOptions(planId, "personal", DryRun: true),
                    _ => { }, _ => null, nowUtc: NowUtc, batchDelay: TimeSpan.Zero, onNotice: noTidNotices.Add);
                Assert.Equal(3, res.CandidateCount);
                Assert.Equal(3, noTid.ThreadSearchCount);
            }
            Assert.Single(noTidNotices);

            // A plan saved by an older build has NULL snapshots: per-thread search plus exactly one notice.
            ExecSql(dbPath, "UPDATE plan_messages SET snapshot_last_uid = NULL;");
            var legacy = new FakeMessageLabeler { LiveUidValidity = 100 };
            foreach (var kv in fake.LiveMessages)
                legacy.LiveMessages[kv.Key] = kv.Value;
            var notices = new List<string>();
            using (var openStore = new StateStore(dbPath, TextWriter.Null, allowMigrate: false))
            {
                var res = await CleanupRunner.ApplyAsync(
                    openStore, account, legacy, new ApplyOptions(planId, "personal", DryRun: true),
                    _ => { }, _ => null, nowUtc: NowUtc, batchDelay: TimeSpan.Zero, onNotice: notices.Add);
                Assert.Equal(3, res.CandidateCount);
                Assert.Equal(2, res.SkippedByReason[CleanupReasons.ThreadUnsafe]);
            }
            Assert.Equal(new[] { CleanupRunner.SlowThreadCheckNotice }, notices);
            Assert.Equal(3, legacy.ThreadSearchCount);
            Assert.Empty(legacy.UidFromSearches);

            // Plans built on an incomplete backfill never get a snapshot.
            ExecSql(dbPath, "DELETE FROM plan_messages; DELETE FROM plans; UPDATE folder_state SET first_uid = 2;");
            var partial = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(AllowIncompleteBackfill: true), NowUtc);
            Assert.True(partial.Persisted);
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM plan_messages WHERE snapshot_last_uid IS NOT NULL;"));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Apply_7000MessagePlanAcross6000Threads_UsesBoundedThreadRequests_ChunksNewMail_AndThrottlesProgress()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var account = ConfigLoader.Load(WriteAccountsConfig(dir, "personal", "me@example.com"))[0];
            const uint planned = 7000;
            const uint newMail = 1234;
            var fake = new FakeMessageLabeler { LiveUidValidity = 100 };
            // UIDs 1..2000 pair up into 1000 threads; UIDs 2001..7000 are single-message threads: 6000 threads.
            static ulong ThreadOf(uint u) => u <= 2000 ? 300_000UL + (u + 1) / 2 : 300_000UL + u;
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = new List<ScannedMessage>((int)planned);
                for (uint u = 1; u <= planned; u++)
                {
                    msgs.Add(MakePromoMessage("personal", "bulk@shop.example", u, gmMsgId: 100_000UL + u, gmThreadId: ThreadOf(u)));
                    fake.LiveMessages[u] = LivePromo(u, 100_000UL + u, ThreadOf(u), "bulk@shop.example");
                }
                store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, planned, (int)planned)], msgs);
                store.SetVerdict("bulk@shop.example", "junk", null, source: "agent");
            }

            var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            Assert.Equal((int)planned, plan.TotalEligibleMessages);

            // 1234 unrelated arrivals, except UID 7001 which replies into the thread of UIDs 1 and 2.
            for (uint u = planned + 1; u <= planned + newMail; u++)
                fake.LiveMessages[u] = LivePromo(u, 900_000UL + u, u == planned + 1 ? ThreadOf(1) : 800_000UL + u, "other@news.example", NowUtc);

            using var openStore = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);
            var progress = new List<string>();
            var res = await CleanupRunner.ApplyAsync(
                openStore, account, fake, new ApplyOptions(plan.PlanId!, "personal", DryRun: true),
                _ => { }, _ => null, nowUtc: NowUtc, batchDelay: TimeSpan.Zero, onProgress: progress.Add);

            Assert.Equal((int)planned - 2, res.CandidateCount);
            Assert.Equal(2, res.SkippedByReason[CleanupReasons.ThreadUnsafe]);
            Assert.Equal(0, fake.ThreadSearchCount);
            Assert.Single(fake.UidFromSearches);
            var newMailBatches = fake.FetchedBatches.Where(b => b.All(u => u > planned)).Select(b => b.Count).ToList();
            Assert.Equal(new[] { 500, 500, 234 }, newMailBatches);
            Assert.Equal(35 + 3, fake.FetchCallCount); // 7000 / 200 planned chunks + 3 new-mail chunks
            Assert.Contains($"Checking threads: new messages since the plan: {newMail}", progress);
            var metadataLines = progress.Where(l => l.StartsWith("Live metadata:", StringComparison.Ordinal)).ToList();
            Assert.InRange(metadataLines.Count, 5, 11);
            Assert.Equal($"Live metadata: {planned}/{planned}", metadataLines[^1]);
            Assert.True(progress.Count < 30, $"Progress flooded: {progress.Count} lines");

            // --thorough-threads on the same plan: one search per distinct thread, progress still throttled.
            var thoroughFake = new FakeMessageLabeler { LiveUidValidity = 100 };
            foreach (var kv in fake.LiveMessages)
                thoroughFake.LiveMessages[kv.Key] = kv.Value;
            var thoroughProgress = new List<string>();
            var thorough = await CleanupRunner.ApplyAsync(
                openStore, account, thoroughFake, new ApplyOptions(plan.PlanId!, "personal", DryRun: true, ThoroughThreads: true),
                _ => { }, _ => null, nowUtc: NowUtc, batchDelay: TimeSpan.Zero, onProgress: thoroughProgress.Add);
            Assert.Equal(res.CandidateCount, thorough.CandidateCount);
            Assert.Equal(6000, thoroughFake.ThreadSearchCount);
            Assert.Empty(thoroughFake.UidFromSearches);
            Assert.InRange(thoroughProgress.Count(l => l.StartsWith("Per-thread check:", StringComparison.Ordinal)), 5, 11);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task SchemaMigration_V6ToV7_AddsSnapshotColumn_PreservesAllTables_AndRefusedOnNoMigratePaths()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            // Build a genuine v6 database, then strip it back to the v6 plan_messages shape.
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                store.ApplyUpdates(
                    [new PendingStateUpdate("personal", AllFolder, 55, 1, 1, 1)],
                    [MakePromoMessage("personal", "promo@shop.example", 1, gmMsgId: 1001, gmThreadId: 9001, uidValidity: 55)]);
                store.SetVerdict("promo@shop.example", "junk", "bulk", source: "agent");
            }
            ExecSql(dbPath, """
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
            var agentErr = new StringWriter();
            Func<string, string?> agentEnv = name => name switch { "OTTOZAMPE_AGENT" => "1", "OTTOZAMPE_HOME" => dir, _ => null };
            Assert.NotEqual(0, await CliDispatcher.RunAsync(["--summary", "--format", "compact"], new StringWriter(), agentErr, agentEnv, isInputRedirected: true, isOutputRedirected: true));
            Assert.Contains("not current", agentErr.ToString());
            SqliteConnection.ClearAllPools();
            Assert.Equal(bytesBefore, File.ReadAllBytes(dbPath));
            Assert.Equal(6L, ScalarLong(dbPath, "PRAGMA user_version;"));

            var log = new StringWriter();
            using (var store = new StateStore(dbPath, log, allowMigrate: true))
            {
                var oldPlan = store.GetPlan("p-old");
                Assert.NotNull(oldPlan);
                Assert.Null(Assert.Single(oldPlan!.Messages).SnapshotLastUid);
            }

            Assert.Equal(7L, StateStore.CurrentSchemaVersion);
            Assert.Equal(7L, ScalarLong(dbPath, "PRAGMA user_version;"));
            Assert.Contains("v6 -> v7", log.ToString());
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM folder_state;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM plans;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM plan_messages WHERE snapshot_last_uid IS NULL;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'applied';"));

            var schemaOut = new StringWriter();
            Assert.Equal(0, await CliDispatcher.RunAsync(["--schema"], schemaOut, new StringWriter(), _ => null, isInputRedirected: true));
            Assert.Contains("snapshot_last_uid", schemaOut.ToString());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Cli_Apply_PrintsPhaseProgressInPlainMode_SanitizesIt_AndRichModeEscapesMarkup()
    {
        var dir = CreateTempDir();
        try
        {
            var (dbPath, _, planId, fake) = SeedFiveMessageThreadPlan(dir);
            var cfgPath = Path.Combine(dir, "accounts.json");
            var credStore = new FakeCredentialStore(isAvailable: true);
            credStore.Set("personal", "app-pw-1234", "imap.gmail.com|993|me@example.com");

            var outW = new StringWriter();
            var code = await CliDispatcher.RunAsync(
                ["--apply", planId, "--account", "personal", "--dry-run", "--plain", "--config", cfgPath],
                outW, new StringWriter(), _ => null,
                isInputRedirected: false, isOutputRedirected: false,
                credentialStore: credStore, clock: () => NowUtc,
                labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero);
            Assert.Equal(0, code);
            var text = outW.ToString();
            int Pos(string s) { var i = text.IndexOf(s, StringComparison.Ordinal); Assert.True(i >= 0, $"Missing '{s}' in:\n{text}"); return i; }
            var order = new[]
            {
                Pos("Connecting to personal and opening [Gmail]/All Mail..."),
                Pos("UIDVALIDITY 100 matches the plan"),
                Pos("Checking threads: new messages since the plan: 0"),
                Pos("Fetching live metadata for 5 planned message(s)..."),
                Pos("Live metadata: 5/5"),
                Pos("Dry run complete")
            };
            Assert.Equal(order.OrderBy(i => i), order);
            Assert.DoesNotContain('\u001b', text);

            // Old plan through the CLI: the slow-path notice is printed once as a warning on stderr.
            ExecSql(dbPath, "UPDATE plan_messages SET snapshot_last_uid = NULL;");
            var legacyOut = new StringWriter();
            var legacyErr = new StringWriter();
            Assert.Equal(0, await CliDispatcher.RunAsync(
                ["--apply", planId, "--account", "personal", "--dry-run", "--plain", "--config", cfgPath],
                legacyOut, legacyErr, _ => null,
                isInputRedirected: false, isOutputRedirected: false,
                credentialStore: credStore, clock: () => NowUtc,
                labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero));
            Assert.Single(Regex.Matches(legacyErr.ToString(), Regex.Escape("Warning: " + CleanupRunner.SlowThreadCheckNotice)));
            Assert.Contains("Using non-default config", legacyErr.ToString());
            Assert.Contains("imap.gmail.com:993", legacyErr.ToString());

            // --thorough-threads is ignored (with a warning on stderr) outside --apply.
            var hintOut = new StringWriter();
            var hintErr = new StringWriter();
            await CliDispatcher.RunAsync(["--schema", "--thorough-threads"], hintOut, hintErr, _ => null, isInputRedirected: true);
            Assert.Contains("--thorough-threads is ignored", hintErr.ToString());
            Assert.DoesNotContain("Warning: Warning:", hintErr.ToString());

            // Hostile folder names in progress lines: plain strips control chars, rich escapes markup instead of interpreting it.
            const string hostile = "Opened [red]x[/] \u001b[31mEVIL\u0007";
            var plainOut = new StringWriter();
            var plainConsole = AnsiConsole.Create(new AnsiConsoleSettings { Ansi = AnsiSupport.No, Out = new AnsiConsoleOutput(plainOut) });
            new ConsoleUi(plainConsole, plainConsole, plain: true, plainOut: plainOut, plainErr: new StringWriter()).WriteInfo(hostile);
            Assert.DoesNotContain('\u001b', plainOut.ToString());
            Assert.DoesNotContain('\u0007', plainOut.ToString());
            Assert.Contains("[red]x[/]", plainOut.ToString());

            var richOut = new StringWriter();
            var richConsole = AnsiConsole.Create(new AnsiConsoleSettings { Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors, Interactive = InteractionSupport.No, Out = new AnsiConsoleOutput(richOut) });
            richConsole.Profile.Width = 200;
            new ConsoleUi(richConsole, richConsole, plain: false).WriteInfo(hostile);
            Assert.Contains("[red]x[/]", richOut.ToString());
            Assert.DoesNotContain('\u001b', richOut.ToString());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    // Records whether a live display was still drawing at the moment the typed prompt is read.
    private sealed class PromptProbeReader(ConsoleUi ui, StringWriter output, string answer) : TextReader
    {
        public bool? LiveDisplayActiveAtPrompt { get; private set; }
        public string OutputAtPrompt { get; private set; } = "";

        public override string? ReadLine()
        {
            LiveDisplayActiveAtPrompt = ui.IsLiveDisplayActive;
            OutputAtPrompt = StripAnsi(output.ToString());
            return answer;
        }
    }

    private static string StripAnsi(string text) => Regex.Replace(text, @"\x1b\[[0-9;?]*[A-Za-z]", "");

    private static (ConsoleUi Ui, StringWriter Out, StringWriter Err) CreateRichUi(bool ansi = true, int width = 160)
    {
        var outW = new StringWriter();
        var errW = new StringWriter();
        IAnsiConsole Make(StringWriter w)
        {
            var c = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = ansi ? AnsiSupport.Yes : AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = ansi ? InteractionSupport.Yes : InteractionSupport.No,
                Out = new AnsiConsoleOutput(w)
            });
            c.Profile.Width = width;
            c.Profile.Capabilities.Unicode = false;
            return c;
        }

        return (new ConsoleUi(Make(outW), Make(errW), plain: false, plainOut: outW, plainErr: errW), outW, errW);
    }

    [Fact]
    public async Task Cli_ApplyAndUndo_RichMode_HeaderLiveBarsPromptAfterProgress_ResultPanelAndUndoHint()
    {
        var dir = CreateTempDir();
        try
        {
            var (_, _, planId, fake) = SeedFiveMessageThreadPlan(dir);
            var cfgPath = Path.Combine(dir, "accounts.json");
            var credStore = new FakeCredentialStore(isAvailable: true);
            credStore.Set("personal", "app-pw-1234", "imap.gmail.com|993|me@example.com");

            // Narrower than the undo hint, which must still come out on one line.
            var (ui, outW, errW) = CreateRichUi(width: 100);
            var probe = new PromptProbeReader(ui, outW, "LABEL 5");
            var code = await CliDispatcher.RunAsync(
                ["--apply", planId, "--account", "personal", "--config", cfgPath],
                outW, errW, _ => null,
                isInputRedirected: false, isOutputRedirected: false,
                credentialStore: credStore, clock: () => NowUtc,
                stdin: probe, labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero, consoleUi: ui);

            Assert.Equal(0, code);
            Assert.Contains("Using non-default config", StripAnsi(errW.ToString()));
            Assert.DoesNotContain("Errors", StripAnsi(errW.ToString()));
            Assert.False(probe.LiveDisplayActiveAtPrompt);
            Assert.False(ui.IsLiveDisplayActive);

            // Before the prompt: header panel, then phase rows that all finished (bar reached 5/5).
            var beforePrompt = probe.OutputAtPrompt;
            var promptAt = beforePrompt.IndexOf("Type LABEL 5 to confirm", StringComparison.Ordinal);
            Assert.True(promptAt > 0, beforePrompt);
            int Before(string s) { var i = beforePrompt.IndexOf(s, StringComparison.Ordinal); Assert.True(i >= 0 && i < promptAt, $"Missing '{s}' before prompt in:\n{beforePrompt}"); return i; }
            Assert.True(Before("otto-zampe (apply)") < Before(CleanupRunner.ConnectStep));
            Before("account:  personal");
            Before("folder:   [Gmail]/All Mail");
            Before($"plan id:  {planId}");
            Before("plan age:");
            Before("label:    OttoZampe/junk-20261127-1200");
            Before("uidvalidity ok");
            Before(CleanupRunner.ThreadCheckStep);
            Before("no new mail");
            Before(CleanupRunner.MetadataStep);
            Before("5/5");
            Assert.Contains(" done ", beforePrompt[beforePrompt.LastIndexOf(CleanupRunner.MetadataStep, StringComparison.Ordinal)..]);
            Before("Senders to label");
            Before("To label");
            // Rich preview panel repeats Account and Label right above the prompt (S3).
            var applyPreviewTail = beforePrompt[beforePrompt.LastIndexOf("Preview", StringComparison.Ordinal)..];
            Assert.Contains("Account", applyPreviewTail);
            Assert.Contains("personal", applyPreviewTail);
            Assert.Contains("Label", applyPreviewTail);
            Assert.Contains("OttoZampe/junk-20261127-1200", applyPreviewTail);
            Assert.DoesNotContain("Connecting to personal", beforePrompt);
            Assert.DoesNotContain("Live metadata: 5/5", beforePrompt);

            // After the prompt: the labelling bar, the result panel and an undo hint for the running build.
            var afterPrompt = StripAnsi(outW.ToString())[promptAt..];
            Assert.Contains("Label OttoZampe/junk-20261127-1200", afterPrompt);
            Assert.Contains("5/5", afterPrompt);
            Assert.Contains("Applied", afterPrompt);
            Assert.Contains("Labelled", afterPrompt);
            Assert.Contains("Elapsed", afterPrompt);
            var runId = Regex.Match(afterPrompt, @"run-\d{8}-\d{6}-[0-9a-f]{8}").Value;
            Assert.NotEmpty(runId);
            var dll = Path.Combine(AppContext.BaseDirectory, "OttoZampe.dll");
            var hint = $"To undo: dotnet \"{dll}\" --undo {runId} --account \"personal\"";
            Assert.True(hint.Length > 100);
            Assert.Contains(hint, afterPrompt);
            Assert.Single(fake.AddedBatches);

            // Undo: same layout, removal bar, result panel; prompt only after the display stopped.
            var (undoUi, undoOut, undoErr) = CreateRichUi();
            var undoProbe = new PromptProbeReader(undoUi, undoOut, "UNDO 5");
            Assert.Equal(0, await CliDispatcher.RunAsync(
                ["--undo", runId, "--account", "personal", "--config", cfgPath],
                undoOut, undoErr, _ => null,
                isInputRedirected: false, isOutputRedirected: false,
                credentialStore: credStore, clock: () => NowUtc,
                stdin: undoProbe, labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero, consoleUi: undoUi));
            Assert.False(undoProbe.LiveDisplayActiveAtPrompt);
            var undoBefore = undoProbe.OutputAtPrompt;
            Assert.Contains("otto-zampe (undo)", undoBefore);
            Assert.Contains($"run id:   {runId}", undoBefore);
            Assert.Contains("Type UNDO 5 to confirm", undoBefore);
            Assert.Contains("To undo", undoBefore);
            var undoPreviewTail = undoBefore[undoBefore.LastIndexOf("Preview", StringComparison.Ordinal)..];
            Assert.Contains("Account", undoPreviewTail);
            Assert.Contains("personal", undoPreviewTail);
            Assert.Contains("Label", undoPreviewTail);
            Assert.Contains("OttoZampe/junk-20261127-1200", undoPreviewTail);
            var undoAfter = StripAnsi(undoOut.ToString())[undoBefore.Length..];
            Assert.Contains("Remove OttoZampe/junk-20261127-1200", undoAfter);
            Assert.Contains("5/5", undoAfter);
            Assert.Contains("Undone", undoAfter);
            Assert.Contains("Removed", undoAfter);
            Assert.Single(fake.RemovedBatches);        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Cli_Apply_RichMode_SlowThreadPath_WarnsDuringLiveDisplay_AndCountsSearches()
    {
        var dir = CreateTempDir();
        try
        {
            var (dbPath, _, planId, fake) = SeedFiveMessageThreadPlan(dir);
            ExecSql(dbPath, "UPDATE plan_messages SET snapshot_last_uid = NULL;");
            var credStore = new FakeCredentialStore(isAvailable: true);
            credStore.Set("personal", "app-pw-1234", "imap.gmail.com|993|me@example.com");

            var (ui, outW, errW) = CreateRichUi();
            Assert.Equal(0, await CliDispatcher.RunAsync(
                ["--apply", planId, "--account", "personal", "--dry-run", "--config", Path.Combine(dir, "accounts.json")],
                outW, errW, _ => null, isInputRedirected: false, isOutputRedirected: false,
                credentialStore: credStore, clock: () => NowUtc,
                labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero, consoleUi: ui));
            Assert.False(ui.IsLiveDisplayActive);
            var text = StripAnsi(outW.ToString());
            var errText = StripAnsi(errW.ToString());
            Assert.Contains("Warning:", errText);
            Assert.Contains("no scan snapshot", errText);
            Assert.Contains("3 searched", text);
            Assert.Contains("otto-zampe (apply, dry run)", text);
            Assert.Contains("Dry run complete", text);
            Assert.Equal(3, fake.ThreadSearchCount);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Apply_RichMode_FailureOrCancelStopsDisplayCleanly_AndRowsShowStopped()
    {
        var dir = CreateTempDir();
        try
        {
            var (dbPath, account, planId, fake) = SeedFiveMessageThreadPlan(dir);
            using var store = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

            // Cancelled during the thread check: the 'using' stops the display before the exception reaches the caller.
            var (ui, outW, _) = CreateRichUi();
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                using var steps = ui.CreateCleanupProgress();
                await CleanupRunner.ApplyAsync(store, account, fake, new ApplyOptions(planId, "personal"),
                    _ => Assert.Fail("no preview after cancel"),
                    _ =>
                    {
                        Assert.Fail("no prompt after cancel");
                        return null;
                    },
                    nowUtc: NowUtc, batchDelay: TimeSpan.Zero, cancellationToken: cts.Token, reporter: steps);
            });
            Assert.False(ui.IsLiveDisplayActive);
            var text = StripAnsi(outW.ToString());
            Assert.Contains("uidvalidity ok", text);
            Assert.Contains("stopped", text);
            Assert.Contains("not run", text);

            // UIDVALIDITY mismatch through the CLI: display stopped, error goes to the error panel.
            fake.LiveUidValidity = 999;
            var credStore = new FakeCredentialStore(isAvailable: true);
            credStore.Set("personal", "app-pw-1234", "imap.gmail.com|993|me@example.com");
            var (cliUi, cliOut, cliErr) = CreateRichUi();
            Assert.Equal(1, await CliDispatcher.RunAsync(
                ["--apply", planId, "--account", "personal", "--config", Path.Combine(dir, "accounts.json")],
                cliOut, cliErr, _ => null, isInputRedirected: false, isOutputRedirected: false,
                credentialStore: credStore, clock: () => NowUtc, stdin: new StringReader(""),
                labelerFactory: (_, _) => fake, batchDelay: TimeSpan.Zero, consoleUi: cliUi));
            Assert.False(cliUi.IsLiveDisplayActive);
            Assert.Contains("stopped", cliOut.ToString());
            Assert.Contains("Errors", cliErr.ToString());
            Assert.Contains("UIDVALIDITY mismatch", cliErr.ToString());
            Assert.DoesNotContain("app-pw-1234", cliOut.ToString() + cliErr.ToString());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Cli_Plan_RichTableShowsPhaseBarsAndHeader_JsonAndPlainStayClean()
    {
        var dir = CreateTempDir();
        try
        {
            SeedFiveMessageThreadPlan(dir);
            var cfgPath = Path.Combine(dir, "accounts.json");

            var (ui, outW, _) = CreateRichUi();
            Assert.Equal(0, await CliDispatcher.RunAsync(["--plan", "--config", cfgPath], outW, new StringWriter(), _ => null,
                isInputRedirected: true, clock: () => NowUtc.AddMinutes(5), consoleUi: ui));
            var text = StripAnsi(outW.ToString());
            int Pos(string s) { var i = text.IndexOf(s, StringComparison.Ordinal); Assert.True(i >= 0, $"Missing '{s}' in:\n{text}"); return i; }
            Assert.True(Pos(CleanupPlanner.ReadStep) < Pos(DatabaseQuery.UntrustedCompactHeader));
            Pos(CleanupPlanner.EvaluateStep);
            Pos(CleanupPlanner.SaveStep);
            Pos("1/1");
            Assert.True(Pos(DatabaseQuery.UntrustedCompactHeader) < Pos("otto-zampe (plan)"));
            Pos("plan id:");
            Pos("accounts: personal");
            Assert.False(ui.IsLiveDisplayActive);

            // JSON on stdout gets no live display mixed in.
            var (jsonUi, jsonConsoleOut, _) = CreateRichUi();
            var jsonOut = new StringWriter();
            Assert.Equal(0, await CliDispatcher.RunAsync(["--plan", "--format", "json", "--config", cfgPath], jsonOut, new StringWriter(), _ => null,
                isInputRedirected: true, clock: () => NowUtc.AddMinutes(6), consoleUi: jsonUi));
            using (JsonDocument.Parse(jsonOut.ToString())) { }
            Assert.DoesNotContain(CleanupPlanner.ReadStep, jsonConsoleOut.ToString());

            // Plain table: unchanged compact text, no step rows.
            var plainOut = new StringWriter();
            Assert.Equal(0, await CliDispatcher.RunAsync(["--plan", "--config", cfgPath], plainOut, new StringWriter(), _ => null,
                isInputRedirected: true, isOutputRedirected: true, clock: () => NowUtc.AddMinutes(7)));
            Assert.StartsWith(DatabaseQuery.UntrustedCompactHeader, plainOut.ToString());
            Assert.DoesNotContain(CleanupPlanner.ReadStep, plainOut.ToString());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void RichCleanupPanels_EscapeHostileText_AndPlainResultLinesStayUnchanged()
    {
        const string hostile = "acc[red]x[/]\u001b[31m\u0007";
        var (ui, outW, _) = CreateRichUi(ansi: false, width: 200);
        ui.WriteCleanupHeader(new CleanupHeader("apply", hostile, "[Gmail]/All [b]Mail", "OttoZampe/junk-1", "Plan ID", "p[bold]1", "2026-11-27T10:00:00Z", TimeSpan.FromHours(2), DryRun: true));
        var skipped = new Dictionary<string, int> { ["starred"] = 2, ["[red]evil[/]"] = 1 };
        ui.WriteApplyPreview(new ApplyPreview("p1", hostile, "f", "OttoZampe/junk-1", 3, skipped, DryRun: true, "2026-11-27T10:00:00Z", TimeSpan.FromHours(2),
            [new ActionSenderBreakdownRow("[link]x@y.example[/]", 3, HumanOverride: true)]));
        ui.WriteApplyResult(new ApplyResult("run-1", "p1", hostile, "f", "OttoZampe/junk-1", 3, 3, skipped, DryRun: false, Aborted: false), TimeSpan.FromSeconds(65));
        ui.WriteUndoResult(new UndoResult("run-1", [new UndoAccountResult(hostile, "f", "OttoZampe/junk-1", 3, 3, skipped, Aborted: false)], 3, false), TimeSpan.FromSeconds(5));
        var text = outW.ToString();
        Assert.Contains("otto-zampe (apply, dry run)", text);
        Assert.Contains("acc[red]x[/][31m", text);
        Assert.Contains("[Gmail]/All [b]Mail", text);
        Assert.Contains("p[bold]1", text);
        Assert.Contains("2h 0m ago", text);
        Assert.Contains("[link]x@y.example[/] (human)", text);
        Assert.Contains("[red]evil[/]", text);
        Assert.Contains("00:01:05", text);
        Assert.Contains("Removed", text);
        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain('\u0007', text);

        // Plain mode keeps the exact result lines the CLI printed before (and no header block of its own).
        var plainOut = new StringWriter();
        var dummy = AnsiConsole.Create(new AnsiConsoleSettings { Ansi = AnsiSupport.No, Out = new AnsiConsoleOutput(plainOut) });
        var plainUi = new ConsoleUi(dummy, dummy, plain: true, plainOut: plainOut, plainErr: new StringWriter());
        Assert.Null(plainUi.CreateCleanupProgress());
        plainUi.WriteCleanupHeader(new CleanupHeader("apply", "a", "f", "l", "Plan ID", "p"));
        plainUi.WriteApplyResult(new ApplyResult("run-1", "p1", "a", "f", "OttoZampe/junk-1", 3, 3, skipped, false, false), TimeSpan.Zero);
        plainUi.WriteUndoResult(new UndoResult("run-1", [], 3, false), TimeSpan.Zero);
        Assert.Equal(
            "Applied label 'OttoZampe/junk-1' to 3 message(s). Run ID: run-1" + Environment.NewLine +
            "Undo complete for run 'run-1': removed label from 3 message(s)." + Environment.NewLine,
            plainOut.ToString());
    }

    [Fact]
    public void Plan_ThreadWithAllMailCopyLackingGmailKey_IsThreadUnsafe()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = new List<ScannedMessage>();
                for (uint u = 1; u <= 5; u++)
                    msgs.Add(MakePromoMessage("personal", "promo@shop.example", u, gmThreadId: 7100 + u));
                // UID 6 shares thread 7101 with UID 1 but has no X-GM-MSGID, so it could never be planned.
                msgs.Add(MakePromoMessage("personal", "promo@shop.example", 6, gmThreadId: 7101) with { GmailMessageId = null });
                store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, 6, 6)], msgs);
                store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
            }

            var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            Assert.Equal(4, plan.TotalEligibleMessages);
            Assert.Equal(1, plan.Accounts[0].ExcludedMessagesByReason[CleanupReasons.ThreadUnsafe]);
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM plan_messages WHERE uid IN (1, 6);"));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ConfirmationMismatch_ShowsExpectedAndSanitizedTypedText_AndKeepsExitCode1()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var cfgPath = WriteAccountsConfig(dir, "personal", "me@example.com");
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                var msgs = Enumerable.Range(1, 3)
                    .Select(i => MakePromoMessage("personal", "promo@shop.example", (uint)i, gmThreadId: 9100UL + (ulong)i))
                    .ToList();
                store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, 3, 3)], msgs);
            }

            // 1. --set-verdict junk: trailing space stays visible inside quotes.
            var svErr = new StringWriter();
            var svCode = await CliDispatcher.RunAsync(
                ["--set-verdict", "promo@shop.example", "junk", "--config", cfgPath, "--plain"],
                new StringWriter(), svErr, _ => null, isInputRedirected: false, isOutputRedirected: false,
                stdin: new StringReader("APPROVE 1 \n"));
            Assert.Equal(1, svCode);
            Assert.Contains("Aborted; no changes made.", svErr.ToString());
            Assert.Contains("Expected 'APPROVE 1' (got 'APPROVE 1 ')", svErr.ToString());

            // 2. --import-verdicts --approve: control/bidi chars in typed text are stripped.
            var csvPath = Path.Combine(dir, "verdicts.csv");
            File.WriteAllText(csvPath, "sender_address,verdict,note\npromo@shop.example,junk,bulk\n");
            var impErr = new StringWriter();
            var impCode = await CliDispatcher.RunAsync(
                ["--import-verdicts", csvPath, "--approve", "--config", cfgPath, "--plain"],
                new StringWriter(), impErr, _ => null, isInputRedirected: false, isOutputRedirected: false,
                stdin: new StringReader("approve 1\u001b[31m\u202e\u0007\n"));
            Assert.Equal(1, impCode);
            var impErrText = impErr.ToString();
            Assert.Contains("Aborted; no changes made.", impErrText);
            Assert.Contains("Expected 'APPROVE 1'", impErrText);
            Assert.Contains("approve 1[31m", impErrText);
            Assert.DoesNotContain('\u001b', impErrText);
            Assert.DoesNotContain('\u202e', impErrText);
            Assert.DoesNotContain('\u0007', impErrText);

            // Approve the verdict and create a plan so we can test --apply and --undo aborts.
            using (var store = new StateStore(dbPath, TextWriter.Null, allowMigrate: false))
                store.SetVerdict("promo@shop.example", "junk", null, source: "cli");
            var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);

            var credStore = new FakeCredentialStore();
            credStore.Set("personal", "app-pw-1234", "imap.gmail.com|993|me@example.com");

            FakeMessageLabeler MakeFake()
            {
                var f = new FakeMessageLabeler { LiveUidValidity = 100 };
                for (uint u = 1; u <= 3; u++)
                    f.LiveMessages[u] = new LiveMessageMetadata(u, 10_000UL + u, 9100UL + u, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");
                return f;
            }

            // 3. --apply: lowercase token shows expected LABEL 3 and typed text.
            var applyErr = new StringWriter();
            var applyCode = await CliDispatcher.RunAsync(
                ["--apply", plan.PlanId!, "--account", "personal", "--config", cfgPath, "--plain"],
                new StringWriter(), applyErr, _ => null, isInputRedirected: false, isOutputRedirected: false,
                credentialStore: credStore, labelerFactory: (_, _) => MakeFake(),
                stdin: new StringReader("label 3\n"), clock: () => NowUtc, batchDelay: TimeSpan.Zero);
            Assert.Equal(1, applyCode);
            Assert.Contains("Aborted; no changes made.", applyErr.ToString());
            Assert.Contains("Expected 'LABEL 3' (got 'label 3')", applyErr.ToString());

            // Actually apply so we can test --undo abort on EOF.
            var liveFake = MakeFake();
            var applyOkOut = new StringWriter();
            var applyOk = await CliDispatcher.RunAsync(
                ["--apply", plan.PlanId!, "--account", "personal", "--config", cfgPath, "--plain"],
                applyOkOut, new StringWriter(), _ => null, isInputRedirected: false, isOutputRedirected: false,
                credentialStore: credStore, labelerFactory: (_, _) => liveFake,
                stdin: new StringReader("LABEL 3\n"), clock: () => NowUtc, batchDelay: TimeSpan.Zero);
            Assert.Equal(0, applyOk);
            var runId = Regex.Match(applyOkOut.ToString(), @"Run ID:\s*(\S+)").Groups[1].Value;
            Assert.False(string.IsNullOrEmpty(runId));

            // 4. --undo: EOF shows expected UNDO 3 and end of input.
            var undoErr = new StringWriter();
            var undoCode = await CliDispatcher.RunAsync(
                ["--undo", runId, "--account", "personal", "--config", cfgPath, "--plain"],
                new StringWriter(), undoErr, _ => null, isInputRedirected: false, isOutputRedirected: false,
                credentialStore: credStore, labelerFactory: (_, _) => liveFake,
                stdin: new StringReader(""), clock: () => NowUtc, batchDelay: TimeSpan.Zero);
            Assert.Equal(1, undoCode);
            Assert.Contains("Aborted; no changes made.", undoErr.ToString());
            Assert.Contains("Expected 'UNDO 3' (end of input)", undoErr.ToString());

            // 5. --rebind-credentials: invisible char in matching text is called out instead of showing identical strings.
            var rebindStore = new FakeCredentialStore();
            rebindStore.Set("personal", "app-pw-1234", "imap.old.example|993|me@example.com");
            var rebindErr = new StringWriter();
            var rebindCode = await CliDispatcher.RunAsync(
                ["--rebind-credentials", "--config", cfgPath, "--plain"],
                new StringWriter(), rebindErr, _ => null, isInputRedirected: false, isOutputRedirected: false,
                credentialStore: rebindStore,
                stdin: new StringReader("REBIND 1\u200b\n"));
            Assert.Equal(1, rebindCode);
            Assert.Contains("Aborted; no changes made.", rebindErr.ToString());
            Assert.Contains("Expected 'REBIND 1' (input contained hidden characters)", rebindErr.ToString());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void Plan_NonJunkSendersAreSkippedWithoutAffectingPlanOutputOrThreadSafety()
    {
        var dir = CreateTempDir();
        try
        {
            var baseDb = Path.Combine(dir, "base.db");
            var extraDb = Path.Combine(dir, "extra.db");

            void Seed(string dbPath, bool includeExtraNonJunkSenders)
            {
                var msgs = new List<ScannedMessage>();
                uint uid = 1;

                // Eligible agent junk (5 clean messages + 1 message sharing thread 88001 with a keep sender -> thread_unsafe).
                for (int i = 0; i < 5; i++)
                    msgs.Add(MakePromoMessage("personal", "eligible@shop.example", uid, gmMsgId: 20_000UL + uid, gmThreadId: 80_000UL + uid++));
                msgs.Add(MakePromoMessage("personal", "eligible@shop.example", uid, gmMsgId: 20_000UL + uid, gmThreadId: 88_001UL));
                uid++;
                // Non-reply message from a keep sender in the junk sender's thread must still block that thread.
                msgs.Add(MakePromoMessage("personal", "friend@keep.example", uid, gmMsgId: 20_000UL + uid, gmThreadId: 88_001UL, subject: "Follow-up", listUnsub: null));
                uid++;

                // Skipped agent junk: has a transactional subject (meets MinSenderMessages = 5).
                for (int i = 0; i < 5; i++)
                {
                    var subj = i == 0 ? "Your invoice #42" : "Weekly deals 50% off";
                    msgs.Add(MakePromoMessage("personal", "txjunk@shop.example", uid, gmMsgId: 20_000UL + uid, gmThreadId: 81_000UL + uid++, subject: subj));
                }

                // Eligible human-override junk: 1 message with a clean subject (below MinSenderMessages, overridden by human).
                msgs.Add(MakePromoMessage("personal", "humanjunk@shop.example", uid, gmMsgId: 20_000UL + uid, gmThreadId: 82_000UL + uid++));

                // Skipped human junk: protected domain (paypal.com).
                msgs.Add(MakePromoMessage("personal", "promo@paypal.com", uid, gmMsgId: 20_000UL + uid, gmThreadId: 83_000UL + uid++));

                if (includeExtraNonJunkSenders)
                {
                    var nonJunkSpecs = new (string Sender, string? Verdict, string Source)[]
                    {
                        ("unverdicted@news.example", null, ""),
                        ("keep-agent@bank.example", "keep", "agent"),
                        ("keep-human@bank.example", "keep", "cli"),
                        ("mixed-agent@store.example", "mixed", "agent"),
                        ("mixed-human@store.example", "mixed", "cli"),
                        ("unsure-agent@misc.example", "unsure", "agent"),
                        ("unsure-human@misc.example", "unsure", "cli")
                    };
                    var subjects = new[] { "Reset your password", "50% off sale", "", "Regular newsletter" };
                    foreach (var (sender, _, _) in nonJunkSpecs)
                    {
                        foreach (var subj in subjects)
                            msgs.Add(MakePromoMessage("personal", sender, uid, gmMsgId: 20_000UL + uid, gmThreadId: 84_000UL + uid++, subject: subj));
                    }

                    using var store = new StateStore(dbPath, TextWriter.Null);
                    store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, uid - 1, (int)(uid - 1), SpecialUse: "All")], msgs);
                    store.SetVerdict("eligible@shop.example", "junk", null, source: "agent");
                    store.SetVerdict("friend@keep.example", "keep", null, source: "cli");
                    store.SetVerdict("txjunk@shop.example", "junk", null, source: "agent");
                    store.SetVerdict("humanjunk@shop.example", "junk", null, source: "cli");
                    store.SetVerdict("promo@paypal.com", "junk", null, source: "cli");
                    foreach (var (sender, verdict, source) in nonJunkSpecs)
                    {
                        if (verdict is not null)
                            store.SetVerdict(sender, verdict, null, source: source);
                    }
                    return;
                }

                using (var store = new StateStore(dbPath, TextWriter.Null))
                {
                    store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, uid - 1, (int)(uid - 1), SpecialUse: "All")], msgs);
                    store.SetVerdict("eligible@shop.example", "junk", null, source: "agent");
                    store.SetVerdict("friend@keep.example", "keep", null, source: "cli");
                    store.SetVerdict("txjunk@shop.example", "junk", null, source: "agent");
                    store.SetVerdict("humanjunk@shop.example", "junk", null, source: "cli");
                    store.SetVerdict("promo@paypal.com", "junk", null, source: "cli");
                }
            }

            Seed(baseDb, includeExtraNonJunkSenders: false);
            Seed(extraDb, includeExtraNonJunkSenders: true);

            var basePlan = CleanupPlanner.CreatePlan(baseDb, CleanupPolicy.Default, new PlanOptions(), NowUtc);
            var extraPlan = CleanupPlanner.CreatePlan(extraDb, CleanupPolicy.Default, new PlanOptions(), NowUtc);

            Assert.Equal(basePlan.PlanId, extraPlan.PlanId);
            Assert.Equal(CleanupPlanner.FormatPlanCompact(basePlan), CleanupPlanner.FormatPlanCompact(extraPlan));
            Assert.Equal(CleanupPlanner.FormatPlanJson(basePlan), CleanupPlanner.FormatPlanJson(extraPlan));
            Assert.Equal(6, extraPlan.TotalEligibleMessages);
            var acc = Assert.Single(extraPlan.Accounts);
            Assert.Equal(2, acc.EligibleSenders.Count);
            Assert.Equal(2, acc.SkippedSenders.Count);
            Assert.Equal(1, acc.ExcludedMessagesByReason[CleanupReasons.ThreadUnsafe]);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }
}
