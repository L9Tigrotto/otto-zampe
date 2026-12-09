using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;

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

public static class ImapScanner
{
    public const int BatchSize = 200;

    private static readonly string[] HeaderNames =
    [
        "List-Unsubscribe",
        "List-Id",
        "In-Reply-To",
        "References"
    ];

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

    public static FetchRequest BuildFetchRequest(bool includeGmailExtensions)
    {
        var items = MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope;
        if (includeGmailExtensions)
            items |= MessageSummaryItems.GMailMessageId | MessageSummaryItems.GMailThreadId | MessageSummaryItems.GMailLabels;
        return new FetchRequest(items, HeaderNames);
    }

    // Decodes RFC 3501 modified UTF-7 (&...- and &-); leaves plain ASCII and already-decoded Unicode intact.
    public static string DecodeImapUtf7(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains('&'))
            return value;

        var sb = new StringBuilder(value.Length);
        int i = 0;
        while (i < value.Length)
        {
            if (value[i] != '&')
            {
                sb.Append(value[i++]);
                continue;
            }

            int dash = value.IndexOf('-', i + 1);
            if (dash < 0)
            {
                sb.Append(value[i++]);
                continue;
            }

            if (dash == i + 1)
            {
                sb.Append('&');
                i = dash + 1;
                continue;
            }

            if (TryDecodeModifiedBase64Utf16Be(value.AsSpan(i + 1, dash - i - 1), out var decoded))
            {
                sb.Append(decoded);
                i = dash + 1;
            }
            else
            {
                sb.Append(value[i++]);
            }
        }

