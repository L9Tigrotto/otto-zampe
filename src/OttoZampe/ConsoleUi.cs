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

public sealed class ConsoleUi
{
    public const int DefaultTopSenders = 15;
    public const int DefaultMaxSubjectLength = 60;
    public const int MaxCombiningMarksPerBase = 2;
    public const string NonAsciiMarker = "[non-ascii]";
    public const int DefaultProgressBarWidth = 24;
    private static readonly IdnMapping SenderIdnMapping = new();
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

    private const int MaxEmojiSelectorsPerString = 8;

    private static bool IsDroppedInvisibleCodePoint(int v) =>
        v is (>= 0xFE00 and <= 0xFE0F)
            or (>= 0xE0100 and <= 0xE01EF)
            or 0x034F
            or 0x115F
            or 0x1160
            or 0x3164
            or 0xFFA0
            or 0x2800
            or (>= 0x180B and <= 0x180F)
            or (>= 0x17B4 and <= 0x17B5);

    public static string SanitizeForTerminal(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";

        var sb = new StringBuilder(value.Length);
        Span<char> buf = stackalloc char[2];
        int combiningRun = 0;
        bool hasBase = false;
        bool emojiBase = false;
        bool selectorUsed = false;
        int selectorTotal = 0;
        foreach (var r in value.EnumerateRunes())
        {
            if (r.Value is '\r' or '\n' or '\t')
            {
                sb.Append(' ');
                combiningRun = 0;
                hasBase = false;
                emojiBase = false;
                selectorUsed = false;
                continue;
            }

            // Keep the normal emoji presentation selector (U+FE0F) so emoji look right, but only
            // one directly after an emoji-like base and at most a few per string: long runs or
            // selectors after letters are the "hidden bytes in emoji" trick.
            if (r.Value == 0xFE0F)
            {
                if (emojiBase && !selectorUsed && selectorTotal < MaxEmojiSelectorsPerString)
                {
                    selectorUsed = true;
                    selectorTotal++;
                    sb.Append('️');
                }
                continue;
            }

            if (IsDroppedInvisibleCodePoint(r.Value))
                continue;

            var c = Rune.GetUnicodeCategory(r);
            if (c is UnicodeCategory.Control
                or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator
                or UnicodeCategory.OtherNotAssigned
                or UnicodeCategory.PrivateUse)
            {
                continue;
            }

            if (c is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
            {
                if (!hasBase || combiningRun >= MaxCombiningMarksPerBase)
                    continue;
                combiningRun++;
            }
            else
            {
                combiningRun = 0;
                hasBase = c is not UnicodeCategory.SpaceSeparator;
                emojiBase = c is UnicodeCategory.OtherSymbol
                    || r.Value is '#' or '*'
                    || (r.Value is >= '0' and <= '9');
                selectorUsed = false;
            }

            var written = r.EncodeToUtf16(buf);
            sb.Append(buf[..written]);
        }

        return sb.ToString().Trim();
    }

    public static string FormatSenderForDisplay(string? sender, int maxLength = 0)
    {
        var clean = SanitizeForTerminal(sender);
        if (clean.Length == 0)
            return "";

        var suffix = "";
        var formatted = clean;
        int at = clean.LastIndexOf('@');
        if (at > 0 && at < clean.Length - 1)
        {
            var local = clean[..at];
            var domain = clean[(at + 1)..];
            bool nonAsciiLocal = !Ascii.IsValid(local);
            bool nonAsciiDomain = !Ascii.IsValid(domain);
            bool domainFallback = false;

            if (nonAsciiDomain)
            {
                try
                {
                    domain = SenderIdnMapping.GetAscii(domain);
                }
                catch (ArgumentException)
                {
                    domainFallback = true;
                }
            }

            formatted = $"{local}@{domain}";
            if (nonAsciiLocal || domainFallback)
                suffix = $" {NonAsciiMarker}";
        }
        else if (!Ascii.IsValid(clean))
        {
            suffix = $" {NonAsciiMarker}";
        }

        if (maxLength <= 0 || formatted.Length + suffix.Length <= maxLength)
            return formatted + suffix;

        if (suffix.Length > 0 && maxLength > suffix.Length + 3)
            return Truncate(formatted, maxLength - suffix.Length) + suffix;

        return Truncate(formatted + suffix, maxLength);
    }

    public static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || maxLength <= 0 || value.Length <= maxLength)
            return value ?? "";

        int budget = maxLength <= 3 ? maxLength : maxLength - 3;
        var enumerator = StringInfo.GetTextElementEnumerator(value);
        int end = 0;
        while (enumerator.MoveNext())
        {
            var element = enumerator.GetTextElement();
            if (end + element.Length > budget)
                break;
            end += element.Length;
        }

        return maxLength <= 3
            ? value[..end]
            : string.Concat(value.AsSpan(0, end), "...");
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
                var sender = FormatSenderForDisplay(g.Sender);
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
        var clean = SanitizeForTerminal(message);
        if (_plain)
        {
            _plainErr.WriteLine($"Warning: {clean}");
            return;
        }

        _err.MarkupLine($"[yellow]Warning:[/] {Markup.Escape(clean)}");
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

