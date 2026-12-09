namespace OttoZampe;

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
            ? TerminalText.SanitizeForTerminal(account)
            : $"{TerminalText.SanitizeForTerminal(account)}/{TerminalText.SanitizeForTerminal(folder)}";
        WriteLine($"[{scope}] {TerminalText.SanitizeForTerminal(message)}");
    }

    public void ReportProgress(string account, string folder, int done, int total)
    {
        if (done == 0)
            return;
        WriteLine($"[{TerminalText.SanitizeForTerminal(account)}/{TerminalText.SanitizeForTerminal(folder)}] Progress: {done}/{total}");
    }

    public void ReportFolderFinished(string account, string folder, string? note = null)
    {
        if (string.IsNullOrWhiteSpace(note))
            return;
        WriteLine($"[{TerminalText.SanitizeForTerminal(account)}/{TerminalText.SanitizeForTerminal(folder)}] {TerminalText.SanitizeForTerminal(note)}");
    }

    public void ReportFolderFailed(string account, string folder, Exception exception)
    {
        WriteLine($"[{TerminalText.SanitizeForTerminal(account)}/{TerminalText.SanitizeForTerminal(folder)}] failed");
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
