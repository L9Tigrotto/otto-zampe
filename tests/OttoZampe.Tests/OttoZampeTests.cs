using MailKit;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using OttoZampe;
using Spectre.Console;

namespace OttoZampe.Tests;

public class OttoZampeTests
{
    private static Task<IReadOnlyList<uint>> FakeSearch(IEnumerable<uint> folderUids, uint minUid, uint maxUid)
    {
        IReadOnlyList<uint> result = folderUids.Where(u => u >= minUid && u <= maxUid).ToList();
        return Task.FromResult(result);
    }

    private static Task<IReadOnlyList<ScannedMessage>> FakeFetch(
        string account,
        string folder,
        IReadOnlyList<uint> batchUids,
        List<uint>? recordedOrder = null)
    {
        recordedOrder?.AddRange(batchUids);
        IReadOnlyList<ScannedMessage> messages = batchUids
            .Select(uid => new ScannedMessage(
                account,
                folder,
                uid,
                $"sender{uid % 3}@example.com",
                $"Subject {uid}",
                DateTimeOffset.UtcNow,
                null,
                null))
            .ToList();
        return Task.FromResult(messages);
    }

    private static void CommitIfAny(StateStore store, PendingStateUpdate? update)
    {
        if (update is not null)
            store.ApplyUpdates([update]);
    }

    [Fact]
    public async Task FirstRun_RespectsLimit_AndSetsFirstAndLastUid()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        var uids = Enumerable.Range(1, 50).Select(i => (uint)i).ToList();
        var log = new StringWriter();

