using System.Globalization;
using System.Text;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace OttoZampe;

public sealed record SenderSummaryRow(
    string Sender,
    int Count,
    bool HasListUnsubscribe,
    string SampleSubject);

public sealed class ConsoleUi
{
    public const int DefaultTopSenders = 15;
    public const int DefaultMaxSubjectLength = 60;

    private readonly IAnsiConsole _out;
    private readonly IAnsiConsole _err;
    private readonly TextWriter _plainOut;
    private readonly TextWriter _plainErr;
    private readonly bool _plain;
    private readonly bool _verbose;

    public ConsoleUi(
        IAnsiConsole outConsole,
        IAnsiConsole errConsole,
        bool plain,
        bool verbose = false,
        TextWriter? plainOut = null,
        TextWriter? plainErr = null)
    {
        _out = outConsole;
        _err = errConsole;
        _plain = plain;
        _verbose = verbose;
        _plainOut = plainOut ?? Console.Out;
        _plainErr = plainErr ?? Console.Error;
    }

    public bool IsPlain => _plain;

    public static bool ShouldUsePlainOutput(
        bool plainFlag,
        bool isOutputRedirected,
        string? noColorEnv,
        string? termEnv = null,
        bool isInteractive = true)
    {
        if (plainFlag || isOutputRedirected || !isInteractive)
            return true;

        if (!string.IsNullOrEmpty(noColorEnv))
            return true;

        if (string.Equals(termEnv?.Trim(), "dumb", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    public static ConsoleUi CreateDefault(bool plainFlag, bool verbose)
    {
        var noColor = Environment.GetEnvironmentVariable("NO_COLOR");
        var term = Environment.GetEnvironmentVariable("TERM");
        var redirected = Console.IsOutputRedirected;

        var prePlain = ShouldUsePlainOutput(plainFlag, redirected, noColor, term);
        var outSettings = prePlain
            ? new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(Console.Out)
            }
            : new AnsiConsoleSettings
            {
                Out = new AnsiConsoleOutput(Console.Out)
            };

        var outConsole = AnsiConsole.Create(outSettings);
        var plain = prePlain || !outConsole.Profile.Capabilities.Interactive || !outConsole.Profile.Capabilities.Ansi;

        var errSettings = plain
            ? new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(Console.Error)
            }
            : new AnsiConsoleSettings
            {
                Out = new AnsiConsoleOutput(Console.Error)
            };

        var errConsole = AnsiConsole.Create(errSettings);
        return new ConsoleUi(outConsole, errConsole, plain, verbose, Console.Out, Console.Error);
    }

    public static string SanitizeForTerminal(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\r':
                case '\n':
                case '\t':
                    sb.Append(' ');
                    break;
                case var c when char.IsControl(c)
                    || (c >= '\u202A' && c <= '\u202E')
                    || (c >= '\u2066' && c <= '\u2069')
                    || c == '\u200E'
                    || c == '\u200F':
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }

        return sb.ToString().Trim();
    }

    public static string Truncate(string value, int maxLength)
    {
        if (maxLength <= 0 || value.Length <= maxLength)
            return value;

        if (maxLength <= 3)
            return value[..maxLength];

        return string.Concat(value.AsSpan(0, maxLength - 3), "...");
    }

    public static string EscapeMarkup(string? value) =>
        Markup.Escape(SanitizeForTerminal(value));

