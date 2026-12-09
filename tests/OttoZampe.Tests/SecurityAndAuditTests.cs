using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using OttoZampe;
using Spectre.Console;
using static OttoZampe.Tests.CleanupFixtures;

namespace OttoZampe.Tests;

[Collection(SqliteTempDirCollection.Name)]
public class SecurityAndAuditTests
{
    [Fact]
    public void Sanitizer_DropsControlFormatLineAndParagraphSeparatorsAndUnicodeTags_AcrossAllOutputs()
    {
        var tagA = new Rune(0xE0041).ToString();
        var tagLang = new Rune(0xE0001).ToString();
        var hostile = string.Concat(
            "Hello",
            "\u200B", // ZWSP (Format)
            "\u200C", // ZWNJ (Format)
            "\u200D", // ZWJ (Format)
            "\uFEFF", // BOM (Format)
            "\u00AD", // Soft hyphen (Format)
            "\u061C", // Arabic Letter Mark (Format)
            "\u202E", // RLO (Format)
            "\u2066", // LRI (Format)
            "\u2028", // LineSeparator
            "\u2029", // ParagraphSeparator
            tagLang,
            tagA,
            "\0\u0007\u001B\u0085", // Control
            "\tWorld\r\nOK");

        var sanitized = TerminalText.SanitizeForTerminal(hostile);
        Assert.Equal("Hello World  OK", sanitized);
        Assert.Equal("Hello World  OK", Reporter.EscapeCell(hostile));

        using var tmp = new TempDir("sec");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
            store.ApplyUpdates(
                [new PendingStateUpdate("p", "INBOX", 1, 1, 1, 1)],
                [new ScannedMessage("p", "INBOX", 1, $"evil{tagA}@example.com", hostile, DateTimeOffset.UtcNow, null, $"<list{tagLang}>", FromDisplay: $"Disp\u200B{tagA}", UidValidity: 1, GmailLabels: [$"Lbl\u202E{tagA}"])]);
        }

        // --query JSON values are sanitized
        var qr = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT sender_address, sender_display, subject, list_id, labels FROM messages");
        var queryJson = DatabaseQuery.FormatQueryJson(qr);
        Assert.DoesNotContain(tagA, queryJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\u200B", queryJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", queryJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\u2028", queryJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\uFEFF", queryJson, StringComparison.Ordinal);

        using var qDoc = JsonDocument.Parse(queryJson);
        var qRow = qDoc.RootElement.GetProperty("rows")[0];
        Assert.Equal("Hello World  OK", qRow.GetProperty("subject").GetString());
        Assert.Equal("evil@example.com", qRow.GetProperty("sender_address").GetString());
        Assert.Equal("Disp", qRow.GetProperty("sender_display").GetString());

