using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MailKit;

namespace OttoZampe;

public sealed record ApplyOptions(
    string PlanId,
    string AccountName,
    string? SenderFilter = null,
    int? Limit = null,
    bool DryRun = false);

public sealed record ApplyPreview(
    string PlanId,
    string Account,
    string Folder,
    string Label,
    int ToLabelCount,
    IReadOnlyDictionary<string, int> SkippedByReason,
    bool DryRun);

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
    IReadOnlyDictionary<string, int> SkippedByReason);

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

public static class CleanupRunner
{
    public const int FetchChunkSize = 200;
    public const int LabelBatchSize = 500;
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
        CancellationToken cancellationToken = default)
    {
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

        var planPolicy = CleanupPolicy.Parse(storedPlan.PolicyJson);
        var cutoffUtc = utcNow - TimeSpan.FromDays(planPolicy.MinAgeDays);

        var accountPlanMessages = storedPlan.Messages
            .Where(m => string.Equals(m.Account, options.AccountName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (accountPlanMessages.Count == 0)
        {
            var emptySkipped = new Dictionary<string, int>(StringComparer.Ordinal);
            onPreview(new ApplyPreview(options.PlanId, account.Name, "(none)", runLabel, 0, emptySkipped, options.DryRun));
            return new ApplyResult(null, options.PlanId, account.Name, "(none)", runLabel, 0, 0, emptySkipped, options.DryRun, Aborted: false);
        }

        // Build full planned thread -> senders map before applying --sender or --limit.
        var plannedSendersByThread = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var pm in accountPlanMessages)
        {
            if (string.IsNullOrWhiteSpace(pm.GmThreadId))
                continue;
            if (!plannedSendersByThread.TryGetValue(pm.GmThreadId, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                plannedSendersByThread[pm.GmThreadId] = set;
            }
            set.Add(pm.SenderAddress);
        }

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
            var emptySkipped = new Dictionary<string, int>(StringComparer.Ordinal);
            var folderName = accountPlanMessages[0].Folder;
            onPreview(new ApplyPreview(options.PlanId, account.Name, folderName, runLabel, 0, emptySkipped, options.DryRun));
            return new ApplyResult(null, options.PlanId, account.Name, folderName, runLabel, 0, 0, emptySkipped, options.DryRun, Aborted: false);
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
                IncrementReason(skippedByReason, CleanupReasons.AlreadyApplied);
            else
                pending.Add(pm);
        }

        var liveUidValidity = await labeler.OpenFolderReadWriteAsync(targetFolder, cancellationToken);
        if (liveUidValidity != expectedUidValidity)
        {
            throw new InvalidOperationException(
                $"UIDVALIDITY mismatch for '{account.Name}/{targetFolder}': plan has {expectedUidValidity}, server has {liveUidValidity}. Aborting account; rescan and create a new plan.");
        }

        var liveByUid = new Dictionary<uint, LiveMessageMetadata>();
        var liveSendersByThread = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var readyToLabel = new List<PlanMessageRecord>();

        for (int offset = 0; offset < pending.Count; offset += FetchChunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (options.Limit is int cap && readyToLabel.Count >= cap)
                break;

            var chunk = pending.GetRange(offset, Math.Min(FetchChunkSize, pending.Count - offset));
            var chunkUids = chunk.Select(m => m.Uid).ToList();
            var fetched = await labeler.FetchMetadataAsync(chunkUids, cancellationToken);

            foreach (var meta in fetched)
            {
                liveByUid[meta.Uid] = meta;
                if (meta.GmailThreadId is ulong tid && tid != 0)
                {
                    var tidStr = tid.ToString(CultureInfo.InvariantCulture);
                    if (!liveSendersByThread.TryGetValue(tidStr, out var senders))
                    {
                        senders = new HashSet<string>(StringComparer.Ordinal);
                        liveSendersByThread[tidStr] = senders;
                    }
                    senders.Add(StateStore.NormalizeSenderAddress(meta.FromAddress));
                }
            }

            foreach (var pm in chunk)
            {
                if (options.Limit is int cap2 && readyToLabel.Count >= cap2)
                    break;

                if (!liveByUid.TryGetValue(pm.Uid, out var live))
                {
                    IncrementReason(skippedByReason, CleanupReasons.MissingLive);
                    continue;
                }

                var failReason = EvaluateLiveMessage(pm, live, runLabel, cutoffUtc, plannedSendersByThread, liveSendersByThread);
                if (failReason is not null)
                {
                    IncrementReason(skippedByReason, failReason);
                    continue;
                }

                readyToLabel.Add(pm);
            }
        }

        // Second pass across readyToLabel in case a later chunk revealed a conflicting live sender on the same thread.
        if (readyToLabel.Count > 0)
        {
            var filteredReady = new List<PlanMessageRecord>(readyToLabel.Count);
            foreach (var pm in readyToLabel)
            {
                if (pm.GmThreadId is not null
                    && liveSendersByThread.TryGetValue(pm.GmThreadId, out var liveSenders)
                    && (liveSenders.Count > 1 || !liveSenders.Contains(pm.SenderAddress)))
                {
                    IncrementReason(skippedByReason, CleanupReasons.ThreadUnsafe);
                    continue;
                }
                filteredReady.Add(pm);
            }
            readyToLabel = filteredReady;
        }

        var orderedSkipped = skippedByReason
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        onPreview(new ApplyPreview(
            PlanId: options.PlanId,
            Account: account.Name,
            Folder: targetFolder,
            Label: runLabel,
            ToLabelCount: readyToLabel.Count,
            SkippedByReason: orderedSkipped,
            DryRun: options.DryRun));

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

        var runId = GenerateRunId(utcNow, options.PlanId, account.Name, runLabel, readyToLabel);
        await labeler.EnsureLabelExistsAsync(runLabel, cancellationToken);

        int labelledCount = 0;
        var appliedAtStr = utcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        for (int offset = 0; offset < readyToLabel.Count; offset += LabelBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = readyToLabel.GetRange(offset, Math.Min(LabelBatchSize, readyToLabel.Count - offset));
            var batchUids = batch.Select(m => m.Uid).ToList();

            await labeler.AddLabelAsync(batchUids, runLabel, cancellationToken);

            var records = batch.Select(m => new CleanupActionRecord(
                RunId: runId,
                PlanId: options.PlanId,
                Account: account.Name,
                Folder: targetFolder,
                UidValidity: expectedUidValidity,
                Uid: m.Uid,
                MessageKey: m.MessageKey,
                Label: runLabel,
                AppliedAt: appliedAtStr,
                Status: "applied")).ToList();

            store.RecordAppliedActions(records);
            labelledCount += batch.Count;

            if (offset + LabelBatchSize < readyToLabel.Count && delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken);
        }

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

    public static async Task<UndoResult> UndoAsync(
        StateStore store,
        IReadOnlyList<AccountConfig> configuredAccounts,
        Func<AccountConfig, CancellationToken, Task<IMessageLabeler>> openLabelerAsync,
        UndoOptions options,
        Action<UndoPreview> onPreview,
        Func<string, string?> readConfirmation,
        TimeSpan? batchDelay = null,
        CancellationToken cancellationToken = default)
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

        var appliedActions = allActions
            .Where(a => string.Equals(a.Status, "applied", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (appliedActions.Count == 0)
        {
            return new UndoResult(options.RunId, [], TotalUndone: 0, AnyAborted: false);
        }

        var groups = appliedActions
            .GroupBy(a => (Account: a.Account, Folder: a.Folder, UidValidity: a.UidValidity, Label: a.Label))
            .OrderBy(g => g.Key.Account, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Key.Folder, StringComparer.Ordinal)
            .ToList();

        var accountResults = new List<UndoAccountResult>(groups.Count);
        int totalUndone = 0;
        bool anyAborted = false;

        foreach (var group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var accountConfig = configuredAccounts.FirstOrDefault(
                a => string.Equals(a.Name, group.Key.Account, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Account '{group.Key.Account}' from run '{options.RunId}' not found in config.");

            await using var labeler = await openLabelerAsync(accountConfig, cancellationToken);
            var liveUidValidity = await labeler.OpenFolderReadWriteAsync(group.Key.Folder, cancellationToken);
            if (liveUidValidity != group.Key.UidValidity)
            {
                throw new InvalidOperationException(
                    $"UIDVALIDITY mismatch for '{accountConfig.Name}/{group.Key.Folder}': recorded {group.Key.UidValidity}, server has {liveUidValidity}. Aborting undo.");
            }

            var groupActions = group.OrderBy(a => a.Uid).ToList();
            var skippedByReason = new Dictionary<string, int>(StringComparer.Ordinal);
            var readyToUndo = new List<CleanupActionRecord>();

            for (int offset = 0; offset < groupActions.Count; offset += FetchChunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunk = groupActions.GetRange(offset, Math.Min(FetchChunkSize, groupActions.Count - offset));
                var fetched = await labeler.FetchMetadataAsync(chunk.Select(a => a.Uid).ToList(), cancellationToken);
                var liveByUid = fetched.ToDictionary(m => m.Uid);

                foreach (var action in chunk)
                {
                    if (!liveByUid.TryGetValue(action.Uid, out var live))
                    {
                        IncrementReason(skippedByReason, CleanupReasons.MissingLive);
                        continue;
                    }

                    var liveKey = CleanupGate.FormatGmailMessageKey(live.GmailMessageId);
                    if (!string.Equals(liveKey, action.MessageKey, StringComparison.Ordinal))
                    {
                        IncrementReason(skippedByReason, CleanupReasons.MessageKeyMismatch);
                        continue;
                    }

                    if (!live.GmailLabels.Any(l => string.Equals(l, action.Label, StringComparison.OrdinalIgnoreCase)))
                    {
                        IncrementReason(skippedByReason, CleanupReasons.LabelNotPresent);
                        continue;
                    }

                    readyToUndo.Add(action);
                }
            }

            var orderedSkipped = skippedByReason
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

            onPreview(new UndoPreview(
                RunId: options.RunId,
                Account: accountConfig.Name,
                Folder: group.Key.Folder,
                Label: group.Key.Label,
                ToUndoCount: readyToUndo.Count,
                SkippedByReason: orderedSkipped));

            if (readyToUndo.Count == 0)
            {
                accountResults.Add(new UndoAccountResult(
                    accountConfig.Name, group.Key.Folder, group.Key.Label, 0, 0, orderedSkipped, Aborted: false));
                continue;
            }

            var expectedToken = $"UNDO {readyToUndo.Count.ToString(CultureInfo.InvariantCulture)}";
            var typed = readConfirmation(expectedToken);
            if (!string.Equals(typed, expectedToken, StringComparison.Ordinal))
            {
                anyAborted = true;
                accountResults.Add(new UndoAccountResult(
                    accountConfig.Name, group.Key.Folder, group.Key.Label, readyToUndo.Count, 0, orderedSkipped, Aborted: true));
                continue;
            }

            int undoneCount = 0;
            for (int offset = 0; offset < readyToUndo.Count; offset += LabelBatchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batch = readyToUndo.GetRange(offset, Math.Min(LabelBatchSize, readyToUndo.Count - offset));
                var batchUids = batch.Select(a => a.Uid).ToList();

                await labeler.RemoveLabelAsync(batchUids, group.Key.Label, cancellationToken);
                store.MarkActionsUndone(options.RunId, accountConfig.Name, group.Key.Folder, group.Key.UidValidity, batchUids);
                undoneCount += batch.Count;

                if (offset + LabelBatchSize < readyToUndo.Count && delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken);
            }

            totalUndone += undoneCount;
            accountResults.Add(new UndoAccountResult(
                accountConfig.Name, group.Key.Folder, group.Key.Label, readyToUndo.Count, undoneCount, orderedSkipped, Aborted: false));
        }

        return new UndoResult(options.RunId, accountResults, totalUndone, anyAborted);
    }

    private static string? EvaluateLiveMessage(
        PlanMessageRecord planned,
        LiveMessageMetadata live,
        string runLabel,
        DateTimeOffset cutoffUtc,
        Dictionary<string, HashSet<string>> plannedSendersByThread,
        Dictionary<string, HashSet<string>> liveSendersByThread)
    {
        var liveKey = CleanupGate.FormatGmailMessageKey(live.GmailMessageId);
        if (!string.Equals(liveKey, planned.MessageKey, StringComparison.Ordinal))
            return CleanupReasons.MessageKeyMismatch;

        var liveSender = StateStore.NormalizeSenderAddress(live.FromAddress);
        if (!string.Equals(liveSender, planned.SenderAddress, StringComparison.Ordinal))
            return CleanupReasons.SenderMismatch;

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

        if (live.GmailLabels.Any(l => string.Equals(l, runLabel, StringComparison.OrdinalIgnoreCase)))
            return CleanupReasons.AlreadyLabelled;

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

        if (liveSendersByThread.TryGetValue(liveTidStr, out var liveSenders)
            && (liveSenders.Count > 1 || !liveSenders.Contains(planned.SenderAddress)))
        {
            return CleanupReasons.ThreadUnsafe;
        }

        return null;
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

        var hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..8].ToLowerInvariant();
        return $"run-{nowUtc:yyyyMMdd-HHmmss}-{hex}";
    }

    private static void IncrementReason(Dictionary<string, int> counts, string reason)
    {
        counts.TryGetValue(reason, out var current);
        counts[reason] = current + 1;
    }
}
