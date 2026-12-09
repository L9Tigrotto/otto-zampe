using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace OttoZampe;

public sealed record PlanOptions(
    string? AccountFilter = null,
    int? MinAgeDays = null,
    int? Top = null,
    bool AllowIncompleteBackfill = false,
    string? ConfigPath = null);

public sealed record EligibleSenderPlanRow(
    [property: JsonPropertyName("sender")] string Sender,
    [property: JsonPropertyName("eligible_messages")] int EligibleMessages,
    [property: JsonPropertyName("total_messages")] int TotalMessages,
    [property: JsonPropertyName("sample_subjects")] IReadOnlyList<string> SampleSubjects,
    [property: JsonPropertyName("human_override")] bool HumanOverride = false);

public sealed record SkippedSenderPlanRow(
    [property: JsonPropertyName("sender")] string Sender,
    [property: JsonPropertyName("total_messages")] int TotalMessages,
    [property: JsonPropertyName("reasons")] IReadOnlyList<string> Reasons);

public sealed record AccountPlanTotals(
    [property: JsonPropertyName("account")] string Account,
    [property: JsonPropertyName("all_folder")] string? AllFolder,
    [property: JsonPropertyName("refused")] bool Refused,
    [property: JsonPropertyName("refusal_reason")] string? RefusalReason,
    [property: JsonPropertyName("eligible_senders")] int EligibleSenders,
    [property: JsonPropertyName("eligible_messages")] int EligibleMessages,
    [property: JsonPropertyName("skipped_senders")] int SkippedSenders,
    [property: JsonPropertyName("excluded_messages_by_reason")] IReadOnlyDictionary<string, int> ExcludedMessagesByReason,
    [property: JsonPropertyName("human_override_senders")] int HumanOverrideSenders = 0,
    [property: JsonPropertyName("refusal_code")] string? RefusalCode = null,
    [property: JsonPropertyName("human_override_sender_addresses")] IReadOnlyList<string>? HumanOverrideSenderAddresses = null);

public sealed record AccountPlanResult(
    [property: JsonPropertyName("account")] string Account,
    [property: JsonPropertyName("all_folder")] string? AllFolder,
    [property: JsonPropertyName("refused")] bool Refused,
    [property: JsonPropertyName("refusal_reason")] string? RefusalReason,
    [property: JsonPropertyName("eligible_senders")] IReadOnlyList<EligibleSenderPlanRow> EligibleSenders,
    [property: JsonPropertyName("skipped_senders")] IReadOnlyList<SkippedSenderPlanRow> SkippedSenders,
    [property: JsonPropertyName("total_eligible_messages")] int TotalEligibleMessages,
    [property: JsonPropertyName("total_eligible_senders")] int TotalEligibleSenders,
    [property: JsonPropertyName("excluded_messages_by_reason")] IReadOnlyDictionary<string, int> ExcludedMessagesByReason,
    [property: JsonPropertyName("human_override_senders")] int HumanOverrideSenders = 0,
    [property: JsonPropertyName("refusal_code")] string? RefusalCode = null,
    [property: JsonIgnore] IReadOnlyList<string>? HumanOverrideSenderAddresses = null);

public sealed record CleanupPlanResult(
    [property: JsonPropertyName("plan_id")] string? PlanId,
    [property: JsonPropertyName("created_at")] string CreatedAt,
    [property: JsonPropertyName("expires_at")] string ExpiresAt,
    [property: JsonPropertyName("policy")] CleanupPolicy Policy,
    [property: JsonPropertyName("accounts")] IReadOnlyList<AccountPlanResult> Accounts,
    [property: JsonPropertyName("total_eligible_senders")] int TotalEligibleSenders,
    [property: JsonPropertyName("total_eligible_messages")] int TotalEligibleMessages,
    [property: JsonPropertyName("persisted")] bool Persisted,
    [property: JsonPropertyName("all_accounts_refused")] bool AllAccountsRefused,
    [property: JsonPropertyName("total_human_override_senders")] int TotalHumanOverrideSenders = 0);

