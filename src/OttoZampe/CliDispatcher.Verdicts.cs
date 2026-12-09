using OttoZampe;

public static partial class CliDispatcher
{
    private static int RunSetVerdict(DispatchContext ctx)
    {
        var cli = ctx.Cli;
        if (ctx.InputRedirected || ctx.OutputRedirected)
        {
            ctx.Ui.WriteError("Interactive terminal required for --set-verdict (stdin and stdout must not be redirected).");
            return 1;
        }

        var verdictStatePath = ctx.ResolveDbPath();
        if (!TryRequireDatabase(verdictStatePath, msg => ctx.Ui.WriteError(msg)))
            return 1;

        try
        {
            using var verdictStore = OpenStore(verdictStatePath, ctx.Ui.WriteInfo);

            var (normalizedAddress, normalizedVerdict) = verdictStore.ValidateSetVerdict(
                cli.SetVerdictAddress!,
                cli.SetVerdictValue ?? "",
                force: cli.Force,
                allowForceHint: true);

            if (string.Equals(normalizedVerdict, "junk", StringComparison.Ordinal))
            {
                ctx.Ui.WriteJunkApprovalPreview([normalizedAddress]);
                if (!ConfirmTyped(ctx.Ui, ctx.InReader, "APPROVE 1"))
                    return 1;
            }

            var record = verdictStore.SetVerdict(
                normalizedAddress,
                normalizedVerdict,
                cli.Note,
                source: "cli",
                force: cli.Force,
                allowForceHint: true);
            var echoNote = record.Note is null ? null : TerminalText.Truncate(record.Note, StateStore.MaxVerdictEchoNoteLength);
            var noteSuffix = echoNote is null ? "" : $" ({echoNote})";
            ctx.Ui.WriteSuccess($"Verdict set: {record.SenderAddress} -> {record.Verdict}{noteSuffix}");
            return 0;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError(ex.Message, ex);
            return 1;
        }
    }

    private static int RunImportVerdicts(DispatchContext ctx)
    {
        var cli = ctx.Cli;
        if (cli.Approve && (ctx.InputRedirected || ctx.OutputRedirected))
        {
            ctx.Ui.WriteError("Interactive terminal required for --import-verdicts --approve (stdin and stdout must not be redirected).");
            return 1;
        }

        var importStatePath = ctx.ResolveDbPath();
        if (!TryRequireDatabase(importStatePath, msg => ctx.Ui.WriteError(msg)))
            return 1;

        try
        {
            var parsedRows = VerdictImporter.ParseFile(cli.ImportVerdictsPath!);
            using var importStore = OpenStore(importStatePath, ctx.Ui.WriteInfo);

            IReadOnlyList<string>? confirmedJunk = null;
            if (cli.Approve && !cli.DryRun)
            {
                var preview = importStore.ImportVerdicts(
                    parsedRows,
                    approve: true,
                    overwriteHuman: cli.OverwriteHuman,
                    force: cli.Force,
                    dryRun: true);
                var junkToApprove = preview.ApprovedJunkSenders ?? [];
                confirmedJunk = junkToApprove;
                if (junkToApprove.Count > 0)
                {
                    ctx.Ui.WriteJunkApprovalPreview(junkToApprove);
                    if (!ConfirmTyped(ctx.Ui, ctx.InReader, $"APPROVE {junkToApprove.Count}"))
                        return 1;
                }
            }

            var result = importStore.ImportVerdicts(
                parsedRows,
                approve: cli.Approve,
                overwriteHuman: cli.OverwriteHuman,
                force: cli.Force,
                dryRun: cli.DryRun,
                confirmedJunkSenders: confirmedJunk);
            ctx.Ui.WriteVerdictImportSummary(result);
            return 0;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError(ex.Message, ex);
            return 1;
        }
    }
}
