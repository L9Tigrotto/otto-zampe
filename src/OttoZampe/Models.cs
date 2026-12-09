using System.Text.Json;
using MailKit;

namespace OttoZampe;

public sealed class AccountConfig
{
    public string Name { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Username { get; set; } = "";
    public string[]? Folders { get; set; }
    public string[]? Aliases { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    public bool? UseSsl { get; set; }
}

public sealed record ServerEndpoint(string Host, int Port, bool UseSsl);

public sealed record FolderEntry(
    string FullName,
    FolderAttributes Attributes,
    int MessageCount);

public sealed record AccountFoldersResult(
    string Account,
    IReadOnlyList<FolderEntry> Folders);

public sealed record MultiAccountFoldersResult(
    List<AccountFoldersResult> Accounts,
    List<ScanError> Errors,
    bool HadError);

public sealed record ScannedMessage(
    string Account,
    string Folder,
    uint Uid,
    string FromAddress,
    string Subject,
    DateTimeOffset? Date,
    string? ListUnsubscribe,
    string? ListId,
    ulong? GmailMessageId = null,
    ulong? GmailThreadId = null,
    string? MessageId = null,
    string? InReplyTo = null,
    string? References = null,
    string? FromDisplay = null,
    uint UidValidity = 0,
    IReadOnlyList<string>? GmailLabels = null,
    bool IsConversation = false,
    bool IsJunkFolder = false);

public sealed record FolderProgress(
    string Account,
    string Folder,
    int ScannedApprox,
    int TotalMessages);

public sealed record PendingStateUpdate(
    string Account,
    string Folder,
    uint UidValidity,
    uint MinUid,
    uint MaxUid,
    int ScannedCount,
    bool IsReset = false,
    string? SpecialUse = null,
    IReadOnlyList<uint>? RemovedUids = null)
{
    // Prune-only: no new mail was fetched, so folder_state coverage must not change.
    public bool IsPruneOnly => !IsReset && MaxUid == 0 && RemovedUids is { Count: > 0 };
}

public sealed record FolderScanResult(
    List<ScannedMessage> Messages,
    FolderProgress Progress,
    PendingStateUpdate? PendingUpdate,
    Exception? Failure = null);

public sealed record ScanOptions(
    int Limit = 2000,
    bool Backfill = false,
    int BackfillSize = 5000,
    bool IncludeConversations = false);

public sealed record AccountScanResult(
    List<ScannedMessage> Messages,
    List<FolderProgress> FolderProgress,
    List<PendingStateUpdate> PendingStateUpdates,
    List<string> FailedFolders,
    int SkippedConversations = 0,
    List<ScannedMessage>? PersistedMessages = null);

public sealed record ScanError(
    string Scope,
    string Message,
    Exception? Exception = null);

public sealed record MultiAccountScanResult(
    List<ScannedMessage> Messages,
    List<FolderProgress> FolderProgress,
    List<PendingStateUpdate> PendingStateUpdates,
    List<ScanError> Errors,
    bool HadError,
    int SkippedConversations = 0,
    List<ScannedMessage>? PersistedMessages = null);

public sealed record CliOptions(
    string ConfigPath,
    int Limit,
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
    bool Summary = false,
    int Top = 30,
    int MinCount = 1,
    bool UnsubOnly = false,
    string Sort = "count",
    string? Format = null,
    string? VerdictFilter = null,
    bool Schema = false,
    string? Query = null,
    int Rows = 200,
    string? SetVerdictAddress = null,
    string? SetVerdictValue = null,
    string? Note = null,
    bool Force = false,
    bool Agent = false,
    bool ConfigSpecified = false,
    bool StateSpecified = false,
    bool HasDisallowedAgentCommand = false,
    bool RebindCredentials = false,
    bool Evidence = false,
    int Offset = 0,
    bool Unverdicted = false,
    bool MinCountSpecified = false,
    string? ImportVerdictsPath = null,
    bool DryRun = false,
    bool Approve = false,
    bool OverwriteHuman = false,
    bool Plan = false,
    int? MinAgeDays = null,
    bool TopSpecified = false,
    string? ApplyPlanId = null,
    string? UndoRunId = null,
    string? SenderFilter = null,
    bool LimitSpecified = false,
    bool AllowIncompleteBackfill = false,
    bool ThoroughThreads = false)
{
    public const int MaxDefaultParallelism = 6;
    public const int DefaultQueryRows = 200;
    public const int MaxQueryRows = 2000;
    public const int DefaultEvidenceTop = 30;
    public const int MaxEvidenceTop = 200;
    public const int DefaultEvidenceMinCount = 3;

    private static bool HasValueToken(string[] args, int index) =>
        index < args.Length && !args[index].StartsWith("--", StringComparison.Ordinal);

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
        var limit = 2000;
        var backfill = false;
        var backfillSize = 5000;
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
        var top = 30;
        var offset = 0;
        var minCount = 1;
        var minCountSpecified = false;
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
        var topSpecified = false;
        string? applyPlanId = null;
        string? undoRunId = null;
        string? senderFilter = null;
        var limitSpecified = false;
        var allowIncompleteBackfill = false;
        var thoroughThreads = false;
        string? argError = null;

        for (int i = 0; i < args.Length; i++)
        {
            var token = args[i];

            if (token.StartsWith("--note=", StringComparison.Ordinal))
            {
                note = token["--note=".Length..];
                continue;
            }

            if (token.StartsWith("--query=", StringComparison.Ordinal))
            {
                query = token["--query=".Length..];
                continue;
            }

            if (token.StartsWith("--config=", StringComparison.Ordinal))
            {
                configSpecified = true;
                var val = token["--config=".Length..];
                if (val.Length == 0)
                    argError ??= "Unknown or incomplete argument: --config";
                else
                    configPath = val;
                continue;
            }

            if (token.StartsWith("--state=", StringComparison.Ordinal))
            {
                stateSpecified = true;
                argError ??= "Unknown or incomplete argument: --state";
                continue;
            }

            if (token.StartsWith("--import-verdicts=", StringComparison.Ordinal))
            {
                hasDisallowedAgentCommand = true;
                var val = token["--import-verdicts=".Length..];
                if (val.Length == 0)
                    argError ??= "--import-verdicts requires <file.csv>.";
                else
                    importVerdictsPath = val;
                continue;
            }

            if (token.StartsWith("--apply=", StringComparison.Ordinal))
            {
                hasDisallowedAgentCommand = true;
                var val = token["--apply=".Length..];
                if (val.Length == 0)
                    argError ??= "--apply requires <plan_id>.";
                else
                    applyPlanId = val;
                continue;
            }

            if (token.StartsWith("--undo=", StringComparison.Ordinal))
            {
                hasDisallowedAgentCommand = true;
                var val = token["--undo=".Length..];
                if (val.Length == 0)
                    argError ??= "--undo requires <run_id>.";
                else
                    undoRunId = val;
                continue;
            }

            if (token.StartsWith("--sender=", StringComparison.Ordinal))
            {
                var val = token["--sender=".Length..];
                if (val.Length == 0)
                    argError ??= "--sender requires <address>.";
                else
                    senderFilter = val;
                continue;
            }

            switch (token)
            {
                case "--config" when HasValueToken(args, i + 1):
                    configSpecified = true;
                    configPath = args[++i];
                    break;
                case "--config":
                    configSpecified = true;
                    argError ??= "Unknown or incomplete argument: --config";
                    break;
                case "--state" when HasValueToken(args, i + 1):
                    stateSpecified = true;
                    i++;
                    argError ??= "Unknown or incomplete argument: --state";
                    break;
                case "--state":
                    stateSpecified = true;
                    argError ??= "Unknown or incomplete argument: --state";
                    break;
                case "--agent":
                    agent = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "--limit" when HasValueToken(args, i + 1):
                    limitSpecified = true;
                    if (!int.TryParse(args[++i], out limit) || limit <= 0)
                        argError ??= "--limit must be a positive integer.";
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
                    topSpecified = true;
                    if (!int.TryParse(args[++i], out top) || top <= 0)
                        argError ??= "--top must be a positive integer.";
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
                case "--apply" when HasValueToken(args, i + 1):
                    hasDisallowedAgentCommand = true;
                    applyPlanId = args[++i];
                    break;
                case "--apply":
                    hasDisallowedAgentCommand = true;
                    argError ??= "--apply requires <plan_id>.";
                    break;
                case "--undo" when HasValueToken(args, i + 1):
                    hasDisallowedAgentCommand = true;
                    undoRunId = args[++i];
                    break;
                case "--undo":
                    hasDisallowedAgentCommand = true;
                    argError ??= "--undo requires <run_id>.";
                    break;
                case "--sender" when HasValueToken(args, i + 1):
                    senderFilter = args[++i];
                    break;
                case "--sender":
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
                    minCountSpecified = true;
                    if (!int.TryParse(args[++i], out minCount) || minCount <= 0)
                        argError ??= "--min-count must be a positive integer.";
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
                case "--query" when HasValueToken(args, i + 1):
                    query = args[++i];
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
                case "--import-verdicts" when HasValueToken(args, i + 1):
                    hasDisallowedAgentCommand = true;
                    importVerdictsPath = args[++i];
                    break;
                case "--import-verdicts":
                    hasDisallowedAgentCommand = true;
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
                case "--note" when HasValueToken(args, i + 1):
                    note = args[++i];
                    break;
                case "--note":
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
            configPath,
            limit,
            backfill,
            backfillSize,
            parallel,
            plain,
            verbose,
            showHelp,
            setPasswordAccount,
            deletePasswordAccount,
            listPasswords,
            listFolders,
            accountFilter,
            includeConversations,
            argError,
            summary,
            top,
            minCount,
            unsubOnly,
            sort,
            format,
            verdictFilter,
            schema,
            query,
            rows,
            setVerdictAddress,
            setVerdictValue,
            note,
            force,
            agent,
            configSpecified,
            stateSpecified,
            hasDisallowedAgentCommand,
            rebindCredentials,
            evidence,
            offset,
            unverdicted,
            minCountSpecified,
            importVerdictsPath,
            dryRun,
            approve,
            overwriteHuman,
            plan,
            minAgeDays,
            topSpecified,
            applyPlanId,
            undoRunId,
            senderFilter,
            limitSpecified,
            allowIncompleteBackfill,
            thoroughThreads);
    }
}

public interface IScanReporter
{
    void ReportStatus(string account, string? folder, string message);
    void ReportProgress(string account, string folder, int done, int total);
    void ReportFolderFinished(string account, string folder, string? note = null);
    void ReportFolderFailed(string account, string folder, Exception exception);
}

public static class ConfigLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private sealed class AccountsFile
    {
        public List<AccountConfig>? Accounts { get; set; }
    }

    public static List<AccountConfig> Load(string path)
    {
        var json = File.ReadAllText(path);
        List<AccountConfig>? accounts;

        using (var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        }))
        {
            accounts = doc.RootElement.ValueKind == JsonValueKind.Array
                ? JsonSerializer.Deserialize<List<AccountConfig>>(json, JsonOptions)
                : JsonSerializer.Deserialize<AccountsFile>(json, JsonOptions)?.Accounts;
        }

