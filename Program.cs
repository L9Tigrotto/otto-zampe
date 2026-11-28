using System.Diagnostics;
using OttoZampe;

var configPath = "accounts.json";
var limit = 2000;
var backfill = false;
var backfillSize = 5000;
var plain = false;
var verbose = false;
var showHelp = false;
string? setPasswordAccount = null;
string? deletePasswordAccount = null;
var listPasswords = false;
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
        case "-h":
        case "--help":
            showHelp = true;
            break;
        default:
            argError ??= $"Unknown or incomplete argument: {args[i]}";
            break;
    }
}

var ui = ConsoleUi.CreateDefault(plain, verbose);

if (showHelp && argError is null)
{
    ui.WriteUsage();
    return 0;
}

if (argError is not null)
{
    ui.WriteError(argError);
    ui.WriteUsage();
    return 1;
}

var passwordCommandCount =
    (setPasswordAccount is not null ? 1 : 0) +
    (deletePasswordAccount is not null ? 1 : 0) +
    (listPasswords ? 1 : 0);

if (passwordCommandCount > 1)
{
    ui.WriteError("Specify only one of --set-password, --delete-password, or --list-passwords.");
    return 1;
}

var resolver = new PasswordResolver(new WindowsCredentialStore());

if (setPasswordAccount is not null)
{
    if (string.IsNullOrWhiteSpace(setPasswordAccount))
    {
        ui.WriteError("Account name cannot be empty.");
        return 1;
    }

    if (!resolver.IsStoreAvailable)
    {
        var envVar = ConfigLoader.PasswordEnvVarName(setPasswordAccount);
        ui.WriteError($"Windows Credential Manager is only available on Windows. Set environment variable {envVar} instead.");
        return 1;
    }

    if (!TryLoadAccounts(configPath, ui, out var configuredAccounts))
        return 1;

    var matched = configuredAccounts.FirstOrDefault(
        a => string.Equals(a.Name, setPasswordAccount.Trim(), StringComparison.OrdinalIgnoreCase));
    if (matched is null)
    {
        ui.WriteError($"Account '{setPasswordAccount}' not found in '{configPath}'.");
        return 1;
    }

    if (Console.IsInputRedirected)
    {
        ui.WriteError("Interactive terminal required to read password without echo.");
        return 1;
    }

    ui.WritePasswordPrompt(matched.Name);
    var rawPassword = PasswordResolver.ReadPasswordHidden(() => Console.ReadKey(intercept: true), Console.Out);

    try
    {
        resolver.StorePassword(matched.Name, rawPassword);
    }
    catch (Exception ex)
    {
        ui.WriteError($"Failed to store credential: {ex.Message}", ex);
        return 1;
    }

    ui.WriteSuccess($"Stored credential for '{PasswordResolver.NormalizeAccountName(matched.Name)}'.");
    return 0;
}

if (deletePasswordAccount is not null)
{
    if (string.IsNullOrWhiteSpace(deletePasswordAccount))
    {
        ui.WriteError("Account name cannot be empty.");
        return 1;
    }

    if (!resolver.IsStoreAvailable)
    {
        ui.WriteError("Windows Credential Manager is only available on Windows.");
        return 1;
    }

    try
    {
        var normalized = PasswordResolver.NormalizeAccountName(deletePasswordAccount);
        var deleted = resolver.DeletePassword(normalized);
        if (deleted)
            ui.WriteSuccess($"Deleted stored credential for '{normalized}'.");
        else
            ui.WriteInfo($"No stored credential found for '{normalized}'.");
        return 0;
    }
    catch (Exception ex)
    {
        ui.WriteError($"Failed to delete credential: {ex.Message}", ex);
        return 1;
    }
}

if (listPasswords)
{
    if (!TryLoadAccounts(configPath, ui, out var configuredAccounts))
        return 1;

    if (!resolver.IsStoreAvailable)
        ui.WriteWarning("Windows Credential Manager is not available on this OS.");

    try
    {
        var entries = configuredAccounts
            .Select(account => (account.Name, resolver.HasStoredPassword(account.Name)))
            .ToList();
        ui.WritePasswordList(entries);
        return 0;
    }
    catch (Exception ex)
    {
        ui.WriteError($"Failed to query credentials: {ex.Message}", ex);
        return 1;
    }
}

