using System.Diagnostics;
using Microsoft.Data.Sqlite;
using OttoZampe;

var cli = CliOptions.Parse(args);
var ui = ConsoleUi.CreateDefault(cli.Plain, cli.Verbose);

if (cli.ShowHelp && cli.Error is null)
{
    ui.WriteUsage();
    return 0;
}

if (cli.Error is not null)
{
    ui.WriteError(cli.Error);
    ui.WriteUsage();
    return 1;
}

var commandCount =
    (cli.SetPasswordAccount is not null ? 1 : 0) +
    (cli.DeletePasswordAccount is not null ? 1 : 0) +
    (cli.ListPasswords ? 1 : 0) +
    (cli.ListFolders ? 1 : 0) +
    (cli.Summary ? 1 : 0) +
    (cli.Schema ? 1 : 0) +
    (cli.Query is not null ? 1 : 0) +
    (cli.SetVerdictAddress is not null ? 1 : 0);

if (commandCount > 1)
{
    ui.WriteError("Specify only one of --set-password, --delete-password, --list-passwords, --list-folders, --summary, --schema, --query, or --set-verdict.");
    return 1;
}

if (cli.Schema)
{
    Console.Out.WriteLine(DatabaseQuery.RenderSchema());
    return 0;
}

if (cli.Summary)
{
    var (summaryStatePath, _) = ConfigLoader.ResolveOutputPaths(cli.ConfigPath);
    if (!File.Exists(summaryStatePath))
    {
        ui.WriteError($"Database not found: {summaryStatePath}");
        return 1;
    }

    try
    {
        var summaryOptions = new SummaryOptions(
            AccountFilter: cli.AccountFilter,
            Top: cli.Top,
            MinCount: cli.MinCount,
            UnsubOnly: cli.UnsubOnly,
            Sort: cli.Sort,
            IncludeConversations: cli.IncludeConversations,
            VerdictFilter: cli.VerdictFilter);
        var summaryResult = DatabaseQuery.LoadSummary(summaryStatePath, summaryOptions);
        var format = cli.Format ?? "table";
        switch (format)
        {
            case "compact":
                Console.Out.Write(DatabaseQuery.FormatSummaryCompact(summaryResult));
                break;
            case "json":
                Console.Out.WriteLine(DatabaseQuery.FormatSummaryJson(summaryResult));
                break;
            case "md":
                Console.Out.Write(DatabaseQuery.FormatSummaryMarkdown(summaryResult));
                break;
            default:
                ui.WriteDatabaseSummaryTable(summaryResult);
                break;
        }
        return 0;
    }
    catch (SqliteException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
    catch (Exception ex)
    {
        ui.WriteError(ex.Message, ex);
        return 1;
    }
}

if (cli.Query is not null)
{
    var (queryStatePath, _) = ConfigLoader.ResolveOutputPaths(cli.ConfigPath);
    if (!File.Exists(queryStatePath))
    {
        Console.Error.WriteLine($"Database not found: {queryStatePath}");
        return 1;
    }

    try
    {
        var queryResult = DatabaseQuery.ExecuteReadOnlyQuery(queryStatePath, cli.Query, cli.Rows);
        var format = cli.Format ?? "compact";
        switch (format)
        {
            case "json":
                Console.Out.WriteLine(DatabaseQuery.FormatQueryJson(queryResult));
                if (queryResult.Truncated)
                    Console.Error.WriteLine($"truncated at {queryResult.RowCap} rows");
                break;
            case "table":
                ui.WriteQueryTable(queryResult);
                break;
            default:
                Console.Out.Write(DatabaseQuery.FormatQueryCompact(queryResult));
                break;
        }
        return 0;
    }
    catch (SqliteException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}

if (cli.SetVerdictAddress is not null)
{
    var (verdictStatePath, _) = ConfigLoader.ResolveOutputPaths(cli.ConfigPath);
    try
    {
        using var verdictStore = new StateStore(verdictStatePath, TextWriter.Null);
        var record = verdictStore.SetVerdict(cli.SetVerdictAddress, cli.SetVerdictValue ?? "", cli.Note);
        var noteSuffix = record.Note is null ? "" : $" ({record.Note})";
        ui.WriteSuccess($"Verdict set: {record.SenderAddress} -> {record.Verdict}{noteSuffix}");
        return 0;
    }
    catch (Exception ex)
    {
        ui.WriteError(ex.Message, ex);
        return 1;
    }
}

var resolver = new PasswordResolver(new WindowsCredentialStore());

if (cli.SetPasswordAccount is not null)
{
    if (string.IsNullOrWhiteSpace(cli.SetPasswordAccount))
    {
        ui.WriteError("Account name cannot be empty.");
        return 1;
    }

    if (!resolver.IsStoreAvailable)
    {
        var envVar = ConfigLoader.PasswordEnvVarName(cli.SetPasswordAccount);
        ui.WriteError($"Windows Credential Manager is only available on Windows. Set environment variable {envVar} instead.");
        return 1;
    }

    if (!TryLoadAccounts(cli.ConfigPath, ui, out var configuredAccounts))
        return 1;

    var matched = configuredAccounts.FirstOrDefault(
        a => string.Equals(a.Name, cli.SetPasswordAccount.Trim(), StringComparison.OrdinalIgnoreCase));
    if (matched is null)
    {
        ui.WriteError($"Account '{cli.SetPasswordAccount}' not found in '{cli.ConfigPath}'.");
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

if (cli.DeletePasswordAccount is not null)
{
    if (string.IsNullOrWhiteSpace(cli.DeletePasswordAccount))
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
        var normalized = PasswordResolver.NormalizeAccountName(cli.DeletePasswordAccount);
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

if (cli.ListPasswords)
{
    if (!TryLoadAccounts(cli.ConfigPath, ui, out var configuredAccounts))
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

if (!TryLoadAccounts(cli.ConfigPath, ui, out var accounts))
    return 1;

if (cli.AccountFilter is not null)
{
    var filtered = accounts
        .Where(a => string.Equals(a.Name, cli.AccountFilter.Trim(), StringComparison.OrdinalIgnoreCase))
        .ToList();
    if (filtered.Count == 0)
    {
        ui.WriteError($"Account '{cli.AccountFilter}' not found in '{cli.ConfigPath}'.");
        return 1;
    }
    accounts = filtered;
}

if (cli.ListFolders)
{
    var listParallel = CliOptions.ResolveParallelism(cli.Parallel, accounts.Count);
    using var listCts = new CancellationTokenSource();
    ConsoleCancelEventHandler listCancelHandler = (_, e) =>
    {
        try
        {
            if (!listCts.IsCancellationRequested)
            {
                e.Cancel = true;
                listCts.Cancel();
            }
        }
        catch (ObjectDisposedException)
        {
        }
    };
    Console.CancelKeyPress += listCancelHandler;

    try
    {
        var listResult = await ImapScanner.ListFoldersForAccountsAsync(
            accounts,
            async (account, ct) =>
            {
                PasswordResolutionResult resolution;
                try
                {
                    resolution = resolver.Resolve(account.Name);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"Credential lookup failed: {ex.Message}", ex);
                }

                if (resolution.Resolved is null)
                    throw new InvalidOperationException(resolution.ErrorMessage ?? "No password found.");

                return await ImapScanner.ListAccountFoldersAsync(account, resolution.Resolved.Password, ct);
            },
            listParallel,
            listCts.Token);

        ui.WriteAccountFolders(listResult.Accounts);
        ui.WriteErrors(listResult.Errors);
        return listResult.HadError ? 1 : 0;
    }
    catch (OperationCanceledException) when (listCts.IsCancellationRequested)
    {
        ui.WriteWarning("Folder listing cancelled.");
        return 130;
    }
    finally
    {
        Console.CancelKeyPress -= listCancelHandler;
    }
}

var stopwatch = Stopwatch.StartNew();
var (statePath, reportsDir) = ConfigLoader.ResolveOutputPaths(cli.ConfigPath);
var options = new ScanOptions(
    Limit: cli.Limit,
    Backfill: cli.Backfill,
    BackfillSize: cli.BackfillSize,
    IncludeConversations: cli.IncludeConversations);
var maxParallel = CliOptions.ResolveParallelism(cli.Parallel, accounts.Count);

ui.WriteHeader(accounts, cli.Backfill);

var redundantGmailAccounts = accounts
    .Where(ImapScanner.HasRedundantGmailInboxAndAll)
    .Select(a => a.Name)
    .ToList();
if (redundantGmailAccounts.Count > 0)
    ui.WriteInfo($"Hint: on Gmail ({string.Join(", ", redundantGmailAccounts)}), 'all' already contains INBOX.");

var schemaLog = new StringWriter();
using var state = new StateStore(statePath, schemaLog);
var schemaMessage = schemaLog.ToString().Trim();
if (schemaMessage.Length > 0)
    ui.WriteWarning(schemaMessage);

using var cts = new CancellationTokenSource();
ConsoleCancelEventHandler cancelHandler = (_, e) =>
{
    // First Ctrl+C cancels gracefully without writing report or state; a second falls back to default abort.
    try
    {
        if (!cts.IsCancellationRequested)
        {
            e.Cancel = true;
            cts.Cancel();
        }
    }
    catch (ObjectDisposedException)
    {
    }
};
Console.CancelKeyPress += cancelHandler;

MultiAccountScanResult scanResult = null!;
try
{
    try
    {
        await ui.RunWithProgressAsync(accounts, async reporter =>
        {
            scanResult = await ImapScanner.ScanAccountsAsync(
                accounts,
                async (account, accountReporter, ct) =>
                {
                    PasswordResolutionResult resolution;
                    try
                    {
                        resolution = resolver.Resolve(account.Name);
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException($"Credential lookup failed: {ex.Message}", ex);
                    }

                    if (resolution.Resolved is null)
                        throw new InvalidOperationException(resolution.ErrorMessage ?? "No password found.");

                    accountReporter.ReportStatus(account.Name, null, $"password from {resolution.Resolved.SourceLabel}");

                    return await ImapScanner.ScanAccountAsync(
                        account,
                        resolution.Resolved.Password,
                        state,
                        options,
                        accountReporter,
                        cancellationToken: ct);
                },
                maxParallel,
                reporter,
                cts.Token);
        });
    }
    catch (OperationCanceledException) when (cts.IsCancellationRequested)
    {
        ui.WriteWarning("Scan cancelled; no report written and no state updated.");
        return 130;
    }

    if (cts.IsCancellationRequested)
    {
        ui.WriteWarning("Scan cancelled; no report written and no state updated.");
        return 130;
    }

    string reportPath;
    try
    {
        reportPath = Reporter.WriteReportAndCommit(
            reportsDir,
            DateTimeOffset.Now,
            scanResult.Messages,
            scanResult.FolderProgress,
            state,
            scanResult.PendingStateUpdates,
            scanResult.SkippedConversations,
            scanResult.PersistedMessages);
    }
    catch (Exception ex)
    {
        ui.WriteErrors([.. scanResult.Errors, new ScanError("report", $"Failed to write report or save state: {ex.Message}", ex)]);
        return 1;
    }

    stopwatch.Stop();
    var groups = Reporter.GroupBySender(scanResult.Messages);
    ui.WriteSummary(
        groups,
        scanResult.Messages.Count,
        cli.Backfill,
        scanResult.FolderProgress,
        skippedConversations: scanResult.SkippedConversations);
    ui.WriteErrors(scanResult.Errors);
    ui.WriteFooter(reportPath, stopwatch.Elapsed);

    return scanResult.HadError ? 1 : 0;
}
finally
{
    Console.CancelKeyPress -= cancelHandler;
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
