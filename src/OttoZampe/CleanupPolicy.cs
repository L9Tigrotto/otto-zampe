using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OttoZampe;

public sealed record CleanupPolicy(
    [property: JsonPropertyName("min_age_days")] int MinAgeDays,
    [property: JsonPropertyName("min_sender_messages")] int MinSenderMessages,
    [property: JsonPropertyName("min_unsubscribe_share")] double MinUnsubscribeShare,
    [property: JsonPropertyName("max_important_share")] double MaxImportantShare,
    [property: JsonPropertyName("max_conversation_messages")] int MaxConversationMessages,
    [property: JsonPropertyName("max_transactional_messages")] int MaxTransactionalMessages,
    [property: JsonPropertyName("protected_domains")] IReadOnlyList<string> ProtectedDomains,
    [property: JsonPropertyName("protected_senders")] IReadOnlyList<string> ProtectedSenders)
{
    public const string PolicyFileName = "cleanup-policy.json";
    public const int DefaultMinAgeDays = 30;
    public const int DefaultMinSenderMessages = 5;
    public const double DefaultMinUnsubscribeShare = 0.80;
    public const double DefaultMaxImportantShare = 0.10;
    public const int DefaultMaxConversationMessages = 0;
    public const int DefaultMaxTransactionalMessages = 0;

    private static readonly IdnMapping DomainIdnMapping = new();

    private static readonly HashSet<string> KnownKeys = new(StringComparer.Ordinal)
    {
        "min_age_days",
        "min_sender_messages",
        "min_unsubscribe_share",
        "max_important_share",
        "max_conversation_messages",
        "max_transactional_messages",
        "protected_domains",
        "protected_senders"
    };

    // Short TLD-only rules matched on label boundaries (.gov / .edu) so normal words like "governor" are not false-matched.
    private static readonly HashSet<string> LabelSuffixOnlyEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        "gov",
        "edu"
    };

    public static readonly IReadOnlyList<string> DefaultProtectedDomains =
    [
        "gov",
        "gov.it",
        "edu",
        "edu.it",
        "unipi.it",
        "inps.it",
        "agenziaentrate.gov.it",
        "poste.it",
        "paypal.com",
        "paypal.it",
        "stripe.com",
        "revolut.com",
        "wise.com",
        "intesasanpaolo.com",
        "ubibanca.it",
        "accounts.google.com",
        "google.com",
        "steampowered.com",
        "bank",
        "banca",
        "bnl",
        "unicredit",
        "fineco"
    ];

    public static readonly CleanupPolicy Default = new(
        MinAgeDays: DefaultMinAgeDays,
        MinSenderMessages: DefaultMinSenderMessages,
        MinUnsubscribeShare: DefaultMinUnsubscribeShare,
        MaxImportantShare: DefaultMaxImportantShare,
        MaxConversationMessages: DefaultMaxConversationMessages,
        MaxTransactionalMessages: DefaultMaxTransactionalMessages,
        ProtectedDomains: DefaultProtectedDomains,
        ProtectedSenders: []);

    public static string ResolvePolicyPath(string configPath)
    {
        var configDir = Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? Environment.CurrentDirectory;
        return Path.Combine(configDir, PolicyFileName);
    }

    public static CleanupPolicy LoadOrDefault(string policyPath)
    {
        if (!File.Exists(policyPath))
            return Default;

        var json = File.ReadAllText(policyPath);
        try
        {
            return Parse(json);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException($"Invalid cleanup policy '{policyPath}': {ex.Message}", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Invalid cleanup policy '{policyPath}': {ex.Message}", ex);
        }
    }

    public static CleanupPolicy Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("Policy JSON cannot be empty.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Malformed JSON: {ex.Message}", ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Policy root must be a JSON object.");

            int minAgeDays = DefaultMinAgeDays;
            int minSenderMessages = DefaultMinSenderMessages;
            double minUnsubscribeShare = DefaultMinUnsubscribeShare;
            double maxImportantShare = DefaultMaxImportantShare;
            int maxConversationMessages = DefaultMaxConversationMessages;
            int maxTransactionalMessages = DefaultMaxTransactionalMessages;
            IReadOnlyList<string> protectedDomains = DefaultProtectedDomains;
            IReadOnlyList<string> protectedSenders = [];

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!KnownKeys.Contains(prop.Name))
                    throw new InvalidOperationException($"Unknown policy key '{prop.Name}'.");

                switch (prop.Name)
                {
                    case "min_age_days":
                        minAgeDays = ReadInt(prop, minValue: 1);
                        break;
                    case "min_sender_messages":
                        minSenderMessages = ReadInt(prop, minValue: 1);
                        break;
                    case "min_unsubscribe_share":
                        minUnsubscribeShare = ReadShare(prop);
                        break;
                    case "max_important_share":
                        maxImportantShare = ReadShare(prop);
                        break;
                    case "max_conversation_messages":
                        maxConversationMessages = ReadInt(prop, minValue: 0);
                        break;
                    case "max_transactional_messages":
                        maxTransactionalMessages = ReadInt(prop, minValue: 0);
                        break;
                    case "protected_domains":
                        protectedDomains = ReadDomainList(prop);
                        break;
                    case "protected_senders":
                        protectedSenders = ReadSenderList(prop);
                        break;
                }
            }

            return new CleanupPolicy(
                MinAgeDays: minAgeDays,
                MinSenderMessages: minSenderMessages,
                MinUnsubscribeShare: minUnsubscribeShare,
                MaxImportantShare: maxImportantShare,
                MaxConversationMessages: maxConversationMessages,
                MaxTransactionalMessages: maxTransactionalMessages,
                ProtectedDomains: protectedDomains,
                ProtectedSenders: protectedSenders);
        }
    }

    public bool IsProtectedSender(string? senderAddress)
    {
        var normalized = StateStore.NormalizeSenderAddress(senderAddress);
        if (normalized.Length == 0)
            return false;

        foreach (var protectedSender in ProtectedSenders)
        {
            if (string.Equals(normalized, protectedSender, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        int at = normalized.LastIndexOf('@');
        if (at <= 0 || at >= normalized.Length - 1)
            return false;

        var rawDomain = normalized[(at + 1)..].Trim().TrimEnd('.').ToLowerInvariant();
        if (rawDomain.Length == 0)
            return false;

        string? asciiDomain = null;
        if (!System.Text.Ascii.IsValid(rawDomain))
        {
            try
            {
                asciiDomain = DomainIdnMapping.GetAscii(rawDomain).ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                asciiDomain = null;
            }
        }

        foreach (var rawRule in ProtectedDomains)
        {
            if (DomainMatchesRule(rawDomain, rawRule)
                || (asciiDomain is not null && DomainMatchesRule(asciiDomain, rawRule)))
            {
                return true;
            }
        }

        return false;
    }

    public static bool DomainMatchesRule(string domain, string rawRule)
    {
        var rule = rawRule.Trim().ToLowerInvariant();
        if (rule.Length == 0)
            return false;

        bool explicitSuffix = rule.StartsWith('.');
        var clean = rule.Trim('.');
        if (clean.Length == 0)
            return false;

        if (explicitSuffix || clean.Contains('.'))
        {
            return string.Equals(domain, clean, StringComparison.OrdinalIgnoreCase)
                || domain.EndsWith("." + clean, StringComparison.OrdinalIgnoreCase);
        }

        if (LabelSuffixOnlyEntries.Contains(clean))
        {
            return string.Equals(domain, clean, StringComparison.OrdinalIgnoreCase)
                || domain.EndsWith("." + clean, StringComparison.OrdinalIgnoreCase)
                || domain.Contains("." + clean + ".", StringComparison.OrdinalIgnoreCase);
        }

        return domain.Contains(clean, StringComparison.OrdinalIgnoreCase);
    }

    private static int ReadInt(JsonProperty prop, int minValue)
    {
        if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out int value))
            throw new InvalidOperationException($"Policy key '{prop.Name}' must be an integer.");
        if (value < minValue)
            throw new InvalidOperationException($"Policy key '{prop.Name}' must be >= {minValue}.");
        return value;
    }

    private static double ReadShare(JsonProperty prop)
    {
        if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetDouble(out double value) || !double.IsFinite(value))
            throw new InvalidOperationException($"Policy key '{prop.Name}' must be a number between 0 and 1.");
        if (value < 0.0 || value > 1.0)
            throw new InvalidOperationException($"Policy key '{prop.Name}' must be between 0.0 and 1.0.");
        return value;
    }

    private static IReadOnlyList<string> ReadDomainList(JsonProperty prop)
    {
        if (prop.Value.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"Policy key '{prop.Name}' must be an array of strings.");

        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in prop.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException($"Policy key '{prop.Name}' must contain only strings.");
            var val = item.GetString()?.Trim().ToLowerInvariant() ?? "";
            if (val.Length == 0 || val.Trim('.').Length == 0)
                throw new InvalidOperationException($"Policy key '{prop.Name}' cannot contain empty entries.");
            if (seen.Add(val))
                list.Add(val);
        }

        return list;
    }

    private static IReadOnlyList<string> ReadSenderList(JsonProperty prop)
    {
        if (prop.Value.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"Policy key '{prop.Name}' must be an array of email addresses.");

        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in prop.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException($"Policy key '{prop.Name}' must contain only strings.");
            var val = StateStore.NormalizeSenderAddress(item.GetString());
            if (val.Length == 0 || !val.Contains('@'))
                throw new InvalidOperationException($"Policy key '{prop.Name}' entries must be valid email addresses.");
            if (seen.Add(val))
                list.Add(val);
        }

        return list;
    }
}

