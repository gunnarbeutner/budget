using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using OpenBudget.Services;

namespace OpenBudget.Connectors.FinTs;

/// <summary>Number and date helpers for the formats banks use.</summary>
internal static class FinTsFormats
{
    /// <summary>"1234,56" or "1234," (German decimal comma) to a decimal.</summary>
    public static decimal? ParseAmount(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var normalized = text.Trim().Replace(',', '.');
        if (normalized.EndsWith('.', StringComparison.Ordinal)) normalized += "0";
        return decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    public static DateOnly? ParseDate(string? yyyymmdd) =>
        DateOnly.TryParseExact(yyyymmdd, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    public static string FormatDate(DateOnly date) => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
}

/// <summary>Reads camt.052 / camt.053 documents (any version) into transactions.</summary>
internal static class CamtParser
{
    /// <summary>
    /// Entries of one document. <paramref name="bookedDocument"/> says where the bank put it: entries of a booked
    /// document count when they are booked (BOOK or no status), entries of a not-booked document when they are pending.
    /// </summary>
    public static List<RemoteTransaction> Parse(string xml, bool bookedDocument)
    {
        XDocument doc;
        try
        {
            doc = Load(xml);
        }
        catch (XmlException ex)
        {
            throw new FinTsProtocolException("The bank sent an unreadable camt document.", ex);
        }

        var result = new List<RemoteTransaction>();
        foreach (var entry in doc.Descendants().Where(e => e.Name.LocalName == "Ntry"))
        {
            var status = Text(entry, "Sts") ?? Text(entry, "Sts", "Cd");
            var booked = status is null || string.Equals(status, "BOOK", StringComparison.OrdinalIgnoreCase);
            if (booked != bookedDocument) continue;

            var amountElement = Child(entry, "Amt");
            if (amountElement == null || !decimal.TryParse(amountElement.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount)) continue;
            var credit = !string.Equals(Text(entry, "CdtDbtInd"), "DBIT", StringComparison.OrdinalIgnoreCase);
            if (string.Equals(Text(entry, "RvslInd"), "true", StringComparison.OrdinalIgnoreCase)) credit = !credit;
            var signed = credit ? amount : -amount;

            var bookingDate = Date(entry, "BookgDt") ?? Date(entry, "ValDt");
            if (bookingDate == null) continue;
            var details = entry.Descendants().FirstOrDefault(e => e.Name.LocalName == "TxDtls");
            var counterparty = details == null ? null : (credit ? PartyName(details, "Dbtr") : PartyName(details, "Cdtr"));
            var ustrd = details == null ? [] : details.Descendants().Where(e => e.Name.LocalName == "Ustrd").Select(e => e.Value).ToList();
            // The identity key reads the pieces trimmed and joined with a space, as it always has.
            var keyPurpose = string.Join(' ', ustrd.Select(v => v.Trim()).Where(v => v.Length > 0));
            var text = Mt940Parser.JoinUstrd(ustrd.Select(v => v.TrimStart()).ToList()).Trim();
            if (string.IsNullOrEmpty(keyPurpose)) text = keyPurpose = Text(entry, "AddtlNtryInf") ?? "";
            var tags = SepaPurpose.Parse(text);
            var purpose = SepaPurpose.Remittance(text);
            var reference = Text(entry, "AcctSvcrRef");
            if (string.Equals(reference, "NOTPROVIDED", StringComparison.OrdinalIgnoreCase) || string.Equals(reference, "NONREF", StringComparison.OrdinalIgnoreCase)) reference = null;

            result.Add(new RemoteTransaction(
                signed,
                amountElement.Attribute("Ccy")?.Value ?? "EUR",
                bookingDate.Value,
                Date(entry, "ValDt"),
                string.IsNullOrWhiteSpace(counterparty) ? null : counterparty.Trim(),
                purpose,
                booked,
                reference,
                details == null ? null : Deep(details, credit ? "DbtrAcct" : "CdtrAcct", "IBAN"),
                details == null ? null : Deep(details, credit ? "DbtrAgt" : "CdtrAgt", "BIC") ?? Deep(details, credit ? "DbtrAgt" : "CdtrAgt", "BICFI"),
                details == null ? null : Deep(details, "AddtlTxInf"),
                Sepa(entry, details, tags))
            { KeyPurpose = keyPurpose.Length == 0 || keyPurpose == purpose ? null : keyPurpose, IdIsUnique = false });
        }
        return result;
    }

    /// <summary>
    /// The FinTS wire is read as ISO-8859-1, so a camt document arrives as one character per byte. Its bytes are read
    /// again with the encoding the XML declares (UTF-8 when it declares none); a document whose bytes do not fit that
    /// encoding, or text that is not one character per byte, is read as it stands.
    /// </summary>
    private static XDocument Load(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        if (xml.All(c => c <= 'ÿ'))
        {
            try
            {
                using var stream = new MemoryStream(Encoding.Latin1.GetBytes(xml));
                using var bytesReader = XmlReader.Create(stream, settings);
                return XDocument.Load(bytesReader);
            }
            catch (XmlException) when (xml.Any(c => c > '\u007F'))
            {
                // Bytes that are not valid in the declared encoding: the text is read below as it stands.
            }
        }
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        return XDocument.Load(reader);
    }

    /// <summary>The longest unstructured remittance piece (Ustrd); one of that length may end mid-word.</summary>

    /// <summary>SEPA details from the structured elements, else from the tags in the remittance text.</summary>
    private static SepaDetails? Sepa(XElement entry, XElement? details, Dictionary<string, string> tags)
    {
        static string? Real(string? v) => v == null || v.Equals("NOTPROVIDED", StringComparison.OrdinalIgnoreCase) ? null : v;
        var code = Deep(details ?? entry, "BkTxCd", "Prtry", "Cd") ?? Deep(entry, "BkTxCd", "Prtry", "Cd");
        var sepa = details == null
            ? new SepaDetails(tags.GetValueOrDefault("EREF"), tags.GetValueOrDefault("MREF"), tags.GetValueOrDefault("CRED"), code)
            : new SepaDetails(
                Real(Deep(details, "Refs", "EndToEndId")) ?? tags.GetValueOrDefault("EREF"),
                Real(Deep(details, "Refs", "MndtId") ?? Deep(details, "MndtRltdInf", "MndtId")) ?? tags.GetValueOrDefault("MREF"),
                Real(Deep(details, "CdtrSchmeId", "Othr", "Id") ?? Deep(details, "CdtrSchmeId", "Id")) ?? tags.GetValueOrDefault("CRED"),
                code,
                null,
                Deep(details, "RtrInf", "Rsn", "Cd") ?? Deep(details, "RtrInf", "AddtlInf"));
        return sepa == new SepaDetails() ? null : sepa;
    }

    /// <summary>Text of the first element reached by following <paramref name="path"/> through descendants; null when missing or empty.</summary>
    private static string? Deep(XElement parent, params string[] path)
    {
        IEnumerable<XElement> current = [parent];
        foreach (var name in path)
            current = current.SelectMany(c => c.Descendants().Where(e => e.Name.LocalName == name)).Take(1).ToList();
        var value = current.FirstOrDefault()?.Value.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static XElement? Child(XElement parent, string name) => parent.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    private static string? Text(XElement parent, params string[] path)
    {
        var current = parent;
        foreach (var name in path)
        {
            current = Child(current, name);
            if (current == null) return null;
        }
        var value = current.Value.Trim();
        return value.Length == 0 ? null : value;
    }

    private static DateOnly? Date(XElement entry, string name)
    {
        var container = Child(entry, name);
        if (container == null) return null;
        var text = (Child(container, "Dt") ?? Child(container, "DtTm"))?.Value;
        if (string.IsNullOrEmpty(text) || text.Length < 10) return null;
        return DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    private static string? PartyName(XElement details, string role)
    {
        var party = details.Descendants().FirstOrDefault(e => e.Name.LocalName == role);
        return party?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Nm")?.Value;
    }
}

/// <summary>Reads MT940 statements (HKKAZ) into transactions.</summary>
internal static partial class Mt940Parser
{
    [GeneratedRegex(@"^(?<vd>\d{6})(?<bd>\d{4})?(?<mark>RC|RD|EC|ED|C|D)(?<fund>[A-Z])?(?<amt>\d+,\d*)N(?<code>[A-Z0-9]{3})(?<rest>.*)$", RegexOptions.Singleline | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex EntryLine();

    [GeneratedRegex(@"(?<tag>EREF|KREF|MREF|CRED|DEBT|SVWZ|ABWA|ABWE|IBAN|BIC|COAM|OAMT|ORDP|BENM|PURP)\+", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PurposeTag();

    public static List<RemoteTransaction> Parse(string mt940, string defaultCurrency, bool booked)
    {
        var result = new List<RemoteTransaction>();
        var currency = defaultCurrency;
        string? entryLine = null;
        var infoLines = new List<string>();
        decimal? opening = null;
        var first = 0;
        var reversals = new List<int>();

        void Flush()
        {
            if (entryLine == null) return;
            var tx = Build(entryLine, string.Concat(infoLines), currency, booked);
            if (tx != null)
            {
                if (EntryLine().Match(entryLine).Groups["mark"].Value is "RC" or "RD") reversals.Add(result.Count);
                result.Add(tx);
            }
            entryLine = null;
            infoLines.Clear();
        }

        var tag = string.Empty;
        var value = new StringBuilder();
        void EndTag()
        {
            var text = value.ToString();
            value.Clear();
            switch (tag)
            {
                case "60F" or "60M":
                    Flush();
                    if (text.Length >= 10) currency = text.Substring(7, 3);
                    opening = Balance(text);
                    first = result.Count;
                    reversals.Clear();
                    break;
                case "62F" or "62M":
                    Flush();
                    CorrectReversals(result, first, reversals, opening, Balance(text));
                    opening = null;
                    break;
                case "61":
                    Flush();
                    entryLine = text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n')[0];
                    break;
                case "86":
                    infoLines.Add(text.Replace("\r", string.Empty, StringComparison.Ordinal));
                    break;
                default:
                    break;
            }
        }

        foreach (var raw in mt940.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length >= 4 && line[0] == ':' && line.IndexOf(':', 1, StringComparison.Ordinal) is var close and > 1 && close <= 4)
            {
                EndTag();
                tag = line[1..close];
                value.Append(line[(close + 1)..]);
            }
            else if (line is "-" || line.StartsWith("-}", StringComparison.Ordinal))
            {
                EndTag();
                tag = string.Empty;
            }
            else if (tag.Length > 0)
            {
                value.Append('\n').Append(line);
            }
        }
        EndTag();
        Flush();
        return result;
    }

    /// <summary>A balance field (:60F:, :62F:): mark, date, currency, amount.</summary>
    private static decimal? Balance(string text) =>
        text.Length > 10 && FinTsFormats.ParseAmount(text[10..].Trim()) is { } amount ? (text[0] == 'D' ? -amount : amount) : null;

    /// <summary>
    /// Banks disagree on whether RC and RD name the reversed booking or the direction of the reversal. When a statement's
    /// entries only lead from its opening to its closing balance with the reversals turned around, they are.
    /// </summary>
    private static void CorrectReversals(List<RemoteTransaction> entries, int first, List<int> reversals, decimal? opening, decimal? closing)
    {
        if (reversals.Count == 0 || opening is not { } from || closing is not { } to) return;
        var missing = to - from - entries.Skip(first).Sum(t => t.Amount);
        if (missing == 0m || missing != -2m * reversals.Sum(i => entries[i].Amount)) return;
        foreach (var i in reversals) entries[i] = entries[i] with { Amount = -entries[i].Amount };
    }

    private static RemoteTransaction? Build(string entryLine, string info, string currency, bool booked)
    {
        var m = EntryLine().Match(entryLine);
        if (!m.Success) return null;
        var valueDate = new DateOnly(2000 + int.Parse(m.Groups["vd"].Value[..2], CultureInfo.InvariantCulture), int.Parse(m.Groups["vd"].Value.AsSpan(2, 2), CultureInfo.InvariantCulture), int.Parse(m.Groups["vd"].Value.AsSpan(4, 2), CultureInfo.InvariantCulture));
        var bookingDate = valueDate;
        if (m.Groups["bd"].Success)
        {
            var month = int.Parse(m.Groups["bd"].Value.AsSpan(0, 2), CultureInfo.InvariantCulture);
            var day = int.Parse(m.Groups["bd"].Value.AsSpan(2, 2), CultureInfo.InvariantCulture);
            var year = valueDate.Year;
            if (month - valueDate.Month > 6) year--;
            else if (valueDate.Month - month > 6) year++;
            if (day >= 1 && day <= DateTime.DaysInMonth(year, Math.Clamp(month, 1, 12))) bookingDate = new DateOnly(year, Math.Clamp(month, 1, 12), day);
        }
        var amount = FinTsFormats.ParseAmount(m.Groups["amt"].Value) ?? 0m;
        var mark = m.Groups["mark"].Value;
        var credit = mark is "C" or "RD" or "EC";
        var signed = credit ? amount : -amount;

        var rest = m.Groups["rest"].Value;
        var slashes = rest.IndexOf("//", StringComparison.Ordinal);
        var bankReference = slashes >= 0 ? rest[(slashes + 2)..].Trim() : null;
        if (string.IsNullOrEmpty(bankReference) || bankReference.Equals("NONREF", StringComparison.OrdinalIgnoreCase)) bankReference = null;

        var i = ParseInfo(info);
        var sepa = new SepaDetails(i.Tags.GetValueOrDefault("EREF"), i.Tags.GetValueOrDefault("MREF"), i.Tags.GetValueOrDefault("CRED"),
            i.Gvc, i.Primanota, i.ReturnReason);
        return new RemoteTransaction(signed, currency, bookingDate, valueDate, i.Name, i.Purpose, booked, bankReference,
            i.Iban ?? i.Tags.GetValueOrDefault("IBAN"), i.Bic ?? i.Tags.GetValueOrDefault("BIC"), i.BookingText,
            sepa == new SepaDetails() ? null : sepa)
        { KeyPurpose = i.KeyPurpose == i.Purpose ? null : i.KeyPurpose, IdIsUnique = false };
    }

    /// <summary>The parts of a :86: field: ?00 booking text, ?10 primanota, ?20-29/?60-63 purpose, ?30 BIC/BLZ, ?31 IBAN/account, ?32-33 name, ?34 return reason; the GVC precedes the first '?'.
    /// <see cref="KeyPurpose"/> is the purpose with the lines run together, as the booking's identity key has it.</summary>
    private sealed record Info86(string? Name, string? Purpose, Dictionary<string, string> Tags, string? Gvc = null, string? BookingText = null,
        string? Primanota = null, string? Bic = null, string? Iban = null, string? ReturnReason = null, string? KeyPurpose = null);

    private static Info86 ParseInfo(string info)
    {
        if (info.Length == 0) return new(null, null, [with(StringComparer.Ordinal)]);
        if (!info.Contains('?', StringComparison.Ordinal))
        {
            // Free text: a line shorter than the block's line width ended at a word break ("… Nuernberg" / "Datum …").
            var text = JoinLines(info.Split('\n'));
            var run = info.Replace("\n", string.Empty, StringComparison.Ordinal);
            return new(null, SepaPurpose.Remittance(text), SepaPurpose.Parse(run), KeyPurpose: run.Trim());
        }
        // Structured: the ?xx subfields carry the structure; a line break may fall anywhere inside one.
        info = info.Replace("\n", string.Empty, StringComparison.Ordinal);
        var fields = new SortedDictionary<int, string>();
        foreach (var part in info.Split('?').Skip(1))
        {
            if (part.Length >= 2 && int.TryParse(part.AsSpan(0, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                fields[n] = fields.GetValueOrDefault(n) + part[2..];
        }
        var purposeFields = fields.Where(f => f.Key is (>= 20 and <= 29) or (>= 60 and <= 63)).Select(f => f.Value).ToList();
        var purposeText = JoinPurposeFields(purposeFields);
        // Tag values (references, mandates) may span fields; they are read from the fields run together.
        var runText = string.Concat(purposeFields);
        var name = string.Join(' ', new[] { fields.GetValueOrDefault(32), fields.GetValueOrDefault(33) }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()));
        var gvc = info[..info.IndexOf('?', StringComparison.Ordinal)].Trim();
        string? F(int n) => fields.GetValueOrDefault(n)?.Trim() is { Length: > 0 } v ? v : null;
        return new(name.Length == 0 ? null : name, SepaPurpose.Remittance(purposeText), SepaPurpose.Parse(runText),
            gvc.Length == 0 ? null : gvc, F(0), F(10), F(30), F(31), F(34), KeyText(runText));
    }

    /// <summary>A ?2x subfield, a SEPA remittance line, a SWIFT line, a camt Ustrd element.</summary>
    private const int FieldWidth = 27, RemittanceWidth = 35, SwiftWidth = 65, UstrdWidth = 140;

    /// <summary>Structured purpose subfields (?20-?29, ?60-?63); see <see cref="JoinWrapped"/>.</summary>
    internal static string JoinPurposeFields(IEnumerable<string> fields) => JoinWrapped(fields.ToList(), FieldWidth, RemittanceWidth);

    /// <summary>Free-text :86: lines; see <see cref="JoinWrapped"/>. A 27-character line is no wrap width here: card
    /// payments end such lines at a word break ("Datum 12.11.2026 Zeit 13:32").</summary>
    internal static string JoinLines(IReadOnlyList<string> lines) => JoinWrapped(lines, RemittanceWidth, SwiftWidth);

    /// <summary>camt Ustrd elements; see <see cref="JoinWrapped"/>.</summary>
    internal static string JoinUstrd(IReadOnlyList<string> pieces) => JoinWrapped(pieces, FieldWidth, RemittanceWidth, SwiftWidth, UstrdWidth);

    /// <summary>Purpose pieces as a bank wrapped them. A full piece (one of the <paramref name="widths"/>, or the width
    /// several pieces of the block share) may end mid-word and runs on into the next; a shorter one ended at a word break.</summary>
    private static string JoinWrapped(IReadOnlyList<string> pieces, params int[] widths)
    {
        var inner = pieces.Take(pieces.Count - 1).Where(p => p.Length > 0).ToList();
        var width = inner.Count == 0 ? 0 : inner.Max(p => p.Length);
        var shared = inner.Count(p => p.Length == width) >= 2;
        return JoinPieces(pieces, p => widths.Contains(p.Length) || p.Length >= UstrdWidth || (shared && p.Length == width));
    }

    /// <summary>Joins pieces, with a space after one that is not <paramref name="full"/> unless either side already has whitespace.</summary>
    internal static string JoinPieces(IEnumerable<string> pieces, Func<string, bool> full)
    {
        var sb = new StringBuilder();
        string? previous = null;
        foreach (var p in pieces)
        {
            if (p.Length == 0) continue;
            if (previous != null && !full(previous) && !char.IsWhiteSpace(sb[^1]) && !char.IsWhiteSpace(p[0])) sb.Append(' ');
            sb.Append(p);
            previous = p;
        }
        return sb.ToString();
    }

    /// <summary>The purpose as the booking's identity key reads it: the SVWZ+ value, else the whole text.</summary>
    private static string? KeyText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var matches = PurposeTag().Matches(text);
        for (var i = 0; i < matches.Count; i++)
        {
            if (!string.Equals(matches[i].Groups["tag"].Value, "SVWZ", StringComparison.Ordinal)) continue;
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : text.Length;
            return text[start..end].Trim();
        }
        return text.Trim();
    }
}

/// <summary>Reads MT535 custody statements (HKWPD) into positions.</summary>
internal static class Mt535Parser
{
    public static List<RemotePosition> Parse(string mt535)
    {
        var positions = new List<RemotePosition>();
        var lines = JoinTags(mt535);
        List<string>? block = null;
        foreach (var line in lines)
        {
            if (line.StartsWith(":16R:FIN", StringComparison.Ordinal)) block = [];
            else if (line.StartsWith(":16S:FIN", StringComparison.Ordinal))
            {
                if (block != null && Build(block) is { } p) positions.Add(p);
                block = null;
            }
            else block?.Add(line);
        }
        return positions;
    }

    /// <summary>Tag lines with their continuation lines folded in (continuations joined by a newline).</summary>
    private static List<string> JoinTags(string text)
    {
        var lines = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line == "-") continue;
            if (line[0] == ':' || lines.Count == 0) lines.Add(line);
            else lines[^1] += "\n" + line;
        }
        return lines;
    }

    private static RemotePosition? Build(List<string> block)
    {
        string? isin = null, wkn = null, name = null, currency = null;
        decimal? quantity = null, price = null, value = null, purchase = null;
        foreach (var line in block)
        {
            if (line.StartsWith(":35B:", StringComparison.Ordinal))
            {
                var parts = line[5..].Split('\n', StringSplitOptions.RemoveEmptyEntries);
                var first = parts[0].Trim();
                if (first.StartsWith("ISIN ", StringComparison.Ordinal))
                {
                    var rest = first[5..].Split('/');
                    isin = rest[0].Trim();
                    if (rest.Length >= 3 && rest[2].Trim().Length > 0) wkn = rest[2].Trim();
                }
                name = string.Join(' ', parts.Skip(1).Select(p => p.Trim()));
            }
            else if (line.StartsWith(":93B::AGGR//", StringComparison.Ordinal) || line.StartsWith(":93B::", StringComparison.Ordinal) && line.Contains("//UNIT/", StringComparison.Ordinal))
            {
                var slash = line.LastIndexOf('/', StringComparison.Ordinal);
                quantity ??= FinTsFormats.ParseAmount(line[(slash + 1)..].Replace("N", "-", StringComparison.Ordinal));
            }
            else if (line.StartsWith(":90B::MRKT//ACTU/", StringComparison.Ordinal))
            {
                (currency, price) = CurrencyAmount(line[17..]);
            }
            else if (line.StartsWith(":90B::AVGE//ACTU/", StringComparison.Ordinal))
            {
                purchase = CurrencyAmount(line[17..]).Amount;
            }
            else if (line.StartsWith(":90A::MRKT//PRCT/", StringComparison.Ordinal))
            {
                price ??= FinTsFormats.ParseAmount(line[17..]);
            }
            else if (line.StartsWith(":19A::HOLD//", StringComparison.Ordinal))
            {
                var (cur, amount) = CurrencyAmount(line[12..]);
                value = amount;
                currency ??= cur;
            }
        }
        if (quantity == null || (isin == null && name == null)) return null;
        value ??= price != null ? quantity * price : null;
        return new RemotePosition(name is { Length: > 0 } ? name : isin ?? "Position", isin, wkn, null, quantity.Value, price, currency, value, purchase);
    }

    private static (string? Currency, decimal? Amount) CurrencyAmount(string text)
    {
        var t = text.Trim();
        var negative = t.StartsWith('N', StringComparison.Ordinal);
        if (negative) t = t[1..];
        if (t.Length < 4) return (null, null);
        var amount = FinTsFormats.ParseAmount(t[3..]);
        return (t[..3], negative ? -amount : amount);
    }
}

/// <summary>A balance from HISAL: the booked balance and, when the bank sends it, the one including pending items.</summary>
internal sealed record FinTsBalance(decimal Booked, decimal? WithPending)
{
    public static FinTsBalance? FromSegment(FinTsSegment hisal)
    {
        var booked = Read(hisal.Deg(3));
        if (booked == null) return null;
        return new FinTsBalance(booked.Value, Read(hisal.Deg(4)));
    }

    private static decimal? Read(IReadOnlyList<string> deg)
    {
        if (deg.Count < 2) return null;
        var amount = FinTsFormats.ParseAmount(deg[1]);
        if (amount == null) return null;
        return string.Equals(deg[0], "D", StringComparison.Ordinal) ? -amount : amount;
    }
}
