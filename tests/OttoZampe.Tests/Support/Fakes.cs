using MailKit;
using OttoZampe;

namespace OttoZampe.Tests;

internal sealed class FakeCredentialStore(bool isAvailable = true) : ICredentialStore
{
    private readonly Dictionary<string, StoredCredential> _entries = new(StringComparer.Ordinal);
    public bool IsAvailable { get; } = isAvailable;
    public StoredCredential? Get(string accountName) => _entries.TryGetValue(accountName, out var v) ? v : null;
    public void Set(string accountName, string password, string? binding = null) => _entries[accountName] = new StoredCredential(password, binding);
    public bool Delete(string accountName) => _entries.Remove(accountName);
}

internal sealed class FakeMessageLabeler : IMessageLabeler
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

internal sealed class RecordingScanReporter : IScanReporter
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

internal sealed class FakeFolderClient(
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
