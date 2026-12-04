using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenBudget.Connectors;
using OpenBudget.Models;
using OpenBudget.Services;

namespace OpenBudget.Payments;

/// <summary>How creating a payment went.</summary>
public enum PaymentCreation
{
    Created,

    /// <summary>The same request again: the payment as it is now. It isn't started again.</summary>
    Existing,
    IdConflict,
    Duplicate,

    /// <summary>The user's earlier payments can't be read (another secrets key), so they can't be checked.</summary>
    Unavailable,
}

/// <summary>
/// Stores payments. Every state change is one conditional UPDATE, so of two that exclude each other (cancelling and
/// submitting, say) only one can succeed. It uses unrestricted contexts, so every call for a user checks the owner.
/// </summary>
public sealed class PaymentStore
{
    private const string Purpose = "payment:";

    private readonly SystemDbContextFactory _system;
    private readonly SecretsProtector _secrets;
    private readonly ChangeNotificationService _notifier;
    private readonly TimeProvider _clock;

    public PaymentStore(SystemDbContextFactory system, SecretsProtector secrets, ChangeNotificationService notifier, TimeProvider clock)
    {
        _system = system;
        _secrets = secrets;
        _notifier = notifier;
        _clock = clock;
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    /// <summary>"OB" and the first 120 bits of the SHA-256 of the UUID (as lower-case text) as upper-case hex.</summary>
    public static string ReferenceOf(Guid id) => "OB" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToString("D")))[..15]);

    /// <summary>The payment's details, or null when they were deleted or can't be decrypted.</summary>
    public PaymentDetails? Details(Payment payment)
    {
        ArgumentNullException.ThrowIfNull(payment);
        if (!_secrets.TryDecrypt(payment.EncryptedDetails, Purpose + payment.Id.ToString("D"), out var json)) return null;
        try { return JsonSerializer.Deserialize<PaymentDetails>(json); }
        catch (JsonException) { return null; }
    }

    // "instant" is only added when it's true, so the hashes of earlier payments stay the same
    private string DetailsHash(PaymentRequest r) => _secrets.KeyedHash(
        JsonSerializer.Serialize(new[] { r.AccountId, r.Details.Recipient, r.Details.Iban, r.Details.Amount, r.Details.Currency, r.Details.Purpose, r.ExecutionDate }
            .Concat(r.Instant ? ["instant"] : Array.Empty<string>())),
        Purpose + "details");

    /// <summary>What the id of <paramref name="request"/> was used for before, or null if it is new. Deleted payments count.</summary>
    public async Task<(PaymentCreation Result, Payment? Payment)?> FindExistingAsync(string userId, Guid id, PaymentRequest request, CancellationToken ct)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        return Compare(await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct), userId, request);
    }

    private (PaymentCreation Result, Payment? Payment)? Compare(Payment? existing, string userId, PaymentRequest request) =>
        existing == null ? null
        : existing.OwnerUserId == userId && _secrets.IsConfigured && existing.DetailsHash == DetailsHash(request) ? (PaymentCreation.Existing, existing)
        : (PaymentCreation.IdConflict, null);

    /// <summary>
    /// Saves a new payment, after checking the id and duplicates in the same transaction. It takes the database's write
    /// lock first (BEGIN IMMEDIATE), so simultaneous requests run one after the other; unique indexes back this up.
    /// </summary>
    public async Task<(PaymentCreation Result, Payment? Payment)> CreateAsync(
        string userId, Guid id, PaymentRequest request, DateOnly date, long accountId, int loginId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var db = await _system.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        if (Compare(await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct), userId, request) is { } known) return known;

        var d = request.Details;
        // Only open ones count: their requests are still being handled.
        var open = await db.Payments.AsNoTracking().Where(p => p.OwnerUserId == userId && p.State < PaymentState.Unknown).ToListAsync(ct);
        foreach (var p in open)
        {
            // decrypted rather than compared by hash: that would miss payments saved with another secrets key
            if (Details(p) is not { } e) return (PaymentCreation.Unavailable, null);
            if (e.Iban == d.Iban && e.Cents == d.Cents && e.Purpose == d.Purpose) return (PaymentCreation.Duplicate, p);
        }

        var now = Now;
        var payment = new Payment
        {
            Id = id,
            OwnerUserId = userId,
            AccountId = accountId,
            BankLoginId = loginId,
            EncryptedDetails = _secrets.Encrypt(JsonSerializer.Serialize(d), Purpose + id.ToString("D")),
            DetailsHash = DetailsHash(request),
            DuplicateKey = _secrets.KeyedHash(JsonSerializer.Serialize(new[] { userId, d.Iban, d.Amount, d.Purpose }), Purpose + "duplicate"),
            Reference = ReferenceOf(id),
            ExecutionDate = date,
            Instant = request.Instant,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Payments.Add(payment);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        Publish(userId);
        return (PaymentCreation.Created, payment);
    }

    /// <summary>The user's payment. If it's hidden, only its result is left.</summary>
    public async Task<Payment?> GetAsync(string userId, Guid id, CancellationToken ct = default)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        return await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id && p.OwnerUserId == userId, ct);
    }

    /// <summary>The user's payments that aren't hidden, newest first.</summary>
    public async Task<List<Payment>> ListAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        return await db.Payments.AsNoTracking().Where(p => p.OwnerUserId == userId && !p.Deleted).OrderByDescending(p => p.CreatedAt).ToListAsync(ct);
    }

    private async Task<bool> UpdateAsync(
        Guid id, System.Linq.Expressions.Expression<Func<Payment, bool>> when,
        Action<Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<Payment>> set)
    {
        var now = Now;
        await using var db = await _system.CreateDbContextAsync();
        var changed = await db.Payments.Where(p => p.Id == id).Where(when).ExecuteUpdateAsync(s =>
        {
            set(s);
            s.SetProperty(p => p.UpdatedAt, now);
        }) == 1;
        if (changed && await db.Payments.Where(p => p.Id == id).Select(p => p.OwnerUserId).FirstOrDefaultAsync() is { } owner) Publish(owner);
        return changed;
    }

    private void Publish(string userId) => _notifier.Publish(new DataChange(DataArea.Payments, UserId: userId));

    // ---- the app's steps; false: the payment was cancelled or ended meanwhile, so the app must stop ----

    /// <summary>Goes on to a step before submitting.</summary>
    internal Task<bool> StepAsync(Guid id, PaymentState from, PaymentState to)
    {
        if (to >= PaymentState.Submitting) throw new ArgumentOutOfRangeException(nameof(to));
        return UpdateAsync(id, p => p.State == from && !p.MayBeSubmitted,
            s => s.SetProperty(p => p.State, to).SetProperty(p => p.Reason, (PaymentReason?)null).SetProperty(p => p.SignInApproval, false));
    }

    /// <summary>Whether ING's sign-in waits for an approval in the app right now (only while signing in).</summary>
    internal Task<bool> SignInApprovalAsync(Guid id, bool waiting) =>
        UpdateAsync(id, p => p.State == PaymentState.SigningIn && p.SignInApproval != waiting, s => s.SetProperty(p => p.SignInApproval, waiting));

    /// <summary>Right before the click. It can succeed only once per payment, and never after cancelling.</summary>
    internal Task<bool> SubmitAsync(Guid id) =>
        UpdateAsync(id, p => p.State == PaymentState.Checking && !p.MayBeSubmitted,
            s => s.SetProperty(p => p.State, PaymentState.Submitting).SetProperty(p => p.MayBeSubmitted, true));

    /// <summary>The app stopped and the page stays open for its owner, who doesn't control it yet.</summary>
    /// <param name="name">ING's name check, when the page already shows its result (else unchanged).</param>
    internal Task<bool> NeedUserAsync(Guid id, PaymentReason reason, PaymentNameCheck? name = null) =>
        UpdateAsync(id, p => p.State < PaymentState.Unknown, s =>
        {
            s.SetProperty(p => p.State, PaymentState.NeedsUser).SetProperty(p => p.Reason, reason)
                .SetProperty(p => p.Approval, PaymentApproval.Wait).SetProperty(p => p.SignInApproval, false);
            if (name != null) s.SetProperty(p => p.NameCheck, name);
        });

    /// <summary>
    /// Before its owner gets control of the page, where they could submit the transfer themselves: only once the app
    /// stopped, and after submitting only when they shouldn't approve.
    /// </summary>
    internal Task<bool> TakeOverAsync(string userId, Guid id) =>
        UpdateAsync(id, p => p.OwnerUserId == userId
                && ((p.State == PaymentState.NeedsUser && p.Reason != PaymentReason.SignIn)
                    || (p.State == PaymentState.AwaitingApproval && p.Approval == PaymentApproval.No)),
            s => s.SetProperty(p => p.State, PaymentState.NeedsUser).SetProperty(p => p.MayBeSubmitted, true)
                .SetProperty(p => p.Reason, PaymentReason.UserTookOver));

    /// <summary>
    /// What the approval page shows. A summary to approve means nobody is needed any more, also after the owner took
    /// over; otherwise a payment that needs its owner keeps needing them.
    /// </summary>
    internal Task<bool> ApprovalAsync(Guid id, PaymentApproval approval, PaymentNameCheck? name, PaymentReason? reason) =>
        UpdateAsync(id, p => p.MayBeSubmitted && p.State >= PaymentState.Submitting && p.State < PaymentState.Unknown,
            s => s.SetProperty(p => p.State, p => approval == PaymentApproval.Yes || p.State != PaymentState.NeedsUser ? PaymentState.AwaitingApproval : PaymentState.NeedsUser)
                .SetProperty(p => p.Approval, approval).SetProperty(p => p.NameCheck, name).SetProperty(p => p.Reason, reason));

    /// <summary>The owner chose a name on ING's choice of the name, once: the app goes on with the page.</summary>
    /// <param name="chosen">The details with the name chosen there, when it isn't the requested one: they replace them.</param>
    /// <param name="check">What ING's name check found: <see cref="PaymentNameCheck.Near"/> on its choice of the name,
    /// <see cref="PaymentNameCheck.NoMatch"/> on its warning (going on anyway).</param>
    internal Task<bool> NameChosenAsync(string userId, Guid id, PaymentDetails? chosen = null, PaymentNameCheck check = PaymentNameCheck.Near)
    {
        var encrypted = chosen == null ? null : _secrets.Encrypt(JsonSerializer.Serialize(chosen), Purpose + id.ToString("D"));
        return UpdateAsync(id, p => p.OwnerUserId == userId && p.State == PaymentState.NeedsUser && p.Reason == PaymentReason.NameCheck
                && p.NameCheck == check && p.EncryptedDetails != null,
            s =>
            {
                s.SetProperty(p => p.State, PaymentState.Submitting).SetProperty(p => p.Reason, (PaymentReason?)null).SetProperty(p => p.NameCheck, (PaymentNameCheck?)null);
                if (encrypted != null) s.SetProperty(p => p.EncryptedDetails, encrypted);
            });
    }

    /// <summary>The options of ING's choice of the name, while the owner is asked to choose; else null.</summary>
    public IReadOnlyList<string>? NameOptions(Payment payment)
    {
        ArgumentNullException.ThrowIfNull(payment);
        return payment is { State: PaymentState.NeedsUser, Reason: PaymentReason.NameCheck, NameCheck: PaymentNameCheck.Near }
            && Message(payment)?.Split('\n') is { Length: 2 } options ? options : null;
    }

    /// <summary>What ING's page said, or null when there's none or it can't be decrypted. Only for the payment's owner.</summary>
    public string? Message(Payment payment)
    {
        ArgumentNullException.ThrowIfNull(payment);
        return payment.EncryptedMessage != null && _secrets.TryDecrypt(payment.EncryptedMessage, MessagePurpose(payment.Id), out var text) ? text : null;
    }

    private static string MessagePurpose(Guid id) => Purpose + "message:" + id.ToString("D");

    /// <summary>Saves what ING's page said, while the payment is open.</summary>
    internal Task<bool> MessageAsync(Guid id, string message)
    {
        var encrypted = _secrets.Encrypt(message, MessagePurpose(id));
        return UpdateAsync(id, p => p.State < PaymentState.Unknown, s => s.SetProperty(p => p.EncryptedMessage, encrypted));
    }

    /// <summary>
    /// ING refused the form or warned about the name (see <see cref="OpenBudget.Connectors.Ing.TransferRefusal"/>): the
    /// transfer wasn't submitted, so it fails, even after the click. Only while the app alone has the page (its owner
    /// never had control of it).
    /// </summary>
    internal Task<bool> RefusedAsync(Guid id, string message, DateOnly? suggestedDate, PaymentReason reason = PaymentReason.Refused)
    {
        var encrypted = _secrets.Encrypt(message, MessagePurpose(id));
        return UpdateAsync(id, p => p.State == PaymentState.Filling || p.State == PaymentState.Checking || p.State == PaymentState.Submitting
                || (p.State == PaymentState.NeedsUser && p.Reason == PaymentReason.NameCheck),
            s => s.SetProperty(p => p.State, PaymentState.Failed).SetProperty(p => p.Reason, reason)
                .SetProperty(p => p.EncryptedMessage, encrypted).SetProperty(p => p.SuggestedDate, suggestedDate)
                .SetProperty(p => p.DuplicateKey, (string?)null).SetProperty(p => p.Approval, PaymentApproval.Wait));
    }

    /// <summary>
    /// ING's page says the order was cancelled (declined in its app): it fails. Not after its owner took the page over,
    /// who could have submitted it again.
    /// </summary>
    internal Task<bool> DeclinedAsync(Guid id, string message)
    {
        var encrypted = _secrets.Encrypt(message, MessagePurpose(id));
        return UpdateAsync(id, p => p.State >= PaymentState.Submitting && p.State < PaymentState.Unknown && p.Reason != PaymentReason.UserTookOver,
            s => s.SetProperty(p => p.State, PaymentState.Failed).SetProperty(p => p.Reason, PaymentReason.Rejected)
                .SetProperty(p => p.EncryptedMessage, encrypted)
                .SetProperty(p => p.DuplicateKey, (string?)null).SetProperty(p => p.Approval, PaymentApproval.Wait));
    }

    /// <summary>The bank confirmed the order.</summary>
    internal Task<bool> AcceptAsync(Guid id) =>
        UpdateAsync(id, p => p.State < PaymentState.Unknown, s => s.SetProperty(p => p.State, PaymentState.Accepted).SetProperty(p => p.MayBeSubmitted, true)
            .SetProperty(p => p.DuplicateKey, (string?)null)
            .SetProperty(p => p.Approval, PaymentApproval.Wait).SetProperty(p => p.Reason, (PaymentReason?)null));

    /// <summary>
    /// Ends an open payment without the bank's answer: unknown if it may have been submitted (or
    /// <paramref name="mayBeSubmitted"/>), otherwise failed. Payments that already ended stay as they are.
    /// </summary>
    internal Task<bool> EndAsync(Guid id, PaymentReason reason, bool mayBeSubmitted = false) =>
        UpdateAsync(id, p => p.State < PaymentState.Unknown, s => s
            .SetProperty(p => p.State, p => p.MayBeSubmitted || mayBeSubmitted ? PaymentState.Unknown : PaymentState.Failed)
            .SetProperty(p => p.MayBeSubmitted, p => p.MayBeSubmitted || mayBeSubmitted).SetProperty(p => p.DuplicateKey, (string?)null)
            .SetProperty(p => p.Reason, reason).SetProperty(p => p.Approval, PaymentApproval.Wait));

    /// <summary>After a start: nothing is resumed, and what ended before doesn't block the same payment any more.</summary>
    public async Task EndAfterRestartAsync(CancellationToken ct)
    {
        List<Guid> open;
        await using (var db = await _system.CreateDbContextAsync(ct))
        {
            await db.Payments.Where(p => p.State >= PaymentState.Unknown && p.DuplicateKey != null)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.DuplicateKey, (string?)null), ct);
            open = await db.Payments.Where(p => p.State < PaymentState.Unknown).Select(p => p.Id).ToListAsync(ct);
        }
        foreach (var id in open) await EndAsync(id, PaymentReason.Restarted);
    }

    // ---- what the owner does ----

    /// <summary>Cancels a payment that can't have been submitted; see <see cref="PaymentService.CancelAsync"/>.</summary>
    internal Task<bool> CancelAsync(string userId, Guid id) =>
        UpdateAsync(id, p => p.OwnerUserId == userId && !p.Deleted
                && ((!p.MayBeSubmitted && (p.State < PaymentState.Submitting || p.State == PaymentState.NeedsUser))
                    // ING's name check waits for its owner's answer: nothing was submitted yet
                    || (p.State == PaymentState.NeedsUser && p.Reason == PaymentReason.NameCheck
                        && (p.NameCheck == PaymentNameCheck.Near || p.NameCheck == PaymentNameCheck.NoMatch))),
            s => s.SetProperty(p => p.State, PaymentState.Cancelled).SetProperty(p => p.DuplicateKey, (string?)null).SetProperty(p => p.Reason, (PaymentReason?)null));

    // ---- cleaning up ----

    /// <summary>How long an ended payment is shown.</summary>
    internal static readonly TimeSpan ShownAfterEnd = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Hides payments 10 minutes after they ended, and deletes their details. The id, owner, hash and result stay, so the
    /// same request can't pay again and its result can still be read. Open payments are never touched.
    /// </summary>
    public async Task CleanUpAsync(CancellationToken ct)
    {
        var ended = Now - ShownAfterEnd;
        await using var db = await _system.CreateDbContextAsync(ct);
        var due = db.Payments.Where(p => !p.Deleted && p.State >= PaymentState.Unknown && p.UpdatedAt <= ended);
        var owners = await due.Select(p => p.OwnerUserId).Distinct().ToListAsync(ct);
        if (owners.Count == 0) return;
        await due.ExecuteUpdateAsync(s => s.SetProperty(p => p.Deleted, true).SetProperty(p => p.EncryptedDetails, (string?)null)
            .SetProperty(p => p.EncryptedMessage, (string?)null)
            .SetProperty(p => p.DuplicateKey, (string?)null).SetProperty(p => p.AccountId, 0L).SetProperty(p => p.BankLoginId, 0), ct);
        owners.ForEach(Publish);
    }
}
