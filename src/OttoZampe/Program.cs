using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using OttoZampe;
using Spectre.Console;

CliDispatcher.ConfigureConsoleEncoding();
// Only the real entry point may construct the Windows store; RunAsync never falls back to it.
return await CliDispatcher.RunAsync(args, credentialStore: new WindowsCredentialStore());

public static partial class CliDispatcher
{
    public const int AgentBlockedExitCode = 2;

    public static void ConfigureConsoleEncoding()
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            if (!Console.IsInputRedirected)
                Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
        catch (IOException)
        {
            // Non-console handles on some hosts reject encoding changes.
        }
    }

    // Command prefix for the running build, so hints work for both the published dist build and 'dotnet run'.
    public static string SelfCommand() =>
        $"dotnet \"{Path.Combine(AppContext.BaseDirectory, typeof(CliDispatcher).Assembly.GetName().Name + ".dll")}\"";

    public static bool IsAgentMode(CliOptions cli, Func<string, string?>? getEnvVar = null)
    {
        if (cli.Agent)
            return true;

        var raw = (getEnvVar ?? Environment.GetEnvironmentVariable)("OTTOZAMPE_AGENT");
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "0", StringComparison.Ordinal)
            || string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Fail closed: any other non-empty value enables agent mode.
        return true;
    }

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        Func<string, string?>? getEnvVar = null,
        bool? isInputRedirected = null,
        string? defaultAgentDir = null,
        ICredentialStore? credentialStore = null,
        Func<DateTimeOffset>? clock = null,
        bool? isOutputRedirected = null,
        TextReader? stdin = null,
        Func<AccountConfig, string, IMessageLabeler>? labelerFactory = null,
        TimeSpan? batchDelay = null,
        ConsoleUi? consoleUi = null)
    {
        var cli = CliOptions.Parse(args);
        var outWriter = stdout ?? Console.Out;
        var errWriter = stderr ?? Console.Error;
        var inReader = stdin ?? Console.In;
        var ui = consoleUi ?? (stdout is null && stderr is null
            ? ConsoleUi.CreateDefault(cli.Plain, cli.Verbose)
            : CreatePlainUi(outWriter, errWriter, cli.Verbose));
        var inputRedirected = isInputRedirected ?? Console.IsInputRedirected;
        var outputRedirected = isOutputRedirected ?? Console.IsOutputRedirected;
        var envLookup = getEnvVar ?? Environment.GetEnvironmentVariable;
        var agentMode = IsAgentMode(cli, envLookup);
        var nowUtc = (clock ?? (() => DateTimeOffset.UtcNow))();
        var createLabeler = labelerFactory ?? ((acc, pwd) => new GmailLabeler(acc, pwd));

        var commandCount =
            (cli.SetPasswordAccount is not null ? 1 : 0) +
            (cli.DeletePasswordAccount is not null ? 1 : 0) +
            (cli.ListPasswords ? 1 : 0) +
            (cli.RebindCredentials ? 1 : 0) +
            (cli.ListFolders ? 1 : 0) +
            (cli.Summary ? 1 : 0) +
            (cli.Evidence ? 1 : 0) +
            (cli.Schema ? 1 : 0) +
            (cli.Query is not null ? 1 : 0) +
            (cli.SetVerdictAddress is not null ? 1 : 0) +
            (cli.ImportVerdictsPath is not null ? 1 : 0) +
            (cli.Plan ? 1 : 0) +
            (cli.ApplyPlanId is not null ? 1 : 0) +
            (cli.UndoRunId is not null ? 1 : 0);

        if (agentMode)
        {
            if (cli.ConfigSpecified || cli.StateSpecified)
            {
                ui.WriteError("Path overrides (--config) are not allowed in agent mode.");
                return AgentBlockedExitCode;
            }

            if (cli.HasDisallowedAgentCommand
                || cli.SetPasswordAccount is not null
                || cli.DeletePasswordAccount is not null
                || cli.ListPasswords
                || cli.RebindCredentials
                || cli.ListFolders
                || cli.SetVerdictAddress is not null
                || cli.ImportVerdictsPath is not null
                || cli.Plan
                || cli.ApplyPlanId is not null
                || cli.UndoRunId is not null)
            {
                ui.WriteError("Command is not allowed in agent mode. Allowed: --schema, --query, --summary, --evidence, --help.");
                return AgentBlockedExitCode;
            }

            if (cli.Force)
            {
                ui.WriteError("--force is not allowed in agent mode.");
                return AgentBlockedExitCode;
            }

            if ((cli.Summary || cli.Query is not null || cli.Evidence) && cli.Format is "table" or "md")
            {
                ui.WriteError($"--format {cli.Format} is not allowed in agent mode. Use compact or json.");
                return AgentBlockedExitCode;
            }

            if (cli.ShowHelp && cli.Error is null)
            {
                ui.WriteUsage();
                return 0;
            }

            if (cli.Error is not null)
            {
                ui.WriteError(cli.Error);
                ui.WriteInfo("Run with --help for usage.");
                return 1;
            }

            if (commandCount == 0)
            {
                ui.WriteError("Scanning is not allowed in agent mode. Allowed: --schema, --query, --summary, --evidence, --help.");
                return AgentBlockedExitCode;
            }
        }

        if (cli.ShowHelp && cli.Error is null)
        {
            ui.WriteUsage();
            return 0;
        }

        if (cli.Error is not null)
        {
            ui.WriteError(cli.Error);
            ui.WriteInfo("Run with --help for usage.");
            return 1;
        }

        if (commandCount > 1)
        {
            ui.WriteError("Specify only one of --set-password, --delete-password, --list-passwords, --rebind-credentials, --list-folders, --summary, --evidence, --schema, --query, --set-verdict, --import-verdicts, --plan, --apply, or --undo.");
            return 1;
        }

        WarnIgnoredCommandFlags(cli, ui);

        var ctx = new DispatchContext(
            cli,
            outWriter,
            errWriter,
            inReader,
            ui,
            inputRedirected,
            outputRedirected,
            envLookup,
            defaultAgentDir,
            agentMode,
            nowUtc,
            credentialStore,
            createLabeler,
            batchDelay);

        if (cli.Schema) return RunSchema(ctx);
        if (cli.Summary) return RunSummary(ctx);
        if (cli.Evidence) return RunEvidence(ctx);
        if (cli.Query is not null) return RunQuery(ctx);
        if (cli.SetVerdictAddress is not null) return RunSetVerdict(ctx);
        if (cli.ImportVerdictsPath is not null) return RunImportVerdicts(ctx);
        if (cli.Plan) return RunPlan(ctx);

        var resolver = ctx.RequirePasswordResolver();

        if (cli.ApplyPlanId is not null) return await RunApplyAsync(ctx, resolver);
        if (cli.UndoRunId is not null) return await RunUndoAsync(ctx, resolver);
        if (cli.SetPasswordAccount is not null) return RunSetPassword(ctx, resolver);
        if (cli.DeletePasswordAccount is not null) return RunDeletePassword(ctx, resolver);
        if (cli.ListPasswords) return RunListPasswords(ctx, resolver);
        if (cli.RebindCredentials) return RunRebindCredentials(ctx, resolver);
        if (cli.ListFolders) return await RunListFoldersAsync(ctx, resolver);
        return await RunScanAsync(ctx, resolver);
    }

    private sealed record DispatchContext(
        CliOptions Cli,
        TextWriter OutWriter,
        TextWriter ErrWriter,
        TextReader InReader,
        ConsoleUi Ui,
        bool InputRedirected,
        bool OutputRedirected,
        Func<string, string?> EnvLookup,
        string? DefaultAgentDir,
        bool AgentMode,
        DateTimeOffset NowUtc,
        ICredentialStore? CredentialStore,
        Func<AccountConfig, string, IMessageLabeler> CreateLabeler,
        TimeSpan? BatchDelay)
    {
        public string ResolveDbPath() => AgentMode
            ? ConfigLoader.ResolveAgentStatePath(EnvLookup, DefaultAgentDir)
            : ConfigLoader.ResolveOutputPaths(Cli.ConfigPath).StatePath;

        public PasswordResolver RequirePasswordResolver() => new(
            CredentialStore ?? throw new InvalidOperationException("No credential store configured; only the program entry point supplies the Windows store."),
            EnvLookup);
    }

    private static int RunSchema(DispatchContext ctx)
    {
        ctx.OutWriter.WriteLine(DatabaseQuery.RenderSchema());
        return 0;
    }

    private static int RunSummary(DispatchContext ctx)
    {
        var cli = ctx.Cli;
        var summaryStatePath = ctx.ResolveDbPath();
        if (!TryRequireDatabase(summaryStatePath, msg => ctx.Ui.WriteError(msg)))
            return 1;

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
            var format = cli.Format ?? (ctx.AgentMode ? "compact" : "table");
            switch (format)
            {
                case "compact":
                    ctx.OutWriter.Write(DatabaseQuery.FormatSummaryCompact(summaryResult));
                    break;
                case "json":
                    ctx.OutWriter.WriteLine(DatabaseQuery.FormatSummaryJson(summaryResult));
                    break;
                case "md":
                    ctx.OutWriter.Write(DatabaseQuery.FormatSummaryMarkdown(summaryResult));
                    break;
                default:
                    ctx.Ui.WriteDatabaseSummaryTable(summaryResult);
                    break;
            }
            return 0;
        }
        catch (SqliteException ex)
        {
            ctx.ErrWriter.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError(ex.Message, ex);
            return 1;
        }
    }

    private static int RunEvidence(DispatchContext ctx)
    {
        var cli = ctx.Cli;
        var evidenceStatePath = ctx.ResolveDbPath();
        if (!TryRequireDatabase(evidenceStatePath, msg => ctx.Ui.WriteError(msg)))
            return 1;

        try
        {
            var evidenceOptions = new EvidenceOptions(
                AccountFilter: cli.AccountFilter,
                Top: cli.Top,
                Offset: cli.Offset,
                MinCount: cli.MinCountSpecified ? cli.MinCount : CliOptions.DefaultEvidenceMinCount,
                Unverdicted: cli.Unverdicted,
                VerdictFilter: cli.VerdictFilter);
            var evidenceResult = DatabaseQuery.LoadEvidence(evidenceStatePath, evidenceOptions);
            var format = cli.Format ?? "compact";
            switch (format)
            {
                case "json":
                    ctx.OutWriter.WriteLine(DatabaseQuery.FormatEvidenceJson(evidenceResult));
                    break;
                case "table":
                    ctx.Ui.WriteEvidenceTable(evidenceResult);
                    break;
                default:
                    ctx.OutWriter.Write(DatabaseQuery.FormatEvidenceCompact(evidenceResult));
                    break;
            }
            return 0;
        }
        catch (SqliteException ex)
        {
            ctx.ErrWriter.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError(ex.Message, ex);
            return 1;
        }
    }

    private static int RunQuery(DispatchContext ctx)
    {
        var cli = ctx.Cli;
        var queryStatePath = ctx.ResolveDbPath();
        if (!TryRequireDatabase(queryStatePath, ctx.ErrWriter.WriteLine))
            return 1;

        try
        {
            var queryResult = DatabaseQuery.ExecuteReadOnlyQuery(queryStatePath, cli.Query!, cli.Rows);
            var format = cli.Format ?? "compact";
            switch (format)
            {
                case "json":
                    ctx.OutWriter.WriteLine(DatabaseQuery.FormatQueryJson(queryResult));
                    if (queryResult.TruncatedByOutputLimit)
                        ctx.ErrWriter.WriteLine($"truncated at {DatabaseQuery.MaxQueryOutputChars} chars");
                    else if (queryResult.Truncated)
                        ctx.ErrWriter.WriteLine($"truncated at {queryResult.RowCap} rows");
                    break;
                case "table":
                    ctx.Ui.WriteQueryTable(queryResult);
                    break;
                default:
                    ctx.OutWriter.Write(DatabaseQuery.FormatQueryCompact(queryResult));
                    break;
            }
            return 0;
        }
        catch (SqliteException ex)
        {
            ctx.ErrWriter.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            ctx.ErrWriter.WriteLine(ex.Message);
            return 1;
        }
    }

    private static int RunSetVerdict(DispatchContext ctx)
    {
        var cli = ctx.Cli;
        if (ctx.InputRedirected || ctx.OutputRedirected)
        {
            ctx.Ui.WriteError("Interactive terminal required for --set-verdict (stdin and stdout must not be redirected).");
            return 1;
        }

        var verdictStatePath = ctx.ResolveDbPath();
        if (!TryRequireDatabase(verdictStatePath, msg => ctx.Ui.WriteError(msg)))
            return 1;

        try
        {
            using var verdictStore = OpenStore(verdictStatePath, ctx.Ui.WriteInfo);

            var (normalizedAddress, normalizedVerdict) = verdictStore.ValidateSetVerdict(
                cli.SetVerdictAddress!,
                cli.SetVerdictValue ?? "",
                force: cli.Force,
                allowForceHint: true);

            if (string.Equals(normalizedVerdict, "junk", StringComparison.Ordinal))
            {
                ctx.Ui.WriteJunkApprovalPreview([normalizedAddress]);
                if (!ConfirmTyped(ctx.Ui, ctx.InReader, "APPROVE 1"))
                    return 1;
            }

            var record = verdictStore.SetVerdict(
                normalizedAddress,
                normalizedVerdict,
                cli.Note,
                source: "cli",
                force: cli.Force,
                allowForceHint: true);
            var echoNote = record.Note is null ? null : TerminalText.Truncate(record.Note, StateStore.MaxVerdictEchoNoteLength);
            var noteSuffix = echoNote is null ? "" : $" ({echoNote})";
            ctx.Ui.WriteSuccess($"Verdict set: {record.SenderAddress} -> {record.Verdict}{noteSuffix}");
            return 0;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError(ex.Message, ex);
            return 1;
        }
    }

    private static int RunImportVerdicts(DispatchContext ctx)
    {
        var cli = ctx.Cli;
        if (cli.Approve && (ctx.InputRedirected || ctx.OutputRedirected))
        {
            ctx.Ui.WriteError("Interactive terminal required for --import-verdicts --approve (stdin and stdout must not be redirected).");
            return 1;
        }

        var importStatePath = ctx.ResolveDbPath();
        if (!TryRequireDatabase(importStatePath, msg => ctx.Ui.WriteError(msg)))
            return 1;

        try
        {
            var parsedRows = VerdictImporter.ParseFile(cli.ImportVerdictsPath!);
            using var importStore = OpenStore(importStatePath, ctx.Ui.WriteInfo);

            IReadOnlyList<string>? confirmedJunk = null;
            if (cli.Approve && !cli.DryRun)
            {
                var preview = importStore.ImportVerdicts(
                    parsedRows,
                    approve: true,
                    overwriteHuman: cli.OverwriteHuman,
                    force: cli.Force,
                    dryRun: true);
                var junkToApprove = preview.ApprovedJunkSenders ?? [];
                confirmedJunk = junkToApprove;
                if (junkToApprove.Count > 0)
                {
                    ctx.Ui.WriteJunkApprovalPreview(junkToApprove);
                    if (!ConfirmTyped(ctx.Ui, ctx.InReader, $"APPROVE {junkToApprove.Count}"))
                        return 1;
                }
            }

            var result = importStore.ImportVerdicts(
                parsedRows,
                approve: cli.Approve,
                overwriteHuman: cli.OverwriteHuman,
                force: cli.Force,
                dryRun: cli.DryRun,
                confirmedJunkSenders: confirmedJunk);
            ctx.Ui.WriteVerdictImportSummary(result);
            return 0;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError(ex.Message, ex);
            return 1;
        }
    }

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
                Top: cli.TopSpecified ? cli.Top : null,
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
                progress: planSteps);

            FlushMigrationNotice(planSchemaLog, ctx.Ui.WriteWarning);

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
                        foreach (var eligible in planResult.Accounts.Where(a => !a.Refused && a.TotalEligibleMessages > 0))
                        {
                            var quotedPlanAccount = TerminalText.SanitizeForTerminal(eligible.Account);
                            ctx.Ui.WriteCommandHint("Next (dry run):", $"{SelfCommand()} --apply {planResult.PlanId} --account \"{quotedPlanAccount}\" --dry-run");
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
        string FormatUndoCommand(string runId) => $"{SelfCommand()} --undo {runId} --account \"{quotedAccount}\"";

        try
        {
            // Declared inside try so it stops (disposes) before a catch block writes the error or cancel line.
            using var applySteps = ctx.Ui.CreateCleanupProgress();
            var applyPolicy = CleanupPolicy.LoadOrDefault(CleanupPolicy.ResolvePolicyPath(cli.ConfigPath));
            using var applyStore = OpenStore(applyStatePath, ctx.Ui.WriteInfo);

            await using var labeler = ctx.CreateLabeler(matchedAccount, applyPassword!.Password);
            var applyOptions = new ApplyOptions(
                PlanId: cli.ApplyPlanId!,
                AccountName: matchedAccount.Name,
                SenderFilter: cli.SenderFilter,
                Limit: cli.LimitSpecified ? cli.Limit : null,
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
                onProgress: applySteps is null ? ctx.Ui.WriteInfo : null,
                onNotice: ctx.Ui.WriteWarning,
                reporter: applySteps,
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

        if (!TryLoadAccounts(cli.ConfigPath, ctx.Ui, out var undoAccounts))
            return 1;

        using var undoCts = new CancellationTokenSource();
        using var undoCancelScope = RegisterCancel(undoCts);
        var undoClock = Stopwatch.StartNew();

        try
        {
            using var undoSteps = ctx.Ui.CreateCleanupProgress();
            using var undoStore = OpenStore(undoStatePath, ctx.Ui.WriteInfo);

            var undoOptions = new UndoOptions(cli.UndoRunId!, cli.AccountFilter);
            string? expectedUndoToken = null;
            string? typedUndoToken = null;
            var result = await CleanupRunner.UndoAsync(
                undoStore,
                undoAccounts,
                openLabelerAsync: (account, _) =>
                {
                    var resolved = ResolvePasswordOrThrow(resolver, account, wrapLookupException: false);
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
                reporter: undoSteps);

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

    private static int RunSetPassword(DispatchContext ctx, PasswordResolver resolver)
    {
        var cli = ctx.Cli;
        if (string.IsNullOrWhiteSpace(cli.SetPasswordAccount))
        {
            ctx.Ui.WriteError("Account name cannot be empty.");
            return 1;
        }

        if (!resolver.IsStoreAvailable)
        {
            var envVar = ConfigLoader.PasswordEnvVarName(cli.SetPasswordAccount);
            ctx.Ui.WriteError($"Windows Credential Manager is only available on Windows. Set environment variable {envVar} instead.");
            return 1;
        }

        if (!TryLoadAccounts(cli.ConfigPath, ctx.Ui, out var configuredAccounts))
            return 1;

        var matched = FindAccount(configuredAccounts, cli.SetPasswordAccount);
        if (matched is null)
        {
            ctx.Ui.WriteError($"Account '{cli.SetPasswordAccount}' not found in '{cli.ConfigPath}'.");
            return 1;
        }

        if (ctx.InputRedirected)
        {
            ctx.Ui.WriteError("Interactive terminal required to read password without echo.");
            return 1;
        }

        ctx.Ui.WritePasswordPrompt(matched.Name);
        var rawPassword = PasswordResolver.ReadPasswordHidden(() => Console.ReadKey(intercept: true), ctx.OutWriter);

        try
        {
            resolver.StorePassword(matched, rawPassword);
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError($"Failed to store credential: {ex.Message}", ex);
            return 1;
        }

        ctx.Ui.WriteSuccess($"Stored credential for '{PasswordResolver.NormalizeAccountName(matched.Name)}' (bound to {PasswordResolver.ComputeBinding(matched)}).");
        return 0;
    }

    private static int RunDeletePassword(DispatchContext ctx, PasswordResolver resolver)
    {
        var cli = ctx.Cli;
        if (string.IsNullOrWhiteSpace(cli.DeletePasswordAccount))
        {
            ctx.Ui.WriteError("Account name cannot be empty.");
            return 1;
        }

        if (!resolver.IsStoreAvailable)
        {
            ctx.Ui.WriteError("Windows Credential Manager is only available on Windows.");
            return 1;
        }

        if (ctx.InputRedirected)
        {
            ctx.Ui.WriteError("Interactive terminal required to delete stored credential.");
            return 1;
        }

        try
        {
            var normalized = PasswordResolver.NormalizeAccountName(cli.DeletePasswordAccount);
            var deleted = resolver.DeletePassword(normalized);
            if (deleted)
                ctx.Ui.WriteSuccess($"Deleted stored credential for '{normalized}'.");
            else
                ctx.Ui.WriteInfo($"No stored credential found for '{normalized}'.");
            return 0;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError($"Failed to delete credential: {ex.Message}", ex);
            return 1;
        }
    }

    private static int RunListPasswords(DispatchContext ctx, PasswordResolver resolver)
    {
        var cli = ctx.Cli;
        if (!TryLoadAccounts(cli.ConfigPath, ctx.Ui, out var configuredAccounts))
            return 1;

        if (!resolver.IsStoreAvailable)
            ctx.Ui.WriteWarning("Windows Credential Manager is not available on this OS.");

        try
        {
            var entries = configuredAccounts
                .Select(account => (account.Name, resolver.HasStoredPassword(account.Name)))
                .ToList();
            ctx.Ui.WritePasswordList(entries);
            return 0;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError($"Failed to query credentials: {ex.Message}", ex);
            return 1;
        }
    }

    private static int RunRebindCredentials(DispatchContext ctx, PasswordResolver resolver)
    {
        var cli = ctx.Cli;
        if (!resolver.IsStoreAvailable)
        {
            ctx.Ui.WriteError("Windows Credential Manager is only available on Windows.");
            return 1;
        }

        if (ctx.InputRedirected)
        {
            ctx.Ui.WriteError("Interactive terminal required to rebind stored credentials.");
            return 1;
        }

        if (!TryLoadAccounts(cli.ConfigPath, ctx.Ui, out var configuredAccounts))
            return 1;

        try
        {
            var pendingRebinds = new List<(AccountConfig Account, string Normalized, string? OldBinding, string NewBinding)>();
            foreach (var account in configuredAccounts)
            {
                var normalized = PasswordResolver.NormalizeAccountName(account.Name);
                var (hasCredential, storedBinding, targetBinding) = resolver.InspectBinding(account);
                if (!hasCredential)
                {
                    ctx.Ui.WriteInfo($"No stored credential found for '{normalized}'; skipped.");
                    continue;
                }
                if (string.Equals(storedBinding, targetBinding, StringComparison.Ordinal))
                {
                    ctx.Ui.WriteInfo($"Credential for '{normalized}' is already bound to {targetBinding}; unchanged.");
                    continue;
                }
                pendingRebinds.Add((account, normalized, storedBinding, targetBinding));
            }

            if (pendingRebinds.Count == 0)
            {
                ctx.Ui.WriteInfo("No credentials need rebinding.");
                return 0;
            }

            ctx.Ui.WriteRebindPreview(pendingRebinds.Select(r => (r.Normalized, r.OldBinding, r.NewBinding)).ToList());
            var expectedToken = $"REBIND {pendingRebinds.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            if (!ConfirmTyped(ctx.Ui, ctx.InReader, expectedToken))
                return 1;

            foreach (var (account, normalized, _, _) in pendingRebinds)
            {
                var (_, binding) = resolver.RebindCredential(account);
                ctx.Ui.WriteSuccess($"Rebound credential for '{normalized}' to {binding}.");
            }
            return 0;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError($"Failed to rebind credentials: {ex.Message}", ex);
            return 1;
        }
    }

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
            Limit: cli.Limit,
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
        ctx.Ui.WriteSummary(
            groups,
            scanResult.Messages.Count,
            cli.Backfill,
            scanResult.FolderProgress,
            skippedConversations: scanResult.SkippedConversations);
        ctx.Ui.WriteErrors(scanResult.Errors);
        ctx.Ui.WriteFooter(reportPath, stopwatch.Elapsed);

        return scanResult.HadError ? 1 : 0;
    }

    private sealed class CancelKeyRegistration(ConsoleCancelEventHandler handler) : IDisposable
    {
        public void Dispose() => Console.CancelKeyPress -= handler;
    }

    private static IDisposable RegisterCancel(CancellationTokenSource cts)
    {
        ConsoleCancelEventHandler handler = (_, e) =>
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
        Console.CancelKeyPress += handler;
        return new CancelKeyRegistration(handler);
    }

    private static bool TryRequireDatabase(string path, Action<string> writeError)
    {
        if (File.Exists(path))
            return true;

        writeError($"Database not found: {path}. Run a scan first, or pass the same --config you scanned with.");
        return false;
    }

    private static void FlushMigrationNotice(StringWriter schemaLog, Action<string> writeNotice)
    {
        var message = schemaLog.ToString().Trim();
        if (message.Length > 0)
            writeNotice(message);
    }

    private static StateStore OpenStore(string path, Action<string> writeNotice)
    {
        var schemaLog = new StringWriter();
        var store = new StateStore(path, schemaLog, allowMigrate: true);
        FlushMigrationNotice(schemaLog, writeNotice);
        return store;
    }

    private static bool TryResolvePassword(PasswordResolver resolver, AccountConfig account, ConsoleUi ui, out ResolvedPassword? resolved)
    {
        PasswordResolutionResult resolution;
        try
        {
            resolution = resolver.Resolve(account);
        }
        catch (Exception ex)
        {
            ui.WriteError($"Credential lookup failed: {ex.Message}", ex);
            resolved = null;
            return false;
        }

        if (resolution.Resolved is null)
        {
            ui.WriteError(resolution.ErrorMessage ?? "No password found.");
            resolved = null;
            return false;
        }

        resolved = resolution.Resolved;
        return true;
    }

    private static ResolvedPassword ResolvePasswordOrThrow(PasswordResolver resolver, AccountConfig account, bool wrapLookupException)
    {
        PasswordResolutionResult resolution;
        if (wrapLookupException)
        {
            try
            {
                resolution = resolver.Resolve(account);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Credential lookup failed: {ex.Message}", ex);
            }
        }
        else
        {
            resolution = resolver.Resolve(account);
        }

        if (resolution.Resolved is null)
            throw new InvalidOperationException(resolution.ErrorMessage ?? "No password found.");

        return resolution.Resolved;
    }

    private static bool ConfirmTyped(ConsoleUi ui, TextReader inReader, string expectedToken)
    {
        ui.WriteConfirmationPrompt(expectedToken);
        var typed = inReader.ReadLine();
        if (string.Equals(typed, expectedToken, StringComparison.Ordinal))
            return true;

        ui.WriteWarning(FormatAbortMessage(expectedToken, typed));
        return false;
    }

    private static AccountConfig? FindAccount(IEnumerable<AccountConfig> accounts, string name) =>
        accounts.FirstOrDefault(a => string.Equals(a.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string FormatAbortMessage(string? expectedToken, string? typed)
    {
        if (string.IsNullOrEmpty(expectedToken))
            return "Aborted; no changes made.";

        var cleanExpected = TerminalText.SanitizeForTerminal(expectedToken);
        if (typed is null)
            return $"Aborted; no changes made. Expected '{cleanExpected}' (end of input).";

        // Keep leading/trailing spaces so a trailing space mismatch stays visible inside quotes.
        var cleanTyped = TerminalText.Truncate(TerminalText.SanitizeForTerminal(typed, trim: false), 40);
        if (string.Equals(cleanTyped, cleanExpected, StringComparison.Ordinal))
            return $"Aborted; no changes made. Expected '{cleanExpected}' (input contained hidden characters).";

        return $"Aborted; no changes made. Expected '{cleanExpected}' (got '{cleanTyped}').";
    }

    private static void WarnIgnoredCommandFlags(CliOptions cli, ConsoleUi ui)
    {
        if (cli.SenderFilter is not null && cli.ApplyPlanId is null)
            ui.WriteWarning("--sender is ignored by this command (applies only to --apply).");
        if (cli.Approve && cli.ImportVerdictsPath is null)
            ui.WriteWarning("--approve is ignored by this command (applies only to --import-verdicts).");
        if (cli.OverwriteHuman && cli.ImportVerdictsPath is null)
            ui.WriteWarning("--overwrite-human is ignored by this command (applies only to --import-verdicts).");
        if (cli.DryRun && cli.ImportVerdictsPath is null && cli.ApplyPlanId is null)
            ui.WriteWarning("--dry-run is ignored by this command (applies only to --import-verdicts and --apply).");
        if (cli.AllowIncompleteBackfill && !cli.Plan)
            ui.WriteWarning("--allow-incomplete-backfill is ignored by this command (applies only to --plan).");
        if (cli.ThoroughThreads && cli.ApplyPlanId is null)
            ui.WriteWarning("--thorough-threads is ignored by this command (applies only to --apply).");
    }

    private static ConsoleUi CreatePlainUi(TextWriter outWriter, TextWriter errWriter, bool verbose)
    {
        var outConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(outWriter)
        });
        var errConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(errWriter)
        });
        return new ConsoleUi(outConsole, errConsole, plain: true, verbose: verbose, plainOut: outWriter, plainErr: errWriter);
    }

    private static void WarnIfNonDefaultConfig(string configPath, IReadOnlyList<AccountConfig> accounts, ConsoleUi ui)
    {
        if (!ConfigLoader.IsNonDefaultConfigPath(configPath))
            return;

        var resolvedHosts = string.Join(", ", accounts.Select(a =>
        {
            var ep = ConfigLoader.ResolveEndpoint(a);
            return $"{a.Name}->{ep.Host}:{ep.Port}";
        }));
        ui.WriteWarning($"Using non-default config '{configPath}'; resolved host(s): {resolvedHosts}");
    }

    private static bool TryLoadAccounts(string path, ConsoleUi ui, out List<AccountConfig> accounts)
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
            WarnIfNonDefaultConfig(path, accounts, ui);
            return true;
        }
        catch (Exception ex)
        {
            ui.WriteError($"Invalid config '{path}': {ex.Message}", ex);
            accounts = [];
            return false;
        }
    }
}
