namespace OttoZampe;

public sealed record CliOptions(
    string ConfigPath,
    int? Limit,
    bool Backfill,
    int BackfillSize,
    int? Parallel,
    bool Plain,
    bool Verbose,
    bool ShowHelp,
    string? SetPasswordAccount,
    string? DeletePasswordAccount,
    bool ListPasswords,
    bool ListFolders,
    string? AccountFilter,
    bool IncludeConversations,
    string? Error,
    bool Summary,
    int? Top,
    int? MinCount,
    bool UnsubOnly,
    string Sort,
    string? Format,
    string? VerdictFilter,
    bool Schema,
    string? Query,
    int Rows,
    string? SetVerdictAddress,
    string? SetVerdictValue,
    string? Note,
    bool Force,
    bool Agent,
    bool ConfigSpecified,
    bool StateSpecified,
    bool HasDisallowedAgentCommand,
    bool RebindCredentials,
    bool Evidence,
    int Offset,
    bool Unverdicted,
    string? ImportVerdictsPath,
    bool DryRun,
    bool Approve,
    bool OverwriteHuman,
    bool Plan,
    int? MinAgeDays,
    string? ApplyPlanId,
    string? UndoRunId,
    string? SenderFilter,
    bool AllowIncompleteBackfill,
    bool ThoroughThreads,
    bool OffsetSpecified = false,
    bool SortSpecified = false,
    bool RowsSpecified = false,
    bool Scan = false)
{
    public const int DefaultScanLimit = 2000;
    public const int DefaultBackfillSize = 5000;
    public const int MaxDefaultParallelism = 6;
    public const int DefaultQueryRows = 200;
    public const int MaxQueryRows = 2000;
    public const int DefaultEvidenceTop = 30;
    public const int MaxEvidenceTop = 200;
    public const int DefaultSummaryMinCount = 1;
    public const int DefaultEvidenceMinCount = 3;

    private static readonly string[] KnownFlags =
    [
        "--scan", "--config", "--agent", "--force", "--limit", "--backfill", "--backfill-size",
        "--parallel", "--plain", "--verbose", "--set-password", "--delete-password",
        "--list-passwords", "--rebind-credentials", "--list-folders", "--account",
        "--include-conversations", "--summary", "--evidence", "--top", "--plan",
        "--allow-incomplete-backfill", "--thorough-threads", "--apply", "--undo",
        "--sender", "--min-age-days", "--offset", "--min-count", "--unverdicted",
        "--unsub-only", "--sort", "--format", "--verdict", "--schema", "--query",
        "--rows", "--set-verdict", "--import-verdicts", "--dry-run", "--approve",
        "--overwrite-human", "--note", "--help"
    ];

    private static bool HasValueToken(string[] args, int index) =>
        index < args.Length && !args[index].StartsWith("--", StringComparison.Ordinal);

    private static string? SuggestFlag(string token)
    {
        if (string.IsNullOrEmpty(token))
            return null;

        var candidate = token.StartsWith('-') ? token : "--" + token;
        string? best = null;
        var bestDist = 3;
        foreach (var flag in KnownFlags)
        {
            var dist = EditDistanceIgnoreCase(candidate, flag);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = flag;
                if (dist == 0)
                    break;
            }
        }
        return best;
    }

    private static int EditDistanceIgnoreCase(string a, string b)
    {
        var m = a.Length;
        var n = b.Length;
        if (Math.Abs(m - n) > 2)
            return 3;

        var prev = new int[n + 1];
        var curr = new int[n + 1];
        for (int j = 0; j <= n; j++)
            prev[j] = j;

        for (int i = 1; i <= m; i++)
        {
            curr[0] = i;
            var ca = char.ToLowerInvariant(a[i - 1]);
            for (int j = 1; j <= n; j++)
            {
                var cost = ca == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[n];
    }

    public static int ResolveParallelism(int? requested, int accountCount)
    {
        if (requested is int explicitValue)
        {
            if (explicitValue < 1)
                throw new ArgumentOutOfRangeException(nameof(requested), "--parallel must be at least 1.");
            return explicitValue;
        }

        return Math.Clamp(accountCount, 1, MaxDefaultParallelism);
    }

    public static CliOptions Parse(string[] args)
    {
        var configPath = "accounts.json";
        int? limit = null;
        var backfill = false;
        var backfillSize = DefaultBackfillSize;
        int? parallel = null;
        var plain = false;
        var verbose = false;
        var showHelp = false;
        string? setPasswordAccount = null;
        string? deletePasswordAccount = null;
        var listPasswords = false;
        var rebindCredentials = false;
        var listFolders = false;
        string? accountFilter = null;
        var includeConversations = false;
        var summary = false;
        var evidence = false;
        int? top = null;
        var offset = 0;
        int? minCount = null;
        var unverdicted = false;
        var unsubOnly = false;
        var sort = "count";
        string? format = null;
        string? verdictFilter = null;
        var schema = false;
        string? query = null;
        var rows = DefaultQueryRows;
        string? setVerdictAddress = null;
        string? setVerdictValue = null;
        string? note = null;
        var force = false;
        var agent = false;
        var configSpecified = false;
        var stateSpecified = false;
        var hasDisallowedAgentCommand = false;
        string? importVerdictsPath = null;
        var dryRun = false;
        var approve = false;
        var overwriteHuman = false;
        var plan = false;
        int? minAgeDays = null;
        string? applyPlanId = null;
        string? undoRunId = null;
        string? senderFilter = null;
        var allowIncompleteBackfill = false;
        var thoroughThreads = false;
        var offsetSpecified = false;
        var sortSpecified = false;
        var rowsSpecified = false;
        var scan = false;
        string? argError = null;
        var seenSingleUseFlags = new HashSet<string>(StringComparer.Ordinal);

        bool RecordSingleUse(string flag)
        {
            if (!seenSingleUseFlags.Add(flag))
            {
                argError ??= $"{flag} given more than once.";
                return false;
            }
            return true;
        }

        for (int i = 0; i < args.Length; i++)
        {
            var token = args[i];
            var key = token;
            string? inlineValue = null;
            var inlineConsumed = false;
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = token.IndexOf('=');
                if (eq > 2)
                {
                    key = token[..eq];
                    inlineValue = token[(eq + 1)..];
                }
            }

            // Inline --key=value bypasses HasValueToken so values starting with '--' (e.g. --note=--x, --query=-- SQL) work.
            bool TryTakeValue(out string val, bool allowEmptyInline = false)
            {
                if (inlineValue is not null)
                {
                    inlineConsumed = true;
                    if (inlineValue.Length > 0 || allowEmptyInline)
                    {
                        val = inlineValue;
                        return true;
                    }
                    val = "";
                    return false;
                }
                if (HasValueToken(args, i + 1))
                {
                    val = args[++i];
                    return true;
                }
                val = "";
                return false;
            }

            switch (key)
            {
                case "--config":
                    configSpecified = true;
                    var hasCfgVal = TryTakeValue(out var cfgVal);
                    if (!RecordSingleUse("--config"))
                        break;
                    if (hasCfgVal)
                        configPath = cfgVal;
                    else
                        argError ??= "--config requires <path>.";
                    break;
                case "--state":
                    stateSpecified = true;
                    inlineConsumed = true;
                    if (inlineValue is null && HasValueToken(args, i + 1))
                        i++;
                    argError ??= "--state is not supported; state.db is always next to --config.";
                    break;
                case "--agent":
                    agent = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "--limit":
                    if (TryTakeValue(out var limitVal))
                    {
                        if (!int.TryParse(limitVal, out var parsedLimit) || parsedLimit <= 0)
                            argError ??= "--limit must be a positive integer.";
                        else
                            limit = parsedLimit;
                    }
                    else
                    {
                        argError ??= "--limit requires a number.";
                    }
                    break;
                case "--scan":
                    hasDisallowedAgentCommand = true;
                    scan = true;
                    break;
                case "--backfill":
                    hasDisallowedAgentCommand = true;
                    backfill = true;
                    break;
                case "--backfill-size":
                    hasDisallowedAgentCommand = true;
                    if (TryTakeValue(out var backfillSizeVal))
                    {
                        if (!int.TryParse(backfillSizeVal, out var parsedBackfillSize) || parsedBackfillSize <= 0)
                            argError ??= "--backfill-size must be a positive integer.";
                        else
                        {
                            backfill = true;
                            backfillSize = parsedBackfillSize;
                        }
                    }
                    else
                    {
                        argError ??= "--backfill-size requires a number.";
                    }
                    break;
                case "--parallel":
                    if (TryTakeValue(out var parallelVal))
                    {
                        if (!int.TryParse(parallelVal, out var parsedParallel) || parsedParallel <= 0)
                            argError ??= "--parallel must be a positive integer.";
                        else
                            parallel = parsedParallel;
                    }
                    else
                    {
                        argError ??= "--parallel requires a number.";
                    }
                    break;
                case "--plain":
                    plain = true;
                    break;
                case "--verbose":
                    verbose = true;
                    break;
                case "--set-password":
                    hasDisallowedAgentCommand = true;
                    if (TryTakeValue(out var setPwdVal))
                        setPasswordAccount = setPwdVal;
                    else
                        argError ??= "--set-password requires <account>.";
                    break;
                case "--delete-password":
                    hasDisallowedAgentCommand = true;
                    if (TryTakeValue(out var delPwdVal))
                        deletePasswordAccount = delPwdVal;
                    else
                        argError ??= "--delete-password requires <account>.";
                    break;
                case "--list-passwords":
                    hasDisallowedAgentCommand = true;
                    listPasswords = true;
                    break;
                case "--rebind-credentials":
                    hasDisallowedAgentCommand = true;
                    rebindCredentials = true;
                    break;
                case "--list-folders":
                    hasDisallowedAgentCommand = true;
                    listFolders = true;
                    break;
                case "--account":
                    var hasAccVal = TryTakeValue(out var accVal);
                    if (!RecordSingleUse("--account"))
                        break;
                    if (hasAccVal)
                        accountFilter = accVal;
                    else
                        argError ??= "--account requires <name>.";
                    break;
                case "--include-conversations":
                    includeConversations = true;
                    break;
                case "--summary":
                    summary = true;
                    break;
                case "--evidence":
                    evidence = true;
                    break;
                case "--top":
                    if (TryTakeValue(out var topVal))
                    {
                        if (!int.TryParse(topVal, out var parsedTop) || parsedTop <= 0)
                            argError ??= "--top must be a positive integer.";
                        else
                            top = parsedTop;
                    }
                    else
                    {
                        argError ??= "--top requires a number.";
                    }
                    break;
                case "--plan":
                    hasDisallowedAgentCommand = true;
                    plan = true;
                    break;
                case "--allow-incomplete-backfill":
                    allowIncompleteBackfill = true;
                    break;
                case "--thorough-threads":
                    thoroughThreads = true;
                    break;
                case "--apply":
                    hasDisallowedAgentCommand = true;
                    var hasApplyVal = TryTakeValue(out var applyVal);
                    if (!RecordSingleUse("--apply"))
                        break;
                    if (hasApplyVal)
                        applyPlanId = applyVal;
                    else
                        argError ??= "--apply requires <plan_id>.";
                    break;
                case "--undo":
                    hasDisallowedAgentCommand = true;
                    var hasUndoVal = TryTakeValue(out var undoVal);
                    if (!RecordSingleUse("--undo"))
                        break;
                    if (hasUndoVal)
                        undoRunId = undoVal;
                    else
                        argError ??= "--undo requires <run_id>.";
                    break;
                case "--sender":
                    var hasSenderVal = TryTakeValue(out var senderVal);
                    if (!RecordSingleUse("--sender"))
                        break;
                    if (hasSenderVal)
                        senderFilter = senderVal;
                    else
                        argError ??= "--sender requires <address>.";
                    break;
                case "--min-age-days":
                    if (TryTakeValue(out var minAgeVal))
                    {
                        if (!int.TryParse(minAgeVal, out var parsedMinAge) || parsedMinAge <= 0)
                            argError ??= "--min-age-days must be a positive integer.";
                        else
                            minAgeDays = parsedMinAge;
                    }
                    else
                    {
                        argError ??= "--min-age-days requires a number.";
                    }
                    break;
                case "--offset":
                    offsetSpecified = true;
                    if (TryTakeValue(out var offsetVal))
                    {
                        if (!int.TryParse(offsetVal, out var parsedOffset) || parsedOffset < 0)
                            argError ??= "--offset must be a non-negative integer.";
                        else
                            offset = parsedOffset;
                    }
                    else
                    {
                        argError ??= "--offset requires a number.";
                    }
                    break;
                case "--min-count":
                    if (TryTakeValue(out var minCountVal))
                    {
                        if (!int.TryParse(minCountVal, out var parsedMinCount) || parsedMinCount <= 0)
                            argError ??= "--min-count must be a positive integer.";
                        else
                            minCount = parsedMinCount;
                    }
                    else
                    {
                        argError ??= "--min-count requires a number.";
                    }
                    break;
                case "--unverdicted":
                    unverdicted = true;
                    break;
                case "--unsub-only":
                    unsubOnly = true;
                    break;
                case "--sort":
                    sortSpecified = true;
                    if (TryTakeValue(out var sortVal))
                    {
                        sort = sortVal.Trim().ToLowerInvariant();
                        if (sort is not ("count" or "recent"))
                            argError ??= "--sort must be 'count' or 'recent'.";
                    }
                    else
                    {
                        argError ??= "--sort requires count|recent.";
                    }
                    break;
                case "--format":
                    if (TryTakeValue(out var formatVal))
                    {
                        format = formatVal.Trim().ToLowerInvariant();
                        if (format is not ("table" or "md" or "json" or "compact"))
                            argError ??= "--format must be 'table', 'md', 'json', or 'compact'.";
                    }
                    else
                    {
                        argError ??= "--format requires table|md|json|compact.";
                    }
                    break;
                case "--verdict":
                    if (TryTakeValue(out var verdictVal))
                    {
                        verdictFilter = verdictVal.Trim().ToLowerInvariant();
                        if (verdictFilter is not ("keep" or "junk" or "unsure" or "mixed" or "none" or "agent" or "human"))
                            argError ??= "--verdict must be 'keep', 'junk', 'unsure', 'mixed', 'none', 'agent', or 'human'.";
                    }
                    else
                    {
                        argError ??= "--verdict requires keep|junk|unsure|mixed|none|agent|human.";
                    }
                    break;
                case "--schema":
                    schema = true;
                    break;
                case "--query":
                    if (TryTakeValue(out var queryVal, allowEmptyInline: true))
                        query = queryVal;
                    else
                        argError ??= "--query requires a SQL query (values starting with '--' must use --query=...).";
                    break;
                case "--rows":
                    rowsSpecified = true;
                    if (TryTakeValue(out var rowsVal))
                    {
                        if (!int.TryParse(rowsVal, out var parsedRows) || parsedRows <= 0 || parsedRows > MaxQueryRows)
                            argError ??= $"--rows must be an integer between 1 and {MaxQueryRows}.";
                        else
                            rows = parsedRows;
                    }
                    else
                    {
                        argError ??= "--rows requires a number.";
                    }
                    break;
                case "--set-verdict":
                    hasDisallowedAgentCommand = true;
                    if (TryTakeValue(out var svAddr) && HasValueToken(args, i + 1))
                    {
                        setVerdictAddress = svAddr;
                        setVerdictValue = args[++i];
                    }
                    else
                    {
                        argError ??= "--set-verdict requires <sender_address> and <keep|junk|unsure|mixed>.";
                    }
                    break;
                case "--import-verdicts":
                    hasDisallowedAgentCommand = true;
                    if (TryTakeValue(out var importVal))
                        importVerdictsPath = importVal;
                    else
                        argError ??= "--import-verdicts requires <file.csv>.";
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--approve":
                    approve = true;
                    break;
                case "--overwrite-human":
                    overwriteHuman = true;
                    break;
                case "--note":
                    if (TryTakeValue(out var noteVal, allowEmptyInline: true))
                        note = noteVal;
                    else
                        argError ??= "Missing or invalid value for --note (values starting with '--' must use --note=...).";
                    break;
                case "-h":
                case "-?":
                case "/?":
                case "--help":
                    showHelp = true;
                    break;
                default:
                    var suggestion = SuggestFlag(key);
                    argError ??= suggestion is not null
                        ? $"Unknown or incomplete argument: {token}. Did you mean {suggestion}?"
                        : $"Unknown or incomplete argument: {token}";
                    break;
            }

            if (inlineValue is not null && !inlineConsumed)
                argError ??= $"{key} does not take a value.";
        }

        if (argError is null && query is not null && format is "md")
            argError = "--query supports --format compact, json, or table.";

        if (argError is null && evidence)
        {
            if (format is "md")
                argError = "--evidence supports --format compact, json, or table.";
            else if (top > MaxEvidenceTop)
                argError = $"--top for --evidence must be between 1 and {MaxEvidenceTop}.";
            else if (unverdicted && verdictFilter is not null)
                argError = "Cannot combine --unverdicted with --verdict.";
        }

        if (argError is null && summary && unverdicted && verdictFilter is not null)
            argError = "Cannot combine --unverdicted with --verdict.";

        if (argError is null && plan && format is "md")
            argError = "--plan supports --format table, compact, or json.";

        if (argError is null && applyPlanId is not null && string.IsNullOrWhiteSpace(accountFilter))
            argError = "--apply requires --account <name>.";

        if (argError is null && dryRun && importVerdictsPath is null && applyPlanId is null)
            argError = "--dry-run is only supported by --import-verdicts and --apply.";

        return new CliOptions(
            ConfigPath: configPath,
            Limit: limit,
            Backfill: backfill,
            BackfillSize: backfillSize,
            Parallel: parallel,
            Plain: plain,
            Verbose: verbose,
            ShowHelp: showHelp,
            SetPasswordAccount: setPasswordAccount,
            DeletePasswordAccount: deletePasswordAccount,
            ListPasswords: listPasswords,
            ListFolders: listFolders,
            AccountFilter: accountFilter,
            IncludeConversations: includeConversations,
            Error: argError,
            Summary: summary,
            Top: top,
            MinCount: minCount,
            UnsubOnly: unsubOnly,
            Sort: sort,
            Format: format,
            VerdictFilter: verdictFilter,
            Schema: schema,
            Query: query,
            Rows: rows,
            SetVerdictAddress: setVerdictAddress,
            SetVerdictValue: setVerdictValue,
            Note: note,
            Force: force,
            Agent: agent,
            ConfigSpecified: configSpecified,
            StateSpecified: stateSpecified,
            HasDisallowedAgentCommand: hasDisallowedAgentCommand,
            RebindCredentials: rebindCredentials,
            Evidence: evidence,
            Offset: offset,
            Unverdicted: unverdicted,
            ImportVerdictsPath: importVerdictsPath,
            DryRun: dryRun,
            Approve: approve,
            OverwriteHuman: overwriteHuman,
            Plan: plan,
            MinAgeDays: minAgeDays,
            ApplyPlanId: applyPlanId,
            UndoRunId: undoRunId,
            SenderFilter: senderFilter,
            AllowIncompleteBackfill: allowIncompleteBackfill,
            ThoroughThreads: thoroughThreads,
            OffsetSpecified: offsetSpecified,
            SortSpecified: sortSpecified,
            RowsSpecified: rowsSpecified,
            Scan: scan);
    }
}
