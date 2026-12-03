#pragma warning disable S6667 // exceptions aren't logged: their messages may contain payment details
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenBudget.Connectors;
using OpenBudget.Models;
using OpenBudget.Services;

namespace OpenBudget.Payments;

/// <summary>Where an invoice's PDF is: a Seafile library and the path in it. OpenBudget never reads it.</summary>
public sealed record InvoiceFile(string LibraryId, string Path);

/// <summary>The parts of an invoice that are only stored encrypted.</summary>
public sealed record InvoiceDetails(string Recipient, string Iban, string Purpose, string? InvoiceNumber, InvoiceFile? File)
{
    // Never print the details, not even by accident in a log or an exception.
    public override string ToString() => nameof(InvoiceDetails);
}

/// <summary>An invoice as the API and the pages show it. <see cref="Details"/> is null when it can't be decrypted.</summary>
public sealed record InvoiceView(OpenInvoice Invoice, InvoiceDetails? Details, string AccountName, string? Project, string AddedBy);

public enum InvoiceResult
{
    Created,

    /// <summary>The fingerprint is already on an account the user sees: that invoice, unchanged.</summary>
    Existing,
    NotFound,

    /// <summary>The user sees it, but may not change it (a Viewer).</summary>
    Forbidden,

    /// <summary>It isn't open any more, or the other account already has the same PDF.</summary>
    Conflict,
}

/// <summary>
/// Stores the invoices to pay (<see cref="OpenInvoice"/>) and finds out when they're paid. A user sees an invoice when
/// they see its account's transactions, like the account's scheduled payments. It uses unrestricted contexts and checks
/// the access itself, from the user's <see cref="AccessScope"/>.
/// </summary>
public sealed class InvoiceStore
{
    private const string Purpose = "invoice:";

    /// <summary>How long paid and dismissed invoices are kept, so that the same PDF isn't added again.</summary>
    public static readonly TimeSpan KeptAfterClose = TimeSpan.FromDays(365);

    /// <summary>How many days after it was paid the booking of an invoice is looked for.</summary>
    public const int LinkDays = 60;

    private readonly SystemDbContextFactory _system;
    private readonly SecretsProtector _secrets;
    private readonly PaymentStore _payments;
    private readonly InvoiceLinks _links;
    private readonly ChangeNotificationService _notifier;
    private readonly TimeProvider _clock;
    private readonly ILogger<InvoiceStore> _log;

    public InvoiceStore(SystemDbContextFactory system, SecretsProtector secrets, PaymentStore payments, InvoiceLinks links, ChangeNotificationService notifier,
        TimeProvider clock, ILogger<InvoiceStore> log)
    {
        _links = links;
        _system = system;
        _secrets = secrets;
        _payments = payments;
        _notifier = notifier;
        _clock = clock;
        _log = log;
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public static string Money(long cents) => (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);

    public InvoiceDetails? Details(OpenInvoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        if (!_secrets.TryDecrypt(invoice.EncryptedDetails, Purpose + invoice.Fingerprint, out var json)) return null;
        try { return JsonSerializer.Deserialize<InvoiceDetails>(json); }
        catch (JsonException) { return null; }
    }

    /// <summary>The accounts whose transactions the user sees: their own, and those of projects shared with them.</summary>
    private static async Task<(AccessScope Scope, HashSet<long> Accounts)> VisibleAsync(BudgetDbContext db, string userId, CancellationToken ct)
    {
        var scope = await AccessScopeProvider.ComputeAsync(db, userId, ct);
        if (!scope.IsAuthenticated) return (scope, []);
        var own = await db.Accounts.AsNoTracking().Where(a => a.OwnerUserId == userId).Select(a => a.Id).ToListAsync(ct);
        return (scope, own.Concat(scope.SharedAccountIds).ToHashSet());
    }

    /// <summary>The invoice with this fingerprint on an account the user sees (an open one first), or null.</summary>
    public async Task<OpenInvoice?> FindAsync(string userId, string fingerprint, CancellationToken ct)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        return await FindAsync(db, userId, fingerprint, ct);
    }