    // A copyable command must stay on one line: Spectre would word-wrap it at the terminal width.
    public void WriteCommandHint(string label, string command)
    {
        var clean = SanitizeForTerminal(command);
        if (_plain)
        {
            _plainOut.WriteLine($"{SanitizeForTerminal(label)} {clean}");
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

    public void WriteAccountFolders(IReadOnlyList<AccountFoldersResult> accounts)
    {
        if (_plain)
        {
            foreach (var account in accounts)
            {
                _plainOut.WriteLine($"Account: {SanitizeForTerminal(account.Account)}");
                if (account.Folders.Count == 0)
                {
                    _plainOut.WriteLine("  (no folders)");
                    continue;
                }

                foreach (var folder in account.Folders)
                {
                    var role = ImapScanner.FormatSpecialUseRole(folder.Attributes);
                    _plainOut.WriteLine($"  {SanitizeForTerminal(folder.FullName)} | {role} | {folder.MessageCount}");
                }
            }
            return;
        }

        foreach (var account in accounts)
        {
            var table = new Table
            {
                Title = new TableTitle($"[bold]{EscapeMarkup(account.Account)}[/]"),
                Border = SummaryTableBorder(_out),
                UseSafeBorder = true,
                BorderStyle = new Style(Color.Grey)
            };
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

    public void WriteUsage()
    {
        if (_plain)
        {
            _plainOut.WriteLine("otto-zampe - read-only IMAP inbox scanner");
            _plainOut.WriteLine("Usage:");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- [--config accounts.json] [--account <name>] [--limit 2000] [--backfill] [--backfill-size 5000] [--parallel N] [--include-conversations] [--plain] [--verbose]");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --list-folders [--config accounts.json] [--account <name>] [--parallel N] [--plain] [--verbose]");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --summary [--config accounts.json] [--account <name>] [--top 30] [--min-count 1] [--unsub-only] [--sort count|recent] [--verdict keep|junk|unsure|mixed|none|agent|human] [--format table|md|json|compact] [--include-conversations] [--plain]");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --evidence [--config accounts.json] [--account <name>] [--top 30] [--offset 0] [--min-count 3] [--unverdicted] [--verdict keep|junk|unsure|mixed|none] [--format compact|json|table] [--plain]");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --schema");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --query \"SELECT ...\" [--config accounts.json] [--rows 200] [--format compact|json|table] [--plain]");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --set-verdict <sender_address> <keep|junk|unsure|mixed> [--note \"text\"] [--force] [--config accounts.json] [--plain]");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --import-verdicts <file.csv> [--dry-run] [--approve] [--overwrite-human] [--force] [--config accounts.json] [--plain]");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --plan [--account <name>] [--min-age-days 30] [--top N] [--allow-incomplete-backfill] [--format table|compact|json] [--config accounts.json] [--plain]");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --apply <plan_id> --account <name> [--sender <address>] [--limit N] [--dry-run] [--thorough-threads] [--config accounts.json] [--plain]");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --undo <run_id> [--account <name>] [--config accounts.json] [--plain]");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --agent <command> (or OTTOZAMPE_AGENT=1; allows --schema, --query, --summary, --evidence, --help)");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --set-password <account> [--config accounts.json] [--plain]");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --delete-password <account> [--plain]");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --list-passwords [--config accounts.json] [--plain]");
            _plainOut.WriteLine("  dotnet run --project src/OttoZampe -- --rebind-credentials [--config accounts.json] [--plain]");
            _plainOut.WriteLine("Notes:");
            _plainOut.WriteLine("  --sender applies only to --apply; --approve and --overwrite-human apply only to --import-verdicts; --dry-run applies only to --import-verdicts and --apply.");
            _plainOut.WriteLine("  --limit caps newest messages per folder on a first scan (default 2000), or caps messages to label in --apply.");
            _plainOut.WriteLine("  --apply --dry-run still requires an interactive terminal and stored password because it fetches live IMAP metadata.");
            _plainOut.WriteLine("  --thorough-threads (apply only) checks every candidate thread with its own IMAP search instead of one search for mail newer than the plan; much slower.");
            return;
        }

        var panel = new Panel(new Markup(
            "[bold]otto-zampe[/] [dim]- read-only IMAP inbox scanner[/]\n\n" +
            "[bold]Usage:[/]\n" +
            "  dotnet run --project src/OttoZampe -- [[--config accounts.json]] [[--account <name>]] [[--limit 2000]] [[--backfill]] [[--backfill-size 5000]] [[--parallel N]] [[--include-conversations]] [[--plain]] [[--verbose]]\n" +
            "  dotnet run --project src/OttoZampe -- --list-folders [[--config accounts.json]] [[--account <name>]] [[--parallel N]] [[--plain]] [[--verbose]]\n" +
            "  dotnet run --project src/OttoZampe -- --summary [[--config accounts.json]] [[--account <name>]] [[--top 30]] [[--min-count 1]] [[--unsub-only]] [[--sort count|recent]] [[--verdict keep|junk|unsure|mixed|none|agent|human]] [[--format table|md|json|compact]] [[--include-conversations]] [[--plain]]\n" +
            "  dotnet run --project src/OttoZampe -- --evidence [[--config accounts.json]] [[--account <name>]] [[--top 30]] [[--offset 0]] [[--min-count 3]] [[--unverdicted]] [[--verdict keep|junk|unsure|mixed|none]] [[--format compact|json|table]] [[--plain]]\n" +
            "  dotnet run --project src/OttoZampe -- --schema\n" +
            "  dotnet run --project src/OttoZampe -- --query \"SELECT ...\" [[--config accounts.json]] [[--rows 200]] [[--format compact|json|table]] [[--plain]]\n" +
            "  dotnet run --project src/OttoZampe -- --set-verdict <sender_address> <keep|junk|unsure|mixed> [[--note \"text\"]] [[--force]] [[--config accounts.json]] [[--plain]]\n" +
            "  dotnet run --project src/OttoZampe -- --import-verdicts <file.csv> [[--dry-run]] [[--approve]] [[--overwrite-human]] [[--force]] [[--config accounts.json]] [[--plain]]\n" +
            "  dotnet run --project src/OttoZampe -- --plan [[--account <name>]] [[--min-age-days 30]] [[--top N]] [[--allow-incomplete-backfill]] [[--format table|compact|json]] [[--config accounts.json]] [[--plain]]\n" +
            "  dotnet run --project src/OttoZampe -- --apply <plan_id> --account <name> [[--sender <address>]] [[--limit N]] [[--dry-run]] [[--thorough-threads]] [[--config accounts.json]] [[--plain]]\n" +
            "  dotnet run --project src/OttoZampe -- --undo <run_id> [[--account <name>]] [[--config accounts.json]] [[--plain]]\n" +
            "  dotnet run --project src/OttoZampe -- --agent <command> (or OTTOZAMPE_AGENT=1; allows --schema, --query, --summary, --evidence, --help)\n" +
            "  dotnet run --project src/OttoZampe -- --set-password <account> [[--config accounts.json]] [[--plain]]\n" +
            "  dotnet run --project src/OttoZampe -- --delete-password <account> [[--plain]]\n" +
            "  dotnet run --project src/OttoZampe -- --list-passwords [[--config accounts.json]] [[--plain]]\n" +
            "  dotnet run --project src/OttoZampe -- --rebind-credentials [[--config accounts.json]] [[--plain]]\n\n" +
            "[bold]Notes:[/]\n" +
            "  [dim]--sender applies only to --apply; --approve and --overwrite-human apply only to --import-verdicts; --dry-run applies only to --import-verdicts and --apply.[/]\n" +
            "  [dim]--limit caps newest messages per folder on a first scan (default 2000), or caps messages to label in --apply.[/]\n" +
            "  [dim]--apply --dry-run still requires an interactive terminal and stored password because it fetches live IMAP metadata.[/]\n" +
            "  [dim]--thorough-threads (apply only) checks every candidate thread with its own IMAP search instead of one search for mail newer than the plan; much slower.[/]"))
        {
            Border = PanelBorder(_out),
            UseSafeBorder = true,
            BorderStyle = new Style(Color.SteelBlue),
            Padding = new Padding(1, 0, 1, 0)
        };
        _out.Write(panel);
    }

    public static ProgressLayout ComputeProgressLayout(
        IReadOnlyList<string> rawLabels,
        int terminalWidth,
        int defaultBarWidth = DefaultProgressBarWidth,
        int minBarWidth = MinProgressBarWidth,
        int minLabelWidth = MinProgressLabelWidth)
    {
        var widestLabel = rawLabels.Count == 0
            ? Math.Max(1, minLabelWidth)
            : Math.Max(1, rawLabels.Max(l => SanitizeForTerminal(l).Length));

        var fixedOverhead = ProgressPercentageWidth
            + ProgressCounterWidth
            + ProgressElapsedWidth
            + ProgressStatusWidth
            + ProgressColumnGaps;

        var labelWidth = widestLabel;
        var barWidth = defaultBarWidth;
        var overflow = labelWidth + barWidth + fixedOverhead - terminalWidth;

        if (overflow > 0)
        {
            var barShrink = Math.Min(overflow, Math.Max(0, barWidth - minBarWidth));
            barWidth -= barShrink;
            overflow -= barShrink;
        }

        if (overflow > 0)
        {
            var floorLabel = Math.Min(widestLabel, Math.Max(1, minLabelWidth));
            var labelShrink = Math.Min(overflow, Math.Max(0, labelWidth - floorLabel));
            labelWidth -= labelShrink;
            overflow -= labelShrink;
        }

        if (overflow > 0)
        {
            var extraBarShrink = Math.Min(overflow, Math.Max(0, barWidth - 4));
            barWidth -= extraBarShrink;
        }

        return new ProgressLayout(
            LabelWidth: labelWidth,
            BarWidth: barWidth,
            PercentageWidth: ProgressPercentageWidth,
            CounterWidth: ProgressCounterWidth,
            ElapsedWidth: ProgressElapsedWidth,
            StatusWidth: ProgressStatusWidth);
    }

    public static string FormatProgressLabel(string rawLabel, int labelWidth)
    {
        var clean = SanitizeForTerminal(rawLabel);
        var fitted = Truncate(clean, labelWidth);
        return fitted.PadRight(labelWidth);
    }

    public static string NormalizeWorkingStatus(string? message)
    {
        var clean = SanitizeForTerminal(message);
        if (clean.Length == 0)
            return "working";

        if (clean.StartsWith("password", StringComparison.OrdinalIgnoreCase))
            return "authenticating";
        if (clean.StartsWith("connecting", StringComparison.OrdinalIgnoreCase))
            return "connecting";
        if (clean.StartsWith("opening", StringComparison.OrdinalIgnoreCase))
            return "opening";
        if (clean.StartsWith("searching", StringComparison.OrdinalIgnoreCase))
            return "searching";
        if (clean.Contains("UIDVALIDITY", StringComparison.OrdinalIgnoreCase))
            return "resetting";

        return Truncate(clean, ProgressStatusWidth);
    }

    public static (ProgressStatusKind Kind, string Text) NormalizeFinishedStatus(string? note, bool fetchedMessages)
    {
        var clean = SanitizeForTerminal(note);
        if (clean.Length == 0)
            return (ProgressStatusKind.Done, "done");

        if (string.Equals(clean, "empty, fully covered", StringComparison.OrdinalIgnoreCase))
            return (ProgressStatusKind.Skipped, "empty, covered");

        if (string.Equals(clean, "fully covered", StringComparison.OrdinalIgnoreCase))
            return (fetchedMessages ? ProgressStatusKind.Done : ProgressStatusKind.Skipped, "fully covered");

        if (string.Equals(clean, "no new messages", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "empty", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "no prior state", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "no messages", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "prune skipped", StringComparison.OrdinalIgnoreCase))
            return (ProgressStatusKind.Skipped, clean.ToLowerInvariant());

        return (fetchedMessages ? ProgressStatusKind.Done : ProgressStatusKind.Skipped, Truncate(clean, ProgressStatusWidth));
    }

    public static string FormatStatusCell(ProgressStatusKind kind, string? text = null, int width = ProgressStatusWidth)
    {
        var raw = SanitizeForTerminal(text);
        if (raw.Length == 0)
        {
            raw = kind switch
            {
                ProgressStatusKind.Waiting => "waiting",
                ProgressStatusKind.Working => "working",
                ProgressStatusKind.Done => "done",
                ProgressStatusKind.Skipped => "skipped",
                ProgressStatusKind.Failed => "failed",
                _ => ""
            };
        }

        return Truncate(raw, width).PadRight(width);
    }

    public static Color GetStatusColor(ProgressStatusKind kind) => kind switch
    {
        ProgressStatusKind.Done => Color.Green,
        ProgressStatusKind.Skipped => Color.Yellow,
        ProgressStatusKind.Failed => Color.Red,
        _ => Color.Grey
    };

    public static string FormatCounterCell(int done, int total, bool hasCount, bool failed, int width = ProgressCounterWidth)
    {
        var text = failed || !hasCount ? "-" : $"{done}/{total}";
        return text.PadLeft(width);
    }

    public static string FormatElapsedCell(TimeSpan? elapsed, int width = ProgressElapsedWidth)
    {
        if (elapsed is null)
            return "-".PadLeft(width);

        var ts = elapsed.Value < TimeSpan.Zero ? TimeSpan.Zero : elapsed.Value;
        var formatted = string.Create(
            CultureInfo.InvariantCulture,
            $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}");
        return formatted.PadLeft(width);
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

        var rowSpecs = new List<(string Account, string Folder, string RawLabel)>();
        foreach (var account in accounts)
        {
            var folders = account.Folders ?? ["INBOX"];
            foreach (var folder in folders)
                rowSpecs.Add((account.Name, folder, $"{SanitizeForTerminal(account.Name)}/{SanitizeForTerminal(folder)}"));
        }

        var terminalWidth = _out.Profile.Width > 0 ? _out.Profile.Width : 120;
        var layout = ComputeProgressLayout(rowSpecs.Select(r => r.RawLabel).ToList(), terminalWidth);

        await CreateFixedProgress(layout)
            .StartAsync(async ctx =>
            {
                var tasks = new Dictionary<(string Account, string Folder), ProgressTask>(FolderKeyComparer.Instance);
                var accountFolders = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

                foreach (var account in accounts)
                {
                    var folders = account.Folders ?? ["INBOX"];
                    accountFolders[account.Name] = folders.ToList();
                }

                foreach (var (accountName, folder, rawLabel) in rowSpecs)
                    tasks.TryAdd((accountName, folder), AddWaitingTask(ctx, rawLabel, layout));

                var reporter = new SpectreScanReporter(tasks, accountFolders);
                await workAsync(reporter);
            });
    }

    private Progress CreateFixedProgress(ProgressLayout layout) =>
        _out.Progress()
            .AutoClear(false)
            .HideCompleted(false)
            .Columns(
                new FixedDescriptionColumn(layout.LabelWidth),
                new ProgressBarColumn { Width = layout.BarWidth },
                new FixedPercentageColumn(layout.PercentageWidth),
                new FixedCountColumn(layout.CounterWidth),
                new FixedElapsedColumn(layout.ElapsedWidth),
                new FixedStatusColumn(layout.StatusWidth));

    private static ProgressTask AddWaitingTask(ProgressContext ctx, string rawLabel, ProgressLayout layout)
    {
        var task = ctx.AddTask(Markup.Escape(FormatProgressLabel(rawLabel, layout.LabelWidth)), autoStart: false, maxValue: 1);
        task.IsIndeterminate = true;
        task.Tag = new ProgressTaskState();
        return task;
    }

    private int _liveDisplays;

    // True while a cleanup step display is drawing; prompts must never be written while this is set.
    public bool IsLiveDisplayActive => Volatile.Read(ref _liveDisplays) > 0;

    // Null in plain mode: callers then keep the plain line output.
    public CleanupProgress? CreateCleanupProgress() => _plain ? null : new CleanupProgress(this);

    public sealed class CleanupProgress(ConsoleUi ui) : ICleanupProgress, IDisposable
    {
        private readonly Lock _sync = new();
        private Dictionary<string, ProgressTask>? _tasks;
        private TaskCompletionSource? _gate;
        private Task? _display;

        public void Header(CleanupHeader header) => ui.WriteCleanupHeader(header);

        public void Start(IReadOnlyList<string> steps)
        {
            Stop();
            var width = ui._out.Profile.Width > 0 ? ui._out.Profile.Width : 120;
            var layout = ComputeProgressLayout(steps, width);
            var ready = new TaskCompletionSource<Dictionary<string, ProgressTask>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Interlocked.Increment(ref ui._liveDisplays);
            // Task.Run: the display must not capture the caller's sync context, since Stop blocks on it.
            var display = Task.Run(() => ui.CreateFixedProgress(layout).StartAsync(async ctx =>
            {
                var tasks = new Dictionary<string, ProgressTask>(StringComparer.Ordinal);
                foreach (var step in steps)
                    tasks.TryAdd(step, AddWaitingTask(ctx, step, layout));
                ready.TrySetResult(tasks);
                await gate.Task;
            }));

            try
            {
                if (Task.WhenAny(ready.Task, display).GetAwaiter().GetResult() != ready.Task)
                {
                    display.GetAwaiter().GetResult();
                    throw new InvalidOperationException("Progress display ended before it started.");
                }
            }
            catch
            {
                Interlocked.Decrement(ref ui._liveDisplays);
                throw;
            }

            lock (_sync)
            {
                _tasks = ready.Task.Result;
                _gate = gate;
                _display = display;
            }
        }

        public void Status(string step, string status) => Update(step, task =>
        {
            var prev = task.Tag as ProgressTaskState ?? new ProgressTaskState();
            task.Tag = prev with { StatusKind = ProgressStatusKind.Working, StatusText = NormalizeWorkingStatus(status) };
        });

        public void Count(string step, int done, int total, string status) => Update(step, task =>
        {
            task.Tag = new ProgressTaskState(done, total, HasCount: true, Failed: false, ProgressStatusKind.Working, NormalizeWorkingStatus(status));
            if (total > 0)
            {
                task.IsIndeterminate = false;
                task.MaxValue = total;
                task.Value = Math.Min(done, total);
            }
        });

        public void Done(string step, string? status = null, bool skipped = false) => Update(step, task =>
        {
            var prev = task.Tag as ProgressTaskState ?? new ProgressTaskState();
            var text = SanitizeForTerminal(status);
            task.Tag = prev with
            {
                StatusKind = skipped ? ProgressStatusKind.Skipped : ProgressStatusKind.Done,
                StatusText = text.Length == 0 ? "done" : Truncate(text, ProgressStatusWidth)
            };
            Complete(task);
        });

        private static void Complete(ProgressTask task)
        {
            task.IsIndeterminate = false;
            task.MaxValue = Math.Max(1, task.MaxValue);
            task.Value = task.MaxValue;
            task.StopTask();
        }

        private void Update(string step, Action<ProgressTask> apply)
        {
            lock (_sync)
            {
                if (_tasks is null || !_tasks.TryGetValue(step, out var task) || task.StopTime is not null)
                    return;
                if (!task.IsStarted)
                    task.StartTask();
                apply(task);
            }
        }

        public void Stop()
        {
            Task display;
            TaskCompletionSource gate;
            lock (_sync)
            {
                if (_display is null || _gate is null || _tasks is null)
                    return;

                // Rows still open here were interrupted (error or Ctrl+C): close them so nothing stays half-drawn.
                foreach (var task in _tasks.Values.Where(t => t.StopTime is null))
                {
                    var prev = task.Tag as ProgressTaskState ?? new ProgressTaskState();
                    task.Tag = task.IsStarted
                        ? prev with { Failed = true, StatusKind = ProgressStatusKind.Failed, StatusText = "stopped" }
                        : prev with { StatusKind = ProgressStatusKind.Skipped, StatusText = "not run" };
                    task.IsIndeterminate = false;
                    task.StopTask();
                }

                display = _display;
                gate = _gate;
                _display = null;
                _gate = null;
                _tasks = null;
            }

            gate.TrySetResult();
            try
            {
                display.GetAwaiter().GetResult();
            }
            finally
            {
                Interlocked.Decrement(ref ui._liveDisplays);
            }
        }

        public void Dispose()
        {
            try
            {
                Stop();
            }
            catch (Exception)
            {
                // Dispose runs while an apply/undo error unwinds; a render failure must not hide that error.
            }
        }
    }

    public void WriteSummary(
        IReadOnlyList<SenderGroup> groups,
        int totalMessages,
        bool backfill,
        IReadOnlyList<FolderProgress> folderProgress,
        int topN = DefaultTopSenders,
        int skippedConversations = 0)
    {
        var rows = BuildTopSenderRows(groups, topN);
        var label = backfill ? "backfilled" : "new";

        if (_plain)
        {
            _plainOut.WriteLine(DatabaseQuery.UntrustedCompactHeader);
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
                    var sender = DatabaseQuery.SanitizeCompactCell(row.Sender);
                    var subject = DatabaseQuery.SanitizeCompactCell(row.SampleSubject);
                    _plainOut.WriteLine($"  {row.Count,6} | unsub:{unsub,-3} | {sender} | {subject}");
                }
            }

            _plainOut.WriteLine($"Totals: {totalMessages} {label} message(s) across {groups.Count} sender(s).");
            if (skippedConversations > 0)
                _plainOut.WriteLine($"{skippedConversations} conversation message(s) skipped");
            foreach (var progress in folderProgress)
                _plainOut.WriteLine(FormatBackfillProgressLine(progress));
            return;
        }

        _out.MarkupLine($"[dim]{Markup.Escape(DatabaseQuery.UntrustedCompactHeader)}[/]");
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
        if (skippedConversations > 0)
            _out.MarkupLine($"[dim]{skippedConversations} conversation message(s) skipped[/]");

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

    public void WriteDatabaseSummaryTable(SummaryResult summary)
    {
        if (_plain)
        {
            _plainOut.WriteLine(DatabaseQuery.UntrustedCompactHeader);
            if (summary.Senders.Count == 0)
            {
                _plainOut.WriteLine("No matching senders in database.");
            }
            else
            {
                _plainOut.WriteLine($"Top {summary.Senders.Count} of {summary.TotalMatchingSenders} sender(s):");
                foreach (var row in summary.Senders)
                {
                    var unsub = row.HasListUnsubscribe ? "yes" : "no";
                    var accounts = DatabaseQuery.SanitizeCompactCell(string.Join(", ", row.Accounts));
                    var dates = DatabaseQuery.FormatDateRange(row.FirstDate, row.LastDate);
                    var labels = row.TopLabels.Count > 0 ? DatabaseQuery.SanitizeCompactCell(string.Join(", ", row.TopLabels)) : "-";
                    var verdictDisplay = DatabaseQuery.FormatVerdictDisplay(row.Verdict, row.ApprovedBy);
                    var verdict = verdictDisplay.Length == 0 ? "-" : DatabaseQuery.SanitizeCompactCell(verdictDisplay);
                    var subjects = row.SampleSubjects.Count > 0
                        ? DatabaseQuery.SanitizeCompactCell(string.Join("; ", row.SampleSubjects))
                        : "(no subject)";
                    _plainOut.WriteLine($"  {row.Count,6} | unsub:{unsub,-3} | {verdict,-6} | {DatabaseQuery.SanitizeCompactCell(row.Sender)} | {accounts} | {dates} | {labels} | {subjects}");
                }
            }

            foreach (var acc in summary.AccountTotals)
            {
                _plainOut.WriteLine($"Account {SanitizeForTerminal(acc.Account)}: {acc.IncludedMessages} message(s) ({acc.TotalMessages} total, {acc.SkippedConversations} conversation(s) skipped)");
            }

            _plainOut.WriteLine($"Totals: {summary.TotalIncludedMessages} message(s) across {summary.TotalMatchingSenders} matching sender(s); {summary.SkippedConversations} conversation(s) skipped.");

            if (summary.LabelsSeen.Count > 0)
            {
                _plainOut.WriteLine("Labels seen:");
                foreach (var label in summary.LabelsSeen)
                    _plainOut.WriteLine($"  {label.Messages,6} | {DatabaseQuery.SanitizeCompactCell(label.Label)}");
            }
            return;
        }

        _out.MarkupLine($"[dim]{Markup.Escape(DatabaseQuery.UntrustedCompactHeader)}[/]");
        if (summary.Senders.Count == 0)
        {
            _out.MarkupLine("[dim]No matching senders in database.[/]");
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
            table.AddColumn(new TableColumn("Accounts"));
            table.AddColumn(new TableColumn("Dates"));
            table.AddColumn(new TableColumn("Labels"));
            table.AddColumn(new TableColumn("Verdict").Centered());
            table.AddColumn(new TableColumn("Sample Subjects"));

            foreach (var row in summary.Senders)
            {
                var verdictMarkup = FormatVerdictMarkup(row.Verdict, row.ApprovedBy);
                var accountsText = EscapeMarkup(string.Join(", ", row.Accounts));
                var datesText = EscapeMarkup(DatabaseQuery.FormatDateRange(row.FirstDate, row.LastDate));
                var labelsText = row.TopLabels.Count > 0
                    ? EscapeMarkup(string.Join(", ", row.TopLabels))
                    : "[dim]-[/]";
                var subjectsText = row.SampleSubjects.Count > 0
                    ? EscapeMarkup(string.Join("; ", row.SampleSubjects))
                    : "[dim](no subject)[/]";

                table.AddRow(
                    new Markup(EscapeMarkup(row.Sender)),
                    new Markup(Markup.Escape(row.Count.ToString(CultureInfo.InvariantCulture))),
                    new Markup(row.HasListUnsubscribe ? "[green]yes[/]" : "[dim]no[/]"),
                    new Markup(accountsText),
                    new Markup(datesText),
                    new Markup(labelsText),
                    new Markup(verdictMarkup),
                    new Markup(subjectsText));
            }

            _out.Write(table);
        }

        foreach (var acc in summary.AccountTotals)
        {
            _out.MarkupLine(
                $"[dim]Account[/] [bold]{EscapeMarkup(acc.Account)}[/]: [bold]{acc.IncludedMessages}[/] message(s) [dim]({acc.TotalMessages} total, {acc.SkippedConversations} conversation(s) skipped)[/]");
        }

        var topNote = summary.TotalMatchingSenders > summary.Senders.Count
            ? $" [dim](top {summary.Senders.Count} shown)[/]"
            : "";
        _out.MarkupLine($"[bold]{summary.TotalIncludedMessages}[/] message(s) across [bold]{summary.TotalMatchingSenders}[/] matching sender(s){topNote}");
        _out.MarkupLine($"[dim]{summary.SkippedConversations} conversation message(s) skipped[/]");

        if (summary.LabelsSeen.Count > 0)
        {
            var labelTable = new Table
            {
                Title = new TableTitle("[bold]Labels Seen[/]"),
                Border = SummaryTableBorder(_out),
                UseSafeBorder = true,
                BorderStyle = new Style(Color.Grey)
            };
            labelTable.AddColumn(new TableColumn("Label"));
            labelTable.AddColumn(new TableColumn("Messages").RightAligned());

            foreach (var label in summary.LabelsSeen)
            {
                labelTable.AddRow(
                    new Markup(EscapeMarkup(label.Label)),
                    new Markup(Markup.Escape(label.Messages.ToString(CultureInfo.InvariantCulture))));
            }

            _out.Write(labelTable);
        }
    }

    private static string FormatVerdictMarkup(string? verdict, string? approvedBy)
    {
        var isAgentProposed = !string.IsNullOrWhiteSpace(verdict)
            && !string.Equals(approvedBy, "human", StringComparison.OrdinalIgnoreCase);
        var agentTag = isAgentProposed ? "[dim](agent)[/]" : "";
        return verdict switch
        {
            "keep" => $"[green]keep[/]{agentTag}",
            "junk" => $"[red]junk[/]{agentTag}",
            "unsure" => $"[yellow]unsure[/]{agentTag}",
            "mixed" => $"[cyan]mixed[/]{agentTag}",
            _ => "[dim]-[/]"
        };
    }

    public void WriteEvidenceTable(EvidenceResult evidence)
    {
        if (_plain)
        {
            _plainOut.Write(DatabaseQuery.FormatEvidenceCompact(evidence));
            return;
        }

        _out.MarkupLine($"[dim]{Markup.Escape(DatabaseQuery.UntrustedCompactHeader)}[/]");
        if (evidence.Senders.Count == 0)
        {
            _out.MarkupLine("[dim]No matching senders in database.[/]");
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
            table.AddColumn(new TableColumn("Msgs").RightAligned());
            table.AddColumn(new TableColumn("Accts").RightAligned());
            table.AddColumn(new TableColumn("Dates"));
            table.AddColumn(new TableColumn("UniqSubj").RightAligned());
            table.AddColumn(new TableColumn("Unsub%").RightAligned());
            table.AddColumn(new TableColumn("Conv").RightAligned());
            table.AddColumn(new TableColumn("Imp%").RightAligned());
            table.AddColumn(new TableColumn("Tx").RightAligned());
            table.AddColumn(new TableColumn("Promo").RightAligned());
            table.AddColumn(new TableColumn("Verdict").Centered());
            table.AddColumn(new TableColumn("Tx Samples"));
            table.AddColumn(new TableColumn("Other Samples"));

            foreach (var row in evidence.Senders)
            {
                var txText = row.SampleTransactionalSubjects.Count > 0
                    ? EscapeMarkup(string.Join("; ", row.SampleTransactionalSubjects))
                    : "[dim]-[/]";
                var otherText = row.SampleOtherSubjects.Count > 0
                    ? EscapeMarkup(string.Join("; ", row.SampleOtherSubjects))
                    : "[dim]-[/]";

                table.AddRow(
                    new Markup(EscapeMarkup(row.SenderAddress)),
                    new Markup(Markup.Escape(row.Count.ToString(CultureInfo.InvariantCulture))),
                    new Markup(Markup.Escape(row.AccountCount.ToString(CultureInfo.InvariantCulture))),
                    new Markup(EscapeMarkup(DatabaseQuery.FormatDateRange(row.FirstDate, row.LastDate))),
                    new Markup(Markup.Escape(row.DistinctSubjectCount.ToString(CultureInfo.InvariantCulture))),
                    new Markup(Markup.Escape($"{row.UnsubscribePercent}%")),
                    new Markup(Markup.Escape(row.ConversationCount.ToString(CultureInfo.InvariantCulture))),
                    new Markup(Markup.Escape($"{row.ImportantLabelPercent}%")),
                    new Markup(Markup.Escape(row.TransactionalCount.ToString(CultureInfo.InvariantCulture))),
                    new Markup(Markup.Escape(row.PromotionalCount.ToString(CultureInfo.InvariantCulture))),
                    new Markup(FormatVerdictMarkup(row.Verdict, row.ApprovedBy)),
                    new Markup(txText),
                    new Markup(otherText));
            }

            _out.Write(table);
        }

        _out.MarkupLine(
            $"[dim]Showing {evidence.Senders.Count} of {evidence.TotalMatchingSenders} matching sender(s) (offset {evidence.Offset}, top {evidence.Top}, min_count {evidence.MinCount})[/]");
    }

    public void WriteQueryTable(QueryResult result)
    {
        if (_plain)
        {
            _plainOut.Write(DatabaseQuery.FormatQueryCompact(result));
            return;
        }

        _out.MarkupLine($"[dim]{Markup.Escape(DatabaseQuery.UntrustedCompactHeader)}[/]");
        var table = new Table
        {
            Border = SummaryTableBorder(_out),
            UseSafeBorder = true,
            BorderStyle = new Style(Color.Grey)
        };

        foreach (var col in result.Columns)
            table.AddColumn(new TableColumn(EscapeMarkup(col)));

        foreach (var row in result.Rows)
        {
            var cells = row
                .Select(v => new Markup(EscapeMarkup(DatabaseQuery.FormatCellValue(v))))
                .ToArray<IRenderable>();
            table.AddRow(cells);
        }

        _out.Write(table);
        if (result.Truncated)
            _out.MarkupLine($"[yellow]truncated at {result.RowCap} rows[/]");
    }

    public void WriteVerdictImportSummary(VerdictImportResult result)
    {
        var modeNote = (result.DryRun, result.Approved) switch
        {
            (true, true) => "Dry run (no changes written): would record rows as human-approved (source='cli', approved_by='human').",
            (true, false) => "Dry run (no changes written): would record rows as assistant proposals (source='agent', approved_by=NULL).",
            (false, true) => "Recorded as human-approved decisions (source='cli', approved_by='human').",
            (false, false) => "Recorded as assistant proposals (source='agent', approved_by=NULL)."
        };

        var shownRejections = Math.Min(VerdictImporter.MaxDisplayedRejections, result.Rejected.Count);

        if (_plain)
        {
            _plainOut.WriteLine(modeNote);
            _plainOut.WriteLine("Verdict import summary:");
            _plainOut.WriteLine($"  keep:    {result.KeepCount}");
            _plainOut.WriteLine($"  junk:    {result.JunkCount}");
            _plainOut.WriteLine($"  mixed:   {result.MixedCount}");
            _plainOut.WriteLine($"  unsure:  {result.UnsureCount}");
            _plainOut.WriteLine($"  imported:                 {result.ImportedCount}");
            _plainOut.WriteLine($"  duplicates (kept last):   {result.DuplicateCount}");
            _plainOut.WriteLine($"  skipped (human-approved): {result.SkippedHumanApprovedCount}");
            _plainOut.WriteLine($"  rejected:                 {result.Rejected.Count}");

            if (result.SkippedHumanApprovedCount > 0 && !result.OverwriteHuman)
                _plainOut.WriteLine("Note: pass --overwrite-human to replace existing human-approved verdicts.");

            if (shownRejections > 0)
            {
                _plainOut.WriteLine(result.Rejected.Count > shownRejections
                    ? $"Rejected rows (first {shownRejections} of {result.Rejected.Count}):"
                    : "Rejected rows:");
                for (int i = 0; i < shownRejections; i++)
                {
                    var r = result.Rejected[i];
                    _plainOut.WriteLine($"  line {r.LineNumber}: {SanitizeForTerminal(r.Reason)}");
                }

                if (result.Rejected.Count > shownRejections)
                    _plainOut.WriteLine($"  ... and {result.Rejected.Count - shownRejections} more rejected row(s).");
            }

            return;
        }

        _out.MarkupLine(result.DryRun
            ? $"[yellow]{Markup.Escape(modeNote)}[/]"
            : $"[green]{Markup.Escape(modeNote)}[/]");

        var table = new Table
        {
            Title = new TableTitle("[bold]Verdict Import Summary[/]"),
            Border = SummaryTableBorder(_out),
            UseSafeBorder = true,
            BorderStyle = new Style(Color.Grey)
        };
        table.AddColumn(new TableColumn("Metric"));
        table.AddColumn(new TableColumn("Count").RightAligned());

        table.AddRow(new Markup("[green]keep[/]"), new Text(result.KeepCount.ToString(CultureInfo.InvariantCulture)));
        table.AddRow(new Markup("[red]junk[/]"), new Text(result.JunkCount.ToString(CultureInfo.InvariantCulture)));
        table.AddRow(new Markup("[cyan]mixed[/]"), new Text(result.MixedCount.ToString(CultureInfo.InvariantCulture)));
        table.AddRow(new Markup("[yellow]unsure[/]"), new Text(result.UnsureCount.ToString(CultureInfo.InvariantCulture)));
        table.AddRow(new Markup("[bold]Imported[/]"), new Text(result.ImportedCount.ToString(CultureInfo.InvariantCulture)));
        table.AddRow(new Text("Duplicates (kept last)"), new Text(result.DuplicateCount.ToString(CultureInfo.InvariantCulture)));
        table.AddRow(new Text("Skipped (human-approved)"), new Text(result.SkippedHumanApprovedCount.ToString(CultureInfo.InvariantCulture)));
        table.AddRow(new Text("Rejected"), new Text(result.Rejected.Count.ToString(CultureInfo.InvariantCulture)));
        _out.Write(table);

        if (result.SkippedHumanApprovedCount > 0 && !result.OverwriteHuman)
            _out.MarkupLine("[dim]Note: pass --overwrite-human to replace existing human-approved verdicts.[/]");

        if (shownRejections > 0)
        {
            var header = result.Rejected.Count > shownRejections
                ? $"Rejected rows (first {shownRejections} of {result.Rejected.Count}):"
                : "Rejected rows:";
            _out.MarkupLine($"[yellow]{Markup.Escape(header)}[/]");
            for (int i = 0; i < shownRejections; i++)
            {
                var r = result.Rejected[i];
                _out.MarkupLine($"  [dim]line {r.LineNumber}:[/] {EscapeMarkup(r.Reason)}");
            }

            if (result.Rejected.Count > shownRejections)
                _out.MarkupLine($"  [dim]... and {result.Rejected.Count - shownRejections} more rejected row(s).[/]");
        }
    }

    public void WritePlanTable(CleanupPlanResult plan)
    {
        if (_plain)
        {
            _plainOut.Write(CleanupPlanner.FormatPlanCompact(plan));
            return;
        }

        _out.MarkupLine($"[dim]{Markup.Escape(DatabaseQuery.UntrustedCompactHeader)}[/]");
        var planLine = plan.PlanId is not null
            ? $"[dim]plan id:[/]  [green]{EscapeMarkup(plan.PlanId)}[/]\n[dim]created:[/]  {EscapeMarkup(plan.CreatedAt)} [dim](expires {EscapeMarkup(plan.ExpiresAt)})[/]"
            : $"[yellow]No plan persisted ({EscapeMarkup(CleanupPlanner.DescribeNotPersistedReason(plan))})[/]\n[dim]created:[/]  {EscapeMarkup(plan.CreatedAt)}";
        var accountNames = plan.Accounts.Count > 0 ? string.Join(", ", plan.Accounts.Select(a => a.Account)) : "(none)";
        WriteHeaderPanel(
            $"[bold]otto-zampe[/] [dim](plan)[/]\n{planLine}\n[dim]accounts:[/] {EscapeMarkup(accountNames)}\n[dim]min age:[/]  {plan.Policy.MinAgeDays} day(s)");

        if (plan.Accounts.Count == 0)
        {
            _out.MarkupLine("[dim]No matching accounts in database.[/]");
            return;
        }

        foreach (var acc in plan.Accounts)
        {
            if (acc.Refused)
            {
                var refusalCode = acc.RefusalCode ?? CleanupReasons.NoAllFolder;
                _out.MarkupLine($"[red bold]Account {EscapeMarkup(acc.Account)} refused ({EscapeMarkup(refusalCode)}):[/] {EscapeMarkup(acc.RefusalReason)}");
            }
            else
            {
                var table = new Table
                {
                    Title = new TableTitle($"[bold]{EscapeMarkup(acc.Account)}[/] [dim]({EscapeMarkup(acc.AllFolder)})[/]"),
                    Border = SummaryTableBorder(_out),
                    UseSafeBorder = true,
                    BorderStyle = new Style(Color.Grey)
                };
                table.AddColumn(new TableColumn("Sender"));
                table.AddColumn(new TableColumn("Eligible").RightAligned());
                table.AddColumn(new TableColumn("Total").RightAligned());
                table.AddColumn(new TableColumn("Sample Subject").NoWrap());

                foreach (var s in acc.EligibleSenders)
                {
                    var senderMarkup = s.HumanOverride
                        ? $"{EscapeMarkup(s.Sender)} [cyan](human)[/]"
                        : EscapeMarkup(s.Sender);
                    // One subject on one line keeps tall senders from stretching the table.
                    var samples = s.SampleSubjects.Count > 0
                        ? EscapeMarkup(Truncate(s.SampleSubjects[0], 60))
                        : "[dim]-[/]";
                    table.AddRow(
                        new Markup(senderMarkup),
                        new Markup(Markup.Escape(s.EligibleMessages.ToString(CultureInfo.InvariantCulture))),
                        new Markup(Markup.Escape(s.TotalMessages.ToString(CultureInfo.InvariantCulture))),
                        new Markup(samples));
                }

                // An empty table adds five lines and no information; the summary line below says it.
                if (acc.EligibleSenders.Count > 0)
                    _out.Write(table);
                _out.MarkupLine(
                    $"[bold]{acc.TotalEligibleMessages}[/] eligible message(s) across [bold]{acc.TotalEligibleSenders}[/] eligible sender(s) [dim]({acc.HumanOverrideSenders} via human override)[/] in [bold]{EscapeMarkup(acc.Account)}[/]");
            }

            if (acc.SkippedSenders.Count > 0)
            {
                var skippedTable = new Table
                {
                    Title = new TableTitle($"[yellow]Skipped senders ({EscapeMarkup(acc.Account)})[/]"),
                    Border = SummaryTableBorder(_out),
                    UseSafeBorder = true,
                    BorderStyle = new Style(Color.Grey)
                };
                skippedTable.AddColumn(new TableColumn("Sender"));
                skippedTable.AddColumn(new TableColumn("Total").RightAligned());
                skippedTable.AddColumn(new TableColumn("Reasons"));

                foreach (var sk in acc.SkippedSenders)
                {
                    skippedTable.AddRow(
                        new Markup(EscapeMarkup(sk.Sender)),
                        new Markup(Markup.Escape(sk.TotalMessages.ToString(CultureInfo.InvariantCulture))),
                        new Markup($"[yellow]{EscapeMarkup(string.Join(", ", sk.Reasons.Select(r => r == CleanupReasons.Transactional ? "transactional" : r)))}[/]"));
                }

                _out.Write(skippedTable);
            }

            if (acc.ExcludedMessagesByReason.Count > 0)
            {
                var parts = string.Join(", ", acc.ExcludedMessagesByReason.Select(kv => $"{kv.Key}={kv.Value}"));
                _out.MarkupLine($"[dim]Excluded messages ({EscapeMarkup(acc.Account)}): {EscapeMarkup(parts)}[/]");
            }
        }

        _out.MarkupLine(
            $"[bold]Overall totals:[/] [bold]{plan.TotalEligibleMessages}[/] eligible message(s) across [bold]{plan.TotalEligibleSenders}[/] eligible sender(s) [dim]({plan.TotalHumanOverrideSenders} via human override)[/]");
    }

    private static string FormatPlanAge(TimeSpan age, string createdAt)
    {
        string ageText;
        if (age.TotalMinutes < 1)
            ageText = "<1m ago";
        else if (age.TotalHours < 1)
            ageText = $"{(int)age.TotalMinutes}m ago";
        else if (age.TotalDays < 1)
            ageText = $"{(int)age.TotalHours}h {age.Minutes}m ago";
        else
            ageText = $"{(int)age.TotalDays}d {age.Hours}h ago";

        var cleanCreated = SanitizeForTerminal(createdAt);
        return cleanCreated.Length > 0 ? $"{ageText} ({cleanCreated})" : ageText;
    }

    public void WriteApplyPreview(ApplyPreview preview)
    {
        var skippedText = preview.SkippedByReason.Count > 0
            ? string.Join(", ", preview.SkippedByReason.Select(kv => $"{kv.Key}={kv.Value}"))
            : "none";
        var planAgeText = FormatPlanAge(preview.PlanAge, preview.PlanCreatedAt);
        var breakdown = preview.SenderBreakdown ?? [];

        if (_plain)
        {
            if (preview.DryRun)
                _plainOut.WriteLine("Dry run (no label created, no store commands issued):");
            _plainOut.WriteLine($"Account:  {SanitizeForTerminal(preview.Account)}");
            _plainOut.WriteLine($"Folder:   {SanitizeForTerminal(preview.Folder)}");
            _plainOut.WriteLine($"Plan ID:  {SanitizeForTerminal(preview.PlanId)}");
            _plainOut.WriteLine($"Plan age: {planAgeText}");
            _plainOut.WriteLine($"Label:    {SanitizeForTerminal(preview.Label)}");
            if (breakdown.Count > 0)
            {
                _plainOut.WriteLine("Senders to label:");
                foreach (var row in breakdown)
                {
                    var sender = DatabaseQuery.SanitizeCompactCell(row.Sender, DatabaseQuery.MaxSenderFieldLength);
                    if (row.HumanOverride)
                        sender += " (human)";
                    _plainOut.WriteLine($"  {sender} | {row.MessageCount}");
                }
            }
            _plainOut.WriteLine($"To label: {preview.ToLabelCount}");
            _plainOut.WriteLine($"Skipped:  {skippedText}");
            return;
        }

        // Account, folder, plan ID and label are in the header panel written before the live progress.
        if (breakdown.Count > 0)
        {
            var table = new Table
            {
                Title = new TableTitle("[bold]Senders to label[/]"),
                Border = SummaryTableBorder(_out),
                UseSafeBorder = true,
                BorderStyle = new Style(Color.Grey)
            };
            table.AddColumn(new TableColumn("Sender"));
            table.AddColumn(new TableColumn("Messages").RightAligned());
            foreach (var row in breakdown)
            {
                var senderMarkup = row.HumanOverride
                    ? $"{EscapeMarkup(row.Sender)} [cyan](human)[/]"
                    : EscapeMarkup(row.Sender);
                table.AddRow(
                    new Markup(senderMarkup),
                    new Markup(Markup.Escape(row.MessageCount.ToString(CultureInfo.InvariantCulture))));
            }
            _out.Write(table);
        }
        WriteSummaryPanel(preview.DryRun ? "Dry run" : "Preview", Color.SteelBlue,
        [
            ("Plan age", $"[dim]{EscapeMarkup(planAgeText)}[/]"),
            ("To label", $"[bold green]{preview.ToLabelCount}[/]"),
            .. SkippedRows(preview.SkippedByReason)
        ]);
    }

    public void WriteUndoPreview(UndoPreview preview)
    {
        var skippedText = preview.SkippedByReason.Count > 0
            ? string.Join(", ", preview.SkippedByReason.Select(kv => $"{kv.Key}={kv.Value}"))
            : "none";
        var breakdown = preview.SenderBreakdown ?? [];

        if (_plain)
        {
            _plainOut.WriteLine($"Account: {SanitizeForTerminal(preview.Account)}");
            _plainOut.WriteLine($"Folder:  {SanitizeForTerminal(preview.Folder)}");
            _plainOut.WriteLine($"Run ID:  {SanitizeForTerminal(preview.RunId)}");
            _plainOut.WriteLine($"Label:   {SanitizeForTerminal(preview.Label)}");
            if (preview.UidValidityChanged)
                _plainOut.WriteLine("Note:    UIDVALIDITY changed; messages located via X-GM-MSGID.");
            if (breakdown.Count > 0)
            {
                _plainOut.WriteLine("Senders to undo:");
                foreach (var row in breakdown)
                {
                    var sender = DatabaseQuery.SanitizeCompactCell(row.Sender, DatabaseQuery.MaxSenderFieldLength);
                    _plainOut.WriteLine($"  {sender} | {row.MessageCount}");
                }
            }
            _plainOut.WriteLine($"To undo: {preview.ToUndoCount}");
            _plainOut.WriteLine($"Skipped: {skippedText}");
            return;
        }

        if (preview.UidValidityChanged)
            _out.MarkupLine("[yellow]Note:[/]    UIDVALIDITY changed; messages located via X-GM-MSGID.");
        if (breakdown.Count > 0)
        {
            var table = new Table
            {
                Title = new TableTitle("[bold]Senders to undo[/]"),
                Border = SummaryTableBorder(_out),
                UseSafeBorder = true,
                BorderStyle = new Style(Color.Grey)
            };
            table.AddColumn(new TableColumn("Sender"));
            table.AddColumn(new TableColumn("Messages").RightAligned());
            foreach (var row in breakdown)
            {
                table.AddRow(
                    new Markup(EscapeMarkup(row.Sender)),
                    new Markup(Markup.Escape(row.MessageCount.ToString(CultureInfo.InvariantCulture))));
            }
            _out.Write(table);
        }
        WriteSummaryPanel("Preview", Color.SteelBlue,
        [
            ("To undo", $"[bold green]{preview.ToUndoCount}[/]"),
            .. SkippedRows(preview.SkippedByReason)
        ]);
    }

    public void WriteApplyResult(ApplyResult result, TimeSpan elapsed)
    {
        if (_plain)
        {
            _plainOut.WriteLine(SanitizeForTerminal($"Applied label '{result.Label}' to {result.LabelledCount} message(s). Run ID: {result.RunId}"));
            return;
        }

        WriteSummaryPanel("Applied", Color.Green,
        [
            ("Account", EscapeMarkup(result.Account)),
            ("Label", $"[cyan]{EscapeMarkup(result.Label)}[/]"),
            ("Run ID", EscapeMarkup(result.RunId)),
            ("Labelled", $"[bold green]{result.LabelledCount}[/]"),
            .. SkippedRows(result.SkippedByReason),
            ("Elapsed", FormatElapsedCell(elapsed).Trim())
        ]);
    }

    public void WriteUndoResult(UndoResult result, TimeSpan elapsed)
    {
        if (_plain)
        {
            _plainOut.WriteLine(SanitizeForTerminal($"Undo complete for run '{result.RunId}': removed label from {result.TotalUndone} message(s)."));
            return;
        }

        var rows = new List<(string, string)>();
        foreach (var acc in result.Accounts)
        {
            rows.Add(("Account", EscapeMarkup(acc.Account)));
            rows.Add(("Label", $"[cyan]{EscapeMarkup(acc.Label)}[/]"));
            rows.Add(("Run ID", EscapeMarkup(result.RunId)));
            rows.Add(("Removed", $"[bold green]{acc.UndoneCount}[/]"));
            rows.AddRange(SkippedRows(acc.SkippedByReason));
        }
        rows.Add(("Elapsed", FormatElapsedCell(elapsed).Trim()));
        WriteSummaryPanel("Undone", Color.Green, rows);
    }

    public const int MaxDisplayedJunkApprovals = 40;

    public void WriteJunkApprovalPreview(IReadOnlyList<string> junkSenders)
    {
        var shown = Math.Min(MaxDisplayedJunkApprovals, junkSenders.Count);
        var header = $"About to record {junkSenders.Count} human-approved junk sender(s) (bypasses statistical sender checks in --plan):";

        if (_plain)
        {
            _plainOut.WriteLine(header);
            for (int i = 0; i < shown; i++)
                _plainOut.WriteLine($"  {FormatSenderForDisplay(junkSenders[i], DatabaseQuery.MaxSenderFieldLength)}");
            if (junkSenders.Count > shown)
                _plainOut.WriteLine($"  ... and {junkSenders.Count - shown} more sender(s).");
            return;
        }

        _out.MarkupLine($"[yellow]{Markup.Escape(header)}[/]");
        for (int i = 0; i < shown; i++)
            _out.MarkupLine($"  {EscapeMarkup(FormatSenderForDisplay(junkSenders[i], DatabaseQuery.MaxSenderFieldLength))}");
        if (junkSenders.Count > shown)
            _out.MarkupLine($"  [dim]... and {junkSenders.Count - shown} more sender(s).[/]");
    }

    public void WriteRebindPreview(IReadOnlyList<(string Account, string? OldBinding, string NewBinding)> changes)
    {
        var header = $"About to rebind {changes.Count} stored credential(s):";
        if (_plain)
        {
            _plainOut.WriteLine(header);
            foreach (var (account, oldBinding, newBinding) in changes)
                _plainOut.WriteLine(SanitizeForTerminal($"  {account}: {oldBinding ?? "(unbound)"} -> {newBinding}"));
            return;
        }

        _out.MarkupLine($"[yellow]{Markup.Escape(header)}[/]");
        foreach (var (account, oldBinding, newBinding) in changes)
            _out.MarkupLine($"  {EscapeMarkup(account)}: {EscapeMarkup(oldBinding ?? "(unbound)")} -> [cyan]{EscapeMarkup(newBinding)}[/]");
    }

    public void WriteConfirmationPrompt(string expectedToken)
    {
        var clean = SanitizeForTerminal(expectedToken);
        if (_plain)
        {
            _plainOut.Write($"Type '{clean}' to confirm (anything else aborts): ");
            return;
        }

        _out.Markup($"Type [bold yellow]{Markup.Escape(clean)}[/] to confirm (anything else aborts): ");
    }

    // Immutable snapshot swapped atomically on ProgressTask.Tag so the render thread never sees torn state.
    private sealed record ProgressTaskState(
        int Done = 0,
        int Total = 0,
        bool HasCount = false,
        bool Failed = false,
        ProgressStatusKind StatusKind = ProgressStatusKind.Waiting,
        string StatusText = "waiting");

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

    private sealed class FixedDescriptionColumn(int width) : ProgressColumn
    {
        protected override bool NoWrap => true;
        public override int? GetColumnWidth(RenderOptions options) => width;

        public override IRenderable Render(RenderOptions options, ProgressTask task, TimeSpan deltaTime) =>
            new Markup(task.Description) { Overflow = Overflow.Crop };
    }

    private sealed class FixedPercentageColumn(int width) : ProgressColumn
    {
        protected override bool NoWrap => true;
        public override int? GetColumnWidth(RenderOptions options) => width;

        public override IRenderable Render(RenderOptions options, ProgressTask task, TimeSpan deltaTime)
        {
            var pct = task.IsIndeterminate ? 0 : (int)Math.Clamp(Math.Round(task.Percentage), 0, 100);
            var text = $"{pct}%".PadLeft(width);
            var style = pct == 100 && task.Tag is ProgressTaskState { Failed: false }
                ? new Style(Color.Green)
                : new Style(Color.Grey);
            return new Text(text, style);
        }
    }

    private sealed class FixedCountColumn(int width) : ProgressColumn
    {
        protected override bool NoWrap => true;
        public override int? GetColumnWidth(RenderOptions options) => width;

        public override IRenderable Render(RenderOptions options, ProgressTask task, TimeSpan deltaTime)
        {
            if (task.Tag is ProgressTaskState state)
            {
                var text = FormatCounterCell(state.Done, state.Total, state.HasCount, state.Failed, width);
                var style = state.Failed ? new Style(Color.Red) : new Style(Color.Grey);
                return new Text(text, style);
            }

            return new Text("-".PadLeft(width), new Style(Color.Grey));
        }
    }

    private sealed class FixedElapsedColumn(int width) : ProgressColumn
    {
        protected override bool NoWrap => true;
        public override int? GetColumnWidth(RenderOptions options) => width;

        public override IRenderable Render(RenderOptions options, ProgressTask task, TimeSpan deltaTime)
        {
            var text = FormatElapsedCell(task.ElapsedTime, width);
            return new Text(text, new Style(Color.Grey));
        }
    }

    private sealed class FixedStatusColumn(int width) : ProgressColumn
    {
        protected override bool NoWrap => true;
        public override int? GetColumnWidth(RenderOptions options) => width;

        public override IRenderable Render(RenderOptions options, ProgressTask task, TimeSpan deltaTime)
        {
            var state = task.Tag as ProgressTaskState ?? new ProgressTaskState();
            var text = FormatStatusCell(state.StatusKind, state.StatusText, width);
            return new Text(text, new Style(GetStatusColor(state.StatusKind)));
        }
    }

    private sealed class SpectreScanReporter(
        Dictionary<(string Account, string Folder), ProgressTask> tasks,
        Dictionary<string, List<string>> accountFolders) : IScanReporter
    {
        private readonly Lock _sync = new();

        public void ReportStatus(string account, string? folder, string message)
        {
            lock (_sync)
            {
                var targetFolder = folder;
                if (targetFolder is null && accountFolders.TryGetValue(account, out var folders))
                    targetFolder = folders.FirstOrDefault(f => tasks.TryGetValue((account, f), out var t) && !t.IsFinished);

                if (targetFolder is null || !tasks.TryGetValue((account, targetFolder), out var task))
                    return;

                if (!task.IsStarted)
                    task.StartTask();

                var prev = task.Tag as ProgressTaskState ?? new ProgressTaskState();
                task.Tag = prev with
                {
                    StatusKind = ProgressStatusKind.Working,
                    StatusText = NormalizeWorkingStatus(message)
                };
            }
        }

        public void ReportProgress(string account, string folder, int done, int total)
        {
            lock (_sync)
            {
                if (!tasks.TryGetValue((account, folder), out var task))
                    return;

                if (!task.IsStarted)
                    task.StartTask();

                task.Tag = new ProgressTaskState(
                    Done: done,
                    Total: total,
                    HasCount: true,
                    Failed: false,
                    StatusKind: ProgressStatusKind.Working,
                    StatusText: "fetching");

                if (total > 0)
                {
                    task.IsIndeterminate = false;
                    task.MaxValue = total;
                    task.Value = Math.Min(done, total);
                }
            }
        }

        public void ReportFolderFinished(string account, string folder, string? note = null)
        {
            lock (_sync)
            {
                if (!tasks.TryGetValue((account, folder), out var task))
                    return;

                if (!task.IsStarted)
                    task.StartTask();

                var prev = task.Tag as ProgressTaskState ?? new ProgressTaskState();
                var fetchedMessages = prev.HasCount && prev.Total > 0;
                var (statusKind, statusText) = NormalizeFinishedStatus(note, fetchedMessages);

                if (fetchedMessages)
                {
                    task.Tag = new ProgressTaskState(
                        Done: prev.Total,
                        Total: prev.Total,
                        HasCount: true,
                        Failed: false,
                        StatusKind: statusKind,
                        StatusText: statusText);
                    task.IsIndeterminate = false;
                    task.MaxValue = prev.Total;
                    task.Value = prev.Total;
                }
                else
                {
                    task.Tag = new ProgressTaskState(
                        Done: 0,
                        Total: 0,
                        HasCount: true,
                        Failed: false,
                        StatusKind: statusKind,
                        StatusText: statusText);
                    task.IsIndeterminate = false;
                    task.MaxValue = 1;
                    task.Value = 1;
                }

                task.StopTask();
            }
        }

        public void ReportFolderFailed(string account, string folder, Exception exception)
        {
            lock (_sync)
            {
                if (!tasks.TryGetValue((account, folder), out var task))
                    return;

                var prev = task.Tag as ProgressTaskState ?? new ProgressTaskState();
                task.Tag = prev with
                {
                    Failed = true,
                    StatusKind = ProgressStatusKind.Failed,
                    StatusText = "failed"
                };

                task.IsIndeterminate = false;
                task.StopTask();
            }
        }
    }
}

