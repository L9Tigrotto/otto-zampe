using System.Globalization;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace OttoZampe;

public sealed partial class ConsoleUi
{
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
            _plainOut.WriteLine(TerminalText.UntrustedCompactHeader);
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
                    var sender = TerminalText.SanitizeCompactCell(row.Sender);
                    var subject = TerminalText.SanitizeCompactCell(row.SampleSubject);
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

        _out.MarkupLine($"[dim]{Markup.Escape(TerminalText.UntrustedCompactHeader)}[/]");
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
        var cleanPath = TerminalText.SanitizeForTerminal(reportPath);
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
            _plainOut.WriteLine(TerminalText.UntrustedCompactHeader);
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
                    var accounts = TerminalText.SanitizeCompactCell(string.Join(", ", row.Accounts));
                    var dates = DatabaseQuery.FormatDateRange(row.FirstDate, row.LastDate);
                    var labels = row.TopLabels.Count > 0 ? TerminalText.SanitizeCompactCell(string.Join(", ", row.TopLabels)) : "-";
                    var verdictDisplay = DatabaseQuery.FormatVerdictDisplay(row.Verdict, row.ApprovedBy);
                    var verdict = verdictDisplay.Length == 0 ? "-" : TerminalText.SanitizeCompactCell(verdictDisplay);
                    var subjects = row.SampleSubjects.Count > 0
                        ? TerminalText.SanitizeCompactCell(string.Join("; ", row.SampleSubjects))
                        : "(no subject)";
                    _plainOut.WriteLine($"  {row.Count,6} | unsub:{unsub,-3} | {verdict,-6} | {TerminalText.SanitizeCompactCell(row.Sender)} | {accounts} | {dates} | {labels} | {subjects}");
                }
            }

            foreach (var acc in summary.AccountTotals)
            {
                _plainOut.WriteLine($"Account {TerminalText.SanitizeForTerminal(acc.Account)}: {acc.IncludedMessages} message(s) ({acc.TotalMessages} total, {acc.SkippedConversations} conversation(s) skipped)");
            }

            _plainOut.WriteLine($"Totals: {summary.TotalIncludedMessages} message(s) across {summary.TotalMatchingSenders} matching sender(s); {summary.SkippedConversations} conversation(s) skipped.");

            if (summary.LabelsSeen.Count > 0)
            {
                _plainOut.WriteLine("Labels seen:");
                foreach (var label in summary.LabelsSeen)
                    _plainOut.WriteLine($"  {label.Messages,6} | {TerminalText.SanitizeCompactCell(label.Label)}");
            }
            return;
        }

        _out.MarkupLine($"[dim]{Markup.Escape(TerminalText.UntrustedCompactHeader)}[/]");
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

        _out.MarkupLine($"[dim]{Markup.Escape(TerminalText.UntrustedCompactHeader)}[/]");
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

        _out.MarkupLine($"[dim]{Markup.Escape(TerminalText.UntrustedCompactHeader)}[/]");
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
}
