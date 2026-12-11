using System.Diagnostics;
using OttoZampe;

public static partial class CliDispatcher
{
    private static bool IsLatestKeyword(string id) => string.Equals(id, "latest", StringComparison.OrdinalIgnoreCase);

    internal static string FormatNonDefaultConfigArg(string configPath) =>
        ConfigLoader.IsNonDefaultConfigPath(configPath)
            ? $" --config \"{TerminalText.SanitizeForTerminal(Path.GetFullPath(configPath))}\""
            : "";

    private static int RunPlan(DispatchContext ctx)
    {
        var cli = ctx.Cli;
        var planStatePath = ctx.ResolveDbPath();
        if (!TryRequireDatabase(planStatePath, msg => ctx.Ui.WriteError(msg)))
            return 1;

        try
        {
            var policyPath = CleanupPolicy.ResolvePolicyPath(cli.ConfigPath);
            var policy = CleanupPolicy.LoadOrDefault(policyPath);
            var ownerMap = CleanupPlanner.TryLoadOwnerAddressesFromConfig(cli.ConfigPath);
            var planSchemaLog = new StringWriter();
            var planOptions = new PlanOptions(
                AccountFilter: cli.AccountFilter,
                MinAgeDays: cli.MinAgeDays,
                Top: cli.Top,
                AllowIncompleteBackfill: cli.AllowIncompleteBackfill,
                ConfigPath: cli.ConfigPath);

            var format = cli.Format ?? "table";
            // Live steps only for the table view: compact/json share stdout and must stay machine-readable.
            using var planSteps = format == "table" ? ctx.Ui.CreateCleanupProgress() : null;
            var planResult = CleanupPlanner.CreatePlan(
                planStatePath,
                policy,
                planOptions,
                nowUtc: ctx.NowUtc,
                ownerAddressesByAccount: ownerMap,
                migrationLog: planSchemaLog,
                steps: planSteps);

            FlushMigrationNotice(planSchemaLog, ctx.Ui);

            if (cli.AccountFilter is not null && planResult.Accounts.Count == 0)
            {
                ctx.Ui.WriteError($"Account '{cli.AccountFilter}' has no scanned messages in state.db.");
                return 1;
            }

            switch (format)
            {
                case "compact":
                    ctx.OutWriter.Write(CleanupPlanner.FormatPlanCompact(planResult));
                    break;
                case "json":
                    ctx.OutWriter.WriteLine(CleanupPlanner.FormatPlanJson(planResult));
                    break;
                default:
                    ctx.Ui.WritePlanTable(planResult);
                    if (planResult.PlanId is not null)
                    {
                        var configArg = FormatNonDefaultConfigArg(cli.ConfigPath);
                        foreach (var eligible in planResult.Accounts.Where(a => !a.Refused && a.TotalEligibleMessages > 0))
                        {
                            var quotedPlanAccount = TerminalText.SanitizeForTerminal(eligible.Account);
                            ctx.Ui.WriteCommandHint("Next (dry run):", $"{SelfCommand()} --apply {planResult.PlanId} --account \"{quotedPlanAccount}\" --dry-run{configArg}");
                        }
                    }
                    break;
            }

            return planResult.AllAccountsRefused ? 1 : 0;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError(ex.Message, ex);
            return 1;
        }
    }

