using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MailKit;
using Microsoft.Data.Sqlite;
using OttoZampe;
using Spectre.Console;
using static OttoZampe.Tests.CleanupFixtures;

namespace OttoZampe.Tests;

[Collection(SqliteTempDirCollection.Name)]
public class ApplyUndoTests
{
    private static (string DbPath, AccountConfig Account, string PlanId, string RunLabel) SeedSixteenMessageLiveCheckPlan(string dir)
    {
        var dbPath = Path.Combine(dir, "state.db");
        var cfgPath = WriteAccountsConfig(dir, "personal", "me@example.com");
        var account = ConfigLoader.Load(cfgPath)[0];
        var runLabel = CleanupRunner.FormatRunLabel(NowUtc);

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
        return (dbPath, account, plan.PlanId!, runLabel);
    }

    // Builds live state where UIDs 1..9 and 16 fail each distinct live check and UIDs 10..15 pass.
    private static FakeMessageLabeler BuildSixteenMessageLiveFake(string runLabel, uint uidValidity = 100)
    {
        const string promoSubj = "Weekly deals 50% off";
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

    [Fact]
    public async Task Apply_ExpiredPlan_RefusedBeforeOpeningImap()
    {
        using var tmp = new TempDir("cleanup");
        var (dbPath, account, planId, runLabel) = SeedSixteenMessageLiveCheckPlan(tmp.Path);
        using var storeOpen = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

        var expiredFake = BuildSixteenMessageLiveFake(runLabel);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CleanupRunner.ApplyAsync(
                storeOpen, account, expiredFake,
                new ApplyOptions(planId, "personal"),
                _ => { }, _ => "LABEL 6",
                nowUtc: NowUtc.AddDays(8), batchDelay: TimeSpan.Zero));
        Assert.Empty(expiredFake.OpenedFolders);
    }

