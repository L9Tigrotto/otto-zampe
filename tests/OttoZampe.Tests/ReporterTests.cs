using OttoZampe;

namespace OttoZampe.Tests;

[Collection(SqliteTempDirCollection.Name)]
public class ReporterTests
{
    [Fact]
    public void Reporter_GroupsBySender_SortsByCountDescending_AndIncludesFolderProgress()
    {
        var t0 = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        var messages = new[]
        {
            new ScannedMessage("a", "INBOX", 1, "News@Example.com", "Issue 1", t0, null, "<news.example.com>"),
            new ScannedMessage("a", "INBOX", 2, "news@example.com", "Issue 2", t0.AddMinutes(1), "<mailto:unsub@example.com>", "<news.example.com>"),
            new ScannedMessage("a", "INBOX", 3, "news@example.com", "Issue 3", t0.AddMinutes(2), null, null),
            new ScannedMessage("a", "INBOX", 4, "news@example.com", "Issue 4", t0.AddMinutes(3), null, null),
            new ScannedMessage("a", "INBOX", 5, "friend@example.com", "Lunch?", t0.AddMinutes(4), null, null),
            new ScannedMessage("a", "INBOX", 6, "alerts@bank.example", "Statement", t0.AddMinutes(5), null, null),
            new ScannedMessage("a", "INBOX", 7, "alerts@bank.example", "Login", t0.AddMinutes(6), null, null),
        };

        var groups = Reporter.GroupBySender(messages, maxSampleSubjects: 3);

        Assert.Equal(3, groups.Count);

        Assert.Equal("news@example.com", groups[0].Sender);
        Assert.Equal(4, groups[0].Count);
        Assert.True(groups[0].HasListUnsubscribe);
        Assert.Equal(new[] { "Issue 4", "Issue 3", "Issue 2" }, groups[0].SampleSubjects);
        Assert.Equal(new[] { "<news.example.com>" }, groups[0].ListIds);

        Assert.Equal("alerts@bank.example", groups[1].Sender);
        Assert.Equal(2, groups[1].Count);
        Assert.False(groups[1].HasListUnsubscribe);

        Assert.Equal("friend@example.com", groups[2].Sender);
        Assert.Equal(1, groups[2].Count);
        Assert.False(groups[2].HasListUnsubscribe);

        var progress = new[] { new FolderProgress("personal", "INBOX", 40000, 120000) };
        var md = Reporter.RenderMarkdown(groups, t0, messages.Length, progress);
        Assert.Contains("scanned 40000 of 120000 (INBOX)", md);
        Assert.Contains("approx.", md);
        Assert.Contains("| news@example.com | 4 | yes | &lt;news.example.com&gt; |", md);
        Assert.Contains("| alerts@bank.example | 2 | no |", md);
        Assert.Contains("| friend@example.com | 1 | no |", md);
    }

    [Fact]
    public void Reporter_EscapeCell_NeutralizesHostileInputs()
    {
        Assert.Equal(@"x\\\|y", Reporter.EscapeCell(@"x\|y"));
        Assert.Equal("&lt;img src=https://t/x&gt;", Reporter.EscapeCell("<img src=https://t/x>"));
        Assert.Equal(@"\!\[\]\(https://t\)", Reporter.EscapeCell("![](https://t)"));
        Assert.Equal(@"\[a\]\(https://p\)", Reporter.EscapeCell("[a](https://p)"));
        Assert.Equal("a b c d", Reporter.EscapeCell("a\nb\rc\td"));
        Assert.Equal("abcdef", Reporter.EscapeCell("abc\u202Edef"));
        Assert.Equal("clean", Reporter.EscapeCell("\u202A\u202B\u202C\u202D\u202E\u2066\u2067\u2068\u2069\u200E\u200F\0\u0007clean\u001B"));
        Assert.Equal(@"a &amp; \*b\* \_c\_ \`d\`", Reporter.EscapeCell("a & *b* _c_ `d`"));

        // Verify escaping is applied across sender, List-Id, subject, and Folder Progress lines.
        var t0 = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        var msg = new ScannedMessage(
            "a", "INBOX", 1,
            "bad|sender@example.com",
            "![](https://t)\n<img src=https://t/x>",
            t0,
            null,
            "<list|id>");
        var progress = new[] { new FolderProgress("acct[1]\n\u202E", "fold|er<x>", 1, 10) };
        var md = Reporter.RenderMarkdown(Reporter.GroupBySender([msg]), t0, 1, progress);
        Assert.Contains(@"| bad\|sender@example.com | 1 | no | &lt;list\|id&gt; | \!\[\]\(https://t\) &lt;img src=https://t/x&gt; |", md);
        Assert.Contains(@"- [acct\[1\]] scanned 1 of 10 (fold\|er&lt;x&gt;) (approx.)", md);
    }

    [Fact]
    public void Reporter_WriteReport_FilenameCollision_ProducesDistinctFiles()
    {
        using var tmp = new TempDir("reports");
        var reportsDir = tmp.Path;
        var ts = new DateTimeOffset(2026, 11, 27, 10, 15, 30, TimeSpan.Zero);
        var m1 = new[] { new ScannedMessage("a", "INBOX", 1, "one@example.com", "First", ts, null, null) };
        var m2 = new[] { new ScannedMessage("a", "INBOX", 2, "two@example.com", "Second", ts, null, null) };
        var m3 = new[] { new ScannedMessage("a", "INBOX", 3, "three@example.com", "Third", ts, null, null) };

        var p1 = Reporter.WriteReport(reportsDir, ts, m1);
        var p2 = Reporter.WriteReport(reportsDir, ts, m2);
        var p3 = Reporter.WriteReport(reportsDir, ts, m3);

        Assert.Equal("2026-11-27-101530.md", Path.GetFileName(p1));
        Assert.Equal("2026-11-27-101530-2.md", Path.GetFileName(p2));
        Assert.Equal("2026-11-27-101530-3.md", Path.GetFileName(p3));

        Assert.Contains("First", File.ReadAllText(p1));
        Assert.Contains("Second", File.ReadAllText(p2));
        Assert.Contains("Third", File.ReadAllText(p3));
    }
}