    private static async Task<int> RunApplyAsync(DispatchContext ctx, PasswordResolver resolver)
    {
        var cli = ctx.Cli;
        if (ctx.InputRedirected || ctx.OutputRedirected)
        {
            ctx.Ui.WriteError("Interactive terminal required for --apply (stdin and stdout must not be redirected).");
            return 1;
        }

        var applyStatePath = ctx.ResolveDbPath();
        if (!TryRequireDatabase(applyStatePath, msg => ctx.Ui.WriteError(msg)))
            return 1;

        var planId = cli.ApplyPlanId!;
        if (IsLatestKeyword(planId))
        {
            using (var lookupStore = OpenStore(applyStatePath, ctx.Ui))
                planId = lookupStore.FindLatestPlanId(cli.AccountFilter!) ?? "";
            if (planId.Length == 0)
            {
                ctx.Ui.WriteError($"No saved plan has messages for account '{TerminalText.SanitizeForTerminal(cli.AccountFilter!)}'. Run --plan first.");
                return 1;
            }
            ctx.Ui.WriteInfo($"Latest plan: {planId}");
        }

        if (!TryLoadAccounts(cli.ConfigPath, ctx.Ui, out var applyAccounts))
            return 1;

        var matchedAccount = FindAccount(applyAccounts, cli.AccountFilter!);
        if (matchedAccount is null)
        {
            ctx.Ui.WriteError($"Account '{cli.AccountFilter}' not found in '{cli.ConfigPath}'.");
            return 1;
        }

        if (!TryResolvePassword(resolver, matchedAccount, ctx.Ui, out var applyPassword))
            return 1;

        using var applyCts = new CancellationTokenSource();
        using var applyCancelScope = RegisterCancel(applyCts);
        var applyClock = Stopwatch.StartNew();
        string? startedRunId = null;
        var quotedAccount = TerminalText.SanitizeForTerminal(matchedAccount.Name);
        var configArg = FormatNonDefaultConfigArg(cli.ConfigPath);
        string FormatUndoCommand(string runId) => $"{SelfCommand()} --undo {runId} --account \"{quotedAccount}\"{configArg}";

        try
        {
            // Declared inside try so it stops (disposes) before a catch block writes the error or cancel line.
            using var applySteps = ctx.Ui.CreateCleanupProgress();
            var applyPolicy = CleanupPolicy.LoadOrDefault(CleanupPolicy.ResolvePolicyPath(cli.ConfigPath));
            using var applyStore = OpenStore(applyStatePath, ctx.Ui);

            await using var labeler = ctx.CreateLabeler(matchedAccount, applyPassword!.Password);
            var applyOptions = new ApplyOptions(
                PlanId: planId,
                AccountName: matchedAccount.Name,
                SenderFilter: cli.SenderFilter,
                Limit: cli.Limit,
                DryRun: cli.DryRun,
                ThoroughThreads: cli.ThoroughThreads);

            string? expectedApplyToken = null;
            string? typedApplyToken = null;
            var result = await CleanupRunner.ApplyAsync(
                applyStore,
                matchedAccount,
                labeler,
                applyOptions,
                onPreview: preview => ctx.Ui.WriteApplyPreview(preview),
                readConfirmation: expectedToken =>
                {
                    applySteps?.Stop();
                    expectedApplyToken = expectedToken;
                    ctx.Ui.WriteConfirmationPrompt(expectedToken);
                    typedApplyToken = ctx.InReader.ReadLine();
                    return typedApplyToken;
                },
                nowUtc: ctx.NowUtc,
                batchDelay: ctx.BatchDelay,
                cancellationToken: applyCts.Token,
                currentPolicy: applyPolicy,
                onLine: applySteps is null ? ctx.Ui.WriteInfo : null,
                onNotice: ctx.Ui.WriteWarning,
                steps: applySteps,
                onRunStarted: runId =>
                {
                    startedRunId = runId;
                    ctx.Ui.WriteInfo($"Run ID: {runId}");
                    ctx.Ui.WriteCommandHint("To undo:", FormatUndoCommand(runId));
                });

            if (result.DryRun)
            {
                ctx.Ui.WriteInfo($"Dry run complete: {result.CandidateCount} message(s) would be labelled '{result.Label}'.");
                return 0;
            }

            if (result.Aborted)
            {
                ctx.Ui.WriteWarning(FormatAbortMessage(expectedApplyToken, typedApplyToken));
                return 1;
            }

            if (result.LabelledCount == 0)
            {
                ctx.Ui.WriteInfo("No messages to label.");
                return 0;
            }

            ctx.Ui.WriteApplyResult(result, applyClock.Elapsed);
            ctx.Ui.WriteCommandHint("To undo:", FormatUndoCommand(result.RunId!));
            return 0;
        }
        catch (OperationCanceledException) when (applyCts.IsCancellationRequested)
        {
            ctx.Ui.WriteWarning("Apply cancelled.");
            if (startedRunId is not null)
                ctx.Ui.WriteCommandHint("To undo:", FormatUndoCommand(startedRunId));
            return 130;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError(ImapScanner.FormatImapErrorMessage(matchedAccount.Name, ex), ex);
            if (startedRunId is not null)
                ctx.Ui.WriteCommandHint("To undo:", FormatUndoCommand(startedRunId));
            return 1;
        }
    }

