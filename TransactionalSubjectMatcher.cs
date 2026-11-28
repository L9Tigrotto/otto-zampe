using System.Text.RegularExpressions;

namespace OttoZampe;

public static class TransactionalSubjectMatcher
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    // Keyword lists live in one place; word terms are wrapped in word boundaries automatically.
    public static readonly IReadOnlyList<string> TransactionalWordPatterns =
    [
        @"password",
        @"reimpost(?:a|azione|are)",
        @"codice\s+di\s+(?:verifica|sicurezza|accesso)",
        @"(?:verification|security)\s+code",
        @"one[- ]time",
        @"otp",
        @"verific(?:a|are|ato|ata)",
        @"verify",
        @"conferm(?:a|ato|ata|are|azione)",
        @"confirm(?:ed|ation|ing)?",
        @"ricevut[ae]",
        @"receipts?",
        @"fattur[ae]",
        @"invoices?",
        @"pagament[oi]",
        @"payments?",
        @"rimbors[oi]",
        @"refunds?",
        @"ordine\s+confermato",
        @"order\s+confirmation",
        @"il\s+tuo\s+ordine",
        @"your\s+order",
        @"spedizion[ei]",
        @"shipped",
        @"shipment",
        @"tracking",
        @"consegna",
        @"deliver(?:ed|y)",
        @"bigliett[oi]",
        @"tickets?",
        @"prenotazion[ei]",
        @"bookings?",
        @"itinerar(?:y|io)",
        @"scadenza",
        @"expir(?:es|ing|ed|ation)",
        @"sicurezza\s+(?:dell['’])?account",
        @"account\s+security",
        @"security\s+alert",
        @"avviso\s+di\s+sicurezza",
        @"nuovo\s+accesso",
        @"new\s+(?:login|sign-in|device)",
        @"sign-in",
        @"login\s+alert",
        @"aggiornamento\s+(?:dell['’])?account",
        @"account\s+update",
        @"abbonament[oi]",
        @"subscription\s+renewal",
        @"estratto\s+conto"
    ];

    public static readonly IReadOnlyList<string> PromotionalWordPatterns =
    [
        @"scont[oi]",
        @"offert[ae]",
        @"risparmi(?:a|are|o|ate)?",
        @"coupons?",
        @"promo(?:zion[ei])?",
        @"deals?",
        @"saldi",
        @"gratis",
        @"gratuit[oaei]?",
        @"nuov[oaei]\s+collezion[ei]",
        @"scopri",
        @"vinci",
        @"concors[oi]",
        @"prem(?:i|io)",
        @"webinars?",
        @"newsletters?",
        @"novit[aà]",
        @"ultim[ei]\s+(?:ore|giorni)",
        @"last\s+(?:days|chance|hours)",
        @"sbrigati",
        @"affrettati",
        @"hurry",
        @"carrello",
        @"cashback",
        @"black\s+friday",
        @"flash\s+sale",
        @"save",
        @"off",
        @"free",
        @"win"
    ];

    public static readonly IReadOnlyList<string> PromotionalRawPatterns =
    [
        @"%",
        @"\b0\s*(?:€|eur\b)"
    ];

    private static readonly Regex TransactionalRegex = BuildRegex(TransactionalWordPatterns, []);
    private static readonly Regex PromotionalRegex = BuildRegex(PromotionalWordPatterns, PromotionalRawPatterns);

    public static bool IsPromotional(string subject) =>
        !string.IsNullOrWhiteSpace(subject) && PromotionalRegex.IsMatch(subject);

    public static bool IsTransactional(string subject) =>
        !string.IsNullOrWhiteSpace(subject)
        && !PromotionalRegex.IsMatch(subject)
        && TransactionalRegex.IsMatch(subject);

    private static Regex BuildRegex(IReadOnlyList<string> wordPatterns, IReadOnlyList<string> rawPatterns)
    {
        var parts = new List<string>(rawPatterns.Count + 1);
        if (wordPatterns.Count > 0)
            parts.Add($@"\b(?:{string.Join("|", wordPatterns)})\b");
        parts.AddRange(rawPatterns);

        return new Regex(
            string.Join("|", parts),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
            MatchTimeout);
    }
}
