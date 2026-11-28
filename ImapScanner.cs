using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;

namespace OttoZampe;

public static class ImapScanner
{
    public const int BatchSize = 200;

    private static readonly FetchRequest HeaderFetchRequest = new(
        MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope,
        new[] { "List-Unsubscribe", "List-Id" });

    public static SecureSocketOptions ResolveSocketOptions(bool useSsl) =>
        useSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;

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

        var result = await ScanFoldersAsync(
            account.Name,
            account.Folders ?? ["INBOX"],
            async (folderName, ct) =>
            {
                reporter?.ReportStatus(account.Name, folderName, "opening");
                var folder = string.Equals(folderName, "INBOX", StringComparison.OrdinalIgnoreCase)
                    ? client.Inbox
                    : await client.GetFolderAsync(folderName, ct);

                // Strictly read-only: OttoZampe never mutates mailbox state.
                await folder.OpenAsync(FolderAccess.ReadOnly, ct);

                return await ScanFolderAsync(
                    account.Name,
                    folderName,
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
                        var summaries = await folder.FetchAsync(uids, HeaderFetchRequest, fct);
                        return summaries.Select(summary =>
                        {
                            var mailbox = summary.Envelope?.From?.Mailboxes.FirstOrDefault();
                            var fromAddress = mailbox?.Address ?? summary.Envelope?.From?.ToString() ?? "";
                            var subject = summary.Envelope?.Subject ?? "";
                            var date = summary.Envelope?.Date;
                            var listUnsubscribe = summary.Headers?["List-Unsubscribe"];
                            var listId = summary.Headers?["List-Id"];

                            return new ScannedMessage(
                                account.Name,
                                folderName,
                                summary.UniqueId.Id,
                                fromAddress,
                                subject,
                                date,
                                string.IsNullOrWhiteSpace(listUnsubscribe) ? null : listUnsubscribe.Trim(),
                                string.IsNullOrWhiteSpace(listId) ? null : listId.Trim());
                        }).ToList();
                    },
                    state,
                    options,
                    outLog,
                    ct,
                    reporter);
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

        return result;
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
            try
            {
                var folderResult = await scanSingleFolderAsync(folderName, cancellationToken);
                messages.AddRange(folderResult.Messages);
                progressList.Add(folderResult.Progress);
                if (folderResult.PendingUpdate is not null)
                    pendingUpdates.Add(folderResult.PendingUpdate);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errorLog.WriteLine($"[{accountName}/{folderName}] Folder scan failed: {ex.Message}");
                reporter?.ReportFolderFailed(accountName, folderName, ex);
                failedFolders.Add(folderName);
            }
        }

