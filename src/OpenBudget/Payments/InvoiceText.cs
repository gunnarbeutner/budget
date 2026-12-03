using System.Globalization;
using System.Text.RegularExpressions;

namespace OpenBudget.Payments;

/// <summary>What the text of an invoice says: amounts (those next to a total word first), dates, IBANs and the invoice number.</summary>
public sealed record InvoiceFacts(
    IReadOnlyList<long> TotalCents,
    IReadOnlyList<long> AllCents,
    DateOnly? InvoiceDate,
    IReadOnlyList<DateOnly> Dates,
    IReadOnlyList<string> Ibans,
    string? InvoiceNumber,
    string Text)
{
    public bool HasText => Text.Length >= 20;
}

/// <summary>
/// Reads invoice facts from a document's text (German or English layout). Amounts are "1.234,56" or "1,234.56" with
/// two decimals; a total is an amount on a line with a total word (Gesamt, Rechnungsbetrag, zu zahlen, Total, …) that is
/// not a net or tax line.
/// The invoice date is the date on a line with a date word (Rechnungsdatum, Datum, Invoice date, …), else the first date.
/// </summary>
public static partial class InvoiceText
{
    private static readonly string[] TotalWords =
    [
        "gesamt", "rechnungsbetrag", "endbetrag", "zu zahlen", "zahlbetrag", "bruttobetrag", "brutto", "summe", "total",
        "amount due", "amount paid", "betrag", "zahlung", "abbuchung", "überweisen", "fällig",
    ];

    /// <summary>Words of lines with a part of the total (net amount, tax), unless they also say gross (<see cref="GrossWords"/>).</summary>
    private static readonly string[] PartWords = ["netto", "net ", "mwst", "ust", "umsatzsteuer", "vat", "tax", "zwischensumme", "subtotal"];

    private static readonly string[] GrossWords = ["brutto", "gross", "rechnungsbetrag", "zu zahlen", "endbetrag", "amount due"];

    private static readonly string[] DateWords = ["rechnungsdatum", "belegdatum", "invoice date", "date of issue", "datum", "date"];

