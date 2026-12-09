using System.Globalization;
using System.Text;
using System.Text.Json;
using MailKit;

namespace OttoZampe;

public sealed record ApplyOptions(
    string PlanId,
    string AccountName,
    string? SenderFilter = null,
    int? Limit = null,
    bool DryRun = false,
    bool ThoroughThreads = false);

public sealed record ActionSenderBreakdownRow(
    string Sender,
    int MessageCount,
    bool HumanOverride = false);

public sealed record ApplyPreview(
    string PlanId,
    string Account,
    string Folder,
    string Label,
    int ToLabelCount,
    IReadOnlyDictionary<string, int> SkippedByReason,
    bool DryRun,
    string PlanCreatedAt = "",
    TimeSpan PlanAge = default,
    IReadOnlyList<ActionSenderBreakdownRow>? SenderBreakdown = null);

public sealed record ApplyResult(
    string? RunId,
    string PlanId,
    string Account,
    string Folder,
    string Label,
    int CandidateCount,
    int LabelledCount,
    IReadOnlyDictionary<string, int> SkippedByReason,
    bool DryRun,
    bool Aborted);

public sealed record UndoOptions(
    string RunId,
    string? AccountFilter = null);

public sealed record UndoPreview(
    string RunId,
    string Account,
    string Folder,
    string Label,
    int ToUndoCount,
    IReadOnlyDictionary<string, int> SkippedByReason,
    IReadOnlyList<ActionSenderBreakdownRow>? SenderBreakdown = null,
    bool UidValidityChanged = false);

public sealed record UndoAccountResult(
    string Account,
    string Folder,
    string Label,
    int CandidateCount,
    int UndoneCount,
    IReadOnlyDictionary<string, int> SkippedByReason,
    bool Aborted);

public sealed record UndoResult(
    string RunId,
    IReadOnlyList<UndoAccountResult> Accounts,
    int TotalUndone,
    bool AnyAborted);

public sealed record CleanupHeader(
    string Command,
    string Account,
    string Folder,
    string Label,
    string IdName,
    string Id,
    string PlanCreatedAt = "",
    TimeSpan? PlanAge = null,
    bool DryRun = false);

// Live step progress for --plan/--apply/--undo. ConsoleUi implements it in rich mode only, so the core never references Spectre.
public interface ICleanupProgress
{
    void Header(CleanupHeader header);
    void Start(IReadOnlyList<string> steps);
    void Status(string step, string status);
    void Count(string step, int done, int total, string status);
    void Done(string step, string? status = null, bool skipped = false);
    // Ends the live display; must run before any preview or typed prompt is written.
    void Stop();
}

public static class CleanupRunner
{
    public const string ConnectStep = "Connect and open folder";
    public const string ThreadCheckStep = "Thread check";
    public const string MetadataStep = "Live metadata";
    public static string LabelStep(string label) => $"Label {label}";
    public static string RemoveLabelStep(string label) => $"Remove {label}";

    public const int FetchChunkSize = 200;
    public const int LabelBatchSize = 500;
    public const int SearchDelayInterval = 50;
    public const int NewMailFetchChunkSize = 500;
    public const string SlowThreadCheckNotice =
        "This plan has no scan snapshot (made by an older build, or with an incomplete backfill), so each candidate thread needs its own IMAP search; this can take many minutes. Run --plan again for a much faster apply.";
    public static readonly TimeSpan DefaultBatchDelay = TimeSpan.FromMilliseconds(250);

    public static string FormatRunLabel(DateTimeOffset nowUtc) =>
        $"OttoZampe/junk-{nowUtc.ToUniversalTime():yyyyMMdd-HHmm}";

