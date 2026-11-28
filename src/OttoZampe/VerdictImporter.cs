using System.Text;

namespace OttoZampe;

public sealed record VerdictCsvRow(
    int LineNumber,
    string RawSender,
    string RawVerdict,
    string RawNote,
    string? ParseError = null);

public sealed record VerdictImportRejection(int LineNumber, string Reason);

public sealed record VerdictImportResult(
    int ImportedCount,
    int KeepCount,
    int JunkCount,
    int MixedCount,
    int UnsureCount,
    int SkippedHumanApprovedCount,
    IReadOnlyList<VerdictImportRejection> Rejected,
    bool Approved,
    bool DryRun,
    bool OverwriteHuman,
    int DuplicateCount = 0,
    IReadOnlyList<string>? ApprovedJunkSenders = null);

public static class VerdictImporter
{
    public const int MaxFileBytes = 1024 * 1024; // 1 MB
    public const int MaxDataRows = 5000;
    public const int MaxDisplayedRejections = 20;

    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static IReadOnlyList<VerdictCsvRow> ParseFile(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"CSV file not found: {path}", path);

        var info = new FileInfo(path);
        if (info.Length > MaxFileBytes)
            throw new InvalidOperationException($"CSV file exceeds maximum size of 1 MB ({MaxFileBytes} bytes).");

        // Bounded read prevents memory blowup if the file grows while being read.
        using var stream = File.OpenRead(path);
        using var buffer = new MemoryStream((int)Math.Min(info.Length, MaxFileBytes));
        var chunk = new byte[8192];
        int totalRead = 0;
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            totalRead += read;
            if (totalRead > MaxFileBytes)
                throw new InvalidOperationException($"CSV file exceeds maximum size of 1 MB ({MaxFileBytes} bytes).");
            buffer.Write(chunk, 0, read);
        }

        var bytes = buffer.ToArray();
        int offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;

        string text;
        try
        {
            text = StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidOperationException("CSV file is not valid UTF-8.", ex);
        }

        return ParseText(text);
    }

    public static IReadOnlyList<VerdictCsvRow> ParseText(string text)
    {
        if (text.Length > 0 && text[0] == '\uFEFF')
            text = text[1..];

        var rows = new List<VerdictCsvRow>();
        bool headerSeen = false;
        int dataRows = 0;
        int i = 0;
        int line = 1;

        while (i < text.Length)
        {
            // Skip blank lines and comment lines starting with '#'.
            if (TrySkipBlankOrCommentLine(text, ref i, ref line))
                continue;

            int recordLine = line;
            var (fields, parseError) = ReadRecord(text, ref i, ref line);

            if (!headerSeen)
            {
                if (parseError is not null
                    || fields.Count != 3
                    || !string.Equals(fields[0].Trim(), "sender_address", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(fields[1].Trim(), "verdict", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(fields[2].Trim(), "note", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        "Invalid CSV header. Expected: sender_address,verdict,note");
                }

                headerSeen = true;
                continue;
            }

            dataRows++;
            if (dataRows > MaxDataRows)
                throw new InvalidOperationException($"CSV exceeds maximum of {MaxDataRows} data rows.");

            if (parseError is not null)
            {
                rows.Add(new VerdictCsvRow(recordLine, "", "", "", parseError));
            }
            else if (fields.Count != 3)
            {
                rows.Add(new VerdictCsvRow(
                    recordLine,
                    "",
                    "",
                    "",
                    $"expected 3 columns, got {fields.Count}"));
            }
            else
            {
                rows.Add(new VerdictCsvRow(recordLine, fields[0], fields[1], fields[2]));
            }
        }

        if (!headerSeen)
            throw new InvalidOperationException("CSV header missing. Expected: sender_address,verdict,note");

        return rows;
    }

    private static bool TrySkipBlankOrCommentLine(string text, ref int i, ref int line)
    {
        int scan = i;
        while (scan < text.Length && text[scan] is ' ' or '\t')
            scan++;

        bool isBlank = scan >= text.Length || text[scan] is '\r' or '\n';
        bool isComment = !isBlank && text[scan] == '#';
        if (!isBlank && !isComment)
            return false;

        while (scan < text.Length && text[scan] is not ('\r' or '\n'))
            scan++;

        ConsumeNewLine(text, ref scan, ref line);
        i = scan;
        return true;
    }

    private static (List<string> Fields, string? Error) ReadRecord(string text, ref int i, ref int line)
    {
        var fields = new List<string>(3);
        string? error = null;

        while (true)
        {
            if (i < text.Length && text[i] == '"')
            {
                int fieldStartIndex = i;
                int fieldStartLine = line;
                i++; // Opening quote
                var sb = new StringBuilder();
                bool closed = false;

                while (i < text.Length)
                {
                    char ch = text[i];
                    if (ch == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        {
                            sb.Append('"');
                            i += 2;
                        }
                        else
                        {
                            i++;
                            closed = true;
                            break;
                        }
                    }
                    else if (ch == '\r')
                    {
                        sb.Append('\r');
                        i++;
                        if (i < text.Length && text[i] == '\n')
                        {
                            sb.Append('\n');
                            i++;
                        }
                        line++;
                    }
                    else if (ch == '\n')
                    {
                        sb.Append('\n');
                        i++;
                        line++;
                    }
                    else
                    {
                        sb.Append(ch);
                        i++;
                    }
                }

                if (!closed)
                {
                    // Rewind so an unterminated quote rejects only this logical record without swallowing the rest of the file.
                    i = fieldStartIndex;
                    line = fieldStartLine;
                    while (i < text.Length && text[i] is not ('\r' or '\n'))
                        i++;
                    ConsumeNewLine(text, ref i, ref line);
                    error = "unterminated quoted field";
                    break;
                }

                // Skip optional spaces/tabs before delimiter or end of line.
                while (i < text.Length && text[i] is ' ' or '\t')
                    i++;

                if (i < text.Length && text[i] is not (',' or '\r' or '\n'))
                {
                    error = "unexpected characters after closing quote";
                    while (i < text.Length && text[i] is not ('\r' or '\n'))
                        i++;
                    ConsumeNewLine(text, ref i, ref line);
                    break;
                }

                fields.Add(sb.ToString());
            }
            else
            {
                int start = i;
                while (i < text.Length && text[i] is not (',' or '\r' or '\n'))
                    i++;
                fields.Add(text[start..i]);
            }

            if (i < text.Length && text[i] == ',')
            {
                i++;
                continue;
            }

            ConsumeNewLine(text, ref i, ref line);
            break;
        }

        return (fields, error);
    }

    private static void ConsumeNewLine(string text, ref int i, ref int line)
    {
        if (i >= text.Length)
            return;

        if (text[i] == '\r')
        {
            i++;
            if (i < text.Length && text[i] == '\n')
                i++;
            line++;
        }
        else if (text[i] == '\n')
        {
            i++;
            line++;
        }
    }
}