    public static IReadOnlyList<SenderSummaryRow> BuildTopSenderRows(
        IReadOnlyList<SenderGroup> groups,
        int topN = DefaultTopSenders,
        int maxSubjectLength = DefaultMaxSubjectLength)
    {
        if (groups.Count == 0 || topN <= 0)
            return [];

        return groups
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.Sender, StringComparer.Ordinal)
            .Take(topN)
            .Select(g =>
            {
                var sender = SanitizeForTerminal(g.Sender);
                if (sender.Length == 0)
                    sender = "(unknown)";

                var rawSubject = g.SampleSubjects.FirstOrDefault();
                var subject = SanitizeForTerminal(rawSubject);
                if (subject.Length == 0)
                    subject = "(no subject)";
                else
                    subject = Truncate(subject, maxSubjectLength);

                return new SenderSummaryRow(sender, g.Count, g.HasListUnsubscribe, subject);
            })
            .ToList();
    }

    public static string FormatBackfillProgressLine(FolderProgress progress) =>
        $"[{SanitizeForTerminal(progress.Account)}/{SanitizeForTerminal(progress.Folder)}] scanned {progress.ScannedApprox} of {progress.TotalMessages}";

    public static string FormatElapsed(TimeSpan elapsed) =>
        $"done in {elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s";

    private static BoxBorder PanelBorder(IAnsiConsole console) =>
        console.Profile.Capabilities.Unicode ? BoxBorder.Rounded : BoxBorder.Ascii;

    private static TableBorder SummaryTableBorder(IAnsiConsole console) =>
        console.Profile.Capabilities.Unicode ? TableBorder.Rounded : TableBorder.Ascii;

    public void WriteHeader(IReadOnlyList<AccountConfig> accounts, bool backfill)
    {
        var mode = backfill ? "backfill" : "scan";
        var accountNames = string.Join(", ", accounts.Select(a => SanitizeForTerminal(a.Name)));

        if (_plain)
        {
            _plainOut.WriteLine($"otto-zampe ({mode}) | accounts: {accountNames}");
            return;
        }

        var content = new Markup($"[bold]otto-zampe[/] [dim]({mode})[/]\n[dim]accounts:[/] {EscapeMarkup(accountNames)}");
        var panel = new Panel(content)
        {
            Border = PanelBorder(_out),
            UseSafeBorder = true,
            BorderStyle = new Style(Color.SteelBlue),
            Padding = new Padding(1, 0, 1, 0)
        };
        _out.Write(panel);
    }

    public void WriteWarning(string message)
    {
        var clean = SanitizeForTerminal(message);
        if (_plain)
        {
            _plainOut.WriteLine($"Warning: {clean}");
            return;
        }

        _out.MarkupLine($"[yellow]Warning:[/] {Markup.Escape(clean)}");
    }

    public void WriteSuccess(string message)
    {
        var clean = SanitizeForTerminal(message);
        if (_plain)
        {
            _plainOut.WriteLine(clean);
            return;
        }

        _out.MarkupLine($"[green]{Markup.Escape(clean)}[/]");
    }

    public void WriteInfo(string message)
    {
        var clean = SanitizeForTerminal(message);
        if (_plain)
        {
            _plainOut.WriteLine(clean);
            return;
        }

        _out.MarkupLine($"[dim]{Markup.Escape(clean)}[/]");
    }

    public void WriteError(string message, Exception? exception = null)
    {
        WriteErrors([new ScanError("error", message, exception)]);
    }

    public void WriteErrors(IReadOnlyList<ScanError> errors)
    {
        if (errors.Count == 0)
            return;

        if (_plain)
        {
            foreach (var error in errors)
            {
                var scope = SanitizeForTerminal(error.Scope);
                var msg = SanitizeForTerminal(error.Message);
                _plainErr.WriteLine($"[{scope}] {msg}");
                if (_verbose && error.Exception is not null)
                    _plainErr.WriteLine(error.Exception.ToString());
            }
            return;
        }

        var lines = new List<string>(errors.Count);
        foreach (var error in errors)
        {
            var scope = EscapeMarkup(error.Scope);
            var msg = EscapeMarkup(error.Message);
            lines.Add($"[red bold]{scope}:[/] {msg}");
            if (_verbose && error.Exception is not null)
                lines.Add($"[dim]{Markup.Escape(error.Exception.ToString())}[/]");
        }

        var panel = new Panel(new Markup(string.Join("\n", lines)))
        {
            Header = new PanelHeader(" Errors "),
            Border = PanelBorder(_err),
            UseSafeBorder = true,
            BorderStyle = new Style(Color.Red),
            Padding = new Padding(1, 0, 1, 0)
        };
        _err.Write(panel);
    }

    public void WritePasswordPrompt(string accountName)
    {
        var clean = SanitizeForTerminal(accountName);
        if (_plain)
        {
            _plainOut.Write($"Password for '{clean}': ");
            return;
        }

        _out.Markup($"Password for [bold]{Markup.Escape(clean)}[/]: ");
    }

    public void WritePasswordList(IReadOnlyList<(string Account, bool Stored)> entries)
    {
        if (_plain)
        {
            foreach (var (account, stored) in entries)
                _plainOut.WriteLine($"{SanitizeForTerminal(account)}: {(stored ? "yes" : "no")}");
            return;
        }

        var table = new Table
        {
            Border = SummaryTableBorder(_out),
            UseSafeBorder = true,
            BorderStyle = new Style(Color.Grey)
        };
        table.AddColumn(new TableColumn("Account"));
        table.AddColumn(new TableColumn("Stored").Centered());

        foreach (var (account, stored) in entries)
        {
            table.AddRow(
                new Text(SanitizeForTerminal(account)),
                new Markup(stored ? "[green]yes[/]" : "[dim]no[/]"));
        }

        _out.Write(table);
    }

    public void WriteUsage()
    {
        if (_plain)
        {
            _plainOut.WriteLine("otto-zampe - read-only IMAP inbox scanner");
            _plainOut.WriteLine("Usage:");
            _plainOut.WriteLine("  dotnet run -- [--config accounts.json] [--limit 2000] [--backfill] [--backfill-size 5000] [--plain] [--verbose]");
            _plainOut.WriteLine("  dotnet run -- --set-password <account> [--config accounts.json] [--plain]");
            _plainOut.WriteLine("  dotnet run -- --delete-password <account> [--plain]");
            _plainOut.WriteLine("  dotnet run -- --list-passwords [--config accounts.json] [--plain]");
            return;
        }

        var panel = new Panel(new Markup(
            "[bold]otto-zampe[/] [dim]- read-only IMAP inbox scanner[/]\n\n" +
            "[bold]Usage:[/]\n" +
            "  dotnet run -- [[--config accounts.json]] [[--limit 2000]] [[--backfill]] [[--backfill-size 5000]] [[--plain]] [[--verbose]]\n" +
            "  dotnet run -- --set-password <account> [[--config accounts.json]] [[--plain]]\n" +
            "  dotnet run -- --delete-password <account> [[--plain]]\n" +
            "  dotnet run -- --list-passwords [[--config accounts.json]] [[--plain]]"))
        {
            Border = PanelBorder(_out),
            UseSafeBorder = true,
            BorderStyle = new Style(Color.SteelBlue),
            Padding = new Padding(1, 0, 1, 0)
        };
        _out.Write(panel);
    }

    public async Task RunWithProgressAsync(
        IReadOnlyList<AccountConfig> accounts,
        Func<IScanReporter, Task> workAsync)
    {
        if (_plain)
        {
            var plainReporter = new PlainScanReporter(_plainOut);
            await workAsync(plainReporter);
            return;
        }

        await _out.Progress()
            .AutoClear(false)
            .HideCompleted(false)
            .Columns(
                new TaskDescriptionColumn { Alignment = Justify.Left },
                new ProgressBarColumn(),
                new PercentageColumn(),
                new CountProgressColumn(),
                new ElapsedTimeColumn())
            .StartAsync(async ctx =>
            {
                var tasks = new Dictionary<(string Account, string Folder), ProgressTask>(FolderKeyComparer.Instance);
                var accountFolders = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

                foreach (var account in accounts)
                {
                    var folders = account.Folders ?? ["INBOX"];
                    accountFolders[account.Name] = folders.ToList();
                    foreach (var folder in folders)
                    {
                        var label = $"{EscapeMarkup(account.Name)}/{EscapeMarkup(folder)}";
                        var task = ctx.AddTask(label, autoStart: false, maxValue: 1);
                        task.IsIndeterminate = true;
                        task.Tag = new TaskCountState();
                        tasks[(account.Name, folder)] = task;
                    }
                }

                var reporter = new SpectreScanReporter(tasks, accountFolders);
                await workAsync(reporter);
            });
    }

    public void WriteSummary(
        IReadOnlyList<SenderGroup> groups,
        int totalMessages,
        bool backfill,
        IReadOnlyList<FolderProgress> folderProgress,
        int topN = DefaultTopSenders)
    {
        var rows = BuildTopSenderRows(groups, topN);
        var label = backfill ? "backfilled" : "new";

        if (_plain)
        {
            if (rows.Count == 0)
            {
                _plainOut.WriteLine("No messages scanned in this run.");
            }
            else
            {
                _plainOut.WriteLine($"Top {rows.Count} sender(s):");
                foreach (var row in rows)
                {
                    var unsub = row.HasListUnsubscribe ? "yes" : "no";
                    _plainOut.WriteLine($"  {row.Count,6} | unsub:{unsub,-3} | {row.Sender} | {row.SampleSubject}");
                }
            }

            _plainOut.WriteLine($"Totals: {totalMessages} {label} message(s) across {groups.Count} sender(s).");
            foreach (var progress in folderProgress)
                _plainOut.WriteLine(FormatBackfillProgressLine(progress));
            return;
        }

        if (rows.Count == 0)
        {
            _out.MarkupLine("[dim]No messages scanned in this run.[/]");
        }
        else
        {
            var table = new Table
            {
                Border = SummaryTableBorder(_out),
                UseSafeBorder = true,
                BorderStyle = new Style(Color.Grey)
            };
            table.AddColumn(new TableColumn("Sender"));
            table.AddColumn(new TableColumn("Count").RightAligned());
            table.AddColumn(new TableColumn("Unsub").Centered());
            table.AddColumn(new TableColumn("Sample Subject"));

            foreach (var row in rows)
            {
                table.AddRow(
                    new Text(row.Sender),
                    new Text(row.Count.ToString(CultureInfo.InvariantCulture)),
                    new Markup(row.HasListUnsubscribe ? "[green]yes[/]" : "[dim]no[/]"),
                    new Text(row.SampleSubject));
            }

            _out.Write(table);
        }

        var topNote = groups.Count > rows.Count ? $" [dim](top {rows.Count} shown)[/]" : "";
        _out.MarkupLine($"[bold]{totalMessages}[/] {label} message(s) across [bold]{groups.Count}[/] sender(s){topNote}");

        foreach (var progress in folderProgress)
        {
            _out.MarkupLine(
                $"[dim][[{EscapeMarkup(progress.Account)}/{EscapeMarkup(progress.Folder)}]][/] scanned [bold]{progress.ScannedApprox}[/] of {progress.TotalMessages}");
        }
    }

    public void WriteFooter(string reportPath, TimeSpan elapsed)
    {
        var cleanPath = SanitizeForTerminal(reportPath);
        var elapsedLine = FormatElapsed(elapsed);

        if (_plain)
        {
            _plainOut.WriteLine($"Report: {cleanPath}");
            _plainOut.WriteLine(elapsedLine);
            return;
        }

        _out.MarkupLine($"[dim]Report:[/] [dim underline]{Markup.Escape(cleanPath)}[/]");
        _out.MarkupLine($"[dim]{elapsedLine}[/]");
    }

    private sealed class TaskCountState
    {
        public int Done { get; set; }
        public int Total { get; set; }
        public bool HasCount { get; set; }
        public bool Failed { get; set; }
    }

    private sealed class FolderKeyComparer : IEqualityComparer<(string Account, string Folder)>
    {
        public static readonly FolderKeyComparer Instance = new();

        public bool Equals((string Account, string Folder) x, (string Account, string Folder) y) =>
            string.Equals(x.Account, y.Account, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Folder, y.Folder, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Account, string Folder) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Account),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Folder));
    }

    private sealed class CountProgressColumn : ProgressColumn
    {
        protected override bool NoWrap => true;

        public override IRenderable Render(RenderOptions options, ProgressTask task, TimeSpan deltaTime)
        {
            if (task.Tag is TaskCountState state)
            {
                if (state.Failed)
                    return new Text("-", new Style(Color.Red));
                if (state.HasCount)
                    return new Text($"{state.Done}/{state.Total}", new Style(Color.Grey));
            }

            if (task.IsIndeterminate)
                return new Text("-", new Style(Color.Grey));

            return new Text($"{(int)task.Value}/{(int)task.MaxValue}", new Style(Color.Grey));
        }
    }

    private sealed class SpectreScanReporter(
        Dictionary<(string Account, string Folder), ProgressTask> tasks,
        Dictionary<string, List<string>> accountFolders) : IScanReporter
    {
        public void ReportStatus(string account, string? folder, string message)
        {
            var targetFolder = folder;
            if (targetFolder is null && accountFolders.TryGetValue(account, out var folders))
                targetFolder = folders.FirstOrDefault(f => tasks.TryGetValue((account, f), out var t) && !t.IsFinished);

            if (targetFolder is null || !tasks.TryGetValue((account, targetFolder), out var task))
                return;

            if (!task.IsStarted)
                task.StartTask();

            task.Description = $"{EscapeMarkup(account)}/{EscapeMarkup(targetFolder)} [dim]({EscapeMarkup(message)})[/]";
        }

        public void ReportProgress(string account, string folder, int done, int total)
        {
            if (!tasks.TryGetValue((account, folder), out var task))
                return;

            if (!task.IsStarted)
                task.StartTask();

            task.Description = $"{EscapeMarkup(account)}/{EscapeMarkup(folder)}";

            if (task.Tag is TaskCountState state)
            {
                state.Done = done;
                state.Total = total;
                state.HasCount = true;
            }

            if (total > 0)
            {
                task.IsIndeterminate = false;
                task.MaxValue = total;
                task.Value = Math.Min(done, total);
            }
        }

        public void ReportFolderFinished(string account, string folder, string? note = null)
        {
            if (!tasks.TryGetValue((account, folder), out var task))
                return;

            if (!task.IsStarted)
                task.StartTask();

            if (task.Tag is TaskCountState state)
            {
                if (state.HasCount && state.Total > 0)
                {
                    task.IsIndeterminate = false;
                    task.MaxValue = state.Total;
                    task.Value = state.Total;
                }
                else
                {
                    state.Done = 0;
                    state.Total = 0;
                    state.HasCount = true;
                    task.IsIndeterminate = false;
                    task.MaxValue = 1;
                    task.Value = 1;
                }
            }
            else
            {
                task.IsIndeterminate = false;
                task.Value = task.MaxValue;
            }

            task.Description = string.IsNullOrWhiteSpace(note)
                ? $"{EscapeMarkup(account)}/{EscapeMarkup(folder)}"
                : $"{EscapeMarkup(account)}/{EscapeMarkup(folder)} [dim]({EscapeMarkup(note)})[/]";

            task.StopTask();
        }

        public void ReportFolderFailed(string account, string folder, Exception exception)
        {
            if (!tasks.TryGetValue((account, folder), out var task))
                return;

            if (task.Tag is TaskCountState state)
                state.Failed = true;

            task.IsIndeterminate = false;
            task.Description = $"{EscapeMarkup(account)}/{EscapeMarkup(folder)} [red](failed)[/]";
            task.StopTask();
        }
    }
}

