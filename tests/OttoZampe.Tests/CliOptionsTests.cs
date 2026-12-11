using OttoZampe;

namespace OttoZampe.Tests;

public class CliOptionsTests
{
    [Fact]
    public void CliOptions_ParallelParsing_HandlesDefaultCapOneExplicitAndInvalid()
    {
        // Default: null -> resolves to account count capped at 6, minimum 1.
        var defaultCli = CliOptions.Parse([]);
        Assert.Null(defaultCli.Error);
        Assert.Null(defaultCli.Parallel);
        Assert.Equal(1, CliOptions.ResolveParallelism(defaultCli.Parallel, accountCount: 0));
        Assert.Equal(1, CliOptions.ResolveParallelism(defaultCli.Parallel, accountCount: 1));
        Assert.Equal(3, CliOptions.ResolveParallelism(defaultCli.Parallel, accountCount: 3));
        Assert.Equal(6, CliOptions.ResolveParallelism(defaultCli.Parallel, accountCount: 6));
        Assert.Equal(6, CliOptions.ResolveParallelism(defaultCli.Parallel, accountCount: 10));

        // Explicit 1 (sequential) and explicit N.
        var seqCli = CliOptions.Parse(["--parallel", "1"]);
        Assert.Null(seqCli.Error);
        Assert.Equal(1, seqCli.Parallel);
        Assert.Equal(1, CliOptions.ResolveParallelism(seqCli.Parallel, accountCount: 5));

        var explicitCli = CliOptions.Parse(["--parallel", "8"]);
        Assert.Null(explicitCli.Error);
        Assert.Equal(8, explicitCli.Parallel);
        Assert.Equal(8, CliOptions.ResolveParallelism(explicitCli.Parallel, accountCount: 10));

        // Invalid values.
        Assert.NotNull(CliOptions.Parse(["--parallel", "0"]).Error);
        Assert.NotNull(CliOptions.Parse(["--parallel", "-2"]).Error);
        Assert.NotNull(CliOptions.Parse(["--parallel", "abc"]).Error);
        Assert.NotNull(CliOptions.Parse(["--parallel"]).Error);
        Assert.Throws<ArgumentOutOfRangeException>(() => CliOptions.ResolveParallelism(0, accountCount: 3));
    }

    [Fact]
    public void CliOptions_ParsesListFoldersAccountAndIncludeConversations()
    {
        var list = CliOptions.Parse(["--list-folders", "--config", "my.json", "--account", "personal", "--parallel", "2", "--plain"]);
        Assert.Null(list.Error);
        Assert.True(list.ListFolders);
        Assert.Equal("my.json", list.ConfigPath);
        Assert.Equal("personal", list.AccountFilter);
        Assert.Equal(2, list.Parallel);
        Assert.True(list.Plain);

        var inc = CliOptions.Parse(["--include-conversations"]);
        Assert.Null(inc.Error);
        Assert.True(inc.IncludeConversations);

        Assert.NotNull(CliOptions.Parse(["--account"]).Error);
        Assert.NotNull(CliOptions.Parse(["--account", "--plain"]).Error);
    }

    [Fact]
    public void CliOptions_InlineKeyValue_WorksForEveryValueFlagAndRejectsStateAndBooleanInline()
    {
        var scan = CliOptions.Parse([
            "--config=my.json", "--account=main", "--limit=100",
            "--backfill-size=500", "--parallel=3", "--min-age-days=45",
            "--top=25", "--offset=10", "--min-count=4",
            "--sort=recent", "--format=json", "--verdict=none",
            "--rows=50"
        ]);
        Assert.Null(scan.Error);
        Assert.Equal("my.json", scan.ConfigPath);
        Assert.Equal("main", scan.AccountFilter);
        Assert.Equal(100, scan.Limit);
        Assert.Equal(500, scan.BackfillSize);
        Assert.Equal(3, scan.Parallel);
        Assert.Equal(45, scan.MinAgeDays);
        Assert.Equal(25, scan.Top);
        Assert.Equal(10, scan.Offset);
        Assert.Equal(4, scan.MinCount);
        Assert.Equal("recent", scan.Sort);
        Assert.Equal("json", scan.Format);
        Assert.Equal("none", scan.VerdictFilter);
        Assert.Equal(50, scan.Rows);

        var setPwd = CliOptions.Parse(["--set-password=main"]);
        Assert.Null(setPwd.Error);
        Assert.Equal("main", setPwd.SetPasswordAccount);

        var delPwd = CliOptions.Parse(["--delete-password=main"]);
        Assert.Null(delPwd.Error);
        Assert.Equal("main", delPwd.DeletePasswordAccount);

        var setVerdict = CliOptions.Parse(["--set-verdict=a@example.com", "junk", "--note=--dash"]);
        Assert.Null(setVerdict.Error);
        Assert.Equal("a@example.com", setVerdict.SetVerdictAddress);
        Assert.Equal("junk", setVerdict.SetVerdictValue);
        Assert.Equal("--dash", setVerdict.Note);

        // --state stays rejected with its dedicated explanation in both forms.
        Assert.Equal("--state is not supported; state.db is always next to --config.",
            CliOptions.Parse(["--state", "other.db"]).Error);
        Assert.Equal("--state is not supported; state.db is always next to --config.",
            CliOptions.Parse(["--state=other.db"]).Error);

        // Boolean flags reject inline =value rather than silently ignoring it.
        Assert.Equal("--plain does not take a value.", CliOptions.Parse(["--plain=false"]).Error);
    }

