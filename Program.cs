using OttoZampe;

var configPath = "accounts.json";
var limit = 2000;
var backfill = false;
var backfillSize = 5000;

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

if (!File.Exists(configPath))
{
    Console.Error.WriteLine($"Config file not found: {configPath}");
    return 1;
}

List<AccountConfig> accounts;
try
{
    accounts = ConfigLoader.Load(configPath);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Invalid config '{configPath}': {ex.Message}");
    return 1;
}

var (statePath, reportsDir) = ConfigLoader.ResolveOutputPaths(configPath);
var options = new ScanOptions(Limit: limit, Backfill: backfill, BackfillSize: backfillSize);
var allMessages = new List<ScannedMessage>();
var allProgress = new List<FolderProgress>();
var allPendingUpdates = new List<PendingStateUpdate>();
var hadError = false;

using var state = new StateStore(statePath, Console.Out);

foreach (var account in accounts)
{
    var envVar = ConfigLoader.PasswordEnvVarName(account.Name);
    var password = Environment.GetEnvironmentVariable(envVar);
    if (string.IsNullOrEmpty(password))
    {
        Console.Error.WriteLine($"[{account.Name}] Missing environment variable {envVar}. Skipping account.");
        hadError = true;
        continue;
    }

    try
    {
        var result = await ImapScanner.ScanAccountAsync(account, password, state, options, Console.Out, Console.Error);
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

static void PrintUsage()
{
    Console.WriteLine("Usage: dotnet run -- [--config accounts.json] [--limit 2000] [--backfill] [--backfill-size 5000]");
}
