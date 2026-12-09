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
    bool ThoroughThreads)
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

    private static bool HasValueToken(string[] args, int index) =>
        index < args.Length && !args[index].StartsWith("--", StringComparison.Ordinal);

    private static bool SupportsInlineValue(string key) => key is
        "--note" or "--query" or "--config" or "--state" or
        "--import-verdicts" or "--apply" or "--undo" or "--sender";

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
        string? argError = null;

        for (int i = 0; i < args.Length; i++)
        {
            var token = args[i];
            var key = token;
            string? inlineValue = null;
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = token.IndexOf('=');
                if (eq > 2 && SupportsInlineValue(token[..eq]))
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
                    if (TryTakeValue(out var cfgVal))
                        configPath = cfgVal;
                    else
                        argError ??= "Unknown or incomplete argument: --config";
                    break;
                case "--state":
                    stateSpecified = true;
                    if (inlineValue is null && HasValueToken(args, i + 1))
                        i++;
                    argError ??= "Unknown or incomplete argument: --state";
                    break;
                case "--agent":
                    agent = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "--limit" when HasValueToken(args, i + 1):
                    if (!int.TryParse(args[++i], out var parsedLimit) || parsedLimit <= 0)
                        argError ??= "--limit must be a positive integer.";
                    else
                        limit = parsedLimit;
                    break;
                case "--backfill":
                    backfill = true;
                    break;
                case "--backfill-size" when HasValueToken(args, i + 1):
                    if (!int.TryParse(args[++i], out backfillSize) || backfillSize <= 0)
                        argError ??= "--backfill-size must be a positive integer.";
                    break;
                case "--parallel" when HasValueToken(args, i + 1):
                    if (!int.TryParse(args[++i], out var parsedParallel) || parsedParallel <= 0)
                        argError ??= "--parallel must be a positive integer.";
                    else
                        parallel = parsedParallel;
                    break;
                case "--plain":
                    plain = true;
                    break;
                case "--verbose":
                    verbose = true;
                    break;
                case "--set-password" when HasValueToken(args, i + 1):
                    hasDisallowedAgentCommand = true;
                    setPasswordAccount = args[++i];
                    break;
                case "--set-password":
                    hasDisallowedAgentCommand = true;
                    argError ??= "Unknown or incomplete argument: --set-password";
                    break;
                case "--delete-password" when HasValueToken(args, i + 1):
                    hasDisallowedAgentCommand = true;
                    deletePasswordAccount = args[++i];
                    break;
                case "--delete-password":
                    hasDisallowedAgentCommand = true;
                    argError ??= "Unknown or incomplete argument: --delete-password";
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
                case "--account" when HasValueToken(args, i + 1):
                    accountFilter = args[++i];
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
                case "--top" when HasValueToken(args, i + 1):
                    if (!int.TryParse(args[++i], out var parsedTop) || parsedTop <= 0)
                        argError ??= "--top must be a positive integer.";
                    else
                        top = parsedTop;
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
                    if (TryTakeValue(out var applyVal))
                        applyPlanId = applyVal;
                    else
                        argError ??= "--apply requires <plan_id>.";
                    break;
                case "--undo":
                    hasDisallowedAgentCommand = true;
                    if (TryTakeValue(out var undoVal))
                        undoRunId = undoVal;
                    else
                        argError ??= "--undo requires <run_id>.";
                    break;
                case "--sender":
                    if (TryTakeValue(out var senderVal))
                        senderFilter = senderVal;
                    else
                        argError ??= "--sender requires <address>.";
                    break;
                case "--min-age-days" when HasValueToken(args, i + 1):
                    if (!int.TryParse(args[++i], out var parsedMinAge) || parsedMinAge <= 0)
                        argError ??= "--min-age-days must be a positive integer.";
                    else
                        minAgeDays = parsedMinAge;
                    break;
                case "--offset" when HasValueToken(args, i + 1):
                    if (!int.TryParse(args[++i], out offset) || offset < 0)
                        argError ??= "--offset must be a non-negative integer.";
                    break;
                case "--min-count" when HasValueToken(args, i + 1):
                    if (!int.TryParse(args[++i], out var parsedMinCount) || parsedMinCount <= 0)
                        argError ??= "--min-count must be a positive integer.";
                    else
                        minCount = parsedMinCount;
                    break;
                case "--unverdicted":
                    unverdicted = true;
                    break;
                case "--unsub-only":
                    unsubOnly = true;
                    break;
                case "--sort" when HasValueToken(args, i + 1):
                    sort = args[++i].Trim().ToLowerInvariant();
                    if (sort is not ("count" or "recent"))
                        argError ??= "--sort must be 'count' or 'recent'.";
                    break;
                case "--format" when HasValueToken(args, i + 1):
                    format = args[++i].Trim().ToLowerInvariant();
                    if (format is not ("table" or "md" or "json" or "compact"))
                        argError ??= "--format must be 'table', 'md', 'json', or 'compact'.";
                    break;
                case "--verdict" when HasValueToken(args, i + 1):
                    verdictFilter = args[++i].Trim().ToLowerInvariant();
                    if (verdictFilter is not ("keep" or "junk" or "unsure" or "mixed" or "none" or "agent" or "human"))
                        argError ??= "--verdict must be 'keep', 'junk', 'unsure', 'mixed', 'none', 'agent', or 'human'.";
                    break;
                case "--schema":
                    schema = true;
                    break;
                case "--query":
                    if (TryTakeValue(out var queryVal, allowEmptyInline: true))
                        query = queryVal;
                    else
                        argError ??= $"Unknown or incomplete argument: {token}";
                    break;
                case "--rows" when HasValueToken(args, i + 1):
                    if (!int.TryParse(args[++i], out rows) || rows <= 0 || rows > MaxQueryRows)
                        argError ??= $"--rows must be an integer between 1 and {MaxQueryRows}.";
                    break;
                case "--set-verdict" when HasValueToken(args, i + 1) && HasValueToken(args, i + 2):
                    hasDisallowedAgentCommand = true;
                    setVerdictAddress = args[++i];
                    setVerdictValue = args[++i];
                    break;
                case "--set-verdict":
                    hasDisallowedAgentCommand = true;
                    argError ??= "--set-verdict requires <sender_address> and <keep|junk|unsure|mixed>.";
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
                case "--help":
                    showHelp = true;
                    break;
                default:
                    argError ??= $"Unknown or incomplete argument: {token}";
                    break;
            }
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

        if (argError is null && plan && format is "md")
            argError = "--plan supports --format table, compact, or json.";

        if (argError is null && applyPlanId is not null && string.IsNullOrWhiteSpace(accountFilter))
            argError = "--apply requires --account <name>.";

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
            ThoroughThreads: thoroughThreads);
    }
}
