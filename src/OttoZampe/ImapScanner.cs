using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;

namespace OttoZampe;

public static partial class ImapScanner
{
    public const int BatchSize = 200;

    private static readonly string[] HeaderNames =
    [
        "List-Unsubscribe",
        "List-Id",
        "In-Reply-To",
        "References"
    ];

    public static FetchRequest BuildFetchRequest(bool includeGmailExtensions)
    {
        var items = MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope;
        if (includeGmailExtensions)
            items |= MessageSummaryItems.GMailMessageId | MessageSummaryItems.GMailThreadId | MessageSummaryItems.GMailLabels;
        return new FetchRequest(items, HeaderNames);
    }

    public static bool HasRedundantGmailInboxAndAll(AccountConfig account)
    {
        if (!IsGmailAccount(account))
            return false;

        var folders = account.EffectiveFolders;
        var hasInbox = folders.Any(f => string.Equals(f.Trim(), "inbox", StringComparison.OrdinalIgnoreCase));
        var hasAll = folders.Any(f => string.Equals(f.Trim(), "all", StringComparison.OrdinalIgnoreCase));
        return hasInbox && hasAll;
    }

    public static List<ScannedMessage> DeduplicateMessages(IEnumerable<ScannedMessage> messages)
    {
        var seen = new HashSet<(string Account, string Key)>();
        var result = new List<ScannedMessage>();

        foreach (var message in messages)
        {
            var accountKey = message.Account.Trim().ToLowerInvariant();
            var dedupeKey = StateStore.ComputeMessageKey(message)
                ?? $"{StateStore.NormalizeFolder(message.Folder)}:{message.Uid}";
            if (seen.Add((accountKey, dedupeKey)))
                result.Add(message);
        }

        return result;
    }

    public static SecureSocketOptions ResolveSocketOptions(bool useSsl) =>
        useSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;

    public static string FormatImapErrorMessage(string accountName, Exception ex)
    {
        if (ex is AuthenticationException)
            return $"{ex.Message} Check the app password (--set-password {accountName}) and that IMAP is enabled in Gmail.";
        return ex.Message;
    }

