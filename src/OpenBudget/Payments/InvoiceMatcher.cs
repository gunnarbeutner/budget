using System.Globalization;
using System.Text;

namespace OpenBudget.Payments;

/// <summary>An invoice to place: its facts and the date to fall back on (file or mail date) when it shows none.</summary>
public sealed record InvoiceCandidate(string Key, InvoiceFacts Facts, DateOnly? FallbackDate);

/// <summary>An outgoing booking an invoice may belong to; <see cref="Cents"/> is the amount paid (positive).</summary>
public sealed record InvoiceBooking(long Id, DateOnly Date, long Cents, string? Name, string? Purpose, string? Iban);

public enum InvoiceMatchKind { Confident, Ambiguous, Unmatched }

/// <summary>One booking that fits an invoice, with its score and the evidence ("total", "iban", "name", "reference", "date").</summary>
public sealed record InvoiceHit(InvoiceBooking Booking, int Score, IReadOnlyList<string> Evidence);

public sealed record InvoiceMatch(InvoiceCandidate Invoice, InvoiceMatchKind Kind, IReadOnlyList<InvoiceHit> Hits, string Reason);

/// <summary>
/// Matches invoices with outgoing bookings. A booking fits when it paid one of the invoice's amounts between
/// <see cref="DaysBefore"/> days before and <see cref="DaysAfter"/> days after the invoice date. Its score: the amount
/// is a total (3) or another amount (1); the booking's counterparty IBAN is in the invoice (3); a word of the payee is
/// (2); a reference of the purpose is, or the invoice number is in the purpose (4); paid within two weeks (1).
/// An invoice is placed confidently when its best booking has evidence beyond amount and date, paid a total (another
/// amount only with the IBAN; a total below the largest one, as on a statement, only with IBAN or reference), reaches
/// <see cref="ConfidentScore"/>, leads the next one by two, and no other invoice fits that booking as well.
/// </summary>
public static class InvoiceMatcher
{
    public const int DaysBefore = 7;
    public const int DaysAfter = 60;
    public const int ConfidentScore = 5;

