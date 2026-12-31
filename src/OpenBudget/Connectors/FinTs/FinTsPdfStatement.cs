using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using OpenBudget.Connectors.Receipts;

namespace OpenBudget.Connectors.FinTs;

/// <summary>The PDF of an HKEKP answer: its encoding on the wire and the date printed in it.</summary>
internal static partial class FinTsPdfStatement
{
    /// <summary>The PDF's bytes, or null when there is none. Banks send it as is or, following version 1 of the specification, in Base64.</summary>
    public static byte[]? Decode(string data)
    {
        if (data.StartsWith("%PDF", StringComparison.Ordinal)) return Encoding.Latin1.GetBytes(data);
        try
        {
            var bytes = Convert.FromBase64String(data);
            return bytes.AsSpan().StartsWith("%PDF"u8) ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The statement's date: the closing balance's ("Kontostand am …"), else the latest one of <paramref name="year"/> in
    /// the text, else the end of that year; never after <paramref name="today"/>.
    /// </summary>
    public static DateOnly DateOf(byte[] pdf, int year, DateOnly today) =>
        DateIn(string.Join('\n', ReadLines(pdf)), year, today);

    internal static DateOnly DateIn(string text, int year, DateOnly today)
    {
        var end = new DateOnly(year, 12, 31);
        var fallback = end < today ? end : today;
        return Latest(BalanceDate().Matches(text), d => d <= today)
            ?? Latest(AnyDate().Matches(text), d => d.Year == year && d <= today)
            ?? fallback;
    }

    private static DateOnly? Latest(MatchCollection matches, Func<DateOnly, bool> plausible)
    {
        DateOnly? latest = null;
        foreach (Match match in matches)
        {
            if (DateOnly.TryParseExact(match.Groups["date"].Value, "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                && plausible(date) && (latest == null || date > latest))
                latest = date;
        }
        return latest;
    }

    [GeneratedRegex(@"Kontostand\s+am\s+(?<date>\d{2}\.\d{2}\.\d{4})", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BalanceDate();

    [GeneratedRegex(@"\b(?<date>\d{2}\.\d{2}\.\d{4})\b", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AnyDate();

    private static List<string> ReadLines(byte[] pdf)
    {
        try
        {
            return ReceiptPdf.Lines(pdf);
        }
        catch (InvalidDataException)
        {
            return []; // the document is still worth keeping
        }
    }
}
