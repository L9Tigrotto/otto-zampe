using System.Text.Json;
using System.Text.RegularExpressions;
using MailKit;
using OttoZampe;
using Spectre.Console;
using static OttoZampe.Tests.CleanupFixtures;

namespace OttoZampe.Tests;

[Collection(SqliteTempDirCollection.Name)]
public class ConsoleUiTests
{
    [Fact]
    public void ConsoleUi_BuildTopSenderRows_SortsCapsTopNTruncatesAndSanitizes()
    {
        var groups = Enumerable.Range(1, 20)
            .Select(i => new SenderGroup(
                Sender: $"user{i:00}@example.com",
                Count: i == 7 ? 50 : i,
                HasListUnsubscribe: i % 2 == 0,
                SampleSubjects: i == 7
                    ? [new string('A', 80)]
                    : i == 20
                        ? []
                        : [$"Subj\n\t\u202E {i} [red]x[/] ["],
                ListIds: []))
            .ToList();

        // Include a tie on count=50 to verify secondary sort by Sender ascending.
        groups.Add(new SenderGroup("aaa@example.com", 50, true, ["Tie subject"], []));

        var rows = ConsoleUi.BuildTopSenderRows(groups, topN: 15, maxSubjectLength: 30);

        Assert.Equal(15, rows.Count);
        Assert.Equal("aaa@example.com", rows[0].Sender);
        Assert.Equal(50, rows[0].Count);
        Assert.Equal("user07@example.com", rows[1].Sender);
        Assert.Equal(50, rows[1].Count);
        Assert.Equal(30, rows[1].SampleSubject.Length);
        Assert.EndsWith("...", rows[1].SampleSubject);

        Assert.Equal("user20@example.com", rows[2].Sender);
        Assert.Equal("(no subject)", rows[2].SampleSubject);

        Assert.Equal("user19@example.com", rows[3].Sender);
        Assert.Equal("Subj   19 [red]x[/] [", rows[3].SampleSubject);
    }

    [Fact]
    public void ConsoleUi_EscapeMarkup_NeutralizesMarkupAndControlChars()
    {
        Assert.Equal("[[red]]x[[/]]", ConsoleUi.EscapeMarkup("[red]x[/]"));
        Assert.Equal("[[", ConsoleUi.EscapeMarkup("["));
        Assert.Equal("]]", ConsoleUi.EscapeMarkup("]"));
        Assert.Equal("hello world", ConsoleUi.EscapeMarkup("hello\n\r\u001B\u202Eworld".Replace("\n\r", "\n")));
        Assert.Equal("a b", ConsoleUi.EscapeMarkup("\u001B\u0007a\tb\u202E"));
    }

    [Theory]
    [InlineData(true, false, null, null, true, true)]
    [InlineData(false, true, null, null, true, true)]
    [InlineData(false, false, "1", null, true, true)]
    [InlineData(false, false, "true", null, true, true)]
    [InlineData(false, false, null, "dumb", true, true)]
    [InlineData(false, false, null, "DUMB", true, true)]
    [InlineData(false, false, null, null, false, true)]
    [InlineData(false, false, null, null, true, false)]
    [InlineData(false, false, "", "xterm-256color", true, false)]
    public void ConsoleUi_ShouldUsePlainOutput_DecidesCorrectly(
        bool plainFlag,
        bool redirected,
        string? noColor,
        string? term,
        bool interactive,
        bool expectedPlain)
    {
        Assert.Equal(expectedPlain, ConsoleUi.ShouldUsePlainOutput(plainFlag, redirected, noColor, term, interactive));
    }

