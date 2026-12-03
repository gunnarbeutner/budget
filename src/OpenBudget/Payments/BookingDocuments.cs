using System.Globalization;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using OpenBudget.Connectors.CloudFiles;
using OpenBudget.Models;
using OpenBudget.Services;

namespace OpenBudget.Payments;

/// <summary>A booking a document can be moved or also linked to.</summary>
public sealed record DocumentTarget(long Id, DateTime Date, string? Name, long Cents, string? Currency, string? AccountName);

/// <summary>
/// Links documents in Seafile to bookings by hand (<see cref="TransactionDocument"/>), removes and moves the links. A
/// booking has each document (by its SHA-256 or its library and path) once and may have several; one document may belong
/// to several bookings. Whoever may edit a booking's category may change its documents (<see cref="TransactionEditRules"/>);
/// the file must be in one of the acting user's own libraries (<see cref="CloudFileService"/>). Every entry point takes the
/// acting user's id, so jobs use it the same way as the booking details. Without Seafile on the server it is off.
/// </summary>
public sealed class BookingDocuments
{
    private const int Chunk = 500;
    public const int TargetLimit = 20;

    private readonly SystemDbContextFactory _system;
    private readonly InvoiceLinks _links;
    private readonly CloudFileService _files;
    private readonly ChangeNotificationService _notifier;
    private readonly TimeProvider _clock;

    public BookingDocuments(SystemDbContextFactory system, InvoiceLinks links, CloudFileService files, ChangeNotificationService notifier, TimeProvider clock)
    {
        _system = system;
        _links = links;
        _files = files;
        _notifier = notifier;
        _clock = clock;
    }

    /// <summary>Whether documents can be shown and linked: Seafile's address and token are configured.</summary>
    public bool IsEnabled => _links.IsEnabled && _files.IsEnabled;

    /// <summary>Whether the user can pick documents: <see cref="IsEnabled"/> and the user has a Seafile account here.</summary>
    public async Task<bool> CanPickAsync(string userId, CancellationToken ct = default) =>
        IsEnabled && await _files.AccountForAsync(userId, ct) != null;