    public static async Task<AccountScanResult> ScanAccountAsync(
        AccountConfig account,
        string password,
        StateStore state,
        ScanOptions options,
        IScanReporter? reporter = null,
        TextWriter? log = null,
        TextWriter? errorLog = null,
        CancellationToken cancellationToken = default)
    {
        var endpoint = ConfigLoader.ResolveEndpoint(account);
        var outLog = log ?? (reporter is null ? Console.Out : TextWriter.Null);
        var errLog = errorLog ?? (reporter is null ? Console.Error : TextWriter.Null);

        using var client = new ImapClient();
        var socketOptions = ResolveSocketOptions(endpoint.UseSsl);

        outLog.WriteLine($"[{account.Name}] Connecting to {endpoint.Host}:{endpoint.Port}...");
        reporter?.ReportStatus(account.Name, null, $"connecting to {endpoint.Host}:{endpoint.Port}");
        await client.ConnectAsync(endpoint.Host, endpoint.Port, socketOptions, cancellationToken);
        await client.AuthenticateAsync(account.Username, password, cancellationToken);

        var folderClient = new MailKitFolderClient(client, includeMessageCounts: false);
        var useGmailExtensions = IsGmailHost(endpoint.Host) && client.Capabilities.Contains(ImapCapability.GMailExt1);
        var fetchRequest = BuildFetchRequest(useGmailExtensions);

        var rawResult = await ScanFoldersAsync(
            account.Name,
            account.EffectiveFolders,
            async (configuredFolder, ct) =>
            {
                if (!client.IsConnected)
                {
                    outLog.WriteLine($"[{account.Name}] Reconnecting to {endpoint.Host}:{endpoint.Port}...");
                    reporter?.ReportStatus(account.Name, configuredFolder, $"reconnecting to {endpoint.Host}:{endpoint.Port}");
                }
                await EnsureConnectedAsync(
                    () => client.IsConnected,
                    () => client.IsAuthenticated,
                    ct2 => client.ConnectAsync(endpoint.Host, endpoint.Port, socketOptions, ct2),
                    ct2 => client.AuthenticateAsync(account.Username, password, ct2),
                    ct);

                reporter?.ReportStatus(account.Name, configuredFolder, "opening");
                var resolvedName = await ResolveFolderNameAsync(configuredFolder, folderClient, ct);
                var folder = string.Equals(resolvedName, "INBOX", StringComparison.OrdinalIgnoreCase)
                    ? client.Inbox
                    : await client.GetFolderAsync(resolvedName, ct);

                // Strictly read-only: OttoZampe never mutates mailbox state.
                await folder.OpenAsync(FolderAccess.ReadOnly, ct);
                var realFolderName = StateStore.NormalizeFolder(folder.FullName);
                var specialUse = FormatSpecialUseRole(folder.Attributes);
                var isJunkFolder = folder.Attributes.HasFlag(FolderAttributes.Junk)
                    || string.Equals(configuredFolder.Trim(), "spam", StringComparison.OrdinalIgnoreCase);

                return await ScanFolderAsync(
                    account.Name,
                    realFolderName,
                    folder.UidValidity,
                    folder.Count,
                    async (minUid, maxUid, sct) =>
                    {
                        var range = new UniqueIdRange(new UniqueId(minUid), new UniqueId(maxUid));
                        var matched = await folder.SearchAsync(SearchQuery.Uids(range), sct);
                        return matched.Select(u => u.Id).ToList();
                    },
                    async (batchUids, fct) =>
                    {
                        var uids = batchUids.Select(id => new UniqueId(id)).ToList();
                        var summaries = await folder.FetchAsync(uids, fetchRequest, fct);
                        return summaries
                            .Select(s => ToScannedMessage(s, account.Name, realFolderName, folder.UidValidity, useGmailExtensions, isJunkFolder))
                            .ToList();
                    },
                    state,
                    options,
                    outLog,
                    ct,
                    reporter,
                    reporterFolderName: configuredFolder,
                    specialUse: specialUse);
            },
            errLog,
            cancellationToken,
            reporter);

        if (client.IsConnected)
        {
            try
            {
                await client.DisconnectAsync(true, cancellationToken);
            }
            catch
            {
                // Preserve results from already-finished folders if disconnect fails.
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        var ownerAddresses = GetOwnerAddresses(account);
        var classifiedAll = ClassifyConversations(rawResult.Messages, ownerAddresses);
        var deduped = DeduplicateMessages(classifiedAll);
        var (kept, skippedConversations) = FilterClassifiedConversations(deduped, options.IncludeConversations);

        return rawResult with
        {
            Messages = kept,
            PersistedMessages = classifiedAll,
            SkippedConversations = skippedConversations
        };
    }

    private static ScannedMessage ToScannedMessage(
        IMessageSummary summary,
        string accountName,
        string realFolderName,
        uint uidValidity,
        bool useGmailExtensions,
        bool isJunkFolder)
    {
        var mailbox = summary.Envelope?.From?.Mailboxes.FirstOrDefault();
        var fromAddress = mailbox?.Address ?? summary.Envelope?.From?.ToString() ?? "";
        var fromDisplay = string.IsNullOrWhiteSpace(mailbox?.Name) ? null : mailbox.Name.Trim();
        var subject = summary.Envelope?.Subject ?? "";
        var date = summary.Envelope?.Date;
        var listUnsubscribe = summary.Headers?["List-Unsubscribe"];
        var listId = summary.Headers?["List-Id"];
        var inReplyTo = summary.Headers?["In-Reply-To"];
        if (string.IsNullOrWhiteSpace(inReplyTo))
            inReplyTo = summary.Envelope?.InReplyTo;
        var references = summary.Headers?["References"];
        var messageId = summary.Envelope?.MessageId;
        var gmailLabels = useGmailExtensions ? NormalizeGmailLabels(summary.GMailLabels) : null;

        return new ScannedMessage(
            accountName,
            realFolderName,
            summary.UniqueId.Id,
            fromAddress,
            subject,
            date,
            string.IsNullOrWhiteSpace(listUnsubscribe) ? null : listUnsubscribe.Trim(),
            string.IsNullOrWhiteSpace(listId) ? null : listId.Trim(),
            GmailMessageId: useGmailExtensions ? summary.GMailMessageId : null,
            GmailThreadId: useGmailExtensions ? summary.GMailThreadId : null,
            MessageId: string.IsNullOrWhiteSpace(messageId) ? null : messageId.Trim(),
            InReplyTo: string.IsNullOrWhiteSpace(inReplyTo) ? null : inReplyTo.Trim(),
            References: string.IsNullOrWhiteSpace(references) ? null : references.Trim(),
            FromDisplay: fromDisplay,
            UidValidity: uidValidity,
            GmailLabels: gmailLabels,
            IsJunkFolder: isJunkFolder);
    }

    public static async Task<MultiAccountScanResult> ScanAccountsAsync(
        IReadOnlyList<AccountConfig> accounts,
        Func<AccountConfig, IScanReporter, CancellationToken, Task<AccountScanResult>> scanSingleAccountAsync,
        int maxDegreeOfParallelism,
        IScanReporter? reporter = null,
        CancellationToken cancellationToken = default)
    {
        if (maxDegreeOfParallelism < 1)
            throw new ArgumentOutOfRangeException(nameof(maxDegreeOfParallelism), "Parallelism must be at least 1.");

        var slots = new AccountSlot?[accounts.Count];
        var innerReporter = reporter ?? NullScanReporter.Instance;
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegreeOfParallelism,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(Enumerable.Range(0, accounts.Count), parallelOptions, async (index, ct) =>
        {
            ct.ThrowIfCancellationRequested();

            var account = accounts[index];
            var folders = account.EffectiveFolders;
            var accountErrors = new List<ScanError>();
            var trackingReporter = new ForwardingScanReporter(innerReporter, (accountName, folderName, ex) =>
            {
                accountErrors.Add(new ScanError($"{accountName}/{folderName}", ex.Message, ex));
            });

            try
            {
                var result = await scanSingleAccountAsync(account, trackingReporter, ct);
                slots[index] = new AccountSlot(
                    result.Messages,
                    result.PersistedMessages ?? result.Messages,
                    result.FolderProgress,
                    result.PendingStateUpdates,
                    accountErrors,
                    HadError: result.FailedFolders.Count > 0 || accountErrors.Count > 0,
                    SkippedConversations: result.SkippedConversations);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                accountErrors.Add(new ScanError(account.Name, FormatImapErrorMessage(account.Name, ex), ex));
                foreach (var folder in folders)
                    innerReporter.ReportFolderFailed(account.Name, folder, ex);

                slots[index] = new AccountSlot([], [], [], [], accountErrors, HadError: true, SkippedConversations: 0);
            }
        });

        cancellationToken.ThrowIfCancellationRequested();

        // Merge slots in config order so reports, summary, errors, and state updates are deterministic.
        var allMessages = new List<ScannedMessage>();
        var allPersistedMessages = new List<ScannedMessage>();
        var allProgress = new List<FolderProgress>();
        var allPendingUpdates = new List<PendingStateUpdate>();
        var allErrors = new List<ScanError>();
        var hadError = false;
        var skippedConversations = 0;

        foreach (var slot in slots)
        {
            if (slot is null)
                continue;
            allMessages.AddRange(slot.Messages);
            allPersistedMessages.AddRange(slot.PersistedMessages);
            allProgress.AddRange(slot.FolderProgress);
            allPendingUpdates.AddRange(slot.PendingStateUpdates);
            allErrors.AddRange(slot.Errors);
            skippedConversations += slot.SkippedConversations;
            if (slot.HadError)
                hadError = true;
        }

        return new MultiAccountScanResult(
            allMessages,
            allProgress,
            allPendingUpdates,
            allErrors,
            hadError,
            skippedConversations,
            allPersistedMessages);
    }

    private sealed record AccountSlot(
        List<ScannedMessage> Messages,
        List<ScannedMessage> PersistedMessages,
        List<FolderProgress> FolderProgress,
        List<PendingStateUpdate> PendingStateUpdates,
        List<ScanError> Errors,
        bool HadError,
        int SkippedConversations);

    private sealed class NullScanReporter : IScanReporter
    {
        public static readonly NullScanReporter Instance = new();
        public void ReportStatus(string account, string? folder, string message) { }
        public void ReportProgress(string account, string folder, int done, int total) { }
        public void ReportFolderFinished(string account, string folder, string? note = null) { }
        public void ReportFolderFailed(string account, string folder, Exception exception) { }
    }

    public static async Task<AccountScanResult> ScanFoldersAsync(
        string accountName,
        IReadOnlyList<string> folderNames,
        Func<string, CancellationToken, Task<FolderScanResult>> scanSingleFolderAsync,
        TextWriter errorLog,
        CancellationToken cancellationToken = default,
        IScanReporter? reporter = null)
    {
        var messages = new List<ScannedMessage>();
        var progressList = new List<FolderProgress>();
        var pendingUpdates = new List<PendingStateUpdate>();
        var failedFolders = new List<string>();

        foreach (var folderName in folderNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var folderResult = await scanSingleFolderAsync(folderName, cancellationToken);
                messages.AddRange(folderResult.Messages);
                progressList.Add(folderResult.Progress);
                if (folderResult.PendingUpdate is not null)
                    pendingUpdates.Add(folderResult.PendingUpdate);
                if (folderResult.Failure is not null)
                {
                    errorLog.WriteLine($"[{accountName}/{folderName}] Folder scan failed after fetching {folderResult.Messages.Count} message(s): {folderResult.Failure.Message}");
                    reporter?.ReportFolderFailed(accountName, folderName, folderResult.Failure);
                    failedFolders.Add(folderName);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errorLog.WriteLine($"[{accountName}/{folderName}] Folder scan failed: {ex.Message}");
                reporter?.ReportFolderFailed(accountName, folderName, ex);
                failedFolders.Add(folderName);
            }
        }

        return new AccountScanResult(messages, progressList, pendingUpdates, failedFolders);
    }

    private sealed record FolderScanContext(
        string AccountName,
        string FolderName,
        string ReportFolder,
        uint UidValidity,
        int FolderCount,
        Func<uint, uint, CancellationToken, Task<IReadOnlyList<uint>>> SearchUidsAsync,
        Func<IReadOnlyList<uint>, CancellationToken, Task<IReadOnlyList<ScannedMessage>>> FetchBatchAsync,
        StateStore State,
        ScanOptions Options,
        TextWriter Log,
        IScanReporter? Reporter,
        string? SpecialUse,
        CancellationToken CancellationToken);

    public static async Task<FolderScanResult> ScanFolderAsync(
        string accountName,
        string folderName,
        uint uidValidity,
        int folderCount,
        Func<uint, uint, CancellationToken, Task<IReadOnlyList<uint>>> searchUidsAsync,
        Func<IReadOnlyList<uint>, CancellationToken, Task<IReadOnlyList<ScannedMessage>>> fetchBatchAsync,
        StateStore state,
        ScanOptions options,
        TextWriter log,
        CancellationToken cancellationToken = default,
        IScanReporter? reporter = null,
        string? reporterFolderName = null,
        string? specialUse = null)
    {
        var ctx = new FolderScanContext(
            accountName,
            folderName,
            reporterFolderName ?? folderName,
            uidValidity,
            folderCount,
            searchUidsAsync,
            fetchBatchAsync,
            state,
            options,
            log,
            reporter,
            specialUse,
            cancellationToken);
        var results = new List<ScannedMessage>();
        var stored = state.Get(accountName, folderName);
        PendingStateUpdate? pendingUpdate = null;

        if (stored is not null && stored.UidValidity != uidValidity)
        {
            pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, 0, 0, 0, IsReset: true, SpecialUse: specialUse);
            stored = new FolderState(uidValidity, 0, 0, 0, specialUse);
            log.WriteLine($"[{accountName}/{folderName}] UIDVALIDITY changed (now {uidValidity}); reset first_uid and last_uid.");
            reporter?.ReportStatus(accountName, ctx.ReportFolder, $"UIDVALIDITY changed (now {uidValidity}); reset");
        }

        if (folderCount == 0)
        {
            if (stored is null)
                pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, 0, 0, 0, IsReset: true, SpecialUse: specialUse);

            log.WriteLine(options.Backfill
                ? $"[{accountName}/{folderName}] Folder is empty (fully covered)."
                : $"[{accountName}/{folderName}] Folder is empty.");
            reporter?.ReportFolderFinished(accountName, ctx.ReportFolder, options.Backfill ? "empty, fully covered" : "empty");
            return new FolderScanResult(results, new FolderProgress(accountName, folderName, 0, 0), pendingUpdate);
        }

        bool hasScannedRange = stored is not null && stored.FirstUid > 0 && stored.LastUid > 0;

        if (options.Backfill && hasScannedRange)
            return await ScanBackfillAsync(ctx, stored!, results);

        if (!hasScannedRange)
            return await ScanFirstRunAsync(ctx, stored, results, pendingUpdate);

        return await ScanNewMailAsync(ctx, stored!, results);
    }