    [Fact]
    public void ConsoleUi_RenderSummaryAndErrors_ToStringWriterConsole_EscapesHostileMarkup()
    {
        static IAnsiConsole CreateBufferedConsole(StringWriter writer, bool unicode)
        {
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(writer)
            });
            console.Profile.Width = 120;
            console.Profile.Capabilities.Unicode = unicode;
            return console;
        }

        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        var ui = new ConsoleUi(
            CreateBufferedConsole(outWriter, unicode: false),
            CreateBufferedConsole(errWriter, unicode: false),
            plain: false,
            verbose: false);

        var accounts = new List<AccountConfig>
        {
            new() { Name = "acc[1]", Provider = "gmail", Username = "u@example.com" }
        };
        var groups = new List<SenderGroup>
        {
            new("[red]evil[/]@example.com", 42, true, ["Alert [ urgent [bold]now[/]"], []),
            new("plain@example.com", 3, false, ["Hello"], [])
        };
        var progress = new List<FolderProgress>
        {
            new("acc[1]", "INBOX", 40000, 120000)
        };

        ui.WriteHeader(accounts, backfill: true);
        ui.WriteScanSummary(groups, totalMessages: 45, backfill: true, progress);
        ui.WritePasswordList([("acc[1]", true), ("other", false)]);
        ui.WriteFooter(@"C:\reports\2026-11-27.md", TimeSpan.FromSeconds(12.34));

        var renderedOut = outWriter.ToString();
        Assert.Contains("otto-zampe", renderedOut);
        Assert.Contains("acc[1]", renderedOut);
        Assert.Contains("[red]evil[/]@example.com", renderedOut);
        Assert.Contains("Alert [ urgent [bold]now[/]", renderedOut);
        Assert.Contains("42", renderedOut);
        Assert.Contains("yes", renderedOut);
        Assert.Contains("no", renderedOut);
        Assert.Contains("scanned 40000 of 120000", renderedOut);
        Assert.Contains(@"C:\reports\2026-11-27.md", renderedOut);
        Assert.Contains("done in 12.3s", renderedOut);
        // ASCII fallback when Unicode=false should not emit box-drawing characters.
        Assert.DoesNotContain("╭", renderedOut);
        Assert.DoesNotContain("─", renderedOut);

        // Non-verbose hides stack trace; verbose includes it.
        Exception thrown;
        try
        {
            throw new InvalidOperationException("bad [red]header[/] [");
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        ui.WriteErrors([new ScanError("acc[1]/INBOX", thrown.Message, thrown)]);
        var nonVerboseErr = errWriter.ToString();
        Assert.Contains("acc[1]/INBOX", nonVerboseErr);
        Assert.Contains("bad [red]header[/] [", nonVerboseErr);
        Assert.DoesNotContain(nameof(ConsoleUi_RenderSummaryAndErrors_ToStringWriterConsole_EscapesHostileMarkup), nonVerboseErr);

        var verboseErrWriter = new StringWriter();
        var verboseUi = new ConsoleUi(
            CreateBufferedConsole(new StringWriter(), unicode: false),
            CreateBufferedConsole(verboseErrWriter, unicode: false),
            plain: false,
            verbose: true);
        verboseUi.WriteErrors([new ScanError("acc[1]/INBOX", thrown.Message, thrown)]);
        var verboseErr = verboseErrWriter.ToString();
        Assert.Contains("bad [red]header[/] [", verboseErr);
        Assert.Contains(nameof(ConsoleUi_RenderSummaryAndErrors_ToStringWriterConsole_EscapesHostileMarkup), verboseErr);
    }

    [Fact]
    public async Task ConsoleUi_PlainMode_RendersProgressAndSummaryWithoutLiveWidgets()
    {
        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        var dummy = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(outWriter)
        });
        var ui = new ConsoleUi(dummy, dummy, plain: true, verbose: false, plainOut: outWriter, plainErr: errWriter);

        var accounts = new List<AccountConfig>
        {
            new() { Name = "personal", Provider = "gmail", Username = "u@example.com", Folders = ["INBOX"] }
        };
        ui.WriteHeader(accounts, backfill: false);

        await ui.RunWithProgressAsync(accounts, reporter =>
        {
            reporter.ReportStatus("personal", null, "connecting");
            reporter.ReportProgress("personal", "INBOX", 0, 450);
            reporter.ReportProgress("personal", "INBOX", 200, 450);
            reporter.ReportProgress("personal", "INBOX", 450, 450);
            reporter.ReportFolderFinished("personal", "INBOX", "done");
            return Task.CompletedTask;
        });

        ui.WriteScanSummary(
            [new SenderGroup("news@example.com", 5, true, ["Weekly"], [])],
            totalMessages: 5,
            backfill: false,
            [new FolderProgress("personal", "INBOX", 40000, 120000)]);
        ui.WriteFooter("report.md", TimeSpan.FromSeconds(2.5));

        var text = outWriter.ToString();
        Assert.Contains("otto-zampe (scan) | accounts: personal", text);
        Assert.Contains("[personal/INBOX] Progress: 200/450", text);
        Assert.Contains("[personal/INBOX] Progress: 450/450", text);
        Assert.Contains("news@example.com", text);
        Assert.Contains("[personal/INBOX] scanned 40000 of 120000", text);
        Assert.Contains("Report: report.md", text);
        Assert.Contains("done in 2.5s", text);
    }

    [Fact]
    public async Task ConsoleUi_RichProgress_RunsTasksAndHandlesZeroAndFailedFolders()
    {
        var outWriter = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.Yes,
            Out = new AnsiConsoleOutput(outWriter)
        });
        console.Profile.Width = 120;
        console.Profile.Capabilities.Unicode = false;

        var ui = new ConsoleUi(console, console, plain: false, verbose: false);
        var accounts = new List<AccountConfig>
        {
            new() { Name = "acc[1]", Provider = "gmail", Username = "u@example.com", Folders = ["INBOX", "Empty", "Broken"] }
        };

        var captured = new List<(string Account, string Folder, Exception Ex)>();
        await ui.RunWithProgressAsync(accounts, reporter =>
        {
            var forwarding = new ForwardingScanReporter(reporter, (a, f, ex) => captured.Add((a, f, ex)));
            forwarding.ReportStatus("acc[1]", null, "connecting");
            forwarding.ReportProgress("acc[1]", "INBOX", 0, 100);
            forwarding.ReportProgress("acc[1]", "INBOX", 100, 100);
            forwarding.ReportFolderFinished("acc[1]", "INBOX");
            forwarding.ReportFolderFinished("acc[1]", "Empty", "empty");
            forwarding.ReportFolderFailed("acc[1]", "Broken", new IOException("drop"));
            return Task.CompletedTask;
        });

        Assert.Single(captured);
        Assert.Equal("Broken", captured[0].Folder);
        var rendered = outWriter.ToString();
        Assert.Contains("acc[1]/INBOX", rendered);
        Assert.Contains("100/100", rendered);
        Assert.Contains("0/0", rendered);
        Assert.Contains("failed", rendered);
    }

    [Fact]
    public async Task ConsoleUi_ConcurrentReporters_PlainAndRichStaySynchronized()
    {
        var accounts = Enumerable.Range(1, 4)
            .Select(i => new AccountConfig { Name = $"acc{i}", Provider = "gmail", Username = $"u{i}@example.com", Folders = ["INBOX"] })
            .ToList();

        // Plain reporter: concurrent writes must produce intact, properly prefixed lines.
        var plainOut = new StringWriter();
        var plainReporter = new PlainScanReporter(plainOut);
        await Task.WhenAll(accounts.Select(a => Task.Run(() =>
        {
            for (int step = 1; step <= 25; step++)
            {
                plainReporter.ReportStatus(a.Name, "INBOX", $"step {step}");
                plainReporter.ReportProgress(a.Name, "INBOX", step, 25);
            }
            plainReporter.ReportFolderFinished(a.Name, "INBOX", "done");
        })));

        var lines = plainOut.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(accounts.Count * (25 * 2 + 1), lines.Length);
        Assert.All(lines, line => Assert.Matches(@"^\[acc[1-4]/INBOX\] ", line));

        // Rich Spectre reporter: concurrent progress updates across accounts complete cleanly.
        var richOut = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.Yes,
            Out = new AnsiConsoleOutput(richOut)
        });
        console.Profile.Width = 120;
        console.Profile.Capabilities.Unicode = false;

        var ui = new ConsoleUi(console, console, plain: false, verbose: false);
        await ui.RunWithProgressAsync(accounts, async reporter =>
        {
            await Task.WhenAll(accounts.Select(a => Task.Run(() =>
            {
                reporter.ReportStatus(a.Name, null, "connecting");
                for (int step = 0; step <= 10; step++)
                    reporter.ReportProgress(a.Name, "INBOX", step, 10);
                reporter.ReportFolderFinished(a.Name, "INBOX");
            })));
        });

        var rendered = richOut.ToString();
        foreach (var account in accounts)
            Assert.Contains($"{account.Name}/INBOX", rendered);
    }

    [Fact]
    public void ProgressLayout_ComputesFixedWidths_PadsLabels_ShrinksBarThenTruncatesLabels()
    {
        var labels = new[]
        {
            "personal/INBOX",
            "work/[Gmail]/Tutti i messaggi",
            "a/b"
        };
        var widest = labels.Max(l => l.Length); // 29

        // Wide terminal: full label width + default bar width, every padded label has identical width.
        var wide = ConsoleUi.ComputeProgressLayout(labels, terminalWidth: 140);
        Assert.Equal(widest, wide.LabelWidth);
        Assert.Equal(ConsoleUi.DefaultProgressBarWidth, wide.BarWidth);
        Assert.Equal(ConsoleUi.ProgressCounterWidth, wide.CounterWidth);
        Assert.Equal(ConsoleUi.ProgressElapsedWidth, wide.ElapsedWidth);
        Assert.Equal(ConsoleUi.ProgressStatusWidth, wide.StatusWidth);

        var padded = labels.Select(l => ConsoleUi.FormatProgressLabel(l, wide.LabelWidth)).ToList();
        Assert.All(padded, p => Assert.Equal(wide.LabelWidth, p.Length));
        Assert.Equal("personal/INBOX".PadRight(widest), padded[0]);
        Assert.Equal("work/[Gmail]/Tutti i messaggi", padded[1]);

        // Moderately narrow terminal: shrinks bar width FIRST while preserving full LabelWidth.
        // Fixed overhead = 4 + 13 + 8 + 15 + 6 = 46; widest(29) + defaultBar(24) + 46 = 99.
        // At terminalWidth = 89 (overflow 10), bar shrinks from 24 to 14, label stays 29.
        var medium = ConsoleUi.ComputeProgressLayout(labels, terminalWidth: 89);
        Assert.Equal(widest, medium.LabelWidth);
        Assert.Equal(ConsoleUi.DefaultProgressBarWidth - 10, medium.BarWidth);

        // Narrow terminal: bar shrinks to MinProgressBarWidth (8) first, then label shrinks and truncates with ellipsis.
        // widest(29) + minBar(8) + 46 = 83; at terminalWidth = 73, bar=8 and label=19.
        var narrow = ConsoleUi.ComputeProgressLayout(labels, terminalWidth: 73);
        Assert.Equal(ConsoleUi.MinProgressBarWidth, narrow.BarWidth);
        Assert.Equal(19, narrow.LabelWidth);

        var truncatedLong = ConsoleUi.FormatProgressLabel("work/[Gmail]/Tutti i messaggi", narrow.LabelWidth);
        Assert.Equal(19, truncatedLong.Length);
        Assert.EndsWith("...", truncatedLong);

        var paddedShort = ConsoleUi.FormatProgressLabel("a/b", narrow.LabelWidth);
        Assert.Equal(19, paddedShort.Length);
        Assert.StartsWith("a/b", paddedShort);

        // Fixed-width counter and elapsed cells are right-aligned.
        var counter = ConsoleUi.FormatCounterCell(2000, 2000, hasCount: true, failed: false);
        Assert.Equal(ConsoleUi.ProgressCounterWidth, counter.Length);
        Assert.EndsWith("2000/2000", counter);

        var counterFailed = ConsoleUi.FormatCounterCell(10, 100, hasCount: true, failed: true);
        Assert.Equal(ConsoleUi.ProgressCounterWidth, counterFailed.Length);
        Assert.EndsWith("-", counterFailed);

        var elapsedNone = ConsoleUi.FormatElapsedCell(null);
        Assert.Equal(ConsoleUi.ProgressElapsedWidth, elapsedNone.Length);
        Assert.EndsWith("-", elapsedNone);

        var elapsedVal = ConsoleUi.FormatElapsedCell(new TimeSpan(0, 2, 5));
        Assert.Equal("00:02:05", elapsedVal);
        Assert.Equal(ConsoleUi.ProgressElapsedWidth, elapsedVal.Length);
    }

    [Fact]
    public void ProgressStatus_FormatsFixedWidthTextAndColorForEveryState()
    {
        var waiting = ConsoleUi.FormatStatusCell(ProgressStatusKind.Waiting);
        Assert.Equal(ConsoleUi.ProgressStatusWidth, waiting.Length);
        Assert.StartsWith("waiting", waiting);
        Assert.Equal(Color.Grey, ConsoleUi.GetStatusColor(ProgressStatusKind.Waiting));

        var working = ConsoleUi.FormatStatusCell(ProgressStatusKind.Working, ConsoleUi.NormalizeWorkingStatus("connecting to imap.gmail.com:993"));
        Assert.Equal(ConsoleUi.ProgressStatusWidth, working.Length);
        Assert.StartsWith("connecting", working);
        Assert.Equal(Color.Grey, ConsoleUi.GetStatusColor(ProgressStatusKind.Working));
        Assert.Equal("authenticating", ConsoleUi.NormalizeWorkingStatus("password from credential manager"));
        Assert.Equal("resetting", ConsoleUi.NormalizeWorkingStatus("UIDVALIDITY changed (now 99); reset"));

        var (doneKind, doneText) = ConsoleUi.NormalizeFinishedStatus(null, fetchedMessages: true);
        Assert.Equal(ProgressStatusKind.Done, doneKind);
        Assert.Equal(Color.Green, ConsoleUi.GetStatusColor(doneKind));
        var doneCell = ConsoleUi.FormatStatusCell(doneKind, doneText);
        Assert.Equal(ConsoleUi.ProgressStatusWidth, doneCell.Length);
        Assert.StartsWith("done", doneCell);

        var (coveredFetchedKind, coveredFetchedText) = ConsoleUi.NormalizeFinishedStatus("fully covered", fetchedMessages: true);
        Assert.Equal(ProgressStatusKind.Done, coveredFetchedKind);
        Assert.Equal("fully covered", coveredFetchedText);

        var (noNewKind, noNewText) = ConsoleUi.NormalizeFinishedStatus("no new messages", fetchedMessages: false);
        Assert.Equal(ProgressStatusKind.Skipped, noNewKind);
        Assert.Equal(Color.Yellow, ConsoleUi.GetStatusColor(noNewKind));
        var noNewCell = ConsoleUi.FormatStatusCell(noNewKind, noNewText);
        Assert.Equal(ConsoleUi.ProgressStatusWidth, noNewCell.Length);
        Assert.Equal("no new messages", noNewCell);

        var (emptyCoveredKind, emptyCoveredText) = ConsoleUi.NormalizeFinishedStatus("empty, fully covered", fetchedMessages: false);
        Assert.Equal(ProgressStatusKind.Skipped, emptyCoveredKind);
        Assert.Equal(ConsoleUi.ProgressStatusWidth, ConsoleUi.FormatStatusCell(emptyCoveredKind, emptyCoveredText).Length);

        var failed = ConsoleUi.FormatStatusCell(ProgressStatusKind.Failed);
        Assert.Equal(ConsoleUi.ProgressStatusWidth, failed.Length);
        Assert.StartsWith("failed", failed);
        Assert.Equal(Color.Red, ConsoleUi.GetStatusColor(ProgressStatusKind.Failed));
    }

    [Fact]
    public async Task Cli_Apply_PrintsPhaseProgressInPlainMode_SanitizesIt_AndRichModeEscapesMarkup()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
        var (dbPath, _, planId, fake) = SeedFiveMessageThreadPlan(dir);
        var cfgPath = Path.Combine(dir, "accounts.json");
        var credStore = new FakeCredentialStore(isAvailable: true);
        credStore.Set("personal", "app-pw-1234", "imap.gmail.com|993|me@example.com");

        var (code, text, _) = await Cli.RunAsync(
            ["--apply", planId, "--account", "personal", "--dry-run", "--plain", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, clock: () => NowUtc,
            labelerFactory: (_, _) => fake);
        Assert.Equal(0, code);
        int Pos(string s) { var i = text.IndexOf(s, StringComparison.Ordinal); Assert.True(i >= 0, $"Missing '{s}' in:\n{text}"); return i; }
        var order = new[]
        {
            Pos("Connecting to personal and opening [Gmail]/All Mail..."),
            Pos("UIDVALIDITY 100 matches the plan"),
            Pos("Checking threads: new messages since the plan: 0"),
            Pos("Fetching live metadata for 5 planned message(s)..."),
            Pos("Live metadata: 5/5"),
            Pos("Dry run complete")
        };
        Assert.Equal(order.OrderBy(i => i), order);
        Assert.DoesNotContain('\u001b', text);

        // Old plan through the CLI: the slow-path notice is printed once as a warning on stderr.
        TempDir.ExecSql(dbPath, "UPDATE plan_messages SET snapshot_last_uid = NULL;");
        var (legacyCode, _, legacyErr) = await Cli.RunAsync(
            ["--apply", planId, "--account", "personal", "--dry-run", "--plain", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, clock: () => NowUtc,
            labelerFactory: (_, _) => fake);
        Assert.Equal(0, legacyCode);
        Assert.Single(Regex.Matches(legacyErr, Regex.Escape("Warning: " + CleanupRunner.SlowThreadCheckNotice)));
        Assert.Contains("Using non-default config", legacyErr);
        Assert.Contains("imap.gmail.com:993", legacyErr);

        // --thorough-threads is ignored (with a warning on stderr) outside --apply.
        var (_, _, hintErr) = await Cli.RunAsync(["--schema", "--thorough-threads"]);
        Assert.Contains("--thorough-threads is ignored", hintErr);
        Assert.DoesNotContain("Warning: Warning:", hintErr);

        // Hostile folder names in progress lines: plain strips control chars, rich escapes markup instead of interpreting it.
        const string hostile = "Opened [red]x[/] \u001b[31mEVIL\u0007";
        var plainOut = new StringWriter();
        var plainConsole = AnsiConsole.Create(new AnsiConsoleSettings { Ansi = AnsiSupport.No, Out = new AnsiConsoleOutput(plainOut) });
        new ConsoleUi(plainConsole, plainConsole, plain: true, plainOut: plainOut, plainErr: new StringWriter()).WriteInfo(hostile);
        Assert.DoesNotContain('\u001b', plainOut.ToString());
        Assert.DoesNotContain('\u0007', plainOut.ToString());
        Assert.Contains("[red]x[/]", plainOut.ToString());

        var richOut = new StringWriter();
        var richConsole = AnsiConsole.Create(new AnsiConsoleSettings { Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors, Interactive = InteractionSupport.No, Out = new AnsiConsoleOutput(richOut) });
        richConsole.Profile.Width = 200;
        new ConsoleUi(richConsole, richConsole, plain: false).WriteInfo(hostile);
        Assert.Contains("[red]x[/]", richOut.ToString());
        Assert.DoesNotContain('\u001b', richOut.ToString());
    }

    // Records whether a live display was still drawing at the moment the typed prompt is read.
    private sealed class PromptProbeReader(ConsoleUi ui, StringWriter output, string answer) : TextReader
    {
        public bool? LiveDisplayActiveAtPrompt { get; private set; }
        public string OutputAtPrompt { get; private set; } = "";

        public override string? ReadLine()
        {
            LiveDisplayActiveAtPrompt = ui.IsLiveDisplayActive;
            OutputAtPrompt = StripAnsi(output.ToString());
            return answer;
        }
    }

    [Fact]
    public async Task Cli_ApplyAndUndo_RichMode_HeaderLiveBarsPromptAfterProgress_ResultPanelAndUndoHint()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
        var (_, _, planId, fake) = SeedFiveMessageThreadPlan(dir);
        var cfgPath = Path.Combine(dir, "accounts.json");
        var credStore = new FakeCredentialStore(isAvailable: true);
        credStore.Set("personal", "app-pw-1234", "imap.gmail.com|993|me@example.com");

        // Narrower than the undo hint, which must still come out on one line.
        var (ui, outW, errW) = CreateRichUi(width: 100);
        var probe = new PromptProbeReader(ui, outW, "LABEL 5");
        var (code, _, _) = await Cli.RunAsync(
            ["--apply", planId, "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, clock: () => NowUtc,
            stdinReader: probe, labelerFactory: (_, _) => fake, consoleUi: ui, stdout: outW, stderr: errW);

        Assert.Equal(0, code);
        Assert.Contains("Using non-default config", StripAnsi(errW.ToString()));
        Assert.DoesNotContain("Errors", StripAnsi(errW.ToString()));
        Assert.False(probe.LiveDisplayActiveAtPrompt);
        Assert.False(ui.IsLiveDisplayActive);

        // Before the prompt: header panel, then phase rows that all finished (bar reached 5/5).
        var beforePrompt = probe.OutputAtPrompt;
        var promptAt = beforePrompt.IndexOf("Type LABEL 5 to confirm", StringComparison.Ordinal);
        Assert.True(promptAt > 0, beforePrompt);
        int Before(string s) { var i = beforePrompt.IndexOf(s, StringComparison.Ordinal); Assert.True(i >= 0 && i < promptAt, $"Missing '{s}' before prompt in:\n{beforePrompt}"); return i; }
        Assert.True(Before("otto-zampe (apply)") < Before(CleanupRunner.ConnectStep));
        Before("account:  personal");
        Before("folder:   [Gmail]/All Mail");
        Before($"plan id:  {planId}");
        Before("plan age:");
        Before("label:    OttoZampe/junk-20261127-1200");
        Before("uidvalidity ok");
        Before(CleanupRunner.ThreadCheckStep);
        Before("no new mail");
        Before(CleanupRunner.MetadataStep);
        Before("5/5");
        Assert.Contains(" done ", beforePrompt[beforePrompt.LastIndexOf(CleanupRunner.MetadataStep, StringComparison.Ordinal)..]);
        Before("Senders to label");
        Before("To label");
        // Rich preview panel repeats Account and Label right above the prompt.
        var applyPreviewTail = beforePrompt[beforePrompt.LastIndexOf("Preview", StringComparison.Ordinal)..];
        Assert.Contains("Account", applyPreviewTail);
        Assert.Contains("personal", applyPreviewTail);
        Assert.Contains("Label", applyPreviewTail);
        Assert.Contains("OttoZampe/junk-20261127-1200", applyPreviewTail);
        Assert.DoesNotContain("Connecting to personal", beforePrompt);
        Assert.DoesNotContain("Live metadata: 5/5", beforePrompt);

        // After the prompt: the labelling bar, the result panel and an undo hint for the running build.
        var afterPrompt = StripAnsi(outW.ToString())[promptAt..];
        Assert.Contains("Label OttoZampe/junk-20261127-1200", afterPrompt);
        Assert.Contains("5/5", afterPrompt);
        Assert.Contains("Applied", afterPrompt);
        Assert.Contains("Labelled", afterPrompt);
        Assert.Contains("Elapsed", afterPrompt);
        var runId = Regex.Match(afterPrompt, @"run-\d{8}-\d{6}-[0-9a-f]{8}").Value;
        Assert.NotEmpty(runId);
        var dll = Path.Combine(AppContext.BaseDirectory, "OttoZampe.dll");
        var hint = $"To undo: dotnet \"{dll}\" --undo {runId} --account \"personal\"";
        Assert.True(hint.Length > 100);
        Assert.Contains(hint, afterPrompt);
        Assert.Single(fake.AddedBatches);

        // Undo: same layout, removal bar, result panel; prompt only after the display stopped.
        var (undoUi, undoOut, undoErr) = CreateRichUi();
        var undoProbe = new PromptProbeReader(undoUi, undoOut, "UNDO 5");
        var (undoCode, _, _) = await Cli.RunAsync(
            ["--undo", runId, "--account", "personal", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, clock: () => NowUtc,
            stdinReader: undoProbe, labelerFactory: (_, _) => fake, consoleUi: undoUi, stdout: undoOut, stderr: undoErr);
        Assert.Equal(0, undoCode);
        Assert.False(undoProbe.LiveDisplayActiveAtPrompt);
        var undoBefore = undoProbe.OutputAtPrompt;
        Assert.Contains("otto-zampe (undo)", undoBefore);
        Assert.Contains($"run id:   {runId}", undoBefore);
        Assert.Contains("Type UNDO 5 to confirm", undoBefore);
        Assert.Contains("To undo", undoBefore);
        var undoPreviewTail = undoBefore[undoBefore.LastIndexOf("Preview", StringComparison.Ordinal)..];
        Assert.Contains("Account", undoPreviewTail);
        Assert.Contains("personal", undoPreviewTail);
        Assert.Contains("Label", undoPreviewTail);
        Assert.Contains("OttoZampe/junk-20261127-1200", undoPreviewTail);
        var undoAfter = StripAnsi(undoOut.ToString())[undoBefore.Length..];
        Assert.Contains("Remove OttoZampe/junk-20261127-1200", undoAfter);
        Assert.Contains("5/5", undoAfter);
        Assert.Contains("Undone", undoAfter);
        Assert.Contains("Removed", undoAfter);
        Assert.Single(fake.RemovedBatches);
    }

    [Fact]
    public async Task Cli_Apply_RichMode_SlowThreadPath_WarnsDuringLiveDisplay_AndCountsSearches()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
        var (dbPath, _, planId, fake) = SeedFiveMessageThreadPlan(dir);
        TempDir.ExecSql(dbPath, "UPDATE plan_messages SET snapshot_last_uid = NULL;");
        var credStore = new FakeCredentialStore(isAvailable: true);
        credStore.Set("personal", "app-pw-1234", "imap.gmail.com|993|me@example.com");

        var (ui, outW, errW) = CreateRichUi();
        var (code, _, _) = await Cli.RunAsync(
            ["--apply", planId, "--account", "personal", "--dry-run", "--config", Path.Combine(dir, "accounts.json")],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, clock: () => NowUtc,
            labelerFactory: (_, _) => fake, consoleUi: ui, stdout: outW, stderr: errW);
        Assert.Equal(0, code);
        Assert.False(ui.IsLiveDisplayActive);
        var text = StripAnsi(outW.ToString());
        var errText = StripAnsi(errW.ToString());
        Assert.Contains("Warning:", errText);
        Assert.Contains("no scan snapshot", errText);
        Assert.Contains("3 searched", text);
        Assert.Contains("otto-zampe (apply, dry run)", text);
        Assert.Contains("Dry run complete", text);
        Assert.Equal(3, fake.ThreadSearchCount);
    }

    [Fact]
    public async Task Apply_RichMode_FailureOrCancelStopsDisplayCleanly_AndRowsShowStopped()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
        var (dbPath, account, planId, fake) = SeedFiveMessageThreadPlan(dir);
        using var store = new StateStore(dbPath, TextWriter.Null, allowMigrate: false);

        // Cancelled during the thread check: the 'using' stops the display before the exception reaches the caller.
        var (ui, outW, _) = CreateRichUi();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var steps = ui.CreateCleanupProgress();
            await CleanupRunner.ApplyAsync(store, account, fake, new ApplyOptions(planId, "personal"),
                _ => Assert.Fail("no preview after cancel"),
                _ =>
                {
                    Assert.Fail("no prompt after cancel");
                    return null;
                },
                nowUtc: NowUtc, batchDelay: TimeSpan.Zero, cancellationToken: cts.Token, steps: steps);
        });
        Assert.False(ui.IsLiveDisplayActive);
        var text = StripAnsi(outW.ToString());
        Assert.Contains("uidvalidity ok", text);
        Assert.Contains("stopped", text);
        Assert.Contains("not run", text);

        // UIDVALIDITY mismatch through the CLI: display stopped, error goes to the error panel.
        fake.LiveUidValidity = 999;
        var credStore = new FakeCredentialStore(isAvailable: true);
        credStore.Set("personal", "app-pw-1234", "imap.gmail.com|993|me@example.com");
        var (cliUi, cliOut, cliErr) = CreateRichUi();
        var (cliCode, _, _) = await Cli.RunAsync(
            ["--apply", planId, "--account", "personal", "--config", Path.Combine(dir, "accounts.json")],
            isInputRedirected: false, isOutputRedirected: false,
            credentialStore: credStore, clock: () => NowUtc, stdin: "",
            labelerFactory: (_, _) => fake, consoleUi: cliUi, stdout: cliOut, stderr: cliErr);
        Assert.Equal(1, cliCode);
        Assert.False(cliUi.IsLiveDisplayActive);
        Assert.Contains("stopped", cliOut.ToString());
        Assert.Contains("Errors", cliErr.ToString());
        Assert.Contains("UIDVALIDITY mismatch", cliErr.ToString());
        Assert.DoesNotContain("app-pw-1234", cliOut.ToString() + cliErr.ToString());
    }

    [Fact]
    public async Task Cli_Plan_RichTableShowsPhaseBarsAndHeader_JsonAndPlainStayClean()
    {
        using var tmp = new TempDir("cleanup");
        var dir = tmp.Path;
        SeedFiveMessageThreadPlan(dir);
        var cfgPath = Path.Combine(dir, "accounts.json");

        var (ui, outW, _) = CreateRichUi();
        var (richCode, _, _) = await Cli.RunAsync(["--plan", "--config", cfgPath],
            clock: () => NowUtc.AddMinutes(5), consoleUi: ui, stdout: outW);
        Assert.Equal(0, richCode);
        var text = StripAnsi(outW.ToString());
        int Pos(string s) { var i = text.IndexOf(s, StringComparison.Ordinal); Assert.True(i >= 0, $"Missing '{s}' in:\n{text}"); return i; }
        Assert.True(Pos(CleanupPlanner.ReadStep) < Pos(TerminalText.UntrustedCompactHeader));
        Pos(CleanupPlanner.EvaluateStep);
        Pos(CleanupPlanner.SaveStep);
        Pos("1/1");
        Assert.True(Pos(TerminalText.UntrustedCompactHeader) < Pos("otto-zampe (plan)"));
        Pos("plan id:");
        Pos("accounts: personal");
        Assert.False(ui.IsLiveDisplayActive);

        // JSON on stdout gets no live display mixed in.
        var (jsonUi, jsonConsoleOut, _) = CreateRichUi();
        var (jsonCode, jsonOut, _) = await Cli.RunAsync(["--plan", "--format", "json", "--config", cfgPath],
            clock: () => NowUtc.AddMinutes(6), consoleUi: jsonUi);
        Assert.Equal(0, jsonCode);
        using (JsonDocument.Parse(jsonOut)) { }
        Assert.DoesNotContain(CleanupPlanner.ReadStep, jsonConsoleOut.ToString());

        // Plain table: unchanged compact text, no step rows.
        var (plainCode, plainOut, _) = await Cli.RunAsync(["--plan", "--config", cfgPath],
            clock: () => NowUtc.AddMinutes(7));
        Assert.Equal(0, plainCode);
        Assert.StartsWith(TerminalText.UntrustedCompactHeader, plainOut);
        Assert.DoesNotContain(CleanupPlanner.ReadStep, plainOut);
    }

    [Fact]
    public void RichCleanupPanels_EscapeHostileText_AndPlainResultLinesStayUnchanged()
    {
        const string hostile = "acc[red]x[/]\u001b[31m\u0007";
        var (ui, outW, _) = CreateRichUi(ansi: false, width: 200);
        ui.WriteCleanupHeader(new CleanupHeader("apply", hostile, "[Gmail]/All [b]Mail", "OttoZampe/junk-1", "Plan ID", "p[bold]1", "2026-11-27T10:00:00Z", TimeSpan.FromHours(2), DryRun: true));
        var skipped = new Dictionary<string, int> { ["starred"] = 2, ["[red]evil[/]"] = 1 };
        ui.WriteApplyPreview(new ApplyPreview("p1", hostile, "f", "OttoZampe/junk-1", 3, skipped, DryRun: true, "2026-11-27T10:00:00Z", TimeSpan.FromHours(2),
            [new ActionSenderBreakdownRow("[link]x@y.example[/]", 3, HumanOverride: true)]));
        ui.WriteApplyResult(new ApplyResult("run-1", "p1", hostile, "f", "OttoZampe/junk-1", 3, 3, skipped, DryRun: false, Aborted: false), TimeSpan.FromSeconds(65));
        ui.WriteUndoResult(new UndoResult("run-1", [new UndoAccountResult(hostile, "f", "OttoZampe/junk-1", 3, 3, skipped, Aborted: false)], 3, false), TimeSpan.FromSeconds(5));
        var text = outW.ToString();
        Assert.Contains("otto-zampe (apply, dry run)", text);
        Assert.Contains("acc[red]x[/][31m", text);
        Assert.Contains("[Gmail]/All [b]Mail", text);
        Assert.Contains("p[bold]1", text);
        Assert.Contains("2h 0m ago", text);
        Assert.Contains("[link]x@y.example[/] (human)", text);
        Assert.Contains("[red]evil[/]", text);
        Assert.Contains("00:01:05", text);
        Assert.Contains("Removed", text);
        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain('\u0007', text);

        // Plain mode keeps the exact result lines the CLI printed before (and no header block of its own).
        var plainOut = new StringWriter();
        var dummy = AnsiConsole.Create(new AnsiConsoleSettings { Ansi = AnsiSupport.No, Out = new AnsiConsoleOutput(plainOut) });
        var plainUi = new ConsoleUi(dummy, dummy, plain: true, plainOut: plainOut, plainErr: new StringWriter());
        Assert.Null(plainUi.CreateCleanupProgress());
        plainUi.WriteCleanupHeader(new CleanupHeader("apply", "a", "f", "l", "Plan ID", "p"));
        plainUi.WriteApplyResult(new ApplyResult("run-1", "p1", "a", "f", "OttoZampe/junk-1", 3, 3, skipped, false, false), TimeSpan.Zero);
        plainUi.WriteUndoResult(new UndoResult("run-1", [], 3, false), TimeSpan.Zero);
        Assert.Equal(
            "Applied label 'OttoZampe/junk-1' to 3 message(s). Run ID: run-1" + Environment.NewLine +
            "Undo complete for run 'run-1': removed label from 3 message(s)." + Environment.NewLine,
            plainOut.ToString());
    }
}
