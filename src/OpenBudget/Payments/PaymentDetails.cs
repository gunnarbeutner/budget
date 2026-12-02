using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenBudget.Services;

namespace OpenBudget.Payments;

/// <summary>What is paid, and to whom. <see cref="Amount"/> is kept as sent ("20.00").</summary>
public sealed record PaymentDetails(string Recipient, string Iban, string Amount, string Currency, string Purpose)
{
    public decimal Value => decimal.Parse(Amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);

    /// <summary>The amount in cents.</summary>
    public long Cents => (long)(Value * 100);

    // Never print the details, not even by accident in a log or an exception.
    public override string ToString() => nameof(PaymentDetails);
}

/// <summary>A request to create a payment, not yet checked (except that every field is there).</summary>
/// <param name="Instant">As ING's instant transfer (its checkbox ticked); otherwise an ordinary scheduled transfer.</param>
public sealed record PaymentRequest(string AccountId, PaymentDetails Details, string ExecutionDate, bool Instant = false)
{
    public override string ToString() => nameof(PaymentRequest);
}

/// <summary>Checks a request's fields. Nothing is shortened or changed, except for the spaces in an IBAN.</summary>
public static partial class PaymentValidation
{
    public const int MaxRecipient = 70;
    public const int MaxPurpose = 140;

    /// <summary>
    /// The recipient, IBAN, amount, currency and purpose (<paramref name="error"/> is null), or the field that is missing
    /// or not a string.
    /// </summary>
    public static PaymentDetails? ReadDetails(JsonElement body, out string? error)
    {
        var values = new string[5];
        string[] fields = ["recipient", "iban", "amount", "currency", "purpose"];
        for (var i = 0; i < fields.Length; i++)
        {
            if (Text(body, fields[i]) is { } text)
            {
                values[i] = text;
                continue;
            }
            error = fields[i];
            return null;
        }
        error = null;
        return new PaymentDetails(values[0], Iban.Normalize(values[1]), values[2], values[3], values[4]);
    }

    public static string? Text(JsonElement body, string name) =>
        body.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>The first field that isn't valid, or null. The bank has its own limits for amounts.</summary>
    public static string? Invalid(PaymentDetails d)
    {
        ArgumentNullException.ThrowIfNull(d);
        if (d.Recipient.Length == 0 || !ValidText(d.Recipient, MaxRecipient)) return "recipient";
        if (!ValidIban(d.Iban)) return "iban";
        if (!AmountRegex().IsMatch(d.Amount) || d.Value <= 0) return "amount";
        if (d.Currency != "EUR") return "currency";
        return ValidText(d.Purpose, MaxPurpose) ? null : "purpose";
    }

    /// <summary>
    /// The characters German banks accept. Spaces at the start or end and double spaces are refused, because web pages
    /// don't keep them, so they couldn't be compared.
    /// </summary>
    private static bool ValidText(string text, int max) =>
        text.Length <= max && text.Trim() == text && !text.Contains("  ", StringComparison.Ordinal) && TextRegex().IsMatch(text);

    /// <summary>The IBAN has a valid form and check digits (and the right length for a German one).</summary>
    public static bool ValidIban(string iban)
    {
        ArgumentNullException.ThrowIfNull(iban);
        if (!IbanRegex().IsMatch(iban) || (iban.StartsWith("DE", StringComparison.Ordinal) && iban.Length != 22)) return false;
        var rest = 0;
        foreach (var c in iban[4..] + iban[..4])
            rest = char.IsAsciiDigit(c) ? (rest * 10 + (c - '0')) % 97 : (rest * 100 + (c - 'A' + 10)) % 97;
        return rest == 1;
    }

    /// <summary>The date when it is written as yyyy-MM-dd, after today in Germany and at most a year ahead; otherwise null.</summary>
    public static DateOnly? ExecutionDate(string text, DateTimeOffset now) =>
        ParseDate(text) is { } date && date > Today(now) && date <= Today(now).AddYears(1) ? date : null;

    public static DateOnly? ParseDate(string text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    public static DateOnly Today(DateTimeOffset now) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Berlin).DateTime);

    [GeneratedRegex(@"\A(0|[1-9][0-9]{0,8})\.[0-9]{2}\z", RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex AmountRegex();

    [GeneratedRegex(@"\A[A-Z]{2}[0-9]{2}[A-Z0-9]{11,30}\z", RegexOptions.None, 1000)]
    private static partial Regex IbanRegex();

    [GeneratedRegex(@"\A[A-Za-z0-9ÄÖÜäöüß/?:().,'+&*$% \-]*\z", RegexOptions.None, 1000)]
    private static partial Regex TextRegex();
}