    [GeneratedRegex(@"(?<![\d.,])(?<whole>-?\d{1,3}(?:\.\d{3})+|-?\d+),(?<cents>\d{2})(?![\d])", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex GermanAmount();

    [GeneratedRegex(@"(?<![\d.,])(?<whole>-?\d{1,3}(?:,\d{3})+|-?\d+)\.(?<cents>\d{2})(?![\d.])", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex EnglishAmount();

    [GeneratedRegex(@"(?<!\d)(?<day>\d{1,2})\.\s?(?<month>\d{1,2})\.\s?(?<year>\d{4}|\d{2})(?!\d)", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex GermanDate();

    [GeneratedRegex(@"(?<!\d)(?<year>\d{4})-(?<month>\d{2})-(?<day>\d{2})(?!\d)", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex IsoDate();

    [GeneratedRegex(@"(?<!\d)(?<day>\d{1,2})\.?\s+(?<month>Jan|Feb|Mär|Mar|Apr|Mai|May|Jun|Jul|Aug|Sep|Okt|Oct|Nov|Dez|Dec)[a-zä]*\.?\s+(?<year>\d{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex NamedMonthDate();

    [GeneratedRegex(@"\b(?<iban>[A-Z]{2}\d{2}(?:\s?[A-Z0-9]{4}){3,7}(?:\s?[A-Z0-9]{1,3})?)\b", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex Iban();

    [GeneratedRegex(@"(?:rechnungs?-?\s?(?:nr|nummer|no)|invoice\s?(?:no|number|#)|beleg-?\s?(?:nr|nummer)|receipt\s?(?:no|number|#))\.?\s*[:#]?\s*(?<number>[A-Z0-9][A-Z0-9\-/_.]{2,30})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex InvoiceNumberPattern();

    public static InvoiceFacts Parse(IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var totals = new List<long>();
        var all = new List<long>();
        var dates = new List<DateOnly>();
        DateOnly? labelled = null;
        foreach (var line in lines)
        {
#pragma warning disable CA1308 // the label words are lower case
            var lower = line.ToLowerInvariant();
#pragma warning restore CA1308
            var amounts = Amounts(line);
            all.AddRange(amounts);
            if (TotalWords.Any(lower.Contains) && !(PartWords.Any(lower.Contains) && !GrossWords.Any(lower.Contains))) totals.AddRange(amounts);
            var lineDates = DatesIn(line);
            dates.AddRange(lineDates);
            if (labelled == null && lineDates.Count > 0 && DateWords.Any(lower.Contains)) labelled = lineDates[0];
        }
        var text = string.Join('\n', lines);
        return new InvoiceFacts(
            totals.Where(c => c > 0).Distinct().ToList(),
            all.Where(c => c > 0).Distinct().ToList(),
            labelled ?? (dates.Count > 0 ? dates[0] : null),
            dates.Distinct().ToList(),
            IbansIn(text),
            InvoiceNumber(lines),
            text);
    }

    /// <summary>The amounts in cents written on a line, without sign.</summary>
    public static List<long> Amounts(string line)
    {
        var result = new List<long>();
        foreach (Match m in GermanAmount().Matches(line ?? "")) result.Add(Cents(m.Groups["whole"].Value.Replace(".", "", StringComparison.Ordinal), m.Groups["cents"].Value));
        foreach (Match m in EnglishAmount().Matches(line ?? "")) result.Add(Cents(m.Groups["whole"].Value.Replace(",", "", StringComparison.Ordinal), m.Groups["cents"].Value));
        return result;
    }

    private static long Cents(string whole, string fraction) =>
        Math.Abs(long.Parse(whole, CultureInfo.InvariantCulture)) * 100 + long.Parse(fraction, CultureInfo.InvariantCulture);

    /// <summary>The plausible dates (1990 … 2100) written in a text.</summary>
    public static List<DateOnly> DatesIn(string text)
    {
        var result = new List<(int Index, DateOnly Date)>();
        foreach (Match m in GermanDate().Matches(text ?? ""))
        {
            var year = int.Parse(m.Groups["year"].Value, CultureInfo.InvariantCulture);
            if (year < 100) year += 2000;
            Add(result, m.Index, year, int.Parse(m.Groups["month"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["day"].Value, CultureInfo.InvariantCulture));
        }
        foreach (Match m in IsoDate().Matches(text ?? ""))
            Add(result, m.Index, int.Parse(m.Groups["year"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["month"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["day"].Value, CultureInfo.InvariantCulture));
        foreach (Match m in NamedMonthDate().Matches(text ?? ""))
            Add(result, m.Index, int.Parse(m.Groups["year"].Value, CultureInfo.InvariantCulture), MonthOf(m.Groups["month"].Value), int.Parse(m.Groups["day"].Value, CultureInfo.InvariantCulture));
        return result.OrderBy(r => r.Index).Select(r => r.Date).ToList();
    }

    private static int MonthOf(string name) => name.ToUpperInvariant()[..3] switch
    {
        "JAN" => 1,
        "FEB" => 2,
        "MÄR" or "MAR" => 3,
        "APR" => 4,
        "MAI" or "MAY" => 5,
        "JUN" => 6,
        "JUL" => 7,
        "AUG" => 8,
        "SEP" => 9,
        "OKT" or "OCT" => 10,
        "NOV" => 11,
        _ => 12,
    };

    private static void Add(List<(int, DateOnly)> list, int index, int year, int month, int day)
    {
        if (year is < 1990 or > 2100 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return;
        list.Add((index, new DateOnly(year, month, day)));
    }

    /// <summary>The IBANs (checksum valid) in a text, without spaces.</summary>
    public static List<string> IbansIn(string text)
    {
        var result = new List<string>();
        foreach (Match m in Iban().Matches(text ?? ""))
        {
            var iban = m.Groups["iban"].Value.Replace(" ", "", StringComparison.Ordinal);
            // a trailing group may belong to the next word: try the longest valid prefix
            for (var len = iban.Length; len >= 15; len--)
                if (IsValidIban(iban[..len])) { result.Add(iban[..len]); break; }
        }
        return result.Distinct(StringComparer.Ordinal).ToList();
    }

    public static bool IsValidIban(string iban)
    {
        if (iban.Length is < 15 or > 34 || !iban.All(char.IsAsciiLetterOrDigit)) return false;
        var rearranged = iban[4..] + iban[..4];
        var remainder = 0;
        foreach (var c in rearranged.ToUpperInvariant())
        {
            var value = char.IsAsciiDigit(c) ? c - '0' : c - 'A' + 10;
            remainder = value >= 10 ? (remainder * 100 + value) % 97 : (remainder * 10 + value) % 97;
        }
        return remainder == 1;
    }

    /// <summary>The invoice number after a label ("Rechnungsnummer: R-2024-001"), or on the line below a bare label; null when there is none.</summary>
    public static string? InvoiceNumber(IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        for (var i = 0; i < lines.Count; i++)
        {
            var m = InvoiceNumberPattern().Match(lines[i]);
            if (m.Success && m.Groups["number"].Value.Any(char.IsAsciiDigit)) return m.Groups["number"].Value.TrimEnd('.', '-', '/');
            if (i + 1 < lines.Count && InvoiceNumberPattern().Match(lines[i] + " " + lines[i + 1]) is { Success: true } next
                && next.Groups["number"].Value.Any(char.IsAsciiDigit) && lines[i].Length < 40)
                return next.Groups["number"].Value.TrimEnd('.', '-', '/');
        }
        return null;
    }
}
