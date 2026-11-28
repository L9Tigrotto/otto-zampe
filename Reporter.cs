using System.Text;

namespace OttoZampe;

public sealed record SenderGroup(
    string Sender,
    int Count,
    bool HasListUnsubscribe,
    IReadOnlyList<string> SampleSubjects,
    IReadOnlyList<string> ListIds);

public static class Reporter
{
    public static IReadOnlyList<SenderGroup> GroupBySender(
        IEnumerable<ScannedMessage> messages,
        int maxSampleSubjects = 3)
    {
        return messages
            .GroupBy(
                m => string.IsNullOrWhiteSpace(m.FromAddress)
                    ? "(unknown)"
                    : m.FromAddress.Trim().ToLowerInvariant(),
                StringComparer.Ordinal)
            .Select(group =>
            {
                var ordered = group
                    .OrderByDescending(m => m.Date ?? DateTimeOffset.MinValue)
                    .ThenByDescending(m => m.Uid)
                    .ToList();

                var sampleSubjects = ordered
                    .Select(m => m.Subject?.Trim() ?? "")
                    .Where(s => s.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(maxSampleSubjects)
                    .ToList();

                var listIds = ordered
                    .Select(m => m.ListId?.Trim() ?? "")
                    .Where(s => s.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(2)
                    .ToList();

                return new SenderGroup(
                    Sender: group.Key,
                    Count: ordered.Count,
                    HasListUnsubscribe: ordered.Any(m => !string.IsNullOrWhiteSpace(m.ListUnsubscribe)),
                    SampleSubjects: sampleSubjects,
                    ListIds: listIds);
            })
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.Sender, StringComparer.Ordinal)
            .ToList();
    }

    public static string RenderMarkdown(
        IReadOnlyList<SenderGroup> groups,
        DateTimeOffset generatedAt,
        int totalMessages,
        IReadOnlyList<FolderProgress>? folderProgress = null,
        int skippedConversations = 0)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# OttoZampe Report ({generatedAt:yyyy-MM-dd HH:mm})");
        sb.AppendLine();
        sb.AppendLine($"Messages scanned in this run: {totalMessages} across {groups.Count} sender(s).");
        if (skippedConversations > 0)
            sb.AppendLine($"{skippedConversations} conversation message(s) skipped");

        if (folderProgress is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("## Folder Progress");
            sb.AppendLine();
            foreach (var progress in folderProgress)
            {
                sb.AppendLine($"- [{progress.Account}] scanned {progress.ScannedApprox} of {progress.TotalMessages} ({progress.Folder}) (approx.)");
            }
        }

        sb.AppendLine();

        if (groups.Count == 0)
        {
            sb.AppendLine("No messages scanned in this run.");
            return sb.ToString();
        }

        sb.AppendLine("| Sender | Count | List-Unsubscribe | List-Id | Sample Subjects |");
        sb.AppendLine("| --- | ---: | :---: | --- | --- |");

        foreach (var group in groups)
        {
            var unsub = group.HasListUnsubscribe ? "yes" : "no";
            var listId = group.ListIds.Count > 0
                ? string.Join("; ", group.ListIds.Select(EscapeCell))
                : "";
            var subjects = group.SampleSubjects.Count > 0
                ? string.Join("; ", group.SampleSubjects.Select(EscapeCell))
                : "(no subject)";

            sb.AppendLine($"| {EscapeCell(group.Sender)} | {group.Count} | {unsub} | {listId} | {subjects} |");
        }

        return sb.ToString();
    }

    public static string WriteReport(
        string reportsDir,
        DateTimeOffset generatedAt,
        IReadOnlyList<ScannedMessage> messages,
        IReadOnlyList<FolderProgress>? folderProgress = null,
        int skippedConversations = 0)
    {
        Directory.CreateDirectory(reportsDir);
        var groups = GroupBySender(messages);
        var markdown = RenderMarkdown(groups, generatedAt, messages.Count, folderProgress, skippedConversations);
        var baseName = generatedAt.ToString("yyyy-MM-dd-HHmmss");

        FileStream stream;
        string path;
        for (int suffix = 1; ; suffix++)
        {
            var fileName = suffix == 1 ? $"{baseName}.md" : $"{baseName}-{suffix}.md";
            path = Path.Combine(reportsDir, fileName);
            try
            {
                stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                break;
            }
            catch (IOException) when (File.Exists(path))
            {
            }
        }

        try
        {
            using (stream)
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(markdown);
            }
        }
        catch
        {
            try { File.Delete(path); } catch { }
            throw;
        }

        return path;
    }

    public static string WriteReportAndCommit(
        string reportsDir,
        DateTimeOffset generatedAt,
        IReadOnlyList<ScannedMessage> messages,
        IReadOnlyList<FolderProgress>? folderProgress,
        StateStore state,
        IReadOnlyList<PendingStateUpdate> pendingUpdates,
        int skippedConversations = 0,
        IReadOnlyList<ScannedMessage>? messagesToPersist = null)
    {
        var path = WriteReport(reportsDir, generatedAt, messages, folderProgress, skippedConversations);
        state.ApplyUpdates(pendingUpdates, messagesToPersist ?? messages);
        return path;
    }

    public static string EscapeCell(string value)
    {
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
                case '\\':
                    sb.Append(@"\\");
                    break;
                case '|':
                    sb.Append(@"\|");
                    break;
                case '&':
                    sb.Append("&amp;");
                    break;
                case '<':
                    sb.Append("&lt;");
                    break;
                case '>':
                    sb.Append("&gt;");
                    break;
                case '[':
                case ']':
                case '(':
                case ')':
                case '!':
                case '*':
                case '_':
                case '`':
                    sb.Append('\\').Append(ch);
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }

        return sb.ToString().Trim();
    }
}