    private static async Task<FolderScanResult> ScanBackfillAsync(
        FolderScanContext ctx,
        FolderState stored,
        List<ScannedMessage> results)
    {
        if (stored.FirstUid <= 1)
        {
            ctx.Log.WriteLine($"[{ctx.AccountName}/{ctx.FolderName}] Folder is fully covered (no older messages below UID {stored.FirstUid}).");
            ctx.Reporter?.ReportFolderFinished(ctx.AccountName, ctx.ReportFolder, "fully covered");
            return new FolderScanResult(results, BuildProgress(ctx.AccountName, ctx.FolderName, stored, ctx.FolderCount), PendingUpdate: null);
        }

        ctx.Reporter?.ReportStatus(ctx.AccountName, ctx.ReportFolder, "searching");
        var matched = await ctx.SearchUidsAsync(1, stored.FirstUid - 1, ctx.CancellationToken);
        var olderUids = UidRange.Filter(matched, 1, stored.FirstUid - 1)
            .Distinct()
            .OrderByDescending(uid => uid)
            .ToList();

        if (olderUids.Count == 0)
        {
            // Nothing exists below first_uid (lowest UIDs were deleted): record coverage down to UID 1 so --plan sees a complete backfill.
            ctx.Log.WriteLine($"[{ctx.AccountName}/{ctx.FolderName}] Folder is fully covered (no older messages below UID {stored.FirstUid}).");
            ctx.Reporter?.ReportFolderFinished(ctx.AccountName, ctx.ReportFolder, "fully covered");
            var coveredUpdate = new PendingStateUpdate(ctx.AccountName, ctx.FolderName, ctx.UidValidity, 1, stored.LastUid, 0, SpecialUse: ctx.SpecialUse);
            return new FolderScanResult(results, BuildProgress(ctx.AccountName, ctx.FolderName, stored, ctx.FolderCount), coveredUpdate);
        }

        bool reachesStart = olderUids.Count <= ctx.Options.BackfillSize;
        var toScan = reachesStart
            ? olderUids
            : olderUids.Take(ctx.Options.BackfillSize).ToList();

        ctx.Log.WriteLine(reachesStart
            ? $"[{ctx.AccountName}/{ctx.FolderName}] Backfill: scanning remaining {toScan.Count} older message(s)..."
            : $"[{ctx.AccountName}/{ctx.FolderName}] Backfill: found {olderUids.Count} older message(s); scanning newest {toScan.Count}...");

        var (minUid, maxUid, fetchedCount, failure) = await FetchInBatchesAsync(
            ctx.AccountName, ctx.FolderName, ctx.ReportFolder, ctx.UidValidity, toScan, ctx.FetchBatchAsync, results, ctx.Log, "Backfill progress", ctx.Reporter, ctx.CancellationToken);

        if (failure is null)
        {
            if (reachesStart)
            {
                ctx.Log.WriteLine($"[{ctx.AccountName}/{ctx.FolderName}] Folder is fully covered.");
                minUid = 1; // every UID below first_uid was fetched; UIDs never reappear lower, so coverage reaches UID 1
            }

            ctx.Reporter?.ReportFolderFinished(ctx.AccountName, ctx.ReportFolder, reachesStart ? "fully covered" : null);
        }

        return FinishFolderScan(ctx, stored, results, minUid, maxUid, fetchedCount, failure);
    }

