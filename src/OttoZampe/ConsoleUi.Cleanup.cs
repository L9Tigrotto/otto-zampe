using System.Globalization;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace OttoZampe;

public sealed partial class ConsoleUi
{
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
                    _plainOut.WriteLine($"  line {r.LineNumber}: {TerminalText.SanitizeForTerminal(r.Reason)}");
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

        _out.MarkupLine($"[dim]{Markup.Escape(TerminalText.UntrustedCompactHeader)}[/]");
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
                        ? EscapeMarkup(TerminalText.Truncate(s.SampleSubjects[0], 60))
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

        var cleanCreated = TerminalText.SanitizeForTerminal(createdAt);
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
            _plainOut.WriteLine($"Account:  {TerminalText.SanitizeForTerminal(preview.Account)}");
            _plainOut.WriteLine($"Folder:   {TerminalText.SanitizeForTerminal(preview.Folder)}");
            _plainOut.WriteLine($"Plan ID:  {TerminalText.SanitizeForTerminal(preview.PlanId)}");
            _plainOut.WriteLine($"Plan age: {planAgeText}");
            _plainOut.WriteLine($"Label:    {TerminalText.SanitizeForTerminal(preview.Label)}");
            if (breakdown.Count > 0)
            {
                _plainOut.WriteLine("Senders to label:");
                foreach (var row in breakdown)
                {
                    var sender = TerminalText.SanitizeCompactCell(row.Sender, TerminalText.MaxSenderFieldLength);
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
            ("Account", EscapeMarkup(preview.Account)),
            ("Label", $"[cyan]{EscapeMarkup(preview.Label)}[/]"),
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
            _plainOut.WriteLine($"Account: {TerminalText.SanitizeForTerminal(preview.Account)}");
            _plainOut.WriteLine($"Folder:  {TerminalText.SanitizeForTerminal(preview.Folder)}");
            _plainOut.WriteLine($"Run ID:  {TerminalText.SanitizeForTerminal(preview.RunId)}");
            _plainOut.WriteLine($"Label:   {TerminalText.SanitizeForTerminal(preview.Label)}");
            if (preview.UidValidityChanged)
                _plainOut.WriteLine("Note:    UIDVALIDITY changed; messages located via X-GM-MSGID.");
            if (breakdown.Count > 0)
            {
                _plainOut.WriteLine("Senders to undo:");
                foreach (var row in breakdown)
                {
                    var sender = TerminalText.SanitizeCompactCell(row.Sender, TerminalText.MaxSenderFieldLength);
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
            ("Account", EscapeMarkup(preview.Account)),
            ("Label", $"[cyan]{EscapeMarkup(preview.Label)}[/]"),
            ("To undo", $"[bold green]{preview.ToUndoCount}[/]"),
            .. SkippedRows(preview.SkippedByReason)
        ]);
    }

    public void WriteApplyResult(ApplyResult result, TimeSpan elapsed)
    {
        if (_plain)
        {
            _plainOut.WriteLine(TerminalText.SanitizeForTerminal($"Applied label '{result.Label}' to {result.LabelledCount} message(s). Run ID: {result.RunId}"));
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
            _plainOut.WriteLine(TerminalText.SanitizeForTerminal($"Undo complete for run '{result.RunId}': removed label from {result.TotalUndone} message(s)."));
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
                _plainOut.WriteLine($"  {TerminalText.FormatSenderForDisplay(junkSenders[i], TerminalText.MaxSenderFieldLength)}");
            if (junkSenders.Count > shown)
                _plainOut.WriteLine($"  ... and {junkSenders.Count - shown} more sender(s).");
            return;
        }

        _out.MarkupLine($"[yellow]{Markup.Escape(header)}[/]");
        for (int i = 0; i < shown; i++)
            _out.MarkupLine($"  {EscapeMarkup(TerminalText.FormatSenderForDisplay(junkSenders[i], TerminalText.MaxSenderFieldLength))}");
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
                _plainOut.WriteLine(TerminalText.SanitizeForTerminal($"  {account}: {oldBinding ?? "(unbound)"} -> {newBinding}"));
            return;
        }

        _out.MarkupLine($"[yellow]{Markup.Escape(header)}[/]");
        foreach (var (account, oldBinding, newBinding) in changes)
            _out.MarkupLine($"  {EscapeMarkup(account)}: {EscapeMarkup(oldBinding ?? "(unbound)")} -> [cyan]{EscapeMarkup(newBinding)}[/]");
    }

    public void WriteConfirmationPrompt(string expectedToken)
    {
        var clean = TerminalText.SanitizeForTerminal(expectedToken);
        if (_plain)
        {
            _plainOut.Write($"Type '{clean}' to confirm (anything else aborts): ");
            return;
        }

        _out.Markup($"Type [bold yellow]{Markup.Escape(clean)}[/] to confirm (anything else aborts): ");
    }
}
