using Microsoft.Data.Sqlite;
using OttoZampe;

public static partial class CliDispatcher
{
    private static int RunSchema(DispatchContext ctx)
    {
        ctx.OutWriter.WriteLine(DatabaseQuery.RenderSchema());
        return 0;
    }

    private static int RunSummary(DispatchContext ctx)
    {
        var cli = ctx.Cli;
        var summaryStatePath = ctx.ResolveDbPath();
        if (!TryRequireDatabase(summaryStatePath, msg => ctx.Ui.WriteError(msg)))
            return 1;

        try
        {
            var summaryOptions = new SummaryOptions(
                AccountFilter: cli.AccountFilter,
                Top: cli.Top ?? CliOptions.DefaultEvidenceTop,
                MinCount: cli.MinCount ?? CliOptions.DefaultSummaryMinCount,
                UnsubOnly: cli.UnsubOnly,
                Sort: cli.Sort,
                IncludeConversations: cli.IncludeConversations,
                VerdictFilter: cli.VerdictFilter);
            var summaryResult = DatabaseQuery.LoadSummary(summaryStatePath, summaryOptions);
            var format = cli.Format ?? (ctx.AgentMode ? "compact" : "table");
            switch (format)
            {
                case "compact":
                    ctx.OutWriter.Write(DatabaseQuery.FormatSummaryCompact(summaryResult));
                    break;
                case "json":
                    ctx.OutWriter.WriteLine(DatabaseQuery.FormatSummaryJson(summaryResult));
                    break;
                case "md":
                    ctx.OutWriter.Write(DatabaseQuery.FormatSummaryMarkdown(summaryResult));
                    break;
                default:
                    ctx.Ui.WriteDatabaseSummaryTable(summaryResult);
                    break;
            }
            return 0;
        }
        catch (SqliteException ex)
        {
            ctx.ErrWriter.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError(ex.Message, ex);
            return 1;
        }
    }

    private static int RunEvidence(DispatchContext ctx)
    {
        var cli = ctx.Cli;
        var evidenceStatePath = ctx.ResolveDbPath();
        if (!TryRequireDatabase(evidenceStatePath, msg => ctx.Ui.WriteError(msg)))
            return 1;

        try
        {
            var evidenceOptions = new EvidenceOptions(
                AccountFilter: cli.AccountFilter,
                Top: cli.Top ?? CliOptions.DefaultEvidenceTop,
                Offset: cli.Offset,
                MinCount: cli.MinCount ?? CliOptions.DefaultEvidenceMinCount,
                Unverdicted: cli.Unverdicted,
                VerdictFilter: cli.VerdictFilter);
            var evidenceResult = DatabaseQuery.LoadEvidence(evidenceStatePath, evidenceOptions);
            var format = cli.Format ?? "compact";
            switch (format)
            {
                case "json":
                    ctx.OutWriter.WriteLine(DatabaseQuery.FormatEvidenceJson(evidenceResult));
                    break;
                case "table":
                    ctx.Ui.WriteEvidenceTable(evidenceResult);
                    break;
                default:
                    ctx.OutWriter.Write(DatabaseQuery.FormatEvidenceCompact(evidenceResult));
                    break;
            }
            return 0;
        }
        catch (SqliteException ex)
        {
            ctx.ErrWriter.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            ctx.Ui.WriteError(ex.Message, ex);
            return 1;
        }
    }

    private static int RunQuery(DispatchContext ctx)
    {
        var cli = ctx.Cli;
        var queryStatePath = ctx.ResolveDbPath();
        if (!TryRequireDatabase(queryStatePath, ctx.ErrWriter.WriteLine))
            return 1;

        try
        {
            var queryResult = DatabaseQuery.ExecuteReadOnlyQuery(queryStatePath, cli.Query!, cli.Rows);
            var format = cli.Format ?? "compact";
            switch (format)
            {
                case "json":
                    ctx.OutWriter.WriteLine(DatabaseQuery.FormatQueryJson(queryResult));
                    if (queryResult.TruncatedByOutputLimit)
                        ctx.ErrWriter.WriteLine($"truncated at {DatabaseQuery.MaxQueryOutputChars} chars");
                    else if (queryResult.Truncated)
                        ctx.ErrWriter.WriteLine($"truncated at {queryResult.RowCap} rows");
                    break;
                case "table":
                    ctx.Ui.WriteQueryTable(queryResult);
                    break;
                default:
                    ctx.OutWriter.Write(DatabaseQuery.FormatQueryCompact(queryResult));
                    break;
            }
            return 0;
        }
        catch (SqliteException ex)
        {
            ctx.ErrWriter.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            ctx.ErrWriter.WriteLine(ex.Message);
            return 1;
        }
    }
}