    private static async Task<FolderScanResult> ScanFirstRunAsync(
        FolderScanContext ctx,
        FolderState? stored,
        List<ScannedMessage> results,
        PendingStateUpdate? pendingUpdate)
    {
        ctx.Reporter?.ReportStatus(ctx.AccountName, ctx.ReportFolder, "searching");
        var matched = await ctx.SearchUidsAsync(1, uint.MaxValue, ctx.CancellationToken);
        var allUids = UidRange.Filter(matched, 1, uint.MaxValue)
            .Distinct()
            .OrderBy(uid => uid)
            .ToList();

        if (allUids.Count == 0)
        {
            if (stored is null)
                pendingUpdate = new PendingStateUpdate(ctx.AccountName, ctx.FolderName, ctx.UidValidity, 0, 0, 0, IsReset: true, SpecialUse: ctx.SpecialUse);
            ctx.Log.WriteLine($"[{ctx.AccountName}/{ctx.FolderName}] No messages found.");
            ctx.Reporter?.ReportFolderFinished(ctx.AccountName, ctx.ReportFolder, "no messages");
            return new FolderScanResult(results, new FolderProgress(ctx.AccountName, ctx.FolderName, 0, ctx.FolderCount), pendingUpdate);
        }

        var firstRunLimit = ctx.Options.Backfill
            ? Math.Max(ctx.Options.Limit, ctx.Options.BackfillSize)
            : ctx.Options.Limit;

        List<uint> toScan;
        bool reachesStart = allUids.Count <= firstRunLimit;
        if (!reachesStart)
        {
            ctx.Log.WriteLine($"[{ctx.AccountName}/{ctx.FolderName}] First run: found {allUids.Count} message(s); limiting to {firstRunLimit} most recent.");
            toScan = allUids.Skip(allUids.Count - firstRunLimit).Reverse().ToList();
        }
        else
        {
            ctx.Log.WriteLine($"[{ctx.AccountName}/{ctx.FolderName}] First run: fetching headers for {allUids.Count} message(s)...");
            toScan = allUids.AsEnumerable().Reverse().ToList();
        }

        // Descending order on first run keeps [first_uid, last_uid] contiguous at the newest end if interrupted.
        var (minUid, maxUid, fetchedCount, failure) = await FetchInBatchesAsync(
            ctx.AccountName, ctx.FolderName, ctx.ReportFolder, ctx.UidValidity, toScan, ctx.FetchBatchAsync, results, ctx.Log, "Progress", ctx.Reporter, ctx.CancellationToken);

        if (failure is null)
        {
            if (ctx.Options.Backfill && reachesStart)
                ctx.Log.WriteLine($"[{ctx.AccountName}/{ctx.FolderName}] Folder is fully covered.");
            if (reachesStart)
                minUid = 1; // the whole folder was fetched, so coverage reaches UID 1 even if the lowest UIDs were deleted

            ctx.Reporter?.ReportFolderFinished(ctx.AccountName, ctx.ReportFolder, ctx.Options.Backfill && reachesStart ? "fully covered" : null);
        }

        return FinishFolderScan(ctx, stored, results, minUid, maxUid, fetchedCount, failure);
    }

