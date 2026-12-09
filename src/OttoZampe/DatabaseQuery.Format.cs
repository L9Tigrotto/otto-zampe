using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OttoZampe;

public static partial class DatabaseQuery
{
    private sealed record UntrustedJsonEnvelope<T>(
        [property: JsonPropertyName("untrusted_email_data")] bool UntrustedEmailData,
        [property: JsonPropertyName("note")] string Note,
        [property: JsonPropertyName("rows")] IReadOnlyList<T> Rows,
        [property: JsonPropertyName("truncated"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Truncated = false);

    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    public static string FormatEvidenceCompact(EvidenceResult evidence)
    {
        var sb = new StringBuilder();
        sb.AppendLine(TerminalText.UntrustedCompactHeader);
        sb.AppendLine("sender | msgs | accts | dates | uniq_subj | unsub% | conv | imp% | tx | promo | verdict | tx_samples | other_samples");

        foreach (var row in evidence.Senders)
        {
            var sender = TerminalText.SanitizeCompactCell(row.SenderAddress, TerminalText.MaxSenderFieldLength);
            var dates = FormatDateRange(row.FirstDate, row.LastDate);
            var verdictDisplay = FormatVerdictDisplay(row.Verdict, row.ApprovedBy);
            var verdict = verdictDisplay.Length == 0 ? "-" : TerminalText.SanitizeCompactCell(verdictDisplay);
            var txSamples = row.SampleTransactionalSubjects.Count > 0
                ? string.Join(" ; ", row.SampleTransactionalSubjects.Select(s => TerminalText.SanitizeCompactCell(s, EvidenceSubjectMaxLength)))
                : "-";
            var otherSamples = row.SampleOtherSubjects.Count > 0
                ? string.Join(" ; ", row.SampleOtherSubjects.Select(s => TerminalText.SanitizeCompactCell(s, EvidenceSubjectMaxLength)))
                : "-";

            sb.AppendLine(
                $"{sender} | {row.Count} | {row.AccountCount} | {dates} | {row.DistinctSubjectCount} | {row.UnsubscribePercent}% | {row.ConversationCount} | {row.ImportantLabelPercent}% | {row.TransactionalCount} | {row.PromotionalCount} | {verdict} | {txSamples} | {otherSamples}");
        }

        if (evidence.Senders.Count > 0)
            sb.AppendLine();

        sb.AppendLine($"Showing {evidence.Senders.Count} of {evidence.TotalMatchingSenders} matching senders (offset {evidence.Offset}, top {evidence.Top}, min_count {evidence.MinCount})");
        return sb.ToString();
    }

    public static string FormatEvidenceJson(EvidenceResult evidence)
    {
        var envelope = new UntrustedJsonEnvelope<SenderEvidenceRow>(
            UntrustedEmailData: true,
            Note: TerminalText.UntrustedJsonNote,
            Rows: evidence.Senders);
        return JsonSerializer.Serialize(envelope, PrettyJsonOptions);
    }

    public static string FormatDateRange(string? firstDate, string? lastDate)
    {
        var first = FormatShortDate(firstDate);
        var last = FormatShortDate(lastDate);
        if (first.Length == 0 && last.Length == 0)
            return "-";
        if (first == last)
            return first;
        return $"{first}..{last}";
    }

    public static string FormatShortDate(string? isoDate)
    {
        if (string.IsNullOrWhiteSpace(isoDate))
            return "";
        return isoDate.Length >= 10 ? isoDate[..10] : isoDate;
    }

    public static string FormatVerdictDisplay(string? verdict, string? approvedBy)
    {
        if (string.IsNullOrWhiteSpace(verdict))
            return "";

        var clean = TerminalText.SanitizeForTerminal(verdict);
        if (clean.Length == 0)
            return "";

        return string.Equals(approvedBy, "human", StringComparison.OrdinalIgnoreCase)
            ? clean
            : $"{clean}(agent)";
    }

    public static string FormatSummaryCompact(SummaryResult summary)
    {
        var sb = new StringBuilder();
        sb.AppendLine(TerminalText.UntrustedCompactHeader);
        foreach (var row in summary.Senders)
        {
            var sender = TerminalText.SanitizeCompactCell(row.Sender, TerminalText.MaxSenderFieldLength);
            var unsub = row.HasListUnsubscribe ? "yes" : "no";
            var accounts = TerminalText.SanitizeCompactCell(string.Join(",", row.Accounts));
            var dates = FormatDateRange(row.FirstDate, row.LastDate);
            var labels = row.TopLabels.Count > 0
                ? TerminalText.SanitizeCompactCell(string.Join(",", row.TopLabels.Take(SummaryMaxTopLabels).Select(l => TerminalText.Truncate(l, MaxLabelLength))))
                : "-";
            var verdictDisplay = FormatVerdictDisplay(row.Verdict, row.ApprovedBy);
            var verdict = verdictDisplay.Length == 0 ? "-" : TerminalText.SanitizeCompactCell(verdictDisplay);
            var subject1 = row.SampleSubjects.Count > 0
                ? TerminalText.SanitizeCompactCell(row.SampleSubjects[0], SummarySubjectMaxLength)
                : "-";

            sb.AppendLine($"{sender} | {row.Count} | {unsub} | {accounts} | {dates} | {labels} | {verdict} | {subject1}");
        }

        if (summary.Senders.Count > 0)
            sb.AppendLine();

        var accountParts = summary.AccountTotals.Count > 0
            ? string.Join(", ", summary.AccountTotals.Select(a => $"{TerminalText.SanitizeCompactCell(a.Account)}={a.IncludedMessages}"))
            : "none";
        sb.AppendLine($"Accounts: {accountParts} (total {summary.TotalIncludedMessages}, showing {summary.Senders.Count} of {summary.TotalMatchingSenders} senders)");
        sb.AppendLine($"Conversations skipped: {summary.SkippedConversations}");

        if (summary.LabelsSeen.Count > 0)
        {
            var labelParts = string.Join(", ", summary.LabelsSeen
                .Take(SummaryMaxLabelsSeen)
                .Select(l => $"{TerminalText.SanitizeCompactCell(l.Label, MaxLabelLength)}={l.Messages}"));
            sb.AppendLine($"Labels seen: {labelParts}");
        }

        return sb.ToString();
    }

    public static string FormatSummaryJson(SummaryResult summary)
    {
        var envelope = new UntrustedJsonEnvelope<SenderAggregateRow>(
            UntrustedEmailData: true,
            Note: TerminalText.UntrustedJsonNote,
            Rows: summary.Senders);
        return JsonSerializer.Serialize(envelope, PrettyJsonOptions);
    }

    public static string FormatSummaryMarkdown(SummaryResult summary)
    {
        var sb = new StringBuilder();
        sb.AppendLine(TerminalText.UntrustedCompactHeader);
        sb.AppendLine();
        sb.AppendLine("# OttoZampe All-Time Summary");
        sb.AppendLine();

        if (summary.AccountTotals.Count > 0)
        {
            sb.AppendLine("## Account Totals");
            sb.AppendLine();
            foreach (var acc in summary.AccountTotals)
            {
                sb.AppendLine($"- {Reporter.EscapeCell(acc.Account)}: {acc.IncludedMessages} message(s) ({acc.TotalMessages} total, {acc.SkippedConversations} conversation(s) skipped)");
            }
            sb.AppendLine();
        }

        sb.AppendLine($"Messages included: {summary.TotalIncludedMessages} across {summary.TotalMatchingSenders} matching sender(s) (showing {summary.Senders.Count}).");
        sb.AppendLine($"Conversations skipped: {summary.SkippedConversations}");
        sb.AppendLine();

        if (summary.Senders.Count == 0)
        {
            sb.AppendLine("No matching senders.");
        }
        else
        {
            sb.AppendLine("| Sender | Count | Unsub | Accounts | Dates | Labels | Verdict | Sample Subjects |");
            sb.AppendLine("| --- | ---: | :---: | --- | --- | --- | :---: | --- |");

            foreach (var row in summary.Senders)
            {
                var unsub = row.HasListUnsubscribe ? "yes" : "no";
                var accounts = string.Join(", ", row.Accounts.Select(Reporter.EscapeCell));
                var dates = Reporter.EscapeCell(FormatDateRange(row.FirstDate, row.LastDate));
                var labels = row.TopLabels.Count > 0
                    ? string.Join(", ", row.TopLabels.Select(Reporter.EscapeCell))
                    : "";
                var verdictDisplay = FormatVerdictDisplay(row.Verdict, row.ApprovedBy);
                var verdict = verdictDisplay.Length == 0 ? "" : Reporter.EscapeCell(verdictDisplay);
                var subjects = row.SampleSubjects.Count > 0
                    ? string.Join("; ", row.SampleSubjects.Select(Reporter.EscapeCell))
                    : "(no subject)";

                sb.AppendLine($"| {Reporter.EscapeCell(row.Sender)} | {row.Count} | {unsub} | {accounts} | {dates} | {labels} | {verdict} | {subjects} |");
            }
        }

        if (summary.LabelsSeen.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Labels Seen");
            sb.AppendLine();
            sb.AppendLine("| Label | Messages |");
            sb.AppendLine("| --- | ---: |");
            foreach (var label in summary.LabelsSeen)
            {
                sb.AppendLine($"| {Reporter.EscapeCell(label.Label)} | {label.Messages} |");
            }
        }

        return sb.ToString();
    }

    public static string FormatCellValue(object? value) => value switch
    {
        null => "",
        IFormattable f => TerminalText.Truncate(TerminalText.SanitizeForTerminal(f.ToString(null, CultureInfo.InvariantCulture)), MaxCellLength),
        _ => TerminalText.Truncate(TerminalText.SanitizeForTerminal(value.ToString()), MaxCellLength)
    };

    public static string FormatQueryCompact(QueryResult result)
    {
        const int truncationFooterReserve = 64;
        var sb = new StringBuilder();
        sb.AppendLine(TerminalText.UntrustedCompactHeader);
        if (result.Columns.Count > 0)
            sb.AppendLine(string.Join(" | ", result.Columns.Select(c => TerminalText.SanitizeCompactCell(c, MaxCellLength))));

        bool hitCharLimit = result.TruncatedByOutputLimit;
        foreach (var row in result.Rows)
        {
            var cells = row.Select((v, idx) =>
            {
                var maxLen = idx < result.Columns.Count ? GetColumnMaxLength(result.Columns[idx]) : MaxCellLength;
                return TerminalText.SanitizeCompactCell(FormatCellValue(v), maxLen);
            });
            var line = string.Join(" | ", cells);
            if (sb.Length + line.Length + Environment.NewLine.Length + truncationFooterReserve > MaxQueryOutputChars)
            {
                hitCharLimit = true;
                break;
            }

            sb.AppendLine(line);
        }

        if (hitCharLimit)
            sb.AppendLine($"truncated at {MaxQueryOutputChars} chars");
        else if (result.Truncated)
            sb.AppendLine($"truncated at {result.RowCap} rows");

        return sb.ToString();
    }

    public static string FormatQueryJson(QueryResult result)
    {
        var objects = new List<Dictionary<string, object?>>(result.Rows.Count);
        foreach (var row in result.Rows)
        {
            var obj = new Dictionary<string, object?>(result.Columns.Count, StringComparer.Ordinal);
            for (int c = 0; c < result.Columns.Count; c++)
            {
                var key = TerminalText.Truncate(TerminalText.SanitizeForTerminal(result.Columns[c]), MaxCellLength);
                if (obj.ContainsKey(key))
                    key = $"{key}_{c}";
                var maxLen = GetColumnMaxLength(result.Columns[c]);
                obj[key] = row[c] switch
                {
                    string s => TerminalText.Truncate(TerminalText.SanitizeForTerminal(s), maxLen),
                    double d when !double.IsFinite(d) => d.ToString(CultureInfo.InvariantCulture),
                    float f when !float.IsFinite(f) => f.ToString(CultureInfo.InvariantCulture),
                    _ => row[c]
                };
            }
            objects.Add(obj);
        }

        var json = SerializeQueryEnvelope(objects, result.Truncated);
        if (json.Length <= MaxQueryOutputChars)
            return json;

        // Binary search the maximum row prefix that stays within MaxQueryOutputChars.
        int lo = 0;
        int hi = objects.Count;
        string best = SerializeQueryEnvelope([], truncated: true);
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            var candidate = SerializeQueryEnvelope(objects.GetRange(0, mid), truncated: true);
            if (candidate.Length <= MaxQueryOutputChars)
            {
                best = candidate;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best;
    }

    private static string SerializeQueryEnvelope(IReadOnlyList<Dictionary<string, object?>> rows, bool truncated) =>
        JsonSerializer.Serialize(
            new UntrustedJsonEnvelope<Dictionary<string, object?>>(
                UntrustedEmailData: true,
                Note: TerminalText.UntrustedJsonNote,
                Rows: rows,
                Truncated: truncated),
            PrettyJsonOptions);
}
