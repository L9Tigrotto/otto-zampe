using System.Diagnostics;
using OttoZampe;

public static partial class CliDispatcher
{
    private static bool TryLoadFilteredAccounts(DispatchContext ctx, out List<AccountConfig> accounts)
    {
        if (!TryLoadAccounts(ctx.Cli.ConfigPath, ctx.Ui, out accounts))
            return false;

        if (ctx.Cli.AccountFilter is not null)
        {
            var matched = FindAccount(accounts, ctx.Cli.AccountFilter);
            if (matched is null)
            {
                ctx.Ui.WriteError($"Account '{ctx.Cli.AccountFilter}' not found in '{ctx.Cli.ConfigPath}'.");
                accounts = [];
                return false;
            }
            accounts = [matched];
        }

        return true;
    }

    private static async Task<int> RunListFoldersAsync(DispatchContext ctx, PasswordResolver resolver)
    {
        if (!TryLoadFilteredAccounts(ctx, out var accounts))
            return 1;

        var listParallel = CliOptions.ResolveParallelism(ctx.Cli.Parallel, accounts.Count);
        using var listCts = new CancellationTokenSource();
        using var listCancelScope = RegisterCancel(listCts);

        try
        {
            var listResult = await ImapScanner.ListFoldersForAccountsAsync(
                accounts,
                async (account, ct) =>
                {
                    var resolved = ResolvePasswordOrThrow(resolver, account, wrapLookupException: true);
                    return await ImapScanner.ListAccountFoldersAsync(account, resolved.Password, ct);
                },
                listParallel,
                listCts.Token);

            ctx.Ui.WriteAccountFolders(listResult.Accounts);
            ctx.Ui.WriteErrors(listResult.Errors);
            return listResult.HadError ? 1 : 0;
        }
        catch (OperationCanceledException) when (listCts.IsCancellationRequested)
        {
            ctx.Ui.WriteWarning("Folder listing cancelled.");
            return 130;
        }
    }

    private static async Task<int> RunScanAsync(DispatchContext ctx, PasswordResolver resolver)
    {
        if (!TryLoadFilteredAccounts(ctx, out var accounts))
            return 1;

        var cli = ctx.Cli;
        var stopwatch = Stopwatch.StartNew();
        var (statePath, reportsDir) = ConfigLoader.ResolveOutputPaths(cli.ConfigPath);
        var options = new ScanOptions(
            Limit: cli.Limit ?? CliOptions.DefaultScanLimit,
            Backfill: cli.Backfill,
            BackfillSize: cli.BackfillSize,
            IncludeConversations: cli.IncludeConversations);
        var maxParallel = CliOptions.ResolveParallelism(cli.Parallel, accounts.Count);

        ctx.Ui.WriteHeader(accounts, cli.Backfill);

        var redundantGmailAccounts = accounts
            .Where(ImapScanner.HasRedundantGmailInboxAndAll)
            .Select(a => a.Name)
            .ToList();
        if (redundantGmailAccounts.Count > 0)
            ctx.Ui.WriteInfo($"Hint: on Gmail ({string.Join(", ", redundantGmailAccounts)}), 'all' already contains INBOX.");

        StateStore state;
        try
        {
            state = OpenStore(statePath, ctx.Ui.WriteWarning);
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError(ex.Message, ex);
            return 1;
        }
        using var _stateScope = state;

        using var cts = new CancellationTokenSource();
        using var scanCancelScope = RegisterCancel(cts);

        MultiAccountScanResult scanResult = null!;
        try
        {
            await ctx.Ui.RunWithProgressAsync(accounts, async reporter =>
            {
                scanResult = await ImapScanner.ScanAccountsAsync(
                    accounts,
                    async (account, accountReporter, ct) =>
                    {
                        var resolved = ResolvePasswordOrThrow(resolver, account, wrapLookupException: true);
                        accountReporter.ReportStatus(account.Name, null, $"password from {resolved.SourceLabel}");

                        return await ImapScanner.ScanAccountAsync(
                            account,
                            resolved.Password,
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
            ctx.Ui.WriteWarning("Scan cancelled; no report written and no state updated.");
            return 130;
        }

        if (cts.IsCancellationRequested)
        {
            ctx.Ui.WriteWarning("Scan cancelled; no report written and no state updated.");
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
            ctx.Ui.WriteErrors([.. scanResult.Errors, new ScanError("report", $"Failed to write report or save state: {ex.Message}", ex)]);
            return 1;
        }

        stopwatch.Stop();
        var groups = Reporter.GroupBySender(scanResult.Messages);
        ctx.Ui.WriteScanSummary(
            groups,
            scanResult.Messages.Count,
            cli.Backfill,
            scanResult.FolderProgress,
            skippedConversations: scanResult.SkippedConversations);
        ctx.Ui.WriteErrors(scanResult.Errors);
        ctx.Ui.WriteFooter(reportPath, stopwatch.Elapsed);

        return scanResult.HadError ? 1 : 0;
    }
}