    private static async Task<FolderScanResult> ScanNewMailAsync(
        FolderScanContext ctx,
        FolderState stored,
        List<ScannedMessage> results)
    {
        List<uint> newUids = [];
        if (stored.LastUid < uint.MaxValue)
        {
            ctx.Reporter?.ReportStatus(ctx.AccountName, ctx.ReportFolder, "searching");
            var matched = await ctx.SearchUidsAsync(stored.LastUid + 1, uint.MaxValue, ctx.CancellationToken);
            newUids = UidRange.Filter(matched, stored.LastUid + 1, uint.MaxValue)
                .Distinct()
                .OrderBy(uid => uid)
                .ToList();
        }

        var removedUids = await FindRemovedUidsAsync(ctx.AccountName, ctx.FolderName, ctx.UidValidity, ctx.FolderCount - newUids.Count, stored.LastUid, ctx.SearchUidsAsync, ctx.State, ctx.Log, ctx.CancellationToken);
        // Short notes: the live view's status column cuts off after about 15 characters.
        var removedNote = removedUids is null ? "prune skipped"
            : removedUids.Count > 0 ? $"removed {removedUids.Count}" : null;
        removedUids ??= [];

        if (newUids.Count == 0)
        {
            ctx.Log.WriteLine($"[{ctx.AccountName}/{ctx.FolderName}] No new messages.");
            ctx.Reporter?.ReportFolderFinished(ctx.AccountName, ctx.ReportFolder, removedNote ?? "no new messages");
            PendingStateUpdate? pruneUpdate = removedUids.Count > 0
                ? new PendingStateUpdate(ctx.AccountName, ctx.FolderName, ctx.UidValidity, 0, 0, 0, SpecialUse: ctx.SpecialUse, RemovedUids: removedUids)
                : null;
            return new FolderScanResult(results, BuildProgress(ctx.AccountName, ctx.FolderName, stored, ctx.FolderCount), pruneUpdate);
        }

        ctx.Log.WriteLine($"[{ctx.AccountName}/{ctx.FolderName}] Fetching headers for {newUids.Count} new message(s)...");

        // Ascending order after first run ensures last_uid advances without gaps even if interrupted.
        var (newMinUid, newMaxUid, newFetchedCount, failure) = await FetchInBatchesAsync(
            ctx.AccountName, ctx.FolderName, ctx.ReportFolder, ctx.UidValidity, newUids, ctx.FetchBatchAsync, results, ctx.Log, "Progress", ctx.Reporter, ctx.CancellationToken);

        if (failure is null)
            ctx.Reporter?.ReportFolderFinished(ctx.AccountName, ctx.ReportFolder, removedNote);

        // Skip pruning on partial fetch failure so deleted rows are only pruned on a clean folder scan.
        var pruned = failure is null && removedUids.Count > 0 ? removedUids : null;
        return FinishFolderScan(ctx, stored, results, newMinUid, newMaxUid, newFetchedCount, failure, pruned);
    }

