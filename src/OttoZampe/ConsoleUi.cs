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

public enum ProgressStatusKind
{
    Waiting,
    Working,
    Done,
    Skipped,
    Failed
}

public sealed record ProgressLayout(
    int LabelWidth,
    int BarWidth,
    int PercentageWidth,
    int CounterWidth,
    int ElapsedWidth,
    int StatusWidth);

public sealed partial class ConsoleUi
{
    public const int DefaultTopSenders = 15;
    public const int DefaultMaxSubjectLength = 60;
    public const int DefaultProgressBarWidth = 24;
    public const int MinProgressBarWidth = 8;
    public const int MinProgressLabelWidth = 8;
    public const int ProgressPercentageWidth = 4;
    public const int ProgressCounterWidth = 13;
    public const int ProgressElapsedWidth = 8;
    public const int ProgressStatusWidth = 15;
    private const int ProgressColumnGaps = 6;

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

    internal static IAnsiConsole PlainConsole(TextWriter writer) => AnsiConsole.Create(new AnsiConsoleSettings
    {
        Ansi = AnsiSupport.No,
        ColorSystem = ColorSystemSupport.NoColors,
        Interactive = InteractionSupport.No,
        Out = new AnsiConsoleOutput(writer)
    });

    public static ConsoleUi CreateDefault(bool plainFlag, bool verbose)
    {
        var noColor = Environment.GetEnvironmentVariable("NO_COLOR");
        var term = Environment.GetEnvironmentVariable("TERM");
        var redirected = Console.IsOutputRedirected;

        var prePlain = ShouldUsePlainOutput(plainFlag, redirected, noColor, term);
        var outConsole = prePlain
            ? PlainConsole(Console.Out)
            : AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(Console.Out) });
        var plain = prePlain || !outConsole.Profile.Capabilities.Interactive || !outConsole.Profile.Capabilities.Ansi;

        var errConsole = plain
            ? PlainConsole(Console.Error)
            : AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(Console.Error) });
        return new ConsoleUi(outConsole, errConsole, plain, verbose, Console.Out, Console.Error);
    }

    public static string EscapeMarkup(string? value) =>
        Markup.Escape(TerminalText.SanitizeForTerminal(value));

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
                var sender = TerminalText.FormatSenderForDisplay(g.Sender);
                if (sender.Length == 0)
                    sender = "(unknown)";

                var rawSubject = g.SampleSubjects.FirstOrDefault();
                var subject = TerminalText.SanitizeForTerminal(rawSubject);
                if (subject.Length == 0)
                    subject = "(no subject)";
                else
                    subject = TerminalText.Truncate(subject, maxSubjectLength);

                return new SenderSummaryRow(sender, g.Count, g.HasListUnsubscribe, subject);
            })
            .ToList();
    }

    public static string FormatFolderProgressLine(FolderProgress progress) =>
        $"[{TerminalText.SanitizeForTerminal(progress.Account)}/{TerminalText.SanitizeForTerminal(progress.Folder)}] scanned {progress.ScannedApprox} of {progress.TotalMessages}";

    public static string FormatElapsed(TimeSpan elapsed) =>
        $"done in {elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s";

    private static BoxBorder PanelBorder(IAnsiConsole console) =>
        console.Profile.Capabilities.Unicode ? BoxBorder.Rounded : BoxBorder.Ascii;

    private static TableBorder SummaryTableBorder(IAnsiConsole console) =>
        console.Profile.Capabilities.Unicode ? TableBorder.Rounded : TableBorder.Ascii;

    private Table NewTable(string? titleMarkup = null)
    {
        var table = new Table
        {
            Border = SummaryTableBorder(_out),
            UseSafeBorder = true,
            BorderStyle = new Style(Color.Grey)
        };
        if (titleMarkup is not null)
            table.Title = new TableTitle(titleMarkup);
        return table;
    }

    public void WriteHeader(IReadOnlyList<AccountConfig> accounts, bool backfill)
    {
        var mode = backfill ? "backfill" : "scan";
        var accountNames = string.Join(", ", accounts.Select(a => TerminalText.SanitizeForTerminal(a.Name)));

        if (_plain)
        {
            _plainOut.WriteLine($"otto-zampe ({mode}) | accounts: {accountNames}");
            return;
        }

        WriteHeaderPanel($"[bold]otto-zampe[/] [dim]({mode})[/]\n[dim]accounts:[/] {EscapeMarkup(accountNames)}");
    }

    private void WriteHeaderPanel(string markup)
    {
        var panel = new Panel(new Markup(markup))
        {
            Border = PanelBorder(_out),
            UseSafeBorder = true,
            BorderStyle = new Style(Color.SteelBlue),
            Padding = new Padding(1, 0, 1, 0)
        };
        _out.Write(panel);
    }

    // Header for --apply/--undo (rich mode only; plain mode keeps its key/value block in the preview).
    public void WriteCleanupHeader(CleanupHeader header)
    {
        if (_plain)
            return;

        var title = header.DryRun ? $"{header.Command}, dry run" : header.Command;
        var lines = new List<string>
        {
            $"[bold]otto-zampe[/] [dim]({EscapeMarkup(title)})[/]",
            $"[dim]account:[/]  {EscapeMarkup(header.Account)}",
            $"[dim]folder:[/]   {EscapeMarkup(header.Folder)}",
            $"[dim]{Markup.Escape((header.IdName.ToLowerInvariant() + ":").PadRight(9))}[/] {EscapeMarkup(header.Id)}"
        };
        if (header.PlanAge is TimeSpan age)
            lines.Add($"[dim]plan age:[/] {EscapeMarkup(FormatPlanAge(age, header.PlanCreatedAt))}");
        lines.Add($"[dim]label:[/]    [cyan]{EscapeMarkup(header.Label)}[/]");
        if (header.DryRun)
            lines.Add("[yellow]Dry run: no label created, no store commands issued.[/]");
        WriteHeaderPanel(string.Join("\n", lines));
    }

    private void WriteSummaryPanel(string title, Color border, IEnumerable<(string Name, string ValueMarkup)> rows)
    {
        var grid = new Grid();
        grid.AddColumn();
        grid.AddColumn();
        foreach (var (name, value) in rows)
            grid.AddRow(new Markup(name), new Markup(value));

        _out.Write(new Panel(grid)
        {
            Header = new PanelHeader($" {title} "),
            Border = PanelBorder(_out),
            UseSafeBorder = true,
            BorderStyle = new Style(border),
            Padding = new Padding(1, 0, 1, 0)
        });
    }

    private static IEnumerable<(string Name, string ValueMarkup)> SkippedRows(IReadOnlyDictionary<string, int> skippedByReason)
    {
        var total = skippedByReason.Values.Sum();
        yield return ("Skipped", total == 0 ? "[dim]none[/]" : $"[yellow]{total}[/]");
        foreach (var (reason, count) in skippedByReason)
            yield return ($"  [dim]{EscapeMarkup(reason)}[/]", $"[yellow]{count}[/]");
    }

    public void WriteWarning(string message)
    {
        var clean = TerminalText.SanitizeForTerminal(message);
        if (_plain)
        {
            _plainErr.WriteLine($"Warning: {clean}");
            return;
        }

        _err.MarkupLine($"[yellow]Warning:[/] {Markup.Escape(clean)}");
    }

    public void WriteSuccess(string message)
    {
        var clean = TerminalText.SanitizeForTerminal(message);
        if (_plain)
        {
            _plainOut.WriteLine(clean);
            return;
        }

        _out.MarkupLine($"[green]{Markup.Escape(clean)}[/]");
    }

    public void WriteInfo(string message)
    {
        var clean = TerminalText.SanitizeForTerminal(message);
        if (_plain)
        {
            _plainOut.WriteLine(clean);
            return;
        }

        _out.MarkupLine($"[dim]{Markup.Escape(clean)}[/]");
    }

    // A copyable command must stay on one line: Spectre would word-wrap it at the terminal width.
    public void WriteCommandHint(string label, string command)
    {
        var clean = TerminalText.SanitizeForTerminal(command);
        if (_plain)
        {
            _plainOut.WriteLine($"{TerminalText.SanitizeForTerminal(label)} {clean}");
            return;
        }

        _out.Markup($"[dim]{EscapeMarkup(label)}[/] ");
        _out.Profile.Out.Writer.WriteLine(clean);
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
                var scope = TerminalText.SanitizeForTerminal(error.Scope);
                var msg = TerminalText.SanitizeForTerminal(error.Message);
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
        var clean = TerminalText.SanitizeForTerminal(accountName);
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
                _plainOut.WriteLine($"{TerminalText.SanitizeForTerminal(account)}: {(stored ? "yes" : "no")}");
            return;
        }

        var table = NewTable();
        table.AddColumn(new TableColumn("Account"));
        table.AddColumn(new TableColumn("Stored").Centered());

        foreach (var (account, stored) in entries)
        {
            table.AddRow(
                new Text(TerminalText.SanitizeForTerminal(account)),
                new Markup(stored ? "[green]yes[/]" : "[dim]no[/]"));
        }

        _out.Write(table);
    }

    public void WriteAccountFolders(IReadOnlyList<AccountFoldersResult> accounts)
    {
        if (_plain)
        {
            foreach (var account in accounts)
            {
                _plainOut.WriteLine($"Account: {TerminalText.SanitizeForTerminal(account.Account)}");
                if (account.Folders.Count == 0)
                {
                    _plainOut.WriteLine("  (no folders)");
                    continue;
                }

                foreach (var folder in account.Folders)
                {
                    var role = ImapScanner.FormatSpecialUseRole(folder.Attributes);
                    _plainOut.WriteLine($"  {TerminalText.SanitizeForTerminal(folder.FullName)} | {role} | {folder.MessageCount}");
                }
            }
            return;
        }

        foreach (var account in accounts)
        {
            var table = NewTable($"[bold]{EscapeMarkup(account.Account)}[/]");
            table.AddColumn(new TableColumn("Folder"));
            table.AddColumn(new TableColumn("Special-Use"));
            table.AddColumn(new TableColumn("Messages").RightAligned());

            if (account.Folders.Count == 0)
            {
                table.AddRow(new Markup("[dim](no folders)[/]"), new Markup("[dim]none[/]"), new Text("0"));
            }
            else
            {
                foreach (var folder in account.Folders)
                {
                    var role = ImapScanner.FormatSpecialUseRole(folder.Attributes);
                    var roleMarkup = role == "none"
                        ? "[dim]none[/]"
                        : $"[cyan]{Markup.Escape(role)}[/]";
                    table.AddRow(
                        new Markup(EscapeMarkup(folder.FullName)),
                        new Markup(roleMarkup),
                        new Text(folder.MessageCount.ToString(CultureInfo.InvariantCulture)));
                }
            }

            _out.Write(table);
        }
    }

    private static readonly (string Command, string? Options)[] UsageLines =
    [
        ("[--scan]", $"[--config accounts.json] [--account <name>] [--limit {CliOptions.DefaultScanLimit}] [--backfill] [--backfill-size {CliOptions.DefaultBackfillSize}] [--parallel N] [--include-conversations] [--plain] [--verbose]"),
        ("--list-folders", "[--config accounts.json] [--account <name>] [--parallel N] [--plain] [--verbose]"),
        ("--summary", $"[--config accounts.json] [--account <name>] [--top {CliOptions.DefaultEvidenceTop}] [--min-count {CliOptions.DefaultSummaryMinCount}] [--unsub-only] [--sort count|recent] [--unverdicted] [--verdict keep|junk|unsure|mixed|none|agent|human] [--format table|md|json|compact] [--include-conversations] [--plain]"),
        ("--evidence", $"[--config accounts.json] [--account <name>] [--top {CliOptions.DefaultEvidenceTop}] [--offset 0] [--min-count {CliOptions.DefaultEvidenceMinCount}] [--unverdicted] [--verdict keep|junk|unsure|mixed|none] [--format compact|json|table] [--plain]"),
        ("--schema", null),
        ("--query \"SELECT ...\"", $"[--config accounts.json] [--rows {CliOptions.DefaultQueryRows}] [--format compact|json|table] [--plain]"),
        ("--set-verdict <sender_address> <keep|junk|unsure|mixed>", "[--note \"text\"] [--force] [--config accounts.json] [--plain]"),
        ("--import-verdicts <file.csv>", "[--dry-run] [--approve] [--overwrite-human] [--force] [--config accounts.json] [--plain]"),
        ("--plan", "[--account <name>] [--min-age-days 30] [--top N] [--allow-incomplete-backfill] [--format table|compact|json] [--config accounts.json] [--plain]"),
        ("--apply <plan_id> --account <name>", "[--sender <address>] [--limit N] [--dry-run] [--thorough-threads] [--config accounts.json] [--plain]"),
        ("--undo <run_id>", "[--account <name>] [--config accounts.json] [--plain]"),
        ("--agent <command>", "(or OTTOZAMPE_AGENT=1; allows --schema, --query, --summary, --evidence, --help)"),
        ("--set-password <account>", "[--config accounts.json] [--plain]"),
        ("--delete-password <account>", "[--plain]"),
        ("--list-passwords", "[--config accounts.json] [--plain]"),
        ("--rebind-credentials", "[--config accounts.json] [--plain]"),
        ("--help | -h | -? | /?", null)
    ];

    private static readonly string[] UsageNotes =
    [
        "--sender applies only to --apply; --approve and --overwrite-human apply only to --import-verdicts; --dry-run is only supported by --import-verdicts and --apply (other commands exit 1).",
        "Every value flag also accepts --flag=value; repeating --account, --sender, --config, --apply, or --undo fails.",
        "--backfill-size N implies --backfill; --backfill cannot be combined with other commands.",
        $"--limit caps newest messages per folder on a first scan (default {CliOptions.DefaultScanLimit}), or caps messages to label in --apply.",
        "--apply --dry-run still requires an interactive terminal and stored password because it fetches live IMAP metadata.",
        "--thorough-threads (apply only) checks every candidate thread with its own IMAP search instead of one search for mail newer than the plan; much slower."
    ];

    public void WriteUsage()
    {
        var cmd = CliDispatcher.SelfCommand();
        if (_plain)
        {
            _plainOut.WriteLine("otto-zampe - read-only IMAP inbox scanner");
            _plainOut.WriteLine("Usage:");
            foreach (var (command, options) in UsageLines)
            {
                var cmdPart = command.Length > 0 ? " " + command : "";
                var optPart = !string.IsNullOrEmpty(options) ? " " + options : "";
                _plainOut.WriteLine($"  {cmd}{cmdPart}{optPart}");
            }
            _plainOut.WriteLine("Notes:");
            foreach (var note in UsageNotes)
                _plainOut.WriteLine($"  {note}");
            return;
        }

        var escapedCmd = EscapeMarkup(cmd);
        _out.MarkupLine("[bold]otto-zampe[/] [dim]- read-only IMAP inbox scanner[/]");
        _out.WriteLine();
        _out.MarkupLine("[bold]Usage:[/]");
        foreach (var (command, options) in UsageLines)
        {
            _out.MarkupLine($"  {escapedCmd}{(command.Length > 0 ? " " + Markup.Escape(command) : "")}");
            if (!string.IsNullOrEmpty(options))
                _out.MarkupLine($"      [dim]{Markup.Escape(options)}[/]");
        }
        _out.WriteLine();
        _out.MarkupLine("[bold]Notes:[/]");
        foreach (var note in UsageNotes)
            _out.MarkupLine($"  [dim]{Markup.Escape(note)}[/]");
    }
}