    private static async Task<int> RunUndoAsync(DispatchContext ctx, PasswordResolver resolver)
    {
        var cli = ctx.Cli;
        if (ctx.InputRedirected || ctx.OutputRedirected)
        {
            ctx.Ui.WriteError("Interactive terminal required for --undo (stdin and stdout must not be redirected).");
            return 1;
        }

        var undoStatePath = ctx.ResolveDbPath();
        if (!TryRequireDatabase(undoStatePath, msg => ctx.Ui.WriteError(msg)))
            return 1;

        var runId = cli.UndoRunId!;
        if (IsLatestKeyword(runId))
        {
            using (var lookupStore = OpenStore(undoStatePath, ctx.Ui))
                runId = lookupStore.FindLatestUndoableRunId(cli.AccountFilter) ?? "";
            if (runId.Length == 0)
            {
                var scope = cli.AccountFilter is null ? "" : $" for account '{TerminalText.SanitizeForTerminal(cli.AccountFilter)}'";
                ctx.Ui.WriteError($"No run has labels left to undo{scope}.");
                return 1;
            }
            ctx.Ui.WriteInfo($"Latest run: {runId}");
        }

        if (!TryLoadAccounts(cli.ConfigPath, ctx.Ui, out var undoAccounts))
            return 1;

        using var undoCts = new CancellationTokenSource();
        using var undoCancelScope = RegisterCancel(undoCts);
        var undoClock = Stopwatch.StartNew();

        try
        {
            using var undoSteps = ctx.Ui.CreateCleanupProgress();
            using var undoStore = OpenStore(undoStatePath, ctx.Ui);

            var undoOptions = new UndoOptions(runId, cli.AccountFilter);
            string? expectedUndoToken = null;
            string? typedUndoToken = null;
            var result = await CleanupRunner.UndoAsync(
                undoStore,
                undoAccounts,
                openLabelerAsync: (account, _) =>
                {
                    var resolved = ResolvePasswordOrThrow(resolver, account);
                    return Task.FromResult(ctx.CreateLabeler(account, resolved.Password));
                },
                undoOptions,
                onPreview: preview => ctx.Ui.WriteUndoPreview(preview),
                readConfirmation: expectedToken =>
                {
                    undoSteps?.Stop();
                    expectedUndoToken = expectedToken;
                    ctx.Ui.WriteConfirmationPrompt(expectedToken);
                    typedUndoToken = ctx.InReader.ReadLine();
                    return typedUndoToken;
                },
                batchDelay: ctx.BatchDelay,
                cancellationToken: undoCts.Token,
                steps: undoSteps);

            if (result.Accounts.Count == 0)
            {
                ctx.Ui.WriteInfo($"Run '{result.RunId}' has no applied actions left to undo.");
                return 0;
            }

            if (result.AnyAborted)
            {
                ctx.Ui.WriteWarning(FormatAbortMessage(expectedUndoToken, typedUndoToken));
                return 1;
            }

            if (result.TotalUndone == 0)
            {
                ctx.Ui.WriteInfo("Nothing to undo; see skipped reasons above.");
                return 0;
            }

            ctx.Ui.WriteUndoResult(result, undoClock.Elapsed);
            return 0;
        }
        catch (OperationCanceledException) when (undoCts.IsCancellationRequested)
        {
            ctx.Ui.WriteWarning("Undo cancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            var undoAccLabel = cli.AccountFilter ?? (undoAccounts.Count == 1 ? undoAccounts[0].Name : "<account>");
            ctx.Ui.WriteError(ImapScanner.FormatImapErrorMessage(undoAccLabel, ex), ex);
            return 1;
        }
    }
}