    private static FolderScanResult FinishFolderScan(
        FolderScanContext ctx,
        FolderState? stored,
        List<ScannedMessage> results,
        uint minUid,
        uint maxUid,
        int fetchedCount,
        Exception? failure,
        IReadOnlyList<uint>? removedUids = null)
    {
        var pendingUpdate = new PendingStateUpdate(
            ctx.AccountName, ctx.FolderName, ctx.UidValidity, minUid, maxUid, fetchedCount,
            SpecialUse: ctx.SpecialUse, RemovedUids: removedUids);
        var nextState = StateStore.ComputeNextState(stored, ctx.UidValidity, minUid, maxUid, fetchedCount);
        return new FolderScanResult(results, BuildProgress(ctx.AccountName, ctx.FolderName, nextState, ctx.FolderCount), pendingUpdate, Failure: failure);
    }

    // Stored UIDs up to last_uid that the server no longer has (deleted or moved out of this folder).
    // Returns null when the live search looks wrong and pruning was skipped.
    private static async Task<IReadOnlyList<uint>?> FindRemovedUidsAsync(
        string accountName,
        string folderName,
        uint uidValidity,
        int expectedOldCount,
        uint lastUid,
        Func<uint, uint, CancellationToken, Task<IReadOnlyList<uint>>> searchUidsAsync,
        StateStore state,
        TextWriter log,
        CancellationToken cancellationToken)
    {
        var live = UidRange.Filter(await searchUidsAsync(1, lastUid, cancellationToken), 1, lastUid)
            .ToHashSet();

        if (live.Count < expectedOldCount)
        {
            log.WriteLine($"[{accountName}/{folderName}] Live search returned {live.Count} UID(s) (expected at least {expectedOldCount}); skipping prune.");
            return null;
        }

        var removed = state.GetStoredUids(accountName, folderName, uidValidity, lastUid)
            .Where(uid => !live.Contains(uid))
            .ToList();
        if (removed.Count > 0)
            log.WriteLine($"[{accountName}/{folderName}] Removed {removed.Count} deleted message(s) from the local database.");
        return removed;
    }

