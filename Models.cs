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
    string? References = null);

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
    bool IsReset = false);

public sealed record FolderScanResult(
    List<ScannedMessage> Messages,
    FolderProgress Progress,
    PendingStateUpdate? PendingUpdate);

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
    int SkippedConversations = 0);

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
    int SkippedConversations = 0);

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
    string? Error)
{
    public const int MaxDefaultParallelism = 6;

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
        var listFolders = false;
        string? accountFilter = null;
        var includeConversations = false;
        string? argError = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config" when i + 1 < args.Length:
                    configPath = args[++i];
                    break;
                case "--limit" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out limit) || limit <= 0)
                        argError ??= "--limit must be a positive integer.";
                    break;
                case "--backfill":
                    backfill = true;
                    break;
                case "--backfill-size" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out backfillSize) || backfillSize <= 0)
                        argError ??= "--backfill-size must be a positive integer.";
                    break;
                case "--parallel" when i + 1 < args.Length:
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
                case "--set-password" when i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal):
                    setPasswordAccount = args[++i];
                    break;
                case "--delete-password" when i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal):
                    deletePasswordAccount = args[++i];
                    break;
                case "--list-passwords":
                    listPasswords = true;
                    break;
                case "--list-folders":
                    listFolders = true;
                    break;
                case "--account" when i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal):
                    accountFilter = args[++i];
                    break;
                case "--include-conversations":
                    includeConversations = true;
                    break;
                case "-h":
                case "--help":
                    showHelp = true;
                    break;
                default:
                    argError ??= $"Unknown or incomplete argument: {args[i]}";
                    break;
            }
        }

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
            argError);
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
}