    /// <summary>
    /// Links the file at <paramref name="path"/> in the user's library to each of the bookings the user may edit, unless a
    /// booking has it already. Returns how many bookings got it; throws <see cref="AccessDeniedException"/> when the user
    /// may edit none of them, and <see cref="CloudException"/> when the file cannot be read.
    /// </summary>
    public async Task<int> LinkAsync(string userId, IReadOnlyCollection<long> transactionIds, string libraryId, string path, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transactionIds);
        if (!IsEnabled) throw new InvalidOperationException("Seafile is not configured.");
        var file = new InvoiceFile(libraryId, CloudFileService.NormalizePath(path));
        await using var db = await _system.CreateDbContextAsync(ct);
        var bookings = await EditableAsync(db, userId, transactionIds, ct);
        if (bookings.Count == 0) throw new AccessDeniedException("Not allowed to change these bookings.");
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(await _files.ReadFileAsync(userId, file.LibraryId, file.Path, ct)));

        var ids = bookings.Select(b => b.Id).ToList();
        var has = new HashSet<long>();
        foreach (var chunk in ids.Chunk(Chunk))
            foreach (var d in await db.TransactionDocuments.AsNoTracking().Where(d => chunk.Contains(d.TransactionId))
                         .Select(d => new { d.TransactionId, d.Fingerprint, d.EncryptedFile }).ToListAsync(ct))
                if (d.Fingerprint == fingerprint || _links.Decrypt(d.Fingerprint, d.EncryptedFile) == file) has.Add(d.TransactionId);
        var added = bookings.Where(b => !has.Contains(b.Id)).ToList();
        foreach (var b in added)
            db.TransactionDocuments.Add(new TransactionDocument
            {
                TransactionId = b.Id,
                AccountId = b.AccountId,
                OwnerUserId = b.AccountOwner,
                Fingerprint = fingerprint,
                EncryptedFile = _links.Encrypt(fingerprint, file),
                CreatedAt = _clock.GetUtcNow().UtcDateTime,
            });
        if (added.Count == 0) return 0;
        await db.SaveChangesAsync(ct);
        Publish(added.Select(b => b.AccountOwner));
        return added.Count;
    }

    /// <summary>Removes the document from its booking. False when it is gone; <see cref="AccessDeniedException"/> when the user may not edit the booking.</summary>
    public async Task<bool> UnlinkAsync(string userId, long documentId, CancellationToken ct = default)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        var doc = await db.TransactionDocuments.FirstOrDefaultAsync(d => d.Id == documentId, ct);
        if (doc == null) return false;
        await RequireEditableAsync(db, userId, doc.TransactionId, ct);
        db.TransactionDocuments.Remove(doc);
        await db.SaveChangesAsync(ct);
        Publish([doc.OwnerUserId]);
        return true;
    }

    /// <summary>
    /// Moves the document to another booking (the invoice it came from follows), or only removes it from its booking
    /// when the other one has it already. The user must be allowed to edit both. False when it is gone.
    /// </summary>
    public Task<bool> MoveAsync(string userId, long documentId, long toTransactionId, CancellationToken ct = default) =>
        CopyAsync(userId, documentId, toTransactionId, move: true, ct);

    /// <summary>Links the document to another booking too, unless that one has it already. False when it is gone.</summary>
    public Task<bool> LinkAlsoAsync(string userId, long documentId, long toTransactionId, CancellationToken ct = default) =>
        CopyAsync(userId, documentId, toTransactionId, move: false, ct);

    private async Task<bool> CopyAsync(string userId, long documentId, long toTransactionId, bool move, CancellationToken ct)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var doc = await db.TransactionDocuments.FirstOrDefaultAsync(d => d.Id == documentId, ct);
        if (doc == null) return false;
        var from = doc.TransactionId;
        if (from == toTransactionId) return true;
        if (move) await RequireEditableAsync(db, userId, from, ct);
        var target = await RequireEditableAsync(db, userId, toTransactionId, ct);
        var owners = new List<string> { doc.OwnerUserId, target.AccountOwner };
        var there = await db.TransactionDocuments.AnyAsync(d => d.TransactionId == toTransactionId && d.Fingerprint == doc.Fingerprint, ct);
        if (move)
        {
            if (there) db.TransactionDocuments.Remove(doc);
            else (doc.TransactionId, doc.AccountId, doc.OwnerUserId) = (toTransactionId, target.AccountId, target.AccountOwner);
            // the invoice it came from paid the other booking: its link is not looked for again
            await db.OpenInvoices.Where(i => i.Fingerprint == doc.Fingerprint && i.TransactionId == from)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.TransactionId, toTransactionId), ct);
        }
        else if (!there)
            db.TransactionDocuments.Add(new TransactionDocument
            {
                TransactionId = toTransactionId,
                AccountId = target.AccountId,
                OwnerUserId = target.AccountOwner,
                Fingerprint = doc.Fingerprint,
                EncryptedFile = doc.EncryptedFile,
                CreatedAt = _clock.GetUtcNow().UtcDateTime,
            });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        Publish(owners);
        return true;
    }

    /// <summary>
    /// Bookings the user may edit to move or link a document of <paramref name="fromTransactionId"/> to, newest first:
    /// those whose payee, purpose or note contains every word of <paramref name="query"/> or whose amount it is, or without
    /// a query those of the same payee.
    /// </summary>
    public async Task<IReadOnlyList<DocumentTarget>> FindTargetsAsync(string userId, long fromTransactionId, string? query, CancellationToken ct = default)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        var scope = await AccessScopeProvider.ComputeAsync(db, userId, ct);
        if (!scope.IsAuthenticated) return [];
        var shared = scope.EditableSharedAccountIds;
        var q = db.Transactions.AsNoTracking()
            .Where(t => t.Id != fromTransactionId && t.AccountId != null && t.Splitted != SplitState.Parent
                && (t.OwnerUserId == scope.UserId || shared.Contains(t.AccountId!.Value)));
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
        {
            var name = await db.Transactions.AsNoTracking().Where(t => t.Id == fromTransactionId).Select(t => t.Name).FirstOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(name)) return [];
            q = q.Where(t => t.Name == name);
        }
        else if (words.Length == 1 && decimal.TryParse(words[0].Replace(".", "", StringComparison.Ordinal), NumberStyles.Number, CultureInfo.GetCultureInfo("de-DE"), out var amount)
                 && words[0].Any(char.IsAsciiDigit) && !words[0].Any(char.IsLetter))
        {
            var cents = (long)Math.Round(Math.Abs(amount) * 100);
            q = q.Where(t => t.Amount == cents || t.Amount == -cents);
        }
        else
            foreach (var word in words)
            {
                var like = "%" + word.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
                q = q.Where(t => EF.Functions.Like(t.Name ?? "", like, "\\") || EF.Functions.Like(t.Purpose ?? "", like, "\\") || EF.Functions.Like(t.Note ?? "", like, "\\"));
            }
        var rows = await q.OrderByDescending(t => t.Timestamp).ThenByDescending(t => t.Id).Take(TargetLimit * 2)
            .Select(t => new { t.Id, t.Timestamp, t.Name, t.Amount, t.Currency, t.OwnerUserId, t.AccountId, AccountName = t.Account!.Name, t.Account.Provider })
            .ToListAsync(ct);
        return rows.Where(t => TransactionEditRules.Check(scope, t.OwnerUserId, t.AccountId, t.Provider) == EditBlock.None)
            .Take(TargetLimit)
            .Select(t => new DocumentTarget(t.Id, DateTimeOffset.FromUnixTimeSeconds(t.Timestamp).UtcDateTime, t.Name, t.Amount, t.Currency, t.AccountName))
            .ToList();
    }

    private sealed record Booking(long Id, long AccountId, string AccountOwner);

    /// <summary>The bookings among <paramref name="ids"/> that the user may edit (<see cref="TransactionEditRules"/>).</summary>
    private static async Task<List<Booking>> EditableAsync(BudgetDbContext db, string userId, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var scope = await AccessScopeProvider.ComputeAsync(db, userId, ct);
        var bookings = new List<Booking>();
        foreach (var chunk in ids.Distinct().Chunk(Chunk))
            foreach (var t in await db.Transactions.AsNoTracking().Where(t => chunk.Contains(t.Id) && t.AccountId != null)
                         .Select(t => new { t.Id, t.OwnerUserId, AccountId = t.AccountId!.Value, AccountOwner = t.Account!.OwnerUserId, t.Account.Provider })
                         .ToListAsync(ct))
                if (TransactionEditRules.Check(scope, t.OwnerUserId, t.AccountId, t.Provider) == EditBlock.None)
                    bookings.Add(new Booking(t.Id, t.AccountId, t.AccountOwner ?? t.OwnerUserId));
        return bookings;
    }

    private static async Task<Booking> RequireEditableAsync(BudgetDbContext db, string userId, long transactionId, CancellationToken ct) =>
        (await EditableAsync(db, userId, [transactionId], ct)).FirstOrDefault()
        ?? throw new AccessDeniedException("Not allowed to change this booking.");

    private void Publish(IEnumerable<string> owners)
    {
        foreach (var owner in owners.Distinct(StringComparer.Ordinal))
            _notifier.Publish(new DataChange(DataArea.ImportedData, OwnerUserId: owner));
    }
}
