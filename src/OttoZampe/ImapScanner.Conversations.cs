namespace OttoZampe;

public static partial class ImapScanner
{
    public static bool HasListSignal(ScannedMessage message) =>
        HasHeaderValue(message.ListId) || HasHeaderValue(message.ListUnsubscribe);

    // Scan-time conversation rule (paired with DatabaseQuery.IsConversation, StateStore.PropagateConversationThreads, CleanupPlanner.PlanAccount); uses raw References and excludes junk folders for own-sent mail.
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

    internal static (List<ScannedMessage> Kept, int SkippedCount) FilterConversations(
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
}