if (!TryLoadAccounts(configPath, ui, out var accounts))
    return 1;

var stopwatch = Stopwatch.StartNew();
var (statePath, reportsDir) = ConfigLoader.ResolveOutputPaths(configPath);
var options = new ScanOptions(Limit: limit, Backfill: backfill, BackfillSize: backfillSize);
var allMessages = new List<ScannedMessage>();
var allProgress = new List<FolderProgress>();
var allPendingUpdates = new List<PendingStateUpdate>();
var errors = new List<ScanError>();
var hadError = false;

ui.WriteHeader(accounts, backfill);

var schemaLog = new StringWriter();
using var state = new StateStore(statePath, schemaLog);
var schemaMessage = schemaLog.ToString().Trim();
if (schemaMessage.Length > 0)
    ui.WriteWarning(schemaMessage);

await ui.RunWithProgressAsync(accounts, async reporter =>
{
    var trackingReporter = new ForwardingScanReporter(reporter, (accountName, folderName, ex) =>
    {
        errors.Add(new ScanError($"{accountName}/{folderName}", ex.Message, ex));
        hadError = true;
    });

    foreach (var account in accounts)
    {
        var folders = account.Folders ?? ["INBOX"];

        PasswordResolutionResult resolution;
        try
        {
            resolution = resolver.Resolve(account.Name);
        }
        catch (Exception ex)
        {
            errors.Add(new ScanError(account.Name, $"Credential lookup failed: {ex.Message}", ex));
            MarkAccountFoldersFailed(reporter, account.Name, folders, ex);
            hadError = true;
            continue;
        }

        if (resolution.Resolved is null)
        {
            var errMsg = resolution.ErrorMessage ?? "No password found.";
            errors.Add(new ScanError(account.Name, errMsg));
            MarkAccountFoldersFailed(reporter, account.Name, folders, new InvalidOperationException(errMsg));
            hadError = true;
            continue;
        }

        reporter.ReportStatus(account.Name, null, $"password from {resolution.Resolved.SourceLabel}");

        try
        {
            var result = await ImapScanner.ScanAccountAsync(
                account,
                resolution.Resolved.Password,
                state,
                options,
                trackingReporter);
            allMessages.AddRange(result.Messages);
            allProgress.AddRange(result.FolderProgress);
            allPendingUpdates.AddRange(result.PendingStateUpdates);
            if (result.FailedFolders.Count > 0)
                hadError = true;
        }
        catch (Exception ex)
        {
            errors.Add(new ScanError(account.Name, $"Scan failed: {ex.Message}", ex));
            MarkAccountFoldersFailed(reporter, account.Name, folders, ex);
            hadError = true;
        }
    }
});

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
    ui.WriteErrors([.. errors, new ScanError("report", $"Failed to write report or save state: {ex.Message}", ex)]);
    return 1;
}

stopwatch.Stop();
var groups = Reporter.GroupBySender(allMessages);
ui.WriteSummary(groups, allMessages.Count, backfill, allProgress);
ui.WriteErrors(errors);
ui.WriteFooter(reportPath, stopwatch.Elapsed);

return hadError ? 1 : 0;

static void MarkAccountFoldersFailed(IScanReporter reporter, string accountName, IReadOnlyList<string> folders, Exception ex)
{
    foreach (var folder in folders)
        reporter.ReportFolderFailed(accountName, folder, ex);
}

static bool TryLoadAccounts(string path, ConsoleUi ui, out List<AccountConfig> accounts)
{
    if (!File.Exists(path))
    {
        ui.WriteError($"Config file not found: {path}");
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
        ui.WriteError($"Invalid config '{path}': {ex.Message}", ex);
        accounts = [];
        return false;
    }
}
