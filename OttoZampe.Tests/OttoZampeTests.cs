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

        var stateAfter2 = store.Get("personal", "INBOX")!;
        Assert.Equal(5u, stateAfter2.FirstUid);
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
        Assert.Equal(5u, store.Get("personal", "INBOX")!.FirstUid);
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
        Assert.Null(bfResult.PendingUpdate);
        Assert.Contains("fully covered", bfLog.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FetchThrowsOnBatchN_DoesNotAdvanceFailedFolder_AndReportsFinishedFolders()
    {
        using var store = new StateStore(":memory:", TextWriter.Null);
        // Seed prior state for INBOX so we prove nothing is advanced past it on failure.
        store.RecordScanned("personal", "INBOX", uidValidity: 100, batchMinUid: 1, batchMaxUid: 10, scannedInBatch: 10);

        var archiveUids = Enumerable.Range(1, 10).Select(i => (uint)i).ToList();
        var inboxUids = Enumerable.Range(1, 460).Select(i => (uint)i).ToList(); // 450 new -> 3 batches (200, 200, 50)
        var sentUids = Enumerable.Range(1, 250).Select(i => (uint)i).ToList(); // 2 batches (200, 50)
        var receiptsUids = Enumerable.Range(1, 5).Select(i => (uint)i).ToList();

        var inboxBatchCount = 0;
        var sentBatchCount = 0;
        var log = new StringWriter();
        var errorLog = new StringWriter();

        var accountResult = await ImapScanner.ScanFoldersAsync(
            "personal",
            ["Archive", "INBOX", "Sent", "Receipts"],
            (folderName, ct) => folderName switch
            {
                "Archive" => ImapScanner.ScanFolderAsync(
                    "personal", "Archive", 200, archiveUids.Count,
                    (min, max, _) => FakeSearch(archiveUids, min, max),
                    (batch, _) => FakeFetch("personal", "Archive", batch),
                    store, new ScanOptions(Limit: 50), log, ct),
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
                    store, new ScanOptions(Limit: 50), log, ct),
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
                    store, new ScanOptions(Limit: 500), log, ct),
                "Receipts" => ImapScanner.ScanFolderAsync(
                    "personal", "Receipts", 400, receiptsUids.Count,
                    (min, max, _) => FakeSearch(receiptsUids, min, max),
                    (batch, _) => FakeFetch("personal", "Receipts", batch),
                    store, new ScanOptions(Limit: 50), log, ct),
                _ => throw new InvalidOperationException($"Unexpected folder {folderName}")
            },
            errorLog);

        // Batch 1 succeeded and batch 2 threw for both failing folders.
        Assert.Equal(2, inboxBatchCount);
        Assert.Equal(2, sentBatchCount);
        Assert.Equal(["INBOX", "Sent"], accountResult.FailedFolders);
        Assert.Contains("INBOX", errorLog.ToString());
        Assert.Contains("Sent", errorLog.ToString());

        // Finished folders are returned; no state committed yet before WriteReport.
        Assert.Equal(15, accountResult.Messages.Count);
        Assert.Null(store.Get("personal", "Archive"));
        Assert.Null(store.Get("personal", "Receipts"));

        var reportsDir = Path.Combine(Path.GetTempPath(), $"OttoZampe-fail-{Guid.NewGuid():N}");
        try
        {
            var reportPath = Reporter.WriteReportAndCommit(
                reportsDir,
                new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero),
                accountResult.Messages,
                accountResult.FolderProgress,
                store,
                accountResult.PendingStateUpdates);

            var reportText = File.ReadAllText(reportPath);
            Assert.Contains("(Archive)", reportText);
            Assert.Contains("(Receipts)", reportText);
            Assert.DoesNotContain("(INBOX)", reportText);
            Assert.DoesNotContain("(Sent)", reportText);

            // Finished folders advanced.
            var archiveState = store.Get("personal", "Archive")!;
            Assert.Equal(1u, archiveState.FirstUid);
            Assert.Equal(10u, archiveState.LastUid);
            Assert.Equal(10, archiveState.ScannedCount);

            var receiptsState = store.Get("personal", "Receipts")!;
            Assert.Equal(1u, receiptsState.FirstUid);
            Assert.Equal(5u, receiptsState.LastUid);

            // Failed folders did NOT advance (not even batch 1).
            var inboxState = store.Get("personal", "INBOX")!;
            Assert.Equal(1u, inboxState.FirstUid);
            Assert.Equal(10u, inboxState.LastUid);
            Assert.Equal(10, inboxState.ScannedCount);

            Assert.Null(store.Get("personal", "Sent"));
        }
        finally
        {
            if (Directory.Exists(reportsDir))
                Directory.Delete(reportsDir, recursive: true);
        }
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

        // Backfill sees UIDVALIDITY change -> resets both markers to 0 and says so.
        var bfLog = new StringWriter();
        var bfResult = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 101,
            folderCount: newUids.Count,
            (min, max, _) => FakeSearch(newUids, min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch),
            store,
            new ScanOptions(Backfill: true, BackfillSize: 10),
            bfLog);
        CommitIfAny(store, bfResult.PendingUpdate);

        Assert.Empty(bfResult.Messages);
        Assert.Contains("UIDVALIDITY changed", bfLog.ToString());
        var resetState = store.Get("personal", "INBOX")!;
        Assert.Equal(101u, resetState.UidValidity);
        Assert.Equal(0u, resetState.FirstUid);
        Assert.Equal(0u, resetState.LastUid);

        // Next normal run behaves as a first run under new UIDVALIDITY.
        var normalLog = new StringWriter();
        var normalResult = await ImapScanner.ScanFolderAsync(
            "personal",
            "INBOX",
            uidValidity: 101,
            folderCount: newUids.Count,
            (min, max, _) => FakeSearch(newUids, min, max),
            (batch, _) => FakeFetch("personal", "INBOX", batch),
            store,
            new ScanOptions(Limit: 5),
            normalLog);
        CommitIfAny(store, normalResult.PendingUpdate);

        Assert.Equal(5, normalResult.Messages.Count);
        var inboxAfter = store.Get("personal", "INBOX")!;
        Assert.Equal(101u, inboxAfter.UidValidity);
        Assert.Equal(16u, inboxAfter.FirstUid);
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

        // Verify escaping is applied across sender, List-Id, and subject in rendered markdown.
        var t0 = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        var msg = new ScannedMessage(
            "a", "INBOX", 1,
            "bad|sender@example.com",
            "![](https://t)\n<img src=https://t/x>",
            t0,
            null,
            "<list|id>");
        var md = Reporter.RenderMarkdown(Reporter.GroupBySender([msg]), t0, 1);
        Assert.Contains(@"| bad\|sender@example.com | 1 | no | &lt;list\|id&gt; | \!\[\]\(https://t\) &lt;img src=https://t/x&gt; |", md);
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
                  { "name": "personal", "provider": "gmail", "username": "u@gmail.com" },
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
                    { "name": "personal", "provider": "gmail", "username": "a@gmail.com" },
                    { "name": " PERSONAL ", "provider": "gmail", "username": "b@gmail.com" }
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
        private readonly Dictionary<string, string> _entries = new(StringComparer.Ordinal);

        public bool IsAvailable { get; } = isAvailable;

        public string? Get(string accountName) =>
            _entries.TryGetValue(accountName, out var value) ? value : null;

        public void Set(string accountName, string password) =>
            _entries[accountName] = password;

        public bool Delete(string accountName) =>
            _entries.Remove(accountName);
    }

    [Fact]
    public void PasswordResolver_StoreWinsOverEnvVar()
    {
        var store = new FakeCredentialStore();
        store.Set("leo", "from-store");
        var env = new Dictionary<string, string> { ["OTTOZAMPE_PASS_LEO"] = "from-env" };
        var resolver = new PasswordResolver(store, name => env.GetValueOrDefault(name));

        var result = resolver.Resolve("leo");

        Assert.NotNull(result.Resolved);
        Assert.Null(result.ErrorMessage);
        Assert.Equal("from-store", result.Resolved.Password);
        Assert.Equal(PasswordSource.CredentialManager, result.Resolved.Source);
        Assert.Equal("credential manager", result.Resolved.SourceLabel);
    }

    [Fact]
    public void PasswordResolver_FallsBackToEnvVar_WhenStoreEmptyOrUnavailable()
    {
        var env = new Dictionary<string, string> { ["OTTOZAMPE_PASS_LEO"] = "from-env" };

        // Store available, no entry for account -> falls back to env var.
        var emptyStore = new FakeCredentialStore(isAvailable: true);
        var resolver1 = new PasswordResolver(emptyStore, name => env.GetValueOrDefault(name));
        var r1 = resolver1.Resolve("leo");
        Assert.NotNull(r1.Resolved);
        Assert.Equal("from-env", r1.Resolved.Password);
        Assert.Equal(PasswordSource.EnvironmentVariable, r1.Resolved.Source);
        Assert.Equal("env var", r1.Resolved.SourceLabel);

        // Store unavailable (non-Windows) -> ignores store, falls back to env var.
        var unavailableStore = new FakeCredentialStore(isAvailable: false);
        unavailableStore.Set("leo", "ignored");
        var resolver2 = new PasswordResolver(unavailableStore, name => env.GetValueOrDefault(name));
        var r2 = resolver2.Resolve("leo");
        Assert.NotNull(r2.Resolved);
        Assert.Equal("from-env", r2.Resolved.Password);
        Assert.Equal(PasswordSource.EnvironmentVariable, r2.Resolved.Source);
        Assert.False(resolver2.HasStoredPassword("leo"));
    }

    [Fact]
    public void PasswordResolver_NeitherPresent_ReturnsClearErrorNamingBothWays()
    {
        var store = new FakeCredentialStore();
        var resolver = new PasswordResolver(store, _ => null);

        var result = resolver.Resolve("Leo");

        Assert.Null(result.Resolved);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("--set-password leo", result.ErrorMessage);
        Assert.Contains("OTTOZAMPE_PASS_LEO", result.ErrorMessage);
    }

    [Fact]
    public void PasswordResolver_NormalizesAccountName_ForTargetStoreEnvAndDelete()
    {
        Assert.Equal("otto-zampe:leo", PasswordResolver.TargetName("  Leo  "));

        var store = new FakeCredentialStore();
        var env = new Dictionary<string, string>();
        var resolver = new PasswordResolver(store, name => env.GetValueOrDefault(name));

        resolver.StorePassword("  Leo ", "secret123");

        Assert.True(resolver.HasStoredPassword("LEO"));
        var resolved = resolver.Resolve("LeO");
        Assert.NotNull(resolved.Resolved);
        Assert.Equal("secret123", resolved.Resolved.Password);

        Assert.True(resolver.DeletePassword("  LEO  "));
        Assert.False(resolver.DeletePassword("leo"));
        Assert.False(resolver.HasStoredPassword("leo"));

        env["OTTOZAMPE_PASS_LEO"] = "env-secret";
        var fromEnv = resolver.Resolve("  LeO ");
        Assert.NotNull(fromEnv.Resolved);
        Assert.Equal("env-secret", fromEnv.Resolved.Password);
        Assert.Equal(PasswordSource.EnvironmentVariable, fromEnv.Resolved.Source);
    }

    [Fact]
    public void PasswordResolver_StripsSpacesOnStore_AndRejectsEmpty()
    {
        Assert.Equal("abcdefghijklmnop", PasswordResolver.StripSpaces("abcd efgh ijkl mnop"));

        var store = new FakeCredentialStore();
        var resolver = new PasswordResolver(store, _ => null);

        resolver.StorePassword("leo", "abcd efgh ijkl mnop");
        var resolved = resolver.Resolve("leo");
        Assert.NotNull(resolved.Resolved);
        Assert.Equal("abcdefghijklmnop", resolved.Resolved.Password);

        Assert.Throws<ArgumentException>(() => resolver.StorePassword("leo", "   "));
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
        ui.WriteFooter(@"D:\reports\2026-11-27.md", TimeSpan.FromSeconds(12.34));

        var renderedOut = outWriter.ToString();
        Assert.Contains("otto-zampe", renderedOut);
        Assert.Contains("acc[1]", renderedOut);
        Assert.Contains("[red]evil[/]@example.com", renderedOut);
        Assert.Contains("Alert [ urgent [bold]now[/]", renderedOut);
        Assert.Contains("42", renderedOut);
        Assert.Contains("yes", renderedOut);
        Assert.Contains("no", renderedOut);
        Assert.Contains("scanned 40000 of 120000", renderedOut);
        Assert.Contains(@"D:\reports\2026-11-27.md", renderedOut);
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
}