    private static async Task<OpenInvoice?> FindAsync(BudgetDbContext db, string userId, string fingerprint, CancellationToken ct)
    {
        var (_, visible) = await VisibleAsync(db, userId, ct);
        var all = await db.OpenInvoices.AsNoTracking().Where(i => i.Fingerprint == fingerprint).ToListAsync(ct);
        return all.Where(i => visible.Contains(i.AccountId))
            .OrderBy(i => i.State == InvoiceState.Open ? 0 : 1).ThenByDescending(i => i.UpdatedAt).ThenBy(i => i.Id)
            .FirstOrDefault();
    }

    /// <summary>
    /// Adds an invoice to <paramref name="accountId"/> (which the caller checked the user can pay from), unless one with the
    /// same fingerprint is on an account the user sees: then that one is returned unchanged. A new one is matched right away.
    /// </summary>
    public async Task<(InvoiceResult Result, OpenInvoice? Invoice)> CreateAsync(
        string userId, string fingerprint, long accountId, InvoiceDetails details, long cents, string currency, DateOnly? dueDate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(details);
        OpenInvoice invoice;
        await using (var db = await _system.CreateDbContextAsync(ct))
        {
            // the write lock first, so that simultaneous requests run one after the other; the unique index backs this up
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            if (await FindAsync(db, userId, fingerprint, ct) is { } existing) return (InvoiceResult.Existing, existing);
            var owner = await db.Accounts.AsNoTracking().Where(a => a.Id == accountId).Select(a => a.OwnerUserId).FirstOrDefaultAsync(ct);
            if (owner == null) return (InvoiceResult.NotFound, null);
            if (await db.OpenInvoices.AnyAsync(i => i.AccountId == accountId && i.Fingerprint == fingerprint, ct)) return (InvoiceResult.Conflict, null);
            var now = Now;
            invoice = new OpenInvoice
            {
                Fingerprint = fingerprint,
                AccountId = accountId,
                OwnerUserId = owner,
                AddedByUserId = userId,
                EncryptedDetails = _secrets.Encrypt(JsonSerializer.Serialize(details), Purpose + fingerprint),
                Cents = cents,
                Currency = currency,
                DueDate = dueDate,
                State = InvoiceState.Open,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.OpenInvoices.Add(invoice);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        Publish(invoice.OwnerUserId);
        await MatchAsync(invoice, ct);
        return (InvoiceResult.Created, await GetAsync(invoice.Id, ct));
    }

    private async Task<OpenInvoice?> GetAsync(long id, CancellationToken ct)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        return await db.OpenInvoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, ct);
    }

    /// <summary>Moves an open invoice the user sees to <paramref name="accountId"/> (which the caller checked the user can pay from).</summary>
    public async Task<(InvoiceResult Result, OpenInvoice? Invoice)> MoveAsync(string userId, string fingerprint, long accountId, CancellationToken ct)
    {
        string before, after;
        long id;
        await using (var db = await _system.CreateDbContextAsync(ct))
        {
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            if (await FindAsync(db, userId, fingerprint, ct) is not { } invoice) return (InvoiceResult.NotFound, null);
            if (invoice.State != InvoiceState.Open) return (InvoiceResult.Conflict, invoice);
            if (invoice.AccountId == accountId) return (InvoiceResult.Existing, invoice);
            var owner = await db.Accounts.AsNoTracking().Where(a => a.Id == accountId).Select(a => a.OwnerUserId).FirstOrDefaultAsync(ct);
            if (owner == null) return (InvoiceResult.NotFound, null);
            if (await db.OpenInvoices.AnyAsync(i => i.AccountId == accountId && i.Fingerprint == fingerprint, ct)) return (InvoiceResult.Conflict, invoice);
            var now = Now;
            await db.OpenInvoices.Where(i => i.Id == invoice.Id && i.State == InvoiceState.Open).ExecuteUpdateAsync(s => s
                .SetProperty(i => i.AccountId, accountId).SetProperty(i => i.OwnerUserId, owner).SetProperty(i => i.UpdatedAt, now), ct);
            await tx.CommitAsync(ct);
            (before, after, id) = (invoice.OwnerUserId, owner, invoice.Id);
        }
        Publish(before);
        if (after != before) Publish(after);
        return (InvoiceResult.Existing, await GetAsync(id, ct));
    }