        var result = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 100,
            folderCount: uids.Count,
            (min, max, _) => FakeSearch(uids, min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch),
            store,
            new ScanOptions(Limit: 10),
            log);

        Assert.Equal(10, result.Messages.Count);
        Assert.Equal(Enumerable.Range(41, 10).Select(i => (uint)i), result.Messages.Select(m => m.Uid).OrderBy(u => u));
        Assert.Null(store.Get("personal", "INBOX"));

        CommitIfAny(store, result.PendingUpdate);

        var state = store.Get("personal", "INBOX");
        Assert.NotNull(state);
        Assert.Equal(100u, state.UidValidity);
        Assert.Equal(41u, state.FirstUid);
        Assert.Equal(50u, state.LastUid);
        Assert.Equal(10, state.ScannedCount);

        Assert.Equal(10, result.Progress.ScannedApprox);
        Assert.Equal(50, result.Progress.TotalMessages);
    }

    [Fact]
    public async Task FirstRun_CountAtOrBelowLimit_ScansAllInDescendingOrder()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        var uids = Enumerable.Range(1, 5).Select(i => (uint)i).ToList();
        var fetchedOrder = new List<uint>();
        var log = new StringWriter();

        var result = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 100,
            folderCount: uids.Count,
            (min, max, _) => FakeSearch(uids, min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch, fetchedOrder),
            store,
            new ScanOptions(Limit: 10),
            log);

        Assert.Equal(5, result.Messages.Count);
        Assert.Equal(new uint[] { 5, 4, 3, 2, 1 }, fetchedOrder);
        Assert.Contains("fetching headers for 5 message(s)", log.ToString());

        CommitIfAny(store, result.PendingUpdate);
        var state = store.Get("personal", "INBOX")!;
        Assert.Equal(1u, state.FirstUid);
        Assert.Equal(5u, state.LastUid);
        Assert.Equal(5, state.ScannedCount);
        Assert.Equal(5, result.Progress.ScannedApprox);
    }

    [Fact]
    public async Task NormalRun_AdvancesLastUidOnly_AndNeverSkipsNewMailBeyondLimit()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        var uids = Enumerable.Range(1, 50).Select(i => (uint)i).ToList();
        var log = new StringWriter();

        // First run caps at limit = 10 -> covers 41..50.
        var first = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 100,
            folderCount: uids.Count,
            (min, max, _) => FakeSearch(uids, min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch),
            store,
            new ScanOptions(Limit: 10),
            log);
        CommitIfAny(store, first.PendingUpdate);

        // 450 new messages arrive (> Limit=10 and > BatchSize=200); none may be skipped.
        uids.AddRange(Enumerable.Range(51, 450).Select(i => (uint)i));
        var fetchedOrder = new List<uint>();

        var second = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 100,
            folderCount: uids.Count,
            (min, max, _) => FakeSearch(uids, min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch, fetchedOrder),
            store,
            new ScanOptions(Limit: 10),
            log);
        CommitIfAny(store, second.PendingUpdate);

        Assert.Equal(450, second.Messages.Count);
        Assert.Equal(Enumerable.Range(51, 450).Select(i => (uint)i), fetchedOrder);

        var state = store.Get("personal", "INBOX");
        Assert.NotNull(state);
        Assert.Equal(41u, state.FirstUid);
        Assert.Equal(500u, state.LastUid);
        Assert.Equal(460, state.ScannedCount);
        Assert.Equal(460, second.Progress.ScannedApprox);
        Assert.Equal(500, second.Progress.TotalMessages);
    }

    [Fact]
    public async Task NormalRun_WithNoNewMail_DoesNotFetchAndLeavesStateUnchanged()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        store.RecordScanned("personal", "INBOX", uidValidity: 100, batchMinUid: 1, batchMaxUid: 20, scannedInBatch: 20);
        var uids = Enumerable.Range(1, 20).Select(i => (uint)i).ToList();
        var fetchCalled = false;
        var log = new StringWriter();

        var result = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 100,
            folderCount: uids.Count,
            (min, max, _) => FakeSearch(uids, min, max),
            (_, _) =>
            {
                fetchCalled = true;
                return Task.FromResult<IReadOnlyList<ScannedMessage>>([]);
            },
            store,
            new ScanOptions(Limit: 10),
            log);

        Assert.False(fetchCalled);
        Assert.Empty(result.Messages);
        Assert.Null(result.PendingUpdate);
        Assert.Contains("No new messages", log.ToString());
        Assert.Equal(20, result.Progress.ScannedApprox);
    }

    private static async Task<StateStore> StoreWithTenInboxRowsAsync()
    {
        var store = new StateStore(":memory:", TextWriter.Null);
        var uids = Enumerable.Range(1, 10).Select(i => (uint)i).ToList();
        var first = await ImapScanner.ScanFolderAsync("personal", "INBOX", 100, uids.Count,
            (min, max, _) => FakeSearch(uids, min, max), (batch, _) => FakeFetch("personal", "INBOX", batch),
            store, new ScanOptions(Limit: 10), TextWriter.Null);
        store.ApplyUpdates([first.PendingUpdate!], first.Messages);
        return store;
    }

    [Fact]
    public async Task NormalRun_PrunesRowsMissingOnServer_KeepsStateAndOtherRows()
    {
        using var store = await StoreWithTenInboxRowsAsync();
        store.ApplyUpdates([],
        [
            new ScannedMessage("personal", "Archive", 2, "a@example.com", "s", DateTimeOffset.UtcNow, null, null, UidValidity: 100),
            new ScannedMessage("personal", "INBOX", 2, "a@example.com", "s", DateTimeOffset.UtcNow, null, null, UidValidity: 99)
        ]);
        uint[] live = [1, 3, 5];
        var log = new StringWriter();

        var result = await ImapScanner.ScanFolderAsync("personal", "INBOX", 100, live.Length,
            (min, max, _) => FakeSearch(live, min, max), (batch, _) => FakeFetch("personal", "INBOX", batch),
            store, new ScanOptions(Limit: 10), log);
        Assert.Equal(new uint[] { 1, 3, 5 }, store.GetStoredUids("personal", "INBOX", 100, 10)
            .Except(result.PendingUpdate!.RemovedUids!).OrderBy(u => u));
        store.ApplyUpdates([result.PendingUpdate!], result.Messages);

        Assert.Equal(new uint[] { 1, 3, 5 }, store.GetStoredUids("personal", "INBOX", 100, uint.MaxValue).OrderBy(u => u));
        Assert.Equal(new uint[] { 2 }, store.GetStoredUids("personal", "Archive", 100, uint.MaxValue));
        Assert.Equal(new uint[] { 2 }, store.GetStoredUids("personal", "INBOX", 99, uint.MaxValue));
        var state = store.Get("personal", "INBOX")!;
        Assert.Equal(1u, state.FirstUid);
        Assert.Equal(10u, state.LastUid);
        Assert.Contains("Removed 7 deleted message(s)", log.ToString());
    }

    [Fact]
    public async Task NormalRun_PruneAndNewMail_CommitTogether()
    {
        using var store = await StoreWithTenInboxRowsAsync();
        uint[] live = [2, 4, 11, 12];

        var result = await ImapScanner.ScanFolderAsync("personal", "INBOX", 100, live.Length,
            (min, max, _) => FakeSearch(live, min, max), (batch, _) => FakeFetch("personal", "INBOX", batch),
            store, new ScanOptions(Limit: 10), TextWriter.Null);
        store.ApplyUpdates([result.PendingUpdate!], result.Messages);

        Assert.Equal(new uint[] { 2, 4, 11, 12 }, store.GetStoredUids("personal", "INBOX", 100, uint.MaxValue).OrderBy(u => u));
        Assert.Equal(12u, store.Get("personal", "INBOX")!.LastUid);
    }

    [Fact]
    public async Task NormalRun_EmptyLiveSearch_WithMessages_DoesNotPrune()
    {
        using var store = await StoreWithTenInboxRowsAsync();
        var log = new StringWriter();
        var reporter = new RecordingScanReporter();

        var result = await ImapScanner.ScanFolderAsync("personal", "INBOX", 100, folderCount: 10,
            (_, _, _) => Task.FromResult<IReadOnlyList<uint>>([]), (batch, _) => FakeFetch("personal", "INBOX", batch),
            store, new ScanOptions(Limit: 10), log, reporter: reporter);

        Assert.Null(result.PendingUpdate);
        Assert.Contains(reporter.Finished, f => f.Note == "prune skipped");
        Assert.Contains("skipping prune", log.ToString());
        Assert.Equal(10, store.GetStoredUids("personal", "INBOX", 100, uint.MaxValue).Count);
    }

    [Fact]
    public async Task NormalRun_PartialLiveSearch_DoesNotPrune()
    {
        using var store = await StoreWithTenInboxRowsAsync();
        var log = new StringWriter();
        var reporter = new RecordingScanReporter();

        // Server says folder has 10 messages (0 new), but UID SEARCH 1:10 returns only 1 UID.
        var result = await ImapScanner.ScanFolderAsync("personal", "INBOX", 100, folderCount: 10,
            (min, max, _) => min == 1 ? Task.FromResult<IReadOnlyList<uint>>([1]) : Task.FromResult<IReadOnlyList<uint>>([]),
            (batch, _) => FakeFetch("personal", "INBOX", batch),
            store, new ScanOptions(Limit: 10), log, reporter: reporter);

        Assert.Null(result.PendingUpdate);
        Assert.Contains(reporter.Finished, f => f.Note == "prune skipped");
        Assert.Contains("skipping prune", log.ToString());
        Assert.Equal(10, store.GetStoredUids("personal", "INBOX", 100, uint.MaxValue).Count);
    }

    [Fact]
    public async Task NormalRun_PruneSearchThrows_PrunesNothing()
    {
        using var store = await StoreWithTenInboxRowsAsync();

        await Assert.ThrowsAsync<IOException>(() => ImapScanner.ScanFolderAsync("personal", "INBOX", 100, folderCount: 10,
            (min, max, _) => min == 1 ? throw new IOException("search failed") : FakeSearch([], min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch),
            store, new ScanOptions(Limit: 10), TextWriter.Null));

        Assert.Equal(10, store.GetStoredUids("personal", "INBOX", 100, uint.MaxValue).Count);
    }

    [Fact]
    public async Task Backfill_DoesNotPrune()
    {
        using var store = await StoreWithTenInboxRowsAsync();
        uint[] live = [1];

        var result = await ImapScanner.ScanFolderAsync("personal", "INBOX", 100, live.Length,
            (min, max, _) => FakeSearch(live, min, max), (batch, _) => FakeFetch("personal", "INBOX", batch),
            store, new ScanOptions(Limit: 10, Backfill: true), TextWriter.Null);
        if (result.PendingUpdate is not null)
            store.ApplyUpdates([result.PendingUpdate], result.Messages);

        Assert.Equal(10, store.GetStoredUids("personal", "INBOX", 100, uint.MaxValue).Count);
    }

    [Fact]
    public async Task Backfill_MovesFirstUidDown_NewestFirst_IgnoresNewMail_AndStopsAtCovered()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        // Lowest UID is 5 (not 1) to also verify covered detection when older UIDs are absent.
        var uids = Enumerable.Range(5, 46).Select(i => (uint)i).ToList(); // 5..50
        var log = new StringWriter();

        // First run with limit 10 -> covers 41..50.
        var first = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 100,
            folderCount: uids.Count,
            (min, max, _) => FakeSearch(uids, min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch),
            store,
            new ScanOptions(Limit: 10),
            log);
        CommitIfAny(store, first.PendingUpdate);

        // New mail arrives after first run (51..60); backfill must NOT scan it.
        uids.AddRange(Enumerable.Range(51, 10).Select(i => (uint)i));

        // Backfill #1: backfill-size 20 -> scans 40 down to 21.
        var run1Order = new List<uint>();
        var bf1 = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 100,
            folderCount: uids.Count,
            (min, max, _) => FakeSearch(uids, min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch, run1Order),
            store,
            new ScanOptions(Backfill: true, BackfillSize: 20),
            log);
        CommitIfAny(store, bf1.PendingUpdate);

        Assert.Equal(20, bf1.Messages.Count);
        Assert.Equal(Enumerable.Range(21, 20).Reverse().Select(i => (uint)i), run1Order);
        var stateAfter1 = store.Get("personal", "INBOX")!;
        Assert.Equal(21u, stateAfter1.FirstUid);
        Assert.Equal(50u, stateAfter1.LastUid);

        // Backfill #2: backfill-size 20 -> scans remaining 16 messages (20 down to 5) and reports covered.
        var run2Log = new StringWriter();
        var run2Order = new List<uint>();
        var bf2 = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 100,
            folderCount: uids.Count,
            (min, max, _) => FakeSearch(uids, min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch, run2Order),
            store,
            new ScanOptions(Backfill: true, BackfillSize: 20),
            run2Log);
        CommitIfAny(store, bf2.PendingUpdate);

        Assert.Equal(16, bf2.Messages.Count);
        Assert.Equal(Enumerable.Range(5, 16).Reverse().Select(i => (uint)i), run2Order);
        Assert.Contains("fully covered", run2Log.ToString(), StringComparison.OrdinalIgnoreCase);

        // Coverage reached the start, so first_uid is recorded as 1 even though UIDs 1-4 do not exist.
        var stateAfter2 = store.Get("personal", "INBOX")!;
        Assert.Equal(1u, stateAfter2.FirstUid);
        Assert.Equal(50u, stateAfter2.LastUid);

        // Backfill #3: no UIDs remain below first_uid (5) -> scans nothing, prints fully covered.
        var run3Log = new StringWriter();
        var bf3 = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 100,
            folderCount: uids.Count,
            (min, max, _) => FakeSearch(uids, min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch),
            store,
            new ScanOptions(Backfill: true, BackfillSize: 20),
            run3Log);
        CommitIfAny(store, bf3.PendingUpdate);

        Assert.Empty(bf3.Messages);
        Assert.Contains("fully covered", run3Log.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1u, store.Get("personal", "INBOX")!.FirstUid);
        Assert.Equal(50u, store.Get("personal", "INBOX")!.LastUid);
    }

    [Fact]
    public async Task Backfill_WithFirstUidAtOrBelowOne_DoesNotSearchAndReportsCovered()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        store.RecordScanned("personal", "INBOX", uidValidity: 100, batchMinUid: 1, batchMaxUid: 20, scannedInBatch: 20);
        var searchCalled = false;
        var fetchCalled = false;
        var log = new StringWriter();

        var result = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 100,
            folderCount: 20,
            (_, _, _) =>
            {
                searchCalled = true;
                return Task.FromResult<IReadOnlyList<uint>>([]);
            },
            (_, _) =>
            {
                fetchCalled = true;
                return Task.FromResult<IReadOnlyList<ScannedMessage>>([]);
            },
            store,
            new ScanOptions(Backfill: true, BackfillSize: 10),
            log);

        Assert.False(searchCalled);
        Assert.False(fetchCalled);
        Assert.Empty(result.Messages);
        Assert.Null(result.PendingUpdate);
        Assert.Contains("fully covered", log.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EmptyFolder_NormalAndBackfill_RecordsResetAndReturnsEmpty()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        var normalLog = new StringWriter();

        var normalResult = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 42,
            folderCount: 0,
            (_, _, _) => throw new InvalidOperationException("Search must not be called for empty folder."),
            (_, _) => throw new InvalidOperationException("Fetch must not be called for empty folder."),
            store,
            new ScanOptions(),
            normalLog);

        Assert.Empty(normalResult.Messages);
        Assert.Equal(0, normalResult.Progress.ScannedApprox);
        Assert.Equal(0, normalResult.Progress.TotalMessages);
        Assert.NotNull(normalResult.PendingUpdate);
        Assert.True(normalResult.PendingUpdate!.IsReset);
        Assert.Contains("Folder is empty", normalLog.ToString());

        CommitIfAny(store, normalResult.PendingUpdate);
        var saved = store.Get("personal", "INBOX")!;
        Assert.Equal(42u, saved.UidValidity);
        Assert.Equal(0u, saved.FirstUid);
        Assert.Equal(0u, saved.LastUid);

        var bfLog = new StringWriter();
        var bfResult = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 42,
            folderCount: 0,
            (_, _, _) => throw new InvalidOperationException("Search must not be called for empty folder."),
            (_, _) => throw new InvalidOperationException("Fetch must not be called for empty folder."),
            store,
            new ScanOptions(Backfill: true),
            bfLog);

        Assert.Empty(bfResult.Messages);
        Assert.Null(bfResult.PendingUpdate);
        Assert.Contains("fully covered", bfLog.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ClientSideFilters_IgnoreHighestUidReturnedForOutOfRangeSearch()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        var uids = Enumerable.Range(5, 46).Select(i => (uint)i).ToList(); // 5..50
        store.RecordScanned("personal", "INBOX", uidValidity: 100, batchMinUid: 5, batchMaxUid: 50, scannedInBatch: 46);

        // RFC 3501 behavior: UID range N:* returns the highest UID even when N > max UID.
        Task<IReadOnlyList<uint>> ImapQuirkSearch(uint minUid, uint maxUid, CancellationToken _)
        {
            var matched = uids.Where(u => u >= minUid && u <= maxUid).ToList();
            if (matched.Count == 0 && uids.Count > 0)
            {
                if (maxUid == uint.MaxValue && minUid > uids.Max())
                    matched.Add(uids.Max());
                else if (maxUid < uids.Min())
                    matched.Add(uids.Min());
            }
            return Task.FromResult<IReadOnlyList<uint>>(matched);
        }

        var fetchCalled = false;
        var normalLog = new StringWriter();
        var normalResult = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 100,
            folderCount: uids.Count,
            ImapQuirkSearch,
            (_, _) =>
            {
                fetchCalled = true;
                return Task.FromResult<IReadOnlyList<ScannedMessage>>([]);
            },
            store,
            new ScanOptions(Limit: 10),
            normalLog);

        Assert.False(fetchCalled);
        Assert.Empty(normalResult.Messages);
        Assert.Null(normalResult.PendingUpdate);
        Assert.Contains("No new messages", normalLog.ToString());

        var bfLog = new StringWriter();
        var bfResult = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 100,
            folderCount: uids.Count,
            ImapQuirkSearch,
            (_, _) =>
            {
                fetchCalled = true;
                return Task.FromResult<IReadOnlyList<ScannedMessage>>([]);
            },
            store,
            new ScanOptions(Backfill: true, BackfillSize: 10),
            bfLog);

        Assert.False(fetchCalled);
        Assert.Empty(bfResult.Messages);
        // Nothing below first_uid: coverage is recorded down to UID 1 without scanning anything.
        Assert.NotNull(bfResult.PendingUpdate);
        Assert.Equal(1u, bfResult.PendingUpdate!.MinUid);
        Assert.Equal(0, bfResult.PendingUpdate.ScannedCount);
        Assert.Contains("fully covered", bfLog.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FetchThrowsOnBatchN_PreservesCompletedBatchesAndStillMarksFolderFailed()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        // Seed prior state for INBOX (UIDs 1..10).
        store.RecordScanned("personal", "INBOX", uidValidity: 100, batchMinUid: 1, batchMaxUid: 10, scannedInBatch: 10);

        var archiveUids = Enumerable.Range(1, 10).Select(i => (uint)i).ToList();
        var inboxUids = Enumerable.Range(1, 460).Select(i => (uint)i).ToList(); // 450 new -> 3 batches (200, 200, 50)
        var sentUids = Enumerable.Range(1, 250).Select(i => (uint)i).ToList(); // 2 batches (200, 50)
        var spamUids = Enumerable.Range(1, 50).Select(i => (uint)i).ToList(); // 1 batch -> fails on batch 1 (0 completed)
        var receiptsUids = Enumerable.Range(1, 5).Select(i => (uint)i).ToList();

        var inboxBatchCount = 0;
        var sentBatchCount = 0;
        var log = new StringWriter();
        var errorLog = new StringWriter();
        var reporter = new RecordingScanReporter();

        var accountResult = await ImapScanner.ScanFoldersAsync(
            "personal",
            ["Archive", "INBOX", "Sent", "Spam", "Receipts"],
            (folderName, ct) => folderName switch
            {
                "Archive" => ImapScanner.ScanFolderAsync(
                    "personal", "Archive", 200, archiveUids.Count,
                    (min, max, _) => FakeSearch(archiveUids, min, max),
                    (batch, _) => FakeFetch("personal", "Archive", batch),
                    store, new ScanOptions(Limit: 50), log, ct, reporter: reporter),
                "INBOX" => ImapScanner.ScanFolderAsync(
                    "personal", "INBOX", 100, inboxUids.Count,
                    (min, max, _) => FakeSearch(inboxUids, min, max),
                    (batch, _) =>
                    {
                        inboxBatchCount++;
                        if (inboxBatchCount == 2)
                            throw new IOException("Simulated IMAP drop on batch 2");
                        return FakeFetch("personal", "INBOX", batch);
                    },
                    store, new ScanOptions(Limit: 50), log, ct, reporter: reporter),
                "Sent" => ImapScanner.ScanFolderAsync(
                    "personal", "Sent", 300, sentUids.Count,
                    (min, max, _) => FakeSearch(sentUids, min, max),
                    (batch, _) =>
                    {
                        sentBatchCount++;
                        if (sentBatchCount == 2)
                            throw new IOException("Simulated IMAP drop on Sent batch 2");
                        return FakeFetch("personal", "Sent", batch);
                    },
                    store, new ScanOptions(Limit: 500), log, ct, reporter: reporter),
                "Spam" => ImapScanner.ScanFolderAsync(
                    "personal", "Spam", 350, spamUids.Count,
                    (min, max, _) => FakeSearch(spamUids, min, max),
                    (_, _) => throw new IOException("Simulated IMAP drop on Spam batch 1"),
                    store, new ScanOptions(Limit: 50), log, ct, reporter: reporter),
                "Receipts" => ImapScanner.ScanFolderAsync(
                    "personal", "Receipts", 400, receiptsUids.Count,
                    (min, max, _) => FakeSearch(receiptsUids, min, max),
                    (batch, _) => FakeFetch("personal", "Receipts", batch),
                    store, new ScanOptions(Limit: 50), log, ct, reporter: reporter),
                _ => throw new InvalidOperationException($"Unexpected folder {folderName}")
            },
            errorLog,
            reporter: reporter);

        // Batch 1 succeeded and batch 2 threw for both mid-fetch failing folders.
        Assert.Equal(2, inboxBatchCount);
        Assert.Equal(2, sentBatchCount);
        Assert.Equal(["INBOX", "Sent", "Spam"], accountResult.FailedFolders);
        Assert.Contains("INBOX", errorLog.ToString());
        Assert.Contains("Sent", errorLog.ToString());
        Assert.Contains("Spam", errorLog.ToString());

        // Finished folders + completed batches from mid-fetch failures are returned (10 + 200 + 200 + 5 = 415).
        Assert.Equal(415, accountResult.Messages.Count);
        Assert.Null(store.Get("personal", "Archive"));
        Assert.Null(store.Get("personal", "Receipts"));

        var reportsDir = Path.Combine(Path.GetTempPath(), $"OttoZampe-fail-{Guid.NewGuid():N}");
        try
        {
            Reporter.WriteReportAndCommit(
                reportsDir,
                new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero),
                accountResult.Messages,
                accountResult.FolderProgress,
                store,
                accountResult.PendingStateUpdates);

            // Finished folders advanced.
            var archiveState = store.Get("personal", "Archive")!;
            Assert.Equal(1u, archiveState.FirstUid);
            Assert.Equal(10u, archiveState.LastUid);
            Assert.Equal(10, archiveState.ScannedCount);

            var receiptsState = store.Get("personal", "Receipts")!;
            Assert.Equal(1u, receiptsState.FirstUid);
            Assert.Equal(5u, receiptsState.LastUid);

            // INBOX kept batch 1 (UIDs 11..210) contiguously above prior last_uid 10.
            var inboxState = store.Get("personal", "INBOX")!;
            Assert.Equal(1u, inboxState.FirstUid);
            Assert.Equal(210u, inboxState.LastUid);
            Assert.Equal(210, inboxState.ScannedCount);

            // Sent kept batch 1 (descending UIDs 250..51) WITHOUT promoting first_uid to 1.
            var sentState = store.Get("personal", "Sent")!;
            Assert.Equal(51u, sentState.FirstUid);
            Assert.Equal(250u, sentState.LastUid);
            Assert.Equal(200, sentState.ScannedCount);

            // Spam failed on batch 1 (0 completed batches) -> no state written.
            Assert.Null(store.Get("personal", "Spam"));
        }
        finally
        {
            if (Directory.Exists(reportsDir))
                Directory.Delete(reportsDir, recursive: true);
        }
    }

    [Fact]
    public async Task FetchThrowsOnBatch2_BackfillDoesNotPromoteTo1_AndNormalRunDoesNotPrune()
    {
        // 1. Backfill reaching start (<= BackfillSize) that fails on batch 2 must keep batch 1 and NOT promote minUid to 1.
        using (var store = new StateStore(":memory:", TextWriter.Null))
        {
            store.RecordScanned("personal", "INBOX", uidValidity: 100, batchMinUid: 301, batchMaxUid: 350, scannedInBatch: 50);
            var olderUids = Enumerable.Range(1, 300).Select(i => (uint)i).ToList(); // 2 batches (200, 100), <= BackfillSize 500
            int batchNo = 0;
            var res = await ImapScanner.ScanFolderAsync(
                "personal", "INBOX", 100, 350,
                (min, max, _) => FakeSearch(olderUids, min, max),
                (batch, _) => ++batchNo == 2 ? throw new IOException("drop on backfill batch 2") : FakeFetch("personal", "INBOX", batch),
                store, new ScanOptions(Backfill: true, BackfillSize: 500), TextWriter.Null);

            Assert.NotNull(res.PendingUpdate);
            Assert.Equal(200, res.Messages.Count);
            Assert.Equal(101u, res.PendingUpdate!.MinUid); // descending 300..101, NOT 1
            Assert.Equal(300u, res.PendingUpdate.MaxUid);
            store.ApplyUpdates([res.PendingUpdate], res.Messages);
            Assert.Equal(101u, store.Get("personal", "INBOX")!.FirstUid);
        }

        // 2. Normal run with deleted UIDs that fails on batch 2 must keep batch 1 and NOT prune deleted UIDs.
        using (var store = await StoreWithTenInboxRowsAsync())
        {
            // UIDs 1..5 deleted on server; live = [6..10] + [11..260] (250 new -> 2 batches).
            var live = Enumerable.Range(6, 255).Select(i => (uint)i).ToList();
            int batchNo = 0;
            var res = await ImapScanner.ScanFolderAsync(
                "personal", "INBOX", 100, live.Count,
                (min, max, _) => FakeSearch(live, min, max),
                (batch, _) => ++batchNo == 2 ? throw new IOException("drop on normal batch 2") : FakeFetch("personal", "INBOX", batch),
                store, new ScanOptions(Limit: 10), TextWriter.Null);

            Assert.NotNull(res.PendingUpdate);
            Assert.Null(res.PendingUpdate!.RemovedUids);
            Assert.Equal(200, res.Messages.Count);
            Assert.Equal(210u, res.PendingUpdate.MaxUid);
            store.ApplyUpdates([res.PendingUpdate], res.Messages);
            // Deleted UIDs 1..5 were NOT pruned on the failed folder.
            Assert.Contains(1u, store.GetStoredUids("personal", "INBOX", 100, 10));
            Assert.Equal(210u, store.Get("personal", "INBOX")!.LastUid);
        }
    }

    [Fact]
    public async Task EnsureConnectedAsync_ReconnectsAndAuthenticatesWhenDropped()
    {
        int connects = 0;
        int auths = 0;
        bool connected = false;
        bool authenticated = false;

        await ImapScanner.EnsureConnectedAsync(
            () => connected, () => authenticated,
            _ => { connects++; connected = true; return Task.CompletedTask; },
            _ => { auths++; authenticated = true; return Task.CompletedTask; },
            CancellationToken.None);
        Assert.Equal(1, connects);
        Assert.Equal(1, auths);

        // Already connected and authenticated -> no-op.
        await ImapScanner.EnsureConnectedAsync(
            () => connected, () => authenticated,
            _ => { connects++; return Task.CompletedTask; },
            _ => { auths++; return Task.CompletedTask; },
            CancellationToken.None);
        Assert.Equal(1, connects);
        Assert.Equal(1, auths);

        // Connected but unauthenticated -> authenticates without reconnecting.
        authenticated = false;
        await ImapScanner.EnsureConnectedAsync(
            () => connected, () => authenticated,
            _ => { connects++; return Task.CompletedTask; },
            _ => { auths++; authenticated = true; return Task.CompletedTask; },
            CancellationToken.None);
        Assert.Equal(1, connects);
        Assert.Equal(2, auths);
    }

    [Fact]
    public async Task WriteReportThrows_StateIsNotWritten()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        var uids = Enumerable.Range(1, 5).Select(i => (uint)i).ToList();

        var folderResult = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 100,
            folderCount: uids.Count,
            (min, max, _) => FakeSearch(uids, min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch),
            store,
            new ScanOptions(Limit: 10),
            TextWriter.Null);

        Assert.NotNull(folderResult.PendingUpdate);

        // Point reportsDir at an existing regular file so Directory.CreateDirectory throws IOException.
        var blockingFile = Path.Combine(Path.GetTempPath(), $"OttoZampe-block-{Guid.NewGuid():N}.tmp");
        File.WriteAllText(blockingFile, "not a directory");
        try
        {
            Assert.Throws<IOException>(() =>
                Reporter.WriteReportAndCommit(
                    blockingFile,
                    new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero),
                    folderResult.Messages,
                    [folderResult.Progress],
                    store,
                    [folderResult.PendingUpdate!]));

            Assert.Null(store.Get("personal", "INBOX"));
        }
        finally
        {
            if (File.Exists(blockingFile))
                File.Delete(blockingFile);
        }
    }

    [Fact]
    public async Task UidValidityChange_ResetsBothMarkers_IsolatedPerAccountAndFolder()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        store.RecordScanned("personal", "INBOX", uidValidity: 100, batchMinUid: 41, batchMaxUid: 500, scannedInBatch: 460);
        store.RecordScanned("personal", "Archive", uidValidity: 200, batchMinUid: 10, batchMaxUid: 300, scannedInBatch: 291);

        var newUids = Enumerable.Range(1, 20).Select(i => (uint)i).ToList();

        // Backfill sees UIDVALIDITY change -> resets markers and performs first scan under new UIDVALIDITY.
        var bfLog = new StringWriter();
        var bfResult = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 101,
            folderCount: newUids.Count,
            (min, max, _) => FakeSearch(newUids, min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch),
            store,
            new ScanOptions(Limit: 5, Backfill: true, BackfillSize: 10),
            bfLog);
        CommitIfAny(store, bfResult.PendingUpdate);

        Assert.Equal(10, bfResult.Messages.Count);
        Assert.Contains("UIDVALIDITY changed", bfLog.ToString());
        var resetState = store.Get("personal", "INBOX")!;
        Assert.Equal(101u, resetState.UidValidity);
        Assert.Equal(11u, resetState.FirstUid);
        Assert.Equal(20u, resetState.LastUid);

        // Subsequent backfill covers remaining older messages (1..10).
        var bf2Log = new StringWriter();
        var bf2Result = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 101,
            folderCount: newUids.Count,
            (min, max, _) => FakeSearch(newUids, min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch),
            store,
            new ScanOptions(Limit: 5, Backfill: true, BackfillSize: 10),
            bf2Log);
        CommitIfAny(store, bf2Result.PendingUpdate);

        Assert.Equal(10, bf2Result.Messages.Count);
        var inboxAfter = store.Get("personal", "INBOX")!;
        Assert.Equal(101u, inboxAfter.UidValidity);
        Assert.Equal(1u, inboxAfter.FirstUid);
        Assert.Equal(20u, inboxAfter.LastUid);

        // Other folder remains untouched.
        var archive = store.Get("personal", "Archive")!;
        Assert.Equal(200u, archive.UidValidity);
        Assert.Equal(10u, archive.FirstUid);
        Assert.Equal(300u, archive.LastUid);
    }

    [Fact]
    public void StateStore_MigratesLegacySchema_ByDroppingAndPrintingResetLine()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"OttoZampe-legacy-{Guid.NewGuid():N}.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE folder_state (
                        account TEXT NOT NULL,
                        folder TEXT NOT NULL,
                        uid_validity INTEGER NOT NULL,
                        last_uid INTEGER NOT NULL,
                        PRIMARY KEY (account, folder)
                    );
                    INSERT INTO folder_state (account, folder, uid_validity, last_uid)
                    VALUES ('personal', 'INBOX', 100, 500);
                    """;
                cmd.ExecuteNonQuery();
            }

            var log = new StringWriter();
            using (var store = new StateStore(dbPath, log))
            {
                Assert.Contains("reset", log.ToString(), StringComparison.OrdinalIgnoreCase);
                Assert.Null(store.Get("personal", "INBOX"));

                store.RecordScanned("personal", "INBOX", 100, 10, 20, 11);
                var saved = store.Get("personal", "INBOX")!;
                Assert.Equal(10u, saved.FirstUid);
                Assert.Equal(20u, saved.LastUid);
                Assert.Equal(11, saved.ScannedCount);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
                File.Delete(dbPath);
        }
    }

    [Fact]
    public void StateStore_NormalizesInboxFolderKeyCaseInsensitively()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        store.RecordScanned("personal", "inbox", 100, 10, 20, 11);
        store.RecordScanned("personal", "Inbox", 100, 21, 30, 10);

        var state = store.Get("personal", "INBOX");
        Assert.NotNull(state);
        Assert.Equal(10u, state.FirstUid);
        Assert.Equal(30u, state.LastUid);
        Assert.Equal(21, state.ScannedCount);

        var lower = store.Get("personal", "InBoX");
        Assert.Equal(state, lower);
    }

    [Fact]
    public void Reporter_GroupsBySender_SortsByCountDescending_AndIncludesFolderProgress()
    {
        var t0 = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        var messages = new[]
        {
            new ScannedMessage("a", "INBOX", 1, "News@Example.com", "Issue 1", t0, null, "<news.example.com>"),
            new ScannedMessage("a", "INBOX", 2, "news@example.com", "Issue 2", t0.AddMinutes(1), "<mailto:unsub@example.com>", "<news.example.com>"),
            new ScannedMessage("a", "INBOX", 3, "news@example.com", "Issue 3", t0.AddMinutes(2), null, null),
            new ScannedMessage("a", "INBOX", 4, "news@example.com", "Issue 4", t0.AddMinutes(3), null, null),
            new ScannedMessage("a", "INBOX", 5, "friend@example.com", "Lunch?", t0.AddMinutes(4), null, null),
            new ScannedMessage("a", "INBOX", 6, "alerts@bank.example", "Statement", t0.AddMinutes(5), null, null),
            new ScannedMessage("a", "INBOX", 7, "alerts@bank.example", "Login", t0.AddMinutes(6), null, null),
        };

        var groups = Reporter.GroupBySender(messages, maxSampleSubjects: 3);

        Assert.Equal(3, groups.Count);

        Assert.Equal("news@example.com", groups[0].Sender);
        Assert.Equal(4, groups[0].Count);
        Assert.True(groups[0].HasListUnsubscribe);
        Assert.Equal(new[] { "Issue 4", "Issue 3", "Issue 2" }, groups[0].SampleSubjects);
        Assert.Equal(new[] { "<news.example.com>" }, groups[0].ListIds);

        Assert.Equal("alerts@bank.example", groups[1].Sender);
        Assert.Equal(2, groups[1].Count);
        Assert.False(groups[1].HasListUnsubscribe);

        Assert.Equal("friend@example.com", groups[2].Sender);
        Assert.Equal(1, groups[2].Count);
        Assert.False(groups[2].HasListUnsubscribe);

        var progress = new[] { new FolderProgress("personal", "INBOX", 40000, 120000) };
        var md = Reporter.RenderMarkdown(groups, t0, messages.Length, progress);
        Assert.Contains("scanned 40000 of 120000 (INBOX)", md);
        Assert.Contains("approx.", md);
        Assert.Contains("| news@example.com | 4 | yes | &lt;news.example.com&gt; |", md);
        Assert.Contains("| alerts@bank.example | 2 | no |", md);
        Assert.Contains("| friend@example.com | 1 | no |", md);
    }

    [Fact]
    public void Reporter_EscapeCell_NeutralizesHostileInputs()
    {
        Assert.Equal(@"x\\\|y", Reporter.EscapeCell(@"x\|y"));
        Assert.Equal("&lt;img src=https://t/x&gt;", Reporter.EscapeCell("<img src=https://t/x>"));
        Assert.Equal(@"\!\[\]\(https://t\)", Reporter.EscapeCell("![](https://t)"));
        Assert.Equal(@"\[a\]\(https://p\)", Reporter.EscapeCell("[a](https://p)"));
        Assert.Equal("a b c d", Reporter.EscapeCell("a\nb\rc\td"));
        Assert.Equal("abcdef", Reporter.EscapeCell("abc\u202Edef"));
        Assert.Equal("clean", Reporter.EscapeCell("\u202A\u202B\u202C\u202D\u202E\u2066\u2067\u2068\u2069\u200E\u200F\0\u0007clean\u001B"));
        Assert.Equal(@"a &amp; \*b\* \_c\_ \`d\`", Reporter.EscapeCell("a & *b* _c_ `d`"));

        // Verify escaping is applied across sender, List-Id, subject, and Folder Progress lines.
        var t0 = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        var msg = new ScannedMessage(
            "a", "INBOX", 1,
            "bad|sender@example.com",
            "![](https://t)\n<img src=https://t/x>",
            t0,
            null,
            "<list|id>");
        var progress = new[] { new FolderProgress("acct[1]\n\u202E", "fold|er<x>", 1, 10) };
        var md = Reporter.RenderMarkdown(Reporter.GroupBySender([msg]), t0, 1, progress);
        Assert.Contains(@"| bad\|sender@example.com | 1 | no | &lt;list\|id&gt; | \!\[\]\(https://t\) &lt;img src=https://t/x&gt; |", md);
        Assert.Contains(@"- [acct\[1\]] scanned 1 of 10 (fold\|er&lt;x&gt;) (approx.)", md);
    }

    [Fact]
    public void Reporter_WriteReport_FilenameCollision_ProducesDistinctFiles()
    {
        var reportsDir = Path.Combine(Path.GetTempPath(), $"OttoZampe-reports-{Guid.NewGuid():N}");
        var ts = new DateTimeOffset(2026, 11, 27, 10, 15, 30, TimeSpan.Zero);
        try
        {
            var m1 = new[] { new ScannedMessage("a", "INBOX", 1, "one@example.com", "First", ts, null, null) };
            var m2 = new[] { new ScannedMessage("a", "INBOX", 2, "two@example.com", "Second", ts, null, null) };
            var m3 = new[] { new ScannedMessage("a", "INBOX", 3, "three@example.com", "Third", ts, null, null) };

            var p1 = Reporter.WriteReport(reportsDir, ts, m1);
            var p2 = Reporter.WriteReport(reportsDir, ts, m2);
            var p3 = Reporter.WriteReport(reportsDir, ts, m3);

            Assert.Equal("2026-11-27-101530.md", Path.GetFileName(p1));
            Assert.Equal("2026-11-27-101530-2.md", Path.GetFileName(p2));
            Assert.Equal("2026-11-27-101530-3.md", Path.GetFileName(p3));

            Assert.Contains("First", File.ReadAllText(p1));
            Assert.Contains("Second", File.ReadAllText(p2));
            Assert.Contains("Third", File.ReadAllText(p3));
        }
        finally
        {
            if (Directory.Exists(reportsDir))
                Directory.Delete(reportsDir, recursive: true);
        }
    }

    [Fact]
    public void ConfigLoader_ResolvesProviderPresetsAndCustomAndEnvVar()
    {
        Assert.Equal(new ServerEndpoint("imap.gmail.com", 993, true),
            ConfigLoader.ResolveEndpoint(new AccountConfig { Name = "g", Provider = "gmail", Username = "u" }));
        Assert.Equal(new ServerEndpoint("outlook.office365.com", 993, true),
            ConfigLoader.ResolveEndpoint(new AccountConfig { Name = "o", Provider = "outlook", Username = "u" }));
        Assert.Equal(new ServerEndpoint("imap.mail.me.com", 993, true),
            ConfigLoader.ResolveEndpoint(new AccountConfig { Name = "i", Provider = "icloud", Username = "u" }));
        Assert.Equal(new ServerEndpoint("imap.mail.yahoo.com", 993, true),
            ConfigLoader.ResolveEndpoint(new AccountConfig { Name = "y", Provider = "yahoo", Username = "u" }));
        Assert.Equal(new ServerEndpoint("mail.example.org", 1993, true),
            ConfigLoader.ResolveEndpoint(new AccountConfig { Name = "c", Provider = "custom", Username = "u", Host = "mail.example.org", Port = 1993 }));

        Assert.Equal("OTTOZAMPE_PASS_PERSONAL", ConfigLoader.PasswordEnvVarName("personal"));
        Assert.Equal(SecureSocketOptions.SslOnConnect, ImapScanner.ResolveSocketOptions(true));
        Assert.Equal(SecureSocketOptions.StartTls, ImapScanner.ResolveSocketOptions(false));
    }

    [Fact]
    public void ConfigLoader_Load_HandlesRootsDefaultsDuplicatesAndCustomValidation()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"OttoZampe-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // Array root with omitted folders -> defaults to INBOX.
            var arrayPath = Path.Combine(dir, "array.json");
            File.WriteAllText(arrayPath, """
                [
                  { "name": "personal", "provider": "gmail", "username": "u@example.com" },
                  { "name": "custom1", "provider": "custom", "username": "u@ex.com", "host": "imap.ex.com", "port": 143, "useSsl": false, "folders": [] }
                ]
                """);
            var arrayAccounts = ConfigLoader.Load(arrayPath);
            Assert.Equal(2, arrayAccounts.Count);
            Assert.Equal(["INBOX"], arrayAccounts[0].Folders!);
            Assert.Equal(["INBOX"], arrayAccounts[1].Folders!);
            Assert.Equal(new ServerEndpoint("imap.ex.com", 143, false), ConfigLoader.ResolveEndpoint(arrayAccounts[1]));

            // Object root.
            var objectPath = Path.Combine(dir, "object.json");
            File.WriteAllText(objectPath, """
                {
                  "accounts": [
                    { "name": "work", "provider": "outlook", "username": "w@ex.com", "folders": ["INBOX", "Archive"] }
                  ]
                }
                """);
            var objectAccounts = ConfigLoader.Load(objectPath);
            Assert.Single(objectAccounts);
            Assert.Equal(["INBOX", "Archive"], objectAccounts[0].Folders!);

            // Duplicate names rejected case-insensitively.
            var dupPath = Path.Combine(dir, "dup.json");
            File.WriteAllText(dupPath, """
                {
                  "accounts": [
                    { "name": "personal", "provider": "gmail", "username": "a@example.com" },
                    { "name": " PERSONAL ", "provider": "gmail", "username": "b@example.com" }
                  ]
                }
                """);
            var dupEx = Assert.Throws<InvalidOperationException>(() => ConfigLoader.Load(dupPath));
            Assert.Contains("Duplicate", dupEx.Message, StringComparison.OrdinalIgnoreCase);

            // Custom provider requires host.
            var noHostPath = Path.Combine(dir, "nohost.json");
            File.WriteAllText(noHostPath, """
                [{ "name": "c", "provider": "custom", "username": "u@ex.com", "port": 993 }]
                """);
            Assert.Throws<InvalidOperationException>(() => ConfigLoader.Load(noHostPath));

            // Custom provider requires valid port.
            var noPortPath = Path.Combine(dir, "noport.json");
            File.WriteAllText(noPortPath, """
                [{ "name": "c", "provider": "custom", "username": "u@ex.com", "host": "imap.ex.com" }]
                """);
            Assert.Throws<InvalidOperationException>(() => ConfigLoader.Load(noPortPath));

            var badPortPath = Path.Combine(dir, "badport.json");
            File.WriteAllText(badPortPath, """
                [{ "name": "c", "provider": "custom", "username": "u@ex.com", "host": "imap.ex.com", "port": 70000 }]
                """);
            Assert.Throws<InvalidOperationException>(() => ConfigLoader.Load(badPortPath));

            // Output paths live next to the config file, not CWD.
            var (statePath, reportsDir) = ConfigLoader.ResolveOutputPaths(objectPath);
            Assert.Equal(Path.Combine(dir, "state.db"), statePath);
            Assert.Equal(Path.Combine(dir, "reports"), reportsDir);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class FakeCredentialStore(bool isAvailable = true) : ICredentialStore
    {
        private readonly Dictionary<string, StoredCredential> _entries = new(StringComparer.Ordinal);

        public bool IsAvailable { get; } = isAvailable;

        public StoredCredential? Get(string accountName) =>
            _entries.TryGetValue(accountName, out var value) ? value : null;

        public void Set(string accountName, string password, string? binding = null) =>
            _entries[accountName] = new StoredCredential(password, binding);

        public bool Delete(string accountName) =>
            _entries.Remove(accountName);
    }

    [Fact]
    public void PasswordResolver_StoreWinsOverEnvVar()
    {
        var store = new FakeCredentialStore();
        const string binding = "imap.gmail.com|993|main@example.com";
        store.Set("main", "from-store", binding);
        var env = new Dictionary<string, string> { ["OTTOZAMPE_PASS_MAIN"] = "from-env" };
        var resolver = new PasswordResolver(store, name => env.GetValueOrDefault(name));

        var result = resolver.Resolve("main", expectedBinding: binding);

        Assert.NotNull(result.Resolved);
        Assert.Null(result.ErrorMessage);
        Assert.Equal("from-store", result.Resolved.Password);
        Assert.Equal(PasswordSource.CredentialManager, result.Resolved.Source);
        Assert.Equal("credential manager", result.Resolved.SourceLabel);
    }

    [Fact]
    public void PasswordResolver_FallsBackToEnvVar_WhenStoreEmptyOrUnavailable()
    {
        var env = new Dictionary<string, string> { ["OTTOZAMPE_PASS_MAIN"] = "from-env" };
        const string binding = "imap.gmail.com|993|main@example.com";

        // Store available, no entry for account -> falls back to env var.
        var emptyStore = new FakeCredentialStore(isAvailable: true);
        var resolver1 = new PasswordResolver(emptyStore, name => env.GetValueOrDefault(name));
        var r1 = resolver1.Resolve("main", expectedBinding: binding);
        Assert.NotNull(r1.Resolved);
        Assert.Equal("from-env", r1.Resolved.Password);
        Assert.Equal(PasswordSource.EnvironmentVariable, r1.Resolved.Source);
        Assert.Equal("env var", r1.Resolved.SourceLabel);

        // Store unavailable (non-Windows) -> ignores store, falls back to env var.
        var unavailableStore = new FakeCredentialStore(isAvailable: false);
        unavailableStore.Set("main", "ignored", binding);
        var resolver2 = new PasswordResolver(unavailableStore, name => env.GetValueOrDefault(name));
        var r2 = resolver2.Resolve("main", expectedBinding: binding);
        Assert.NotNull(r2.Resolved);
        Assert.Equal("from-env", r2.Resolved.Password);
        Assert.Equal(PasswordSource.EnvironmentVariable, r2.Resolved.Source);
        Assert.False(resolver2.HasStoredPassword("main"));
    }

    [Fact]
    public void PasswordResolver_NeitherPresent_ReturnsClearErrorNamingBothWays()
    {
        var store = new FakeCredentialStore();
        var resolver = new PasswordResolver(store, _ => null);

        var result = resolver.Resolve("Main", expectedBinding: "imap.gmail.com|993|main@example.com");

        Assert.Null(result.Resolved);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("--set-password main", result.ErrorMessage);
        Assert.Contains("OTTOZAMPE_PASS_MAIN", result.ErrorMessage);
    }

    [Fact]
    public void PasswordResolver_NormalizesAccountName_ForTargetStoreEnvAndDelete()
    {
        Assert.Equal("otto-zampe:main", PasswordResolver.TargetName("  Main  "));

        var store = new FakeCredentialStore();
        var env = new Dictionary<string, string>();
        var resolver = new PasswordResolver(store, name => env.GetValueOrDefault(name));
        const string binding = "imap.gmail.com|993|main@example.com";

        resolver.StorePassword("  Main ", "secret123", binding: " IMAP.GMAIL.COM|993|MAIN@example.com ");

        Assert.True(resolver.HasStoredPassword("MAIN"));
        var resolved = resolver.Resolve("MaiN", expectedBinding: binding);
        Assert.NotNull(resolved.Resolved);
        Assert.Equal("secret123", resolved.Resolved.Password);

        Assert.True(resolver.DeletePassword("  MAIN  "));
        Assert.False(resolver.DeletePassword("main"));
        Assert.False(resolver.HasStoredPassword("main"));

        env["OTTOZAMPE_PASS_MAIN"] = "env-secret";
        var fromEnv = resolver.Resolve("  MaiN ", expectedBinding: binding);
        Assert.NotNull(fromEnv.Resolved);
        Assert.Equal("env-secret", fromEnv.Resolved.Password);
        Assert.Equal(PasswordSource.EnvironmentVariable, fromEnv.Resolved.Source);
    }

    [Fact]
    public void PasswordResolver_StripsSpacesOnlyForGmail_OnStoreAndEnvVar_AndRejectsEmpty()
    {
        Assert.Equal("abcdefghijklmnop", PasswordResolver.StripSpaces("abcd efgh ijkl mnop"));

        var store = new FakeCredentialStore();
        var env = new Dictionary<string, string>
        {
            ["OTTOZAMPE_PASS_GMAILENV"] = "abcd efgh ijkl mnop",
            ["OTTOZAMPE_PASS_CUSTOMENV"] = "my pass phrase"
        };
        var resolver = new PasswordResolver(store, name => env.GetValueOrDefault(name));
        const string gmailBinding = "imap.gmail.com|993|main@example.com";
        const string customBinding = "imap.example.com|993|work@example.com";

        // Gmail strips spaces on store and env var.
        resolver.StorePassword("main", "abcd efgh ijkl mnop", provider: "gmail", binding: gmailBinding);
        Assert.Equal("abcdefghijklmnop", resolver.Resolve("main", provider: "gmail", expectedBinding: gmailBinding).Resolved!.Password);
        Assert.Equal("abcdefghijklmnop", resolver.Resolve("gmailenv", provider: "gmail", expectedBinding: gmailBinding).Resolved!.Password);

        // Non-Gmail providers preserve spaces on store and env var.
        resolver.StorePassword("work", "my pass phrase", provider: "custom", binding: customBinding);
        Assert.Equal("my pass phrase", resolver.Resolve("work", provider: "custom", expectedBinding: customBinding).Resolved!.Password);
        Assert.Equal("my pass phrase", resolver.Resolve("customenv", provider: "outlook", expectedBinding: customBinding).Resolved!.Password);

        Assert.Throws<ArgumentException>(() => resolver.StorePassword("main", "   ", provider: "gmail", binding: gmailBinding));
        Assert.Throws<ArgumentException>(() => resolver.StorePassword("work", "   ", provider: "custom", binding: customBinding));
        Assert.Throws<ArgumentException>(() => PasswordResolver.NormalizeAccountName("   "));
    }

    [Fact]
    public void PasswordResolver_ReadPasswordHidden_SupportsBackspaceNoEchoAndControlFiltering()
    {
        var keys = new Queue<ConsoleKeyInfo>(
        [
            new ConsoleKeyInfo('a', ConsoleKey.A, false, false, false),
            new ConsoleKeyInfo('x', ConsoleKey.X, false, false, false),
            new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false),
            new ConsoleKeyInfo('b', ConsoleKey.B, false, false, false),
            new ConsoleKeyInfo(' ', ConsoleKey.Spacebar, false, false, false),
            new ConsoleKeyInfo('\0', ConsoleKey.LeftArrow, false, false, false),
            new ConsoleKeyInfo('c', ConsoleKey.C, false, false, false),
            new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false),
        ]);
        var output = new StringWriter();

        var entered = PasswordResolver.ReadPasswordHidden(() => keys.Dequeue(), output);

        Assert.Equal("ab c", entered);
        Assert.Equal("abc", PasswordResolver.StripSpaces(entered));
        Assert.Equal(Environment.NewLine, output.ToString());
    }

    [Fact]
    public void ConsoleUi_BuildTopSenderRows_SortsCapsTopNTruncatesAndSanitizes()
    {
        var groups = Enumerable.Range(1, 20)
            .Select(i => new SenderGroup(
                Sender: $"user{i:00}@example.com",
                Count: i == 7 ? 50 : i,
                HasListUnsubscribe: i % 2 == 0,
                SampleSubjects: i == 7
                    ? [new string('A', 80)]
                    : i == 20
                        ? []
                        : [$"Subj\n\t\u202E {i} [red]x[/] ["],
                ListIds: []))
            .ToList();

        // Include a tie on count=50 to verify secondary sort by Sender ascending.
        groups.Add(new SenderGroup("aaa@example.com", 50, true, ["Tie subject"], []));

        var rows = ConsoleUi.BuildTopSenderRows(groups, topN: 15, maxSubjectLength: 30);

        Assert.Equal(15, rows.Count);
        Assert.Equal("aaa@example.com", rows[0].Sender);
        Assert.Equal(50, rows[0].Count);
        Assert.Equal("user07@example.com", rows[1].Sender);
        Assert.Equal(50, rows[1].Count);
        Assert.Equal(30, rows[1].SampleSubject.Length);
        Assert.EndsWith("...", rows[1].SampleSubject);

        Assert.Equal("user20@example.com", rows[2].Sender);
        Assert.Equal("(no subject)", rows[2].SampleSubject);

        Assert.Equal("user19@example.com", rows[3].Sender);
        Assert.Equal("Subj   19 [red]x[/] [", rows[3].SampleSubject);
    }

    [Fact]
    public void ConsoleUi_EscapeMarkup_NeutralizesMarkupAndControlChars()
    {
        Assert.Equal("[[red]]x[[/]]", ConsoleUi.EscapeMarkup("[red]x[/]"));
        Assert.Equal("[[", ConsoleUi.EscapeMarkup("["));
        Assert.Equal("]]", ConsoleUi.EscapeMarkup("]"));
        Assert.Equal("hello world", ConsoleUi.EscapeMarkup("hello\n\r\u001B\u202Eworld".Replace("\n\r", "\n")));
        Assert.Equal("a b", ConsoleUi.EscapeMarkup("\u001B\u0007a\tb\u202E"));
    }

    [Theory]
    [InlineData(true, false, null, null, true, true)]
    [InlineData(false, true, null, null, true, true)]
    [InlineData(false, false, "1", null, true, true)]
    [InlineData(false, false, "true", null, true, true)]
    [InlineData(false, false, null, "dumb", true, true)]
    [InlineData(false, false, null, "DUMB", true, true)]
    [InlineData(false, false, null, null, false, true)]
    [InlineData(false, false, null, null, true, false)]
    [InlineData(false, false, "", "xterm-256color", true, false)]
    public void ConsoleUi_ShouldUsePlainOutput_DecidesCorrectly(
        bool plainFlag,
        bool redirected,
        string? noColor,
        string? term,
        bool interactive,
        bool expectedPlain)
    {
        Assert.Equal(expectedPlain, ConsoleUi.ShouldUsePlainOutput(plainFlag, redirected, noColor, term, interactive));
    }

    [Fact]
    public void ConsoleUi_RenderSummaryAndErrors_ToStringWriterConsole_EscapesHostileMarkup()
    {
        static IAnsiConsole CreateBufferedConsole(StringWriter writer, bool unicode)
        {
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(writer)
            });
            console.Profile.Width = 120;
            console.Profile.Capabilities.Unicode = unicode;
            return console;
        }

        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        var ui = new ConsoleUi(
            CreateBufferedConsole(outWriter, unicode: false),
            CreateBufferedConsole(errWriter, unicode: false),
            plain: false,
            verbose: false);

        var accounts = new List<AccountConfig>
        {
            new() { Name = "acc[1]", Provider = "gmail", Username = "u@example.com" }
        };
        var groups = new List<SenderGroup>
        {
            new("[red]evil[/]@example.com", 42, true, ["Alert [ urgent [bold]now[/]"], []),
            new("plain@example.com", 3, false, ["Hello"], [])
        };
        var progress = new List<FolderProgress>
        {
            new("acc[1]", "INBOX", 40000, 120000)
        };

        ui.WriteHeader(accounts, backfill: true);
        ui.WriteSummary(groups, totalMessages: 45, backfill: true, progress);
        ui.WritePasswordList([("acc[1]", true), ("other", false)]);
        ui.WriteFooter(@"C:\reports\2026-11-27.md", TimeSpan.FromSeconds(12.34));

        var renderedOut = outWriter.ToString();
        Assert.Contains("otto-zampe", renderedOut);
        Assert.Contains("acc[1]", renderedOut);
        Assert.Contains("[red]evil[/]@example.com", renderedOut);
        Assert.Contains("Alert [ urgent [bold]now[/]", renderedOut);
        Assert.Contains("42", renderedOut);
        Assert.Contains("yes", renderedOut);
        Assert.Contains("no", renderedOut);
        Assert.Contains("scanned 40000 of 120000", renderedOut);
        Assert.Contains(@"C:\reports\2026-11-27.md", renderedOut);
        Assert.Contains("done in 12.3s", renderedOut);
        // ASCII fallback when Unicode=false should not emit box-drawing characters.
        Assert.DoesNotContain("╭", renderedOut);
        Assert.DoesNotContain("─", renderedOut);

        // Non-verbose hides stack trace; verbose includes it.
        Exception thrown;
        try
        {
            throw new InvalidOperationException("bad [red]header[/] [");
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        ui.WriteErrors([new ScanError("acc[1]/INBOX", thrown.Message, thrown)]);
        var nonVerboseErr = errWriter.ToString();
        Assert.Contains("acc[1]/INBOX", nonVerboseErr);
        Assert.Contains("bad [red]header[/] [", nonVerboseErr);
        Assert.DoesNotContain(nameof(ConsoleUi_RenderSummaryAndErrors_ToStringWriterConsole_EscapesHostileMarkup), nonVerboseErr);

        var verboseErrWriter = new StringWriter();
        var verboseUi = new ConsoleUi(
            CreateBufferedConsole(new StringWriter(), unicode: false),
            CreateBufferedConsole(verboseErrWriter, unicode: false),
            plain: false,
            verbose: true);
        verboseUi.WriteErrors([new ScanError("acc[1]/INBOX", thrown.Message, thrown)]);
        var verboseErr = verboseErrWriter.ToString();
        Assert.Contains("bad [red]header[/] [", verboseErr);
        Assert.Contains(nameof(ConsoleUi_RenderSummaryAndErrors_ToStringWriterConsole_EscapesHostileMarkup), verboseErr);
    }

    private sealed class RecordingScanReporter : IScanReporter
    {
        public List<(string Account, string? Folder, string Message)> Statuses { get; } = [];
        public List<(string Account, string Folder, int Done, int Total)> Progress { get; } = [];
        public List<(string Account, string Folder, string? Note)> Finished { get; } = [];
        public List<(string Account, string Folder, Exception Exception)> Failed { get; } = [];

        public void ReportStatus(string account, string? folder, string message) =>
            Statuses.Add((account, folder, message));

        public void ReportProgress(string account, string folder, int done, int total) =>
            Progress.Add((account, folder, done, total));

        public void ReportFolderFinished(string account, string folder, string? note = null) =>
            Finished.Add((account, folder, note));

        public void ReportFolderFailed(string account, string folder, Exception exception) =>
            Failed.Add((account, folder, exception));
    }

    [Fact]
    public async Task ImapScanner_WiresProgressAndFailureCallbacks()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        var uids = Enumerable.Range(1, 450).Select(i => (uint)i).ToList();
        var reporter = new RecordingScanReporter();

        await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 100,
            folderCount: uids.Count,
            (min, max, _) => FakeSearch(uids, min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch),
            store,
            new ScanOptions(Limit: 500),
            TextWriter.Null,
            CancellationToken.None,
            reporter);

        Assert.Equal(
            [
                ("personal", "INBOX", 0, 450),
                ("personal", "INBOX", 200, 450),
                ("personal", "INBOX", 400, 450),
                ("personal", "INBOX", 450, 450)
            ],
            reporter.Progress);
        Assert.Single(reporter.Finished);
        Assert.Equal(("personal", "INBOX", null), reporter.Finished[0]);

        var accountResult = await ImapScanner.ScanFoldersAsync(
            "personal",
            ["Broken"],
            (_, _) => throw new IOException("connection reset"),
            TextWriter.Null,
            CancellationToken.None,
            reporter);

        Assert.Equal(["Broken"], accountResult.FailedFolders);
        Assert.Single(reporter.Failed);
        Assert.Equal("personal", reporter.Failed[0].Account);
        Assert.Equal("Broken", reporter.Failed[0].Folder);
        Assert.IsType<IOException>(reporter.Failed[0].Exception);
    }

    [Fact]
    public async Task ConsoleUi_PlainMode_RendersProgressAndSummaryWithoutLiveWidgets()
    {
        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        var dummy = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(outWriter)
        });
        var ui = new ConsoleUi(dummy, dummy, plain: true, verbose: false, plainOut: outWriter, plainErr: errWriter);

        var accounts = new List<AccountConfig>
        {
            new() { Name = "personal", Provider = "gmail", Username = "u@example.com", Folders = ["INBOX"] }
        };
        ui.WriteHeader(accounts, backfill: false);

        await ui.RunWithProgressAsync(accounts, reporter =>
        {
            reporter.ReportStatus("personal", null, "connecting");
            reporter.ReportProgress("personal", "INBOX", 0, 450);
            reporter.ReportProgress("personal", "INBOX", 200, 450);
            reporter.ReportProgress("personal", "INBOX", 450, 450);
            reporter.ReportFolderFinished("personal", "INBOX", "done");
            return Task.CompletedTask;
        });

        ui.WriteSummary(
            [new SenderGroup("news@example.com", 5, true, ["Weekly"], [])],
            totalMessages: 5,
            backfill: false,
            [new FolderProgress("personal", "INBOX", 40000, 120000)]);
        ui.WriteFooter("report.md", TimeSpan.FromSeconds(2.5));

        var text = outWriter.ToString();
        Assert.Contains("otto-zampe (scan) | accounts: personal", text);
        Assert.Contains("[personal/INBOX] Progress: 200/450", text);
        Assert.Contains("[personal/INBOX] Progress: 450/450", text);
        Assert.Contains("news@example.com", text);
        Assert.Contains("[personal/INBOX] scanned 40000 of 120000", text);
        Assert.Contains("Report: report.md", text);
        Assert.Contains("done in 2.5s", text);
    }

    [Fact]
    public async Task ConsoleUi_RichProgress_RunsTasksAndHandlesZeroAndFailedFolders()
    {
        var outWriter = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.Yes,
            Out = new AnsiConsoleOutput(outWriter)
        });
        console.Profile.Width = 120;
        console.Profile.Capabilities.Unicode = false;

        var ui = new ConsoleUi(console, console, plain: false, verbose: false);
        var accounts = new List<AccountConfig>
        {
            new() { Name = "acc[1]", Provider = "gmail", Username = "u@example.com", Folders = ["INBOX", "Empty", "Broken"] }
        };

        var captured = new List<(string Account, string Folder, Exception Ex)>();
        await ui.RunWithProgressAsync(accounts, reporter =>
        {
            var forwarding = new ForwardingScanReporter(reporter, (a, f, ex) => captured.Add((a, f, ex)));
            forwarding.ReportStatus("acc[1]", null, "connecting");
            forwarding.ReportProgress("acc[1]", "INBOX", 0, 100);
            forwarding.ReportProgress("acc[1]", "INBOX", 100, 100);
            forwarding.ReportFolderFinished("acc[1]", "INBOX");
            forwarding.ReportFolderFinished("acc[1]", "Empty", "empty");
            forwarding.ReportFolderFailed("acc[1]", "Broken", new IOException("drop"));
            return Task.CompletedTask;
        });

        Assert.Single(captured);
        Assert.Equal("Broken", captured[0].Folder);
        var rendered = outWriter.ToString();
        Assert.Contains("acc[1]/INBOX", rendered);
        Assert.Contains("100/100", rendered);
        Assert.Contains("0/0", rendered);
        Assert.Contains("failed", rendered);
    }

    [Fact]
    public void CliOptions_ParallelParsing_HandlesDefaultCapOneExplicitAndInvalid()
    {
        // Default: null -> resolves to account count capped at 6, minimum 1.
        var defaultCli = CliOptions.Parse([]);
        Assert.Null(defaultCli.Error);
        Assert.Null(defaultCli.Parallel);
        Assert.Equal(1, CliOptions.ResolveParallelism(defaultCli.Parallel, accountCount: 0));
        Assert.Equal(1, CliOptions.ResolveParallelism(defaultCli.Parallel, accountCount: 1));
        Assert.Equal(3, CliOptions.ResolveParallelism(defaultCli.Parallel, accountCount: 3));
        Assert.Equal(6, CliOptions.ResolveParallelism(defaultCli.Parallel, accountCount: 6));
        Assert.Equal(6, CliOptions.ResolveParallelism(defaultCli.Parallel, accountCount: 10));

        // Explicit 1 (sequential) and explicit N.
        var seqCli = CliOptions.Parse(["--parallel", "1"]);
        Assert.Null(seqCli.Error);
        Assert.Equal(1, seqCli.Parallel);
        Assert.Equal(1, CliOptions.ResolveParallelism(seqCli.Parallel, accountCount: 5));

        var explicitCli = CliOptions.Parse(["--parallel", "8"]);
        Assert.Null(explicitCli.Error);
        Assert.Equal(8, explicitCli.Parallel);
        Assert.Equal(8, CliOptions.ResolveParallelism(explicitCli.Parallel, accountCount: 10));

        // Invalid values.
        Assert.NotNull(CliOptions.Parse(["--parallel", "0"]).Error);
        Assert.NotNull(CliOptions.Parse(["--parallel", "-2"]).Error);
        Assert.NotNull(CliOptions.Parse(["--parallel", "abc"]).Error);
        Assert.NotNull(CliOptions.Parse(["--parallel"]).Error);
        Assert.Throws<ArgumentOutOfRangeException>(() => CliOptions.ResolveParallelism(0, accountCount: 3));
    }

    [Fact]
    public async Task ParallelScan_MatchesSequentialResult_InConfigOrder_AndRespectsParallelism()
    {
        var fixedTime = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        var accounts = new List<AccountConfig>
        {
            new() { Name = "zulu", Provider = "gmail", Username = "z@example.com", Folders = ["INBOX", "Archive"] },
            new() { Name = "alpha", Provider = "gmail", Username = "a@example.com", Folders = ["INBOX", "Sent"] },
            new() { Name = "mike", Provider = "gmail", Username = "m@example.com", Folders = ["INBOX"] },
            new() { Name = "bravo", Provider = "gmail", Username = "b@example.com", Folders = ["INBOX", "Archive"] }
        };

        Task<IReadOnlyList<ScannedMessage>> DeterministicFetch(string account, string folder, IReadOnlyList<uint> batch)
        {
            IReadOnlyList<ScannedMessage> list = batch
                .Select(uid => new ScannedMessage(
                    account,
                    folder,
                    uid,
                    $"sender{uid % 2}@example.com",
                    $"{account}/{folder} Subject {uid}",
                    fixedTime,
                    uid % 2 == 0 ? "<mailto:unsub@example.com>" : null,
                    null))
                .ToList();
            return Task.FromResult(list);
        }

        async Task<(MultiAccountScanResult Result, int PeakConcurrency, List<string> StartOrder)> RunAsync(
            StateStore store,
            int maxParallel,
            bool forceReversedCompletion)
        {
            var active = 0;
            var peak = 0;
            var startOrder = new List<string>();
            var startLock = new Lock();
            var bravoFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var result = await ImapScanner.ScanAccountsAsync(
                accounts,
                async (account, reporter, ct) =>
                {
                    var current = Interlocked.Increment(ref active);
                    while (true)
                    {
                        var observed = Volatile.Read(ref peak);
                        if (current <= observed || Interlocked.CompareExchange(ref peak, current, observed) == observed)
                            break;
                    }
                    if (current >= 2)
                        secondEntered.TrySetResult();

                    lock (startLock)
                        startOrder.Add(account.Name);

                    try
                    {
                        if (forceReversedCompletion && account.Name == "zulu")
                        {
                            // Wait for another account to enter and for the last account to finish first.
                            await Task.WhenAll(secondEntered.Task, bravoFinished.Task).WaitAsync(TimeSpan.FromSeconds(5), ct);
                        }

                        var folderUids = Enumerable.Range(1, 5).Select(i => (uint)i).ToList();
                        var res = await ImapScanner.ScanFoldersAsync(
                            account.Name,
                            account.Folders!,
                            (folderName, fct) => ImapScanner.ScanFolderAsync(
                                account.Name,
                                folderName,
                                uidValidity: 100,
                                folderCount: folderUids.Count,
                                (min, max, _) => FakeSearch(folderUids, min, max),
                                (batch, _) => DeterministicFetch(account.Name, folderName, batch),
                                store,
                                new ScanOptions(Limit: 10),
                                TextWriter.Null,
                                fct,
                                reporter),
                            TextWriter.Null,
                            ct,
                            reporter);

                        if (forceReversedCompletion && account.Name == "bravo")
                            bravoFinished.TrySetResult();

                        return res;
                    }
                    finally
                    {
                        Interlocked.Decrement(ref active);
                    }
                },
                maxParallel);

            return (result, peak, startOrder);
        }

        using var seqStore = new StateStore(":memory:", TextWriter.Null);
        using var parStore = new StateStore(":memory:", TextWriter.Null);

        var (seqResult, seqPeak, seqOrder) = await RunAsync(seqStore, maxParallel: 1, forceReversedCompletion: false);
        var (parResult, parPeak, _) = await RunAsync(parStore, maxParallel: 4, forceReversedCompletion: true);

        Assert.Equal(1, seqPeak);
        Assert.Equal(["zulu", "alpha", "mike", "bravo"], seqOrder);
        Assert.InRange(parPeak, 2, 4);

        Assert.False(seqResult.HadError);
        Assert.False(parResult.HadError);
        Assert.Equal(seqResult.Messages, parResult.Messages);
        Assert.Equal(seqResult.FolderProgress, parResult.FolderProgress);
        Assert.Equal(seqResult.PendingStateUpdates, parResult.PendingStateUpdates);

        var expectedProgressOrder = new[]
        {
            ("zulu", "INBOX"), ("zulu", "Archive"),
            ("alpha", "INBOX"), ("alpha", "Sent"),
            ("mike", "INBOX"),
            ("bravo", "INBOX"), ("bravo", "Archive")
        };
        Assert.Equal(expectedProgressOrder, parResult.FolderProgress.Select(p => (p.Account, p.Folder)));
        Assert.Equal(expectedProgressOrder, parResult.PendingStateUpdates.Select(u => (u.Account, u.Folder)));

        var seqMd = Reporter.RenderMarkdown(Reporter.GroupBySender(seqResult.Messages), fixedTime, seqResult.Messages.Count, seqResult.FolderProgress);
        var parMd = Reporter.RenderMarkdown(Reporter.GroupBySender(parResult.Messages), fixedTime, parResult.Messages.Count, parResult.FolderProgress);
        Assert.Equal(seqMd, parMd);

        // Also verify MaxDegreeOfParallelism cap (2 across 6 accounts).
        var sixAccounts = Enumerable.Range(1, 6)
            .Select(i => new AccountConfig { Name = $"acc{i}", Provider = "gmail", Username = $"u{i}@example.com", Folders = ["INBOX"] })
            .ToList();
        var activeCap = 0;
        var peakCap = 0;
        var twoActive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await ImapScanner.ScanAccountsAsync(
            sixAccounts,
            async (acc, _, ct) =>
            {
                var cur = Interlocked.Increment(ref activeCap);
                while (true)
                {
                    var obs = Volatile.Read(ref peakCap);
                    if (cur <= obs || Interlocked.CompareExchange(ref peakCap, cur, obs) == obs)
                        break;
                }
                if (cur >= 2)
                    twoActive.TrySetResult();
                await twoActive.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                await Task.Yield();
                Interlocked.Decrement(ref activeCap);
                return new AccountScanResult([], [], [], []);
            },
            maxDegreeOfParallelism: 2);
        Assert.Equal(2, peakCap);
    }

    [Fact]
    public async Task ParallelScan_OneFailingAccount_DoesNotStopOthers_AndDoesNotAdvanceFailedState()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        // Seed prior state for the failing account to prove it does not advance.
        store.RecordScanned("broken", "INBOX", uidValidity: 100, batchMinUid: 1, batchMaxUid: 10, scannedInBatch: 10);

        var accounts = new List<AccountConfig>
        {
            new() { Name = "first", Provider = "gmail", Username = "1@example.com", Folders = ["INBOX"] },
            new() { Name = "broken", Provider = "gmail", Username = "2@example.com", Folders = ["INBOX", "Archive"] },
            new() { Name = "third", Provider = "gmail", Username = "3@example.com", Folders = ["INBOX", "BadFolder"] }
        };

        var plainOut = new StringWriter();
        var reporter = new PlainScanReporter(plainOut);
        var uids = Enumerable.Range(1, 20).Select(i => (uint)i).ToList();

        var result = await ImapScanner.ScanAccountsAsync(
            accounts,
            (account, accReporter, ct) =>
            {
                if (account.Name == "broken")
                    throw new IOException("Auth failed");

                return ImapScanner.ScanFoldersAsync(
                    account.Name,
                    account.Folders!,
                    (folderName, fct) =>
                    {
                        if (folderName == "BadFolder")
                            throw new IOException("Folder vanished");

                        return ImapScanner.ScanFolderAsync(
                            account.Name,
                            folderName,
                            uidValidity: 100,
                            folderCount: uids.Count,
                            (min, max, _) => FakeSearch(uids, min, max),
                            (batch, _) => FakeFetch(account.Name, folderName, batch),
                            store,
                            new ScanOptions(Limit: 5),
                            TextWriter.Null,
                            fct,
                            accReporter);
                    },
                    TextWriter.Null,
                    ct,
                    accReporter);
            },
            maxDegreeOfParallelism: 3,
            reporter);

        Assert.True(result.HadError);
        Assert.Equal(2, result.Errors.Count);
        Assert.Equal("broken", result.Errors[0].Scope);
        Assert.Equal("third/BadFolder", result.Errors[1].Scope);

        // Both healthy accounts/folders produced results in config order; no state written yet.
        Assert.Equal([("first", "INBOX"), ("third", "INBOX")], result.FolderProgress.Select(p => (p.Account, p.Folder)));
        Assert.Equal([("first", "INBOX"), ("third", "INBOX")], result.PendingStateUpdates.Select(u => (u.Account, u.Folder)));
        Assert.Null(store.Get("first", "INBOX"));
        Assert.Null(store.Get("third", "INBOX"));

        var reportsDir = Path.Combine(Path.GetTempPath(), $"OttoZampe-parfail-{Guid.NewGuid():N}");
        try
        {
            Reporter.WriteReportAndCommit(
                reportsDir,
                new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero),
                result.Messages,
                result.FolderProgress,
                store,
                result.PendingStateUpdates);

            Assert.Equal(20u, store.Get("first", "INBOX")!.LastUid);
            Assert.Equal(20u, store.Get("third", "INBOX")!.LastUid);
            Assert.Null(store.Get("third", "BadFolder"));

            // Failed account kept its exact prior state and did not advance Archive.
            var brokenInbox = store.Get("broken", "INBOX")!;
            Assert.Equal(1u, brokenInbox.FirstUid);
            Assert.Equal(10u, brokenInbox.LastUid);
            Assert.Equal(10, brokenInbox.ScannedCount);
            Assert.Null(store.Get("broken", "Archive"));
        }
        finally
        {
            if (Directory.Exists(reportsDir))
                Directory.Delete(reportsDir, recursive: true);
        }
    }

    [Fact]
    public async Task ParallelScan_StateUpdatesAppliedOnceAndInConfigOrder()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        var accounts = Enumerable.Range(0, 6)
            .Select(i => new AccountConfig
            {
                Name = $"acct-{5 - i}",
                Provider = "gmail",
                Username = $"u{i}@example.com",
                Folders = ["INBOX", "Sent"]
            })
            .ToList();

        // Pre-seed every account so concurrent ScanFolderAsync calls all read the shared StateStore simultaneously.
        foreach (var account in accounts)
            store.RecordScanned(account.Name, "INBOX", uidValidity: 100, batchMinUid: 1, batchMaxUid: 5, scannedInBatch: 5);

        var uids = Enumerable.Range(1, 10).Select(i => (uint)i).ToList();

        var result = await ImapScanner.ScanAccountsAsync(
            accounts,
            (account, accReporter, ct) => ImapScanner.ScanFoldersAsync(
                account.Name,
                account.Folders!,
                async (folderName, fct) =>
                {
                    await Task.Yield();
                    return await ImapScanner.ScanFolderAsync(
                        account.Name,
                        folderName,
                        uidValidity: 100,
                        folderCount: uids.Count,
                        (min, max, _) => FakeSearch(uids, min, max),
                        (batch, _) => FakeFetch(account.Name, folderName, batch),
                        store,
                        new ScanOptions(Limit: 10),
                        TextWriter.Null,
                        fct,
                        accReporter);
                },
                TextWriter.Null,
                ct,
                accReporter),
            maxDegreeOfParallelism: 6);

        Assert.False(result.HadError);
        // Zero writes occurred during scan (INBOX still at LastUid 5, Sent still null).
        foreach (var account in accounts)
        {
            Assert.Equal(5u, store.Get(account.Name, "INBOX")!.LastUid);
            Assert.Null(store.Get(account.Name, "Sent"));
        }

        // Pending updates are in exact config account + folder order, one per folder.
        var expectedKeys = accounts.SelectMany(a => a.Folders!.Select(f => (a.Name, f))).ToList();
        Assert.Equal(expectedKeys, result.PendingStateUpdates.Select(u => (u.Account, u.Folder)));

        // Applying once advances every folder in one transaction.
        store.ApplyUpdates(result.PendingStateUpdates);
        foreach (var account in accounts)
        {
            var inbox = store.Get(account.Name, "INBOX")!;
            Assert.Equal(1u, inbox.FirstUid);
            Assert.Equal(10u, inbox.LastUid);
            Assert.Equal(10, inbox.ScannedCount);

            var sent = store.Get(account.Name, "Sent")!;
            Assert.Equal(1u, sent.FirstUid);
            Assert.Equal(10u, sent.LastUid);
            Assert.Equal(10, sent.ScannedCount);
        }
    }

    [Fact]
    public async Task ParallelScan_Cancellation_CancelsTasksAndWritesNoState()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        var accounts = new List<AccountConfig>
        {
            new() { Name = "fast", Provider = "gmail", Username = "f@example.com", Folders = ["INBOX"] },
            new() { Name = "slow1", Provider = "gmail", Username = "s1@example.com", Folders = ["INBOX"] },
            new() { Name = "slow2", Provider = "gmail", Username = "s2@example.com", Folders = ["INBOX"] }
        };

        using var cts = new CancellationTokenSource();
        var fastDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancels = 0;
        var uids = Enumerable.Range(1, 5).Select(i => (uint)i).ToList();

        var scanTask = ImapScanner.ScanAccountsAsync(
            accounts,
            async (account, accReporter, ct) =>
            {
                if (account.Name == "fast")
                {
                    var res = await ImapScanner.ScanFoldersAsync(
                        account.Name,
                        account.Folders!,
                        (folderName, fct) => ImapScanner.ScanFolderAsync(
                            account.Name, folderName, 100, uids.Count,
                            (min, max, _) => FakeSearch(uids, min, max),
                            (batch, _) => FakeFetch(account.Name, folderName, batch),
                            store, new ScanOptions(Limit: 5), TextWriter.Null, fct, accReporter),
                        TextWriter.Null, ct, accReporter);
                    fastDone.TrySetResult();
                    return res;
                }

                slowStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref observedCancels);
                    throw;
                }

                return new AccountScanResult([], [], [], []);
            },
            maxDegreeOfParallelism: 3,
            cancellationToken: cts.Token);

        await Task.WhenAll(fastDone.Task, slowStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scanTask);
        Assert.True(observedCancels >= 1);

        // No state written for any account, including the one that finished before cancellation.
        Assert.Null(store.Get("fast", "INBOX"));
        Assert.Null(store.Get("slow1", "INBOX"));
        Assert.Null(store.Get("slow2", "INBOX"));
    }

    [Fact]
    public async Task ConsoleUi_ConcurrentReporters_PlainAndRichStaySynchronized()
    {
        var accounts = Enumerable.Range(1, 4)
            .Select(i => new AccountConfig { Name = $"acc{i}", Provider = "gmail", Username = $"u{i}@example.com", Folders = ["INBOX"] })
            .ToList();

        // Plain reporter: concurrent writes must produce intact, properly prefixed lines.
        var plainOut = new StringWriter();
        var plainReporter = new PlainScanReporter(plainOut);
        await Task.WhenAll(accounts.Select(a => Task.Run(() =>
        {
            for (int step = 1; step <= 25; step++)
            {
                plainReporter.ReportStatus(a.Name, "INBOX", $"step {step}");
                plainReporter.ReportProgress(a.Name, "INBOX", step, 25);
            }
            plainReporter.ReportFolderFinished(a.Name, "INBOX", "done");
        })));

        var lines = plainOut.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(accounts.Count * (25 * 2 + 1), lines.Length);
        Assert.All(lines, line => Assert.Matches(@"^\[acc[1-4]/INBOX\] ", line));

        // Rich Spectre reporter: concurrent progress updates across accounts complete cleanly.
        var richOut = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.Yes,
            Out = new AnsiConsoleOutput(richOut)
        });
        console.Profile.Width = 120;
        console.Profile.Capabilities.Unicode = false;

        var ui = new ConsoleUi(console, console, plain: false, verbose: false);
        await ui.RunWithProgressAsync(accounts, async reporter =>
        {
            await Task.WhenAll(accounts.Select(a => Task.Run(() =>
            {
                reporter.ReportStatus(a.Name, null, "connecting");
                for (int step = 0; step <= 10; step++)
                    reporter.ReportProgress(a.Name, "INBOX", step, 10);
                reporter.ReportFolderFinished(a.Name, "INBOX");
            })));
        });

        var rendered = richOut.ToString();
        foreach (var account in accounts)
            Assert.Contains($"{account.Name}/INBOX", rendered);
    }

    private sealed class FakeFolderClient(
        bool supportsSpecialUse,
        IReadOnlyList<FolderEntry> folders,
        Dictionary<SpecialFolder, string>? specialMap = null,
        string inboxFullName = "INBOX") : IImapFolderClient
    {
        public bool SupportsSpecialUse { get; } = supportsSpecialUse;
        public string InboxFullName { get; } = inboxFullName;
        public int ListCalls { get; private set; }

        public string? TryGetSpecialFolderFullName(SpecialFolder specialFolder) =>
            SupportsSpecialUse && specialMap is not null && specialMap.TryGetValue(specialFolder, out var name)
                ? name
                : null;

        public Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(CancellationToken cancellationToken = default)
        {
            ListCalls++;
            return Task.FromResult(folders);
        }
    }

    [Fact]
    public async Task FolderKeyword_Resolution_SupportsAllKeywordsCaseInsensitiveSpecialUseFallbackAndLiterals()
    {
        var italianGmailFolders = new List<FolderEntry>
        {
            new("INBOX", FolderAttributes.None, 50),
            new("[Gmail]", FolderAttributes.NoSelect | FolderAttributes.All, 0),
            new("[Gmail]/Tutti i messaggi", FolderAttributes.All, 1200),
            new("[Gmail]/Posta indesiderata", FolderAttributes.Junk, 14),
            new("[Gmail]/Cestino", FolderAttributes.Trash, 5),
            new("[Gmail]/Posta inviata", FolderAttributes.Sent, 300),
            new("[Gmail]/Bozze", FolderAttributes.Drafts, 3),
            new("[Gmail]/Archivio", FolderAttributes.Archive, 80),
            new("[Gmail]/Importanti", FolderAttributes.Important, 200),
            new("[Gmail]/Speciali", FolderAttributes.Flagged, 12),
            new("Receipts", FolderAttributes.None, 40)
        };

        var specialMap = new Dictionary<SpecialFolder, string>
        {
            [SpecialFolder.All] = "[Gmail]/Tutti i messaggi",
            [SpecialFolder.Junk] = "[Gmail]/Posta indesiderata",
            [SpecialFolder.Trash] = "[Gmail]/Cestino",
            [SpecialFolder.Sent] = "[Gmail]/Posta inviata",
            [SpecialFolder.Drafts] = "[Gmail]/Bozze",
            [SpecialFolder.Archive] = "[Gmail]/Archivio",
            [SpecialFolder.Important] = "[Gmail]/Importanti",
            [SpecialFolder.Flagged] = "[Gmail]/Speciali"
        };

        // Server advertising SPECIAL-USE resolves directly without listing folders.
        var specialUseClient = new FakeFolderClient(supportsSpecialUse: true, italianGmailFolders, specialMap);
        Assert.Equal("INBOX", await ImapScanner.ResolveFolderNameAsync("INBOX", specialUseClient));
        Assert.Equal("INBOX", await ImapScanner.ResolveFolderNameAsync("InBoX", specialUseClient));
        Assert.Equal("[Gmail]/Tutti i messaggi", await ImapScanner.ResolveFolderNameAsync("ALL", specialUseClient));
        Assert.Equal("[Gmail]/Posta indesiderata", await ImapScanner.ResolveFolderNameAsync("Spam", specialUseClient));
        Assert.Equal("[Gmail]/Cestino", await ImapScanner.ResolveFolderNameAsync("trash", specialUseClient));
        Assert.Equal("[Gmail]/Posta inviata", await ImapScanner.ResolveFolderNameAsync("SENT", specialUseClient));
        Assert.Equal("[Gmail]/Bozze", await ImapScanner.ResolveFolderNameAsync("Drafts", specialUseClient));
        Assert.Equal("[Gmail]/Archivio", await ImapScanner.ResolveFolderNameAsync("archive", specialUseClient));
        Assert.Equal("[Gmail]/Importanti", await ImapScanner.ResolveFolderNameAsync("ImPoRtAnT", specialUseClient));
        Assert.Equal("[Gmail]/Speciali", await ImapScanner.ResolveFolderNameAsync("FLAGGED", specialUseClient));
        Assert.Equal("Receipts", await ImapScanner.ResolveFolderNameAsync("Receipts", specialUseClient));
        Assert.Equal("[Gmail]/Tutti i messaggi", await ImapScanner.ResolveFolderNameAsync("[Gmail]/Tutti i messaggi", specialUseClient));
        Assert.Equal(0, specialUseClient.ListCalls);

        // Server lacking SPECIAL-USE capability falls back to folder Attributes and skips NoSelect entries.
        var attrFallbackClient = new FakeFolderClient(supportsSpecialUse: false, italianGmailFolders);
        Assert.Equal("[Gmail]/Tutti i messaggi", await ImapScanner.ResolveFolderNameAsync("all", attrFallbackClient));
        Assert.Equal("[Gmail]/Posta indesiderata", await ImapScanner.ResolveFolderNameAsync("SPAM", attrFallbackClient));
        Assert.Equal("Receipts", await ImapScanner.ResolveFolderNameAsync("Receipts", attrFallbackClient));
        Assert.True(attrFallbackClient.ListCalls > 0);
    }

    [Fact]
    public async Task FolderKeyword_UnresolvedKeyword_ReportsClearErrorAndContinuesOtherFolders()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        var fakeClient = new FakeFolderClient(
            supportsSpecialUse: true,
            [new FolderEntry("INBOX", FolderAttributes.None, 5)],
            specialMap: new Dictionary<SpecialFolder, string>());
        var uids = new uint[] { 1, 2, 3, 4, 5 };
        var errorLog = new StringWriter();
        var reporter = new RecordingScanReporter();

        var result = await ImapScanner.ScanFoldersAsync(
            "work",
            ["important", "INBOX"],
            async (configuredFolder, ct) =>
            {
                var resolved = await ImapScanner.ResolveFolderNameAsync(configuredFolder, fakeClient, ct);
                return await ImapScanner.ScanFolderAsync(
                    "work",
                    resolved,
                    uidValidity: 100,
                    folderCount: uids.Length,
                    (min, max, _) => FakeSearch(uids, min, max),
                    (batch, _) => FakeFetch("work", resolved, batch),
                    store,
                    new ScanOptions(Limit: 10),
                    TextWriter.Null,
                    ct,
                    reporter,
                    reporterFolderName: configuredFolder);
            },
            errorLog,
            CancellationToken.None,
            reporter);

        Assert.Equal(["important"], result.FailedFolders);
        Assert.Single(reporter.Failed);
        Assert.Equal("important", reporter.Failed[0].Folder);
        Assert.Contains("important", reporter.Failed[0].Exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("important", errorLog.ToString(), StringComparison.OrdinalIgnoreCase);

        // Other folders still scanned and produced pending state updates.
        Assert.Equal(5, result.Messages.Count);
        Assert.Single(result.PendingStateUpdates);
        Assert.Equal("INBOX", result.PendingStateUpdates[0].Folder);
    }

    [Fact]
    public async Task FolderKeyword_StateKeyedByResolvedName_SharesRowWithLiteralAndSupportsBackfill()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        const string realAllMail = "[Gmail]/Tutti i messaggi";
        var fakeClient = new FakeFolderClient(
            supportsSpecialUse: true,
            [new FolderEntry(realAllMail, FolderAttributes.All, 20)],
            specialMap: new Dictionary<SpecialFolder, string> { [SpecialFolder.All] = realAllMail });

        var uids = Enumerable.Range(1, 20).Select(i => (uint)i).ToList();

        // First run using keyword "all" (limit 5 -> covers 16..20).
        var resolved1 = await ImapScanner.ResolveFolderNameAsync("all", fakeClient);
        var first = await ImapScanner.ScanFolderAsync(
            "personal",
            resolved1,
            uidValidity: 500,
            folderCount: uids.Count,
            (min, max, _) => FakeSearch(uids, min, max),
            (batch, _) => FakeFetch("personal", resolved1, batch),
            store,
            new ScanOptions(Limit: 5),
            TextWriter.Null);
        CommitIfAny(store, first.PendingUpdate);

        Assert.Null(store.Get("personal", "all"));
        var saved = store.Get("personal", realAllMail);
        Assert.NotNull(saved);
        Assert.Equal(16u, saved.FirstUid);
        Assert.Equal(20u, saved.LastUid);

        // Backfill using literal folder name shares the same row -> covers 11..15.
        var resolved2 = await ImapScanner.ResolveFolderNameAsync(realAllMail, fakeClient);
        var bfLiteral = await ImapScanner.ScanFolderAsync(
            "personal",
            resolved2,
            uidValidity: 500,
            folderCount: uids.Count,
            (min, max, _) => FakeSearch(uids, min, max),
            (batch, _) => FakeFetch("personal", resolved2, batch),
            store,
            new ScanOptions(Backfill: true, BackfillSize: 5),
            TextWriter.Null);
        CommitIfAny(store, bfLiteral.PendingUpdate);

        var afterLiteral = store.Get("personal", realAllMail)!;
        Assert.Equal(11u, afterLiteral.FirstUid);
        Assert.Equal(20u, afterLiteral.LastUid);

        // Backfill using keyword "ALL" continues seamlessly -> covers 1..10.
        var resolved3 = await ImapScanner.ResolveFolderNameAsync("ALL", fakeClient);
        var bfKeyword = await ImapScanner.ScanFolderAsync(
            "personal",
            resolved3,
            uidValidity: 500,
            folderCount: uids.Count,
            (min, max, _) => FakeSearch(uids, min, max),
            (batch, _) => FakeFetch("personal", resolved3, batch),
            store,
            new ScanOptions(Backfill: true, BackfillSize: 20),
            TextWriter.Null);
        CommitIfAny(store, bfKeyword.PendingUpdate);

        var afterKeyword = store.Get("personal", realAllMail)!;
        Assert.Equal(1u, afterKeyword.FirstUid);
        Assert.Equal(20u, afterKeyword.LastUid);
        Assert.Equal(20, afterKeyword.ScannedCount);
    }

    [Fact]
    public async Task Dedupe_ByGmailMsgId_MessageIdFallback_AndUidFallback_NeverMergesAcrossAccounts_AndAdvancesBothStates()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        var t0 = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

        // Simulate scanning INBOX and [Gmail]/Tutti i messaggi on the same account with overlapping messages.
        var inboxMessages = new List<ScannedMessage>
        {
            new("personal", "INBOX", 10, "news@example.com", "Gmail overlap", t0, null, null, GmailMessageId: 9001, MessageId: "<m1@ex>"),
            new("personal", "INBOX", 11, "shop@example.com", "Mid overlap", t0, null, null, GmailMessageId: null, MessageId: "<M2@EX>"),
            new("personal", "INBOX", 12, "bare@example.com", "No ids", t0, null, null, GmailMessageId: null, MessageId: null)
        };
        var allMailMessages = new List<ScannedMessage>
        {
            new("personal", "[Gmail]/Tutti i messaggi", 100, "news@example.com", "Gmail overlap", t0, null, null, GmailMessageId: 9001, MessageId: "<different@ex>"),
            new("personal", "[Gmail]/Tutti i messaggi", 101, "shop@example.com", "Mid overlap", t0, null, null, GmailMessageId: null, MessageId: "  <m2@ex>  "),
            new("personal", "[Gmail]/Tutti i messaggi", 102, "bare@example.com", "No ids", t0, null, null, GmailMessageId: null, MessageId: null),
            new("personal", "[Gmail]/Tutti i messaggi", 103, "onlyall@example.com", "Archived only", t0, null, null, GmailMessageId: 9002, MessageId: "<m4@ex>")
        };

        var folderScan = await ImapScanner.ScanFoldersAsync(
            "personal",
            ["INBOX", "[Gmail]/Tutti i messaggi"],
            (folder, ct) =>
            {
                var msgs = folder == "INBOX" ? inboxMessages : allMailMessages;
                var uids = msgs.Select(m => m.Uid).ToList();
                return ImapScanner.ScanFolderAsync(
                    "personal",
                    folder,
                    uidValidity: 100,
                    folderCount: uids.Count,
                    (min, max, _) => FakeSearch(uids, min, max),
                    (batch, _) => Task.FromResult<IReadOnlyList<ScannedMessage>>(msgs.Where(m => batch.Contains(m.Uid)).ToList()),
                    store,
                    new ScanOptions(Limit: 10),
                    TextWriter.Null,
                    ct);
            },
            TextWriter.Null);

        // Both folders' state updates include every scanned message before dedupe.
        store.ApplyUpdates(folderScan.PendingStateUpdates);
        var inboxState = store.Get("personal", "INBOX")!;
        Assert.Equal(1u, inboxState.FirstUid); // whole folder fetched -> covered down to UID 1
        Assert.Equal(12u, inboxState.LastUid);
        Assert.Equal(3, inboxState.ScannedCount);

        var allState = store.Get("personal", "[Gmail]/Tutti i messaggi")!;
        Assert.Equal(1u, allState.FirstUid);
        Assert.Equal(103u, allState.LastUid);
        Assert.Equal(4, allState.ScannedCount);

        // Dedupe collapses gm:9001 and mid:<m2@ex>, keeps distinct (folder, uid) for bare messages and gm:9002.
        var deduped = ImapScanner.DeduplicateMessages(folderScan.Messages);
        Assert.Equal(5, deduped.Count);
        Assert.Single(deduped, m => m.FromAddress == "news@example.com");
        Assert.Single(deduped, m => m.FromAddress == "shop@example.com");
        Assert.Equal(2, deduped.Count(m => m.FromAddress == "bare@example.com"));
        Assert.Single(deduped, m => m.FromAddress == "onlyall@example.com");

        // Different account with identical GmailMessageId and Message-Id MUST NOT merge.
        var crossAccount = new List<ScannedMessage>
        {
            new("acctA", "INBOX", 1, "news@example.com", "Same", t0, null, null, GmailMessageId: 7777, MessageId: "<same@ex>"),
            new("acctB", "INBOX", 1, "news@example.com", "Same", t0, null, null, GmailMessageId: 7777, MessageId: "<same@ex>"),
            new("acctA", "INBOX", 2, "mid@example.com", "SameMid", t0, null, null, GmailMessageId: null, MessageId: "<mid@ex>"),
            new("acctB", "INBOX", 2, "mid@example.com", "SameMid", t0, null, null, GmailMessageId: null, MessageId: "<mid@ex>")
        };
        var dedupedCross = ImapScanner.DeduplicateMessages(crossAccount);
        Assert.Equal(4, dedupedCross.Count);
    }

    [Fact]
    public async Task ListFolders_WithFakeClient_FormatsSpectreAndPlain_EscapesHostileNames_AndReportsErrors()
    {
        var accounts = new List<AccountConfig>
        {
            new() { Name = "acc[1]", Provider = "gmail", Username = "a@example.com" },
            new() { Name = "broken", Provider = "gmail", Username = "b@example.com" },
            new() { Name = "work", Provider = "custom", Username = "w@ex.com", Host = "imap.ex.com", Port = 993 }
        };

        var fakeGmailFolders = new List<FolderEntry>
        {
            new("INBOX", FolderAttributes.None, 42),
            new("[Gmail]/Tutti i messaggi", FolderAttributes.All, 1500),
            new("[red]evil[/] [bold]folder\u202E\n[", FolderAttributes.Junk, 7)
        };
        var fakeWorkFolders = new List<FolderEntry>
        {
            new("INBOX", FolderAttributes.None, 10),
            new("Sent", FolderAttributes.Sent, 5),
            new("Trash", FolderAttributes.Trash, 2),
            new("Drafts", FolderAttributes.Drafts, 1),
            new("Archive", FolderAttributes.Archive, 99),
            new("Starred", FolderAttributes.Flagged, 3),
            new("Priority", FolderAttributes.Important, 4)
        };

        var listResult = await ImapScanner.ListFoldersForAccountsAsync(
            accounts,
            (account, _) => account.Name switch
            {
                "acc[1]" => Task.FromResult<IReadOnlyList<FolderEntry>>(fakeGmailFolders),
                "broken" => throw new IOException("Auth failed"),
                "work" => Task.FromResult<IReadOnlyList<FolderEntry>>(fakeWorkFolders),
                _ => throw new InvalidOperationException()
            },
            maxDegreeOfParallelism: 3);

        Assert.True(listResult.HadError);
        Assert.Single(listResult.Errors);
        Assert.Equal("broken", listResult.Errors[0].Scope);
        Assert.Equal(["acc[1]", "work"], listResult.Accounts.Select(a => a.Account));

        // Rich Spectre output escapes hostile folder/account names without throwing.
        var richWriter = new StringWriter();
        var richConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(richWriter)
        });
        richConsole.Profile.Width = 120;
        richConsole.Profile.Capabilities.Unicode = false;

        var richUi = new ConsoleUi(richConsole, richConsole, plain: false);
        richUi.WriteAccountFolders(listResult.Accounts);
        var richOutput = richWriter.ToString();

        Assert.Contains("acc[1]", richOutput);
        Assert.Contains("[Gmail]/Tutti i messaggi", richOutput);
        Assert.Contains("[red]evil[/] [bold]folder [", richOutput);
        Assert.Contains("1500", richOutput);
        Assert.Contains("All", richOutput);
        Assert.Contains("Junk", richOutput);
        Assert.Contains("Sent", richOutput);
        Assert.Contains("Trash", richOutput);
        Assert.Contains("Drafts", richOutput);
        Assert.Contains("Archive", richOutput);
        Assert.Contains("Flagged", richOutput);
        Assert.Contains("Important", richOutput);
        Assert.Contains("none", richOutput);

        // Plain mode output.
        var plainWriter = new StringWriter();
        var plainUi = new ConsoleUi(richConsole, richConsole, plain: true, plainOut: plainWriter);
        plainUi.WriteAccountFolders(listResult.Accounts);
        var plainOutput = plainWriter.ToString();
        Assert.Contains("Account: acc[1]", plainOutput);
        Assert.Contains("[Gmail]/Tutti i messaggi | All | 1500", plainOutput);
        Assert.Contains("INBOX | none | 42", plainOutput);
    }

    [Fact]
    public void GmailHint_AndFetchRequest_OnlyEnableGmailExtensionsOnGmailHosts()
    {
        Assert.True(ImapScanner.IsGmailHost("imap.gmail.com"));
        Assert.True(ImapScanner.IsGmailHost("IMAP.GMAIL.COM"));
        Assert.False(ImapScanner.IsGmailHost("imap.example.com"));
        Assert.False(ImapScanner.IsGmailHost("evilgmail.com"));

        Assert.True(ImapScanner.HasRedundantGmailInboxAndAll(new AccountConfig
        {
            Name = "p", Provider = "gmail", Username = "u@example.com", Folders = ["INBOX", "all"]
        }));
        Assert.True(ImapScanner.HasRedundantGmailInboxAndAll(new AccountConfig
        {
            Name = "p", Provider = "gmail", Username = "u@example.com", Folders = ["inbox", "ALL"]
        }));
        Assert.False(ImapScanner.HasRedundantGmailInboxAndAll(new AccountConfig
        {
            Name = "p", Provider = "gmail", Username = "u@example.com", Folders = ["all", "spam"]
        }));
        Assert.False(ImapScanner.HasRedundantGmailInboxAndAll(new AccountConfig
        {
            Name = "w", Provider = "custom", Username = "w@ex.com", Host = "imap.ex.com", Port = 993, Folders = ["INBOX", "all"]
        }));

        var gmailReq = ImapScanner.BuildFetchRequest(includeGmailExtensions: true);
        Assert.True(gmailReq.Items.HasFlag(MessageSummaryItems.GMailMessageId));
        Assert.True(gmailReq.Items.HasFlag(MessageSummaryItems.GMailThreadId));
        Assert.NotNull(gmailReq.Headers);
        Assert.Contains("In-Reply-To", gmailReq.Headers, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("References", gmailReq.Headers, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("List-Unsubscribe", gmailReq.Headers, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("List-Id", gmailReq.Headers, StringComparer.OrdinalIgnoreCase);

        var genericReq = ImapScanner.BuildFetchRequest(includeGmailExtensions: false);
        Assert.False(genericReq.Items.HasFlag(MessageSummaryItems.GMailMessageId));
        Assert.False(genericReq.Items.HasFlag(MessageSummaryItems.GMailThreadId));
        Assert.NotNull(genericReq.Headers);
        Assert.Contains("In-Reply-To", genericReq.Headers, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("References", genericReq.Headers, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void ConversationExclusion_FiltersRepliesOwnSentAndGmailThreads_KeepsRecurringNewsletters_AndHonorsFlag()
    {
        var t0 = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        var owners = new[] { "owner@example.com", "alias@custom.org" };

        var messages = new List<ScannedMessage>
        {
            // (a) In-Reply-To -> skipped
            new("p", "All", 1, "alice@example.com", "Re: Coffee", t0, null, null, GmailThreadId: 100, InReplyTo: "<orig@ex>"),
            // (c) Same Gmail thread (100) as reply above, even with no In-Reply-To -> skipped
            new("p", "All", 2, "alice@example.com", "Coffee", t0.AddMinutes(-5), null, null, GmailThreadId: 100),
            // (a) References only -> skipped
            new("p", "All", 3, "bob@example.com", "Project update", t0, null, null, References: "<r1@ex> <r2@ex>"),
            // (b) Own-sent matching username (case-insensitive) -> skipped
            new("p", "All", 4, "OWNER@example.com", "Hello", t0, null, null, GmailThreadId: 200),
            // (c) Same Gmail thread (200) as own-sent above -> skipped
            new("p", "All", 5, "carol@example.com", "Hello", t0.AddMinutes(-2), null, null, GmailThreadId: 200),
            // (b) Own-sent matching alias -> skipped
            new("p", "All", 6, "Me <Alias@Custom.Org>", "Note", t0, null, null),
            // Recurring same-subject newsletter in same Gmail thread (300), NO replies or own-sent -> NOT skipped!
            new("p", "All", 7, "digest@news.example", "Daily Digest", t0, "<mailto:unsub@news.example>", "<news.example>", GmailThreadId: 300),
            new("p", "All", 8, "digest@news.example", "Daily Digest", t0.AddDays(1), "<mailto:unsub@news.example>", "<news.example>", GmailThreadId: 300),
            new("p", "All", 9, "digest@news.example", "Daily Digest", t0.AddDays(2), "<mailto:unsub@news.example>", "<news.example>", GmailThreadId: 300),
            // Standalone marketing mail -> NOT skipped
            new("p", "All", 10, "promo@store.example", "Sale", t0, null, null)
        };

        var (kept, skipped) = ImapScanner.FilterConversations(messages, owners, includeConversations: false);
        Assert.Equal(6, skipped);
        Assert.Equal(4, kept.Count);
        Assert.Equal([7u, 8u, 9u, 10u], kept.Select(m => m.Uid));

        // --include-conversations keeps every message.
        var (allKept, noneSkipped) = ImapScanner.FilterConversations(messages, owners, includeConversations: true);
        Assert.Equal(0, noneSkipped);
        Assert.Equal(messages.Count, allKept.Count);

        // Summary and markdown report show "N conversation message(s) skipped".
        var groups = Reporter.GroupBySender(kept);
        var md = Reporter.RenderMarkdown(groups, t0, kept.Count, skippedConversations: skipped);
        Assert.Contains("6 conversation message(s) skipped", md);

        var plainOut = new StringWriter();
        var dummyConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(plainOut)
        });
        var plainUi = new ConsoleUi(dummyConsole, dummyConsole, plain: true, plainOut: plainOut);
        plainUi.WriteSummary(groups, kept.Count, backfill: false, [], skippedConversations: skipped);
        Assert.Contains("6 conversation message(s) skipped", plainOut.ToString());

        var richOut = new StringWriter();
        var richConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(richOut)
        });
        richConsole.Profile.Width = 120;
        var richUi = new ConsoleUi(richConsole, richConsole, plain: false);
        richUi.WriteSummary(groups, kept.Count, backfill: false, [], skippedConversations: skipped);
        Assert.Contains("6 conversation message(s) skipped", richOut.ToString());
    }

    [Fact]
    public void ConversationExclusion_HostileHeaderValues_DoNotBreakParsing()
    {
        var t0 = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        var owners = new[] { "owner@example.com" };

        var messages = new List<ScannedMessage>
        {
            // Control/whitespace-only In-Reply-To and References should NOT trigger conversation skip.
            new("p", "INBOX", 1, "\"Broken <<<<\" \0\u202E", "Subj", t0, null, null, InReplyTo: " \r\n\t\0 ", References: "\u0007\u001B "),
            // Hostile non-empty In-Reply-To should skip safely without throwing.
            new("p", "INBOX", 2, "sender@example.com", "Subj", t0, null, null, InReplyTo: "<bad\0>[red]evil[/]\u202E<<<"),
            // Hostile non-empty References should skip safely without throwing.
            new("p", "INBOX", 3, "sender@example.com", "Subj", t0, null, null, References: ">>><<<\0\nnot-valid-msgid"),
            // Malformed From with owner inside angle brackets still matches safely.
            new("p", "INBOX", 4, "\"Evil <fake>\" <owner@example.com>\0", "Subj", t0, null, null)
        };

        var (kept, skipped) = ImapScanner.FilterConversations(messages, owners, includeConversations: false);
        Assert.Equal(3, skipped);
        Assert.Single(kept);
        Assert.Equal(1u, kept[0].Uid);
    }

    [Fact]
    public void ProgressLayout_ComputesFixedWidths_PadsLabels_ShrinksBarThenTruncatesLabels()
    {
        var labels = new[]
        {
            "personal/INBOX",
            "work/[Gmail]/Tutti i messaggi",
            "a/b"
        };
        var widest = labels.Max(l => l.Length); // 29

        // Wide terminal: full label width + default bar width, every padded label has identical width.
        var wide = ConsoleUi.ComputeProgressLayout(labels, terminalWidth: 140);
        Assert.Equal(widest, wide.LabelWidth);
        Assert.Equal(ConsoleUi.DefaultProgressBarWidth, wide.BarWidth);
        Assert.Equal(ConsoleUi.ProgressCounterWidth, wide.CounterWidth);
        Assert.Equal(ConsoleUi.ProgressElapsedWidth, wide.ElapsedWidth);
        Assert.Equal(ConsoleUi.ProgressStatusWidth, wide.StatusWidth);

        var padded = labels.Select(l => ConsoleUi.FormatProgressLabel(l, wide.LabelWidth)).ToList();
        Assert.All(padded, p => Assert.Equal(wide.LabelWidth, p.Length));
        Assert.Equal("personal/INBOX".PadRight(widest), padded[0]);
        Assert.Equal("work/[Gmail]/Tutti i messaggi", padded[1]);

        // Moderately narrow terminal: shrinks bar width FIRST while preserving full LabelWidth.
        // Fixed overhead = 4 + 13 + 8 + 15 + 6 = 46; widest(29) + defaultBar(24) + 46 = 99.
        // At terminalWidth = 89 (overflow 10), bar shrinks from 24 to 14, label stays 29.
        var medium = ConsoleUi.ComputeProgressLayout(labels, terminalWidth: 89);
        Assert.Equal(widest, medium.LabelWidth);
        Assert.Equal(ConsoleUi.DefaultProgressBarWidth - 10, medium.BarWidth);

        // Narrow terminal: bar shrinks to MinProgressBarWidth (8) first, then label shrinks and truncates with ellipsis.
        // widest(29) + minBar(8) + 46 = 83; at terminalWidth = 73, bar=8 and label=19.
        var narrow = ConsoleUi.ComputeProgressLayout(labels, terminalWidth: 73);
        Assert.Equal(ConsoleUi.MinProgressBarWidth, narrow.BarWidth);
        Assert.Equal(19, narrow.LabelWidth);

        var truncatedLong = ConsoleUi.FormatProgressLabel("work/[Gmail]/Tutti i messaggi", narrow.LabelWidth);
        Assert.Equal(19, truncatedLong.Length);
        Assert.EndsWith("...", truncatedLong);

        var paddedShort = ConsoleUi.FormatProgressLabel("a/b", narrow.LabelWidth);
        Assert.Equal(19, paddedShort.Length);
        Assert.StartsWith("a/b", paddedShort);

        // Fixed-width counter and elapsed cells are right-aligned.
        var counter = ConsoleUi.FormatCounterCell(2000, 2000, hasCount: true, failed: false);
        Assert.Equal(ConsoleUi.ProgressCounterWidth, counter.Length);
        Assert.EndsWith("2000/2000", counter);

        var counterFailed = ConsoleUi.FormatCounterCell(10, 100, hasCount: true, failed: true);
        Assert.Equal(ConsoleUi.ProgressCounterWidth, counterFailed.Length);
        Assert.EndsWith("-", counterFailed);

        var elapsedNone = ConsoleUi.FormatElapsedCell(null);
        Assert.Equal(ConsoleUi.ProgressElapsedWidth, elapsedNone.Length);
        Assert.EndsWith("-", elapsedNone);

        var elapsedVal = ConsoleUi.FormatElapsedCell(new TimeSpan(0, 2, 5));
        Assert.Equal("00:02:05", elapsedVal);
        Assert.Equal(ConsoleUi.ProgressElapsedWidth, elapsedVal.Length);
    }

    [Fact]
    public void ProgressStatus_FormatsFixedWidthTextAndColorForEveryState()
    {
        var waiting = ConsoleUi.FormatStatusCell(ProgressStatusKind.Waiting);
        Assert.Equal(ConsoleUi.ProgressStatusWidth, waiting.Length);
        Assert.StartsWith("waiting", waiting);
        Assert.Equal(Color.Grey, ConsoleUi.GetStatusColor(ProgressStatusKind.Waiting));

        var working = ConsoleUi.FormatStatusCell(ProgressStatusKind.Working, ConsoleUi.NormalizeWorkingStatus("connecting to imap.gmail.com:993"));
        Assert.Equal(ConsoleUi.ProgressStatusWidth, working.Length);
        Assert.StartsWith("connecting", working);
        Assert.Equal(Color.Grey, ConsoleUi.GetStatusColor(ProgressStatusKind.Working));
        Assert.Equal("authenticating", ConsoleUi.NormalizeWorkingStatus("password from credential manager"));
        Assert.Equal("resetting", ConsoleUi.NormalizeWorkingStatus("UIDVALIDITY changed (now 99); reset"));

        var (doneKind, doneText) = ConsoleUi.NormalizeFinishedStatus(null, fetchedMessages: true);
        Assert.Equal(ProgressStatusKind.Done, doneKind);
        Assert.Equal(Color.Green, ConsoleUi.GetStatusColor(doneKind));
        var doneCell = ConsoleUi.FormatStatusCell(doneKind, doneText);
        Assert.Equal(ConsoleUi.ProgressStatusWidth, doneCell.Length);
        Assert.StartsWith("done", doneCell);

        var (coveredFetchedKind, coveredFetchedText) = ConsoleUi.NormalizeFinishedStatus("fully covered", fetchedMessages: true);
        Assert.Equal(ProgressStatusKind.Done, coveredFetchedKind);
        Assert.Equal("fully covered", coveredFetchedText);

        var (noNewKind, noNewText) = ConsoleUi.NormalizeFinishedStatus("no new messages", fetchedMessages: false);
        Assert.Equal(ProgressStatusKind.Skipped, noNewKind);
        Assert.Equal(Color.Yellow, ConsoleUi.GetStatusColor(noNewKind));
        var noNewCell = ConsoleUi.FormatStatusCell(noNewKind, noNewText);
        Assert.Equal(ConsoleUi.ProgressStatusWidth, noNewCell.Length);
        Assert.Equal("no new messages", noNewCell);

        var (emptyCoveredKind, emptyCoveredText) = ConsoleUi.NormalizeFinishedStatus("empty, fully covered", fetchedMessages: false);
        Assert.Equal(ProgressStatusKind.Skipped, emptyCoveredKind);
        Assert.Equal(ConsoleUi.ProgressStatusWidth, ConsoleUi.FormatStatusCell(emptyCoveredKind, emptyCoveredText).Length);

        var failed = ConsoleUi.FormatStatusCell(ProgressStatusKind.Failed);
        Assert.Equal(ConsoleUi.ProgressStatusWidth, failed.Length);
        Assert.StartsWith("failed", failed);
        Assert.Equal(Color.Red, ConsoleUi.GetStatusColor(ProgressStatusKind.Failed));
    }

    [Fact]
    public void CliOptions_ParsesListFoldersAccountAndIncludeConversations()
    {
        var list = CliOptions.Parse(["--list-folders", "--config", "my.json", "--account", "personal", "--parallel", "2", "--plain"]);
        Assert.Null(list.Error);
        Assert.True(list.ListFolders);
        Assert.Equal("my.json", list.ConfigPath);
        Assert.Equal("personal", list.AccountFilter);
        Assert.Equal(2, list.Parallel);
        Assert.True(list.Plain);

        var inc = CliOptions.Parse(["--include-conversations"]);
        Assert.Null(inc.Error);
        Assert.True(inc.IncludeConversations);

        Assert.NotNull(CliOptions.Parse(["--account"]).Error);
        Assert.NotNull(CliOptions.Parse(["--account", "--plain"]).Error);
    }

    [Fact]
    public async Task Backfill_WithNoPriorState_PerformsFirstScanUsingLargerOfLimitAndBackfillSize()
    {
        var uids = Enumerable.Range(1, 50).Select(i => (uint)i).ToList();

        // Case 1: BackfillSize (15) > Limit (10) -> scans newest 15 (36..50).
        using (var store1 = new StateStore(":memory:", TextWriter.Null))
        {
            var log1 = new StringWriter();
            var res1 = await ImapScanner.ScanFolderAsync(
                "personal", "INBOX", uidValidity: 100, folderCount: uids.Count,
                (min, max, _) => FakeSearch(uids, min, max),
                (batch, _) => FakeFetch("personal", "INBOX", batch),
                store1, new ScanOptions(Limit: 10, Backfill: true, BackfillSize: 15), log1);
            CommitIfAny(store1, res1.PendingUpdate);

            Assert.Equal(15, res1.Messages.Count);
            var st1 = store1.Get("personal", "INBOX")!;
            Assert.Equal(36u, st1.FirstUid);
            Assert.Equal(50u, st1.LastUid);
        }

        // Case 2: Limit (20) > BackfillSize (10) -> scans newest 20 (31..50).
        using (var store2 = new StateStore(":memory:", TextWriter.Null))
        {
            var log2 = new StringWriter();
            var res2 = await ImapScanner.ScanFolderAsync(
                "personal", "INBOX", uidValidity: 100, folderCount: uids.Count,
                (min, max, _) => FakeSearch(uids, min, max),
                (batch, _) => FakeFetch("personal", "INBOX", batch),
                store2, new ScanOptions(Limit: 20, Backfill: true, BackfillSize: 10), log2);
            CommitIfAny(store2, res2.PendingUpdate);

            Assert.Equal(20, res2.Messages.Count);
            var st2 = store2.Get("personal", "INBOX")!;
            Assert.Equal(31u, st2.FirstUid);
            Assert.Equal(50u, st2.LastUid);
        }

        // Case 3: Folder fits inside limit -> scans all and reports fully covered.
        using (var store3 = new StateStore(":memory:", TextWriter.Null))
        {
            var log3 = new StringWriter();
            var res3 = await ImapScanner.ScanFolderAsync(
                "personal", "INBOX", uidValidity: 100, folderCount: uids.Count,
                (min, max, _) => FakeSearch(uids, min, max),
                (batch, _) => FakeFetch("personal", "INBOX", batch),
                store3, new ScanOptions(Limit: 100, Backfill: true, BackfillSize: 50), log3);
            CommitIfAny(store3, res3.PendingUpdate);

            Assert.Equal(50, res3.Messages.Count);
            Assert.Contains("fully covered", log3.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        // Dead CSV fallback removed from ParseStoredLabels: non-JSON input returns empty.
        Assert.Empty(DatabaseQuery.ParseStoredLabels("a,b,c"));
        Assert.Equal(["\\Inbox", "News"], DatabaseQuery.ParseStoredLabels("[\"\\\\Inbox\",\"News\"]"));
    }
}
