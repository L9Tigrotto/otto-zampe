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
        // Agent mode reads OTTOZAMPE_HOME itself (ResolveAgentStatePath); humans get it as the --config default.
        if (!agentMode && !cli.ConfigSpecified && envLookup("OTTOZAMPE_HOME") is { } home && !string.IsNullOrWhiteSpace(home))
            cli = cli with { ConfigPath = Path.Combine(Path.GetFullPath(home.Trim()), "accounts.json") };
        var nowUtc = (clock ?? (() => DateTimeOffset.UtcNow))();
        var createLabeler = labelerFactory ?? ((acc, pwd) => new GmailLabeler(acc, pwd));

        var commandCount =
            (cli.Scan || cli.Backfill ? 1 : 0) +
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
                || cli.Scan
                || cli.Backfill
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

            if (cli.ShowHelp)
            {
                ui.WriteUsage(ConsoleUi.FindUsageTopic(args));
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

        if (cli.ShowHelp)
        {
            ui.WriteUsage(ConsoleUi.FindUsageTopic(args));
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
            ui.WriteError("Specify only one of --scan, --backfill, --set-password, --delete-password, --list-passwords, --rebind-credentials, --list-folders, --summary, --evidence, --schema, --query, --set-verdict, --import-verdicts, --plan, --apply, or --undo.");
            return 1;
        }

        var isScan = commandCount == 0 || cli.Scan || cli.Backfill;
        WarnIgnoredCommandFlags(cli, ui, isScan);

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

    private static void FlushMigrationNotice(StringWriter schemaLog, ConsoleUi ui)
    {
        var message = schemaLog.ToString().Trim();
        if (message.Length > 0)
            ui.WriteWarning(message);
    }

    private static StateStore OpenStore(string path, ConsoleUi ui)
    {
        var schemaLog = new StringWriter();
        var store = new StateStore(path, schemaLog, allowMigrate: true);
        FlushMigrationNotice(schemaLog, ui);
        return store;
    }

    private static StateStore? TryOpenStore(string path, ConsoleUi ui)
    {
        try
        {
            return OpenStore(path, ui);
        }
        catch (Exception ex)
        {
            ui.WriteError(ex.Message, ex);
            return null;
        }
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

    private static ResolvedPassword ResolvePasswordOrThrow(PasswordResolver resolver, AccountConfig account)
    {
        PasswordResolutionResult resolution;
        try
        {
            resolution = resolver.Resolve(account);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Credential lookup failed: {ex.Message}", ex);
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

    private static void WarnIgnoredCommandFlags(CliOptions cli, ConsoleUi ui, bool isScan)
    {
        if (cli.SenderFilter is not null && cli.ApplyPlanId is null)
            ui.WriteWarning("--sender is ignored by this command (applies only to --apply).");
        if (cli.Approve && cli.ImportVerdictsPath is null)
            ui.WriteWarning("--approve is ignored by this command (applies only to --import-verdicts).");
        if (cli.OverwriteHuman && cli.ImportVerdictsPath is null)
            ui.WriteWarning("--overwrite-human is ignored by this command (applies only to --import-verdicts).");
        if (cli.AllowIncompleteBackfill && !cli.Plan)
            ui.WriteWarning("--allow-incomplete-backfill is ignored by this command (applies only to --plan).");
        if (cli.ThoroughThreads && cli.ApplyPlanId is null)
            ui.WriteWarning("--thorough-threads is ignored by this command (applies only to --apply).");
        if (cli.MinAgeDays is not null && !cli.Plan)
            ui.WriteWarning("--min-age-days is ignored by this command (applies only to --plan).");
        if (cli.OffsetSpecified && !cli.Evidence)
            ui.WriteWarning("--offset is ignored by this command (applies only to --evidence).");
        if (cli.UnsubOnly && !cli.Summary)
            ui.WriteWarning("--unsub-only is ignored by this command (applies only to --summary).");
        if (cli.SortSpecified && !cli.Summary)
            ui.WriteWarning("--sort is ignored by this command (applies only to --summary).");
        if (cli.IncludeConversations && !cli.Summary && !isScan)
            ui.WriteWarning("--include-conversations is ignored by this command (applies only to scanning and --summary).");
        if (cli.AccountFilter is not null && cli.Query is not null)
            ui.WriteWarning("--account is ignored by --query (filter in SQL instead).");
        if (cli.Top is not null && cli.Query is not null)
            ui.WriteWarning("--top is ignored by --query (use --rows or SQL LIMIT instead).");
        if (cli.Limit is not null && cli.Plan)
            ui.WriteWarning("--limit is ignored by --plan (use --top for --plan, or --limit on --apply).");
        if (cli.RowsSpecified && cli.Query is null)
            ui.WriteWarning("--rows is ignored by this command (applies only to --query).");
    }

    private static ConsoleUi CreatePlainUi(TextWriter outWriter, TextWriter errWriter, bool verbose) =>
        new(ConsoleUi.PlainConsole(outWriter), ConsoleUi.PlainConsole(errWriter), plain: true, verbose: verbose, plainOut: outWriter, plainErr: errWriter);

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