        // --summary compact, json, plain, spectre all sanitized
        var summary = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions());
        var sumCompact = DatabaseQuery.FormatSummaryCompact(summary);
        var sumJson = DatabaseQuery.FormatSummaryJson(summary);
        Assert.StartsWith(TerminalText.UntrustedCompactHeader, sumCompact);
        Assert.DoesNotContain(tagA, sumCompact, StringComparison.Ordinal);
        Assert.DoesNotContain(tagA, sumJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", sumJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Truncate_DoesNotSplitSurrogatePairsOrCombiningGraphemes()
    {
        // Emoji (UTF-16 surrogate pair, length 2) right across boundary: maxLength=5 -> budget=2.
        var emojiStr = "a\U0001F680bcde"; // 'a'(1) + rocket(2) + ...
        var truncatedEmoji = TerminalText.Truncate(emojiStr, 5);
        Assert.Equal("a...", truncatedEmoji);
        Assert.All(truncatedEmoji, ch => Assert.False(char.IsSurrogate(ch)));

        // Emoji fits cleanly within budget: maxLength=6 -> budget=3 -> 'a'(1) + rocket(2) = 3.
        var fitsEmoji = TerminalText.Truncate(emojiStr, 6);
        Assert.Equal("a\U0001F680...", fitsEmoji);
        Assert.Equal(6, fitsEmoji.Length);

        // Combining grapheme e + acute accent (\u0301) is not split: maxLength=5 -> budget=2.
        var combining = "ae\u0301bcde";
        var truncatedCombining = TerminalText.Truncate(combining, 5);
        Assert.Equal("a...", truncatedCombining);

        // Very small maxLength where first surrogate pair alone exceeds budget.
        var tiny = TerminalText.Truncate("\U0001F43Eabcdef", 4);
        Assert.Equal("...", tiny);
    }

    [Fact]
    public void Utf8OutputWriter_RoundTripsNonAsciiWithoutBom()
    {
        var sample = "Caff\u00E8 \u65E5\u672C\u8A9E \U0001F43E";
        using var tmp = new TempDir("sec");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
            store.ApplyUpdates(
                [new PendingStateUpdate("p", "INBOX", 1, 1, 1, 1)],
                [new ScannedMessage("p", "INBOX", 1, "news@ex.com", sample, DateTimeOffset.UtcNow, null, null, UidValidity: 1, GmailLabels: [sample])]);
        }

        var summary = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions());
        var compact = DatabaseQuery.FormatSummaryCompact(summary);

        using var ms = new MemoryStream();
        using (var writer = new StreamWriter(ms, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true))
        {
            writer.Write(compact);
        }

        var bytes = ms.ToArray();
        // No UTF-8 BOM (EF BB BF).
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        var decoded = Encoding.UTF8.GetString(bytes);
        Assert.Contains(sample, decoded);
    }

    [Fact]
    public void OutputCaps_EnforceSender120Subject200AndSummaryTop20Labels60Chars()
    {
        using var tmp = new TempDir("sec");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        var longSender = new string('s', 150) + "@example.com";
        var longDisplay = new string('D', 180);
        var longListId = "<" + new string('l', 180) + ">";
        var longSubject = new string('S', 300);
        var manyLabels = Enumerable.Range(1, 30)
            .Select(i => $"label-{i:00}-" + new string('x', 80))
            .ToList();

        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
            store.ApplyUpdates(
                [new PendingStateUpdate("p", "INBOX", 1, 1, 1, 1)],
                [new ScannedMessage("p", "INBOX", 1, longSender, longSubject, DateTimeOffset.UtcNow, null, longListId, FromDisplay: longDisplay, UidValidity: 1, GmailLabels: manyLabels)]);
        }

        // --query caps
        var qr = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT sender_address, sender_display, list_id, subject FROM messages");
        Assert.Single(qr.Rows);
        Assert.Equal(120, Assert.IsType<string>(qr.Rows[0][0]).Length);
        Assert.Equal(120, Assert.IsType<string>(qr.Rows[0][1]).Length);
        Assert.Equal(120, Assert.IsType<string>(qr.Rows[0][2]).Length);
        Assert.Equal(200, Assert.IsType<string>(qr.Rows[0][3]).Length);

        // --summary caps
        var summary = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions());
        Assert.Single(summary.Senders);
        Assert.Equal(120, summary.Senders[0].Sender.Length);
        Assert.Equal(20, summary.LabelsSeen.Count);
        Assert.All(summary.LabelsSeen, l => Assert.True(l.Label.Length <= 60));
        Assert.All(summary.Senders[0].TopLabels, l => Assert.True(l.Length <= 60));
    }

    [Fact]
    public void ReadOnlyQuery_EnforcesSqliteLimitsAuthorizerAndNoFileCreated()
    {
        using var tmp = new TempDir("sec");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
            store.ApplyUpdates(
                [new PendingStateUpdate("p", "INBOX", 1, 1, 1, 1)],
                [new ScannedMessage("p", "INBOX", 1, "a@ex.com", "Subj", DateTimeOffset.UtcNow, null, null, UidValidity: 1)]);
        }

        // Huge printf / zeroblob rejected by SQLITE_LIMIT_LENGTH (1_000_000)
        Assert.Throws<SqliteException>(() =>
            DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT printf('%.*c', 2000000, 'a')"));
        Assert.Throws<SqliteException>(() =>
            DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT zeroblob(2000000)"));

        // 100 columns rejected by SQLITE_LIMIT_COLUMN (64)
        var hundredCols = "SELECT " + string.Join(", ", Enumerable.Range(1, 100));
        Assert.Throws<SqliteException>(() =>
            DatabaseQuery.ExecuteReadOnlyQuery(dbPath, hundredCols));

        // ATTACH, VACUUM INTO, PRAGMA, pragma_database_list, REPLACE-via-CTE, DELETE-via-CTE, load_extension all rejected
        var escapedTarget = Path.Combine(dir, "should-not-exist.db").Replace("'", "''");
        var forbidden = new[]
        {
            $"ATTACH DATABASE '{escapedTarget}' AS aux",
            $"VACUUM INTO '{escapedTarget}'",
            "PRAGMA table_info(messages)",
            "SELECT * FROM pragma_database_list",
            "WITH x AS (SELECT 1) REPLACE INTO verdicts (sender_address, verdict, note, decided_at, source) VALUES ('a@ex.com', 'junk', NULL, '2026-01-01T00:00:00Z', 'x')",
            "WITH x AS (SELECT 1) DELETE FROM messages",
            "SELECT load_extension('evil')",
            "SELECT \"load_extension\"('evil')",
            "SELECT [load_extension]('evil')"
        };

        foreach (var sql in forbidden)
        {
            Assert.ThrowsAny<Exception>(() => DatabaseQuery.ExecuteReadOnlyQuery(dbPath, sql));
        }

        // Also verify direct bypass of ValidateReadOnlySql still gets stopped by SQLite authorizer!
        using (var conn = DatabaseQuery.OpenReadOnlyConnection(dbPath))
        {
            foreach (var sql in new[]
            {
                $"ATTACH DATABASE '{escapedTarget}' AS aux",
                $"VACUUM INTO '{escapedTarget}'",
                "PRAGMA table_info(messages)",
                "SELECT * FROM pragma_database_list",
                "WITH x AS (SELECT 1) REPLACE INTO verdicts (sender_address, verdict, note, decided_at, source) VALUES ('a@ex.com', 'junk', NULL, '2026-01-01T00:00:00Z', 'x')"
            })
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                Assert.Throws<SqliteException>(() => cmd.ExecuteReader());
            }
        }

        Assert.False(File.Exists(Path.Combine(dir, "should-not-exist.db")));
    }

    [Fact]
    public void ReadOnlyQuery_RecursiveCteWithoutLimit_IsInterruptedWithin12Seconds()
    {
        using var tmp = new TempDir("sec");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
        }

        var sw = Stopwatch.StartNew();
        var ex = Assert.Throws<SqliteException>(() =>
            DatabaseQuery.ExecuteReadOnlyQuery(
                dbPath,
                "WITH RECURSIVE cnt(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM cnt) SELECT COUNT(*) FROM cnt"));
        sw.Stop();

        Assert.InRange(sw.Elapsed.TotalSeconds, 8.0, 12.5);
        Assert.Contains("interrupt", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadOnlyQuery_CapsTotalOutputAt200KBCharsAndReportsTruncated()
    {
        using var tmp = new TempDir("sec");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
        }

        // 20 columns x 200 chars = ~4000 chars per row; 200 rows would be ~800 KB.
        var cols = string.Join(", ", Enumerable.Range(1, 20).Select(i => $"printf('%.*c', 200, 'a') AS c{i}"));
        var sql = $"WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r WHERE n < 200) SELECT {cols} FROM r";

        var result = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, sql, maxRows: 200);
        Assert.True(result.Truncated);
        Assert.True(result.TruncatedByOutputLimit);

        var compact = DatabaseQuery.FormatQueryCompact(result);
        Assert.True(compact.Length <= DatabaseQuery.MaxQueryOutputChars);
        Assert.Contains("truncated", compact, StringComparison.OrdinalIgnoreCase);

        var json = DatabaseQuery.FormatQueryJson(result);
        Assert.True(json.Length <= DatabaseQuery.MaxQueryOutputChars);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task AgentMode_AllowDenyMatrix_AndPathResolution()
    {
        using var tmp = new TempDir("sec");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
            store.ApplyUpdates(
                [new PendingStateUpdate("p", "INBOX", 1, 1, 1, 1)],
                [new ScannedMessage("p", "INBOX", 1, "known@ex.com", "Hello", DateTimeOffset.UtcNow, null, null, UidValidity: 1)]);
        }

        Func<string, string?> agentEnv = name => name switch
        {
            "OTTOZAMPE_AGENT" => "1",
            "OTTOZAMPE_HOME" => dir,
            _ => null
        };
        Func<string, string?> homeOnlyEnv = name => name == "OTTOZAMPE_HOME" ? dir : null;

        // Allowed via OTTOZAMPE_AGENT=1
        Task<(int Code, string Out, string Err)> Run(string[] args, Func<string, string?> env) =>
            Cli.RunAsync(args, env, credentialStore: new FakeCredentialStore());

        var (helpCode, helpOut, _) = await Run(["--help"], agentEnv);
        Assert.Equal(0, helpCode);
        Assert.Contains("Usage:", helpOut);

        var (schemaCode, schemaOut, _) = await Run(["--schema"], agentEnv);
        Assert.Equal(0, schemaCode);
        Assert.Contains("TABLE messages", schemaOut);

        var (sumCode, sumOut, _) = await Run(["--summary", "--format", "compact"], agentEnv);
        Assert.Equal(0, sumCode);
        Assert.StartsWith(TerminalText.UntrustedCompactHeader, sumOut);
        Assert.Contains("known@ex.com", sumOut);

        var (qryCode, qryOut, _) = await Run(["--query", "SELECT sender_address FROM messages", "--format", "json"], agentEnv);
        Assert.Equal(0, qryCode);
        using (var doc = JsonDocument.Parse(qryOut))
            Assert.True(doc.RootElement.GetProperty("untrusted_email_data").GetBoolean());

        // --set-verdict and --import-verdicts are refused in agent mode with exit code 2
        var (verdictCode, _, verdictErr) = await Run(["--set-verdict", "known@ex.com", "junk", "--note", "promo"], agentEnv);
        Assert.Equal(CliDispatcher.AgentBlockedExitCode, verdictCode);
        Assert.Contains("not allowed in agent mode", verdictErr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--schema, --query, --summary, --evidence, --help", verdictErr, StringComparison.Ordinal);
        Assert.DoesNotContain("--set-verdict", verdictErr, StringComparison.Ordinal);

        var (forceCode, _, forceErr) = await Run(["--set-verdict", "typo@ex.com", "junk", "--force"], agentEnv);
        Assert.Equal(CliDispatcher.AgentBlockedExitCode, forceCode);
        Assert.Contains("not allowed in agent mode", forceErr, StringComparison.OrdinalIgnoreCase);

        // Agent mode defaults --summary to compact and rejects table/md for summary and query
        var (defaultSumCode, defaultSumOut, _) = await Run(["--summary"], agentEnv);
        Assert.Equal(0, defaultSumCode);
        Assert.StartsWith(TerminalText.UntrustedCompactHeader, defaultSumOut);

        foreach (var badFmt in new[] { "table", "md" })
        {
            var (sumBadCode, _, sumBadErr) = await Run(["--summary", "--format", badFmt], agentEnv);
            Assert.Equal(2, sumBadCode);
            Assert.Contains("not allowed in agent mode", sumBadErr, StringComparison.OrdinalIgnoreCase);

            var (qryBadCode, _, qryBadErr) = await Run(["--query", "SELECT 1", "--format", badFmt], agentEnv);
            Assert.Equal(2, qryBadCode);
            Assert.Contains("not allowed in agent mode", qryBadErr, StringComparison.OrdinalIgnoreCase);
        }

        // Allowed via --agent flag without env var
        var (flagCode, _, _) = await Run(["--agent", "--schema"], homeOnlyEnv);
        Assert.Equal(0, flagCode);

        // Denied commands & path options: all exit with code 2 and "not allowed in agent mode"
        string[][] deniedCases =
        [
            [],
            ["--backfill"],
            ["--limit", "10"],
            ["--list-folders"],
            ["--list-passwords"],
            ["--rebind-credentials"],
            ["--set-password", "personal"],
            ["--delete-password", "personal"],
            ["--set-verdict", "known@ex.com", "junk"],
            ["--set-verdict", "known@ex.com"],
            ["--import-verdicts", "batch.csv"],
            ["--import-verdicts=batch.csv"],
            ["--import-verdicts"],
            ["--plan"],
            ["--apply", "plan-1", "--account", "p"],
            ["--apply=plan-1", "--account", "p"],
            ["--apply"],
            ["--undo", "run-1"],
            ["--undo=run-1"],
            ["--undo"],
            ["--force"],
            ["--config", "other.json", "--summary"],
            ["--config=other.json", "--summary"],
            ["--state", "other.db", "--query", "SELECT 1"],
            ["--state=other.db", "--query", "SELECT 1"]
        ];

        foreach (var deniedArgs in deniedCases)
        {
            var (codeEnv, _, errEnv) = await Run(deniedArgs, agentEnv);
            Assert.Equal(2, codeEnv);
            Assert.Contains("not allowed in agent mode", errEnv, StringComparison.OrdinalIgnoreCase);

            var (codeFlag, _, errFlag) = await Run(["--agent", .. deniedArgs], homeOnlyEnv);
            Assert.Equal(2, codeFlag);
            Assert.Contains("not allowed in agent mode", errFlag, StringComparison.OrdinalIgnoreCase);
        }

        // OTTOZAMPE_AGENT fail-closed values
        foreach (var truthy in new[] { "1", "yes", "on", "TRUE", " true ", "anything" })
            Assert.True(CliDispatcher.IsAgentMode(CliOptions.Parse([]), _ => truthy), $"Expected agent mode for '{truthy}'");
        foreach (var falsy in new[] { "0", " 0 ", "false", "FALSE", " false ", "", "   ", null })
            Assert.False(CliDispatcher.IsAgentMode(CliOptions.Parse([]), _ => falsy), $"Expected non-agent mode for '{falsy ?? "<null>"}'");
    }

    [Fact]
    public async Task CliDispatch_SetVerdictRequiresExistingDb_AndDeletePasswordRequiresInteractiveTerminal()
    {
        using var tmp = new TempDir("sec");
        var dir = tmp.Path;
        var cfgPath = Path.Combine(dir, "accounts.json");
        var missingDb = Path.Combine(dir, "state.db");
        Assert.False(File.Exists(missingDb));

        // --set-verdict on missing state.db fails and does NOT create state.db
        var (code1, _, e1) = await Cli.RunAsync(
            ["--set-verdict", "a@ex.com", "junk", "--force", "--config", cfgPath],
            isInputRedirected: false, isOutputRedirected: false, stdin: "APPROVE 1\n");
        Assert.Equal(1, code1);
        Assert.Contains("Database not found", e1);
        Assert.False(File.Exists(missingDb));

        // --delete-password requires interactive terminal
        var fakeStore = new FakeCredentialStore(isAvailable: true);
        fakeStore.Set("personal", "secret", "imap.gmail.com|993|me@example.com");

        var (code2, _, e2) = await Cli.RunAsync(
            ["--delete-password", "personal"],
            isInputRedirected: true, credentialStore: fakeStore);
        Assert.Equal(1, code2);
        Assert.Contains("Interactive terminal required", e2);
        Assert.Equal("secret", fakeStore.Get("personal")?.Password);

        var (code3, _, _) = await Cli.RunAsync(
            ["--delete-password", "personal"],
            isInputRedirected: false, credentialStore: fakeStore);
        Assert.Equal(0, code3);
        Assert.Null(fakeStore.Get("personal"));
    }

    [Fact]
    public async Task Parser_RejectsFlagSwallowing_AndPreservesAgentFlag()
    {
        // --list-folders --note --agent cannot hide --agent
        var hiddenAgent = CliOptions.Parse(["--list-folders", "--note", "--agent"]);
        Assert.NotNull(hiddenAgent.Error);
        Assert.True(hiddenAgent.Agent);
        Assert.True(hiddenAgent.HasDisallowedAgentCommand);

        var (code1, _, err1) = await Cli.RunAsync(["--list-folders", "--note", "--agent"]);
        Assert.Equal(2, code1);
        Assert.Contains("not allowed in agent mode", err1, StringComparison.OrdinalIgnoreCase);

        // --set-verdict --agent keep rejected and preserves --agent
        var badVerdict = CliOptions.Parse(["--set-verdict", "--agent", "keep"]);
        Assert.NotNull(badVerdict.Error);
        Assert.True(badVerdict.Agent);

        // --note=--legit-dashes works cleanly
        var eqNote = CliOptions.Parse(["--set-verdict", "a@b.com", "keep", "--note=--leading-dashes"]);
        Assert.Null(eqNote.Error);
        Assert.Equal("--leading-dashes", eqNote.Note);

        // Other value options reject next token starting with --
        Assert.NotNull(CliOptions.Parse(["--config", "--agent"]).Error);
        Assert.True(CliOptions.Parse(["--config", "--agent"]).Agent);
        Assert.NotNull(CliOptions.Parse(["--query", "--agent"]).Error);
        Assert.True(CliOptions.Parse(["--query", "--agent"]).Agent);
        Assert.NotNull(CliOptions.Parse(["--rows", "--agent"]).Error);
        Assert.True(CliOptions.Parse(["--rows", "--agent"]).Agent);
        Assert.NotNull(CliOptions.Parse(["--sort", "--agent"]).Error);
        Assert.True(CliOptions.Parse(["--sort", "--agent"]).Agent);
        Assert.NotNull(CliOptions.Parse(["--format", "--agent"]).Error);
        Assert.True(CliOptions.Parse(["--format", "--agent"]).Agent);
    }

    [Theory]
    [InlineData("variation-selectors-bmp", new[] { 0xFE00, 0xFE0E, 0xFE0F })]
    [InlineData("variation-selectors-supplement", new[] { 0xE0100, 0xE0150, 0xE01EF })]
    [InlineData("combining-grapheme-joiner-034f", new[] { 0x034F })]
    [InlineData("hangul-choseong-filler-115f", new[] { 0x115F })]
    [InlineData("hangul-jungseong-filler-1160", new[] { 0x1160 })]
    [InlineData("hangul-filler-3164", new[] { 0x3164 })]
    [InlineData("halfwidth-hangul-filler-ffa0", new[] { 0xFFA0 })]
    [InlineData("braille-blank-2800", new[] { 0x2800 })]
    [InlineData("mongolian-fvs-180b-180f", new[] { 0x180B, 0x180C, 0x180D, 0x180E, 0x180F })]
    [InlineData("khmer-inherent-vowels-17b4-17b5", new[] { 0x17B4, 0x17B5 })]
    [InlineData("unassigned-code-points", new[] { 0x0378, 0xE0200 })]
    [InlineData("private-use-characters", new[] { 0xE000, 0xF8FF, 0xF0000, 0x100000 })]
    public void Sanitizer_DropsEachInvisibleUnassignedAndPrivateUseRange(string rangeName, int[] codePoints)
    {
        Assert.NotEmpty(rangeName);
        var injected = string.Concat(codePoints.Select(cp => new Rune(cp).ToString()));
        var result = TerminalText.SanitizeForTerminal("A" + injected + "B");
        Assert.Equal("AB", result);
    }

    [Fact]
    public void Sanitizer_KeepsOneEmojiPresentationSelectorAfterEmojiButDropsSmugglingRuns()
    {
        // A normal emoji with its presentation selector keeps its look.
        Assert.Equal("✈️ go", TerminalText.SanitizeForTerminal("✈️ go"));
        Assert.Equal("1️⃣", TerminalText.SanitizeForTerminal("1️⃣"));

        // A run of selectors after an emoji (hidden bytes) collapses to a single one.
        Assert.Equal("✈️", TerminalText.SanitizeForTerminal("✈️️️︀︁︎"));
        Assert.Equal("✈", TerminalText.SanitizeForTerminal("✈" + string.Concat(Enumerable.Range(0xE0100, 40).Select(cp => new Rune(cp).ToString()))));

        // Selectors after letters, spaces or at the start are dropped.
        Assert.Equal("a b", TerminalText.SanitizeForTerminal("a️ ️b"));
        Assert.Equal("x", TerminalText.SanitizeForTerminal("️x"));

        // At most 8 kept per string, so one bit per emoji cannot carry a message.
        var many = string.Concat(Enumerable.Repeat("✈️", 20));
        var cleaned = TerminalText.SanitizeForTerminal(many);
        Assert.Equal(8, cleaned.Count(ch => ch == '️'));
        Assert.Equal(20, cleaned.Count(ch => ch == '✈'));
    }

    [Fact]
    public void Sanitizer_LimitsCombiningMarksToAtMostTwoPerBaseCharacter()
    {
        // Up to 2 NonSpacingMarks kept; 3rd+ dropped.
        Assert.Equal("e\u0301", TerminalText.SanitizeForTerminal("e\u0301"));
        Assert.Equal("e\u0301\u0302", TerminalText.SanitizeForTerminal("e\u0301\u0302"));
        Assert.Equal("e\u0301\u0302", TerminalText.SanitizeForTerminal("e\u0301\u0302\u0303\u0304\u0305"));

        // EnclosingMarks share the 2-mark budget per base character.
        Assert.Equal("a\u20DD\u20DE", TerminalText.SanitizeForTerminal("a\u20DD\u20DE\u20DF"));
        Assert.Equal("a\u0301\u20DD", TerminalText.SanitizeForTerminal("a\u0301\u20DD\u0302\u20DE"));

        // Dropped invisible characters between combining marks cannot reset the counter.
        Assert.Equal("a\u0301\u0302", TerminalText.SanitizeForTerminal("a\u0301\u200B\u0302\uFE0F\u0303"));

        // Leading combining marks without a base character are dropped; each new base gets its own budget.
        Assert.Equal("a\u0301\u0302b\u0301\u0302", TerminalText.SanitizeForTerminal("\u0301\u0302a\u0301\u0302\u0303b\u0301\u0302\u0303"));
    }

    [Fact]
    public void SenderDisplay_RendersPunycodeDomainAndMarksNonAsciiLocalPartAcrossSummaryOutputs()
    {
        // Pure ASCII stays unchanged.
        Assert.Equal("alice@example.com", TerminalText.FormatSenderForDisplay("alice@example.com"));

        // Non-ASCII domain (Cyrillic look-alike 'а' U+0430) converts to punycode via IdnMapping.
        var homographDomain = "billing@p\u0430ypal.com";
        Assert.Equal("billing@xn--pypal-4ve.com", TerminalText.FormatSenderForDisplay(homographDomain));

        // Non-ASCII local part is visibly marked with [non-ascii].
        var nonAsciiLocal = "p\u0430ypal@example.com";
        Assert.Equal("p\u0430ypal@example.com [non-ascii]", TerminalText.FormatSenderForDisplay(nonAsciiLocal));

        // Both non-ASCII local and domain -> punycode domain + [non-ascii].
        var both = "p\u0430ypal@m\u00FCnchen.de";
        Assert.Equal("p\u0430ypal@xn--mnchen-3ya.de [non-ascii]", TerminalText.FormatSenderForDisplay(both));

        // Malformed non-ASCII domain falls back cleanly without throwing.
        var malformed = TerminalText.FormatSenderForDisplay("user@bad..m\u00FCnchen.de");
        Assert.Contains("[non-ascii]", malformed);

        // End-to-end across --summary (compact, md, json, plain, rich), scan summary, and report md.
        using var tmp = new TempDir("sec");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        var t0 = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        var msgs = new[]
        {
            new ScannedMessage("p", "INBOX", 1, homographDomain, "Invoice", t0, null, null, UidValidity: 1),
            new ScannedMessage("p", "INBOX", 2, nonAsciiLocal, "Alert", t0, null, null, UidValidity: 1)
        };

        using (var store = new StateStore(dbPath, TextWriter.Null))
            store.ApplyUpdates([new PendingStateUpdate("p", "INBOX", 1, 1, 2, 2)], msgs);

        var summary = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions());

        var compact = DatabaseQuery.FormatSummaryCompact(summary);
        Assert.Contains("billing@xn--pypal-4ve.com", compact);
        Assert.Contains("p\u0430ypal@example.com [non-ascii]", compact);

        var md = DatabaseQuery.FormatSummaryMarkdown(summary);
        Assert.Contains("billing@xn--pypal-4ve.com", md);
        Assert.Contains(@"p" + "\u0430" + @"ypal@example.com \[non-ascii\]", md);

        var json = DatabaseQuery.FormatSummaryJson(summary);
        using (var doc = JsonDocument.Parse(json))
        {
            var senders = doc.RootElement.GetProperty("rows").EnumerateArray()
                .Select(r => r.GetProperty("sender").GetString())
                .ToList();
            Assert.Contains("billing@xn--pypal-4ve.com", senders);
            Assert.Contains("p\u0430ypal@example.com [non-ascii]", senders);
        }

        var plainOut = new StringWriter();
        var dummyConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(plainOut)
        });
        var plainUi = new ConsoleUi(dummyConsole, dummyConsole, plain: true, plainOut: plainOut);
        plainUi.WriteDatabaseSummaryTable(summary);
        Assert.Contains("billing@xn--pypal-4ve.com", plainOut.ToString());
        Assert.Contains("p\u0430ypal@example.com [non-ascii]", plainOut.ToString());

        var richOut = new StringWriter();
        var richConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(richOut)
        });
        richConsole.Profile.Width = 160;
        var richUi = new ConsoleUi(richConsole, richConsole, plain: false);
        richUi.WriteDatabaseSummaryTable(summary);
        Assert.Contains("billing@xn--pypal-4ve.com", richOut.ToString());
        Assert.Contains("[non-ascii]", richOut.ToString());

        var scanMd = Reporter.RenderMarkdown(Reporter.GroupBySender(msgs), t0, msgs.Length);
        Assert.Contains("billing@xn--pypal-4ve.com", scanMd);
        Assert.Contains(@"\[non-ascii\]", scanMd);
    }

    private static (string DbPath, string CfgPath, string ReportsDir, DateTimeOffset T0, ScannedMessage Msg) SeedHostileDataOriginDb(string dir)
    {
        var dbPath = Path.Combine(dir, "state.db");
        var cfgPath = Path.Combine(dir, "accounts.json");
        var reportsDir = Path.Combine(dir, "reports");
        var t0 = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        var longSubject = "Lead|pipe\nLine2\r\n" + new string('X', 200);
        var msg = new ScannedMessage(
            "personal",
            "INBOX",
            1,
            "evil|sender\nline2@example.com",
            longSubject,
            t0,
            "<mailto:u@example.com>",
            null,
            UidValidity: 1);

        using (var store = new StateStore(dbPath, TextWriter.Null))
            store.ApplyUpdates([new PendingStateUpdate("personal", "INBOX", 1, 1, 1, 1)], [msg]);

        return (dbPath, cfgPath, reportsDir, t0, msg);
    }

    [Fact]
    public void DataOriginNotice_VerifiedAcrossSummaryCompactMarkdownJsonPlainAndRich()
    {
        using var tmp = new TempDir("sec");
        var (dbPath, _, _, _, _) = SeedHostileDataOriginDb(tmp.Path);
        var summary = DatabaseQuery.LoadSummary(dbPath, new SummaryOptions());

        // --summary compact
        var sumCompact = DatabaseQuery.FormatSummaryCompact(summary);
        var compactLines = sumCompact.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal(TerminalText.UntrustedCompactHeader, compactLines[0]);
        Assert.Equal(8, compactLines[1].Split(" | ").Length);
        Assert.Contains("evil/sender line2@example.com", compactLines[1]);
        Assert.Contains("Lead/pipe Line2", compactLines[1]);

        // --summary md
        var sumMd = DatabaseQuery.FormatSummaryMarkdown(summary);
        var mdLines = sumMd.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal(TerminalText.UntrustedCompactHeader, mdLines[0]);
        Assert.Contains(@"evil\|sender line2@example.com", sumMd);
        Assert.Contains(@"Lead\|pipe Line2", sumMd);

        // --summary json
        var sumJson = DatabaseQuery.FormatSummaryJson(summary);
        using (var doc = JsonDocument.Parse(sumJson))
        {
            Assert.True(doc.RootElement.GetProperty("untrusted_email_data").GetBoolean());
            Assert.Equal(TerminalText.UntrustedJsonNote, doc.RootElement.GetProperty("note").GetString());
        }

        // --summary plain table
        var plainDbOut = new StringWriter();
        var plainConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(plainDbOut)
        });
        var plainUi = new ConsoleUi(plainConsole, plainConsole, plain: true, plainOut: plainDbOut);
        plainUi.WriteDatabaseSummaryTable(summary);
        var plainDbLines = plainDbOut.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal(TerminalText.UntrustedCompactHeader, plainDbLines[0]);
        var senderDataLine = Assert.Single(plainDbLines, l => l.Contains("unsub:yes"));
        Assert.Equal(8, senderDataLine.Split(" | ").Length);
        Assert.Contains("evil/sender line2@example.com", senderDataLine);
        Assert.Contains("Lead/pipe Line2", senderDataLine);

        // --summary rich Spectre table
        var richDbOut = new StringWriter();
        var richConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(richDbOut)
        });
        richConsole.Profile.Width = 160;
        var richUi = new ConsoleUi(richConsole, richConsole, plain: false);
        richUi.WriteDatabaseSummaryTable(summary);
        Assert.StartsWith(TerminalText.UntrustedCompactHeader, richDbOut.ToString().TrimStart());
    }

    [Fact]
    public void DataOriginNotice_VerifiedAcrossQueryCompactJsonPlainAndRich()
    {
        using var tmp = new TempDir("sec");
        var (dbPath, _, _, _, _) = SeedHostileDataOriginDb(tmp.Path);

        var qr = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT sender_address, subject FROM messages");
        var qCompact = DatabaseQuery.FormatQueryCompact(qr);
        Assert.StartsWith(TerminalText.UntrustedCompactHeader, qCompact);
        Assert.Contains("evil/sender line2@example.com", qCompact);

        var qJson = DatabaseQuery.FormatQueryJson(qr);
        using (var doc = JsonDocument.Parse(qJson))
            Assert.True(doc.RootElement.GetProperty("untrusted_email_data").GetBoolean());

        var plainQOut = new StringWriter();
        var plainConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(plainQOut)
        });
        var plainQUi = new ConsoleUi(plainConsole, plainConsole, plain: true, plainOut: plainQOut);
        plainQUi.WriteQueryTable(qr);
        Assert.StartsWith(TerminalText.UntrustedCompactHeader, plainQOut.ToString());

        var richQOut = new StringWriter();
        var richQConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(richQOut)
        });
        richQConsole.Profile.Width = 160;
        new ConsoleUi(richQConsole, richQConsole, plain: false).WriteQueryTable(qr);
        Assert.StartsWith(TerminalText.UntrustedCompactHeader, richQOut.ToString().TrimStart());
    }

    [Fact]
    public void DataOriginNotice_VerifiedAcrossScanSummaryAndReportFile()
    {
        using var tmp = new TempDir("sec");
        var (_, _, reportsDir, t0, msg) = SeedHostileDataOriginDb(tmp.Path);

        // Scan summary plain + rich
        var groups = Reporter.GroupBySender([msg]);
        var scanPlainOut = new StringWriter();
        var plainConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(scanPlainOut)
        });
        new ConsoleUi(plainConsole, plainConsole, plain: true, plainOut: scanPlainOut)
            .WriteScanSummary(groups, totalMessages: 1, backfill: false, []);
        var scanPlainLines = scanPlainOut.ToString().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal(TerminalText.UntrustedCompactHeader, scanPlainLines[0]);
        var scanRowLine = Assert.Single(scanPlainLines, l => l.Contains("unsub:yes"));
        Assert.Equal(4, scanRowLine.Split(" | ").Length);
        Assert.Contains("evil/sender line2@example.com", scanRowLine);
        Assert.Contains("Lead/pipe Line2", scanRowLine);

        var scanRichOut = new StringWriter();
        var scanRichConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(scanRichOut)
        });
        scanRichConsole.Profile.Width = 160;
        new ConsoleUi(scanRichConsole, scanRichConsole, plain: false)
            .WriteScanSummary(groups, totalMessages: 1, backfill: false, []);
        Assert.StartsWith(TerminalText.UntrustedCompactHeader, scanRichOut.ToString().TrimStart());

        // Generated report file in reports/ has notice at top, neutralized pipes/newlines, and 120-char subject cap.
        var reportPath = Reporter.WriteReport(reportsDir, t0, [msg]);
        var reportText = File.ReadAllText(reportPath);
        var reportLines = reportText.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal(TerminalText.UntrustedCompactHeader, reportLines[0]);
        var reportTableRow = Assert.Single(reportLines, l => l.StartsWith(@"| evil\|sender line2@example.com |", StringComparison.Ordinal));
        Assert.Contains(@"Lead\|pipe Line2", reportTableRow);
        Assert.Contains("...", reportTableRow);
        // Subject in report is capped to 120 raw chars (so well under 200 X's).
        Assert.DoesNotContain(new string('X', 120), reportTableRow, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DataOriginNotice_AgentModeQueryAndNormalMarkdownCliIncludeHeader()
    {
        using var tmp = new TempDir("sec");
        var dir = tmp.Path;
        var (_, cfgPath, _, _, _) = SeedHostileDataOriginDb(dir);

        // Agent mode defaults --query to compact too.
        Func<string, string?> agentEnv = name => name switch
        {
            "OTTOZAMPE_AGENT" => "1",
            "OTTOZAMPE_HOME" => dir,
            _ => null
        };
        var (agentQCode, agentQOut, _) = await Cli.RunAsync(["--query", "SELECT 1 AS n"], agentEnv);
        Assert.Equal(0, agentQCode);
        Assert.StartsWith(TerminalText.UntrustedCompactHeader, agentQOut);

        // Normal mode CLI --summary --format md starts with notice.
        var (normalMdCode, normalMdOut, _) = await Cli.RunAsync(["--summary", "--format", "md", "--config", cfgPath]);
        Assert.Equal(0, normalMdCode);
        Assert.StartsWith(TerminalText.UntrustedCompactHeader, normalMdOut);
    }

    [Fact]
    public async Task QueryJson_FormatsNonFiniteDoublesAsStringsWithoutCrashing()
    {
        using var tmp = new TempDir("sec");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        var cfgPath = Path.Combine(dir, "accounts.json");
        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
        }

        var qr = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT 1e999 AS pos_inf, -1e999 AS neg_inf");
        var json = DatabaseQuery.FormatQueryJson(qr);
        using (var doc = JsonDocument.Parse(json))
        {
            var row = doc.RootElement.GetProperty("rows")[0];
            Assert.Equal(JsonValueKind.String, row.GetProperty("pos_inf").ValueKind);
            Assert.Equal("Infinity", row.GetProperty("pos_inf").GetString());
            Assert.Equal(JsonValueKind.String, row.GetProperty("neg_inf").ValueKind);
            Assert.Equal("-Infinity", row.GetProperty("neg_inf").GetString());
        }

        // NaN, +Inf, -Inf directly through FormatQueryJson also serialize cleanly as strings.
        var direct = new QueryResult(
            ["nan_val", "pos_val", "neg_val"],
            [[double.NaN, double.PositiveInfinity, double.NegativeInfinity]],
            Truncated: false,
            RowCap: 200);
        var directJson = DatabaseQuery.FormatQueryJson(direct);
        using (var doc = JsonDocument.Parse(directJson))
        {
            var row = doc.RootElement.GetProperty("rows")[0];
            Assert.Equal("NaN", row.GetProperty("nan_val").GetString());
            Assert.Equal("Infinity", row.GetProperty("pos_val").GetString());
            Assert.Equal("-Infinity", row.GetProperty("neg_val").GetString());
        }

        // End-to-end via CLI --query "SELECT 1e999" --format json exits 0.
        var (code, cliOut, cliErr) = await Cli.RunAsync(
            ["--query", "SELECT 1e999 AS big", "--format", "json", "--config", cfgPath]);
        Assert.Equal(0, code);
        Assert.Equal("", cliErr);
        using (var doc = JsonDocument.Parse(cliOut))
            Assert.Equal("Infinity", doc.RootElement.GetProperty("rows")[0].GetProperty("big").GetString());
    }

    [Fact]
    public void ReadOnlyQuery_EnforcesLoweredLengthLimit65536AndSoftHeapLimit()
    {
        using var tmp = new TempDir("sec");
        var dir = tmp.Path;
        var dbPath = Path.Combine(dir, "state.db");
        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
        }

        // 70,000 bytes exceeds SQLITE_LIMIT_LENGTH = 65536.
        Assert.Throws<SqliteException>(() =>
            DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT printf('%.*c', 70000, 'a')"));
        Assert.Throws<SqliteException>(() =>
            DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT zeroblob(70000)"));

        // Value within 65536 bytes succeeds (and cell output is still capped at 200 chars).
        var ok = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT length(printf('%.*c', 60000, 'a'))");
        Assert.Equal(60000L, ok.Rows[0][0]);

        // Soft heap limit is configured on SQLite.
        Assert.Equal(DatabaseQuery.SoftHeapLimitBytes, SQLitePCL.raw.sqlite3_soft_heap_limit64(-1));
    }

    [Fact]
    public async Task CommandDispatch_ReturnsExpectedExitCodes()
    {
        using var tmp = new TempDir("sec");
        var dir = tmp.Path;
        var cfgPath = Path.Combine(dir, "accounts.json");
        var missingCfg = Path.Combine(dir, "missing.json");
        var dbPath = Path.Combine(dir, "state.db");
        File.WriteAllText(cfgPath, """
            {
              "accounts": [
                { "name": "personal", "provider": "gmail", "username": "me@example.com" }
              ]
            }
            """);

        var fakeStore = new FakeCredentialStore(isAvailable: true);
        var unavailableStore = new FakeCredentialStore(isAvailable: false);

        async Task<int> Dispatch(string[] args, ICredentialStore? store = null, Func<string, string?>? env = null, bool redirected = true) =>
            (await Cli.RunAsync(args, env, isInputRedirected: redirected, isOutputRedirected: redirected, credentialStore: store ?? fakeStore)).Code;

        // Basic parse / help / conflict exit codes.
        Assert.Equal(0, await Dispatch(["--help"]));
        Assert.Equal(0, await Dispatch(["-h"]));
        Assert.Equal(0, await Dispatch(["--schema"]));
        Assert.Equal(1, await Dispatch(["--unknown-flag"]));
        Assert.Equal(1, await Dispatch(["--limit", "0"]));
        Assert.Equal(1, await Dispatch(["--schema", "--summary"]));

        // Missing DB for --summary, --query, --set-verdict -> 1.
        Assert.Equal(1, await Dispatch(["--summary", "--config", cfgPath]));
        Assert.Equal(1, await Dispatch(["--query", "SELECT 1", "--config", cfgPath]));
        Assert.Equal(1, await Dispatch(["--set-verdict", "a@ex.com", "junk", "--config", cfgPath]));

        // Seed temp state.db and verify success + failure exit codes.
        using (var state = new StateStore(dbPath, TextWriter.Null))
        {
            state.ApplyUpdates(
                [new PendingStateUpdate("personal", "INBOX", 1, 1, 1, 1)],
                [new ScannedMessage("personal", "INBOX", 1, "a@ex.com", "Hi", DateTimeOffset.UtcNow, null, null, UidValidity: 1)]);
        }

        Assert.Equal(0, await Dispatch(["--summary", "--config", cfgPath]));
        Assert.Equal(0, await Dispatch(["--summary", "--format", "compact", "--config", cfgPath]));
        Assert.Equal(0, await Dispatch(["--summary", "--format", "md", "--config", cfgPath]));
        Assert.Equal(0, await Dispatch(["--summary", "--format", "json", "--config", cfgPath]));
        Assert.Equal(0, await Dispatch(["--query", "SELECT COUNT(*) FROM messages_unique", "--config", cfgPath]));
        Assert.Equal(1, await Dispatch(["--query", "DELETE FROM messages", "--config", cfgPath]));
        Assert.Equal(1, await Dispatch(["--query", "SELECT * FROM no_such_table", "--config", cfgPath]));
        Assert.Equal(0, await Dispatch(["--set-verdict", "a@ex.com", "keep", "--config", cfgPath], redirected: false));
        Assert.Equal(1, await Dispatch(["--set-verdict", "missing@ex.com", "keep", "--config", cfgPath], redirected: false));
        Assert.Equal(0, await Dispatch(["--set-verdict", "missing@ex.com", "keep", "--force", "--config", cfgPath], redirected: false));
        Assert.Equal(1, await Dispatch(["--set-verdict", "a@ex.com", "invalid", "--config", cfgPath], redirected: false));

        // Password & config commands.
        Assert.Equal(0, await Dispatch(["--list-passwords", "--config", cfgPath]));
        Assert.Equal(1, await Dispatch(["--list-passwords", "--config", missingCfg]));
        Assert.Equal(1, await Dispatch(["--set-password", "personal", "--config", cfgPath], redirected: true));
        Assert.Equal(1, await Dispatch(["--set-password", "unknown", "--config", cfgPath], redirected: false));
        Assert.Equal(1, await Dispatch(["--set-password", "personal", "--config", cfgPath], store: unavailableStore, redirected: false));
        Assert.Equal(1, await Dispatch(["--delete-password", "personal"], store: unavailableStore, redirected: false));
        Assert.Equal(0, await Dispatch(["--delete-password", "personal"], redirected: false));
        Assert.Equal(1, await Dispatch(["--rebind-credentials", "--config", cfgPath], store: unavailableStore, redirected: false));
        Assert.Equal(1, await Dispatch(["--config", missingCfg]));
        Assert.Equal(1, await Dispatch(["--config", cfgPath, "--account", "nonexistent"]));

        // Agent mode exit codes: 2 for disallowed, 1 for bad args, 0 for allowed.
        Func<string, string?> agentEnv = name => name switch
        {
            "OTTOZAMPE_AGENT" => "1",
            "OTTOZAMPE_HOME" => dir,
            _ => null
        };
        Assert.Equal(0, await Dispatch(["--schema"], env: agentEnv));
        Assert.Equal(0, await Dispatch(["--summary"], env: agentEnv));
        Assert.Equal(0, await Dispatch(["--query", "SELECT 1"], env: agentEnv));
        Assert.Equal(1, await Dispatch(["--query", "SELECT 1", "--rows", "999999"], env: agentEnv));
        Assert.Equal(CliDispatcher.AgentBlockedExitCode, await Dispatch([], env: agentEnv));
        Assert.Equal(CliDispatcher.AgentBlockedExitCode, await Dispatch(["--summary", "--format", "table"], env: agentEnv));
        Assert.Equal(CliDispatcher.AgentBlockedExitCode, await Dispatch(["--set-verdict", "a@ex.com", "keep"], env: agentEnv));
        Assert.Equal(CliDispatcher.AgentBlockedExitCode, await Dispatch(["--import-verdicts", "batch.csv"], env: agentEnv));
    }

    private static readonly (string Name, Regex Pattern)[] ForbiddenSourcePatterns =
    [
        ("ExpungeAsync/Expunge", new Regex(@"\bExpunge(?:Async)?\b", RegexOptions.Compiled)),
        ("MoveToAsync/MoveTo", new Regex(@"\bMoveTo(?:Async)?\b", RegexOptions.Compiled)),
        ("CopyToAsync/CopyTo", new Regex(@"\bCopyTo(?:Async)?\b", RegexOptions.Compiled)),
        ("DeleteAsync", new Regex(@"\bDeleteAsync\b", RegexOptions.Compiled)),
        ("Sync Delete", new Regex(@"(?<!_store)(?<!\bFile)(?<!\bDirectory)\.\s*Delete\b", RegexOptions.Compiled)),
        ("AddFlagsAsync/AddFlags", new Regex(@"\bAddFlags(?:Async)?\b", RegexOptions.Compiled)),
        ("RemoveFlagsAsync/RemoveFlags", new Regex(@"\bRemoveFlags(?:Async)?\b", RegexOptions.Compiled)),
        ("SetFlagsAsync/SetFlags", new Regex(@"\bSetFlags(?:Async)?\b", RegexOptions.Compiled)),
        ("StoreAsync/Store", new Regex(@"(?<=[\w\)\]])\.Store(?:Async)?\b|\.\s*Store(?:Async)?\s*\(", RegexOptions.Compiled)),
        ("StoreFlagsRequest", new Regex(@"\bStoreFlagsRequest\b", RegexOptions.Compiled)),
        ("AppendAsync", new Regex(@"\bAppendAsync\b", RegexOptions.Compiled)),
        ("Sync Append", new Regex(@"\b(?!sb\b)\w+\s*\.\s*Append\b", RegexOptions.Compiled)),
        ("SmtpClient", new Regex(@"\bSmtpClient\b", RegexOptions.Compiled)),
        ("Close(true)/CloseAsync(true)", new Regex(@"\bClose(?:Async)?\s*\(\s*(?:expunge\s*:\s*)?true\b", RegexOptions.Compiled)),
        ("SetLabelsAsync/SetLabels", new Regex(@"\bSetLabels(?:Async)?\b", RegexOptions.Compiled)),
        ("ReplaceAsync", new Regex(@"\bReplaceAsync\b", RegexOptions.Compiled)),
        ("Sync Replace", new Regex(@"(?<!\bpassword)(?<!Regex)(?<!\bSanitizeForTerminal\([^)]*\))\.\s*Replace\b", RegexOptions.Compiled)),
        ("RenameAsync/Rename", new Regex(@"\bRename(?:Async)?\b", RegexOptions.Compiled)),
        ("Subscribe/Unsubscribe", new Regex(@"\.\s*(?:Sub|Unsub)scribe(?:Async)?\b", RegexOptions.Compiled)),
        ("SetMetadata/SetQuota", new Regex(@"\bSet(?:Metadata|Quota)(?:Async)?\b", RegexOptions.Compiled)),
        ("AccessRights/RemoveAccess", new Regex(@"\b(?:(?:Set|Add|Remove)AccessRights|RemoveAccess)(?:Async)?\b", RegexOptions.Compiled)),
        ("GetMessageAsync/GetMessage", new Regex(@"\bGetMessage(?:Async)?\b", RegexOptions.Compiled)),
        ("GetBodyPartAsync/GetBodyPart", new Regex(@"\bGetBodyPart(?:Async)?\b", RegexOptions.Compiled)),
        ("GetStreamAsync/GetStream", new Regex(@"\bGetStream(?:Async)?\b", RegexOptions.Compiled)),
        ("Numeric FolderAccess cast", new Regex(@"\(\s*FolderAccess\s*\)\s*(?:0x[0-9a-fA-F]+|\d+)", RegexOptions.Compiled)),
        ("Dynamic FolderAccess conversion", new Regex(@"\bEnum\s*\.\s*(?:ToObject|Parse)\b[^;\n]*\bFolderAccess\b", RegexOptions.Compiled)),
        ("System.Reflection", new Regex(@"\bSystem\s*\.\s*Reflection\b", RegexOptions.Compiled)),
        ("Reflection method lookup", new Regex(@"\.\s*(?:GetMethod(?:s)?|InvokeMember)\s*\(", RegexOptions.Compiled))
    ];

    private static readonly (string Name, Regex Pattern)[] LabelerOnlySourcePatterns =
    [
        ("FolderAccess.ReadWrite", new Regex(@"\bFolderAccess\s*\.\s*ReadWrite\b", RegexOptions.Compiled)),
        ("AddLabelsAsync/AddLabels", new Regex(@"\bAddLabels(?:Async)?\b", RegexOptions.Compiled)),
        ("RemoveLabelsAsync/RemoveLabels", new Regex(@"\bRemoveLabels(?:Async)?\b", RegexOptions.Compiled)),
        ("CreateAsync", new Regex(@"\bCreateAsync\b", RegexOptions.Compiled)),
        ("Sync Create", new Regex(@"(?<!\bAnsiConsole)(?<!\bstring)\.\s*Create\s*\(", RegexOptions.Compiled))
    ];

    private static readonly (string Name, Regex Pattern, string[] AllowedFiles)[] ScopedSourcePatterns =
    [
        ("IMessageLabeler write method", new Regex(@"\b(?:AddLabel|RemoveLabel|EnsureLabelExists|OpenFolderReadWrite)Async\b", RegexOptions.Compiled), ["GmailLabeler.cs", "CleanupRunner.cs"]),
        ("new GmailLabeler", new Regex(@"\bnew\s+GmailLabeler\s*\(", RegexOptions.Compiled), ["Program.cs"])
    ];

    private static List<string> ScanSourceText(string fileName, string text, out bool foundReadWrite)
    {
        var violations = new List<string>();
        foundReadWrite = false;

        foreach (var (name, regex) in ForbiddenSourcePatterns)
        {
            if (regex.IsMatch(text))
                violations.Add($"{fileName}: forbidden mailbox/reflection API '{name}' referenced.");
        }

        foreach (var (name, regex) in LabelerOnlySourcePatterns)
        {
            if (regex.IsMatch(text))
            {
                if (!string.Equals(fileName, "GmailLabeler.cs", StringComparison.OrdinalIgnoreCase))
                    violations.Add($"{fileName}: '{name}' is only permitted in GmailLabeler.cs.");
                else if (name == "FolderAccess.ReadWrite")
                    foundReadWrite = true;
            }
        }

        foreach (var (name, regex, allowedFiles) in ScopedSourcePatterns)
        {
            if (regex.IsMatch(text) && !allowedFiles.Any(f => string.Equals(fileName, f, StringComparison.OrdinalIgnoreCase)))
                violations.Add($"{fileName}: '{name}' is only permitted in {string.Join(", ", allowedFiles)}.");
        }

        return violations;
    }

    [Fact]
    public void SourceScan_ForbidsDestructiveMailboxApis_AndIsolatesReadWriteToGmailLabeler()
    {
        var srcDir = Path.Combine(FindRepoRoot(), "src");
        var csFiles = Directory.GetFiles(srcDir, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                     && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.NotEmpty(csFiles);

        var violations = new List<string>();
        bool foundReadWriteInLabeler = false;

        foreach (var file in csFiles)
        {
            var fileName = Path.GetFileName(file);
            var text = File.ReadAllText(file);
            violations.AddRange(ScanSourceText(fileName, text, out var hasRw));
            if (hasRw)
                foundReadWriteInLabeler = true;
        }

        Assert.True(foundReadWriteInLabeler, "Expected FolderAccess.ReadWrite inside GmailLabeler.cs.");
        Assert.True(violations.Count == 0, "Source-scan violations:\n" + string.Join("\n", violations));
    }

    [Fact]
    public async Task CredentialStore_RealWindowsStoreOnlyConstructedByEntryPoint_NullStoreNeverFallsBack()
    {
        var srcDir = Path.Combine(FindRepoRoot(), "src");
        var constructions = Directory.GetFiles(srcDir, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .SelectMany(p => Regex.Matches(File.ReadAllText(p), @"\bnew\s+WindowsCredentialStore\s*\(").Select(_ => Path.GetFileName(p)))
            .ToList();
        Assert.Equal(["Program.cs"], constructions);
        var programText = File.ReadAllText(Path.Combine(srcDir, "OttoZampe", "Program.cs"));
        Assert.Contains("CliDispatcher.RunAsync(args, credentialStore: new WindowsCredentialStore())", programText);

        // Without an injected store, a credential command must fail before any credential lookup or deletion.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Cli.RunAsync(
            ["--delete-password", "made-up-test-account"],
            isInputRedirected: false, isOutputRedirected: false));
        Assert.Contains("No credential store configured", ex.Message);
    }

    [Theory]
    [InlineData("await folder.CloseAsync(true, ct);")]
    [InlineData("folder.Close(true);")]
    [InlineData("await folder.SetLabelsAsync(uids, new[]{\"x\"}, true, ct);")]
    [InlineData("folder.SetLabels(uids, labels, true);")]
    [InlineData("await folder.ReplaceAsync(uid, msg, ct);")]
    [InlineData("folder.Replace(uid, msg);")]
    [InlineData("await folder.RenameAsync(parent, \"x\", ct);")]
    [InlineData("folder.Rename(parent, \"x\");")]
    [InlineData("folder.Delete();")]
    [InlineData("folder.Append(msg);")]
    [InlineData("await folder.OpenAsync((FolderAccess)2, ct);")]
    [InlineData("Func<IList<UniqueId>,CancellationToken,Task> f = folder.ExpungeAsync;")]
    [InlineData("using System.Reflection;")]
    [InlineData("typeof(ImapFolder).GetMethod(\"Expu\" + \"ngeAsync\");")]
    [InlineData("folder.AddLabels(uids, labels, true);")]
    [InlineData("folder.RemoveLabels(uids, labels, true);")]
    [InlineData("folder.Create(\"x\", true);")]
    [InlineData("GetFolder(x).Replace(uid, msg);")]
    [InlineData("await folder.SubscribeAsync(ct);")]
    [InlineData("folder.Subscribe();")]
    [InlineData("await folder.UnsubscribeAsync(ct);")]
    [InlineData("folder.Unsubscribe();")]
    [InlineData("await folder.SetMetadataAsync(tags, ct);")]
    [InlineData("folder.SetMetadata(tags);")]
    [InlineData("await folder.SetQuotaAsync(quota, ct);")]
    [InlineData("folder.SetQuota(quota);")]
    [InlineData("await folder.SetAccessRightsAsync(id, rights, ct);")]
    [InlineData("folder.AddAccessRights(id, rights);")]
    [InlineData("await folder.RemoveAccessRightsAsync(id, rights, ct);")]
    [InlineData("folder.RemoveAccess(id);")]
    [InlineData("await labeler.AddLabelAsync(uids, label, ct);")]
    [InlineData("await labeler.RemoveLabelAsync(uids, label, ct);")]
    [InlineData("await labeler.EnsureLabelExistsAsync(label, ct);")]
    [InlineData("await labeler.OpenFolderReadWriteAsync(folder, ct);")]
    [InlineData("using var l = new GmailLabeler(acc, pwd);")]
    [InlineData("await folder.GetMessageAsync(uid, ct);")]
    [InlineData("folder.GetMessage(uid);")]
    [InlineData("await folder.GetBodyPartAsync(uid, part, ct);")]
    [InlineData("folder.GetBodyPart(uid, part);")]
    [InlineData("await folder.GetStreamAsync(uid, part, ct);")]
    [InlineData("folder.GetStream(uid, part);")]
    public void SourceScan_CatchesBypassSnippetsOutsideGmailLabeler(string snippet)
    {
        var violations = ScanSourceText("OtherFile.cs", snippet, out _);
        Assert.NotEmpty(violations);
    }
}