public static class CleanupPlanner
{
    public const string ReadStep = "Read verdicts and messages";
    public const string EvaluateStep = "Evaluate senders";
    public const string SaveStep = "Save snapshot";
    public const int PlanExpiryDays = 7;
    public const int MaxSampleSubjects = 3;
    public const int PlanSubjectMaxLength = 80;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false
    };

    private static readonly HashSet<string> KnownGmailAllFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "[Gmail]/All Mail",
        "[Google Mail]/All Mail",
        "[Gmail]/Tutti i messaggi",
        "[Google Mail]/Tutti i messaggi",
        "[Gmail]/Todos los mensajes",
        "[Google Mail]/Todos los mensajes",
        "[Gmail]/Tous les messages",
        "[Google Mail]/Tous les messages",
        "[Gmail]/Alle Nachrichten",
        "[Google Mail]/Alle Nachrichten",
        "[Gmail]/Todos os e-mails",
        "[Google Mail]/Todos os e-mails",
        "[Gmail]/Alle berichten",
        "[Google Mail]/Alle berichten",
        "[Gmail]/Wszystkie",
        "[Google Mail]/Wszystkie",
        "[Gmail]/Alla mail",
        "[Google Mail]/Alla mail",
        "[Gmail]/All e-post",
        "[Google Mail]/All e-post",
        "All Mail",
        "Tutti i messaggi"
    };

    public static bool IsGmailAllFolderName(string? folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName))
            return false;

        var trimmed = folderName.Trim();
        return KnownGmailAllFolderNames.Contains(trimmed);
    }

    public static bool HasAllSpecialUseRole(string? specialUse)
    {
        if (string.IsNullOrWhiteSpace(specialUse))
            return false;

        foreach (var part in specialUse.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(part, "All", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static string ComputeSubjectHash(string? subject)
    {
        var bytes = Encoding.UTF8.GetBytes(subject ?? "");
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    public static bool IsPlanExpired(string createdAtIso, DateTimeOffset nowUtc)
    {
        if (!DateTimeOffset.TryParse(
            createdAtIso,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var createdAt))
        {
            return true;
        }

        return nowUtc.ToUniversalTime() - createdAt > TimeSpan.FromDays(PlanExpiryDays);
    }

    public static CleanupPlanResult CreatePlan(
        string dbPath,
        CleanupPolicy policy,
        PlanOptions options,
        DateTimeOffset? nowUtc = null,
        IReadOnlyDictionary<string, IReadOnlySet<string>>? ownerAddressesByAccount = null,
        TextWriter? migrationLog = null,
        ICleanupProgress? progress = null)
    {
        if (!File.Exists(dbPath))
            throw new FileNotFoundException($"Database not found: {dbPath}", dbPath);

        if (options.MinAgeDays is int ageOverride && ageOverride < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "--min-age-days must be a positive integer.");
        if (options.Top is int topOverride && topOverride < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "--top must be a positive integer.");

        var effectivePolicy = options.MinAgeDays is int overrideDays
            ? policy with { MinAgeDays = overrideDays }
            : policy;

        var utcNow = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var cutoffUtc = utcNow - TimeSpan.FromDays(effectivePolicy.MinAgeDays);
        var createdAtStr = utcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var expiresAtStr = utcNow.AddDays(PlanExpiryDays).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        progress?.Start([ReadStep, EvaluateStep, SaveStep]);
        progress?.Status(ReadStep, "reading");
        using var store = new StateStore(dbPath, migrationLog ?? TextWriter.Null, allowMigrate: true);
        using var readConn = DatabaseQuery.OpenReadOnlyConnection(dbPath, allowReadTransaction: true);

        Dictionary<string, VerdictRecord> verdicts;
        Dictionary<string, Dictionary<string, FolderState>> folderStatesByAccount;
        List<RawMessageRow> allCopies;
        List<RawMessageRow> uniqueRows;

        // Read verdicts, folder_state, messages, and messages_unique inside ONE read transaction for snapshot consistency.
        using (var readTx = readConn.BeginTransaction(deferred: true))
        {
            verdicts = LoadVerdicts(readConn, readTx);
            folderStatesByAccount = LoadFolderStates(readConn, readTx, options.AccountFilter);
            allCopies = LoadMessageRows(readConn, readTx, "messages", options.AccountFilter);
            uniqueRows = LoadMessageRows(readConn, readTx, "messages_unique", options.AccountFilter);
            readTx.Commit();
        }

        progress?.Done(ReadStep);

        var accountNames = allCopies
            .Select(r => r.Account)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(a => a, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var accountResults = new List<AccountPlanResult>(accountNames.Count);
        var persistedMessages = new List<PlanMessageRecord>();
        progress?.Count(EvaluateStep, 0, accountNames.Count, "evaluating");

        foreach (var account in accountNames)
        {
            var accountCopies = allCopies
                .Where(r => string.Equals(r.Account, account, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var accountUnique = uniqueRows
                .Where(r => string.Equals(r.Account, account, StringComparison.OrdinalIgnoreCase))
                .ToList();

            folderStatesByAccount.TryGetValue(account, out var accountFolderStates);
            var ownerSet = ResolveOwnerSet(account, ownerAddressesByAccount);
            var (accountResult, accountPlannedMessages) = PlanAccount(
                account,
                accountCopies,
                accountUnique,
                accountFolderStates,
                verdicts,
                effectivePolicy,
                options.Top,
                options.AllowIncompleteBackfill,
                cutoffUtc,
                ownerSet,
                options.ConfigPath);

            accountResults.Add(accountResult);
            persistedMessages.AddRange(accountPlannedMessages);
            progress?.Count(EvaluateStep, accountResults.Count, accountNames.Count, "evaluating");
        }

        progress?.Done(EvaluateStep, accountNames.Count == 0 ? "no accounts" : null, skipped: accountNames.Count == 0);

        persistedMessages = persistedMessages
            .OrderBy(m => m.Account, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Folder, StringComparer.Ordinal)
            .ThenBy(m => m.UidValidity)
            .ThenBy(m => m.Uid)
            .ToList();

        bool allRefused = accountResults.Count > 0 && accountResults.All(a => a.Refused);
        string? planId = null;
        bool persisted = false;

        if (!allRefused && accountResults.Count > 0 && persistedMessages.Count > 0)
        {
            progress?.Status(SaveStep, "saving");
            var paramsObj = new
            {
                account = options.AccountFilter,
                min_age_days = effectivePolicy.MinAgeDays,
                top = options.Top
            };
            var paramsJson = JsonSerializer.Serialize(paramsObj, CompactJsonOptions);
            var policyJson = JsonSerializer.Serialize(effectivePolicy, CompactJsonOptions);
            var totalsList = accountResults
                .Select(a => new AccountPlanTotals(
                    a.Account,
                    a.AllFolder,
                    a.Refused,
                    a.RefusalReason,
                    a.TotalEligibleSenders,
                    a.TotalEligibleMessages,
                    a.SkippedSenders.Count,
                    a.ExcludedMessagesByReason,
                    a.HumanOverrideSenders,
                    a.RefusalCode,
                    a.HumanOverrideSenderAddresses))
                .ToList();
            var totalsJson = JsonSerializer.Serialize(totalsList, CompactJsonOptions);

            planId = GenerateDeterministicPlanId(store, utcNow, paramsJson, policyJson, persistedMessages);
            var stampedMessages = persistedMessages
                .Select(m => m with { PlanId = planId })
                .ToList();

            store.SavePlan(new StoredPlanRecord(
                PlanId: planId,
                CreatedAt: createdAtStr,
                ParamsJson: paramsJson,
                PolicyJson: policyJson,
                AccountTotalsJson: totalsJson,
                Messages: stampedMessages));
            persisted = true;
        }

        progress?.Done(SaveStep, persisted ? null : "nothing to save", skipped: !persisted);
        progress?.Stop();

        int totalEligibleSenders = accountResults.Sum(a => a.TotalEligibleSenders);
        int totalEligibleMessages = accountResults.Sum(a => a.TotalEligibleMessages);
        int totalHumanOverrideSenders = accountResults.Sum(a => a.HumanOverrideSenders);

        return new CleanupPlanResult(
            PlanId: planId,
            CreatedAt: createdAtStr,
            ExpiresAt: expiresAtStr,
            Policy: effectivePolicy,
            Accounts: accountResults,
            TotalEligibleSenders: totalEligibleSenders,
            TotalEligibleMessages: totalEligibleMessages,
            Persisted: persisted,
            AllAccountsRefused: allRefused,
            TotalHumanOverrideSenders: totalHumanOverrideSenders);
    }

    private static (AccountPlanResult Result, List<PlanMessageRecord> PlannedMessages) PlanAccount(
        string account,
        List<RawMessageRow> allCopies,
        List<RawMessageRow> uniqueRows,
        Dictionary<string, FolderState>? accountFolderStates,
        Dictionary<string, VerdictRecord> verdicts,
        CleanupPolicy policy,
        int? topLimit,
        bool allowIncompleteBackfill,
        DateTimeOffset cutoffUtc,
        IReadOnlySet<string> ownerAddresses,
        string? configPath = null)
    {
        var allFolder = FindGmailAllFolder(allCopies, accountFolderStates);
        if (allFolder is null)
        {
            var skippedJunk = BuildRefusedSkippedSenders(uniqueRows, verdicts, CleanupReasons.NoAllFolder);
            var refusalMsg = $"Account '{account}' has no scanned Gmail 'all' folder with gm_thread_id; thread safety cannot be checked.";
            return (
                new AccountPlanResult(
                    Account: account,
                    AllFolder: null,
                    Refused: true,
                    RefusalReason: refusalMsg,
                    EligibleSenders: [],
                    SkippedSenders: skippedJunk,
                    TotalEligibleMessages: 0,
                    TotalEligibleSenders: 0,
                    ExcludedMessagesByReason: new Dictionary<string, int>(StringComparer.Ordinal),
                    RefusalCode: CleanupReasons.NoAllFolder),
                []);
        }

        // Fail closed: a missing folder_state row or first_uid != 1 means coverage down to UID 1 is not proven.
        FolderState? allFolderState = null;
        accountFolderStates?.TryGetValue(allFolder, out allFolderState);
        if (!allowIncompleteBackfill && allFolderState is not { FirstUid: 1 })
        {
            var firstUidText = allFolderState is null ? "missing" : allFolderState.FirstUid.ToString(CultureInfo.InvariantCulture);
            var skippedJunk = BuildRefusedSkippedSenders(uniqueRows, verdicts, CleanupReasons.IncompleteBackfill);
            var configArg = !string.IsNullOrWhiteSpace(configPath) && ConfigLoader.IsNonDefaultConfigPath(configPath)
                ? $" --config \"{configPath}\""
                : "";
            var refusalMsg =
                $"Account '{account}' all-mail folder '{allFolder}' backfill is incomplete (first_uid={firstUidText}, need 1). " +
                $"Run '{CliDispatcher.SelfCommand()} --backfill --account \"{account}\"{configArg}' until fully covered (or pass --allow-incomplete-backfill).";
            return (
                new AccountPlanResult(
                    Account: account,
                    AllFolder: allFolder,
                    Refused: true,
                    RefusalReason: refusalMsg,
                    EligibleSenders: [],
                    SkippedSenders: skippedJunk,
                    TotalEligibleMessages: 0,
                    TotalEligibleSenders: 0,
                    ExcludedMessagesByReason: new Dictionary<string, int>(StringComparer.Ordinal),
                    RefusalCode: CleanupReasons.IncompleteBackfill),
                []);
        }

        // Propagate conversation signal across all scanned folder copies of this account.
        var conversationThreads = new HashSet<string>(StringComparer.Ordinal);
        foreach (var copy in allCopies)
        {
            var hasListSignal = copy.HasListUnsubscribe || ImapScanner.HasHeaderValue(copy.ListId);
            var isOwnerSent = IsOwnerSentCopy(copy, ownerAddresses);
            if ((!hasListSignal && (copy.StoredIsConversation || copy.HasInReplyTo || isOwnerSent))
                && copy.GmThreadId is not null)
            {
                conversationThreads.Add(copy.GmThreadId);
            }
        }

        bool IsEffectiveConversation(RawMessageRow row)
        {
            var hasListSignal = row.HasListUnsubscribe || ImapScanner.HasHeaderValue(row.ListId);
            if (hasListSignal)
                return false;
            return row.StoredIsConversation
                || row.HasInReplyTo
                || IsOwnerSentCopy(row, ownerAddresses)
                || (row.GmThreadId is not null && conversationThreads.Contains(row.GmThreadId));
        }

        // Group ALL folder copies by gm_thread_id for thread-safety inspection.
        var copiesByThread = new Dictionary<string, List<RawMessageRow>>(StringComparer.Ordinal);
        foreach (var copy in allCopies)
        {
            if (copy.GmThreadId is null)
                continue;
            if (!copiesByThread.TryGetValue(copy.GmThreadId, out var list))
            {
                list = [];
                copiesByThread[copy.GmThreadId] = list;
            }
            list.Add(copy);
        }

        // Index all-folder copies by deduplication key so planned UIDs always target the Gmail all folder.
        var allFolderByKey = new Dictionary<string, RawMessageRow>(StringComparer.Ordinal);
        foreach (var copy in allCopies
            .Where(c => string.Equals(c.Folder, allFolder, StringComparison.Ordinal))
            .OrderBy(c => c.UidValidity)
            .ThenBy(c => c.Uid))
        {
            var key = copy.MessageKey ?? $"{copy.Folder}:{copy.Uid}";
            allFolderByKey.TryAdd(key, copy);
        }

        // Compute sender-level metrics from messages_unique.
        var uniqueBySender = new Dictionary<string, List<RawMessageRow>>(StringComparer.Ordinal);
        foreach (var row in uniqueRows)
        {
            if (!uniqueBySender.TryGetValue(row.SenderAddress, out var list))
            {
                list = [];
                uniqueBySender[row.SenderAddress] = list;
            }
            list.Add(row);
        }

        var eligibleCandidates = new List<(EligibleSenderPlanRow Row, List<PlanMessageRecord> Messages)>();
        var skippedSenders = new List<SkippedSenderPlanRow>();
        var excludedByReason = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var (sender, senderUniqueRows) in uniqueBySender.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            verdicts.TryGetValue(sender, out var verdict);
            if (verdict is null || !string.Equals(verdict.Verdict, "junk", StringComparison.OrdinalIgnoreCase))
                continue;

            int unsubCount = 0;
            int importantCount = 0;
            int convCount = 0;
            int txCount = 0;

            foreach (var row in senderUniqueRows)
            {
                if (row.HasListUnsubscribe)
                    unsubCount++;
                if (row.Labels.Any(CleanupGate.IsImportantLabel))
                    importantCount++;
                if (IsEffectiveConversation(row))
                    convCount++;
                if (TransactionalSubjectMatcher.IsTransactional(TerminalText.SanitizeForTerminal(row.Subject)))
                    txCount++;
            }

            var metrics = new SenderGateMetrics(
                SenderAddress: sender,
                TotalMessages: senderUniqueRows.Count,
                UnsubscribeMessages: unsubCount,
                ImportantMessages: importantCount,
                ConversationMessages: convCount,
                TransactionalMessages: txCount,
                Verdict: verdict);

            var gateDecision = CleanupGate.EvaluateSender(metrics, policy);
            if (!gateDecision.Eligible)
            {
                if (gateDecision.IsJunkCandidate)
                {
                    skippedSenders.Add(new SkippedSenderPlanRow(
                        Sender: TerminalText.FormatSenderForDisplay(sender, TerminalText.MaxSenderFieldLength),
                        TotalMessages: senderUniqueRows.Count,
                        Reasons: gateDecision.Reasons));
                }
                continue;
            }

            // Sender passed sender gate; now evaluate message gate + thread safety per unique message.
            var senderEligibleMessages = new List<(RawMessageRow Copy, PlanMessageRecord Record)>();
            var senderExcludedReasons = new HashSet<string>(StringComparer.Ordinal);
            var threadSafetyCache = new Dictionary<string, bool>(StringComparer.Ordinal);

            foreach (var uRow in senderUniqueRows)
            {
                var lookupKey = uRow.MessageKey ?? $"{uRow.Folder}:{uRow.Uid}";
                if (!allFolderByKey.TryGetValue(lookupKey, out var allCopy))
                {
                    IncrementReason(excludedByReason, CleanupReasons.NotInAllFolder);
                    senderExcludedReasons.Add(CleanupReasons.NotInAllFolder);
                    continue;
                }

                var formattedKey = CleanupGate.FormatGmailPlanMessageKey(allCopy.MessageKey);
                if (formattedKey is null)
                {
                    IncrementReason(excludedByReason, CleanupReasons.MissingMessageKey);
                    senderExcludedReasons.Add(CleanupReasons.MissingMessageKey);
                    continue;
                }

                var directFail = CleanupGate.EvaluateMessageBasicRules(
                    allCopy.Date,
                    allCopy.Labels,
                    IsEffectiveConversation(allCopy),
                    allCopy.Subject,
                    cutoffUtc);
                if (directFail is not null)
                {
                    IncrementReason(excludedByReason, directFail);
                    senderExcludedReasons.Add(directFail);
                    continue;
                }

                // An all-folder thread member without a Gmail key could never be planned, so the thread is not fully covered by the plan.
                bool threadSafe;
                if (allCopy.GmThreadId is null)
                {
                    threadSafe = false;
                }
                else if (!threadSafetyCache.TryGetValue(allCopy.GmThreadId, out threadSafe))
                {
                    threadSafe = copiesByThread.TryGetValue(allCopy.GmThreadId, out var threadCopies)
                        && IsThreadSafe(threadCopies, sender, ownerAddresses, cutoffUtc, IsEffectiveConversation)
                        && !threadCopies.Any(c => string.Equals(c.Folder, allFolder, StringComparison.Ordinal)
                            && CleanupGate.FormatGmailPlanMessageKey(c.MessageKey) is null);
                    threadSafetyCache[allCopy.GmThreadId] = threadSafe;
                }

                if (!threadSafe)
                {
                    IncrementReason(excludedByReason, CleanupReasons.ThreadUnsafe);
                    senderExcludedReasons.Add(CleanupReasons.ThreadUnsafe);
                    continue;
                }

                var record = new PlanMessageRecord(
                    PlanId: "",
                    Account: account,
                    Folder: allCopy.Folder,
                    UidValidity: allCopy.UidValidity,
                    Uid: allCopy.Uid,
                    MessageKey: formattedKey,
                    SenderAddress: sender,
                    SubjectHash: ComputeSubjectHash(allCopy.Subject),
                    GmThreadId: allCopy.GmThreadId,
                    SnapshotLastUid: SnapshotLastUidFor(allFolderState, allCopy.UidValidity));
                senderEligibleMessages.Add((allCopy, record));
            }

            if (senderEligibleMessages.Count == 0)
            {
                var reasons = senderExcludedReasons.Count > 0
                    ? senderExcludedReasons.OrderBy(r => r, StringComparer.Ordinal).ToList()
                    : [CleanupReasons.ThreadUnsafe];
                skippedSenders.Add(new SkippedSenderPlanRow(
                    Sender: TerminalText.FormatSenderForDisplay(sender, TerminalText.MaxSenderFieldLength),
                    TotalMessages: senderUniqueRows.Count,
                    Reasons: reasons));
                continue;
            }

            var samples = BuildSampleSubjects(senderEligibleMessages.Select(x => x.Copy));
            var senderRow = new EligibleSenderPlanRow(
                Sender: TerminalText.FormatSenderForDisplay(sender, TerminalText.MaxSenderFieldLength),
                EligibleMessages: senderEligibleMessages.Count,
                TotalMessages: senderUniqueRows.Count,
                SampleSubjects: samples,
                HumanOverride: gateDecision.HumanOverride);

            eligibleCandidates.Add((senderRow, senderEligibleMessages.Select(x => x.Record).ToList()));
        }

        var orderedEligible = eligibleCandidates
            .OrderByDescending(x => x.Row.EligibleMessages)
            .ThenByDescending(x => x.Row.TotalMessages)
            .ThenBy(x => x.Row.Sender, StringComparer.Ordinal)
            .ToList();

        if (topLimit is int top)
            orderedEligible = orderedEligible.Take(top).ToList();

        var orderedSkipped = skippedSenders
            .OrderByDescending(s => s.TotalMessages)
            .ThenBy(s => s.Sender, StringComparer.Ordinal)
            .ToList();

        var orderedExcluded = excludedByReason
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        var finalMessages = orderedEligible.SelectMany(x => x.Messages).ToList();
        var eligibleRows = orderedEligible.Select(x => x.Row).ToList();
        int humanOverrideSenders = eligibleRows.Count(r => r.HumanOverride);
        var humanOverrideSenderAddresses = orderedEligible
            .Where(x => x.Row.HumanOverride && x.Messages.Count > 0)
            .Select(x => x.Messages[0].SenderAddress)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        var accountResult = new AccountPlanResult(
            Account: account,
            AllFolder: allFolder,
            Refused: false,
            RefusalReason: null,
            EligibleSenders: eligibleRows,
            SkippedSenders: orderedSkipped,
            TotalEligibleMessages: finalMessages.Count,
            TotalEligibleSenders: eligibleRows.Count,
            ExcludedMessagesByReason: orderedExcluded,
            HumanOverrideSenders: humanOverrideSenders,
            RefusalCode: null,
            HumanOverrideSenderAddresses: humanOverrideSenderAddresses);

        return (accountResult, finalMessages);
    }

    // Fast apply thread check needs proof that every all-folder UID up to the snapshot was scanned:
    // contiguous coverage [1, last_uid] under the same UIDVALIDITY. Anything else records NULL (per-thread path).
    private static uint? SnapshotLastUidFor(FolderState? allFolderState, uint uidValidity) =>
        allFolderState is { FirstUid: 1, LastUid: > 0 } fs && fs.UidValidity == uidValidity ? fs.LastUid : null;

    private static bool IsThreadSafe(
        List<RawMessageRow> threadCopies,
        string eligibleSender,
        IReadOnlySet<string> ownerAddresses,
        DateTimeOffset cutoffUtc,
        Func<RawMessageRow, bool> isEffectiveConversation)
    {
        if (threadCopies.Count == 0)
            return false;

        foreach (var copy in threadCopies)
        {
            if (!string.Equals(copy.SenderAddress, eligibleSender, StringComparison.Ordinal))
                return false;

            if (IsOwnerSentCopy(copy, ownerAddresses))
                return false;

            if (isEffectiveConversation(copy))
                return false;

            if (CleanupGate.EvaluateMessageBasicRules(
                    copy.Date,
                    copy.Labels,
                    isConversation: false,
                    copy.Subject,
                    cutoffUtc) is not null)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsOwnerSentCopy(RawMessageRow copy, IReadOnlySet<string> ownerAddresses) =>
        copy.Labels.Any(CleanupGate.IsSentLabel)
        || (ownerAddresses.Count > 0 && ownerAddresses.Contains(copy.SenderAddress));

    private static string? FindGmailAllFolder(
        List<RawMessageRow> accountCopies,
        Dictionary<string, FolderState>? accountFolderStates)
    {
        var foldersWithThreads = accountCopies
            .Where(c => !string.IsNullOrWhiteSpace(c.GmThreadId))
            .GroupBy(c => c.Folder, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key)
            .ToList();

        // 1. Prefer a folder explicitly tagged with the IMAP SPECIAL-USE All role in folder_state.
        if (accountFolderStates is not null)
        {
            foreach (var folder in foldersWithThreads)
            {
                if (accountFolderStates.TryGetValue(folder, out var fs) && HasAllSpecialUseRole(fs.SpecialUse))
                    return folder;
            }
        }

        // 2. Fallback to the known All Mail name allowlist only when special_use was not recorded (null).
        foreach (var folder in foldersWithThreads)
        {
            if (accountFolderStates is not null
                && accountFolderStates.TryGetValue(folder, out var fs)
                && fs.SpecialUse is not null)
            {
                continue;
            }

            if (IsGmailAllFolderName(folder))
                return folder;
        }

        return null;
    }

    private static List<SkippedSenderPlanRow> BuildRefusedSkippedSenders(
        List<RawMessageRow> uniqueRows,
        Dictionary<string, VerdictRecord> verdicts,
        string reasonCode)
    {
        return uniqueRows
            .GroupBy(r => r.SenderAddress, StringComparer.Ordinal)
            .Where(g => verdicts.TryGetValue(g.Key, out var v)
                && string.Equals(v.Verdict, "junk", StringComparison.OrdinalIgnoreCase))
            .Select(g => new SkippedSenderPlanRow(
                Sender: TerminalText.FormatSenderForDisplay(g.Key, TerminalText.MaxSenderFieldLength),
                TotalMessages: g.Count(),
                Reasons: [reasonCode]))
            .OrderByDescending(s => s.TotalMessages)
            .ThenBy(s => s.Sender, StringComparer.Ordinal)
            .ToList();
    }

    private static List<string> BuildSampleSubjects(IEnumerable<RawMessageRow> eligibleCopies)
    {
        var samples = new List<string>(MaxSampleSubjects);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var copy in eligibleCopies
            .OrderByDescending(c => c.Date ?? "", StringComparer.Ordinal)
            .ThenByDescending(c => c.Uid))
        {
            if (samples.Count >= MaxSampleSubjects)
                break;

            var clean = TerminalText.SanitizeForTerminal(copy.Subject);
            if (clean.Length == 0)
                continue;

            var truncated = TerminalText.Truncate(clean, PlanSubjectMaxLength);
            if (seen.Add(truncated))
                samples.Add(truncated);
        }

        return samples;
    }

    private static string GenerateDeterministicPlanId(
        StateStore store,
        DateTimeOffset createdAtUtc,
        string paramsJson,
        string policyJson,
        List<PlanMessageRecord> messages)
    {
        var sb = new StringBuilder();
        sb.Append(paramsJson).Append('\n').Append(policyJson).Append('\n');
        foreach (var m in messages)
        {
            sb.Append(m.Account).Append('|')
              .Append(m.Folder).Append('|')
              .Append(m.UidValidity.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(m.Uid.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(m.MessageKey).Append('|')
              .Append(m.SenderAddress).Append('|')
              .Append(m.SubjectHash).Append('|')
              .Append(m.GmThreadId ?? "").Append('\n');
        }

        var hashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..8].ToLowerInvariant();
        var baseId = $"plan-{createdAtUtc:yyyyMMdd-HHmmss}-{hashHex}";
        if (!store.PlanExists(baseId))
            return baseId;

        for (int suffix = 2; ; suffix++)
        {
            var candidate = $"{baseId}-{suffix}";
            if (!store.PlanExists(candidate))
                return candidate;
        }
    }

    private static IReadOnlySet<string> ResolveOwnerSet(
        string account,
        IReadOnlyDictionary<string, IReadOnlySet<string>>? map)
    {
        if (map is null)
            return EmptyStringSet.Instance;

        if (map.TryGetValue(account, out var direct))
            return direct;

        foreach (var (key, value) in map)
        {
            if (string.Equals(key, account, StringComparison.OrdinalIgnoreCase))
                return value;
        }

        return EmptyStringSet.Instance;
    }

    public static IReadOnlyDictionary<string, IReadOnlySet<string>> TryLoadOwnerAddressesFromConfig(string configPath)
    {
        var map = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(configPath))
            return map;

        try
        {
            var accounts = ConfigLoader.Load(configPath);
            foreach (var account in accounts)
            {
                var set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var addr in ImapScanner.GetOwnerAddresses(account))
                {
                    var normalized = StateStore.NormalizeSenderAddress(addr);
                    if (normalized.Length > 0)
                        set.Add(normalized);
                }
                map[account.Name] = set;
            }
        }
        catch
        {
            // --plan is offline and must not fail when accounts.json is absent or unreadable.
        }

        return map;
    }

    public static string DescribeNotPersistedReason(CleanupPlanResult plan)
    {
        if (plan.AllAccountsRefused)
            return "all accounts refused";
        if (plan.Accounts.Count == 0)
            return "no matching accounts";
        return "0 eligible messages";
    }

    public static string FormatPlanCompact(CleanupPlanResult plan)
    {
        var sb = new StringBuilder();
        sb.AppendLine(TerminalText.UntrustedCompactHeader);
        sb.AppendLine(plan.PlanId is not null
            ? $"plan_id: {plan.PlanId} | created_at: {plan.CreatedAt} | expires_at: {plan.ExpiresAt}"
            : $"plan_id: (none - {DescribeNotPersistedReason(plan)}) | created_at: {plan.CreatedAt}");

        if (plan.Accounts.Count == 0)
        {
            sb.AppendLine("No matching accounts in database.");
            return sb.ToString();
        }

        foreach (var acc in plan.Accounts)
        {
            sb.AppendLine();
            sb.AppendLine($"Account: {TerminalText.SanitizeCompactCell(acc.Account)}");
            if (acc.Refused)
            {
                var refusalCode = acc.RefusalCode ?? CleanupReasons.NoAllFolder;
                sb.AppendLine($"REFUSED ({refusalCode}): {TerminalText.SanitizeCompactCell(acc.RefusalReason)}");
            }
            else
            {
                sb.AppendLine($"Folder: {TerminalText.SanitizeCompactCell(acc.AllFolder)}");
                sb.AppendLine("sender | eligible | total | sample_subjects");
                if (acc.EligibleSenders.Count == 0)
                {
                    sb.AppendLine("(no eligible senders)");
                }
                else
                {
                    foreach (var s in acc.EligibleSenders)
                    {
                        var sender = TerminalText.SanitizeCompactCell(s.Sender, TerminalText.MaxSenderFieldLength);
                        if (s.HumanOverride)
                            sender += " (human)";
                        var samples = s.SampleSubjects.Count > 0
                            ? string.Join(" ; ", s.SampleSubjects.Select(subj => TerminalText.SanitizeCompactCell(subj, PlanSubjectMaxLength)))
                            : "-";
                        sb.AppendLine($"{sender} | {s.EligibleMessages} | {s.TotalMessages} | {samples}");
                    }
                }

                sb.AppendLine($"Totals ({TerminalText.SanitizeCompactCell(acc.Account)}): {acc.TotalEligibleMessages} eligible message(s) across {acc.TotalEligibleSenders} eligible sender(s) ({acc.HumanOverrideSenders} via human override)");
            }

            if (acc.SkippedSenders.Count > 0)
            {
                sb.AppendLine("Skipped senders:");
                foreach (var sk in acc.SkippedSenders)
                {
                    var sender = TerminalText.SanitizeCompactCell(sk.Sender, TerminalText.MaxSenderFieldLength);
                    var reasons = string.Join(",", sk.Reasons);
                    sb.AppendLine($"  {sender} | {sk.TotalMessages} | {reasons}");
                }
            }

            if (acc.ExcludedMessagesByReason.Count > 0)
            {
                var excludedParts = string.Join(", ", acc.ExcludedMessagesByReason.Select(kv => $"{kv.Key}={kv.Value}"));
                sb.AppendLine($"Excluded messages: {excludedParts}");
            }
        }

        sb.AppendLine();
        sb.AppendLine($"Overall totals: {plan.TotalEligibleMessages} eligible message(s) across {plan.TotalEligibleSenders} eligible sender(s) ({plan.TotalHumanOverrideSenders} via human override)");
        return sb.ToString();
    }

    public static string FormatPlanJson(CleanupPlanResult plan)
    {
        var envelope = new
        {
            untrusted_email_data = true,
            note = TerminalText.UntrustedJsonNote,
            plan_id = plan.PlanId,
            created_at = plan.CreatedAt,
            expires_at = plan.ExpiresAt,
            persisted = plan.Persisted,
            all_accounts_refused = plan.AllAccountsRefused,
            policy = plan.Policy,
            total_eligible_senders = plan.TotalEligibleSenders,
            total_human_override_senders = plan.TotalHumanOverrideSenders,
            total_eligible_messages = plan.TotalEligibleMessages,
            accounts = plan.Accounts
        };
        return JsonSerializer.Serialize(envelope, JsonOptions);
    }

    private static void IncrementReason(Dictionary<string, int> counts, string reason)
    {
        counts.TryGetValue(reason, out var current);
        counts[reason] = current + 1;
    }

    private static Dictionary<string, Dictionary<string, FolderState>> LoadFolderStates(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string? accountFilter)
    {
        var result = new Dictionary<string, Dictionary<string, FolderState>>(StringComparer.OrdinalIgnoreCase);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = accountFilter is null
            ? "SELECT account, folder, uid_validity, first_uid, last_uid, scanned_count, special_use FROM folder_state;"
            : "SELECT account, folder, uid_validity, first_uid, last_uid, scanned_count, special_use FROM folder_state WHERE LOWER(account) = LOWER($account);";
        if (accountFilter is not null)
            cmd.Parameters.AddWithValue("$account", accountFilter.Trim());

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var account = reader.GetString(0);
            var folder = reader.GetString(1);
            var state = new FolderState(
                (uint)reader.GetInt64(2),
                (uint)reader.GetInt64(3),
                (uint)reader.GetInt64(4),
                reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetString(6));
            if (!result.TryGetValue(account, out var folderMap))
            {
                folderMap = new Dictionary<string, FolderState>(StringComparer.Ordinal);
                result[account] = folderMap;
            }
            folderMap[folder] = state;
        }

        return result;
    }

    private static Dictionary<string, VerdictRecord> LoadVerdicts(SqliteConnection connection, SqliteTransaction transaction)
    {
        var result = new Dictionary<string, VerdictRecord>(StringComparer.Ordinal);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT sender_address, verdict, note, decided_at, source, approved_by, approved_at FROM verdicts;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var addr = StateStore.NormalizeSenderAddress(reader.GetString(0));
            result[addr] = new VerdictRecord(
                addr,
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6));
        }

        return result;
    }

    private static List<RawMessageRow> LoadMessageRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sourceName,
        string? accountFilter)
    {
        var rows = new List<RawMessageRow>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = accountFilter is null
            ? $"""
               SELECT account, folder, uidvalidity, uid, message_key, sender_address, subject, date,
                      has_list_unsubscribe, list_id, has_in_reply_to, gm_thread_id, is_conversation, labels
               FROM {sourceName}
               ORDER BY account ASC, folder ASC, uidvalidity ASC, uid ASC;
               """
            : $"""
               SELECT account, folder, uidvalidity, uid, message_key, sender_address, subject, date,
                      has_list_unsubscribe, list_id, has_in_reply_to, gm_thread_id, is_conversation, labels
               FROM {sourceName}
               WHERE LOWER(account) = LOWER($account)
               ORDER BY account ASC, folder ASC, uidvalidity ASC, uid ASC;
               """;
        if (accountFilter is not null)
            cmd.Parameters.AddWithValue("$account", accountFilter.Trim());

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var account = reader.GetString(0);
            var folder = reader.GetString(1);
            var uidValidity = (uint)reader.GetInt64(2);
            var uid = (uint)reader.GetInt64(3);
            var messageKey = reader.IsDBNull(4) ? null : reader.GetString(4).Trim();
            if (string.IsNullOrEmpty(messageKey))
                messageKey = null;
            var sender = StateStore.NormalizeSenderAddress(reader.GetString(5));
            if (sender.Length == 0)
                sender = "(unknown)";
            var subject = reader.IsDBNull(6) ? "" : reader.GetString(6);
            var date = reader.IsDBNull(7) ? null : reader.GetString(7).Trim();
            var hasUnsub = reader.GetInt64(8) != 0;
            var listId = reader.IsDBNull(9) ? null : reader.GetString(9);
            var hasInReplyTo = reader.GetInt64(10) != 0;
            var gmThreadId = reader.IsDBNull(11) ? null : reader.GetString(11).Trim();
            if (string.IsNullOrEmpty(gmThreadId))
                gmThreadId = null;
            var isConv = reader.GetInt64(12) != 0;
            var rawLabels = reader.IsDBNull(13) ? null : reader.GetString(13);
            var labels = DatabaseQuery.ParseStoredLabels(rawLabels);

            rows.Add(new RawMessageRow(
                account,
                folder,
                uidValidity,
                uid,
                messageKey,
                sender,
                subject,
                date,
                hasUnsub,
                listId,
                hasInReplyTo,
                gmThreadId,
                isConv,
                labels));
        }

        return rows;
    }

    private sealed record RawMessageRow(
        string Account,
        string Folder,
        uint UidValidity,
        uint Uid,
        string? MessageKey,
        string SenderAddress,
        string Subject,
        string? Date,
        bool HasListUnsubscribe,
        string? ListId,
        bool HasInReplyTo,
        string? GmThreadId,
        bool StoredIsConversation,
        IReadOnlyList<string> Labels);

    private sealed class EmptyStringSet : IReadOnlySet<string>
    {
        public static readonly EmptyStringSet Instance = new();
        public int Count => 0;
        public bool Contains(string item) => false;
        public IEnumerator<string> GetEnumerator() => Enumerable.Empty<string>().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        public bool IsProperSubsetOf(IEnumerable<string> other) => other.Any();
        public bool IsProperSupersetOf(IEnumerable<string> other) => false;
        public bool IsSubsetOf(IEnumerable<string> other) => true;
        public bool IsSupersetOf(IEnumerable<string> other) => !other.Any();
        public bool Overlaps(IEnumerable<string> other) => false;
        public bool SetEquals(IEnumerable<string> other) => !other.Any();
    }
}