        return new AccountScanResult(messages, progressList, pendingUpdates, failedFolders);
    }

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
        IScanReporter? reporter = null)
    {
        var results = new List<ScannedMessage>();
        var stored = state.Get(accountName, folderName);
        PendingStateUpdate? pendingUpdate = null;

        if (stored is not null && stored.UidValidity != uidValidity)
        {
            pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, 0, 0, 0, IsReset: true);
            stored = new FolderState(uidValidity, 0, 0, 0);
            log.WriteLine($"[{accountName}/{folderName}] UIDVALIDITY changed (now {uidValidity}); reset first_uid and last_uid.");
            reporter?.ReportStatus(accountName, folderName, $"UIDVALIDITY changed (now {uidValidity}); reset");
        }

        if (folderCount == 0)
        {
            if (stored is null)
                pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, 0, 0, 0, IsReset: true);

            log.WriteLine(options.Backfill
                ? $"[{accountName}/{folderName}] Folder is empty (fully covered)."
                : $"[{accountName}/{folderName}] Folder is empty.");
            reporter?.ReportFolderFinished(accountName, folderName, options.Backfill ? "empty, fully covered" : "empty");
            return new FolderScanResult(results, new FolderProgress(accountName, folderName, 0, 0), pendingUpdate);
        }

        bool hasScannedRange = stored is not null && stored.FirstUid > 0 && stored.LastUid > 0;

        if (options.Backfill)
        {
            if (!hasScannedRange)
            {
                log.WriteLine($"[{accountName}/{folderName}] No prior scan state; run without --backfill first.");
                reporter?.ReportFolderFinished(accountName, folderName, "no prior state");
                return new FolderScanResult(results, new FolderProgress(accountName, folderName, 0, folderCount), pendingUpdate);
            }

            if (stored!.FirstUid <= 1)
            {
                log.WriteLine($"[{accountName}/{folderName}] Folder is fully covered (no older messages below UID {stored.FirstUid}).");
                reporter?.ReportFolderFinished(accountName, folderName, "fully covered");
                return new FolderScanResult(results, BuildProgress(accountName, folderName, stored, folderCount), pendingUpdate);
            }

            reporter?.ReportStatus(accountName, folderName, "searching");
            var matched = await searchUidsAsync(1, stored.FirstUid - 1, cancellationToken);
            // Filter client-side because IMAP UID range responses can include out-of-range edge UIDs.
            var olderUids = matched
                .Where(uid => uid > 0 && uid < stored.FirstUid)
                .Distinct()
                .OrderByDescending(uid => uid)
                .ToList();

            if (olderUids.Count == 0)
            {
                log.WriteLine($"[{accountName}/{folderName}] Folder is fully covered (no older messages below UID {stored.FirstUid}).");
                reporter?.ReportFolderFinished(accountName, folderName, "fully covered");
                return new FolderScanResult(results, BuildProgress(accountName, folderName, stored, folderCount), pendingUpdate);
            }

            bool reachesStart = olderUids.Count <= options.BackfillSize;
            var toScan = reachesStart
                ? olderUids
                : olderUids.Take(options.BackfillSize).ToList();

            log.WriteLine(reachesStart
                ? $"[{accountName}/{folderName}] Backfill: scanning remaining {toScan.Count} older message(s)..."
                : $"[{accountName}/{folderName}] Backfill: found {olderUids.Count} older message(s); scanning newest {toScan.Count}...");

            var (minUid, maxUid, fetchedCount) = await FetchInBatchesAsync(
                accountName, folderName, toScan, fetchBatchAsync, results, log, "Backfill progress", reporter, cancellationToken);

            if (reachesStart)
                log.WriteLine($"[{accountName}/{folderName}] Folder is fully covered.");

            reporter?.ReportFolderFinished(accountName, folderName, reachesStart ? "fully covered" : null);
            pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, minUid, maxUid, fetchedCount);
            var nextBackfillState = StateStore.ComputeNextState(stored, uidValidity, minUid, maxUid, fetchedCount);
            return new FolderScanResult(results, BuildProgress(accountName, folderName, nextBackfillState, folderCount), pendingUpdate);
        }

        // Normal mode (no --backfill)
        if (!hasScannedRange)
        {
            reporter?.ReportStatus(accountName, folderName, "searching");
            var matched = await searchUidsAsync(1, uint.MaxValue, cancellationToken);
            var allUids = matched
                .Where(uid => uid > 0)
                .Distinct()
                .OrderBy(uid => uid)
                .ToList();

            if (allUids.Count == 0)
            {
                if (stored is null)
                    pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, 0, 0, 0, IsReset: true);
                log.WriteLine($"[{accountName}/{folderName}] No messages found.");
                reporter?.ReportFolderFinished(accountName, folderName, "no messages");
                return new FolderScanResult(results, new FolderProgress(accountName, folderName, 0, folderCount), pendingUpdate);
            }

            List<uint> toScan;
            if (allUids.Count > options.Limit)
            {
                log.WriteLine($"[{accountName}/{folderName}] First run: found {allUids.Count} message(s); limiting to {options.Limit} most recent.");
                toScan = allUids.Skip(allUids.Count - options.Limit).Reverse().ToList();
            }
            else
            {
                log.WriteLine($"[{accountName}/{folderName}] First run: fetching headers for {allUids.Count} message(s)...");
                toScan = allUids.AsEnumerable().Reverse().ToList();
            }

            // Descending order on first run keeps [first_uid, last_uid] contiguous at the newest end if interrupted.
            var (minUid, maxUid, fetchedCount) = await FetchInBatchesAsync(
                accountName, folderName, toScan, fetchBatchAsync, results, log, "Progress", reporter, cancellationToken);

            reporter?.ReportFolderFinished(accountName, folderName);
            pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, minUid, maxUid, fetchedCount);
            var nextFirstState = StateStore.ComputeNextState(stored, uidValidity, minUid, maxUid, fetchedCount);
            return new FolderScanResult(results, BuildProgress(accountName, folderName, nextFirstState, folderCount), pendingUpdate);
        }

        List<uint> newUids = [];
        if (stored!.LastUid < uint.MaxValue)
        {
            reporter?.ReportStatus(accountName, folderName, "searching");
            var matched = await searchUidsAsync(stored.LastUid + 1, uint.MaxValue, cancellationToken);
            // Filter client-side because IMAP UID ranges like N:* still return the highest UID when N > max.
            newUids = matched
                .Where(uid => uid > stored.LastUid)
                .Distinct()
                .OrderBy(uid => uid)
                .ToList();
        }

        if (newUids.Count == 0)
        {
            log.WriteLine($"[{accountName}/{folderName}] No new messages.");
            reporter?.ReportFolderFinished(accountName, folderName, "no new messages");
            return new FolderScanResult(results, BuildProgress(accountName, folderName, stored, folderCount), pendingUpdate);
        }

        log.WriteLine($"[{accountName}/{folderName}] Fetching headers for {newUids.Count} new message(s)...");

        // Ascending order after first run ensures last_uid advances without gaps even if interrupted.
        var (newMinUid, newMaxUid, newFetchedCount) = await FetchInBatchesAsync(
            accountName, folderName, newUids, fetchBatchAsync, results, log, "Progress", reporter, cancellationToken);

        reporter?.ReportFolderFinished(accountName, folderName);
        pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, newMinUid, newMaxUid, newFetchedCount);
        var nextNormalState = StateStore.ComputeNextState(stored, uidValidity, newMinUid, newMaxUid, newFetchedCount);
        return new FolderScanResult(results, BuildProgress(accountName, folderName, nextNormalState, folderCount), pendingUpdate);
    }

    private static async Task<(uint MinUid, uint MaxUid, int FetchedCount)> FetchInBatchesAsync(
        string accountName,
        string folderName,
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

        reporter?.ReportProgress(accountName, folderName, 0, uidsToScan.Count);

        for (int offset = 0; offset < uidsToScan.Count; offset += BatchSize)
        {
            var batch = uidsToScan.GetRange(offset, Math.Min(BatchSize, uidsToScan.Count - offset));
            var fetched = await fetchBatchAsync(batch, cancellationToken);
            results.AddRange(fetched);
            fetchedCount += fetched.Count;

            foreach (var uid in batch)
            {
                if (uid < minUid) minUid = uid;
                if (uid > maxUid) maxUid = uid;
            }

            processed += batch.Count;
            log.WriteLine($"[{accountName}/{folderName}] {progressLabel}: {processed}/{uidsToScan.Count}");
            reporter?.ReportProgress(accountName, folderName, processed, uidsToScan.Count);
        }

        return (minUid, maxUid, fetchedCount);
    }

    private static FolderProgress BuildProgress(string accountName, string folderName, FolderState? state, int folderCount)
    {
        // shortcut: approximate count from scanned_count clamped to folder.Count; switch to UID SEARCH COUNT if exactness after deletions is needed.
        int scannedApprox = state is null ? 0 : Math.Min(state.ScannedCount, folderCount);
        return new FolderProgress(accountName, folderName, scannedApprox, folderCount);
    }
}