public static class CleanupReasons
{
    // Sender gate reason codes
    public const string FewMessages = "few_messages";
    public const string Transactional = "tx";
    public const string LowUnsub = "low_unsub";
    public const string Conversations = "conversations";
    public const string Important = "important";
    public const string Protected = "protected";
    public const string HumanVerdict = "human_verdict";
    public const string NoAllFolder = "no_all_folder";
    public const string IncompleteBackfill = "incomplete_backfill";
    public const string ThreadUnsafe = "thread_unsafe";

    // Message gate / live re-check reason codes
    public const string TooRecent = "too_recent";
    public const string MissingDate = "missing_date";
    public const string Starred = "starred";
    public const string Sent = "sent";
    public const string Drafts = "drafts";
    public const string Deleted = "deleted";
    public const string Conversation = "conversation";
    public const string TransactionalSubject = "transactional";
    public const string TransactionalLive = "transactional_live";
    public const string SubjectMismatch = "subject_mismatch";
    public const string NotInAllFolder = "not_in_all_folder";
    public const string MissingMessageKey = "missing_message_key";
    public const string AlreadyApplied = "already_applied";
    public const string AlreadyLabelled = "already_labelled";
    public const string MissingLive = "missing_live";
    public const string MessageKeyMismatch = "message_key_mismatch";
    public const string SenderMismatch = "sender_mismatch";
    public const string UserLabel = "user_label";
    public const string ThreadChanged = "thread_changed";
    public const string LabelNotPresent = "label_not_present";
}

