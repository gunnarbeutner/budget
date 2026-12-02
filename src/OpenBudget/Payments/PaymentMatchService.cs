using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OpenBudget.Connectors;
using OpenBudget.Models;
using OpenBudget.Services;

namespace OpenBudget.Payments;

public sealed record PaymentMatch(
    string Kind, string Strength, string AccountName, string Recipient, string Amount, string Currency, string Purpose, DateOnly Date,
    DateOnly? LastDate, string? IntervalUnit, int? IntervalCount, string? PaymentId, string? State,
    [property: System.Text.Json.Serialization.JsonIgnore] long? TransactionId = null);

public sealed record PaymentMatchSource(
    string AccountName, DateTimeOffset? TransactionsAsOf, DateTimeOffset? StandingOrdersAsOf, DateTimeOffset? ScheduledTransfersAsOf);

public sealed record PaymentMatches(IReadOnlyList<PaymentMatch> Matches, IReadOnlyList<PaymentMatchSource> Sources);

/// <summary>
/// Finds what may already cover an invoice, in data OpenBudget already has: standing orders, scheduled transfers and
/// transactions the user can see (through the user-scoped context), and their own open and unknown payments. It changes nothing.
/// </summary>
public sealed partial class PaymentMatchService
{
    public const int MaxMatches = 10;
    /// <summary>How far back a transaction that isn't clearly for this invoice counts. Others count however old they are.</summary>
    public const int PossibleDays = 180;
    private const string Likely = "likely";
    private const string Possible = "possible";

    private readonly IDbContextFactory<BudgetDbContext> _dbFactory;
    private readonly PaymentStore _store;
    private readonly TimeProvider _clock;

    public PaymentMatchService(IDbContextFactory<BudgetDbContext> dbFactory, PaymentStore store, TimeProvider clock)
    {
        _dbFactory = dbFactory;
        _store = store;
        _clock = clock;
    }

    /// <summary>The matches, or null when the user's open payments can't be read (another secrets key).</summary>
    public async Task<PaymentMatches?> FindAsync(string userId, PaymentDetails invoice, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        var now = _clock.GetUtcNow();
        var today = PaymentValidation.Today(now);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var accounts = await db.Accounts.AsNoTracking().Where(a => a.Type == null || a.Type != (long)AccountType.Group).ToDictionaryAsync(a => a.Id, ct);
        string Name(long id) => accounts.GetValueOrDefault(id)?.Name ?? "";
        var found = new List<PaymentMatch>();

        foreach (var o in await db.ScheduledPayments.AsNoTracking().Where(p => p.Amount < 0).ToListAsync(ct))
        {
            if (!accounts.ContainsKey(o.AccountId) || !SameCurrency(o.Currency, invoice)) continue;
            var standing = o.Kind == ScheduledPaymentKind.Standing;
            // a sync a while ago may have left a date in the past
            var next = o.Occurrences(today, today.AddYears(3)).Select(d => (DateOnly?)d).FirstOrDefault();
            if (standing && (o.LastDate < today || (next == null && o.LastDate != null))) continue;
            if (Strength(invoice, o.CounterpartyIban, o.CounterpartyName, -o.Amount, otherAmounts: true) is not { } strength) continue;
            found.Add(new PaymentMatch(standing ? "standingOrder" : "scheduledTransfer", strength, Name(o.AccountId), o.CounterpartyName ?? "", Money(-o.Amount),
                invoice.Currency, o.Purpose ?? "", next ?? o.NextDate, standing ? o.LastDate : null,
                !standing ? null : o.IntervalUnit switch { ScheduleUnit.Week => "week", ScheduleUnit.Month => "month", _ => null },
                standing ? o.IntervalCount : null, null, null));
        }

        foreach (var p in await _store.ListAsync(userId, ct))
        {
            // Accepted ones come from the synced orders and bookings.
            if (p.State > PaymentState.Unknown) continue;
            if (_store.Details(p) is not { } d)
            {
                if (p.State < PaymentState.Unknown) return null;
                continue;
            }
            if (d.Iban != invoice.Iban || d.Cents != invoice.Cents) continue;
            found.Add(new PaymentMatch("payment", Likely, Name(p.AccountId), d.Recipient, d.Amount, d.Currency, d.Purpose, p.ExecutionDate,
                null, null, null, p.Id.ToString("D"), PaymentText.Of(p.State)));
        }

        // Parts of a split booking are left out; its whole keeps the original amount.
        var transactions = await db.Transactions.AsNoTracking()
            .Where(t => t.AccountId != null && (t.Splitted == null || t.Splitted != SplitState.Child)
                && (t.SplitOriginalAmount ?? t.Amount) == -invoice.Cents)
            .Select(t => new { t.Id, t.AccountId, t.Currency, t.Timestamp, t.Name, t.Purpose, t.CounterpartyIban, t.EndToEndReference })
            .ToListAsync(ct);
        foreach (var t in transactions)
        {
            if (!accounts.TryGetValue(t.AccountId!.Value, out var account) || !SameCurrency(string.IsNullOrEmpty(t.Currency) ? account.Currency : t.Currency, invoice)) continue;
            if (Strength(invoice, t.CounterpartyIban, t.Name, invoice.Cents, otherAmounts: false) is not { } strength) continue;
            // Older and imported ones often have no IBAN. Then the amount, the name and the invoice have to be the same.
            strength = SamePurpose(invoice.Purpose, t.Purpose) || SamePurpose(invoice.Purpose, t.EndToEndReference) ? Likely : Possible;
            var date = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(t.Timestamp).UtcDateTime);
            if (strength == Possible && date < today.AddDays(-PossibleDays)) continue;
            found.Add(new PaymentMatch("transaction", strength, Name(account.Id), t.Name ?? "", Money(invoice.Cents), invoice.Currency, t.Purpose ?? "",
                date, null, null, null, null, null, t.Id));
        }

