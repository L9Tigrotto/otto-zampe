using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MailKit;
using OttoZampe;
using Spectre.Console;

namespace OttoZampe.Tests;

internal static class CleanupFixtures
{
    public const string AllFolder = "[Gmail]/All Mail";
    public static readonly DateTimeOffset NowUtc = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset OldDate = NowUtc.AddDays(-60);
    public static readonly DateTimeOffset RecentDate = NowUtc.AddDays(-5);

    public static ScannedMessage MakePromoMessage(
        string account,
        string sender,
        uint uid,
        ulong? gmMsgId = null,
        ulong? gmThreadId = null,
        DateTimeOffset? date = null,
        string subject = "Weekly deals 50% off",
        string folder = AllFolder,
        uint uidValidity = 100,
        string? listUnsub = "<mailto:unsub@promo.example>",
        IReadOnlyList<string>? labels = null,
        bool isConversation = false,
        string? inReplyTo = null) =>
        new(
            Account: account,
            Folder: folder,
            Uid: uid,
            FromAddress: sender,
            Subject: subject,
            Date: date ?? OldDate,
            ListUnsubscribe: listUnsub,
            ListId: null,
            GmailMessageId: gmMsgId ?? (10_000UL + uid),
            GmailThreadId: gmThreadId ?? (20_000UL + uid),
            InReplyTo: inReplyTo,
            UidValidity: uidValidity,
            GmailLabels: labels ?? ["\\Inbox"],
            IsConversation: isConversation);

    public static string WriteAccountsConfig(string dir, string accountName = "personal", string username = "me@example.com")
    {
        var cfgPath = Path.Combine(dir, "accounts.json");
        File.WriteAllText(cfgPath, $$"""
            {
              "accounts": [
                {
                  "name": "{{accountName}}",
                  "provider": "gmail",
                  "username": "{{username}}",
                  "folders": ["all"]
                }
              ]
            }
            """);
        return cfgPath;
    }

    public static LiveMessageMetadata LivePromo(uint uid, ulong gmMsgId, ulong threadId, string sender = "promo@shop.example", DateTimeOffset? date = null) =>
        new(uid, gmMsgId, threadId, sender, date ?? OldDate, MessageFlags.None, ["\\Inbox"], "Weekly deals 50% off");

    // Threads: 7001 = UIDs 1,2; 7002 = UIDs 3,4; 7003 = UID 5. Snapshot (last_uid) = 5.
    public static (string DbPath, AccountConfig Account, string PlanId, FakeMessageLabeler Fake) SeedFiveMessageThreadPlan(string dir)
    {
        var dbPath = Path.Combine(dir, "state.db");
        var account = ConfigLoader.Load(WriteAccountsConfig(dir, "personal", "me@example.com"))[0];
        ulong[] threads = [7001, 7001, 7002, 7002, 7003];
        var fake = new FakeMessageLabeler { LiveUidValidity = 100 };
        using (var store = new StateStore(dbPath, TextWriter.Null))
        {
            var msgs = new List<ScannedMessage>();
            for (uint u = 1; u <= 5; u++)
            {
                msgs.Add(MakePromoMessage("personal", "promo@shop.example", u, gmMsgId: 1000UL + u, gmThreadId: threads[u - 1]));
                fake.LiveMessages[u] = LivePromo(u, 1000UL + u, threads[u - 1]);
            }
            store.ApplyUpdates([new PendingStateUpdate("personal", AllFolder, 100, 1, 5, 5)], msgs);
            store.SetVerdict("promo@shop.example", "junk", null, source: "agent");
        }

        var plan = CleanupPlanner.CreatePlan(dbPath, CleanupPolicy.Default, new PlanOptions(), NowUtc);
        Assert.Equal(5, plan.TotalEligibleMessages);
        return (dbPath, account, plan.PlanId!, fake);
    }

    public static string StripAnsi(string text) => Regex.Replace(text, @"\x1b\[[0-9;?]*[A-Za-z]", "");

    public static (ConsoleUi Ui, StringWriter Out, StringWriter Err) CreateRichUi(bool ansi = true, int width = 160)
    {
        var outW = new StringWriter();
        var errW = new StringWriter();
        IAnsiConsole Make(StringWriter w)
        {
            var c = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = ansi ? AnsiSupport.Yes : AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = ansi ? InteractionSupport.Yes : InteractionSupport.No,
                Out = new AnsiConsoleOutput(w)
            });
            c.Profile.Width = width;
            c.Profile.Capabilities.Unicode = false;
            return c;
        }

        return (new ConsoleUi(Make(outW), Make(errW), plain: false, plainOut: outW, plainErr: errW), outW, errW);
    }

    public static string FindRepoRoot([CallerFilePath] string callerFilePath = "")
    {
        if (string.IsNullOrWhiteSpace(callerFilePath))
            throw new DirectoryNotFoundException("CallerFilePath was empty; could not locate repository root (OttoZampe.slnx).");

        var startDir = Path.GetDirectoryName(Path.GetFullPath(callerFilePath));
        var dir = startDir is null ? null : new DirectoryInfo(startDir);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OttoZampe.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException($"Could not locate repository root (OttoZampe.slnx) walking up from '{callerFilePath}'.");
    }
}