    /// <summary>
    /// Dismisses an open invoice (paid some other way). Only whoever may edit the account's bookings can. One that was
    /// dismissed already counts as done; a paid one is a conflict.
    /// </summary>
    public async Task<InvoiceResult> DismissAsync(string userId, string fingerprint, CancellationToken ct)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        var invoice = await FindAsync(db, userId, fingerprint, ct);
        if (invoice is not { State: InvoiceState.Open })
            return invoice == null ? InvoiceResult.NotFound : invoice.State == InvoiceState.Dismissed ? InvoiceResult.Existing : InvoiceResult.Conflict;
        return await DismissAsync(await AccessScopeProvider.ComputeAsync(db, userId, ct), invoice.Id, ct);
    }

    /// <summary>Dismisses an open invoice from the Scheduled page, if <paramref name="scope"/> may edit its account's bookings.</summary>
    public async Task<InvoiceResult> DismissAsync(AccessScope scope, long id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (await GetAsync(id, ct) is not { State: InvoiceState.Open } invoice) return InvoiceResult.NotFound;
        if (!scope.CanEditTransactionsOf(invoice.OwnerUserId, invoice.AccountId)) return InvoiceResult.Forbidden;
        return await CloseAsync(invoice, InvoiceState.Dismissed, null, null, ct) ? InvoiceResult.Existing : InvoiceResult.NotFound;
    }

    /// <summary>
    /// Puts a dismissed invoice back on the list, for someone who may edit its account's bookings, and checks right away
    /// whether it was paid meanwhile. A paid one stays paid (<see cref="InvoiceResult.Conflict"/>).
    /// </summary>
    public async Task<InvoiceResult> ReopenAsync(string userId, string fingerprint, CancellationToken ct)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        var invoice = await FindAsync(db, userId, fingerprint, ct);
        if (invoice == null) return InvoiceResult.NotFound;
        if (invoice.State == InvoiceState.Open) return InvoiceResult.Existing;
        if (invoice.State != InvoiceState.Dismissed) return InvoiceResult.Conflict;
        var scope = await AccessScopeProvider.ComputeAsync(db, userId, ct);
        if (!scope.CanEditTransactionsOf(invoice.OwnerUserId, invoice.AccountId)) return InvoiceResult.Forbidden;
        var now = Now;
        var changed = await db.OpenInvoices.Where(i => i.Id == invoice.Id && i.State == InvoiceState.Dismissed).ExecuteUpdateAsync(s => s
            .SetProperty(i => i.State, InvoiceState.Open).SetProperty(i => i.ClosedAt, (DateTime?)null)
            .SetProperty(i => i.UpdatedAt, now), ct) == 1;
        if (!changed) return InvoiceResult.Conflict;
        Publish(invoice.OwnerUserId);
        if (await GetAsync(invoice.Id, ct) is { } reopened) await MatchAsync(reopened, ct);
        return InvoiceResult.Existing;
    }

    private async Task<bool> CloseAsync(OpenInvoice invoice, InvoiceState state, string? paidBy, DateOnly? paidDate, CancellationToken ct)
    {
        var now = Now;
        await using var db = await _system.CreateDbContextAsync(ct);
        var changed = await db.OpenInvoices.Where(i => i.Id == invoice.Id && i.State == InvoiceState.Open).ExecuteUpdateAsync(s => s
            .SetProperty(i => i.State, state).SetProperty(i => i.PaidBy, paidBy).SetProperty(i => i.PaidDate, paidDate)
            .SetProperty(i => i.ClosedAt, now).SetProperty(i => i.UpdatedAt, now), ct) == 1;
        if (changed) Publish(invoice.OwnerUserId);
        return changed;
    }

    private void Publish(string ownerUserId) => _notifier.Publish(new DataChange(DataArea.ImportedData, OwnerUserId: ownerUserId));

    // ---- matching ----

    /// <summary>
    /// Whether a booking, standing order or scheduled transfer the invoice's adder sees is a likely match for it (the rules of
    /// <see cref="PaymentMatchService"/>): then it's paid. Open or unknown payments don't count.
    /// </summary>
    public async Task<bool> MatchAsync(OpenInvoice invoice, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        if (Details(invoice) is not { } d) return false;
        var scope = await AccessScopeProvider.ComputeAsync(_system, invoice.AddedByUserId, ct);
        if (!scope.IsAuthenticated) return false;
        var matcher = new PaymentMatchService(new ScopedTo(_system, scope), _payments, _clock);
        var found = await matcher.FindAsync(invoice.AddedByUserId, new PaymentDetails(d.Recipient, d.Iban, Money(invoice.Cents), invoice.Currency, d.Purpose), ct);
        if (found?.Matches.FirstOrDefault(m => m.Strength == "likely" && m.Kind != "payment") is not { } match) return false;
        if (!await CloseAsync(invoice, InvoiceState.Paid, match.Kind, match.Date, ct)) return false;
        if (match.TransactionId is { } booking && d.File != null) await LinkAsync(invoice, d.File, booking, ct);
        return true;
    }

    /// <summary>Matches every open invoice (after a bank sync). One that fails doesn't stop the others.</summary>
    public async Task MatchOpenAsync(CancellationToken ct)
    {
        List<OpenInvoice> open;
        await using (var db = await _system.CreateDbContextAsync(ct))
            open = await db.OpenInvoices.AsNoTracking().Where(i => i.State == InvoiceState.Open).ToListAsync(ct);
        foreach (var invoice in open)
        {
            try { await MatchAsync(invoice, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning("Invoice {Id} could not be matched ({Kind}).", invoice.Id, ex.GetType().Name);
            }
        }
        await LinkPaidAsync(ct);
        await ReopenUnpaidAsync(ct);
    }

    /// <summary>How long after a payment or order paid an invoice it's left alone, so the bank's lists can show it first.</summary>
    internal static readonly TimeSpan PendingGrace = TimeSpan.FromMinutes(30);

    /// <summary>
    /// An invoice that a payment, scheduled transfer or standing order paid, but no booking yet, is open again once nothing
    /// pays it any more: the order was deleted at the bank, for example. One that fails doesn't stop the others.
    /// </summary>
    public async Task ReopenUnpaidAsync(CancellationToken ct)
    {
        var before = Now - PendingGrace;
        string[] pending = ["payment", "scheduledTransfer", "standingOrder"];
        List<OpenInvoice> paid;
        await using (var db = await _system.CreateDbContextAsync(ct))
            paid = await db.OpenInvoices.AsNoTracking()
                .Where(i => i.State == InvoiceState.Paid && i.TransactionId == null && i.PaidBy != null && pending.Contains(i.PaidBy)
                    && i.ClosedAt != null && i.ClosedAt < before)
                .ToListAsync(ct);
        foreach (var invoice in paid)
        {
            try { await ReopenIfUnpaidAsync(invoice, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning("Invoice {Id} could not be checked again ({Kind}).", invoice.Id, ex.GetType().Name);
            }
        }
    }

    private async Task ReopenIfUnpaidAsync(OpenInvoice invoice, CancellationToken ct)
    {
        if (Details(invoice) is not { } d) return;
        var scope = await AccessScopeProvider.ComputeAsync(_system, invoice.AddedByUserId, ct);
        if (!scope.IsAuthenticated) return;
        var matcher = new PaymentMatchService(new ScopedTo(_system, scope), _payments, _clock);
        var found = await matcher.FindAsync(invoice.AddedByUserId, new PaymentDetails(d.Recipient, d.Iban, Money(invoice.Cents), invoice.Currency, d.Purpose), ct);
        // Unknown means the answer isn't there yet: then nothing changes.
        if (found == null || found.Matches.Any(m => m.Strength == "likely")) return;
        var now = Now;
        await using var db = await _system.CreateDbContextAsync(ct);
        if (await db.OpenInvoices.Where(i => i.Id == invoice.Id && i.State == InvoiceState.Paid && i.TransactionId == null).ExecuteUpdateAsync(s => s
                .SetProperty(i => i.State, InvoiceState.Open).SetProperty(i => i.PaidBy, (string?)null).SetProperty(i => i.PaidDate, (DateOnly?)null)
                .SetProperty(i => i.ClosedAt, (DateTime?)null).SetProperty(i => i.UpdatedAt, now), ct) == 1)
            Publish(invoice.OwnerUserId);
    }

    // ---- the booking that paid it ----

    /// <summary>
    /// Looks for the bookings of paid invoices with a file that have none yet, up to <see cref="LinkDays"/> days after they
    /// were paid: a likely match of the same rules, from the day it was paid on, that no other invoice has. One that fails
    /// doesn't stop the others.
    /// </summary>
    public async Task LinkPaidAsync(CancellationToken ct)
    {
        var from = PaymentValidation.Today(_clock.GetUtcNow()).AddDays(-LinkDays);
        List<OpenInvoice> paid;
        await using (var db = await _system.CreateDbContextAsync(ct))
            paid = await db.OpenInvoices.AsNoTracking()
                // a pending booking that was linked may have been replaced by the booked one: its link went with it. A link
                // removed by hand from a booking that is still there stays removed.
                .Where(i => i.State == InvoiceState.Paid && i.PaidDate != null && i.PaidDate >= from
                    && (i.TransactionId == null || !db.Transactions.Any(t => t.Id == i.TransactionId)))
                .ToListAsync(ct);
        foreach (var invoice in paid)
        {
            try { await FindBookingAsync(invoice, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning("The booking of invoice {Id} could not be looked for ({Kind}).", invoice.Id, ex.GetType().Name);
            }
        }
    }

    private async Task FindBookingAsync(OpenInvoice invoice, CancellationToken ct)
    {
        if (Details(invoice) is not { File: { } file } d) return;
        var scope = await AccessScopeProvider.ComputeAsync(_system, invoice.AddedByUserId, ct);
        if (!scope.IsAuthenticated) return;
        var matcher = new PaymentMatchService(new ScopedTo(_system, scope), _payments, _clock);
        var found = await matcher.FindAsync(invoice.AddedByUserId, new PaymentDetails(d.Recipient, d.Iban, Money(invoice.Cents), invoice.Currency, d.Purpose), ct);
        var bookings = (found?.Matches ?? [])
            .Where(m => m is { Kind: "transaction", Strength: "likely", TransactionId: not null } && m.Date >= invoice.PaidDate)
            .OrderBy(m => m.Date).Select(m => m.TransactionId!.Value).ToList();
        foreach (var booking in bookings)
            if (await LinkAsync(invoice, file, booking, ct)) return;
    }

    /// <summary>
    /// Links the booking to the invoice's PDF, unless the booking paid another invoice or the invoice was linked meanwhile.
    /// A booking that has the PDF already (linked by hand) keeps its one link.
    /// </summary>
    private async Task<bool> LinkAsync(OpenInvoice invoice, InvoiceFile file, long transactionId, CancellationToken ct)
    {
        string owner;
        await using (var db = await _system.CreateDbContextAsync(ct))
        {
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            var booking = await db.Transactions.AsNoTracking().Where(t => t.Id == transactionId && t.AccountId != null)
                .Select(t => new { t.AccountId, t.OwnerUserId }).FirstOrDefaultAsync(ct);
            if (booking == null || await db.OpenInvoices.AnyAsync(i => i.TransactionId == transactionId && i.Id != invoice.Id, ct)) return false;
            // unchanged since it was read: not linked, or linked to a booking that's gone
            if (await db.OpenInvoices.Where(i => i.Id == invoice.Id && i.TransactionId == invoice.TransactionId)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.TransactionId, transactionId), ct) != 1)
                return false;
            owner = await db.Accounts.AsNoTracking().Where(a => a.Id == booking.AccountId).Select(a => a.OwnerUserId).FirstOrDefaultAsync(ct) ?? booking.OwnerUserId;
            if (await db.TransactionDocuments.AnyAsync(x => x.TransactionId == transactionId && x.Fingerprint == invoice.Fingerprint, ct))
            {
                await tx.CommitAsync(ct);
                return true;
            }
            db.TransactionDocuments.Add(new TransactionDocument
            {
                TransactionId = transactionId,
                AccountId = booking.AccountId!.Value,
                OwnerUserId = owner,
                Fingerprint = invoice.Fingerprint,
                EncryptedFile = _links.Encrypt(invoice.Fingerprint, file),
                CreatedAt = Now,
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        Publish(owner);
        return true;
    }

    /// <summary>A payment was accepted: the open invoices with the same IBAN, amount and purpose that the payer sees are paid.</summary>
    public async Task PaidByPaymentAsync(string payerUserId, PaymentDetails payment, DateOnly date, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payment);
        List<OpenInvoice> open;
        await using (var db = await _system.CreateDbContextAsync(ct))
        {
            var (_, visible) = await VisibleAsync(db, payerUserId, ct);
            open = (await db.OpenInvoices.AsNoTracking().Where(i => i.State == InvoiceState.Open && i.Cents == payment.Cents).ToListAsync(ct))
                .Where(i => visible.Contains(i.AccountId)).ToList();
        }
        foreach (var invoice in open)
        {
            if (Details(invoice) is { } d && d.Iban == payment.Iban && d.Purpose == payment.Purpose && invoice.Currency == payment.Currency)
                await CloseAsync(invoice, InvoiceState.Paid, "payment", date, ct);
        }
    }

    // ---- reading ----

    /// <summary>The open invoices on any account the user sees, soonest due first.</summary>
    public async Task<List<InvoiceView>> ListOpenAsync(string userId, CancellationToken ct)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        var (_, visible) = await VisibleAsync(db, userId, ct);
        var ids = visible.ToList();
        var open = await db.OpenInvoices.AsNoTracking().Where(i => i.State == InvoiceState.Open && ids.Contains(i.AccountId)).ToListAsync(ct);
        return (await DescribeAsync(db, userId, open, ct))
            .OrderBy(v => v.Invoice.DueDate ?? DateOnly.MinValue).ThenBy(v => v.Invoice.CreatedAt).ThenBy(v => v.Invoice.Id).ToList();
    }

    /// <summary>One invoice as the user sees it.</summary>
    public async Task<InvoiceView> DescribeAsync(string userId, OpenInvoice invoice, CancellationToken ct)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        return (await DescribeAsync(db, userId, [invoice], ct))[0];
    }

    private async Task<List<InvoiceView>> DescribeAsync(BudgetDbContext db, string userId, List<OpenInvoice> invoices, CancellationToken ct)
    {
        var scope = await AccessScopeProvider.ComputeAsync(db, userId, ct);
        var accountIds = invoices.Select(i => i.AccountId).Distinct().ToList();
        var accounts = await db.Accounts.AsNoTracking().Where(a => accountIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Name ?? "", ct);
        var projects = await AccountProjects.NamesAsync(db, scope, accountIds, ct);
        var userIds = invoices.Select(i => i.AddedByUserId).Distinct(StringComparer.Ordinal).ToList();
        var users = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => AppUser.ShownName(u.DisplayName, u.UserName), StringComparer.Ordinal, ct);
        return invoices.Select(i => new InvoiceView(i, Details(i), accounts.GetValueOrDefault(i.AccountId, ""), projects.GetValueOrDefault(i.AccountId),
            users.GetValueOrDefault(i.AddedByUserId, ""))).ToList();
    }

    /// <summary>The open invoices on these accounts (the caller checked that the user sees them), with their details.</summary>
    public async Task<List<(OpenInvoice Invoice, InvoiceDetails Details)>> OpenOnAccountsAsync(IReadOnlyCollection<long> accountIds, CancellationToken ct)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        var open = await db.OpenInvoices.AsNoTracking().Where(i => i.State == InvoiceState.Open && accountIds.Contains(i.AccountId)).ToListAsync(ct);
        return open.Select(i => (i, Details(i))).Where(x => x.Item2 != null).Select(x => (x.i, x.Item2!)).ToList();
    }

    // ---- cleaning up ----

    /// <summary>Deletes invoices a year after they were paid or dismissed. Open ones stay.</summary>
    public async Task CleanUpAsync(CancellationToken ct)
    {
        var before = Now - KeptAfterClose;
        await using var db = await _system.CreateDbContextAsync(ct);
        await db.OpenInvoices.Where(i => i.State != InvoiceState.Open && i.ClosedAt != null && i.ClosedAt <= before).ExecuteDeleteAsync(ct);
    }

    /// <summary>Contexts that see what <paramref name="scope"/> sees: for matching on behalf of the invoice's adder.</summary>
    private sealed class ScopedTo(SystemDbContextFactory system, AccessScope scope) : IDbContextFactory<BudgetDbContext>
    {
        public BudgetDbContext CreateDbContext()
        {
            var db = system.CreateDbContext();
            db.Scope = scope;
            return db;
        }
    }
}
