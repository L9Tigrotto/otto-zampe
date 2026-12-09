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
}