    /// <summary>Words of payee names that say nothing about who it is.</summary>
    private static readonly HashSet<string> NameStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmbh", "mbh", "co.", "kg", "ag", "ohg", "gbr", "e.k.", "e.v.", "ug", "haftungsbeschraenkt", "haftungsbeschränkt", "und", "der", "die", "das",
        "für", "fuer", "von", "the", "and", "inc", "ltd", "llc", "s.a.", "b.v.", "europe", "deutschland", "germany", "online", "services", "service",
        "zahlung", "lastschrift", "überweisung", "ueberweisung", "sagt", "danke", "payment", "paypal", "kartenzahlung", "visa", "mastercard",
        "herr", "frau", "firma", "stadt", "gemeinde",
    };

    public static IReadOnlyList<InvoiceMatch> Match(IReadOnlyList<InvoiceCandidate> invoices, IReadOnlyList<InvoiceBooking> bookings)
    {
        ArgumentNullException.ThrowIfNull(invoices);
        ArgumentNullException.ThrowIfNull(bookings);
        var byCents = bookings.ToLookup(b => b.Cents);
        var hits = invoices.ToDictionary(i => i.Key, i => Hits(i, byCents), StringComparer.Ordinal);
        // the best score any invoice reaches for each booking, and how many invoices reach it
        var bestForBooking = new Dictionary<long, (int Score, int Count)>();
        foreach (var list in hits.Values)
            foreach (var h in list.Take(1))
            {
                var (s, n) = bestForBooking.GetValueOrDefault(h.Booking.Id);
                bestForBooking[h.Booking.Id] = h.Score > s ? (h.Score, 1) : h.Score == s ? (s, n + 1) : (s, n);
            }

        var result = new List<InvoiceMatch>();
        foreach (var invoice in invoices)
        {
            var list = hits[invoice.Key];
            if (list.Count == 0)
            {
                result.Add(new InvoiceMatch(invoice, InvoiceMatchKind.Unmatched, list,
                    !invoice.Facts.HasText ? "no text" : invoice.Facts.AllCents.Count == 0 ? "no amount" : "no booking with amount and date"));
                continue;
            }
            var top = list[0];
            var second = list.Count > 1 ? list[1].Score : 0;
            string? doubt =
                !top.Evidence.Any(e => e is "iban" or "name" or "reference") ? "only amount and date fit"
                : !top.Evidence.Contains("total", StringComparer.Ordinal) && !top.Evidence.Contains("iban", StringComparer.Ordinal) ? "amount is not a total"
                : top.Booking.Cents != invoice.Facts.TotalCents.DefaultIfEmpty().Max() && !top.Evidence.Any(e => e is "iban" or "reference") ? "part of a larger statement"
                : top.Score < ConfidentScore ? "weak evidence"
                : top.Score - second < 2 ? "several bookings fit"
                : bestForBooking[top.Booking.Id] is var b && (b.Score > top.Score || b.Count > 1) ? "another invoice fits the booking as well"
                : null;
            result.Add(new InvoiceMatch(invoice, doubt == null ? InvoiceMatchKind.Confident : InvoiceMatchKind.Ambiguous, list.Take(5).ToList(), doubt ?? "ok"));
        }
        return result;
    }

    private static List<InvoiceHit> Hits(InvoiceCandidate invoice, ILookup<long, InvoiceBooking> byCents)
    {
        var facts = invoice.Facts;
        if ((facts.InvoiceDate ?? invoice.FallbackDate) is not { } anchor) return [];
        var dates = new List<DateOnly> { anchor };
        if (invoice.FallbackDate is { } fallback && fallback != anchor) dates.Add(fallback);
        var text = Fold(facts.Text);
        var compact = text.Replace(" ", "", StringComparison.Ordinal);
        var number = facts.InvoiceNumber is { } n ? Fold(n).Replace(" ", "", StringComparison.Ordinal) : null;
        var hits = new List<InvoiceHit>();
        foreach (var cents in facts.AllCents)
            foreach (var b in byCents[cents])
            {
                var days = dates.Select(d => b.Date.DayNumber - d.DayNumber).Where(d => d is >= -DaysBefore and <= DaysAfter).Select(Math.Abs).DefaultIfEmpty(-1).Min();
                if (days < 0) continue;
                var evidence = new List<string>();
                var score = 0;
                if (facts.TotalCents.Contains(cents)) { score += 3; evidence.Add("total"); } else score += 1;
                if (b.Iban is { Length: > 0 } iban && facts.Ibans.Contains(iban.Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant(), StringComparer.Ordinal)) { score += 3; evidence.Add("iban"); }
                if (NameWords(b.Name).Any(w => ContainsWord(text, w))) { score += 2; evidence.Add("name"); }
                var purpose = Fold(b.Purpose ?? "").Replace(" ", "", StringComparison.Ordinal);
                if ((number is { Length: >= 4 } && purpose.Contains(number, StringComparison.Ordinal))
                    || References(b.Purpose).Any(r => compact.Contains(r, StringComparison.Ordinal))) { score += 4; evidence.Add("reference"); }
                if (days <= 14) { score += 1; evidence.Add("date"); }
                hits.Add(new InvoiceHit(b, score, evidence));
            }
        return hits.GroupBy(h => h.Booking.Id).Select(g => g.MaxBy(h => h.Score)!)
            .OrderByDescending(h => h.Score).ThenBy(h => Math.Abs(h.Booking.Date.DayNumber - anchor.DayNumber)).ToList();
    }

    /// <summary>The words of a payee name that identify it: at least four letters, not a legal form or filler word.</summary>
    public static List<string> NameWords(string? name) =>
        Fold(name ?? "").Split([' ', ',', '/', '-', '*', '(', ')', '.', '&', '+'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 4 && w.Count(char.IsLetter) >= 4 && !NameStopWords.Contains(w))
            .Distinct(StringComparer.Ordinal).ToList();

    /// <summary>References in a booking purpose: tokens of at least six characters with at least four digits (invoice, customer, contract numbers).</summary>
    public static List<string> References(string? purpose) =>
        Fold(purpose ?? "").Split([' ', ',', ';', ':'], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim('.', '/', '-'))
            .Where(t => t.Length >= 6 && t.Count(char.IsAsciiDigit) >= 4 && !IsDateOrAmount(t))
            .Distinct(StringComparer.Ordinal).ToList();

    private static bool IsDateOrAmount(string token) =>
        InvoiceText.DatesIn(token).Count > 0 || InvoiceText.Amounts(token).Count > 0 || token.StartsWith("de", StringComparison.Ordinal) && token.Length == 22;

    private static bool ContainsWord(string text, string word)
    {
        var at = 0;
        while ((at = text.IndexOf(word, at, StringComparison.Ordinal)) >= 0)
        {
            var before = at == 0 || !char.IsLetterOrDigit(text[at - 1]);
            if (before) return true;
            at += word.Length;
        }
        return false;
    }

    /// <summary>Lower case, umlauts spelled out, whitespace runs as single spaces.</summary>
    public static string Fold(string text)
    {
        var sb = new StringBuilder(text.Length);
#pragma warning disable CA1308 // matching folds to lower case, as the umlaut spellings below are
        foreach (var c in text.ToLower(CultureInfo.InvariantCulture))
#pragma warning restore CA1308
            sb.Append(c switch { 'ä' => "ae", 'ö' => "oe", 'ü' => "ue", 'ß' => "ss", _ when char.IsWhiteSpace(c) => " ", _ => c.ToString() });
        return sb.ToString();
    }

    /// <summary>A file name "YYYY-MM-DD Vendor InvoiceNo.pdf" (no invoice number: "YYYY-MM-DD Vendor.pdf"); characters not allowed in names become "-".</summary>
    public static string FileName(DateOnly date, string vendor, string? invoiceNumber)
    {
        var parts = new List<string> { date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Sanitize(vendor) };
        if (!string.IsNullOrWhiteSpace(invoiceNumber)) parts.Add(Sanitize(invoiceNumber));
        return string.Join(' ', parts.Where(p => p.Length > 0)) + ".pdf";
    }

    /// <summary>The payee as a short vendor name: its first two identifying words (without digits, the part before a hyphen) in their original spelling, or "Rechnung".</summary>
    public static string VendorName(string? payee)
    {
        var words = (payee ?? "").Split([' ', ',', '/', '*'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Split('-')[0])
            .Where(w => w.Count(char.IsLetter) >= 2 && !w.Any(char.IsAsciiDigit) && !NameStopWords.Contains(w.Trim('.', ',')))
            .Take(2).ToList();
        return words.Count == 0 ? "Rechnung" : string.Join(' ', words);
    }

    public static string Sanitize(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text.Trim())
            sb.Append(c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(c) ? '-' : c);
        var s = sb.ToString().Trim(' ', '.', '-');
        return s.Length > 60 ? s[..60].TrimEnd() : s;
    }
}
