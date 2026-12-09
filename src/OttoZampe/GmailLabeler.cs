using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;

namespace OttoZampe;

public sealed record LiveMessageMetadata(
    uint Uid,
    ulong? GmailMessageId,
    ulong? GmailThreadId,
    string FromAddress,
    DateTimeOffset? InternalDate,
    MessageFlags Flags,
    IReadOnlyList<string> GmailLabels,
    string Subject = "");

public interface IMessageLabeler : IAsyncDisposable
{
    Task<uint> OpenFolderReadOnlyAsync(string folderName, CancellationToken cancellationToken = default);
    Task<uint> OpenFolderReadWriteAsync(string folderName, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<LiveMessageMetadata>> FetchMetadataAsync(IReadOnlyList<uint> uids, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<uint>> SearchThreadUidsAsync(ulong gmailThreadId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<uint>> SearchMessageIdUidsAsync(ulong gmailMessageId, CancellationToken cancellationToken = default);
    // UID SEARCH UID <minUid>:*; like any IMAP 'N:*' range it may also return the highest UID below minUid.
    Task<IReadOnlyList<uint>> SearchUidsFromAsync(uint minUid, CancellationToken cancellationToken = default);
    Task EnsureLabelExistsAsync(string labelName, CancellationToken cancellationToken = default);
    Task AddLabelAsync(IReadOnlyList<uint> uids, string labelName, CancellationToken cancellationToken = default);
    Task RemoveLabelAsync(IReadOnlyList<uint> uids, string labelName, CancellationToken cancellationToken = default);
}

// Isolates every mailbox write behind IMessageLabeler: only Gmail label folder creation
// and adding/removing OttoZampe/* labels are permitted here.
public sealed class GmailLabeler(AccountConfig account, string password) : IMessageLabeler
{
    private static readonly FetchRequest LiveMetadataFetchRequest = new(
        MessageSummaryItems.UniqueId
        | MessageSummaryItems.GMailMessageId
        | MessageSummaryItems.GMailThreadId
        | MessageSummaryItems.GMailLabels
        | MessageSummaryItems.Flags
        | MessageSummaryItems.InternalDate
        | MessageSummaryItems.Envelope);

    private ImapClient? _client;
    private IMailFolder? _folder;

    public Task<uint> OpenFolderReadOnlyAsync(string folderName, CancellationToken cancellationToken = default) =>
        OpenFolderAsync(folderName, FolderAccess.ReadOnly, cancellationToken);

    public Task<uint> OpenFolderReadWriteAsync(string folderName, CancellationToken cancellationToken = default) =>
        OpenFolderAsync(folderName, FolderAccess.ReadWrite, cancellationToken);

    private async Task<uint> OpenFolderAsync(string folderName, FolderAccess access, CancellationToken cancellationToken)
    {
        var client = await GetConnectedClientAsync(cancellationToken);
        var folder = string.Equals(folderName, "INBOX", StringComparison.OrdinalIgnoreCase)
            ? client.Inbox
            : await client.GetFolderAsync(folderName, cancellationToken);

        await folder.OpenAsync(access, cancellationToken);
        _folder = folder;
        return folder.UidValidity;
    }

    public async Task<IReadOnlyList<LiveMessageMetadata>> FetchMetadataAsync(
        IReadOnlyList<uint> uids,
        CancellationToken cancellationToken = default)
    {
        var folder = RequireOpenFolder();
        if (uids.Count == 0)
            return [];

        var uniqueIds = uids.Select(id => new UniqueId(id)).ToList();
        var summaries = await folder.FetchAsync(uniqueIds, LiveMetadataFetchRequest, cancellationToken);

        var result = new List<LiveMessageMetadata>(summaries.Count);
        foreach (var summary in summaries)
        {
            var mailbox = summary.Envelope?.From?.Mailboxes.FirstOrDefault();
            var fromAddress = mailbox?.Address ?? summary.Envelope?.From?.ToString() ?? "";
            var labels = ImapScanner.NormalizeGmailLabels(summary.GMailLabels) ?? [];

            result.Add(new LiveMessageMetadata(
                Uid: summary.UniqueId.Id,
                GmailMessageId: summary.GMailMessageId,
                GmailThreadId: summary.GMailThreadId,
                FromAddress: fromAddress,
                InternalDate: summary.InternalDate,
                Flags: summary.Flags ?? MessageFlags.None,
                GmailLabels: labels,
                Subject: summary.Envelope?.Subject ?? ""));
        }

        return result;
    }

    public async Task<IReadOnlyList<uint>> SearchThreadUidsAsync(
        ulong gmailThreadId,
        CancellationToken cancellationToken = default)
    {
        var folder = RequireOpenFolder();
        var matched = await folder.SearchAsync(SearchQuery.GMailThreadId(gmailThreadId), cancellationToken);
        return matched.Select(u => u.Id).ToList();
    }

    public async Task<IReadOnlyList<uint>> SearchMessageIdUidsAsync(
        ulong gmailMessageId,
        CancellationToken cancellationToken = default)
    {
        var folder = RequireOpenFolder();
        var matched = await folder.SearchAsync(SearchQuery.GMailMessageId(gmailMessageId), cancellationToken);
        return matched.Select(u => u.Id).ToList();
    }

    public async Task<IReadOnlyList<uint>> SearchUidsFromAsync(
        uint minUid,
        CancellationToken cancellationToken = default)
    {
        var folder = RequireOpenFolder();
        var range = new UniqueIdRange(new UniqueId(Math.Max(minUid, 1u)), UniqueId.MaxValue);
        var matched = await folder.SearchAsync(SearchQuery.Uids(range), cancellationToken);
        return matched.Select(u => u.Id).ToList();
    }

    public async Task EnsureLabelExistsAsync(string labelName, CancellationToken cancellationToken = default)
    {
        ValidateToolLabelName(labelName);
        var client = await GetConnectedClientAsync(cancellationToken);

        var personalNs = client.PersonalNamespaces.Count > 0
            ? client.PersonalNamespaces[0]
            : throw new InvalidOperationException("IMAP server did not advertise a personal namespace.");

        var current = client.GetFolder(personalNs)
            ?? throw new InvalidOperationException("IMAP server returned null personal namespace folder.");
        var segments = labelName.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
            throw new ArgumentException("Label name cannot be empty.", nameof(labelName));

        // Walk segment by segment because ImapFolder.CreateAsync rejects directory separators in a single name;
        // MailKit encodes folder names to modified UTF-7 (or UTF-8 with UTF8=ACCEPT) automatically.
        foreach (var segment in segments)
        {
            try
            {
                current = await current.GetSubfolderAsync(segment, cancellationToken)
                    ?? throw new FolderNotFoundException(segment);
            }
            catch (FolderNotFoundException)
            {
                current = await current.CreateAsync(segment, isMessageFolder: true, cancellationToken)
                    ?? throw new InvalidOperationException($"IMAP server returned null after creating label folder '{segment}'.");
            }
        }
    }

    public async Task AddLabelAsync(
        IReadOnlyList<uint> uids,
        string labelName,
        CancellationToken cancellationToken = default)
    {
        ValidateToolLabelName(labelName);
        var folder = RequireOpenFolder();
        if (uids.Count == 0)
            return;

        var uniqueIds = uids.Select(id => new UniqueId(id)).ToList();
        // MailKit handles modified UTF-7 label encoding internally in AddLabelsAsync.
        await folder.AddLabelsAsync(uniqueIds, [labelName], silent: true, cancellationToken);
    }

    public async Task RemoveLabelAsync(
        IReadOnlyList<uint> uids,
        string labelName,
        CancellationToken cancellationToken = default)
    {
        ValidateToolLabelName(labelName);
        var folder = RequireOpenFolder();
        if (uids.Count == 0)
            return;

        var uniqueIds = uids.Select(id => new UniqueId(id)).ToList();
        await folder.RemoveLabelsAsync(uniqueIds, [labelName], silent: true, cancellationToken);
    }

    private async Task<ImapClient> GetConnectedClientAsync(CancellationToken cancellationToken)
    {
        if (_client is not null && _client.IsConnected && _client.IsAuthenticated)
            return _client;

        var endpoint = ConfigLoader.ResolveEndpoint(account);
        var client = new ImapClient();
        try
        {
            var socketOptions = ImapScanner.ResolveSocketOptions(endpoint.UseSsl);
            await client.ConnectAsync(endpoint.Host, endpoint.Port, socketOptions, cancellationToken);
            await client.AuthenticateAsync(account.Username, password, cancellationToken);

            if (!client.Capabilities.Contains(ImapCapability.GMailExt1))
            {
                throw new InvalidOperationException(
                    $"Server {endpoint.Host}:{endpoint.Port} for account '{account.Name}' does not advertise Gmail X-GM-EXT-1 support.");
            }

            _client = client;
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private IMailFolder RequireOpenFolder() =>
        _folder ?? throw new InvalidOperationException("Target folder is not open.");

    private static void ValidateToolLabelName(string labelName)
    {
        if (string.IsNullOrWhiteSpace(labelName) || !CleanupGate.IsToolLabel(labelName) || !labelName.Contains('/'))
        {
            throw new ArgumentException(
                $"Refusing to operate on non-OttoZampe label '{labelName}'. Expected 'OttoZampe/...'.",
                nameof(labelName));
        }
    }

    public async ValueTask DisposeAsync()
    {
        _folder = null;
        if (_client is not null)
        {
            var client = _client;
            _client = null;
            if (client.IsConnected)
            {
                try
                {
                    await client.DisconnectAsync(true);
                }
                catch
                {
                }
            }
            client.Dispose();
        }
    }
}
