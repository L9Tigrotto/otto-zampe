using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OttoZampe;
using Spectre.Console;
using static OttoZampe.Tests.CleanupFixtures;

namespace OttoZampe.Tests;

[Collection(SqliteTempDirCollection.Name)]
public class PlannerTests
{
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
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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

    private static CleanupPlanResult SeedHumanJunkOverridePlan(string dir)
    {
        var dbPath = Path.Combine(dir, "state.db");
        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
            var msgs = new List<ScannedMessage>();
            uint uid = 1;

            // Human-approved junk sender failing statistical rules (0% unsub, >10% important, has tx, conv, starred, too-recent, unsafe thread):
            // only the 2 clean old non-tx non-conv non-starred safe-thread messages must be eligible.
            msgs.Add(MakePromoMessage("gmail1", "override-mix@shop.example", uid++, listUnsub: null, labels: ["\\Inbox", "\\Important"], subject: "Clearance sale #1"));
            msgs.Add(MakePromoMessage("gmail1", "override-mix@shop.example", uid++, listUnsub: null, labels: ["\\Inbox", "\\Important"], subject: "Clearance sale #2"));
            msgs.Add(MakePromoMessage("gmail1", "override-mix@shop.example", uid++, listUnsub: null, subject: "Your invoice #999"));
            msgs.Add(MakePromoMessage("gmail1", "override-mix@shop.example", uid++, listUnsub: null, isConversation: true, subject: "Re: quick question"));
            msgs.Add(MakePromoMessage("gmail1", "override-mix@shop.example", uid++, listUnsub: null, labels: ["\\Inbox", "\\Starred"], subject: "Starred promo"));
            msgs.Add(MakePromoMessage("gmail1", "override-mix@shop.example", uid++, listUnsub: null, date: RecentDate, subject: "Recent promo"));
            msgs.Add(MakePromoMessage("gmail1", "override-mix@shop.example", uid++, listUnsub: null, gmThreadId: 77_777UL, subject: "Thread with other sender"));
            msgs.Add(MakePromoMessage("gmail1", "other@personal.example", uid++, listUnsub: null, gmThreadId: 77_777UL, folder: "INBOX", uidValidity: 200, subject: "Reply in thread"));

            // Human-approved junk sender failing min_sender_messages (only 2 clean messages) -> eligible via override.
            msgs.Add(MakePromoMessage("gmail1", "override-few@shop.example", uid++, subject: "Small sender deal #1"));
            msgs.Add(MakePromoMessage("gmail1", "override-few@shop.example", uid++, subject: "Small sender deal #2"));

            // Human-approved junk sender failing min_sender_messages where ALL messages are too recent -> skipped only as too_recent.
            msgs.Add(MakePromoMessage("gmail1", "override-recent@shop.example", uid++, date: RecentDate, subject: "Brand new #1"));
            msgs.Add(MakePromoMessage("gmail1", "override-recent@shop.example", uid++, date: RecentDate, subject: "Brand new #2"));

            // Agent-proposed junk sender failing min_sender_messages + low_unsub -> blocked by statistical rules.
            msgs.Add(MakePromoMessage("gmail1", "agent-small@shop.example", uid++, listUnsub: null, subject: "Agent small #1"));
            msgs.Add(MakePromoMessage("gmail1", "agent-small@shop.example", uid++, listUnsub: null, subject: "Agent small #2"));

            // Human-approved junk sender on protected domain failing stats -> blocked with ONLY 'protected'.
            msgs.Add(MakePromoMessage("gmail1", "promo@paypal.com", uid++, listUnsub: null, subject: "Protected promo #1"));
            msgs.Add(MakePromoMessage("gmail1", "promo@paypal.com", uid++, listUnsub: null, subject: "Protected promo #2"));

            // Human-approved junk sender that already passes all statistical rules -> eligible, NOT tagged as override.
            for (int i = 0; i < 6; i++)
                msgs.Add(MakePromoMessage("gmail1", "normal-pass@shop.example", uid++, subject: $"Regular newsletter #{i + 1}"));

            // Human keep / mixed / unsure senders -> still blocked.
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

            // Account without Gmail all folder with a human-approved junk sender -> still refused with no_all_folder.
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

        return CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
    }

