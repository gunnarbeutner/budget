using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenBudget.Connectors.Sync;
using OpenBudget.Models;
using OpenBudget.Services;

namespace OpenBudget.Connectors.Receipts;

public sealed class MailReceiptOptions
{
    /// <summary>
    /// Where invoice PDFs the parser cannot read are kept (named by their content hash), so a new layout can be
    /// looked at; null keeps none.
    /// </summary>
    public string? UnreadableDirectory { get; set; }

    /// <summary>The shortest time between two automatic reads of a user's mailbox.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Later reads start this long before the previous one (mails can arrive late).</summary>
    public TimeSpan Overlap { get; set; } = TimeSpan.FromDays(3);

    /// <summary>Most messages looked at in one read.</summary>
    public int MaxMessages { get; set; } = 10_000;

    /// <summary>Largest invoice PDF downloaded.</summary>
    public long MaxAttachmentBytes { get; set; } = 10L * 1024 * 1024;
}

/// <summary>What one mailbox read found: invoice mails, newly stored receipts, PDFs that could not be read, and an error.</summary>
public sealed record MailCheckResult(int Mails, int NewReceipts, int Unreadable, string? Error);

/// <summary>
/// Reads supermarket invoices from the users' Inboxes on the mail server (JMAP, one service account the Inboxes are
/// shared with; <see cref="JmapOptions.Accounts"/> maps users to mailboxes, users do nothing themselves): mails received
/// since the last read whose subject is a REWE invoice's and that have attachments; only the invoice PDF is downloaded. New invoices are stored and matched with
/// the bookings (see <see cref="ReceiptStore"/>). Runs in the background like bank syncs (server switch and quiet hours
/// of <see cref="BackgroundSyncOptions"/>, at most every <see cref="MailReceiptOptions.Interval"/> per user) and on demand.
/// Mail contents and invoice lines are never logged.
/// </summary>
public sealed class MailReceiptSync : BackgroundService
{
    private readonly SystemDbContextFactory _system;
    private readonly IMailbox _mailbox;
    private readonly JmapOptions _jmap;
    private readonly ReceiptStore _store;
    private readonly BackgroundSyncOptions _background;
    private readonly MailReceiptOptions _options;
    private readonly TimeProvider _clock;
    private readonly ChangeNotificationService _notifier;
    private readonly ILogger<MailReceiptSync> _logger;
    private readonly Dictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public MailReceiptSync(
        SystemDbContextFactory system, IMailbox mailbox, JmapOptions jmap, ReceiptStore store, BackgroundSyncOptions background, MailReceiptOptions options,
        TimeProvider clock, ChangeNotificationService notifier, ILogger<MailReceiptSync> logger)
    {
        _system = system;
        _mailbox = mailbox;
        _jmap = jmap;
        _store = store;
        _background = background;
        _options = options;
        _clock = clock;
        _notifier = notifier;
        _logger = logger;
    }

    public bool IsEnabled => _mailbox.IsConfigured;