public sealed record SenderGateMetrics(
    string SenderAddress,
    int TotalMessages,
    int UnsubscribeMessages,
    int ImportantMessages,
    int ConversationMessages,
    int TransactionalMessages,
    VerdictRecord? Verdict);

public sealed record SenderGateDecision(
    bool Eligible,
    bool IsJunkCandidate,
    IReadOnlyList<string> Reasons,
    bool HumanOverride = false);

public static class CleanupGate
{
    private const double ShareEpsilon = 1e-9;

    public static SenderGateDecision EvaluateSender(SenderGateMetrics metrics, CleanupPolicy policy)
    {
        var verdict = metrics.Verdict;
        if (verdict is null)
            return new SenderGateDecision(Eligible: false, IsJunkCandidate: false, Reasons: []);

        var isHuman = verdict.IsHumanApproved
            || string.Equals(verdict.Source, "cli", StringComparison.OrdinalIgnoreCase);

        if (!string.Equals(verdict.Verdict, "junk", StringComparison.OrdinalIgnoreCase))
        {
            return isHuman
                ? new SenderGateDecision(Eligible: false, IsJunkCandidate: false, Reasons: [CleanupReasons.HumanVerdict])
                : new SenderGateDecision(Eligible: false, IsJunkCandidate: false, Reasons: []);
        }

        var statisticalReasons = new List<string>();
        if (metrics.TotalMessages < policy.MinSenderMessages)
            statisticalReasons.Add(CleanupReasons.FewMessages);
        if (metrics.TransactionalMessages > policy.MaxTransactionalMessages)
            statisticalReasons.Add(CleanupReasons.Transactional);

        double unsubShare = metrics.TotalMessages > 0
            ? (double)metrics.UnsubscribeMessages / metrics.TotalMessages
            : 0.0;
        if (unsubShare + ShareEpsilon < policy.MinUnsubscribeShare)
            statisticalReasons.Add(CleanupReasons.LowUnsub);

        if (metrics.ConversationMessages > policy.MaxConversationMessages)
            statisticalReasons.Add(CleanupReasons.Conversations);

        double impShare = metrics.TotalMessages > 0
            ? (double)metrics.ImportantMessages / metrics.TotalMessages
            : 0.0;
        if (impShare - ShareEpsilon > policy.MaxImportantShare)
            statisticalReasons.Add(CleanupReasons.Important);

        bool isProtected = policy.IsProtectedSender(metrics.SenderAddress);

        // Human-approved junk skips statistical sender rules, never protected domains/senders.
        if (verdict.IsHumanApproved)
        {
            if (isProtected)
            {
                return new SenderGateDecision(
                    Eligible: false,
                    IsJunkCandidate: true,
                    Reasons: [CleanupReasons.Protected]);
            }

            return new SenderGateDecision(
                Eligible: true,
                IsJunkCandidate: true,
                Reasons: [],
                HumanOverride: statisticalReasons.Count > 0);
        }

        if (isProtected)
            statisticalReasons.Add(CleanupReasons.Protected);

        return new SenderGateDecision(
            Eligible: statisticalReasons.Count == 0,
            IsJunkCandidate: true,
            Reasons: statisticalReasons);
    }