    public static async Task EnsureConnectedAsync(
        Func<bool> isConnected,
        Func<bool> isAuthenticated,
        Func<CancellationToken, Task> connectAsync,
        Func<CancellationToken, Task> authenticateAsync,
        CancellationToken cancellationToken)
    {
        if (!isConnected())
        {
            await connectAsync(cancellationToken);
            await authenticateAsync(cancellationToken);
        }
        else if (!isAuthenticated())
        {
            await authenticateAsync(cancellationToken);
        }
    }

    private static async Task<(uint MinUid, uint MaxUid, int FetchedCount, Exception? Failure)> FetchInBatchesAsync(
        string accountName,
        string folderName,
        string reportFolder,
        uint uidValidity,
        List<uint> uidsToScan,
        Func<IReadOnlyList<uint>, CancellationToken, Task<IReadOnlyList<ScannedMessage>>> fetchBatchAsync,
        List<ScannedMessage> results,
        TextWriter log,
        string progressLabel,
        IScanReporter? reporter,
        CancellationToken cancellationToken)
    {
        int processed = 0;
        int fetchedCount = 0;
        uint minUid = uint.MaxValue;
        uint maxUid = 0;
        bool completedAnyBatch = false;

        reporter?.ReportProgress(accountName, reportFolder, 0, uidsToScan.Count);

        for (int offset = 0; offset < uidsToScan.Count; offset += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = uidsToScan.GetRange(offset, Math.Min(BatchSize, uidsToScan.Count - offset));
            IReadOnlyList<ScannedMessage> fetched;
            try
            {
                fetched = await fetchBatchAsync(batch, cancellationToken);
            }
            catch (Exception ex) when (completedAnyBatch && (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
            {
                return (minUid, maxUid, fetchedCount, ex);
            }

            completedAnyBatch = true;
            foreach (var msg in fetched)
                results.Add(msg.UidValidity == 0 ? msg with { UidValidity = uidValidity } : msg);
            fetchedCount += fetched.Count;

            foreach (var uid in batch)
            {
                if (uid < minUid) minUid = uid;
                if (uid > maxUid) maxUid = uid;
            }

            processed += batch.Count;
            log.WriteLine($"[{accountName}/{folderName}] {progressLabel}: {processed}/{uidsToScan.Count}");
            reporter?.ReportProgress(accountName, reportFolder, processed, uidsToScan.Count);
        }

        return (minUid, maxUid, fetchedCount, null);
    }

    private static FolderProgress BuildProgress(string accountName, string folderName, FolderState? state, int folderCount)
    {
        // shortcut: approximate count from scanned_count clamped to folder.Count; switch to UID SEARCH COUNT if exactness after deletions is needed.
        int scannedApprox = state is null ? 0 : Math.Min(state.ScannedCount, folderCount);
        return new FolderProgress(accountName, folderName, scannedApprox, folderCount);
    }
}