        return sb.ToString();
    }

    private static bool TryDecodeModifiedBase64Utf16Be(ReadOnlySpan<char> encoded, out string decoded)
    {
        decoded = "";
        if (encoded.Length == 0)
            return false;

        int maxBytes = (encoded.Length * 6) / 8;
        if (maxBytes < 2 || (maxBytes % 2) != 0)
            return false;

        var bytes = new byte[maxBytes];
        int bitBuffer = 0;
        int bitCount = 0;
        int byteIndex = 0;

        foreach (char ch in encoded)
        {
            int sextet = ch switch
            {
                >= 'A' and <= 'Z' => ch - 'A',
                >= 'a' and <= 'z' => ch - 'a' + 26,
                >= '0' and <= '9' => ch - '0' + 52,
                '+' => 62,
                ',' => 63,
                _ => -1
            };

            if (sextet < 0)
                return false;

            bitBuffer = (bitBuffer << 6) | sextet;
            bitCount += 6;

            if (bitCount >= 8)
            {
                bitCount -= 8;
                bytes[byteIndex++] = (byte)((bitBuffer >> bitCount) & 0xFF);
                bitBuffer &= (1 << bitCount) - 1;
            }
        }

        // RFC 3501 requires unused trailing pad bits to be zero and complete UTF-16 code units.
        if (bitBuffer != 0 || byteIndex == 0 || (byteIndex % 2) != 0)
            return false;

        decoded = Encoding.BigEndianUnicode.GetString(bytes, 0, byteIndex);
        return true;
    }

    public static IReadOnlyList<string>? NormalizeGmailLabels(IEnumerable<string>? rawLabels)
    {
        if (rawLabels is null)
            return null;

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in rawLabels)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var decoded = DecodeImapUtf7(raw.Trim());
            if (decoded.Length > 0 && seen.Add(decoded))
                result.Add(decoded);
        }

        return result;
    }

    public static bool IsGmailHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        var trimmed = host.Trim();
        return string.Equals(trimmed, "imap.gmail.com", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".gmail.com", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsGmailAccount(AccountConfig account)
    {
        if (string.Equals(account.Provider.Trim(), "gmail", StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            return IsGmailHost(ConfigLoader.ResolveEndpoint(account).Host);
        }
        catch
        {
            return false;
        }
    }

    public static bool HasRedundantGmailInboxAndAll(AccountConfig account)
    {
        if (!IsGmailAccount(account))
            return false;

        var folders = account.Folders ?? ["INBOX"];
        var hasInbox = folders.Any(f => string.Equals(f.Trim(), "inbox", StringComparison.OrdinalIgnoreCase));
        var hasAll = folders.Any(f => string.Equals(f.Trim(), "all", StringComparison.OrdinalIgnoreCase));
        return hasInbox && hasAll;
    }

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

    public static bool HasHeaderValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        foreach (var ch in value)
        {
            if (!char.IsWhiteSpace(ch) && !char.IsControl(ch))
                return true;
        }

        return false;
    }

    public static string ExtractEmailAddress(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        var cleaned = NormalizeHeaderValue(raw);
        if (cleaned.Length == 0)
            return "";

        var lt = cleaned.LastIndexOf('<');
        if (lt >= 0)
        {
            var gt = cleaned.IndexOf('>', lt + 1);
            if (gt > lt + 1)
            {
                var inside = cleaned.Substring(lt + 1, gt - lt - 1).Trim();
                if (inside.Contains('@'))
                    return inside;
            }
        }

        return cleaned.Trim('<', '>', '"', '\'', ' ');
    }

    public static bool HasListSignal(ScannedMessage message) =>
        HasHeaderValue(message.ListId) || HasHeaderValue(message.ListUnsubscribe);

    public static List<ScannedMessage> ClassifyConversations(
        IReadOnlyList<ScannedMessage> messages,
        IReadOnlyCollection<string> ownerAddresses)
    {
        if (messages.Count == 0)
            return [];

        var owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var addr in ownerAddresses)
        {
            var extracted = ExtractEmailAddress(addr);
            if (extracted.Length > 0)
                owners.Add(extracted);
        }

        var directFlags = new bool[messages.Count];
        var listFlags = new bool[messages.Count];
        var conversationThreads = new HashSet<ulong>();

        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            var isList = HasListSignal(m);
            listFlags[i] = isList;
            if (isList)
                continue;

            var isTrustedOwnSent = !m.IsJunkFolder && IsOwnSent(m, owners);
            var isDirect = HasHeaderValue(m.InReplyTo)
                || HasHeaderValue(m.References)
                || isTrustedOwnSent;

            directFlags[i] = isDirect;
            if (isDirect && m.GmailThreadId is ulong threadId && threadId != 0)
                conversationThreads.Add(threadId);
        }

        var classified = new List<ScannedMessage>(messages.Count);
        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            var isConversation = !listFlags[i]
                && (directFlags[i]
                    || (m.GmailThreadId is ulong tid && tid != 0 && conversationThreads.Contains(tid)));
            classified.Add(m.IsConversation == isConversation ? m : m with { IsConversation = isConversation });
        }

        return classified;
    }

    public static (List<ScannedMessage> Kept, int SkippedCount) FilterClassifiedConversations(
        IReadOnlyList<ScannedMessage> classified,
        bool includeConversations)
    {
        if (includeConversations || classified.Count == 0)
            return (classified.ToList(), 0);

        var kept = new List<ScannedMessage>(classified.Count);
        var skipped = 0;

        foreach (var m in classified)
        {
            if (m.IsConversation)
                skipped++;
            else
                kept.Add(m);
        }

        return (kept, skipped);
    }

    public static (List<ScannedMessage> Kept, int SkippedCount) FilterConversations(
        IReadOnlyList<ScannedMessage> messages,
        IReadOnlyCollection<string> ownerAddresses,
        bool includeConversations) =>
        includeConversations || messages.Count == 0
            ? (messages.ToList(), 0)
            : FilterClassifiedConversations(ClassifyConversations(messages, ownerAddresses), includeConversations: false);

    private static bool IsOwnSent(ScannedMessage message, HashSet<string> ownerAddresses)
    {
        if (ownerAddresses.Count == 0)
            return false;

        var from = ExtractEmailAddress(message.FromAddress);
        return from.Length > 0 && ownerAddresses.Contains(from);
    }

    public static string NormalizeHeaderValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";

        var chars = new char[value.Length];
        int len = 0;
        foreach (var ch in value)
        {
            if (!char.IsControl(ch))
                chars[len++] = ch;
        }

        return new string(chars, 0, len).Trim();
    }

    public static SecureSocketOptions ResolveSocketOptions(bool useSsl) =>
        useSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;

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

    public static string FormatImapErrorMessage(string accountName, Exception ex)
    {
        if (ex is AuthenticationException)
            return $"{ex.Message} Check the app password (--set-password {accountName}) and that IMAP is enabled in Gmail.";
        return ex.Message;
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
            account.Folders ?? ["INBOX"],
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
                        return summaries.Select(summary =>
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
                                account.Name,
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
                                UidValidity: folder.UidValidity,
                                GmailLabels: gmailLabels,
                                IsJunkFolder: isJunkFolder);
                        }).ToList();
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

    public static IReadOnlyList<string> GetOwnerAddresses(AccountConfig account)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(account.Username))
            list.Add(account.Username.Trim());
        if (account.Aliases is { Length: > 0 })
        {
            foreach (var alias in account.Aliases)
            {
                if (!string.IsNullOrWhiteSpace(alias))
                    list.Add(alias.Trim());
            }
        }
        return list;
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
            var folders = account.Folders ?? ["INBOX"];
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
        var reportFolder = reporterFolderName ?? folderName;
        var results = new List<ScannedMessage>();
        var stored = state.Get(accountName, folderName);
        PendingStateUpdate? pendingUpdate = null;

        if (stored is not null && stored.UidValidity != uidValidity)
        {
            pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, 0, 0, 0, IsReset: true, SpecialUse: specialUse);
            stored = new FolderState(uidValidity, 0, 0, 0, specialUse);
            log.WriteLine($"[{accountName}/{folderName}] UIDVALIDITY changed (now {uidValidity}); reset first_uid and last_uid.");
            reporter?.ReportStatus(accountName, reportFolder, $"UIDVALIDITY changed (now {uidValidity}); reset");
        }

        if (folderCount == 0)
        {
            if (stored is null)
                pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, 0, 0, 0, IsReset: true, SpecialUse: specialUse);

            log.WriteLine(options.Backfill
                ? $"[{accountName}/{folderName}] Folder is empty (fully covered)."
                : $"[{accountName}/{folderName}] Folder is empty.");
            reporter?.ReportFolderFinished(accountName, reportFolder, options.Backfill ? "empty, fully covered" : "empty");
            return new FolderScanResult(results, new FolderProgress(accountName, folderName, 0, 0), pendingUpdate);
        }

        bool hasScannedRange = stored is not null && stored.FirstUid > 0 && stored.LastUid > 0;

        if (options.Backfill && hasScannedRange)
        {
            if (stored!.FirstUid <= 1)
            {
                log.WriteLine($"[{accountName}/{folderName}] Folder is fully covered (no older messages below UID {stored.FirstUid}).");
                reporter?.ReportFolderFinished(accountName, reportFolder, "fully covered");
                return new FolderScanResult(results, BuildProgress(accountName, folderName, stored, folderCount), pendingUpdate);
            }

            reporter?.ReportStatus(accountName, reportFolder, "searching");
            var matched = await searchUidsAsync(1, stored.FirstUid - 1, cancellationToken);
            // Filter client-side because IMAP UID range responses can include out-of-range edge UIDs.
            var olderUids = matched
                .Where(uid => uid > 0 && uid < stored.FirstUid)
                .Distinct()
                .OrderByDescending(uid => uid)
                .ToList();

            if (olderUids.Count == 0)
            {
                // Nothing exists below first_uid (lowest UIDs were deleted): record coverage down to UID 1 so --plan sees a complete backfill.
                log.WriteLine($"[{accountName}/{folderName}] Folder is fully covered (no older messages below UID {stored.FirstUid}).");
                reporter?.ReportFolderFinished(accountName, reportFolder, "fully covered");
                pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, 1, stored.LastUid, 0, SpecialUse: specialUse);
                return new FolderScanResult(results, BuildProgress(accountName, folderName, stored, folderCount), pendingUpdate);
            }

            bool reachesStart = olderUids.Count <= options.BackfillSize;
            var toScan = reachesStart
                ? olderUids
                : olderUids.Take(options.BackfillSize).ToList();

            log.WriteLine(reachesStart
                ? $"[{accountName}/{folderName}] Backfill: scanning remaining {toScan.Count} older message(s)..."
                : $"[{accountName}/{folderName}] Backfill: found {olderUids.Count} older message(s); scanning newest {toScan.Count}...");

            var (minUid, maxUid, fetchedCount, backfillFailure) = await FetchInBatchesAsync(
                accountName, folderName, reportFolder, uidValidity, toScan, fetchBatchAsync, results, log, "Backfill progress", reporter, cancellationToken);

            if (backfillFailure is null)
            {
                if (reachesStart)
                {
                    log.WriteLine($"[{accountName}/{folderName}] Folder is fully covered.");
                    minUid = 1; // every UID below first_uid was fetched; UIDs never reappear lower, so coverage reaches UID 1
                }

                reporter?.ReportFolderFinished(accountName, reportFolder, reachesStart ? "fully covered" : null);
            }

            pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, minUid, maxUid, fetchedCount, SpecialUse: specialUse);
            var nextBackfillState = StateStore.ComputeNextState(stored, uidValidity, minUid, maxUid, fetchedCount);
            return new FolderScanResult(results, BuildProgress(accountName, folderName, nextBackfillState, folderCount), pendingUpdate, Failure: backfillFailure);
        }

        // First run (normal mode or --backfill when folder has no prior state)
        if (!hasScannedRange)
        {
            reporter?.ReportStatus(accountName, reportFolder, "searching");
            var matched = await searchUidsAsync(1, uint.MaxValue, cancellationToken);
            var allUids = matched
                .Where(uid => uid > 0)
                .Distinct()
                .OrderBy(uid => uid)
                .ToList();

            if (allUids.Count == 0)
            {
                if (stored is null)
                    pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, 0, 0, 0, IsReset: true, SpecialUse: specialUse);
                log.WriteLine($"[{accountName}/{folderName}] No messages found.");
                reporter?.ReportFolderFinished(accountName, reportFolder, "no messages");
                return new FolderScanResult(results, new FolderProgress(accountName, folderName, 0, folderCount), pendingUpdate);
            }

            var firstRunLimit = options.Backfill
                ? Math.Max(options.Limit, options.BackfillSize)
                : options.Limit;

            List<uint> toScan;
            bool reachesStart = allUids.Count <= firstRunLimit;
            if (!reachesStart)
            {
                log.WriteLine($"[{accountName}/{folderName}] First run: found {allUids.Count} message(s); limiting to {firstRunLimit} most recent.");
                toScan = allUids.Skip(allUids.Count - firstRunLimit).Reverse().ToList();
            }
            else
            {
                log.WriteLine($"[{accountName}/{folderName}] First run: fetching headers for {allUids.Count} message(s)...");
                toScan = allUids.AsEnumerable().Reverse().ToList();
            }

            // Descending order on first run keeps [first_uid, last_uid] contiguous at the newest end if interrupted.
            var (minUid, maxUid, fetchedCount, firstRunFailure) = await FetchInBatchesAsync(
                accountName, folderName, reportFolder, uidValidity, toScan, fetchBatchAsync, results, log, "Progress", reporter, cancellationToken);

            if (firstRunFailure is null)
            {
                if (options.Backfill && reachesStart)
                    log.WriteLine($"[{accountName}/{folderName}] Folder is fully covered.");
                if (reachesStart)
                    minUid = 1; // the whole folder was fetched, so coverage reaches UID 1 even if the lowest UIDs were deleted

                reporter?.ReportFolderFinished(accountName, reportFolder, options.Backfill && reachesStart ? "fully covered" : null);
            }

            pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, minUid, maxUid, fetchedCount, SpecialUse: specialUse);
            var nextFirstState = StateStore.ComputeNextState(stored, uidValidity, minUid, maxUid, fetchedCount);
            return new FolderScanResult(results, BuildProgress(accountName, folderName, nextFirstState, folderCount), pendingUpdate, Failure: firstRunFailure);
        }

        List<uint> newUids = [];
        if (stored!.LastUid < uint.MaxValue)
        {
            reporter?.ReportStatus(accountName, reportFolder, "searching");
            var matched = await searchUidsAsync(stored.LastUid + 1, uint.MaxValue, cancellationToken);
            // Filter client-side because IMAP UID ranges like N:* still return the highest UID when N > max.
            newUids = matched
                .Where(uid => uid > stored.LastUid)
                .Distinct()
                .OrderBy(uid => uid)
                .ToList();
        }

        var removedUids = await FindRemovedUidsAsync(accountName, folderName, uidValidity, folderCount - newUids.Count, stored.LastUid, searchUidsAsync, state, log, cancellationToken);
        // Short notes: the live view's status column cuts off after about 15 characters.
        var removedNote = removedUids is null ? "prune skipped"
            : removedUids.Count > 0 ? $"removed {removedUids.Count}" : null;
        removedUids ??= [];

        if (newUids.Count == 0)
        {
            log.WriteLine($"[{accountName}/{folderName}] No new messages.");
            reporter?.ReportFolderFinished(accountName, reportFolder, removedNote ?? "no new messages");
            if (removedUids.Count > 0)
                pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, 0, 0, 0, SpecialUse: specialUse, RemovedUids: removedUids);
            return new FolderScanResult(results, BuildProgress(accountName, folderName, stored, folderCount), pendingUpdate);
        }

        log.WriteLine($"[{accountName}/{folderName}] Fetching headers for {newUids.Count} new message(s)...");

        // Ascending order after first run ensures last_uid advances without gaps even if interrupted.
        var (newMinUid, newMaxUid, newFetchedCount, normalFailure) = await FetchInBatchesAsync(
            accountName, folderName, reportFolder, uidValidity, newUids, fetchBatchAsync, results, log, "Progress", reporter, cancellationToken);

        if (normalFailure is null)
            reporter?.ReportFolderFinished(accountName, reportFolder, removedNote);

        // Skip pruning on partial fetch failure so deleted rows are only pruned on a clean folder scan.
        pendingUpdate = new PendingStateUpdate(accountName, folderName, uidValidity, newMinUid, newMaxUid, newFetchedCount, SpecialUse: specialUse,
            RemovedUids: normalFailure is null && removedUids.Count > 0 ? removedUids : null);
        var nextNormalState = StateStore.ComputeNextState(stored, uidValidity, newMinUid, newMaxUid, newFetchedCount);
        return new FolderScanResult(results, BuildProgress(accountName, folderName, nextNormalState, folderCount), pendingUpdate, Failure: normalFailure);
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
        var live = (await searchUidsAsync(1, lastUid, cancellationToken))
            .Where(uid => uid > 0 && uid <= lastUid)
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
