using MailKit;
using MailKit.Net.Imap;

namespace OttoZampe;

public interface IImapFolderClient
{
    bool SupportsSpecialUse { get; }
    string InboxFullName { get; }
    string? TryGetSpecialFolderFullName(SpecialFolder specialFolder);
    Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(CancellationToken cancellationToken = default);
}

public sealed class MailKitFolderClient(ImapClient client, bool includeMessageCounts = true) : IImapFolderClient
{
    private IReadOnlyList<FolderEntry>? _cachedFolders;

    public bool SupportsSpecialUse =>
        client.Capabilities.Contains(ImapCapability.SpecialUse)
        || client.Capabilities.Contains(ImapCapability.XList);

    public string InboxFullName => client.Inbox?.FullName ?? "INBOX";

    public string? TryGetSpecialFolderFullName(SpecialFolder specialFolder)
    {
        if (!SupportsSpecialUse)
            return null;

        try
        {
            var folder = client.GetFolder(specialFolder);
            if (folder is null
                || folder.Attributes.HasFlag(FolderAttributes.NonExistent)
                || folder.Attributes.HasFlag(FolderAttributes.NoSelect))
                return null;

            return folder.FullName;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<FolderEntry>> ListFoldersAsync(CancellationToken cancellationToken = default)
    {
        if (_cachedFolders is not null)
            return _cachedFolders;

        var statusItems = includeMessageCounts ? StatusItems.Count : StatusItems.None;
        var result = new List<FolderEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ns in client.PersonalNamespaces)
        {
            var folders = await client.GetFoldersAsync(ns, statusItems, subscribedOnly: false, cancellationToken);
            foreach (var folder in folders)
            {
                if (folder.Attributes.HasFlag(FolderAttributes.NonExistent)
                    || folder.Attributes.HasFlag(FolderAttributes.NoSelect))
                    continue;
                if (!seen.Add(folder.FullName))
                    continue;
                result.Add(new FolderEntry(folder.FullName, folder.Attributes, folder.Count));
            }
        }

        if (client.Inbox is not null && !seen.Contains(client.Inbox.FullName))
        {
            if (includeMessageCounts)
                await client.Inbox.StatusAsync(StatusItems.Count, cancellationToken);
            result.Insert(0, new FolderEntry(client.Inbox.FullName, client.Inbox.Attributes, client.Inbox.Count));
        }

        _cachedFolders = result;
        return result;
    }
}

public static partial class ImapScanner
{
    private static readonly (FolderAttributes Attribute, string Label)[] SpecialUseRoles =
    [
        (FolderAttributes.All, "All"),
        (FolderAttributes.Sent, "Sent"),
        (FolderAttributes.Trash, "Trash"),
        (FolderAttributes.Junk, "Junk"),
        (FolderAttributes.Drafts, "Drafts"),
        (FolderAttributes.Archive, "Archive"),
        (FolderAttributes.Flagged, "Flagged"),
        (FolderAttributes.Important, "Important")
    ];

    public static bool TryMapSpecialUseKeyword(
        string folderName,
        out SpecialFolder specialFolder,
        out FolderAttributes attribute)
    {
        switch (folderName.Trim().ToLowerInvariant())
        {
            case "all":
                specialFolder = SpecialFolder.All;
                attribute = FolderAttributes.All;
                return true;
            case "spam":
                specialFolder = SpecialFolder.Junk;
                attribute = FolderAttributes.Junk;
                return true;
            case "trash":
                specialFolder = SpecialFolder.Trash;
                attribute = FolderAttributes.Trash;
                return true;
            case "sent":
                specialFolder = SpecialFolder.Sent;
                attribute = FolderAttributes.Sent;
                return true;
            case "drafts":
                specialFolder = SpecialFolder.Drafts;
                attribute = FolderAttributes.Drafts;
                return true;
            case "archive":
                specialFolder = SpecialFolder.Archive;
                attribute = FolderAttributes.Archive;
                return true;
            case "important":
                specialFolder = SpecialFolder.Important;
                attribute = FolderAttributes.Important;
                return true;
            case "flagged":
                specialFolder = SpecialFolder.Flagged;
                attribute = FolderAttributes.Flagged;
                return true;
            default:
                specialFolder = default;
                attribute = FolderAttributes.None;
                return false;
        }
    }