    [Theory]
    [InlineData("--config", "--config requires <path>.")]
    [InlineData("--limit", "--limit requires a number.")]
    [InlineData("--backfill-size", "--backfill-size requires a number.")]
    [InlineData("--parallel", "--parallel requires a number.")]
    [InlineData("--set-password", "--set-password requires <account>.")]
    [InlineData("--delete-password", "--delete-password requires <account>.")]
    [InlineData("--account", "--account requires <name>.")]
    [InlineData("--top", "--top requires a number.")]
    [InlineData("--min-age-days", "--min-age-days requires a number.")]
    [InlineData("--offset", "--offset requires a number.")]
    [InlineData("--min-count", "--min-count requires a number.")]
    [InlineData("--sort", "--sort requires count|recent.")]
    [InlineData("--format", "--format requires table|md|json|compact.")]
    [InlineData("--verdict", "--verdict requires keep|junk|unsure|mixed|none|agent|human.")]
    [InlineData("--query", "--query requires a SQL query (values starting with '--' must use --query=...).")]
    [InlineData("--rows", "--rows requires a number.")]
    public void CliOptions_MissingValue_ReportsSpecificPlaceholderError(string flag, string expectedError)
    {
        Assert.Equal(expectedError, CliOptions.Parse([flag]).Error);
        Assert.Equal(expectedError, CliOptions.Parse([flag, "--plain"]).Error);
        if (flag != "--query")
            Assert.Equal(expectedError, CliOptions.Parse([$"{flag}="]).Error);
    }

    [Theory]
    [InlineData("--sumary", "--summary")]
    [InlineData("--Summary", "--summary")]
    [InlineData("summary", "--summary")]
    [InlineData("help", "--help")]
    [InlineData("--formt=json", "--format")]
    public void CliOptions_UnknownToken_SuggestsCloseFlag(string token, string expectedFlag)
    {
        var error = CliOptions.Parse([token]).Error;
        Assert.NotNull(error);
        Assert.Contains($"Did you mean {expectedFlag}?", error);
    }

    [Fact]
    public void CliOptions_FarUnknownTokenHasNoSuggestion_AndWindowsHelpAliasesWork()
    {
        var far = CliOptions.Parse(["--bogus"]).Error;
        Assert.Equal("Unknown or incomplete argument: --bogus", far);

        var shortUnknown = CliOptions.Parse(["-s"]).Error;
        Assert.Equal("Unknown or incomplete argument: -s", shortUnknown);

        foreach (var helpToken in new[] { "-?", "/?" })
        {
            var parsed = CliOptions.Parse([helpToken]);
            Assert.Null(parsed.Error);
            Assert.True(parsed.ShowHelp);
        }
    }

    [Theory]
    [InlineData("--account", "main", "work")]
    [InlineData("--sender", "a@example.com", "b@example.com")]
    [InlineData("--config", "a.json", "b.json")]
    [InlineData("--apply", "plan-1", "plan-2")]
    [InlineData("--undo", "run-1", "run-2")]
    public void CliOptions_RepeatedSingleUseFlags_Fail(string flag, string first, string second)
    {
        Assert.Equal($"{flag} given more than once.", CliOptions.Parse([flag, first, flag, second]).Error);
        Assert.Equal($"{flag} given more than once.", CliOptions.Parse([$"{flag}={first}", $"{flag}={second}"]).Error);
    }

    [Fact]
    public void CliOptions_OtherRepeatedValueFlags_KeepLastWins()
    {
        var parsed = CliOptions.Parse(["--summary", "--top", "10", "--top", "25", "--format", "table", "--format=json"]);
        Assert.Null(parsed.Error);
        Assert.Equal(25, parsed.Top);
        Assert.Equal("json", parsed.Format);
    }

    [Fact]
    public void CliOptions_ScanFlag_ParsesWithOptionalBackfillAndSuggestsTypos()
    {
        var scan = CliOptions.Parse(["--scan", "--limit=500"]);
        Assert.Null(scan.Error);
        Assert.True(scan.Scan);
        Assert.True(scan.HasDisallowedAgentCommand);
        Assert.Equal(500, scan.Limit);

        var scanBackfill = CliOptions.Parse(["--scan", "--backfill-size", "20000"]);
        Assert.Null(scanBackfill.Error);
        Assert.True(scanBackfill.Scan);
        Assert.True(scanBackfill.Backfill);
        Assert.Equal(20000, scanBackfill.BackfillSize);

        Assert.Contains("Did you mean --scan?", CliOptions.Parse(["scan"]).Error);
        Assert.Contains("Did you mean --scan?", CliOptions.Parse(["--scna"]).Error);
    }
}
