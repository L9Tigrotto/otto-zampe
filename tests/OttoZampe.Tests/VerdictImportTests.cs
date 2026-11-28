using System.Text;
using Microsoft.Data.Sqlite;
using OttoZampe;
using Spectre.Console;
using Xunit;

namespace OttoZampe.Tests;

public class VerdictImportTests
{
    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "ottozampe-import-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Ignore transient file locks on Windows temp cleanup.
        }
    }

    private static (string DbPath, string CfgPath) SeedDatabase(string dir, params string[] senders)
    {
        var dbPath = Path.Combine(dir, "state.db");
        var cfgPath = Path.Combine(dir, "accounts.json");
        var t0 = new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);

        using var store = new StateStore(dbPath, TextWriter.Null);
        var messages = senders
            .Select((s, idx) => new ScannedMessage("p", "INBOX", (uint)(idx + 1), s, $"Subj {idx}", t0.AddMinutes(idx), null, null, UidValidity: 1))
            .ToList();
        if (messages.Count > 0)
            store.ApplyUpdates([new PendingStateUpdate("p", "INBOX", 1, 1, (uint)messages.Count, messages.Count)], messages);

        return (dbPath, cfgPath);
    }

    private static async Task<(int Code, string Out, string Err)> RunCli(
        string[] args,
        Func<string, string?>? env = null)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await CliDispatcher.RunAsync(args, o, e, env ?? (_ => null), isInputRedirected: true);
        return (code, o.ToString(), e.ToString());
    }

    private static long ScalarLong(string dbPath, string sql)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Fact]
    public async Task ImportVerdicts_ValidImportRecordsProposals_AndApproveMarksHuman()
    {
        var dir = CreateTempDir();
        try
        {
            var (dbPath, cfgPath) = SeedDatabase(dir, "a@ex.com", "b@ex.com", "c@ex.com", "d@ex.com");
            var csvPath = Path.Combine(dir, "proposals.csv");
            File.WriteAllText(csvPath, """
                sender_address,verdict,note
                a@ex.com,keep,bank alerts
                b@ex.com,JUNK,marketing promos
                c@ex.com,Mixed,promos and order receipts
                d@ex.com,Unsure,
                """);

            // Default import records assistant proposals (source='agent', approved_by NULL)
            var (code1, out1, err1) = await RunCli(["--import-verdicts", csvPath, "--config", cfgPath, "--plain"]);
            Assert.Equal(0, code1);
            Assert.Equal("", err1);
            Assert.Contains("proposals", out1, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("keep:    1", out1);
            Assert.Contains("junk:    1", out1);
            Assert.Contains("mixed:   1", out1);
            Assert.Contains("unsure:  1", out1);
            Assert.Contains("imported:                 4", out1);
            Assert.Contains("skipped (human-approved): 0", out1);
            Assert.Contains("rejected:                 0", out1);

            var qProposals = DatabaseQuery.ExecuteReadOnlyQuery(
                dbPath,
                "SELECT sender_address, verdict, note, source, approved_by, approved_at FROM verdicts ORDER BY sender_address");
            Assert.Equal(4, qProposals.Rows.Count);
            foreach (var row in qProposals.Rows)
            {
                Assert.Equal("agent", row[3]);
                Assert.Null(row[4]);
                Assert.Null(row[5]);
            }
            Assert.Equal("keep", qProposals.Rows[0][1]);
            Assert.Equal("bank alerts", qProposals.Rows[0][2]);
            Assert.Equal("junk", qProposals.Rows[1][1]);
            Assert.Equal("mixed", qProposals.Rows[2][1]);
            Assert.Equal("unsure", qProposals.Rows[3][1]);
            Assert.Null(qProposals.Rows[3][2]);

            // --approve records human decisions (source='cli', approved_by='human', approved_at set) and overwrites agent proposals
            var (code2, out2, _) = await RunCli(["--import-verdicts", csvPath, "--approve", "--config", cfgPath, "--plain"]);
            Assert.Equal(0, code2);
            Assert.Contains("human-approved", out2, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("imported:                 4", out2);

            var qApproved = DatabaseQuery.ExecuteReadOnlyQuery(
                dbPath,
                "SELECT sender_address, source, approved_by, approved_at FROM verdicts ORDER BY sender_address");
            Assert.Equal(4, qApproved.Rows.Count);
            foreach (var row in qApproved.Rows)
            {
                Assert.Equal("cli", row[1]);
                Assert.Equal("human", row[2]);
                Assert.NotNull(row[3]);
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ImportVerdicts_HumanApprovedSkippedWithoutOverwriteHuman_AndOverwrittenWithIt()
    {
        var dir = CreateTempDir();
        try
        {
            var (dbPath, cfgPath) = SeedDatabase(dir, "human@ex.com", "agent@ex.com", "legacy@ex.com");
            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                store.SetVerdict("human@ex.com", "keep", "human set", source: "cli");
                store.SetVerdict("agent@ex.com", "unsure", "agent proposal", source: "agent");
            }
            // Seed legacy source='cli' with approved_by=NULL as well.
            using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                raw.Open();
                using var cmd = raw.CreateCommand();
                cmd.CommandText = "INSERT INTO verdicts VALUES ('legacy@ex.com', 'keep', 'legacy', '2026-11-25T10:00:00Z', 'cli', NULL, NULL);";
                cmd.ExecuteNonQuery();
            }

            var csvPath = Path.Combine(dir, "batch.csv");
            File.WriteAllText(csvPath, """
                sender_address,verdict,note
                human@ex.com,junk,new proposal
                legacy@ex.com,junk,new proposal 2
                agent@ex.com,junk,updated proposal
                """);

            // Without --overwrite-human: human@ex.com and legacy@ex.com skipped; agent@ex.com updated
            var (c1, out1, _) = await RunCli(["--import-verdicts", csvPath, "--config", cfgPath]);
            Assert.Equal(0, c1);
            Assert.Contains("imported:                 1", out1);
            Assert.Contains("skipped (human-approved): 2", out1);
            Assert.Contains("--overwrite-human", out1);

            var q1 = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT sender_address, verdict, source FROM verdicts ORDER BY sender_address");
            Assert.Equal("junk", q1.Rows[0][1]); // agent@ex.com updated
            Assert.Equal("keep", q1.Rows[1][1]); // human@ex.com preserved
            Assert.Equal("keep", q1.Rows[2][1]); // legacy@ex.com preserved

            // Even with --approve, without --overwrite-human existing human-approved rows are still skipped
            var (c1b, out1b, _) = await RunCli(["--import-verdicts", csvPath, "--approve", "--config", cfgPath]);
            Assert.Equal(0, c1b);
            Assert.Contains("skipped (human-approved): 2", out1b);
            Assert.Equal("keep", DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT verdict FROM verdicts WHERE sender_address='human@ex.com'").Rows[0][0]);

            // With --overwrite-human: human-approved rows ARE overwritten
            var (c2, out2, _) = await RunCli(["--import-verdicts", csvPath, "--approve", "--overwrite-human", "--config", cfgPath]);
            Assert.Equal(0, c2);
            Assert.Contains("imported:                 3", out2);
            Assert.Contains("skipped (human-approved): 0", out2);

            var q2 = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT sender_address, verdict, source, approved_by FROM verdicts ORDER BY sender_address");
            foreach (var row in q2.Rows)
            {
                Assert.Equal("junk", row[1]);
                Assert.Equal("cli", row[2]);
                Assert.Equal("human", row[3]);
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ImportVerdicts_UnknownSenderRejectedUnlessForce_AndInvalidVerdictRejectedWithLineNumber()
    {
        var dir = CreateTempDir();
        try
        {
            var (dbPath, cfgPath) = SeedDatabase(dir, "known@ex.com");
            var csvPath = Path.Combine(dir, "mixed-validity.csv");
            File.WriteAllText(csvPath,
                "sender_address,verdict,note\n" +
                "known@ex.com,keep,valid row\n" +
                "unknown@ex.com,junk,not in messages\n" +
                "known@ex.com,spam,invalid verdict\n" +
                ",keep,empty sender\n" +
                "known@ex.com,keep,unquoted,comma\n");

            var (c1, out1, _) = await RunCli(["--import-verdicts", csvPath, "--config", cfgPath]);
            Assert.Equal(0, c1);
            Assert.Contains("imported:                 1", out1);
            Assert.Contains("rejected:                 4", out1);
            Assert.Contains("line 3:", out1);
            Assert.Contains("not found in messages", out1);
            Assert.Contains("line 4:", out1);
            Assert.Contains("invalid verdict", out1);
            Assert.Contains("line 5:", out1);
            Assert.Contains("line 6:", out1);

            // Valid row was still imported!
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));
            Assert.Equal("keep", DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT verdict FROM verdicts WHERE sender_address='known@ex.com'").Rows[0][0]);

            // With --force, unknown@ex.com is imported while syntax/verdict errors are still rejected
            var (c2, out2, _) = await RunCli(["--import-verdicts", csvPath, "--force", "--config", cfgPath]);
            Assert.Equal(0, c2);
            Assert.Contains("imported:                 2", out2);
            Assert.Contains("rejected:                 3", out2);
            Assert.Equal(2L, ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));
            Assert.Equal("junk", DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT verdict FROM verdicts WHERE sender_address='unknown@ex.com'").Rows[0][0]);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ImportVerdicts_QuotingBomCrlfCommentsBlankLines_AndAddressNormalization()
    {
        var dir = CreateTempDir();
        try
        {
            var (dbPath, cfgPath) = SeedDatabase(dir, "news@example.com", "shop@example.com");
            var csvPath = Path.Combine(dir, "bom-crlf.csv");
            var csvText =
                "# leading comment\r\n" +
                "\r\n" +
                "sender_address,verdict,note\r\n" +
                "   \r\n" +
                "# middle comment\r\n" +
                "NEWS\u200B@Example.COM,junk,\"promotional, weekly \"\"deals\"\" newsletter\"\r\n" +
                "Shop Display <SHOP\uFEFF@example.com>,mixed,\"promos, plus receipts\"\r\n" +
                "\r\n";
            // Write with explicit UTF-8 BOM
            var bomBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetPreamble();
            var bodyBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(csvText);
            File.WriteAllBytes(csvPath, [.. bomBytes, .. bodyBytes]);

            var (code, out1, err1) = await RunCli(["--import-verdicts", csvPath, "--config", cfgPath]);
            Assert.Equal(0, code);
            Assert.Equal("", err1);
            Assert.Contains("imported:                 2", out1);
            Assert.Contains("rejected:                 0", out1);

            var q = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT sender_address, verdict, note FROM verdicts ORDER BY sender_address");
            Assert.Equal(2, q.Rows.Count);
            Assert.Equal("news@example.com", q.Rows[0][0]);
            Assert.Equal("junk", q.Rows[0][1]);
            Assert.Equal("promotional, weekly \"deals\" newsletter", q.Rows[0][2]);
            Assert.Equal("shop@example.com", q.Rows[1][0]);
            Assert.Equal("mixed", q.Rows[1][1]);
            Assert.Equal("promos, plus receipts", q.Rows[1][2]);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ImportVerdicts_NoteSanitization200Cap_AndHostileCellsStoredSanitized()
    {
        var dir = CreateTempDir();
        try
        {
            var (dbPath, cfgPath) = SeedDatabase(dir, "hostile@ex.com", "long@ex.com");
            var tagA = new Rune(0xE0041).ToString();
            var hostileNote = "[red]Promo | offer[/]\r\nLine2\t\u200B\u202E" + tagA + " end";
            var longNote = new string('x', 260);
            var csvPath = Path.Combine(dir, "hostile.csv");
            File.WriteAllText(csvPath,
                "sender_address,verdict,note\n" +
                $"hostile@ex.com,junk,\"{hostileNote}\"\n" +
                $"long@ex.com,keep,{longNote}\n" +
                $"hostile@ex.com,\"[bold]bad|verdict[/]\r\n\u200B\u202E{tagA}\",note\n");

            var (code, outPlain, _) = await RunCli(["--import-verdicts", csvPath, "--config", cfgPath, "--plain"]);
            Assert.Equal(0, code);
            Assert.Contains("imported:                 2", outPlain);
            Assert.Contains("rejected:                 1", outPlain);
            Assert.DoesNotContain("\u200B", outPlain, StringComparison.Ordinal);
            Assert.DoesNotContain("\u202E", outPlain, StringComparison.Ordinal);
            Assert.DoesNotContain(tagA, outPlain, StringComparison.Ordinal);

            // Verify stored notes in SQLite: sanitized (no newlines/invisibles) and capped at 200 chars.
            var q = DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT sender_address, note FROM verdicts ORDER BY sender_address");
            Assert.Equal(2, q.Rows.Count);
            var storedHostile = Assert.IsType<string>(q.Rows[0][1]);
            Assert.Equal("[red]Promo | offer[/]  Line2  end", storedHostile);
            Assert.DoesNotContain("\r", storedHostile, StringComparison.Ordinal);
            Assert.DoesNotContain("\n", storedHostile, StringComparison.Ordinal);
            Assert.DoesNotContain("\u200B", storedHostile, StringComparison.Ordinal);
            Assert.DoesNotContain("\u202E", storedHostile, StringComparison.Ordinal);
            Assert.DoesNotContain(tagA, storedHostile, StringComparison.Ordinal);

            var storedLong = Assert.IsType<string>(q.Rows[1][1]);
            Assert.Equal(StateStore.MaxVerdictNoteLength, storedLong.Length);
            Assert.EndsWith("...", storedLong);

            // Compact query neutralizes pipes in the stored note and stays single-line per row.
            var compact = DatabaseQuery.FormatQueryCompact(
                DatabaseQuery.ExecuteReadOnlyQuery(dbPath, "SELECT sender_address, note FROM verdicts WHERE sender_address='hostile@ex.com'"));
            Assert.Contains("[red]Promo / offer[/]", compact);

            // Rich Spectre rendering of summary with hostile rejection text does not crash on markup.
            using var store = new StateStore(dbPath, TextWriter.Null);
            var dryResult = store.ImportVerdicts(VerdictImporter.ParseFile(csvPath), dryRun: true);
            var richOut = new StringWriter();
            var richConsole = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(richOut)
            });
            richConsole.Profile.Width = 140;
            var richUi = new ConsoleUi(richConsole, richConsole, plain: false);
            richUi.WriteVerdictImportSummary(dryResult);
            Assert.Contains("Verdict Import Summary", richOut.ToString());
            Assert.Contains("bad|verdict", richOut.ToString());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ImportVerdicts_SizeAndRowLimitsEnforced()
    {
        var dir = CreateTempDir();
        try
        {
            var (dbPath, cfgPath) = SeedDatabase(dir, "a@ex.com");

            // > 1 MB file rejected, nothing written
            var bigCsv = Path.Combine(dir, "too-big.csv");
            var header = "sender_address,verdict,note\n";
            var filler = new string('a', VerdictImporter.MaxFileBytes + 10);
            File.WriteAllText(bigCsv, header + filler);

            var (bigCode, _, bigErr) = await RunCli(["--import-verdicts", bigCsv, "--force", "--config", cfgPath]);
            Assert.Equal(1, bigCode);
            Assert.Contains("1 MB", bigErr);
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));

            // 5001 data rows rejected, nothing written
            var tooManyCsv = Path.Combine(dir, "too-many.csv");
            var sb = new StringBuilder();
            sb.AppendLine("sender_address,verdict,note");
            for (int i = 0; i < VerdictImporter.MaxDataRows + 1; i++)
                sb.AppendLine($"a@ex.com,keep,n");
            File.WriteAllText(tooManyCsv, sb.ToString());

            var (rowsCode, _, rowsErr) = await RunCli(["--import-verdicts", tooManyCsv, "--config", cfgPath]);
            Assert.Equal(1, rowsCode);
            Assert.Contains("5000", rowsErr);
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ImportVerdicts_DryRunWritesNothing()
    {
        var dir = CreateTempDir();
        try
        {
            var (dbPath, cfgPath) = SeedDatabase(dir, "a@ex.com", "b@ex.com");
            var csvPath = Path.Combine(dir, "dry.csv");
            File.WriteAllText(csvPath, """
                sender_address,verdict,note
                a@ex.com,keep,important
                b@ex.com,junk,promo
                """);

            var (code, out1, err1) = await RunCli(["--import-verdicts", csvPath, "--dry-run", "--config", cfgPath]);
            Assert.Equal(0, code);
            Assert.Equal("", err1);
            Assert.Contains("Dry run", out1, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("keep:    1", out1);
            Assert.Contains("junk:    1", out1);
            Assert.Contains("imported:                 2", out1);
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ImportVerdicts_SingleTransaction_InjectedFailureRollsBackEverything()
    {
        var dir = CreateTempDir();
        try
        {
            var (dbPath, cfgPath) = SeedDatabase(dir, "first@ex.com", "second@ex.com", "third@ex.com");

            // Inject a SQLite trigger failure on the 2nd inserted row to verify full transaction rollback.
            using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                raw.Open();
                using var cmd = raw.CreateCommand();
                cmd.CommandText = """
                    CREATE TRIGGER fail_on_second_verdict
                    BEFORE INSERT ON verdicts
                    WHEN NEW.sender_address = 'second@ex.com'
                    BEGIN
                        SELECT RAISE(ABORT, 'injected transaction failure');
                    END;
                    """;
                cmd.ExecuteNonQuery();
            }

            var csvPath = Path.Combine(dir, "tx.csv");
            File.WriteAllText(csvPath, """
                sender_address,verdict,note
                first@ex.com,keep,row 1
                second@ex.com,junk,row 2 triggers failure
                third@ex.com,mixed,row 3
                """);

            var (code, _, err) = await RunCli(["--import-verdicts", csvPath, "--config", cfgPath]);
            Assert.Equal(1, code);
            Assert.Contains("injected transaction failure", err);
            Assert.Equal(0L, ScalarLong(dbPath, "SELECT COUNT(*) FROM verdicts;"));
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ImportVerdicts_RefusedInAgentMode_AndRejectsMissingDb_AndCapsDisplayedRejectionsAt20()
    {
        var dir = CreateTempDir();
        try
        {
            var cfgPath = Path.Combine(dir, "accounts.json");
            var missingDb = Path.Combine(dir, "state.db");
            var csvPath = Path.Combine(dir, "many-bad.csv");

            var sb = new StringBuilder();
            sb.AppendLine("sender_address,verdict,note");
            for (int i = 1; i <= 25; i++)
                sb.AppendLine($"u{i}@ex.com,bogus,bad {i}");
            File.WriteAllText(csvPath, sb.ToString());

            // 1) Refused in agent mode via env var and --agent flag with exit code 2
            Func<string, string?> agentEnv = name => name switch
            {
                "OTTOZAMPE_AGENT" => "1",
                "OTTOZAMPE_HOME" => dir,
                _ => null
            };
            var (codeEnv, _, errEnv) = await RunCli(["--import-verdicts", csvPath], agentEnv);
            Assert.Equal(CliDispatcher.AgentBlockedExitCode, codeEnv);
            Assert.Contains("not allowed in agent mode", errEnv, StringComparison.OrdinalIgnoreCase);

            var (codeFlag, _, errFlag) = await RunCli(["--agent", "--import-verdicts", csvPath]);
            Assert.Equal(CliDispatcher.AgentBlockedExitCode, codeFlag);
            Assert.Contains("not allowed in agent mode", errFlag, StringComparison.OrdinalIgnoreCase);

            // 2) Missing state.db fails with code 1 and does not create state.db
            var (missCode, _, missErr) = await RunCli(["--import-verdicts", csvPath, "--config", cfgPath]);
            Assert.Equal(1, missCode);
            Assert.Contains("Database not found", missErr);
            Assert.False(File.Exists(missingDb));

            // 3) Rejection display capped at first 20 lines with "... and 5 more"
            SeedDatabase(dir, "ok@ex.com");
            var (capCode, capOut, _) = await RunCli(["--import-verdicts", csvPath, "--config", cfgPath, "--plain"]);
            Assert.Equal(0, capCode);
            Assert.Contains("rejected:                 25", capOut);
            Assert.Contains("first 20 of 25", capOut);
            Assert.Contains("line 21:", capOut); // 20th data row (line 1 is header)
            Assert.DoesNotContain("line 22:", capOut);
            Assert.Contains("and 5 more", capOut);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }
}