public sealed class PlainScanReporter(TextWriter output) : IScanReporter
{
    private readonly Lock _sync = new();

    private void WriteLine(string line)
    {
        lock (_sync)
            output.WriteLine(line);
    }

    public void ReportStatus(string account, string? folder, string message)
    {
        var scope = folder is null
            ? ConsoleUi.SanitizeForTerminal(account)
            : $"{ConsoleUi.SanitizeForTerminal(account)}/{ConsoleUi.SanitizeForTerminal(folder)}";
        WriteLine($"[{scope}] {ConsoleUi.SanitizeForTerminal(message)}");
    }

    public void ReportProgress(string account, string folder, int done, int total)
    {
        if (done == 0)
            return;
        WriteLine($"[{ConsoleUi.SanitizeForTerminal(account)}/{ConsoleUi.SanitizeForTerminal(folder)}] Progress: {done}/{total}");
    }

    public void ReportFolderFinished(string account, string folder, string? note = null)
    {
        if (string.IsNullOrWhiteSpace(note))
            return;
        WriteLine($"[{ConsoleUi.SanitizeForTerminal(account)}/{ConsoleUi.SanitizeForTerminal(folder)}] {ConsoleUi.SanitizeForTerminal(note)}");
    }

    public void ReportFolderFailed(string account, string folder, Exception exception)
    {
        WriteLine($"[{ConsoleUi.SanitizeForTerminal(account)}/{ConsoleUi.SanitizeForTerminal(folder)}] failed");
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