    public static bool IsStarredLabel(string label) =>
        string.Equals(label, "\\Starred", StringComparison.OrdinalIgnoreCase)
        || string.Equals(label, "\\Flagged", StringComparison.OrdinalIgnoreCase);

    public static bool IsSentLabel(string label) =>
        string.Equals(label, "\\Sent", StringComparison.OrdinalIgnoreCase);

    public static bool IsDraftsLabel(string label) =>
        string.Equals(label, "\\Drafts", StringComparison.OrdinalIgnoreCase)
        || string.Equals(label, "\\Draft", StringComparison.OrdinalIgnoreCase);

    public static bool IsImportantLabel(string label) =>
        string.Equals(label, "\\Important", StringComparison.OrdinalIgnoreCase);

    public const string JunkLabelPrefix = "OttoZampe/junk-";

    public static bool IsToolLabel(string label) =>
        string.Equals(label, "OttoZampe", StringComparison.OrdinalIgnoreCase)
        || label.StartsWith("OttoZampe/", StringComparison.OrdinalIgnoreCase);

    public static bool IsJunkRunLabel(string label) =>
        label.StartsWith(JunkLabelPrefix, StringComparison.OrdinalIgnoreCase);

    public static bool IsNonToolUserLabel(string label) =>
        !string.IsNullOrWhiteSpace(label)
        && !label.StartsWith('\\')
        && !IsToolLabel(label);

    public static string? EvaluateMessageBasicRules(
        string? isoDateUtc,
        IReadOnlyList<string> labels,
        bool isConversation,
        string? subject,
        DateTimeOffset cutoffUtc)
    {
        if (string.IsNullOrWhiteSpace(isoDateUtc)
            || !DateTimeOffset.TryParse(
                isoDateUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var msgDate))
        {
            return CleanupReasons.MissingDate;
        }

        if (msgDate >= cutoffUtc)
            return CleanupReasons.TooRecent;

        foreach (var label in labels)
        {
            if (IsStarredLabel(label))
                return CleanupReasons.Starred;
            if (IsSentLabel(label))
                return CleanupReasons.Sent;
            if (IsDraftsLabel(label))
                return CleanupReasons.Drafts;
        }

        if (isConversation)
            return CleanupReasons.Conversation;

        var cleanSubject = ConsoleUi.SanitizeForTerminal(subject);
        if (TransactionalSubjectMatcher.IsTransactional(cleanSubject))
            return CleanupReasons.TransactionalSubject;

        return null;
    }

    public static string? FormatGmailPlanMessageKey(string? storedMessageKey)
    {
        if (string.IsNullOrWhiteSpace(storedMessageKey))
            return null;

        var trimmed = storedMessageKey.Trim();
        if (trimmed.StartsWith("gm:", StringComparison.OrdinalIgnoreCase))
        {
            var suffix = trimmed[3..];
            return ulong.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed != 0
                ? $"gm:{parsed.ToString(CultureInfo.InvariantCulture)}"
                : null;
        }

        return ulong.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var rawId) && rawId != 0
            ? $"gm:{rawId.ToString(CultureInfo.InvariantCulture)}"
            : null;
    }

    public static string? FormatGmailMessageKey(ulong? gmailMessageId) =>
        gmailMessageId is ulong id && id != 0
            ? $"gm:{id.ToString(CultureInfo.InvariantCulture)}"
            : null;

    public static bool TryParseGmailMessageKey(string? key, out ulong gmailMessageId)
    {
        gmailMessageId = 0;
        if (string.IsNullOrWhiteSpace(key))
            return false;

        var trimmed = key.Trim();
        var raw = trimmed.StartsWith("gm:", StringComparison.OrdinalIgnoreCase)
            ? trimmed[3..]
            : trimmed;

        return ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out gmailMessageId)
            && gmailMessageId != 0;
    }
}