        if (accounts is null || accounts.Count == 0)
            throw new InvalidOperationException($"No accounts found in '{path}'.");

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var account in accounts)
        {
            if (string.IsNullOrWhiteSpace(account.Name))
                throw new InvalidOperationException("Every account must have a non-empty 'name'.");
            if (string.IsNullOrWhiteSpace(account.Username))
                throw new InvalidOperationException($"Account '{account.Name}' must have a non-empty 'username'.");
            if (string.IsNullOrWhiteSpace(account.Provider))
                throw new InvalidOperationException($"Account '{account.Name}' must have a 'provider'.");

            account.Name = account.Name.Trim();
            if (!seenNames.Add(account.Name))
                throw new InvalidOperationException($"Duplicate account name '{account.Name}' (account names are compared case-insensitively).");
            account.Username = account.Username.Trim();
            account.Provider = account.Provider.Trim();
            account.Folders = account.Folders is { Length: > 0 }
                ? account.Folders.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()).ToArray()
                : ["INBOX"];

            if (account.Folders.Length == 0)
                account.Folders = ["INBOX"];

            account.Aliases = account.Aliases is { Length: > 0 }
                ? account.Aliases.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).ToArray()
                : null;

            _ = ResolveEndpoint(account);
        }

        return accounts;
    }

    public static ServerEndpoint ResolveEndpoint(AccountConfig account) =>
        account.Provider.Trim().ToLowerInvariant() switch
        {
            "gmail" => new ServerEndpoint("imap.gmail.com", 993, true),
            "outlook" => new ServerEndpoint("outlook.office365.com", 993, true),
            "icloud" => new ServerEndpoint("imap.mail.me.com", 993, true),
            "yahoo" => new ServerEndpoint("imap.mail.yahoo.com", 993, true),
            "custom" => ResolveCustom(account),
            _ => throw new InvalidOperationException(
                $"Unknown provider '{account.Provider}' for account '{account.Name}'. Use gmail, outlook, icloud, yahoo, or custom.")
        };

    private static ServerEndpoint ResolveCustom(AccountConfig account)
    {
        if (string.IsNullOrWhiteSpace(account.Host))
            throw new InvalidOperationException($"Custom account '{account.Name}' requires 'host'.");
        if (account.Port is null or <= 0 or > 65535)
            throw new InvalidOperationException($"Custom account '{account.Name}' requires a valid 'port' (1-65535).");

        return new ServerEndpoint(account.Host.Trim(), account.Port.Value, account.UseSsl ?? true);
    }

    public static string PasswordEnvVarName(string accountName) =>
        $"OTTOZAMPE_PASS_{accountName.Trim().ToUpperInvariant()}";

    public static (string StatePath, string ReportsDir) ResolveOutputPaths(string configPath)
    {
        var configDir = Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? Environment.CurrentDirectory;
        return (Path.Combine(configDir, "state.db"), Path.Combine(configDir, "reports"));
    }

    public static bool IsNonDefaultConfigPath(string configPath, string? defaultWorkingDir = null)
    {
        var defaultPath = string.IsNullOrWhiteSpace(defaultWorkingDir)
            ? Path.GetFullPath("accounts.json")
            : Path.Combine(Path.GetFullPath(defaultWorkingDir), "accounts.json");
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return !string.Equals(Path.GetFullPath(configPath), defaultPath, comparison);
    }

    public static string ResolveAgentStatePath(
        Func<string, string?>? getEnvVar = null,
        string? defaultDir = null)
    {
        var home = (getEnvVar ?? Environment.GetEnvironmentVariable)("OTTOZAMPE_HOME");
        if (!string.IsNullOrWhiteSpace(home))
            return Path.Combine(Path.GetFullPath(home.Trim()), "state.db");

        if (!string.IsNullOrWhiteSpace(defaultDir))
            return Path.Combine(Path.GetFullPath(defaultDir), "state.db");

        var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        var parentDir = Path.GetDirectoryName(baseDir) ?? baseDir;
        return Path.Combine(parentDir, "state.db");
    }
}
