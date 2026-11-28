using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OttoZampe;
using Spectre.Console;

namespace OttoZampe.Tests;

public class EvidenceAndMatcherTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ottozampe-ev-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }

    private static long ScalarLong(string dbPath, string sql)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Theory]
    [InlineData("La tua password \u00E8 stata modificata")]
    [InlineData("I tuoi dati di pagamento sono stati aggiornati")]
    [InlineData("Completa la tua richiesta di reimpostazione della password")]
    [InlineData("Il tuo biglietto - Go International Online")]
    [InlineData("Aggiornamento sicurezza account")]
    [InlineData("Your verification code is 482910")]
    [InlineData("Order confirmation #99182")]
    [InlineData("Receipt for your payment")]
    [InlineData("Your invoice is ready")]
    [InlineData("New sign-in to your Windows account")]
    [InlineData("Subscription renewal notice")]
    [InlineData("Your settings were saved - account update")]
    public void TransactionalMatcher_DetectsRealTransactionalSubjects(string subject)
    {
        Assert.True(TransactionalSubjectMatcher.IsTransactional(subject), $"Expected transactional: {subject}");
        Assert.False(TransactionalSubjectMatcher.IsPromotional(subject), $"Expected non-promotional: {subject}");
    }

    [Theory]
    [InlineData("Leonardo, risparmia 4\u20AC sul prossimo ordine")]
    [InlineData("Consegna a 0\u20AC su ristoranti per ordini sopra i 25\u20AC")]
    [InlineData("Spedizione gratuita con eBay Spedizioni!")]
    [InlineData("Last days! 50\u20AC on Bags & Accessories")]
    [InlineData("FREE Webinar: Creating stylized Character Design")]
    [InlineData("Sconto 30% sulla nuova collezione")]
    [InlineData("Offerta speciale: spedizione gratis oggi")]
    [InlineData("Il tuo codice sconto personale")]
    [InlineData("Up to 60% off everything")]
    public void TransactionalMatcher_RejectsPromotionalAndWeakPromoMixedSubjectsAsNotTransactional(string subject)
    {
        Assert.False(TransactionalSubjectMatcher.IsTransactional(subject), $"Expected NOT transactional: {subject}");
        Assert.True(TransactionalSubjectMatcher.IsPromotional(subject), $"Expected promotional: {subject}");
    }

    [Fact]
    public void TransactionalMatcher_WordBoundariesAvoidSubstringFalsePositives_AndEmptyFailsSafe()
    {
        // 'win' inside Windows/twin/winter, 'free' inside freedom, 'save' inside saved, bare 'off'/'premio' dropped from promo
        Assert.False(TransactionalSubjectMatcher.IsPromotional("Windows security alert"));
        Assert.True(TransactionalSubjectMatcher.IsTransactional("Windows security alert"));

        Assert.True(TransactionalSubjectMatcher.IsTransactional("Official office receipt for 50\u20AC"));

        Assert.False(TransactionalSubjectMatcher.IsPromotional("Freedom ticket booking confirmed"));
        Assert.True(TransactionalSubjectMatcher.IsTransactional("Freedom ticket booking confirmed"));

        Assert.False(TransactionalSubjectMatcher.IsPromotional("Twin invoice saved"));
        Assert.True(TransactionalSubjectMatcher.IsTransactional("Twin invoice saved"));

        // Strong terms are NEVER vetoed by promo words
        Assert.True(TransactionalSubjectMatcher.IsTransactional("Win a coupon for your next order confirmation"));
        Assert.True(TransactionalSubjectMatcher.IsTransactional("Sbrigati! Ottieni un rimborso del tuo carrello durante questo weekend!"));

        // Neutral subjects match neither
        Assert.False(TransactionalSubjectMatcher.IsTransactional("Hello from Leonardo"));
        Assert.False(TransactionalSubjectMatcher.IsPromotional("Hello from Leonardo"));

        // Empty / whitespace / invisible-only subjects fail safe as transactional
        Assert.True(TransactionalSubjectMatcher.IsTransactional(""));
        Assert.True(TransactionalSubjectMatcher.IsTransactional("   "));
        Assert.True(TransactionalSubjectMatcher.IsTransactional("\u200B\u202E"));
        Assert.False(TransactionalSubjectMatcher.IsPromotional(""));
        Assert.False(TransactionalSubjectMatcher.IsPromotional("   "));
    }

    [Theory]
    // 75-subject audit set (Italian & English)
    [InlineData("Il tuo account Twitch kaiserbot \u00E8 stato sospeso a tempo indeterminato", true)]
    [InlineData("Il tuo account Twitch - Accesso completato correttamente", true)]
    [InlineData("Codice di verifica: 482913", true)]
    [InlineData("482913 \u00E8 il tuo codice Instagram", true)]
    [InlineData("Reimposta la password del tuo account", true)]
    [InlineData("Nuovo accesso al tuo account Google da Windows", true)]
    [InlineData("Avviso di sicurezza: attivit\u00E0 sospetta rilevata", true)]
    [InlineData("Il tuo pagamento non \u00E8 riuscito", true)]
    [InlineData("Pagamento ricevuto - grazie!", true)]
    [InlineData("La tua fattura di novembre \u00E8 disponibile", true)]
    [InlineData("Ricevuta del tuo ordine #112-5567788-1234567", true)]
    [InlineData("Il tuo ordine \u00E8 stato spedito", true)]
    [InlineData("Il tuo pacco \u00E8 in consegna oggi", true)]
    [InlineData("Conferma il tuo indirizzo email", true)]
    [InlineData("Il tuo abbonamento \u00E8 stato rinnovato", true)]
    [InlineData("Aggiornamento dei Termini di servizio", true)]
    [InlineData("Rimborso emesso per il reso", true)]
    [InlineData("Carta d'imbarco per il volo FR1234", true)]
    [InlineData("Your account has been suspended", true)]
    [InlineData("Sign-in attempt blocked", true)]
    [InlineData("New login to Steam from Firefox", true)]
    [InlineData("Your verification code is 123456", true)]
    [InlineData("Reset your password", true)]
    [InlineData("Your order has shipped", true)]
    [InlineData("Your Amazon.it order of \"USB cable\" has been dispatched", true)]
    [InlineData("Payment declined: update your card", true)]
    [InlineData("Your receipt from Apple", true)]
    [InlineData("Two-factor authentication turned off", true)]
    [InlineData("Your free trial expires tomorrow", true)]
    [InlineData("Action required: verify your identity", true)]
    [InlineData("Important changes to our privacy policy", true)]
    [InlineData("Welcome to Netflix", true)]
    [InlineData("Hai utilizzato il 90% dello spazio di archiviazione", true)]
    [InlineData("Your order has shipped - save 10% on your next order", true)]
    [InlineData("Black Friday: il tuo ordine n. 4455667 \u00E8 confermato", true)]
    [InlineData("risparmia 4\u20AC sul prossimo ordine", false)]
    [InlineData("Spedizione gratuita con eBay Spedizioni!", false)]
    [InlineData("Last days! 50\u20AC on Bags", false)]
    [InlineData("FREE Webinar: grow your business with AI", false)]
    [InlineData("Black Friday: fino al 70% di sconto", false)]
    [InlineData("Scopri la nuova collezione autunno", false)]
    [InlineData("Hai dimenticato qualcosa nel carrello?", false)]
    [InlineData("Solo per oggi: coupon da 10\u20AC", false)]
    [InlineData("Flash sale: 24 hours only", false)]
    [InlineData("Ultimi giorni per approfittare dei saldi", false)]
    [InlineData("Newsletter di novembre", false)]
    [InlineData("Win a trip to Tokyo!", false)]
    [InlineData("Le offerte della settimana", false)]
    [InlineData("New arrivals you'll love", false)]
    [InlineData("Up to 60% off everything", false)]
    [InlineData("Il meglio della settimana su Medium", false)]
    [InlineData("5 consigli per lavorare meglio", false)]
    [InlineData("Questa settimana su Twitch: i nuovi streamer", false)]
    [InlineData("Your weekly digest", false)]
    [InlineData("Ti aspettiamo al nostro evento!", false)]
    [InlineData("Nuovi arrivi: spedizione gratuita sul tuo primo ordine", false)]
    [InlineData("Il tuo carrello ti aspetta", false)]
    [InlineData("Benvenuto! Ecco il tuo coupon del 10%", false)]
    [InlineData("Rinnova ora e risparmia il 30%", false)]
    [InlineData("Your exclusive offer expires tonight", false)]
    [InlineData("Ultima chance: la tua offerta scade a mezzanotte", false)]
    [InlineData("Use code SAVE2024 for 20% off", false)]
    [InlineData("Biglietti in offerta per i concerti di dicembre", false)]
    [InlineData("Prenota ora: sconti sulle vacanze", false)]
    // Accepted safe-side false positives: STRONG security/sicurezza terms are never vetoed by promo words
    [InlineData("Black Friday: 50% off Norton Security", true)]
    [InlineData("Sistemi di sicurezza per la casa in offerta", true)]
    [InlineData("Conferma la tua iscrizione alla newsletter", true)]
    [InlineData("Il tuo codice sconto personale", false)]
    [InlineData("Rinnovo automatico del tuo abbonamento il 3 dicembre", true)]
    [InlineData("Il tuo estratto conto di ottobre", true)]
    [InlineData("Accesso a Twitch da un nuovo dispositivo", true)]
    [InlineData("Your Steam account: Access from new device", true)]
    [InlineData("Account Twitch: modifica dell'indirizzo email", true)]
    [InlineData("Hai ricevuto un pagamento", true)]
    [InlineData("Your Uber trip receipt", true)]
    // 24 additional Italian & English cases (credentials, institutions, finance, travel, sanitization, promos)
    [InlineData("Attivazione credenziali SPID completata", true)]
    [InlineData("Notifica PEC: accettazione messaggio", true)]
    [InlineData("Avviso di pagamento PagoPA - verbale multa", true)]
    [InlineData("La tua polizza auto \u00E8 stata emessa", true)]
    [InlineData("Copia del contratto firmato", true)]
    [InlineData("Ricevuta modello F24 e dichiarazione 730", true)]
    [InlineData("Addebito diretto SEPA effettuato sul conto", true)]
    [InlineData("Bonifico disposto verso IBAN indicato", true)]
    [InlineData("Carta in scadenza: aggiorna il metodo di pagamento", true)]
    [InlineData("Online check-in is now open for your flight", true)]
    [InlineData("Your boarding pass for flight AZ610", true)]
    [InlineData("Your parcel is out for delivery today", true)]
    [InlineData("Important notice: data breach investigation", true)]
    [InlineData("MFA one-time passcode: 918273", true)]
    [InlineData("Your storage is almost full (95% used)", true)]
    [InlineData("Zero-width obfuscated pass\u200Bword reset", true)]
    [InlineData("Informativa privacy aggiornata ai sensi del GDPR", true)]
    [InlineData("Leonardo, risparmia 4\u20AC sul prossimo ordine", false)]
    [InlineData("Last days! 50\u20AC on Bags & Accessories", false)]
    [InlineData("FREE Webinar: Creating stylized Character Design", false)]
    [InlineData("Cyber Monday: voucher da 25 EUR per te", false)]
    [InlineData("Ottieni 15% cashback sui tuoi acquisti", false)]
    [InlineData("Giveaway esclusivo: scopri i premi in palio", false)]
    [InlineData("Solo per te: punti bonus sul tuo profilo", false)]
    public void TransactionalMatcher_AuditAndExtendedSubjects(string subject, bool expectedTransactional)
    {
        Assert.Equal(expectedTransactional, TransactionalSubjectMatcher.IsTransactional(subject));
    }

    [Fact]
    public void Evidence_ComputesRankingTieBreakBatchingFiltersMetricsAndSamples()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var t0 = new DateTimeOffset(2026, 1, 10, 9, 0, 0, TimeSpan.Zero);

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                store.ApplyUpdates(
                    [
                        new PendingStateUpdate("personal", "INBOX", 1, 1, 20, 20),
                        new PendingStateUpdate("personal", "[Gmail]/All Mail", 2, 1, 1, 1),
                        new PendingStateUpdate("work", "INBOX", 3, 1, 5, 5)
                    ],
                    [
                        // mixed@shop.com: 5 unique msgs across 2 accounts (plus 1 duplicate folder copy that messages_unique must collapse)
                        // 2 transactional, 2 promotional, 1 neutral; 3 with unsub (60%), 1 with \Important (20%)
                        new ScannedMessage("personal", "INBOX", 1, "mixed@shop.com", "Sconto 20% oggi", t0, "<mailto:u@shop.com>", null, GmailMessageId: 1001, UidValidity: 1, GmailLabels: ["\\Inbox"]),
                        new ScannedMessage("personal", "[Gmail]/All Mail", 1, "mixed@shop.com", "Sconto 20% oggi", t0, "<mailto:u@shop.com>", null, GmailMessageId: 1001, UidValidity: 2, GmailLabels: ["\\Inbox"]),
                        new ScannedMessage("personal", "INBOX", 2, "mixed@shop.com", "La tua password \u00E8 stata modificata", t0.AddDays(1), null, null, GmailMessageId: 1002, UidValidity: 1, GmailLabels: ["\\Important"]),
                        new ScannedMessage("personal", "INBOX", 3, "mixed@shop.com", "Offerta weekend", t0.AddDays(2), "<mailto:u@shop.com>", null, GmailMessageId: 1003, UidValidity: 1, GmailLabels: ["CATEGORY_PROMOTIONS"]),
                        new ScannedMessage("personal", "INBOX", 4, "mixed@shop.com", "I tuoi dati di pagamento sono stati aggiornati", t0.AddDays(3), null, null, GmailMessageId: 1004, UidValidity: 1, GmailLabels: null),
                        new ScannedMessage("work", "INBOX", 1, "mixed@shop.com", "Notizie dalla redazione", t0.AddDays(4), "<mailto:u@shop.com>", null, GmailMessageId: 1005, UidValidity: 3, GmailLabels: null),

                        // alpha@tie.com: 4 msgs (ties with beta@tie.com -> alpha must sort before beta)
                        // Templated subjects with varying digits/spaces collapse to 1 distinct subject!
                        // 4 transactional subjects -> sample transactional capped at 3.
                        new ScannedMessage("personal", "INBOX", 5, "alpha@tie.com", "Order confirmation #1001", t0.AddDays(1), null, null, UidValidity: 1, GmailLabels: ["\\Important"]),
                        new ScannedMessage("personal", "INBOX", 6, "alpha@tie.com", "Order   confirmation  #2002", t0.AddDays(2), null, null, UidValidity: 1, GmailLabels: ["\\Important"]),
                        new ScannedMessage("personal", "INBOX", 7, "alpha@tie.com", "Order confirmation #3003", t0.AddDays(3), null, null, UidValidity: 1, GmailLabels: ["\\Important"]),
                        new ScannedMessage("personal", "INBOX", 8, "alpha@tie.com", "Order confirmation #4004", t0.AddDays(4), null, null, UidValidity: 1, GmailLabels: ["\\Inbox"]),

                        // beta@tie.com: 4 msgs (ties with alpha@tie.com), 2 conversation messages (via Gmail thread propagation!)
                        new ScannedMessage("personal", "INBOX", 9, "beta@tie.com", "Dinner Friday?", t0.AddDays(1), null, null, GmailThreadId: 9001, UidValidity: 1),
                        new ScannedMessage("personal", "INBOX", 10, "beta@tie.com", "Re: Dinner Friday?", t0.AddDays(2), null, null, GmailThreadId: 9001, InReplyTo: "<m1@tie.com>", UidValidity: 1, IsConversation: true),
                        new ScannedMessage("personal", "INBOX", 11, "beta@tie.com", "Promo 1", t0.AddDays(3), "<mailto:u@tie.com>", null, UidValidity: 1),
                        new ScannedMessage("personal", "INBOX", 12, "beta@tie.com", "Promo 2", t0.AddDays(4), "<mailto:u@tie.com>", null, UidValidity: 1),

                        // gamma@small.com: 2 msgs (below default min-count=3)
                        new ScannedMessage("personal", "INBOX", 13, "gamma@small.com", "Hi 1", t0.AddDays(1), null, null, UidValidity: 1),
                        new ScannedMessage("personal", "INBOX", 14, "gamma@small.com", "Hi 2", t0.AddDays(2), null, null, UidValidity: 1),

                        // delta@promo.com: 3 msgs, all promotional, verdicted as junk(agent)
                        new ScannedMessage("personal", "INBOX", 15, "delta@promo.com", "Last days! 50\u20AC on Bags", t0.AddDays(1), "<mailto:u@promo.com>", null, UidValidity: 1),
                        new ScannedMessage("personal", "INBOX", 16, "delta@promo.com", "FREE Webinar: Design", t0.AddDays(2), "<mailto:u@promo.com>", null, UidValidity: 1),
                        new ScannedMessage("personal", "INBOX", 17, "delta@promo.com", "Spedizione gratuita!", t0.AddDays(3), "<mailto:u@promo.com>", null, UidValidity: 1)
                    ]);

                store.SetVerdict("mixed@shop.com", "mixed", "promos plus account notices", source: "cli");
                store.SetVerdict("delta@promo.com", "junk", "bulk promos", source: "agent");
            }

            // Default options: min-count=3 -> gamma@small.com excluded; ranked by count desc, then address asc
            var all = DatabaseQuery.LoadEvidence(dbPath, new EvidenceOptions());
            Assert.Equal(4, all.TotalMatchingSenders);
            Assert.Equal(
                ["mixed@shop.com", "alpha@tie.com", "beta@tie.com", "delta@promo.com"],
                all.Senders.Select(s => s.SenderAddress).ToArray());

            var mixed = all.Senders[0];
            Assert.Equal(5, mixed.Count); // Cross-folder duplicate collapsed!
            Assert.Equal(2, mixed.AccountCount);
            Assert.Equal("2026-01-10T09:00:00Z", mixed.FirstDate);
            Assert.Equal("2026-01-14T09:00:00Z", mixed.LastDate);
            Assert.Equal(5, mixed.DistinctSubjectCount);
            Assert.Equal(60, mixed.UnsubscribePercent);
            Assert.Equal(0, mixed.ConversationCount);
            Assert.Equal(20, mixed.ImportantLabelPercent);
            Assert.Equal(2, mixed.TransactionalCount);
            Assert.Equal(2, mixed.PromotionalCount);
            Assert.Equal(2, mixed.SampleTransactionalSubjects.Count);
            Assert.Equal(2, mixed.SampleOtherSubjects.Count); // capped at 2 (from 3 non-tx subjects)
            Assert.Equal("mixed", mixed.Verdict);
            Assert.Equal("cli", mixed.VerdictSource);
            Assert.Equal("human", mixed.ApprovedBy);

            // Distinct subject normalization + transactional sample cap at 3 + \Important share (3/4 = 75%)
            var alpha = all.Senders[1];
            Assert.Equal(4, alpha.Count);
            Assert.Equal(1, alpha.DistinctSubjectCount);
            Assert.Equal(75, alpha.ImportantLabelPercent);
            Assert.Equal(4, alpha.TransactionalCount);
            Assert.Equal(0, alpha.PromotionalCount);
            Assert.Equal(3, alpha.SampleTransactionalSubjects.Count);
            Assert.Empty(alpha.SampleOtherSubjects);

            // Conversation count includes both messages in Gmail thread 9001
            var beta = all.Senders[2];
            Assert.Equal(4, beta.Count);
            Assert.Equal(2, beta.ConversationCount);
            Assert.Equal(50, beta.UnsubscribePercent);
            Assert.Equal(0, beta.TransactionalCount);
            Assert.Equal(2, beta.PromotionalCount);
            Assert.Equal(2, beta.SampleOtherSubjects.Count);

            // Offset batching: page 1 (top=2, offset=0) and page 2 (top=2, offset=2)
            var page1 = DatabaseQuery.LoadEvidence(dbPath, new EvidenceOptions(Top: 2, Offset: 0));
            var page2 = DatabaseQuery.LoadEvidence(dbPath, new EvidenceOptions(Top: 2, Offset: 2));
            Assert.Equal(4, page1.TotalMatchingSenders);
            Assert.Equal(4, page2.TotalMatchingSenders);
            Assert.Equal(["mixed@shop.com", "alpha@tie.com"], page1.Senders.Select(s => s.SenderAddress).ToArray());
            Assert.Equal(["beta@tie.com", "delta@promo.com"], page2.Senders.Select(s => s.SenderAddress).ToArray());

            // --min-count 1 includes gamma@small.com
            var min1 = DatabaseQuery.LoadEvidence(dbPath, new EvidenceOptions(MinCount: 1));
            Assert.Equal(5, min1.TotalMatchingSenders);
            Assert.Contains(min1.Senders, s => s.SenderAddress == "gamma@small.com");

            // --unverdicted returns only alpha and beta (with min-count=3)
            var unv = DatabaseQuery.LoadEvidence(dbPath, new EvidenceOptions(Unverdicted: true));
            Assert.Equal(["alpha@tie.com", "beta@tie.com"], unv.Senders.Select(s => s.SenderAddress).ToArray());

            // --verdict mixed / junk / none
            var onlyMixed = DatabaseQuery.LoadEvidence(dbPath, new EvidenceOptions(VerdictFilter: "mixed"));
            Assert.Single(onlyMixed.Senders);
            Assert.Equal("mixed@shop.com", onlyMixed.Senders[0].SenderAddress);

            var onlyJunk = DatabaseQuery.LoadEvidence(dbPath, new EvidenceOptions(VerdictFilter: "junk"));
            Assert.Single(onlyJunk.Senders);
            Assert.Equal("delta@promo.com", onlyJunk.Senders[0].SenderAddress);
            Assert.Equal("agent", onlyJunk.Senders[0].VerdictSource);
            Assert.Null(onlyJunk.Senders[0].ApprovedBy);

            var onlyNone = DatabaseQuery.LoadEvidence(dbPath, new EvidenceOptions(VerdictFilter: "none"));
            Assert.Equal(["alpha@tie.com", "beta@tie.com"], onlyNone.Senders.Select(s => s.SenderAddress).ToArray());

            // --account work scopes to work messages only
            var workOnly = DatabaseQuery.LoadEvidence(dbPath, new EvidenceOptions(AccountFilter: "work", MinCount: 1));
            Assert.Single(workOnly.Senders);
            Assert.Equal("mixed@shop.com", workOnly.Senders[0].SenderAddress);
            Assert.Equal(1, workOnly.Senders[0].Count);
            Assert.Equal(1, workOnly.Senders[0].AccountCount);

            // Compact output shows human "mixed" vs agent "junk(agent)"
            var compact = DatabaseQuery.FormatEvidenceCompact(all);
            Assert.Contains("| mixed |", compact);
            Assert.Contains("| junk(agent) |", compact);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void EvidenceFormats_HandleHostileSubjectsSafelyInCompactJsonAndTables()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var tagA = new Rune(0xE0041).ToString();
            var hostileTx = "[red]Password | alert[/]\r\n\u200B\u202E" + tagA + new string('T', 120);
            var hostileOther = "[bold]Promo | 50% off[/]\n\u200B\u202E" + tagA + new string('P', 120);
            var t0 = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                store.ApplyUpdates(
                    [new PendingStateUpdate("p", "INBOX", 1, 1, 3, 3)],
                    [
                        new ScannedMessage("p", "INBOX", 1, "hostile|sender@ex.com", hostileTx, t0, null, null, UidValidity: 1),
                        new ScannedMessage("p", "INBOX", 2, "hostile|sender@ex.com", hostileOther, t0.AddMinutes(1), "<mailto:u@ex.com>", null, UidValidity: 1),
                        new ScannedMessage("p", "INBOX", 3, "hostile|sender@ex.com", "Another promo", t0.AddMinutes(2), "<mailto:u@ex.com>", null, UidValidity: 1)
                    ]);
            }

            var evidence = DatabaseQuery.LoadEvidence(dbPath, new EvidenceOptions(MinCount: 1));
            var row = Assert.Single(evidence.Senders);
            Assert.Equal(1, row.TransactionalCount);
            Assert.Equal(2, row.PromotionalCount);
            Assert.Single(row.SampleTransactionalSubjects);
            Assert.Equal(DatabaseQuery.EvidenceSubjectMaxLength, row.SampleTransactionalSubjects[0].Length);
            Assert.EndsWith("...", row.SampleTransactionalSubjects[0]);
            Assert.Equal(DatabaseQuery.EvidenceSubjectMaxLength, row.SampleOtherSubjects[1].Length);

            // Compact: untrusted header line 0, header line 1, data line 2 with exactly 13 fields, pipes neutralized, no raw newlines/invisibles
            var compact = DatabaseQuery.FormatEvidenceCompact(evidence);
            var lines = compact.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
            Assert.Equal(DatabaseQuery.UntrustedCompactHeader, lines[0]);
            Assert.Equal(13, lines[1].Split(" | ").Length);
            var dataLine = lines[2];
            Assert.Equal(13, dataLine.Split(" | ").Length);
            Assert.Contains("hostile/sender@ex.com", dataLine);
            Assert.Contains("[red]Password / alert[/]", dataLine);
            Assert.DoesNotContain("\r", dataLine, StringComparison.Ordinal);
            Assert.DoesNotContain("\u200B", dataLine, StringComparison.Ordinal);
            Assert.DoesNotContain("\u202E", dataLine, StringComparison.Ordinal);
            Assert.DoesNotContain(tagA, dataLine, StringComparison.Ordinal);

            // JSON: valid untrusted envelope, sanitized & capped at 80 chars
            var json = DatabaseQuery.FormatEvidenceJson(evidence);
            Assert.DoesNotContain("\u200B", json, StringComparison.Ordinal);
            Assert.DoesNotContain("\u202E", json, StringComparison.Ordinal);
            Assert.DoesNotContain(tagA, json, StringComparison.Ordinal);
            using (var doc = JsonDocument.Parse(json))
            {
                Assert.True(doc.RootElement.GetProperty("untrusted_email_data").GetBoolean());
                Assert.Equal(DatabaseQuery.UntrustedJsonNote, doc.RootElement.GetProperty("note").GetString());
                var jsonRow = doc.RootElement.GetProperty("rows")[0];
                Assert.Equal(1, jsonRow.GetProperty("transactional_count").GetInt32());
                Assert.Equal(2, jsonRow.GetProperty("promotional_count").GetInt32());
                var txSubj = jsonRow.GetProperty("sample_transactional_subjects")[0].GetString()!;
                Assert.Equal(80, txSubj.Length);
                Assert.DoesNotContain("\r", txSubj, StringComparison.Ordinal);
                Assert.DoesNotContain("\n", txSubj, StringComparison.Ordinal);
            }

            // Rich Spectre table does not crash on hostile markup and includes untrusted notice
            var richOut = new StringWriter();
            var richConsole = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No,
                Out = new AnsiConsoleOutput(richOut)
            });
            richConsole.Profile.Width = 220;
            new ConsoleUi(richConsole, richConsole, plain: false).WriteEvidenceTable(evidence);
            Assert.StartsWith(DatabaseQuery.UntrustedCompactHeader, richOut.ToString().TrimStart());
            Assert.Contains("[red]Password", richOut.ToString());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task EvidenceCli_AgentModeDefaultsCompactRejectsTable_AndMixedWorksEndToEnd()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            var cfgPath = Path.Combine(dir, "accounts.json");
            var t0 = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);

            using (var store = new StateStore(dbPath, TextWriter.Null))
            {
                store.ApplyUpdates(
                    [new PendingStateUpdate("personal", "INBOX", 1, 1, 3, 3)],
                    [
                        new ScannedMessage("personal", "INBOX", 1, "store@example.com", "Offerta 50%", t0, "<mailto:u@example.com>", null, UidValidity: 1),
                        new ScannedMessage("personal", "INBOX", 2, "store@example.com", "La tua password \u00E8 stata modificata", t0.AddDays(1), null, null, UidValidity: 1),
                        new ScannedMessage("personal", "INBOX", 3, "store@example.com", "Saldi estivi", t0.AddDays(2), "<mailto:u@example.com>", null, UidValidity: 1)
                    ]);
            }

            Func<string, string?> agentEnv = name => name switch
            {
                "OTTOZAMPE_AGENT" => "1",
                "OTTOZAMPE_HOME" => dir,
                _ => null
            };
            Func<string, string?> humanEnv = _ => null;

            async Task<(int Code, string Out, string Err)> Run(string[] args, Func<string, string?> env)
            {
                var o = new StringWriter();
                var e = new StringWriter();
                var code = await CliDispatcher.RunAsync(args, o, e, env, isInputRedirected: true);
                return (code, o.ToString(), e.ToString());
            }

            // Agent mode: --evidence defaults to compact, succeeds
            var (evAgentCode, evAgentOut, _) = await Run(["--evidence"], agentEnv);
            Assert.Equal(0, evAgentCode);
            Assert.StartsWith(DatabaseQuery.UntrustedCompactHeader, evAgentOut);
            Assert.Contains("store@example.com | 3 | 1 |", evAgentOut);

            // Agent mode: --evidence --format json succeeds
            var (evJsonCode, evJsonOut, _) = await Run(["--evidence", "--format", "json"], agentEnv);
            Assert.Equal(0, evJsonCode);
            using (var doc = JsonDocument.Parse(evJsonOut))
                Assert.True(doc.RootElement.GetProperty("untrusted_email_data").GetBoolean());

            // Agent mode: --evidence --format table and md rejected with exit code 2
            foreach (var badFmt in new[] { "table", "md" })
            {
                var (badCode, _, badErr) = await Run(["--evidence", "--format", badFmt], agentEnv);
                Assert.Equal(CliDispatcher.AgentBlockedExitCode, badCode);
                Assert.Contains("not allowed in agent mode", badErr, StringComparison.OrdinalIgnoreCase);
            }

            // Normal mode: --evidence --format table succeeds; --format md rejected with code 1
            var (tblCode, tblOut, _) = await Run(["--evidence", "--format", "table", "--config", cfgPath], humanEnv);
            Assert.Equal(0, tblCode);
            Assert.Contains("store@example.com", tblOut);

            var (mdCode, _, _) = await Run(["--evidence", "--format", "md", "--config", cfgPath], humanEnv);
            Assert.Equal(1, mdCode);

            // --top > 200, --offset < 0, --unverdicted + --verdict all rejected
            Assert.NotNull(CliOptions.Parse(["--evidence", "--top", "201"]).Error);
            Assert.NotNull(CliOptions.Parse(["--evidence", "--offset", "-1"]).Error);
            Assert.NotNull(CliOptions.Parse(["--evidence", "--unverdicted", "--verdict", "mixed"]).Error);

            // Agent mode rejects --set-verdict; import 'mixed' proposal via human --import-verdicts, then filter in agent mode
            var (svAgentCode, _, svAgentErr) = await Run(["--set-verdict", "store@example.com", "mixed", "--note", "promo plus password notice"], agentEnv);
            Assert.Equal(CliDispatcher.AgentBlockedExitCode, svAgentCode);
            Assert.Contains("not allowed in agent mode", svAgentErr, StringComparison.OrdinalIgnoreCase);

            var csvPath = Path.Combine(dir, "mixed.csv");
            File.WriteAllText(csvPath, "sender_address,verdict,note\nstore@example.com,mixed,promo plus password notice\n");
            var (impCode, impOut, _) = await Run(["--import-verdicts", csvPath, "--config", cfgPath], humanEnv);
            Assert.Equal(0, impCode);
            Assert.Contains("mixed:   1", impOut);

            var (sumMixedCode, sumMixedOut, _) = await Run(["--summary", "--verdict", "mixed"], agentEnv);
            Assert.Equal(0, sumMixedCode);
            Assert.Contains("store@example.com", sumMixedOut);
            Assert.Contains("mixed(agent)", sumMixedOut);

            var (evMixedCode, evMixedOut, _) = await Run(["--evidence", "--verdict", "mixed"], agentEnv);
            Assert.Equal(0, evMixedCode);
            Assert.Contains("store@example.com", evMixedOut);
            Assert.Contains("mixed(agent)", evMixedOut);

            // --unverdicted now excludes store@example.com
            var (evUnvCode, evUnvOut, _) = await Run(["--evidence", "--unverdicted"], agentEnv);
            Assert.Equal(0, evUnvCode);
            Assert.DoesNotContain("store@example.com", evUnvOut);

            // --schema and --help mention --evidence and mixed
            var (schemaCode, schemaOut, _) = await Run(["--schema"], agentEnv);
            Assert.Equal(0, schemaCode);
            Assert.Contains("--evidence", schemaOut);
            Assert.Contains("mixed", schemaOut);

            var (helpCode, helpOut, _) = await Run(["--help"], agentEnv);
            Assert.Equal(0, helpCode);
            Assert.Contains("--evidence", helpOut);
            Assert.Contains("mixed", helpOut);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    private static void CreateV3Database(string dbPath)
    {
        using var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        raw.Open();
        using var cmd = raw.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE folder_state (
                account TEXT NOT NULL,
                folder TEXT NOT NULL,
                uid_validity INTEGER NOT NULL,
                first_uid INTEGER NOT NULL,
                last_uid INTEGER NOT NULL,
                scanned_count INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (account, folder)
            );
            CREATE TABLE messages (
                account TEXT NOT NULL,
                folder TEXT NOT NULL,
                uidvalidity INTEGER NOT NULL,
                uid INTEGER NOT NULL,
                message_key TEXT,
                sender_address TEXT NOT NULL,
                sender_display TEXT,
                subject TEXT NOT NULL,
                date TEXT,
                has_list_unsubscribe INTEGER NOT NULL,
                list_id TEXT,
                has_in_reply_to INTEGER NOT NULL DEFAULT 0,
                gm_thread_id TEXT,
                is_conversation INTEGER NOT NULL,
                labels TEXT,
                PRIMARY KEY (account, folder, uidvalidity, uid)
            );
            CREATE INDEX idx_messages_sender_address ON messages (sender_address);
            CREATE VIEW messages_unique AS
            SELECT account, folder, uidvalidity, uid, message_key, sender_address, sender_display, subject, date,
                   has_list_unsubscribe, list_id, has_in_reply_to, gm_thread_id, is_conversation, labels
            FROM (
                SELECT *, ROW_NUMBER() OVER (
                    PARTITION BY account COLLATE NOCASE, COALESCE(message_key, folder || ':' || uid)
                    ORDER BY folder ASC, uidvalidity ASC, uid ASC
                ) AS _rn
                FROM messages
            ) WHERE _rn = 1;
            CREATE TABLE verdicts (
                sender_address TEXT PRIMARY KEY,
                verdict TEXT NOT NULL CHECK (verdict IN ('keep', 'junk', 'unsure')),
                note TEXT,
                decided_at TEXT NOT NULL,
                source TEXT NOT NULL DEFAULT 'cli',
                approved_by TEXT NULL,
                approved_at TEXT NULL
            );

            INSERT INTO folder_state VALUES ('personal', 'INBOX', 77, 10, 90, 81);
            INSERT INTO messages VALUES ('personal', 'INBOX', 77, 10, 'k1', 'shop@example.com', 'Shop', 'Promo', '2026-11-20T10:00:00Z', 1, NULL, 0, NULL, 0, NULL);
            INSERT INTO messages VALUES ('personal', 'INBOX', 77, 11, 'k2', 'bank@example.com', 'Bank', 'Alert', '2026-11-21T10:00:00Z', 0, NULL, 0, NULL, 0, NULL);
            INSERT INTO verdicts VALUES ('bank@example.com', 'keep', 'human kept', '2026-11-22T10:00:00Z', 'cli', 'human', '2026-11-22T10:00:00Z');
            INSERT INTO verdicts VALUES ('shop@example.com', 'unsure', 'agent check', '2026-11-22T11:00:00Z', 'agent', NULL, NULL);
            PRAGMA user_version = 3;
            """;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task StepwiseMigration_V3ToV4_KeepsMessagesFolderStateAndProvenanceIntact_AndAgentRefusesBehindDb()
    {
        var dir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(dir, "state.db");
            CreateV3Database(dbPath);
            SqliteConnection.ClearAllPools();
            var bytesBefore = File.ReadAllBytes(dbPath);

            // 1. Agent paths refuse v3 DB without modifying it.
            Func<string, string?> agentEnv = name => name switch
            {
                "OTTOZAMPE_AGENT" => "1",
                "OTTOZAMPE_HOME" => dir,
                _ => null
            };

            var evErr = new StringWriter();
            Assert.Equal(1, await CliDispatcher.RunAsync(["--evidence"], new StringWriter(), evErr, agentEnv, isInputRedirected: true));
            Assert.Contains("schema version", evErr.ToString(), StringComparison.OrdinalIgnoreCase);

            var svErr = new StringWriter();
            Assert.Equal(CliDispatcher.AgentBlockedExitCode, await CliDispatcher.RunAsync(["--set-verdict", "shop@example.com", "mixed"], new StringWriter(), svErr, agentEnv, isInputRedirected: true));
            Assert.Contains("not allowed in agent mode", svErr.ToString(), StringComparison.OrdinalIgnoreCase);

            SqliteConnection.ClearAllPools();
            Assert.Equal(bytesBefore, File.ReadAllBytes(dbPath));
            Assert.Equal(3L, ScalarLong(dbPath, "PRAGMA user_version;"));

            // 2. Non-agent StateStore migrates v3 -> v4 ONLY (does not re-run v2->v3, does not touch messages/folder_state).
            var log = new StringWriter();
            using (var store = new StateStore(dbPath, log))
            {
                var fs = store.Get("personal", "INBOX");
                Assert.NotNull(fs);
                Assert.Equal(77u, fs!.UidValidity);
                Assert.Equal(10u, fs.FirstUid);
                Assert.Equal(90u, fs.LastUid);
                Assert.Equal(81, fs.ScannedCount);

                // Now 'mixed' is accepted by SQLite CHECK constraint!
                var v = store.SetVerdict("shop@example.com", "mixed", "promos + password alerts", source: "cli");
                Assert.Equal("mixed", v.Verdict);
            }

            Assert.Equal(StateStore.CurrentSchemaVersion, ScalarLong(dbPath, "PRAGMA user_version;"));
            Assert.Equal(2L, ScalarLong(dbPath, "SELECT COUNT(*) FROM messages;"));
            Assert.Equal(1L, ScalarLong(dbPath, "SELECT COUNT(*) FROM folder_state;"));

            // Existing human-approved verdict was NOT clobbered by v2->v3 step!
            var qr = DatabaseQuery.ExecuteReadOnlyQuery(
                dbPath,
                "SELECT sender_address, verdict, source, approved_by, approved_at FROM verdicts ORDER BY sender_address");
            Assert.Equal(2, qr.Rows.Count);
            Assert.Equal("bank@example.com", qr.Rows[0][0]);
            Assert.Equal("keep", qr.Rows[0][1]);
            Assert.Equal("cli", qr.Rows[0][2]);
            Assert.Equal("human", qr.Rows[0][3]);
            Assert.Equal("2026-11-22T10:00:00Z", qr.Rows[0][4]);

            Assert.Equal("shop@example.com", qr.Rows[1][0]);
            Assert.Equal("mixed", qr.Rows[1][1]);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }
}