    [Fact]
    public void Plan_HumanJunkOverride_AppliesMessageRulesAndAllowsLowVolumeHumanJunk()
    {
        using var tmp = new TempDir("cleanup");
        var plan = SeedHumanJunkOverridePlan(tmp.Path);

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

        var skippedRecent = Assert.Single(gmailAcc.SkippedSenders, s => s.Sender == "override-recent@shop.example");
        Assert.Equal([CleanupReasons.TooRecent], skippedRecent.Reasons);

        var skippedAgent = Assert.Single(gmailAcc.SkippedSenders, s => s.Sender == "agent-small@shop.example");
        Assert.Contains(CleanupReasons.FewMessages, skippedAgent.Reasons);
        Assert.Contains(CleanupReasons.LowUnsub, skippedAgent.Reasons);

        Assert.DoesNotContain(gmailAcc.EligibleSenders, s => s.Sender.StartsWith("human-", StringComparison.Ordinal));
    }

    [Fact]
    public void Plan_HumanJunkOverride_StillBlocksProtectedDomainsAndAccountsWithoutAllFolder()
    {
        using var tmp = new TempDir("cleanup");
        var plan = SeedHumanJunkOverridePlan(tmp.Path);

        var gmailAcc = Assert.Single(plan.Accounts, a => a.Account == "gmail1");
        var skippedProt = Assert.Single(gmailAcc.SkippedSenders, s => s.Sender == "promo@paypal.com");
        Assert.Equal([CleanupReasons.Protected], skippedProt.Reasons);

        // imaponly still refused with no_all_folder even for human-approved junk.
        var imapAcc = Assert.Single(plan.Accounts, a => a.Account == "imaponly");
        Assert.True(imapAcc.Refused);
        var skippedNoAll = Assert.Single(imapAcc.SkippedSenders, s => s.Sender == "override-few@shop.example");
        Assert.Equal([CleanupReasons.NoAllFolder], skippedNoAll.Reasons);
    }

    [Fact]
    public void Plan_HumanJunkOverride_TagsOverrideSendersAcrossCompactRichAndJsonOutputs()
    {
        using var tmp = new TempDir("cleanup");
        var plan = SeedHumanJunkOverridePlan(tmp.Path);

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

    [Fact]
    public void Plan_MessageRules_ThreadSafety_AllFolderPrecondition_SnapshotAndDeterminism()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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

    [Fact]
    public void PlanOutput_HostileSubjectsSanitizedAndEscapedAcrossAllFormats()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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

    [Fact]
    public void Plan_SingleReadSnapshot_AllMailDetection_AndDoesNotPersistEmptyPlan()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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
        var plansBeforeEmpty = TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM plans;");
        var noAccPlan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(AccountFilter: "nonexistent"), NowUtc);
        Assert.False(noAccPlan.Persisted);
        Assert.Null(noAccPlan.PlanId);
        Assert.Contains("no matching accounts", CleanupPlanner.FormatPlanCompact(noAccPlan));

        var zeroEligiblePlan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(AccountFilter: "zeroeligible"), NowUtc);
        Assert.False(zeroEligiblePlan.Persisted);
        Assert.Null(zeroEligiblePlan.PlanId);
        Assert.Contains("0 eligible messages", CleanupPlanner.FormatPlanCompact(zeroEligiblePlan));
        Assert.Equal(plansBeforeEmpty, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM plans;"));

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

    [Fact]
    public async Task Plan_PrintsDryRunHintForEveryEligibleAccount()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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

        var (planCode, text, _) = await Cli.RunAsync(
            ["--plan", "--config", cfgPath], clock: () => NowUtc);
        Assert.Equal(0, planCode);
        Assert.Contains("--account \"first\" --dry-run", text);
        Assert.Contains("--account \"second\" --dry-run", text);
    }

    [Fact]
    public async Task Backfill_FullyCoveredWithDeletedLowestUids_RecordsFirstUid1_SoPlanAccepts_AndPartialFirstRunStaysIncomplete()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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

    [Fact]
    public void Plan_CachesThreadSafetyPerThread_HandlesLargeCleanAndUnsafeThreads()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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

    [Fact]
    public void Plan_ThreadWithAllMailCopyLackingGmailKey_IsThreadUnsafe()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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
        Assert.Equal(0L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM plan_messages WHERE uid IN (1, 6);"));
    }

    [Fact]
    public void Plan_NonJunkSendersAreSkippedWithoutAffectingPlanOutputOrThreadSafety()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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
}