    public static async Task<ApplyResult> ApplyAsync(
        StateStore store,
        AccountConfig account,
        IMessageLabeler labeler,
        ApplyOptions options,
        Action<ApplyPreview> onPreview,
        Func<string, string?> readConfirmation,
        DateTimeOffset? nowUtc = null,
        TimeSpan? batchDelay = null,
        CancellationToken cancellationToken = default,
        CleanupPolicy? currentPolicy = null,
        Action<string>? onProgress = null,
        Action<string>? onNotice = null,
        ICleanupProgress? reporter = null,
        Action<string>? onRunStarted = null)
    {
        var progress = onProgress ?? (_ => { });
        var notice = onNotice ?? progress;
        void Preview(ApplyPreview p)
        {
            reporter?.Stop();
            onPreview(p);
        }
        if (options.Limit is int lim && lim < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "--limit must be a positive integer.");

        var utcNow = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var delay = batchDelay ?? DefaultBatchDelay;
        var runLabel = FormatRunLabel(utcNow);

        var storedPlan = store.GetPlan(options.PlanId)
            ?? throw new InvalidOperationException($"Plan '{options.PlanId}' not found.");

        if (CleanupPlanner.IsPlanExpired(storedPlan.CreatedAt, utcNow))
        {
            throw new InvalidOperationException(
                $"Plan '{options.PlanId}' is older than {CleanupPlanner.PlanExpiryDays} days (created {storedPlan.CreatedAt}) and cannot be applied. Generate a fresh plan with --plan.");
        }

        var planAge = ComputePlanAge(storedPlan.CreatedAt, utcNow);
        var planPolicy = CleanupPolicy.Parse(storedPlan.PolicyJson);
        var effectiveMinAgeDays = currentPolicy is null
            ? planPolicy.MinAgeDays
            : Math.Max(planPolicy.MinAgeDays, currentPolicy.MinAgeDays);
        var cutoffUtc = utcNow - TimeSpan.FromDays(effectiveMinAgeDays);
        var humanOverrideSenders = LoadHumanOverrideSenders(storedPlan.AccountTotalsJson, account.Name);
        CleanupHeader Head(string folder) => new(
            "apply", account.Name, folder, runLabel, "Plan ID", options.PlanId, storedPlan.CreatedAt, planAge, options.DryRun);

        ApplyResult EmptyResult(string folder)
        {
            var emptySkipped = new Dictionary<string, int>(StringComparer.Ordinal);
            reporter?.Header(Head(folder));
            Preview(new ApplyPreview(options.PlanId, account.Name, folder, runLabel, 0, emptySkipped, options.DryRun, storedPlan.CreatedAt, planAge, []));
            return new ApplyResult(null, options.PlanId, account.Name, folder, runLabel, 0, 0, emptySkipped, options.DryRun, Aborted: false);
        }

        var accountPlanMessages = storedPlan.Messages
            .Where(m => string.Equals(m.Account, options.AccountName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (accountPlanMessages.Count == 0)
        {
            notice($"Plan '{options.PlanId}' has no messages for account '{account.Name}'.");
            return EmptyResult("(none)");
        }

        // Build full planned thread -> senders and thread -> planned UIDs maps before applying --sender or --limit.
        var (plannedSendersByThread, plannedUidsByThread) = BuildThreadMaps(accountPlanMessages);

        var targetMessages = accountPlanMessages;
        if (!string.IsNullOrWhiteSpace(options.SenderFilter))
        {
            var normalizedFilter = StateStore.NormalizeSenderAddress(options.SenderFilter);
            targetMessages = accountPlanMessages
                .Where(m => string.Equals(m.SenderAddress, normalizedFilter, StringComparison.Ordinal))
                .ToList();
        }

        var foldersAndValidities = targetMessages
            .Select(m => (m.Folder, m.UidValidity))
            .Distinct()
            .ToList();

        if (foldersAndValidities.Count == 0)
        {
            notice($"Sender '{options.SenderFilter}' is not in plan '{options.PlanId}' for account '{account.Name}'.");
            return EmptyResult(accountPlanMessages[0].Folder);
        }

        if (foldersAndValidities.Count > 1)
        {
            throw new InvalidOperationException(
                $"Plan '{options.PlanId}' references multiple folders or UIDVALIDITY values for account '{account.Name}'. Generate a fresh plan.");
        }

        var (targetFolder, expectedUidValidity) = foldersAndValidities[0];
        var skippedByReason = new Dictionary<string, int>(StringComparer.Ordinal);
        var alreadyAppliedKeys = store.GetAppliedMessageKeysForPlan(options.PlanId, account.Name);

        var pending = new List<PlanMessageRecord>(targetMessages.Count);
        foreach (var pm in targetMessages)
        {
            if (alreadyAppliedKeys.Contains(pm.MessageKey))
                Counts.Increment(skippedByReason, CleanupReasons.AlreadyApplied);
            else
                pending.Add(pm);
        }

        reporter?.Header(Head(targetFolder));
        reporter?.Start([ConnectStep, ThreadCheckStep, MetadataStep]);
        reporter?.Status(ConnectStep, "connecting");
        progress($"Connecting to {account.Name} and opening {targetFolder}...");
        var liveUidValidity = options.DryRun
            ? await labeler.OpenFolderReadOnlyAsync(targetFolder, cancellationToken)
            : await labeler.OpenFolderReadWriteAsync(targetFolder, cancellationToken);
        if (liveUidValidity != expectedUidValidity)
        {
            throw new InvalidOperationException(
                $"UIDVALIDITY mismatch for '{account.Name}/{targetFolder}': plan has {expectedUidValidity}, server has {liveUidValidity}. Aborting account; rescan and create a new plan.");
        }

        progress($"Opened {targetFolder} (UIDVALIDITY {liveUidValidity} matches the plan).");
        reporter?.Done(ConnectStep, "uidvalidity ok");

        // Fast thread check: one search for UIDs above the plan snapshot replaces one search per thread.
        HashSet<ulong>? threadsWithNewMail = null;
        if (pending.Count > 0)
        {
            var snapshots = accountPlanMessages.Select(m => m.SnapshotLastUid).Distinct().ToList();
            uint? snapshotLastUid = snapshots.Count == 1 ? snapshots[0] : null;
            if (options.ThoroughThreads)
            {
                progress("--thorough-threads: checking each candidate thread with its own IMAP search (slow).");
            }
            else if (snapshotLastUid is not uint snapshot)
            {
                notice(SlowThreadCheckNotice);
            }
            else
            {
                threadsWithNewMail = await CollectThreadsWithNewMailAsync(labeler, targetFolder, snapshot, progress, reporter, cancellationToken);
                if (threadsWithNewMail is null)
                    notice("A message that arrived after the plan has no Gmail thread id; falling back to the slower per-thread search.");
            }

            if (threadsWithNewMail is null)
                reporter?.Status(ThreadCheckStep, "per-thread");
        }
        else
        {
            reporter?.Done(ThreadCheckStep, "nothing pending", skipped: true);
            reporter?.Done(MetadataStep, "nothing pending", skipped: true);
        }

        var readyToLabel = await CheckCandidatesAsync(
            labeler,
            pending,
            options.Limit,
            runLabel,
            cutoffUtc,
            planPolicy,
            currentPolicy,
            plannedSendersByThread,
            plannedUidsByThread,
            threadsWithNewMail,
            skippedByReason,
            delay,
            progress,
            reporter,
            cancellationToken);

        var orderedSkipped = skippedByReason
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        var senderBreakdown = readyToLabel
            .GroupBy(m => m.SenderAddress, StringComparer.Ordinal)
            .Select(g => new ActionSenderBreakdownRow(
                Sender: TerminalText.FormatSenderForDisplay(g.Key, TerminalText.MaxSenderFieldLength),
                MessageCount: g.Count(),
                HumanOverride: humanOverrideSenders.Contains(g.Key)))
            .OrderByDescending(r => r.MessageCount)
            .ThenBy(r => r.Sender, StringComparer.Ordinal)
            .ToList();

        Preview(new ApplyPreview(
            PlanId: options.PlanId,
            Account: account.Name,
            Folder: targetFolder,
            Label: runLabel,
            ToLabelCount: readyToLabel.Count,
            SkippedByReason: orderedSkipped,
            DryRun: options.DryRun,
            PlanCreatedAt: storedPlan.CreatedAt,
            PlanAge: planAge,
            SenderBreakdown: senderBreakdown));

        if (options.DryRun || readyToLabel.Count == 0)
        {
            return new ApplyResult(
                RunId: null,
                PlanId: options.PlanId,
                Account: account.Name,
                Folder: targetFolder,
                Label: runLabel,
                CandidateCount: readyToLabel.Count,
                LabelledCount: 0,
                SkippedByReason: orderedSkipped,
                DryRun: options.DryRun,
                Aborted: false);
        }

        var expectedToken = $"LABEL {readyToLabel.Count.ToString(CultureInfo.InvariantCulture)}";
        var typed = readConfirmation(expectedToken);
        if (!string.Equals(typed, expectedToken, StringComparison.Ordinal))
        {
            return new ApplyResult(
                RunId: null,
                PlanId: options.PlanId,
                Account: account.Name,
                Folder: targetFolder,
                Label: runLabel,
                CandidateCount: readyToLabel.Count,
                LabelledCount: 0,
                SkippedByReason: orderedSkipped,
                DryRun: false,
                Aborted: true);
        }

        var (runId, labelledCount) = await LabelInBatchesAsync(
            store,
            labeler,
            options.PlanId,
            account.Name,
            targetFolder,
            expectedUidValidity,
            runLabel,
            readyToLabel,
            utcNow,
            delay,
            progress,
            reporter,
            onRunStarted,
            cancellationToken);

        return new ApplyResult(
            RunId: runId,
            PlanId: options.PlanId,
            Account: account.Name,
            Folder: targetFolder,
            Label: runLabel,
            CandidateCount: readyToLabel.Count,
            LabelledCount: labelledCount,
            SkippedByReason: orderedSkipped,
            DryRun: false,
            Aborted: false);
    }

    private static (Dictionary<string, HashSet<string>> SendersByThread, Dictionary<string, HashSet<uint>> UidsByThread) BuildThreadMaps(
        List<PlanMessageRecord> accountPlanMessages)
    {
        var sendersByThread = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var uidsByThread = new Dictionary<string, HashSet<uint>>(StringComparer.Ordinal);
        foreach (var pm in accountPlanMessages)
        {
            if (string.IsNullOrWhiteSpace(pm.GmThreadId))
                continue;
            if (!sendersByThread.TryGetValue(pm.GmThreadId, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                sendersByThread[pm.GmThreadId] = set;
            }
            set.Add(pm.SenderAddress);

            if (!uidsByThread.TryGetValue(pm.GmThreadId, out var uidSet))
            {
                uidSet = [];
                uidsByThread[pm.GmThreadId] = uidSet;
            }
            uidSet.Add(pm.Uid);
        }

        return (sendersByThread, uidsByThread);
    }

    private static async Task<List<PlanMessageRecord>> CheckCandidatesAsync(
        IMessageLabeler labeler,
        List<PlanMessageRecord> pending,
        int? limit,
        string runLabel,
        DateTimeOffset cutoffUtc,
        CleanupPolicy planPolicy,
        CleanupPolicy? currentPolicy,
        Dictionary<string, HashSet<string>> plannedSendersByThread,
        Dictionary<string, HashSet<uint>> plannedUidsByThread,
        HashSet<ulong>? threadsWithNewMail,
        Dictionary<string, int> skippedByReason,
        TimeSpan delay,
        Action<string> progress,
        ICleanupProgress? reporter,
        CancellationToken cancellationToken)
    {
        var liveByUid = new Dictionary<uint, LiveMessageMetadata>();
        var threadSafetyCache = new Dictionary<ulong, bool>();
        var readyToLabel = new List<PlanMessageRecord>();
        int threadSearchesRun = 0;
        int fetchedPlanned = 0;
        int fetchReportStep = Math.Max(FetchChunkSize, pending.Count / 10);
        int nextFetchReport = fetchReportStep;
        int expectedThreadSearches = pending.Select(m => m.GmThreadId).Distinct().Count();
        int threadReportStep = Math.Max(SearchDelayInterval, expectedThreadSearches / 10);

        if (pending.Count > 0)
            progress($"Fetching live metadata for {pending.Count} planned message(s)...");

        for (int offset = 0; offset < pending.Count; offset += FetchChunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (limit is int cap && readyToLabel.Count >= cap)
                break;

            var chunk = pending.GetRange(offset, Math.Min(FetchChunkSize, pending.Count - offset));
            var chunkUids = chunk.Select(m => m.Uid).ToList();
            var fetched = await labeler.FetchMetadataAsync(chunkUids, cancellationToken);

            foreach (var meta in fetched)
                liveByUid[meta.Uid] = meta;

            fetchedPlanned += chunk.Count;
            reporter?.Count(MetadataStep, fetchedPlanned, pending.Count, "fetching");
            if (fetchedPlanned >= nextFetchReport || fetchedPlanned == pending.Count)
            {
                progress($"Live metadata: {fetchedPlanned}/{pending.Count}");
                nextFetchReport = fetchedPlanned + fetchReportStep;
            }

            foreach (var pm in chunk)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (limit is int cap2 && readyToLabel.Count >= cap2)
                    break;

                if (!liveByUid.TryGetValue(pm.Uid, out var live))
                {
                    Counts.Increment(skippedByReason, CleanupReasons.MissingLive);
                    continue;
                }

                var failReason = EvaluateLiveMessage(pm, live, runLabel, cutoffUtc, planPolicy, currentPolicy, plannedSendersByThread);
                if (failReason is not null)
                {
                    Counts.Increment(skippedByReason, failReason);
                    continue;
                }

                var liveTid = live.GmailThreadId!.Value;
                bool threadSafe;
                if (threadsWithNewMail is not null)
                {
                    // Any post-snapshot arrival joins the thread as an unplanned UID, exactly what the per-thread search rejects.
                    threadSafe = !threadsWithNewMail.Contains(liveTid);
                }
                else if (!threadSafetyCache.TryGetValue(liveTid, out threadSafe))
                {
                    if (threadSearchesRun > 0 && threadSearchesRun % SearchDelayInterval == 0 && delay > TimeSpan.Zero)
                        await Task.Delay(delay, cancellationToken);

                    var liveThreadUids = await labeler.SearchThreadUidsAsync(liveTid, cancellationToken);
                    threadSearchesRun++;
                    reporter?.Count(ThreadCheckStep, threadSearchesRun, expectedThreadSearches, "per-thread");
                    if (threadSearchesRun % threadReportStep == 0)
                        progress($"Per-thread check: {threadSearchesRun}/~{expectedThreadSearches} thread(s) searched");

                    // Every live UID in the thread must belong to this sender's planned UIDs (no replies or extra copies).
                    threadSafe = liveThreadUids.Count > 0
                        && plannedUidsByThread.TryGetValue(pm.GmThreadId!, out var allowedUids)
                        && liveThreadUids.Contains(pm.Uid)
                        && liveThreadUids.All(allowedUids.Contains);
                    threadSafetyCache[liveTid] = threadSafe;
                }

                if (!threadSafe)
                {
                    Counts.Increment(skippedByReason, CleanupReasons.ThreadUnsafe);
                    continue;
                }

                readyToLabel.Add(pm);
            }
        }

        if (pending.Count > 0)
        {
            if (threadsWithNewMail is null)
                reporter?.Done(ThreadCheckStep, $"{threadSearchesRun} searched");
            reporter?.Done(MetadataStep, fetchedPlanned < pending.Count ? "limit reached" : null);
        }

        return readyToLabel;
    }

    private static async Task<(string RunId, int LabelledCount)> LabelInBatchesAsync(
        StateStore store,
        IMessageLabeler labeler,
        string planId,
        string accountName,
        string targetFolder,
        uint expectedUidValidity,
        string runLabel,
        List<PlanMessageRecord> readyToLabel,
        DateTimeOffset utcNow,
        TimeSpan delay,
        Action<string> progress,
        ICleanupProgress? reporter,
        Action<string>? onRunStarted,
        CancellationToken cancellationToken)
    {
        var runId = GenerateRunId(utcNow, planId, accountName, runLabel, readyToLabel);
        onRunStarted?.Invoke(runId);
        var labelStep = LabelStep(runLabel);
        reporter?.Start([labelStep]);
        reporter?.Status(labelStep, "creating label");
        await labeler.EnsureLabelExistsAsync(runLabel, cancellationToken);

        int labelledCount = 0;
        int labelReportStep = Math.Max(LabelBatchSize, readyToLabel.Count / 10);
        int nextLabelReport = labelReportStep;
        var appliedAtStr = Iso.Utc(utcNow);

        for (int offset = 0; offset < readyToLabel.Count; offset += LabelBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = readyToLabel.GetRange(offset, Math.Min(LabelBatchSize, readyToLabel.Count - offset));
            var batchUids = batch.Select(m => m.Uid).ToList();

            // Write 'pending' action rows BEFORE STORE so a crash/cancel/SQLITE_BUSY after STORE never orphans labelled mail.
            var pendingRecords = batch.Select(m => new CleanupActionRecord(
                RunId: runId,
                PlanId: planId,
                Account: accountName,
                Folder: targetFolder,
                UidValidity: expectedUidValidity,
                Uid: m.Uid,
                MessageKey: m.MessageKey,
                Label: runLabel,
                AppliedAt: appliedAtStr,
                Status: "pending")).ToList();

            store.RecordAppliedActions(pendingRecords);

            await labeler.AddLabelAsync(batchUids, runLabel, cancellationToken);

            store.MarkActionsApplied(runId, accountName, targetFolder, expectedUidValidity, batchUids);
            labelledCount += batch.Count;
            reporter?.Count(labelStep, labelledCount, readyToLabel.Count, "labelling");
            if (labelledCount >= nextLabelReport || labelledCount == readyToLabel.Count)
            {
                progress($"Labelling: {labelledCount}/{readyToLabel.Count}");
                nextLabelReport = labelledCount + labelReportStep;
            }

            if (offset + LabelBatchSize < readyToLabel.Count && delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken);
        }

        reporter?.Done(labelStep);
        reporter?.Stop();

        return (runId, labelledCount);
    }

    // Returns the thread ids of messages with UID > snapshot, or null when one lacks a thread id (caller falls back).
    private static async Task<HashSet<ulong>?> CollectThreadsWithNewMailAsync(
        IMessageLabeler labeler,
        string folder,
        uint snapshotLastUid,
        Action<string> progress,
        ICleanupProgress? reporter,
        CancellationToken cancellationToken)
    {
        var threads = new HashSet<ulong>();
        if (snapshotLastUid == uint.MaxValue)
        {
            reporter?.Done(ThreadCheckStep, "no new mail", skipped: true);
            return threads;
        }

        reporter?.Status(ThreadCheckStep, "searching");
        progress($"Checking threads: searching {folder} for messages newer than the plan (UID > {snapshotLastUid})...");
        var matched = await labeler.SearchUidsFromAsync(snapshotLastUid + 1, cancellationToken);
        var newUids = UidRange.Filter(matched, snapshotLastUid + 1, uint.MaxValue).Distinct().OrderBy(uid => uid).ToList();
        progress($"Checking threads: new messages since the plan: {newUids.Count}");
        reporter?.Count(ThreadCheckStep, 0, newUids.Count, "new mail");
        if (newUids.Count == 0)
            reporter?.Done(ThreadCheckStep, "no new mail", skipped: true);

        for (int offset = 0; offset < newUids.Count; offset += NewMailFetchChunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = newUids.GetRange(offset, Math.Min(NewMailFetchChunkSize, newUids.Count - offset));
            var fetched = await labeler.FetchMetadataAsync(chunk, cancellationToken);
            foreach (var meta in fetched)
            {
                if (meta.Uid <= snapshotLastUid)
                    continue;
                if (meta.GmailThreadId is not ulong tid || tid == 0)
                    return null;
                threads.Add(tid);
            }

            reporter?.Count(ThreadCheckStep, offset + chunk.Count, newUids.Count, "new mail");
            if (newUids.Count > NewMailFetchChunkSize)
                progress($"Checking threads: fetched {offset + chunk.Count}/{newUids.Count} new message(s)");
        }

        if (newUids.Count > 0)
            reporter?.Done(ThreadCheckStep, $"{threads.Count} blocked");
        progress($"Checking threads: {threads.Count} thread(s) received new mail; planned messages in them will be skipped.");
        return threads;
    }

    public static async Task<UndoResult> UndoAsync(
        StateStore store,
        IReadOnlyList<AccountConfig> configuredAccounts,
        Func<AccountConfig, CancellationToken, Task<IMessageLabeler>> openLabelerAsync,
        UndoOptions options,
        Action<UndoPreview> onPreview,
        Func<string, string?> readConfirmation,
        TimeSpan? batchDelay = null,
        CancellationToken cancellationToken = default,
        ICleanupProgress? reporter = null)
    {
        var delay = batchDelay ?? DefaultBatchDelay;
        var allActions = store.GetRunActions(options.RunId, options.AccountFilter);
        if (allActions.Count == 0)
        {
            var suffix = string.IsNullOrWhiteSpace(options.AccountFilter)
                ? ""
                : $" for account '{options.AccountFilter}'";
            throw new InvalidOperationException($"Run '{options.RunId}' not found{suffix}.");
        }

        // Treat 'pending' rows like 'applied' so partial/crashed runs can be undone cleanly.
        var activeActions = allActions
            .Where(a => string.Equals(a.Status, "applied", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.Status, "pending", StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.Uid)
            .ToList();

        if (activeActions.Count == 0)
        {
            return new UndoResult(options.RunId, [], TotalUndone: 0, AnyAborted: false);
        }

        var first = activeActions[0];
        if (activeActions.Any(a =>
            !string.Equals(a.Account, first.Account, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(a.Folder, first.Folder, StringComparison.Ordinal)
            || !string.Equals(a.Label, first.Label, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"Run '{options.RunId}' contains actions across multiple accounts, folders, or labels.");
        }

        var accountConfig = configuredAccounts.FirstOrDefault(
            a => string.Equals(a.Name, first.Account, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Account '{first.Account}' from run '{options.RunId}' not found in config.");

        var folder = first.Folder;
        var label = first.Label;

        cancellationToken.ThrowIfCancellationRequested();
        reporter?.Header(new CleanupHeader("undo", accountConfig.Name, folder, label, "Run ID", options.RunId));
        reporter?.Start([ConnectStep, MetadataStep]);
        reporter?.Status(ConnectStep, "connecting");
        await using var labeler = await openLabelerAsync(accountConfig, cancellationToken);
        var liveUidValidity = await labeler.OpenFolderReadWriteAsync(folder, cancellationToken);

        var distinctValidities = activeActions.Select(a => a.UidValidity).Distinct().ToList();
        var uidValidityChanged = distinctValidities.Count != 1 || liveUidValidity != distinctValidities[0];
        reporter?.Done(ConnectStep, uidValidityChanged ? "uidvalidity new" : "uidvalidity ok");

        var skippedByReason = new Dictionary<string, int>(StringComparer.Ordinal);
        var readyToUndo = new List<(CleanupActionRecord Action, uint LiveUid, string LiveSender)>();

        void TryAcceptUndo(CleanupActionRecord action, uint liveUid, Dictionary<uint, LiveMessageMetadata> liveByUid)
        {
            if (!liveByUid.TryGetValue(liveUid, out var live))
            {
                Counts.Increment(skippedByReason, CleanupReasons.MissingLive);
                return;
            }

            var liveKey = CleanupGate.FormatGmailMessageKey(live.GmailMessageId);
            if (!string.Equals(liveKey, action.MessageKey, StringComparison.Ordinal))
            {
                Counts.Increment(skippedByReason, CleanupReasons.MessageKeyMismatch);
                return;
            }

            if (!live.GmailLabels.Any(l => string.Equals(l, action.Label, StringComparison.OrdinalIgnoreCase)))
            {
                Counts.Increment(skippedByReason, CleanupReasons.LabelNotPresent);
                return;
            }

            readyToUndo.Add((action, live.Uid, StateStore.NormalizeSenderAddress(live.FromAddress)));
        }

        if (!uidValidityChanged)
        {
            for (int offset = 0; offset < activeActions.Count; offset += FetchChunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunk = activeActions.GetRange(offset, Math.Min(FetchChunkSize, activeActions.Count - offset));
                var fetched = await labeler.FetchMetadataAsync(chunk.Select(a => a.Uid).ToList(), cancellationToken);
                var liveByUid = fetched.ToDictionary(m => m.Uid);
                reporter?.Count(MetadataStep, offset + chunk.Count, activeActions.Count, "fetching");

                foreach (var action in chunk)
                    TryAcceptUndo(action, action.Uid, liveByUid);
            }
        }
        else
        {
            // UIDVALIDITY changed: fall back to locating each recorded message by X-GM-MSGID.
            var located = await LocateByMessageIdAsync(labeler, activeActions, skippedByReason, delay, reporter, cancellationToken);

            for (int offset = 0; offset < located.Count; offset += FetchChunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunk = located.GetRange(offset, Math.Min(FetchChunkSize, located.Count - offset));
                var fetched = await labeler.FetchMetadataAsync(chunk.Select(x => x.LiveUid).Distinct().ToList(), cancellationToken);
                var liveByUid = fetched.ToDictionary(m => m.Uid);
                reporter?.Count(MetadataStep, offset + chunk.Count, located.Count, "fetching");

                foreach (var (action, liveUid) in chunk)
                    TryAcceptUndo(action, liveUid, liveByUid);
            }
        }

        var orderedSkipped = skippedByReason
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        reporter?.Done(MetadataStep);

        var senderBreakdown = readyToUndo
            .GroupBy(x => x.LiveSender.Length == 0 ? "(unknown)" : x.LiveSender, StringComparer.Ordinal)
            .Select(g => new ActionSenderBreakdownRow(
                Sender: TerminalText.FormatSenderForDisplay(g.Key, TerminalText.MaxSenderFieldLength),
                MessageCount: g.Count()))
            .OrderByDescending(r => r.MessageCount)
            .ThenBy(r => r.Sender, StringComparer.Ordinal)
            .ToList();

        reporter?.Stop();
        onPreview(new UndoPreview(
            RunId: options.RunId,
            Account: accountConfig.Name,
            Folder: folder,
            Label: label,
            ToUndoCount: readyToUndo.Count,
            SkippedByReason: orderedSkipped,
            SenderBreakdown: senderBreakdown,
            UidValidityChanged: uidValidityChanged));

        if (readyToUndo.Count == 0)
        {
            var emptyAccountResult = new UndoAccountResult(
                accountConfig.Name, folder, label, 0, 0, orderedSkipped, Aborted: false);
            return new UndoResult(options.RunId, [emptyAccountResult], TotalUndone: 0, AnyAborted: false);
        }

        var expectedToken = $"UNDO {readyToUndo.Count.ToString(CultureInfo.InvariantCulture)}";
        var typed = readConfirmation(expectedToken);
        if (!string.Equals(typed, expectedToken, StringComparison.Ordinal))
        {
            var abortedResult = new UndoAccountResult(
                accountConfig.Name, folder, label, readyToUndo.Count, 0, orderedSkipped, Aborted: true);
            return new UndoResult(options.RunId, [abortedResult], TotalUndone: 0, AnyAborted: true);
        }

        int undoneCount = 0;
        var removeStep = RemoveLabelStep(label);
        reporter?.Start([removeStep]);
        for (int offset = 0; offset < readyToUndo.Count; offset += LabelBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = readyToUndo.GetRange(offset, Math.Min(LabelBatchSize, readyToUndo.Count - offset));
            var liveBatchUids = batch.Select(x => x.LiveUid).ToList();

            await labeler.RemoveLabelAsync(liveBatchUids, label, cancellationToken);

            foreach (var validityGroup in batch.GroupBy(x => x.Action.UidValidity))
            {
                store.MarkActionsUndone(
                    options.RunId,
                    accountConfig.Name,
                    folder,
                    validityGroup.Key,
                    validityGroup.Select(x => x.Action.Uid).ToList());
            }

            undoneCount += batch.Count;
            reporter?.Count(removeStep, undoneCount, readyToUndo.Count, "removing");

            if (offset + LabelBatchSize < readyToUndo.Count && delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken);
        }

        reporter?.Done(removeStep);
        reporter?.Stop();

        var accountResult = new UndoAccountResult(
            accountConfig.Name, folder, label, readyToUndo.Count, undoneCount, orderedSkipped, Aborted: false);
        return new UndoResult(options.RunId, [accountResult], TotalUndone: undoneCount, AnyAborted: false);
    }

    private static async Task<List<(CleanupActionRecord Action, uint LiveUid)>> LocateByMessageIdAsync(
        IMessageLabeler labeler,
        List<CleanupActionRecord> activeActions,
        Dictionary<string, int> skippedByReason,
        TimeSpan delay,
        ICleanupProgress? reporter,
        CancellationToken cancellationToken)
    {
        var located = new List<(CleanupActionRecord Action, uint LiveUid)>();
        int searchesRun = 0;
        foreach (var action in activeActions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!CleanupGate.TryParseGmailMessageKey(action.MessageKey, out var gmMsgId))
            {
                Counts.Increment(skippedByReason, CleanupReasons.MessageKeyMismatch);
                continue;
            }

            if (searchesRun > 0 && searchesRun % SearchDelayInterval == 0 && delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken);

            var matchedUids = await labeler.SearchMessageIdUidsAsync(gmMsgId, cancellationToken);
            searchesRun++;
            reporter?.Count(MetadataStep, searchesRun, activeActions.Count, "msgid search");
            if (matchedUids.Count == 0)
            {
                Counts.Increment(skippedByReason, CleanupReasons.MissingLive);
                continue;
            }

            located.Add((action, matchedUids[0]));
        }

        return located;
    }

    private static string? EvaluateLiveMessage(
        PlanMessageRecord planned,
        LiveMessageMetadata live,
        string runLabel,
        DateTimeOffset cutoffUtc,
        CleanupPolicy planPolicy,
        CleanupPolicy? currentPolicy,
        Dictionary<string, HashSet<string>> plannedSendersByThread)
    {
        var liveKey = CleanupGate.FormatGmailMessageKey(live.GmailMessageId);
        if (!string.Equals(liveKey, planned.MessageKey, StringComparison.Ordinal))
            return CleanupReasons.MessageKeyMismatch;

        var liveSender = StateStore.NormalizeSenderAddress(live.FromAddress);
        if (!string.Equals(liveSender, planned.SenderAddress, StringComparison.Ordinal))
            return CleanupReasons.SenderMismatch;

        if (planPolicy.IsProtectedSender(liveSender)
            || (currentPolicy is not null && currentPolicy.IsProtectedSender(liveSender)))
        {
            return CleanupReasons.Protected;
        }

        var sanitizedLiveSubject = TerminalText.SanitizeForTerminal(live.Subject);
        if (TransactionalSubjectMatcher.IsTransactional(sanitizedLiveSubject))
            return CleanupReasons.TransactionalLive;

        if (!string.IsNullOrWhiteSpace(planned.SubjectHash)
            && !string.Equals(CleanupPlanner.ComputeSubjectHash(live.Subject), planned.SubjectHash, StringComparison.OrdinalIgnoreCase))
        {
            return CleanupReasons.SubjectMismatch;
        }

        if (live.InternalDate is null || live.InternalDate.Value.ToUniversalTime() >= cutoffUtc)
            return CleanupReasons.TooRecent;

        if (live.Flags.HasFlag(MessageFlags.Flagged) || live.GmailLabels.Any(CleanupGate.IsStarredLabel))
            return CleanupReasons.Starred;

        if (live.GmailLabels.Any(CleanupGate.IsSentLabel))
            return CleanupReasons.Sent;

        if (live.Flags.HasFlag(MessageFlags.Draft) || live.GmailLabels.Any(CleanupGate.IsDraftsLabel))
            return CleanupReasons.Drafts;

        if (live.Flags.HasFlag(MessageFlags.Deleted))
            return CleanupReasons.Deleted;

        if (live.GmailLabels.Any(CleanupGate.IsNonToolUserLabel))
            return CleanupReasons.UserLabel;

        if (live.GmailLabels.Any(l =>
            string.Equals(l, runLabel, StringComparison.OrdinalIgnoreCase)
            || CleanupGate.IsJunkRunLabel(l)))
        {
            return CleanupReasons.AlreadyLabelled;
        }

        if (live.GmailThreadId is not ulong liveTid || liveTid == 0 || string.IsNullOrWhiteSpace(planned.GmThreadId))
            return CleanupReasons.ThreadChanged;

        var liveTidStr = liveTid.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(liveTidStr, planned.GmThreadId, StringComparison.Ordinal))
            return CleanupReasons.ThreadChanged;

        if (plannedSendersByThread.TryGetValue(liveTidStr, out var plannedSenders)
            && (plannedSenders.Count > 1 || !plannedSenders.Contains(planned.SenderAddress)))
        {
            return CleanupReasons.ThreadUnsafe;
        }

        return null;
    }

    private static TimeSpan ComputePlanAge(string createdAtIso, DateTimeOffset nowUtc)
    {
        if (!Iso.TryParseUtc(createdAtIso, out var createdAt))
            return TimeSpan.Zero;

        var age = nowUtc.ToUniversalTime() - createdAt;
        return age < TimeSpan.Zero ? TimeSpan.Zero : age;
    }

    private static HashSet<string> LoadHumanOverrideSenders(string accountTotalsJson, string accountName)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(accountTotalsJson))
            return result;

        try
        {
            var totals = JsonSerializer.Deserialize<List<AccountPlanTotals>>(accountTotalsJson);
            var match = totals?.FirstOrDefault(
                t => string.Equals(t.Account, accountName, StringComparison.OrdinalIgnoreCase));
            if (match?.HumanOverrideSenderAddresses is { Count: > 0 } addrs)
            {
                foreach (var addr in addrs)
                {
                    var norm = StateStore.NormalizeSenderAddress(addr);
                    if (norm.Length > 0)
                        result.Add(norm);
                }
            }
        }
        catch (JsonException)
        {
        }

        return result;
    }

    private static string GenerateRunId(
        DateTimeOffset nowUtc,
        string planId,
        string account,
        string label,
        List<PlanMessageRecord> readyToLabel)
    {
        var sb = new StringBuilder();
        sb.Append(planId).Append('|').Append(account).Append('|').Append(label).Append('|')
          .Append(nowUtc.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        foreach (var m in readyToLabel)
            sb.Append('|').Append(m.Uid.ToString(CultureInfo.InvariantCulture));

        var hex = ShortHash.Sha256Hex8(sb.ToString());
        return $"run-{nowUtc:yyyyMMdd-HHmmss}-{hex}";
    }
}