    [Fact]
    public async Task Apply_UidValidityMismatch_AbortsWithNoLabelOrStoreCalls()
    {
        using var tmp = new TempDir("cleanup");
        var (dbPath, account, planId, runLabel) = SeedSixteenMessageLiveCheckPlan(tmp.Path);
        using var storeOpen = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

        var badUidValFake = BuildSixteenMessageLiveFake(runLabel, uidValidity: 999);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CleanupRunner.ApplyAsync(
                storeOpen, account, badUidValFake,
                new ApplyOptions(planId, "personal"),
                _ => { }, _ => "LABEL 6",
                nowUtc: NowUtc, batchDelay: TimeSpan.Zero));
        Assert.Empty(badUidValFake.CreatedLabels);
        Assert.Empty(badUidValFake.AddedBatches);
    }

    [Fact]
    public async Task Apply_DryRun_RunsLiveChecksAndSkipsWithoutCreatingOrApplyingLabels()
    {
        using var tmp = new TempDir("cleanup");
        var (dbPath, account, planId, runLabel) = SeedSixteenMessageLiveCheckPlan(tmp.Path);
        using var storeOpen = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

        var dryFake = BuildSixteenMessageLiveFake(runLabel);
        ApplyPreview? dryPreview = null;
        var dryRes = await CleanupRunner.ApplyAsync(
            storeOpen, account, dryFake,
            new ApplyOptions(planId, "personal", DryRun: true),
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
        Assert.Equal(0L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM actions;"));
    }

    [Fact]
    public async Task Apply_WrongConfirmationToken_AbortsWithNoLabelOrStoreCalls()
    {
        using var tmp = new TempDir("cleanup");
        var (dbPath, account, planId, runLabel) = SeedSixteenMessageLiveCheckPlan(tmp.Path);
        using var storeOpen = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

        foreach (var badToken in new[] { "", "label 6", "LABEL 7", "YES", "LABEL 6 " })
        {
            var abortFake = BuildSixteenMessageLiveFake(runLabel);
            var abortRes = await CleanupRunner.ApplyAsync(
                storeOpen, account, abortFake,
                new ApplyOptions(planId, "personal"),
                _ => { }, _ => badToken,
                nowUtc: NowUtc, batchDelay: TimeSpan.Zero);
            Assert.True(abortRes.Aborted);
            Assert.Equal(0, abortRes.LabelledCount);
            Assert.Empty(abortFake.CreatedLabels);
            Assert.Empty(abortFake.AddedBatches);
        }
    }

    [Fact]
    public async Task Apply_ExactConfirmation_LabelsEligibleAndSecondRunIsIdempotent()
    {
        using var tmp = new TempDir("cleanup");
        var (dbPath, account, planId, runLabel) = SeedSixteenMessageLiveCheckPlan(tmp.Path);
        using var storeOpen = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

        var applyFake = BuildSixteenMessageLiveFake(runLabel);
        var applyRes = await CleanupRunner.ApplyAsync(
            storeOpen, account, applyFake,
            new ApplyOptions(planId, "personal"),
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
        Assert.Equal(6L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'applied';"));

        // Idempotent second apply skips all already-recorded (actions) and already-labelled messages, making zero store calls.
        var secondRes = await CleanupRunner.ApplyAsync(
            storeOpen, account, applyFake,
            new ApplyOptions(planId, "personal"),
            _ => { }, _ => throw new InvalidOperationException("Nothing to label; must not prompt."),
            nowUtc: NowUtc, batchDelay: TimeSpan.Zero);
        Assert.Equal(0, secondRes.LabelledCount);
        Assert.Equal(6, secondRes.SkippedByReason[CleanupReasons.AlreadyApplied]);
        Assert.Equal(2, secondRes.SkippedByReason[CleanupReasons.AlreadyLabelled]);
        Assert.Single(applyFake.AddedBatches); // still 1 batch from first run

        // Also verify cross-minute idempotency via actions table (new run label timestamp still skips all 6 recorded messages).
        var laterFake = BuildSixteenMessageLiveFake(runLabel);
        laterFake.LiveMessages[8] = laterFake.LiveMessages[8] with { GmailLabels = ["\\Inbox", CleanupRunner.FormatRunLabel(NowUtc.AddMinutes(5))] };
        var thirdRes = await CleanupRunner.ApplyAsync(
            storeOpen, account, laterFake,
            new ApplyOptions(planId, "personal"),
            _ => { }, _ => throw new InvalidOperationException("Nothing to label; must not prompt."),
            nowUtc: NowUtc.AddMinutes(5), batchDelay: TimeSpan.Zero);
        Assert.Equal(0, thirdRes.LabelledCount);
        Assert.Equal(6, thirdRes.SkippedByReason[CleanupReasons.AlreadyApplied]);
        Assert.Empty(laterFake.AddedBatches);
    }

    [Fact]
    public async Task Undo_VerifiesMessageKeyAndConfirmationToken_RemovesLabelAndMarksUndone()
    {
        using var tmp = new TempDir("cleanup");
        var (dbPath, account, planId, runLabel) = SeedSixteenMessageLiveCheckPlan(tmp.Path);
        using var storeOpen = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

        var applyFake = BuildSixteenMessageLiveFake(runLabel);
        var applyRes = await CleanupRunner.ApplyAsync(
            storeOpen, account, applyFake,
            new ApplyOptions(planId, "personal"),
            _ => { }, expected => expected,
            nowUtc: NowUtc, batchDelay: TimeSpan.Zero);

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
        Assert.Equal(5L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'undone';"));
        Assert.Equal(1L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'applied';"));
    }

    [Fact]
    public async Task Apply_BatchesIn500UidChunks_CreatesLabelOnce_AndRespectsSenderAndLimit()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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

    private static async Task<(string CfgPath, string PlanId, FakeCredentialStore CredStore, FakeMessageLabeler Fake)> SeedSixMessageCliPlanAsync(string dir)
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

        var (planCode, planOut, _) = await Cli.RunAsync(
            ["--plan", "--format", "json", "--config", cfgPath],
            clock: () => NowUtc);
        Assert.Equal(0, planCode);
        using var planDoc = JsonDocument.Parse(planOut);
        var planId = planDoc.RootElement.GetProperty("plan_id").GetString()!;
        Assert.NotNull(planId);

        var credStore = new FakeCredentialStore(isAvailable: true);
        credStore.Set("personal", "app-pw-1234", "imap.gmail.com|993|me@example.com");

        var fake = new FakeMessageLabeler { LiveUidValidity = 100 };
        for (uint u = 1; u <= 6; u++)
            fake.LiveMessages[u] = new LiveMessageMetadata(u, 10_000UL + u, 20_000UL + u, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");

        return (cfgPath, planId, credStore, fake);
    }

    [Fact]
    public async Task Cli_Apply_RefusesRedirectedStdinOrStdout()
    {
        using var tmp = new TempDir("cleanup");
        var (cfgPath, planId, credStore, fake) = await SeedSixMessageCliPlanAsync(tmp.Path);

        var (codeStdin, _, errStdin) = await Cli.RunAsync(
            ["--apply", planId, "--account", "personal", "--config", cfgPath],
            isInputRedirected: true, isOutputRedirected: false,
            credentialStore: credStore, clock: () => NowUtc,
            labelerFactory: (_, _) => fake);
        Assert.Equal(1, codeStdin);
        Assert.Contains("Interactive terminal required", errStdin);
        Assert.Empty(fake.AddedBatches);

        var (codeStdout, _, errStdout) = await Cli.RunAsync(
            ["--apply", planId, "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: true,
            credentialStore: credStore, clock: () => NowUtc,
            labelerFactory: (_, _) => fake);
        Assert.Equal(1, codeStdout);
        Assert.Contains("Interactive terminal required", errStdout);
        Assert.Empty(fake.AddedBatches);
    }

    [Fact]
    public async Task Cli_Apply_RefusesMismatchedCredentialBinding()
    {
        using var tmp = new TempDir("cleanup");
        var (cfgPath, planId, _, fake) = await SeedSixMessageCliPlanAsync(tmp.Path);

        var badCreds = new FakeCredentialStore(isAvailable: true);
        badCreds.Set("personal", "app-pw-1234", "evil.example.com|993|me@example.com");
        var (codeBind, _, errBind) = await Cli.RunAsync(
            ["--apply", planId, "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: badCreds, clock: () => NowUtc,
            stdin: "LABEL 6\n",
            labelerFactory: (_, _) => fake);
        Assert.Equal(1, codeBind);
        Assert.Contains("mismatch", errBind, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fake.AddedBatches);
    }

    [Fact]
    public async Task Cli_ApplyAndUndo_LatestResolvesNewestPlanAndRun_StillAsksForTypedCount()
    {
        using var tmp = new TempDir("cleanup");
        var (cfgPath, planId, credStore, fake) = await SeedSixMessageCliPlanAsync(tmp.Path);

        // Nothing applied yet: undo latest has nothing to take back.
        var (noRunCode, _, noRunErr) = await Cli.RunAsync(
            ["--undo", "latest", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, labelerFactory: (_, _) => fake);
        Assert.Equal(1, noRunCode);
        Assert.Contains("No run has labels left to undo.", noRunErr);

        // Unknown account: no plan to pick.
        var (noPlanCode, _, noPlanErr) = await Cli.RunAsync(
            ["--apply", "latest", "--account", "nobody", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, clock: () => NowUtc, labelerFactory: (_, _) => fake);
        Assert.Equal(1, noPlanCode);
        Assert.Contains("No saved plan has messages for account 'nobody'.", noPlanErr);

        // A wrong typed count still aborts: latest only replaces the id.
        var (abortCode, abortOut, _) = await Cli.RunAsync(
            ["--apply", "LATEST", "--account", "Personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, clock: () => NowUtc,
            stdin: "LABEL 5\n",
            labelerFactory: (_, _) => fake);
        Assert.Equal(1, abortCode);
        Assert.Contains($"Latest plan: {planId}", abortOut);
        Assert.Empty(fake.AddedBatches);

        var (applyCode, applyOut, _) = await Cli.RunAsync(
            ["--apply", "latest", "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, clock: () => NowUtc,
            stdin: "LABEL 6\n",
            labelerFactory: (_, _) => fake);
        Assert.Equal(0, applyCode);
        Assert.Single(fake.AddedBatches);
        var runId = Regex.Match(applyOut, @"run-\d{8}-\d{6}-[0-9a-f]{8}").Value;

        var (undoCode, undoOut, _) = await Cli.RunAsync(
            ["--undo", "latest", "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, stdin: "UNDO 6\n",
            labelerFactory: (_, _) => fake);
        Assert.Equal(0, undoCode);
        Assert.Contains($"Latest run: {runId}", undoOut);
        Assert.Single(fake.RemovedBatches);

        // The undone run no longer counts as latest.
        var (againCode, _, againErr) = await Cli.RunAsync(
            ["--undo", "latest", "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, labelerFactory: (_, _) => fake);
        Assert.Equal(1, againCode);
        Assert.Contains("No run has labels left to undo for account 'personal'.", againErr);
    }

    [Fact]
    public async Task Cli_ApplyAndUndo_InteractiveTtySucceeds_AndUndoRefusesNonInteractive()
    {
        using var tmp = new TempDir("cleanup");
        var (cfgPath, planId, credStore, fake) = await SeedSixMessageCliPlanAsync(tmp.Path);

        var (applyCode, applyOut, _) = await Cli.RunAsync(
            ["--apply", planId, "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, clock: () => NowUtc,
            stdin: "LABEL 6\n",
            labelerFactory: (_, _) => fake);
        Assert.Equal(0, applyCode);
        Assert.Single(fake.AddedBatches);
        var runIdMatch = Regex.Match(applyOut, @"run-\d{8}-\d{6}-[0-9a-f]{8}");
        Assert.True(runIdMatch.Success, $"Expected run_id in output: {applyOut}");
        var runId = runIdMatch.Value;

        // --undo refused when non-interactive
        var (undoNonTtyCode, _, undoNonTtyErr) = await Cli.RunAsync(
            ["--undo", runId, "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: true,
            credentialStore: credStore, labelerFactory: (_, _) => fake);
        Assert.Equal(1, undoNonTtyCode);
        Assert.Contains("Interactive terminal required", undoNonTtyErr);

        // --undo interactive with exact token succeeds
        var (undoCode, undoOut, _) = await Cli.RunAsync(
            ["--undo", runId, "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, stdin: "UNDO 6\n",
            labelerFactory: (_, _) => fake);
        Assert.Equal(0, undoCode);
        Assert.Single(fake.RemovedBatches);
        Assert.Contains("removed label from 6", undoOut);
    }

    [Fact]
    public async Task Cli_AgentMode_RefusesPlanApplyAndUndoWithExitCode2()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
        var (_, planId, _, _) = await SeedSixMessageCliPlanAsync(dir);
        const string runId = "run-20261127-120000-00000000";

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
            var (c1, _, e1) = await Cli.RunAsync(args, agentEnv, isInputRedirected: false, isOutputRedirected: false);
            Assert.Equal(CliDispatcher.AgentBlockedExitCode, c1);
            Assert.Contains("not allowed in agent mode", e1, StringComparison.OrdinalIgnoreCase);

            var (c2, _, e2) = await Cli.RunAsync(["--agent", .. args], isInputRedirected: false, isOutputRedirected: false);
            Assert.Equal(CliDispatcher.AgentBlockedExitCode, c2);
            Assert.Contains("not allowed in agent mode", e2, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Apply_RecordBeforeLabel_FailureAfterBatch2Store_UndoRemovesAllAndRerunDoesNotDoubleLabel()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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
        Assert.Equal(500L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'applied';"));
        Assert.Equal(500L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'pending';"));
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
        Assert.Equal(1000L, TempDir.ScalarLong(dbPath, $"SELECT COUNT(*) FROM actions WHERE run_id = '{run1Id}' AND status = 'undone';"));
    }

    [Fact]
    public async Task Apply_LiveThreadSearch_SubsetPasses_SupersetSkipsWholeThread_AndPlanRefusesIncompleteBackfill()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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

    [Fact]
    public async Task Apply_RechecksProtectedDomainsTransactionalLiveSubjectAndSubjectHashMismatch()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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

    [Fact]
    public async Task Apply_SkipsMessagesCarryingAnyJunkLabelAcrossPlans()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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

    [Fact]
    public async Task ApplyAndUndo_PreviewOutputsPlanAgeSenderBreakdownHumanTagAndSkipReasons_AndUndoHandlesUidValidityChange()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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
        Assert.Equal(6L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM actions WHERE status = 'undone';"));

        // Render undo preview and verify sender breakdown & UIDVALIDITY note.
        var undoPlainOut = new StringWriter();
        var undoUi = new ConsoleUi(dummyConsole, dummyConsole, plain: true, plainOut: undoPlainOut, plainErr: new StringWriter());
        undoUi.WriteUndoPreview(capturedUndoPreview);
        var undoPlainText = undoPlainOut.ToString();
        Assert.Contains("UIDVALIDITY changed", undoPlainText);
        Assert.Contains("normal@shop.example | 4", undoPlainText);
        Assert.Contains("override@shop.example | 2", undoPlainText);
    }

    [Fact]
    public async Task Apply_PrintsRunIdAndUndoCommandBeforeFirstLabelStore_SoFailureStillLeavesUndoHint()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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
        string outputBeforeStore = string.Empty;
        var fake = new FakeMessageLabeler
        {
            LiveUidValidity = 100,
            FailAfterAddBatchIndex = 0,
            OnBeforeAddLabel = () => outputBeforeStore = applyOut.ToString()
        };
        for (uint u = 1; u <= 5; u++)
            fake.LiveMessages[u] = LivePromo(u, 10_000UL + u, 20_000UL + u);

        var (code, _, _) = await Cli.RunAsync(
            ["--apply", plan.PlanId!, "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: creds, clock: () => NowUtc,
            stdin: "LABEL 5\n",
            labelerFactory: (_, _) => fake, stdout: applyOut);

        Assert.Equal(1, code);
        Assert.Contains("Run ID: run-", outputBeforeStore);
        Assert.Contains($"To undo: {CliDispatcher.SelfCommand()} --undo run-", outputBeforeStore);
        Assert.Contains("--account \"personal\"", outputBeforeStore);
    }

    [Fact]
    public async Task Apply_FastThreadCheck_NewArrivalBlocksOnlyItsThread_UnrelatedMailBlocksNothing_AndIgnoresUidRangeQuirk()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
        var (dbPath, account, planId, fake) = SeedFiveMessageThreadPlan(dir);
        Assert.Equal(5L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM plan_messages WHERE snapshot_last_uid = 5;"));
        using var openStore = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

        // No new mail: the fake answers '6:*' with UID 5 (IMAP quirk); it must not count as new or be fetched.
        var progress = new List<string>();
        var quiet = await CleanupRunner.ApplyAsync(
            openStore, account, fake, new ApplyOptions(planId, "personal", DryRun: true),
            _ => { }, _ => null, nowUtc: NowUtc, batchDelay: TimeSpan.Zero, onLine: progress.Add);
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

    [Fact]
    public async Task Apply_PlanWithoutSnapshot_OrNewMailWithoutThreadId_FallsBackToPerThreadSearch_WithNotice_AndThoroughFlagForcesIt()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
        var (dbPath, account, planId, fake) = SeedFiveMessageThreadPlan(dir);
        fake.LiveMessages[10] = new LiveMessageMetadata(10, 9010, 7002, "me@example.com", NowUtc, MessageFlags.None, ["\\Sent"], "Re: Weekly deals");

        // --thorough-threads: per-thread searches (3 distinct threads), no UID-range search, same verdict.
        using (var openStore = new StateStore(dbPath, TextWriter.Null, allowMigrate: false))
        {
            var thoroughProgress = new List<string>();
            var thorough = await CleanupRunner.ApplyAsync(
                openStore, account, fake, new ApplyOptions(planId, "personal", DryRun: true, ThoroughThreads: true),
                _ => { }, _ => null, nowUtc: NowUtc, batchDelay: TimeSpan.Zero, onLine: thoroughProgress.Add);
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
        TempDir.ExecSql(dbPath, "UPDATE plan_messages SET snapshot_last_uid = NULL;");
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
        TempDir.ExecSql(dbPath, "DELETE FROM plan_messages; DELETE FROM plans; UPDATE folder_state SET first_uid = 2;");
        var partial = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(AllowIncompleteBackfill: true), NowUtc);
        Assert.True(partial.Persisted);
        Assert.Equal(0L, TempDir.ScalarLong(dbPath, "SELECT COUNT(*) FROM plan_messages WHERE snapshot_last_uid IS NOT NULL;"));
    }

    [Fact]
    public async Task Apply_7000MessagePlanAcross6000Threads_UsesBoundedThreadRequests_ChunksNewMail_AndThrottlesProgress()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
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
            _ => { }, _ => null, nowUtc: NowUtc, batchDelay: TimeSpan.Zero, onLine: progress.Add);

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
            _ => { }, _ => null, nowUtc: NowUtc, batchDelay: TimeSpan.Zero, onLine: thoroughProgress.Add);
        Assert.Equal(res.CandidateCount, thorough.CandidateCount);
        Assert.Equal(6000, thoroughFake.ThreadSearchCount);
        Assert.Empty(thoroughFake.UidFromSearches);
        Assert.InRange(thoroughProgress.Count(l => l.StartsWith("Per-thread check:", StringComparison.Ordinal)), 5, 11);
    }

    [Fact]
    public async Task Undo_CredentialStoreFailure_UsesSameMessageAsApply()
    {
        using var tmp = new TempDir("cleanup");
        var (cfgPath, planId, credStore, fake) = await SeedSixMessageCliPlanAsync(tmp.Path);
        var (applyCode, applyOut, _) = await Cli.RunAsync(
            ["--apply", planId, "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, clock: () => NowUtc, stdin: "LABEL 6\n",
            labelerFactory: (_, _) => fake);
        Assert.Equal(0, applyCode);
        var runId = Regex.Match(applyOut, @"run-\d{8}-\d{6}-[0-9a-f]{8}").Value;

        var (undoCode, _, undoErr) = await Cli.RunAsync(
            ["--undo", runId, "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: new ThrowingCredentialStore(), stdin: "UNDO 6\n",
            labelerFactory: (_, _) => fake);

        Assert.Equal(1, undoCode);
        Assert.Contains("Credential lookup failed: credential store unavailable", undoErr);
        Assert.Empty(fake.RemovedBatches);
    }

    private sealed class ThrowingCredentialStore : ICredentialStore
    {
        public bool IsAvailable => true;
        public StoredCredential? Get(string accountName) => throw new InvalidOperationException("credential store unavailable");
        public void Set(string accountName, string password, string? binding = null) => throw new InvalidOperationException("credential store unavailable");
        public bool Delete(string accountName) => throw new InvalidOperationException("credential store unavailable");
    }
}
