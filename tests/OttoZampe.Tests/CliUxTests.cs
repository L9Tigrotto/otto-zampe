using System.Text.Json;
using System.Text.RegularExpressions;
using MailKit;
using OttoZampe;
using static OttoZampe.Tests.CleanupFixtures;

namespace OttoZampe.Tests;

[Collection(SqliteTempDirCollection.Name)]
public class CliUxTests
{
    [Fact]
    public async Task Hints_SelfCommandHints_IgnoredFlagWarnings_AndPlainApplyProgress()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        var cfgPath = WriteAccountsConfig(dir, "my account", "me@example.com");

        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
            var msgs = Enumerable.Range(1, 5)
                .Select(i => MakePromoMessage("my account", "promo@shop.example", (uint)i))
                .ToList();
            store.ApplyUpdates([new PendingStateUpdate("my account", AllFolder, 100, 1, 5, 5)], msgs);
            store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
        }

        // --help and credential hints use SelfCommand() and clarify flag scopes.
        var (helpCode, helpText, _) = await Cli.RunAsync(["--help"]);
        Assert.Equal(0, helpCode);
        Assert.Contains(CliDispatcher.SelfCommand(), helpText);
        Assert.DoesNotContain("dotnet run --project src/OttoZampe --", helpText);
        Assert.Contains("[--scan]", helpText);
        Assert.Contains("--help | -h | -? | /?", helpText);
        Assert.Contains("--flag=value", helpText);
        Assert.Contains("--backfill-size N implies --backfill", helpText);
        Assert.Contains("--sender applies only to --apply", helpText);
        Assert.Contains("--apply --dry-run still requires an interactive terminal", helpText);

        // Credentials error hints use SelfCommand().
        var resolver = new PasswordResolver(new FakeCredentialStore(isAvailable: true), _ => null);
        var missingRes = resolver.Resolve("personal", "gmail", "imap.gmail.com|993|me@example.com");
        Assert.Contains($"{CliDispatcher.SelfCommand()} --set-password", missingRes.ErrorMessage!);

        // Plan table prints a copyable Next (dry run) hint when one eligible account is persisted, and incomplete-backfill hint carries --config.
        var (planTableCode, planTableOut, _) = await Cli.RunAsync(
            ["--plan", "--config", cfgPath], clock: () => NowUtc);
        Assert.Equal(0, planTableCode);
        Assert.Contains($"Next (dry run): {CliDispatcher.SelfCommand()} --apply plan-", planTableOut);
        Assert.Contains($"--account \"my account\" --dry-run --config \"{cfgPath}\"", planTableOut);

        // Incomplete-backfill refusal message uses SelfCommand() and preserves non-default --config.
        using (var incTmp = new TempDir("cleanup"))
        {
            var incDir = incTmp.Path;
            var incDb = Path.Combine(incDir, "state.db");
            var incCfg = Path.Combine(incDir, "custom.json");
            using (var s = new StateStore(incDb, TextWriter.Null))
            {
                s.ApplyUpdates(
                    [new PendingStateUpdate("personal", AllFolder, 100, 50, 55, 5, SpecialUse: "All")],
                    Enumerable.Range(50, 5).Select(i => MakePromoMessage("personal", "promo@shop.example", (uint)i)).ToList());
                s.SetVerdict("promo@shop.example", "junk", null, source: "agent");
            }
            var incPlan = CleanupPlanner.CreatePlan(incDb, CleanupPolicy.Default, new PlanOptions(ConfigPath: incCfg), NowUtc);
            var refusal = Assert.Single(incPlan.Accounts).RefusalReason!;
            Assert.Contains($"{CliDispatcher.SelfCommand()} --backfill --account \"personal\" --config \"{incCfg}\"", refusal);
        }

        // Ignored flags warn clearly on stderr (without doubling "Warning:") and keep --format json stdout valid.
        var (planCode, planOut, planErr) = await Cli.RunAsync(
            ["--plan", "--sender", "x@y.com", "--approve", "--overwrite-human", "--format", "json", "--config", cfgPath],
            clock: () => NowUtc);
        Assert.Equal(0, planCode);
        Assert.Contains("Warning: --sender is ignored", planErr);
        Assert.Contains("Warning: --approve is ignored", planErr);
        Assert.Contains("Warning: --overwrite-human is ignored", planErr);
        Assert.DoesNotContain("Warning: Warning:", planErr);
        using (var planDoc = JsonDocument.Parse(planOut))
            Assert.True(planDoc.RootElement.TryGetProperty("accounts", out _));

        // "prune skipped" renders as Skipped (yellow) even when new messages were fetched.
        Assert.Equal((ProgressStatusKind.Skipped, "prune skipped"), ConsoleUi.NormalizeFinishedStatus("prune skipped", fetchedMessages: true));

        // Apply undo hint quotes account name with spaces and points at the running build's OttoZampe.dll.
        var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
        var creds = new FakeCredentialStore(isAvailable: true);
        creds.Set("my account", "app-pw", "imap.gmail.com|993|me@example.com");
        var fake = new FakeMessageLabeler { LiveUidValidity = 100 };
        for (uint u = 1; u <= 5; u++)
            fake.LiveMessages[u] = new LiveMessageMetadata(u, 10_000UL + u, 20_000UL + u, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");

        var (applyCode, applyOut, _) = await Cli.RunAsync(
            ["--apply", plan.PlanId!, "--account", "my account", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: creds, clock: () => NowUtc,
            stdin: "LABEL 5\n",
            labelerFactory: (_, _) => fake);
        Assert.Equal(0, applyCode);
        var expectedDll = Path.Combine(AppContext.BaseDirectory, "OttoZampe.dll");
        Assert.Contains($"To undo: dotnet \"{expectedDll}\" --undo run-", applyOut);
        Assert.Equal($"dotnet \"{expectedDll}\"", CliDispatcher.SelfCommand());
        Assert.DoesNotContain("dotnet run --project src/OttoZampe -- --undo", applyOut);
        Assert.Contains($"--account \"my account\" --config \"{cfgPath}\"", applyOut);
        // Plain mode gains a throttled labelling line; no live widgets or ANSI codes.
        Assert.Contains("Labelling: 5/5", applyOut);
        Assert.Contains("Applied label 'OttoZampe/junk-", applyOut);
        Assert.DoesNotContain('\u001b', applyOut);
    }

    [Fact]
    public void ResolveAgentStatePath_UsesParentOfAppBaseDirectoryWhenHomeUnset_AndNoCmdLauncherExists()
    {
        // No cmd.exe batch wrapper should exist: cmd re-parses %* and allows command injection.
        Assert.False(File.Exists(Path.Combine(FindRepoRoot(), "scripts", "ottozampe-agent.cmd")));

        // When OTTOZAMPE_HOME is unset and no defaultDir is passed, resolve state.db from the parent of AppContext.BaseDirectory.
        var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        var expectedParent = Path.GetDirectoryName(baseDir) ?? baseDir;
        var resolved = ConfigLoader.ResolveAgentStatePath(_ => null);
        Assert.Equal(Path.Combine(expectedParent, "state.db"), resolved);

        // OTTOZAMPE_HOME still takes precedence when set.
        var customHome = Path.Combine(Path.GetTempPath(), "ottozampe-custom-home");
        Assert.Equal(
            Path.Combine(Path.GetFullPath(customHome), "state.db"),
            ConfigLoader.ResolveAgentStatePath(name => name == "OTTOZAMPE_HOME" ? customHome : null));

        // Explicit defaultDir (used by test harness) takes precedence over AppContext.BaseDirectory when home is unset.
        var overrideDir = Path.Combine(Path.GetTempPath(), "ottozampe-default-dir");
        Assert.Equal(
            Path.Combine(Path.GetFullPath(overrideDir), "state.db"),
            ConfigLoader.ResolveAgentStatePath(_ => null, defaultDir: overrideDir));
    }

    [Fact]
    public async Task CliUx_ErrorMessagesAndEmptyOutcomes_UndoZeroApplyFilterAuthErrorMissingDbAndPlanUnknownAccount()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
        var cfgPath = Path.Combine(dir, "accounts.json");
        var dbPath = Path.Combine(dir, "state.db");
        File.WriteAllText(cfgPath, """
            {
              "accounts": [
                { "name": "personal", "provider": "gmail", "username": "me@example.com", "folders": ["all"] },
                { "name": "work", "provider": "gmail", "username": "work@example.com", "folders": ["all"] }
              ]
            }
            """);

        // Missing database tells the user to scan first or pass --config.
        var (missCode, _, missErr) = await Cli.RunAsync(["--summary", "--config", cfgPath]);
        Assert.Equal(1, missCode);
        Assert.Contains("Run a scan first, or pass the same --config you scanned with.", missErr);

        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
            var msgs = Enumerable.Range(1, 5)
                .Select(i => MakePromoMessage("personal", "promo@shop.example", (uint)i, gmMsgId: 10_000UL + (ulong)i, gmThreadId: 20_000UL + (ulong)i))
                .ToList();
            store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, 5, 5, SpecialUse: "All")], msgs);
            store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
        }

        // --plan --account <typo> exits 1 with a clear message.
        var (typoCode, _, typoErr) = await Cli.RunAsync(["--plan", "--account", "nope", "--config", cfgPath]);
        Assert.Equal(1, typoCode);
        Assert.Contains("Account 'nope' has no scanned messages in state.db", typoErr);

        var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
        var creds = new FakeCredentialStore(isAvailable: true);
        creds.Set("personal", "app-pw", "imap.gmail.com|993|me@example.com");
        creds.Set("work", "app-pw", "imap.gmail.com|993|work@example.com");

        var fake = new FakeMessageLabeler { LiveUidValidity = 100 };
        for (uint u = 1; u <= 5; u++)
            fake.LiveMessages[u] = LivePromo(u, 10_000UL + u, 20_000UL + u);

        // --apply with account or --sender not in plan prints a notice.
        var (wrongAccCode, _, wrongAccErr) = await Cli.RunAsync(
            ["--apply", plan.PlanId!, "--account", "work", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: creds, clock: () => NowUtc, labelerFactory: (_, _) => fake);
        Assert.Equal(0, wrongAccCode);
        Assert.Contains($"Plan '{plan.PlanId}' has no messages for account 'work'", wrongAccErr);

        var (wrongSenderCode, _, wrongSenderErr) = await Cli.RunAsync(
            ["--apply", plan.PlanId!, "--account", "personal", "--sender", "typo@shop.example", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: creds, clock: () => NowUtc, labelerFactory: (_, _) => fake);
        Assert.Equal(0, wrongSenderCode);
        Assert.Contains($"Sender 'typo@shop.example' is not in plan '{plan.PlanId}' for account 'personal'", wrongSenderErr);

        // --undo when label was already removed in Gmail prints "Nothing to undo" (not green Undone / Removed 0).
        var (applyCode, applyOut, _) = await Cli.RunAsync(
            ["--apply", plan.PlanId!, "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: creds, clock: () => NowUtc, stdin: "LABEL 5\n",
            labelerFactory: (_, _) => fake);
        Assert.Equal(0, applyCode);
        var runId = Regex.Match(applyOut, @"run-\d{8}-\d{6}-[0-9a-f]{8}").Value;
        Assert.NotEmpty(runId);
        // Simulate user already removing the label in Gmail.
        foreach (var uid in fake.LiveMessages.Keys.ToList())
            fake.LiveMessages[uid] = fake.LiveMessages[uid] with { GmailLabels = ["\\Inbox"] };

        var (undoCode, undoOut, _) = await Cli.RunAsync(
            ["--undo", runId, "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: creds, clock: () => NowUtc, labelerFactory: (_, _) => fake);
        Assert.Equal(0, undoCode);
        Assert.Contains("Nothing to undo; see skipped reasons above.", undoOut);
        Assert.DoesNotContain("Undo complete", undoOut);

        // MailKit AuthenticationException appends next-step guidance.
        var scanRes = await ImapScanner.ScanAccountsAsync(
            [new AccountConfig { Name = "personal", Provider = "gmail", Username = "me@example.com" }],
            (_, _, _) => throw new MailKit.Security.AuthenticationException("Invalid credentials (Failure)"),
            maxDegreeOfParallelism: 1);
        Assert.True(scanRes.HadError);
        var scanErr = Assert.Single(scanRes.Errors);
        Assert.Contains("--set-password personal", scanErr.Message);
        Assert.Contains("IMAP is enabled in Gmail", scanErr.Message);
    }

    [Fact]
    public async Task CliUx_ParseErrorPrintsShortHelpHint_RichUsageDropsPanelBorder_AndAgentPathErrorOmitsFakeStateFlag()
    {
        // Parse error prints error + "Run with --help for usage." instead of dumping the full usage text.
        var (badCode, badOut, badErr) = await Cli.RunAsync(["--bogus"]);
        Assert.Equal(1, badCode);
        Assert.Contains("--bogus", badErr);
        Assert.Contains("Run with --help for usage.", badOut);
        Assert.DoesNotContain("--rebind-credentials", badOut);

        // Rich --help omits Panel border characters and separates commands from indented options.
        var (richUi, richOut, richErr) = CreateRichUi(width: 120);
        var (helpCode, _, _) = await Cli.RunAsync(["--help"], consoleUi: richUi, stdout: richOut, stderr: richErr);
        Assert.Equal(0, helpCode);
        var richText = StripAnsi(richOut.ToString());
        Assert.Contains("Usage:", richText);
        Assert.Contains("--help | -h", richText);
        Assert.DoesNotContain('│', richText);
        Assert.DoesNotContain('┌', richText);

        // Agent path error does not advertise nonexistent --state option.
        var (agCode, _, agErr) = await Cli.RunAsync(["--agent", "--config", "other.json", "--summary"]);
        Assert.Equal(2, agCode);
        Assert.Contains("not allowed in agent mode", agErr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--state", agErr);
    }

    [Fact]
    public async Task ConfirmationMismatch_ShowsExpectedAndSanitizedTypedText_AndKeepsExitCode1()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        var cfgPath = WriteAccountsConfig(dir, "personal", "me@example.com");
        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
            var msgs = Enumerable.Range(1, 3)
                .Select(i => MakePromoMessage("personal", "promo@shop.example", (uint)i, gmThreadId: 9100UL + (ulong)i))
                .ToList();
            store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, 3, 3)], msgs);
        }

        // 1. --set-verdict junk: trailing space stays visible inside quotes.
        var (svCode, _, svErr) = await Cli.RunAsync(
            ["--set-verdict", "promo@shop.example", "junk", "--config", cfgPath, "--plain"],
            isInputRedirected: false, isOutputRedirected: false, stdin: "APPROVE 1 \n");
        Assert.Equal(1, svCode);
        Assert.Contains("Aborted; no changes made.", svErr);
        Assert.Contains("Expected 'APPROVE 1' (got 'APPROVE 1 ')", svErr);

        // 2. --import-verdicts --approve: control/bidi chars in typed text are stripped.
        var csvPath = Path.Combine(dir, "verdicts.csv");
        File.WriteAllText(csvPath, "sender_address,verdict,note\npromo@shop.example,junk,bulk\n");
        var (impCode, _, impErrText) = await Cli.RunAsync(
            ["--import-verdicts", csvPath, "--approve", "--config", cfgPath, "--plain"],
            isInputRedirected: false, isOutputRedirected: false, stdin: "approve 1\u001b[31m\u202e\u0007\n");
        Assert.Equal(1, impCode);
        Assert.Contains("Aborted; no changes made.", impErrText);
        Assert.Contains("Expected 'APPROVE 1'", impErrText);
        Assert.Contains("approve 1[31m", impErrText);
        Assert.DoesNotContain('\u001b', impErrText);
        Assert.DoesNotContain('\u202e', impErrText);
        Assert.DoesNotContain('\u0007', impErrText);

        // Approve the verdict and create a plan so we can test --apply and --undo aborts.
        using (var store = new StateStore(dbPath, TextWriter.Null, allowMigrate: false))
            store.SetVerdict("promo@shop.example", "junk", null, source: "cli");
        var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);

        var credStore = new FakeCredentialStore();
        credStore.Set("personal", "app-pw-1234", "imap.gmail.com|993|me@example.com");

        FakeMessageLabeler MakeFake()
        {
            var f = new FakeMessageLabeler { LiveUidValidity = 100 };
            for (uint u = 1; u <= 3; u++)
                f.LiveMessages[u] = new LiveMessageMetadata(u, 10_000UL + u, 9100UL + u, "promo@shop.example", OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");
            return f;
        }

        // 3. --apply: lowercase token shows expected LABEL 3 and typed text.
        var (applyCode, _, applyErr) = await Cli.RunAsync(
            ["--apply", plan.PlanId!, "--account", "personal", "--config", cfgPath, "--plain"],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, labelerFactory: (_, _) => MakeFake(),
            stdin: "label 3\n", clock: () => NowUtc);
        Assert.Equal(1, applyCode);
        Assert.Contains("Aborted; no changes made.", applyErr);
        Assert.Contains("Expected 'LABEL 3' (got 'label 3')", applyErr);

        // Actually apply so we can test --undo abort on EOF.
        var liveFake = MakeFake();
        var (applyOk, applyOkOut, _) = await Cli.RunAsync(
            ["--apply", plan.PlanId!, "--account", "personal", "--config", cfgPath, "--plain"],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, labelerFactory: (_, _) => liveFake,
            stdin: "LABEL 3\n", clock: () => NowUtc);
        Assert.Equal(0, applyOk);
        var runId = Regex.Match(applyOkOut, @"Run ID:\s*(\S+)").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(runId));

        // 4. --undo: EOF shows expected UNDO 3 and end of input.
        var (undoCode, _, undoErr) = await Cli.RunAsync(
            ["--undo", runId, "--account", "personal", "--config", cfgPath, "--plain"],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, labelerFactory: (_, _) => liveFake,
            stdin: "", clock: () => NowUtc);
        Assert.Equal(1, undoCode);
        Assert.Contains("Aborted; no changes made.", undoErr);
        Assert.Contains("Expected 'UNDO 3' (end of input)", undoErr);

        // 5. --rebind-credentials: invisible char in matching text is called out instead of showing identical strings.
        var rebindStore = new FakeCredentialStore();
        rebindStore.Set("personal", "app-pw-1234", "imap.old.example|993|me@example.com");
        var (rebindCode, _, rebindErr) = await Cli.RunAsync(
            ["--rebind-credentials", "--config", cfgPath, "--plain"],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: rebindStore, stdin: "REBIND 1\u200b\n");
        Assert.Equal(1, rebindCode);
        Assert.Contains("Aborted; no changes made.", rebindErr);
        Assert.Contains("Expected 'REBIND 1' (input contained hidden characters)", rebindErr);
    }

    [Fact]
    public async Task Query_MissingDatabase_UsesSameErrorFormatAsOtherCommands()
    {
        using var tmp = new TempDir("cli");
        var cfgPath = WriteAccountsConfig(tmp.Path);

        var (code, _, err) = await Cli.RunAsync(["--query", "SELECT 1", "--config", cfgPath]);

        Assert.Equal(1, code);
        Assert.StartsWith("[error] Database not found:", err);
    }

    [Fact]
    public async Task DatabaseReadCommands_ReportFailuresWithErrorPrefix()
    {
        using var tmp = new TempDir("cli");
        var cfgPath = WriteAccountsConfig(tmp.Path);
        var dbPath = tmp.Combine("state.db");
        using (new StateStore(dbPath, TextWriter.Null)) { }

        var (queryCode, _, queryErr) = await Cli.RunAsync(["--query", "SELECT * FROM no_such_table", "--config", cfgPath]);
        Assert.Equal(1, queryCode);
        Assert.StartsWith("[error] ", queryErr);

        using var corruptTmp = new TempDir("cli");
        var corruptCfg = WriteAccountsConfig(corruptTmp.Path);
        File.WriteAllText(corruptTmp.Combine("state.db"), "this is not a sqlite database, padded to look like a real file header........");
        foreach (var command in new[] { "--summary", "--evidence" })
        {
            var (code, _, err) = await Cli.RunAsync([command, "--config", corruptCfg]);
            Assert.Equal(1, code);
            Assert.StartsWith("[error] ", err);
        }
    }

    [Fact]
    public async Task FlagCombinations_SummaryUnverdicted_BackfillConflict_DryRunRefusal_AndIgnoredFlagWarnings()
    {
        using var tmp = new TempDir("cli");
        var cfgPath = WriteAccountsConfig(tmp.Path, "personal", "me@example.com");
        var dbPath = tmp.Combine("state.db");
        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
            var msgs = new List<ScannedMessage>();
            for (uint i = 1; i <= 4; i++)
                msgs.Add(MakePromoMessage("personal", "known@shop.example", i));
            for (uint i = 5; i <= 8; i++)
                msgs.Add(MakePromoMessage("personal", "unclassified@shop.example", i));
            store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, 8, 8, SpecialUse: "All")], msgs);
            store.SetVerdict("known@shop.example", "keep", null, source: "cli");
        }

        // 1. --summary --unverdicted filters to unverdicted senders (same as --verdict none).
        var (sumCode, sumOut, sumErr) = await Cli.RunAsync(["--summary", "--unverdicted", "--format", "compact", "--config", cfgPath]);
        Assert.Equal(0, sumCode);
        Assert.Contains("unclassified@shop.example", sumOut);
        Assert.DoesNotContain("known@shop.example", sumOut);
        Assert.Equal("", sumErr);

        // --summary --unverdicted --verdict ... is rejected like --evidence.
        Assert.Equal("Cannot combine --unverdicted with --verdict.",
            CliOptions.Parse(["--summary", "--unverdicted", "--verdict", "junk"]).Error);

        // 2. --backfill-size implies --backfill, and --backfill conflicts with other commands.
        var bfSize = CliOptions.Parse(["--backfill-size", "20000"]);
        Assert.Null(bfSize.Error);
        Assert.True(bfSize.Backfill);
        Assert.Equal(20000, bfSize.BackfillSize);

        var (bfConflictCode, _, bfConflictErr) = await Cli.RunAsync(["--backfill", "--summary", "--config", cfgPath]);
        Assert.Equal(1, bfConflictCode);
        Assert.Contains("Specify only one of", bfConflictErr);

        var (bfSizeConflictCode, _, bfSizeConflictErr) = await Cli.RunAsync(["--backfill-size", "20000", "--summary", "--config", cfgPath]);
        Assert.Equal(1, bfSizeConflictCode);
        Assert.Contains("Specify only one of", bfSizeConflictErr);

        // --backfill-size is still blocked in agent mode (exit 2).
        var (bfAgentCode, _, bfAgentErr) = await Cli.RunAsync(["--agent", "--backfill-size", "500"]);
        Assert.Equal(2, bfAgentCode);
        Assert.Contains("not allowed in agent mode", bfAgentErr, StringComparison.OrdinalIgnoreCase);

        // 3. --dry-run fails with exit 1 on commands that do not support it and writes nothing.
        var (svDryCode, _, svDryErr) = await Cli.RunAsync(
            ["--set-verdict", "unclassified@shop.example", "keep", "--dry-run", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false);
        Assert.Equal(1, svDryCode);
        Assert.Contains("--dry-run is only supported by --import-verdicts and --apply.", svDryErr);
        var verifyUnwritten = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT verdict FROM verdicts WHERE sender_address='unclassified@shop.example'");
        Assert.Empty(verifyUnwritten.Rows);

        var (planDryCode, _, planDryErr) = await Cli.RunAsync(["--plan", "--dry-run", "--config", cfgPath], clock: () => NowUtc);
        Assert.Equal(1, planDryCode);
        Assert.Contains("--dry-run is only supported by --import-verdicts and --apply.", planDryErr);

        // 4. WarnIgnoredCommandFlags covers every remaining ignored combination.
        var (_, _, applyWarnErr) = await Cli.RunAsync(
            ["--apply", "plan-1", "--account", "personal", "--min-age-days", "10", "--config", cfgPath],
            credentialStore: new FakeCredentialStore());
        Assert.Contains("Warning: --min-age-days is ignored", applyWarnErr);

        var (sumOffCode, _, sumOffErr) = await Cli.RunAsync(
            ["--summary", "--offset", "30", "--rows", "50", "--format", "compact", "--config", cfgPath]);
        Assert.Equal(0, sumOffCode);
        Assert.Contains("Warning: --offset is ignored", sumOffErr);
        Assert.Contains("Warning: --rows is ignored", sumOffErr);

        var (evWarnCode, _, evWarnErr) = await Cli.RunAsync(
            ["--evidence", "--unsub-only", "--sort", "recent", "--include-conversations", "--config", cfgPath]);
        Assert.Equal(0, evWarnCode);
        Assert.Contains("Warning: --unsub-only is ignored", evWarnErr);
        Assert.Contains("Warning: --sort is ignored", evWarnErr);
        Assert.Contains("Warning: --include-conversations is ignored", evWarnErr);

        var (qryWarnCode, _, qryWarnErr) = await Cli.RunAsync(
            ["--query", "SELECT 1", "--account", "personal", "--top", "5", "--config", cfgPath]);
        Assert.Equal(0, qryWarnCode);
        Assert.Contains("Warning: --account is ignored by --query", qryWarnErr);
        Assert.Contains("Warning: --top is ignored by --query", qryWarnErr);

        var (planWarnCode, _, planWarnErr) = await Cli.RunAsync(
            ["--plan", "--limit", "10", "--include-conversations", "--config", cfgPath], clock: () => NowUtc);
        Assert.Equal(0, planWarnCode);
        Assert.Contains("Warning: --limit is ignored by --plan", planWarnErr);
        Assert.Contains("Warning: --include-conversations is ignored", planWarnErr);
    }

    [Fact]
    public void FormatNonDefaultConfigArg_OmitsDefaultPath_AndResolvesNonDefaultToFullPath()
    {
        Assert.Equal("", CliDispatcher.FormatNonDefaultConfigArg("accounts.json"));

        var relativeNonDefault = Path.Combine("..", "custom-accounts.json");
        var expectedFull = Path.GetFullPath(relativeNonDefault);
        Assert.Equal($" --config \"{expectedFull}\"", CliDispatcher.FormatNonDefaultConfigArg(relativeNonDefault));
    }

    [Fact]
    public async Task ExplicitScanFlag_MatchesBareRun_ConflictsWithOtherCommands_AndIsBlockedInAgentMode()
    {
        using var tmp = new TempDir("cli");
        var missingCfg = tmp.Combine("missing.json");

        // --scan and bare run dispatch identically (both stop at missing config, no IMAP call).
        var (bareCode, _, bareErr) = await Cli.RunAsync(["--config", missingCfg], credentialStore: new FakeCredentialStore());
        var (scanCode, _, scanErr) = await Cli.RunAsync(["--scan", "--config", missingCfg], credentialStore: new FakeCredentialStore());
        Assert.Equal(1, bareCode);
        Assert.Equal(1, scanCode);
        Assert.Equal(bareErr, scanErr);
        Assert.Contains("Config file not found", scanErr);

        // --scan --backfill-size is accepted as a single scan command.
        var (scanBfCode, _, scanBfErr) = await Cli.RunAsync(["--scan", "--backfill-size", "1000", "--config", missingCfg], credentialStore: new FakeCredentialStore());
        Assert.Equal(1, scanBfCode);
        Assert.Contains("Config file not found", scanBfErr);

        // --scan combined with another command fails with "Specify only one of ...".
        var (conflictCode, _, conflictErr) = await Cli.RunAsync(["--scan", "--summary", "--config", missingCfg]);
        Assert.Equal(1, conflictCode);
        Assert.Contains("Specify only one of --scan", conflictErr);

        // --scan is blocked in agent mode (exit 2).
        var (agentFlagCode, _, agentFlagErr) = await Cli.RunAsync(["--agent", "--scan"]);
        Assert.Equal(2, agentFlagCode);
        Assert.Contains("not allowed in agent mode", agentFlagErr, StringComparison.OrdinalIgnoreCase);

        var (agentEnvCode, _, agentEnvErr) = await Cli.RunAsync(["--scan"], env: k => k == "OTTOZAMPE_AGENT" ? "1" : null);
        Assert.Equal(2, agentEnvCode);
        Assert.Contains("not allowed in agent mode", agentEnvErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Help_PrintsPrefixOnce_GroupsCommands_AndShowsOneCommandWhenNamed()
    {
        var (code, text, _) = await Cli.RunAsync(["--help"]);
        Assert.Equal(0, code);
        var prefix = CliDispatcher.SelfCommand();
        Assert.Single(Regex.Matches(text, Regex.Escape(prefix)));
        Assert.Contains($"Usage: {prefix} <command> [options]", text);
        foreach (var heading in new[] { "Scan:", "Classify:", "Clean up:", "Passwords:", "Other:", "Global options:" })
            Assert.Contains(heading, text);
        Assert.Contains("per-sender stats for classifying", text);
        Assert.Contains("OTTOZAMPE_HOME\\accounts.json", text);
        Assert.DoesNotContain("[--config accounts.json]", text);

        // A command next to --help narrows the help to that command, even when its value is missing.
        var (applyCode, applyText, applyErr) = await Cli.RunAsync(["--apply", "--help"]);
        Assert.Equal(0, applyCode);
        Assert.Empty(applyErr);
        Assert.Contains("--apply <plan_id|latest> --account <name>", applyText);
        Assert.DoesNotContain("--summary", applyText);
        Assert.DoesNotContain("Passwords:", applyText);
        Assert.Contains("Global options:", applyText);

        var (inlineCode, inlineText, _) = await Cli.RunAsync(["--undo=latest", "-?"]);
        Assert.Equal(0, inlineCode);
        Assert.Contains("--undo <run_id|latest>", inlineText);
        Assert.DoesNotContain("--plan ", inlineText);
    }

    [Fact]
    public async Task OttozampeHome_DefaultsConfig_WarnsWithHosts_AndExplicitConfigWins()
    {
        using var home = new TempDir("home");
        using var other = new TempDir("other");
        string? Env(string k) => k == "OTTOZAMPE_HOME" ? "  " + home.Path + "  " : null;

        // Without --config, state.db and accounts.json are looked up in OTTOZAMPE_HOME.
        var (sumCode, _, sumErr) = await Cli.RunAsync(["--summary"], env: Env);
        Assert.Equal(1, sumCode);
        Assert.Contains($"Database not found: {home.Combine("state.db")}", sumErr);

        // A config chosen by OTTOZAMPE_HOME still prints the non-default host warning.
        WriteAccountsConfig(home.Path, "main", "me@example.com");
        var (_, _, foldersErr) = await Cli.RunAsync(["--list-folders"], env: Env, credentialStore: new FakeCredentialStore());
        Assert.Contains("Using non-default config", foldersErr);
        Assert.Contains("imap.gmail.com:993", foldersErr);

        // An explicit --config wins over OTTOZAMPE_HOME.
        var otherCfg = other.Combine("accounts.json");
        var (cfgCode, _, cfgErr) = await Cli.RunAsync(["--summary", "--config", otherCfg], env: Env);
        Assert.Equal(1, cfgCode);
        Assert.Contains($"Database not found: {other.Combine("state.db")}", cfgErr);

        // A blank OTTOZAMPE_HOME is ignored.
        var (blankCode, _, blankErr) = await Cli.RunAsync(["--summary"], env: k => k == "OTTOZAMPE_HOME" ? " " : null);
        Assert.Equal(1, blankCode);
        Assert.Contains($"Database not found: {Path.GetFullPath("state.db")}", blankErr);
    }
}
