using OttoZampe;

var configPath = "accounts.json";
var limit = 2000;
var backfill = false;
var backfillSize = 5000;
string? setPasswordAccount = null;
string? deletePasswordAccount = null;
var listPasswords = false;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--config" when i + 1 < args.Length:
            configPath = args[++i];
            break;
        case "--limit" when i + 1 < args.Length:
            if (!int.TryParse(args[++i], out limit) || limit <= 0)
            {
                Console.Error.WriteLine("Error: --limit must be a positive integer.");
                return 1;
            }
            break;
        case "--backfill":
            backfill = true;
            break;
        case "--backfill-size" when i + 1 < args.Length:
            if (!int.TryParse(args[++i], out backfillSize) || backfillSize <= 0)
            {
                Console.Error.WriteLine("Error: --backfill-size must be a positive integer.");
                return 1;
            }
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
        case "-h":
        case "--help":
            PrintUsage();
            return 0;
        default:
            Console.Error.WriteLine($"Unknown or incomplete argument: {args[i]}");
            PrintUsage();
            return 1;
    }
}

var passwordCommandCount =
    (setPasswordAccount is not null ? 1 : 0) +
    (deletePasswordAccount is not null ? 1 : 0) +
    (listPasswords ? 1 : 0);

if (passwordCommandCount > 1)
{
    Console.Error.WriteLine("Error: specify only one of --set-password, --delete-password, or --list-passwords.");
    return 1;
}

var resolver = new PasswordResolver(new WindowsCredentialStore());

if (setPasswordAccount is not null)
{
    if (string.IsNullOrWhiteSpace(setPasswordAccount))
    {
        Console.Error.WriteLine("Error: account name cannot be empty.");
        return 1;
    }

    if (!resolver.IsStoreAvailable)
    {
        var envVar = ConfigLoader.PasswordEnvVarName(setPasswordAccount);
        Console.Error.WriteLine($"Windows Credential Manager is only available on Windows. Set environment variable {envVar} instead.");
        return 1;
    }

    if (!TryLoadAccounts(configPath, out var configuredAccounts))
        return 1;

    var matched = configuredAccounts.FirstOrDefault(
        a => string.Equals(a.Name, setPasswordAccount.Trim(), StringComparison.OrdinalIgnoreCase));
    if (matched is null)
    {
        Console.Error.WriteLine($"Account '{setPasswordAccount}' not found in '{configPath}'.");
        return 1;
    }

    if (Console.IsInputRedirected)
    {
        Console.Error.WriteLine("Error: interactive terminal required to read password without echo.");
        return 1;
    }

    Console.Write($"Password for '{matched.Name}': ");
    var rawPassword = PasswordResolver.ReadPasswordHidden(() => Console.ReadKey(intercept: true), Console.Out);

    try
    {
        resolver.StorePassword(matched.Name, rawPassword);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Failed to store credential: {ex.Message}");
        return 1;
    }

    Console.WriteLine("Stored.");
    return 0;
}

if (deletePasswordAccount is not null)
{
    if (string.IsNullOrWhiteSpace(deletePasswordAccount))
    {
        Console.Error.WriteLine("Error: account name cannot be empty.");
        return 1;
    }

    if (!resolver.IsStoreAvailable)
    {
        Console.Error.WriteLine("Windows Credential Manager is only available on Windows.");
        return 1;
    }

    try
    {
        var normalized = PasswordResolver.NormalizeAccountName(deletePasswordAccount);
        var deleted = resolver.DeletePassword(normalized);
        Console.WriteLine(deleted
            ? $"Deleted stored credential for '{normalized}'."
            : $"No stored credential found for '{normalized}'.");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Failed to delete credential: {ex.Message}");
        return 1;
    }
}

if (listPasswords)
{
    if (!TryLoadAccounts(configPath, out var configuredAccounts))
        return 1;

    if (!resolver.IsStoreAvailable)
        Console.Error.WriteLine("Windows Credential Manager is not available on this OS.");

    try
    {
        foreach (var account in configuredAccounts)
        {
            var exists = resolver.HasStoredPassword(account.Name);
            Console.WriteLine($"{account.Name}: {(exists ? "yes" : "no")}");
        }
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Failed to query credentials: {ex.Message}");
        return 1;
    }
}

if (!TryLoadAccounts(configPath, out var accounts))
    return 1;

var (statePath, reportsDir) = ConfigLoader.ResolveOutputPaths(configPath);
var options = new ScanOptions(Limit: limit, Backfill: backfill, BackfillSize: backfillSize);
var allMessages = new List<ScannedMessage>();
var allProgress = new List<FolderProgress>();
var allPendingUpdates = new List<PendingStateUpdate>();
var hadError = false;

using var state = new StateStore(statePath, Console.Out);

foreach (var account in accounts)
{
    PasswordResolutionResult resolution;
    try
    {
        resolution = resolver.Resolve(account.Name);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[{account.Name}] Credential lookup failed: {ex.Message}. Skipping account.");
        hadError = true;
        continue;
    }

    if (resolution.Resolved is null)
    {
        Console.Error.WriteLine($"[{account.Name}] {resolution.ErrorMessage} Skipping account.");
        hadError = true;
        continue;
    }

    Console.WriteLine($"[{account.Name}] Using password from {resolution.Resolved.SourceLabel}.");

    try
    {
        var result = await ImapScanner.ScanAccountAsync(
            account,
            resolution.Resolved.Password,
            state,
            options,
            Console.Out,
            Console.Error);
        allMessages.AddRange(result.Messages);
        allProgress.AddRange(result.FolderProgress);
        allPendingUpdates.AddRange(result.PendingStateUpdates);
        if (result.FailedFolders.Count > 0)
            hadError = true;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[{account.Name}] Scan failed: {ex.Message}");
        hadError = true;
    }
}

string reportPath;
try
{
    reportPath = Reporter.WriteReportAndCommit(
        reportsDir,
        DateTimeOffset.Now,
        allMessages,
        allProgress,
        state,
        allPendingUpdates);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Failed to write report or save state: {ex.Message}");
    return 1;
}

var label = backfill ? "backfilled" : "new";
Console.WriteLine($"Report written to {reportPath} ({allMessages.Count} {label} message(s)).");

return hadError ? 1 : 0;

static bool TryLoadAccounts(string path, out List<AccountConfig> accounts)
{
    if (!File.Exists(path))
    {
        Console.Error.WriteLine($"Config file not found: {path}");
        accounts = [];
        return false;
    }

    try
    {
        accounts = ConfigLoader.Load(path);
        return true;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Invalid config '{path}': {ex.Message}");
        accounts = [];
        return false;
    }
}

static void PrintUsage()
{
    Console.WriteLine("Usage:");
    Console.WriteLine("  dotnet run -- [--config accounts.json] [--limit 2000] [--backfill] [--backfill-size 5000]");
    Console.WriteLine("  dotnet run -- --set-password <account> [--config accounts.json]");
    Console.WriteLine("  dotnet run -- --delete-password <account>");
    Console.WriteLine("  dotnet run -- --list-passwords [--config accounts.json]");
}