public sealed class PlainScanReporter(TextWriter output) : IScanReporter
{
    public void ReportStatus(string account, string? folder, string message)
    {
        var scope = folder is null
            ? ConsoleUi.SanitizeForTerminal(account)
            : $"{ConsoleUi.SanitizeForTerminal(account)}/{ConsoleUi.SanitizeForTerminal(folder)}";
        output.WriteLine($"[{scope}] {ConsoleUi.SanitizeForTerminal(message)}");
    }

    public void ReportProgress(string account, string folder, int done, int total)
    {
        if (done == 0)
            return;
        output.WriteLine($"[{ConsoleUi.SanitizeForTerminal(account)}/{ConsoleUi.SanitizeForTerminal(folder)}] Progress: {done}/{total}");
    }

    public void ReportFolderFinished(string account, string folder, string? note = null)
    {
        if (string.IsNullOrWhiteSpace(note))
            return;
        output.WriteLine($"[{ConsoleUi.SanitizeForTerminal(account)}/{ConsoleUi.SanitizeForTerminal(folder)}] {ConsoleUi.SanitizeForTerminal(note)}");
    }

    public void ReportFolderFailed(string account, string folder, Exception exception)
    {
        output.WriteLine($"[{ConsoleUi.SanitizeForTerminal(account)}/{ConsoleUi.SanitizeForTerminal(folder)}] failed");
    }
}

public sealed class ForwardingScanReporter(IScanReporter inner, Action<string, string, Exception> onFolderFailed) : IScanReporter
{
    public void ReportStatus(string account, string? folder, string message) =>
        inner.ReportStatus(account, folder, message);

    public void ReportProgress(string account, string folder, int done, int total) =>
        inner.ReportProgress(account, folder, done, total);

    public void ReportFolderFinished(string account, string folder, string? note = null) =>
        inner.ReportFolderFinished(account, folder, note);

    public void ReportFolderFailed(string account, string folder, Exception exception)
    {
        inner.ReportFolderFailed(account, folder, exception);
        onFolderFailed(account, folder, exception);
    }
}