    public static string FormatSpecialUseRole(FolderAttributes attributes)
    {
        List<string>? roles = null;
        foreach (var (attr, label) in SpecialUseRoles)
        {
            if (attributes.HasFlag(attr))
            {
                roles ??= [];
                roles.Add(label);
            }
        }

        return roles is { Count: > 0 } ? string.Join(", ", roles) : "none";
    }

    public static async Task<string> ResolveFolderNameAsync(
        string configuredFolder,
        IImapFolderClient folderClient,
        CancellationToken cancellationToken = default)
    {
        var trimmed = configuredFolder.Trim();
        if (string.Equals(trimmed, "inbox", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrWhiteSpace(folderClient.InboxFullName) ? "INBOX" : folderClient.InboxFullName;

        if (!TryMapSpecialUseKeyword(trimmed, out var specialFolder, out var attribute))
            return trimmed;

        if (folderClient.SupportsSpecialUse)
        {
            var direct = folderClient.TryGetSpecialFolderFullName(specialFolder);
            if (!string.IsNullOrWhiteSpace(direct))
                return direct;
        }

        var folders = await folderClient.ListFoldersAsync(cancellationToken);
        var match = folders.FirstOrDefault(f =>
            f.Attributes.HasFlag(attribute)
            && !f.Attributes.HasFlag(FolderAttributes.NonExistent)
            && !f.Attributes.HasFlag(FolderAttributes.NoSelect));

        if (match is not null)
            return match.FullName;

        throw new InvalidOperationException(
            $"Could not resolve folder keyword '{trimmed}' (special-use {specialFolder}) on this server.");
    }

    public static async Task<IReadOnlyList<FolderEntry>> ListAccountFoldersAsync(
        AccountConfig account,
        string password,
        CancellationToken cancellationToken = default)
    {
        var endpoint = ConfigLoader.ResolveEndpoint(account);
        using var client = new ImapClient();
        var socketOptions = ResolveSocketOptions(endpoint.UseSsl);

        await client.ConnectAsync(endpoint.Host, endpoint.Port, socketOptions, cancellationToken);
        await client.AuthenticateAsync(account.Username, password, cancellationToken);

        try
        {
            var folderClient = new MailKitFolderClient(client, includeMessageCounts: true);
            return await folderClient.ListFoldersAsync(cancellationToken);
        }
        finally
        {
            if (client.IsConnected)
            {
                try
                {
                    await client.DisconnectAsync(true, cancellationToken);
                }
                catch
                {
                }
            }
        }
    }

    public static async Task<MultiAccountFoldersResult> ListFoldersForAccountsAsync(
        IReadOnlyList<AccountConfig> accounts,
        Func<AccountConfig, CancellationToken, Task<IReadOnlyList<FolderEntry>>> listSingleAccountAsync,
        int maxDegreeOfParallelism,
        CancellationToken cancellationToken = default)
    {
        if (maxDegreeOfParallelism < 1)
            throw new ArgumentOutOfRangeException(nameof(maxDegreeOfParallelism), "Parallelism must be at least 1.");

        var slots = new (AccountFoldersResult? Result, ScanError? Error)[accounts.Count];
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegreeOfParallelism,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(Enumerable.Range(0, accounts.Count), parallelOptions, async (index, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var account = accounts[index];
            try
            {
                var folders = await listSingleAccountAsync(account, ct);
                slots[index] = (new AccountFoldersResult(account.Name, folders), null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                slots[index] = (null, new ScanError(account.Name, FormatImapErrorMessage(account.Name, ex), ex));
            }
        });

        cancellationToken.ThrowIfCancellationRequested();

        var results = new List<AccountFoldersResult>();
        var errors = new List<ScanError>();
        foreach (var (result, error) in slots)
        {
            if (result is not null)
                results.Add(result);
            if (error is not null)
                errors.Add(error);
        }

        return new MultiAccountFoldersResult(results, errors, errors.Count > 0);
    }
}