        return new PaymentMatches(
            found.OrderBy(m => m.Strength == Likely ? 0 : 1).ThenBy(m => Math.Abs(m.Date.DayNumber - today.DayNumber)).Take(MaxMatches).ToList(),
            // Only what invoices are paid from and a bank sync keeps up to date. Manual accounts may have synced long ago.
            accounts.Values.Where(a => !a.Closed && a.Type == (long)AccountType.Giro && a.Provider != AccountProviders.Manual && a.LastRefreshUtc != null).OrderBy(a => a.Sort ?? long.MaxValue).ThenBy(a => a.Id)
                .Select(a => new PaymentMatchSource(a.Name ?? "", Utc(a.LastRefreshUtc), Utc(a.StandingOrdersReadAt), Utc(a.ScheduledTransfersReadAt)))
                .ToList());
    }

    private static DateTimeOffset? Utc(DateTime? time) => time is { } t ? new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)) : null;

    private static string Money(long cents) => (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);

    private static bool SameCurrency(string? currency, PaymentDetails invoice) => CurrencySums.Normalize(currency) == invoice.Currency;

    private static string? Strength(PaymentDetails invoice, string? iban, string? name, long cents, bool otherAmounts)
    {
        if (Iban.Normalize(iban) is { Length: > 0 } known)
            return known != invoice.Iban ? null : cents == invoice.Cents ? Likely : otherAmounts ? Possible : null;
        return cents == invoice.Cents && SameName(invoice.Recipient, name) ? Possible : null;
    }

    /// <summary>Both names without spaces, punctuation and case are the same, or the longer one contains the other (at least 5 characters).</summary>
    internal static bool SameName(string a, string? b)
    {
        var (x, y) = (Compact(a), Compact(b));
        var (shorter, longer) = x.Length <= y.Length ? (x, y) : (y, x);
        return shorter.Length > 0 && (shorter == longer || (shorter.Length >= 5 && longer.Contains(shorter, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Whether <paramref name="stored"/> is for the same invoice, ignoring spaces, punctuation and case. After "ReNr." only
    /// the invoice number counts. "KdNr." alone never does, as it's the same on every bill. Any other purpose must be
    /// there in full. A number must not be part of a longer one, so "2026-1" doesn't match "2026-12" or "2026-1-7".
    /// </summary>
    internal static bool SamePurpose(string purpose, string? stored)
    {
        ArgumentNullException.ThrowIfNull(purpose);
        var wanted = purpose;
        if (InvoiceNumber().Match(purpose) is { Success: true } invoice) wanted = invoice.Groups["n"].Value;
        else if (OnlyCustomerNumber().IsMatch(purpose)) return false;
        var chars = Compact(wanted);
        if (chars.Length == 0) return false;
        // The bank may drop, change or add a few characters between letters and digits, also inside a number.
        var pattern = (char.IsAsciiDigit(chars[0]) ? "(?<![a-z0-9][-/_]?|[0-9][.])" : "(?<![a-z0-9])")
            + string.Join("[^a-z0-9]{0,3}", chars.Select(c => c.ToString()))
            + (char.IsAsciiDigit(chars[^1]) ? "(?![-/_]?[a-z0-9]|[.][0-9])" : "(?![a-z0-9])");
        return Regex.IsMatch(SearchText.Fold(stored), pattern, RegexOptions.None, TimeSpan.FromSeconds(1));
    }

    [GeneratedRegex(@"(?<![\p{L}\p{N}])ReNr\b\.?(?<n>[^,;]*)", RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex InvoiceNumber();

    [GeneratedRegex(@"\A\s*KdNr\b[^,;]*[,;]?\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex OnlyCustomerNumber();

    private static string Compact(string? text) => NotAlphanumeric().Replace(SearchText.Fold(text), "");

    [GeneratedRegex("[^a-z0-9]", RegexOptions.None, 1000)]
    private static partial Regex NotAlphanumeric();
}
