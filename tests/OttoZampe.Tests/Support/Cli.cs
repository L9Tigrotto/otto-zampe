using OttoZampe;

namespace OttoZampe.Tests;

internal static class Cli
{
    public static async Task<(int Code, string Out, string Err)> RunAsync(
        string[] args,
        Func<string, string?>? env = null,
        bool isInputRedirected = true,
        bool isOutputRedirected = true,
        string? defaultAgentDir = null,
        ICredentialStore? credentialStore = null,
        Func<DateTimeOffset>? clock = null,
        string? stdin = null,
        TextReader? stdinReader = null,
        Func<AccountConfig, string, IMessageLabeler>? labelerFactory = null,
        TimeSpan? batchDelay = null,
        ConsoleUi? consoleUi = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null)
    {
        var outWriter = stdout ?? new StringWriter();
        var errWriter = stderr ?? new StringWriter();
        var reader = stdinReader ?? (stdin is null ? null : new StringReader(stdin));
        var code = await CliDispatcher.RunAsync(
            args,
            outWriter,
            errWriter,
            env ?? (_ => null),
            isInputRedirected: isInputRedirected,
            defaultAgentDir: defaultAgentDir,
            credentialStore: credentialStore,
            clock: clock,
            isOutputRedirected: isOutputRedirected,
            stdin: reader,
            labelerFactory: labelerFactory,
            batchDelay: batchDelay ?? TimeSpan.Zero,
            consoleUi: consoleUi);
        return (code, outWriter.ToString() ?? "", errWriter.ToString() ?? "");
    }
}