    /// <summary>The mailbox (JMAP account name) configured for the user, or null.</summary>
    public async Task<string?> AccountForAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        var name = await db.Users.Where(u => u.Id == userId).Select(u => u.UserName).FirstOrDefaultAsync(ct);
        return name != null && _jmap.Accounts.TryGetValue(name, out var account) ? account : null;
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_background.Enabled || !IsEnabled) return;
        try
        {
            await Task.Delay(_background.Tick * (0.5 + System.Security.Cryptography.RandomNumberGenerator.GetInt32(1000) / 2000.0), _clock, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await TickAsync(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Reading receipts from mailboxes failed; trying again at the next tick.");
                }
                await Task.Delay(_background.Tick, _clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutting down
        }
    }

    /// <summary>One look: reads the mailboxes that are due (outside the quiet hours); returns how many it read.</summary>
    public async Task<int> TickAsync(CancellationToken ct)
    {
        if (!IsEnabled || BackgroundSyncService.InQuietHours(TimeOnly.FromDateTime(_clock.GetLocalNow().DateTime), _background)) return 0;
        List<string> users;
        Dictionary<string, DateTime?> attempts;
        await using (var db = await _system.CreateDbContextAsync(ct))
        {
            var names = _jmap.Accounts.Keys.Select(n => n.ToUpperInvariant()).ToList();
            users = await db.Users.AsNoTracking().Where(u => u.NormalizedUserName != null && names.Contains(u.NormalizedUserName))
                .Select(u => u.Id).ToListAsync(ct);
            attempts = await db.ReceiptSettings.AsNoTracking().Where(s => users.Contains(s.OwnerUserId))
                .ToDictionaryAsync(s => s.OwnerUserId, s => s.MailAttemptAt, StringComparer.Ordinal, ct);
        }
        var read = 0;
        foreach (var user in users)
        {
            if (attempts.GetValueOrDefault(user) is { } last && Now - last < _options.Interval) continue;
            await CheckNowAsync(user, ct);
            read++;
        }
        return read;
    }

    /// <summary>Whether the user's mailbox is being read right now (by the schedule or "Check mail now").</summary>
    public bool IsReading(string userId)
    {
        lock (_lock) return _gates.TryGetValue(userId, out var gate) && gate.CurrentCount == 0;
    }

    private void KeepUnreadable(byte[] pdf)
    {
        if (_options.UnreadableDirectory is not { } dir) return;
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pdf))[..16] + ".pdf");
            if (!File.Exists(path)) File.WriteAllBytes(path, pdf);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Keeping an unreadable invoice PDF failed.");
        }
    }

    /// <summary>Reads the user's mailbox now (one read per user at a time).</summary>
    public async Task<MailCheckResult> CheckNowAsync(string userId, CancellationToken ct = default)
    {
        if (!IsEnabled) return new MailCheckResult(0, 0, 0, "No mail server is configured on this server.");
        SemaphoreSlim gate;
        lock (_lock)
        {
            if (!_gates.TryGetValue(userId, out gate!)) _gates[userId] = gate = new SemaphoreSlim(1, 1);
        }
        await gate.WaitAsync(ct);
        try
        {
            _notifier.Publish(new DataChange(DataArea.CloudFiles, UserId: userId));
            return await ReadAsync(userId, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<MailCheckResult> ReadAsync(string userId, CancellationToken ct)
    {
        var started = Now;
        DateTime? since;
        if (await AccountForAsync(userId, ct) is not { } accountName) return new MailCheckResult(0, 0, 0, "No mailbox is set up for you on this server.");
        await using (var db = await _system.CreateDbContextAsync(ct))
        {
            var settings = await db.ReceiptSettings.AsNoTracking().FirstOrDefaultAsync(s => s.OwnerUserId == userId, ct);
            // The first read takes the whole mailbox; later ones start shortly before the previous complete read.
            since = settings?.MailCheckedAt is { } checkedAt ? checkedAt - _options.Overlap : null;
        }

        int mails = 0, added = 0, unreadable = 0;
        var capped = false;
        string? error = null;
        try
        {
            var accountId = await _mailbox.FindAccountAsync(accountName, ct)
                ?? throw new MailSourceException($"The mailbox {accountName} is not shared with OpenBudget's mail account.");
            var (found, hitCap) = await ListInvoiceMailsAsync(accountId, since, ct);
            capped = hitCap;
            foreach (var message in found)
            {
                mails++;
                await using var db = await _system.CreateDbContextAsync(ct);
                if (await db.ReceiptInvoices.AnyAsync(r => r.OwnerUserId == userId && r.MessageId == message, ct)) continue;
                foreach (var pdf in await InvoicePdfsAsync(accountId, message, ct))
                {
                    ParsedReceipt parsed;
                    try
                    {
                        parsed = pdf.Ebon ? ReweEbon.Parse(pdf.Content) : ReweInvoice.Parse(pdf.Content);
                    }
                    catch (InvalidDataException ex)
                    {
                        unreadable++;
                        _logger.LogWarning(ex, "An invoice PDF in the mailbox of user {UserId} could not be read.", userId);
                        KeepUnreadable(pdf.Content);
                        continue;
                    }
                    if (await ReceiptStore.AddAsync(db, userId, pdf.Ebon ? ReceiptShops.ReweEbon : ReceiptShops.Rewe, parsed, message, Now, ct, parsed.Store)) added++;
                }
            }
            await using (var db = await _system.CreateDbContextAsync(ct))
                await _store.MatchAsync(db, userId, ct);
        }
        catch (MailSourceException ex)
        {
            error = ex.Message;
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or InvalidOperationException or FormatException)
        {
            _logger.LogWarning(ex, "Reading the mailbox of user {UserId} failed.", userId);
            error = "The mail server answered unexpectedly; see the server log.";
        }

        await using (var db = await _system.CreateDbContextAsync(ct))
        {
            var settings = await db.ReceiptSettings.FirstOrDefaultAsync(s => s.OwnerUserId == userId, ct);
            if (settings == null)
            {
                settings = new ReceiptSettings { OwnerUserId = userId };
                db.ReceiptSettings.Add(settings);
            }
            settings.MailAttemptAt = Now;
            settings.MailLastError = error is { Length: > 1000 } ? error[..1000] : error;
            // A read with unreadable invoices, or one that hit the message cap (older mails not seen yet), is not
            // complete: the next one looks at the same window again.
            if (error == null && unreadable == 0 && !capped) settings.MailCheckedAt = started;
            if (error == null) settings.MailUnreadable = unreadable;
            await db.SaveChangesAsync(ct);
        }
        _logger.LogInformation("Read the mailbox of user {UserId}: {Mails} invoice mails, {New} new receipts, {Unreadable} unreadable.", userId, mails, added, unreadable);
        _notifier.Publish(new DataChange(DataArea.CloudFiles, UserId: userId));
        if (added > 0) _notifier.Publish(new DataChange(DataArea.ImportedData, OwnerUserId: userId));
        return new MailCheckResult(mails, added, unreadable, error);
    }

    /// <summary>The shops whose receipts come by mail.</summary>
    private static readonly IReadOnlyList<ReceiptSourceProfile> MailProfiles =
        ReceiptSourceProfiles.Default.All.Where(p => p.MailSubjectPrefix != null && p.IsMailSubject != null).ToList();

    /// <summary>The ids of Inbox mails received since <paramref name="since"/> (all when null) that look like a shop's receipt mails (subject and attachments).</summary>
    private async Task<(List<string> Ids, bool Capped)> ListInvoiceMailsAsync(string accountId, DateTime? since, CancellationToken ct)
    {
        var prefixes = MailProfiles.Select(p => p.MailSubjectPrefix!).Distinct(StringComparer.Ordinal).ToList();
        var mails = await _mailbox.QueryAsync(accountId, since, prefixes, _options.MaxMessages, ct);
        var ids = mails
            .Where(m => m.Subject is { } subject && MailProfiles.Any(p => subject.StartsWith(p.MailSubjectPrefix!, StringComparison.OrdinalIgnoreCase) && p.IsMailSubject!(subject)))
            .Select(m => m.Id)
            .ToList();
        return (ids, mails.Count >= _options.MaxMessages);
    }

    /// <summary>
    /// The receipt PDFs attached to a mail (invoices "Rechnung_PN….pdf" and eBons "REWE-eBon.pdf"; nothing else is
    /// downloaded), each with whether it is an eBon.
    /// </summary>
    private async Task<List<(byte[] Content, bool Ebon)>> InvoicePdfsAsync(string accountId, string messageId, CancellationToken ct)
    {
        var pdfs = new List<(byte[], bool)>();
        foreach (var a in await _mailbox.AttachmentsAsync(accountId, messageId, ct))
        {
            var name = a.Name;
            if (!(ReweInvoice.IsInvoiceAttachment(name) || ReweEbon.IsEbonAttachment(name))) continue;
            if (a.Size > _options.MaxAttachmentBytes) continue;
            var bytes = await _mailbox.DownloadAsync(accountId, a, _options.MaxAttachmentBytes, ct);
            pdfs.Add((bytes, ReweEbon.IsEbonAttachment(name)));
        }
        return pdfs;
    }

    public override void Dispose()
    {
        lock (_lock)
        {
            foreach (var g in _gates.Values) g.Dispose();
            _gates.Clear();
        }
        base.Dispose();
    }
}
