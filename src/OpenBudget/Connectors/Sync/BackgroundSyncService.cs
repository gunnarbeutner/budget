using Microsoft.EntityFrameworkCore;
using OpenBudget.Models;
using OpenBudget.Services;

namespace OpenBudget.Connectors.Sync;

public sealed class BackgroundSyncOptions
{
    public const string EnabledVariable = "OPENBUDGET_BACKGROUND_SYNC";

    /// <summary>False switches background syncs off for the whole server.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the scheduler looks for due logins.</summary>
    public TimeSpan Tick { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The shortest time between two runs of a login, whatever its refresh interval says.</summary>
    public TimeSpan MinimumInterval { get; set; } = TimeSpan.FromHours(6);

    /// <summary>Each due time moves by up to this share of the interval, either way (never below <see cref="MinimumInterval"/>).</summary>
    public double Jitter { get; set; } = 0.15;

    /// <summary>Server-local hours without background runs: from <see cref="QuietFrom"/> to <see cref="QuietUntil"/>.</summary>
    public TimeOnly QuietFrom { get; set; } = new(0, 0);

    public TimeOnly QuietUntil { get; set; } = new(6, 0);

    /// <summary>
    /// Opening the app starts background runs of the user's logins unless one of them synced (or such a run started)
    /// within this time.
    /// </summary>
    public TimeSpan OnOpenInterval { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>
/// Starts background syncs: every <see cref="BackgroundSyncOptions.Tick"/> it picks the logins whose owners switched
/// background syncs on, that need nothing from the owner, whose bank allows it (FinTS banks: per bank code) and whose
/// interval (at least six hours, with jitter) has passed, outside the quiet hours. After a restart the first look waits
/// a random part of a tick, and each look starts at most as many runs as may run at once, so there is no catch-up burst.
/// </summary>
public sealed class BackgroundSyncService : BackgroundService
{
    private readonly SystemDbContextFactory _system;
    private readonly BankSyncCoordinator _coordinator;
    private readonly ConnectorRegistry _registry;
    private readonly BackgroundSyncOptions _options;
    private readonly BankSyncOptions _syncOptions;
    private readonly TimeProvider _clock;
    private readonly ILogger<BackgroundSyncService> _logger;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _openedAt = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _opening = new(StringComparer.Ordinal);

    public BackgroundSyncService(
        SystemDbContextFactory system, BankSyncCoordinator coordinator, ConnectorRegistry registry, BackgroundSyncOptions options,
        BankSyncOptions syncOptions, TimeProvider clock, ILogger<BackgroundSyncService> logger)
    {
        _system = system;
        _coordinator = coordinator;
        _registry = registry;
        _options = options;
        _syncOptions = syncOptions;
        _clock = clock;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled) return;
        try
        {
            await Task.Delay(_options.Tick * (0.5 + System.Security.Cryptography.RandomNumberGenerator.GetInt32(1000) / 2000.0), _clock, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await TickAsync(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "The background sync scheduler failed; trying again at the next tick.");
                }
                await Task.Delay(_options.Tick, _clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutting down
        }
    }

    /// <summary>One look: starts the due logins' runs; returns how many it started.</summary>
    public async Task<int> TickAsync(CancellationToken ct)
    {
        if (!_coordinator.IsEnabled) return 0;
        var now = _clock.GetUtcNow();
        if (InQuietHours(TimeOnly.FromDateTime(_clock.GetLocalNow().DateTime), _options)) return 0;

        await using var db = await _system.CreateDbContextAsync(ct);
        var candidates = await EligibleAsync(db, null, ct);

        var started = 0;
        var limit = Math.Max(1, _syncOptions.BackgroundConcurrency);
        foreach (var (login, registration) in candidates)
        {
            if (started >= limit) break;
            if (login.NextBackgroundAttemptAt is { } next && now.UtcDateTime < next) continue;
            // Bookings and statements each follow their own schedule: a login whose bookings are not due (or never
            // run automatically) still fetches its statements when they are.
            var transactions = IsDue(login, now.UtcDateTime, _options);
            var statements = DueStatements(login, registration, now.UtcDateTime);
            if (!transactions && statements.Count == 0) continue;
            if (_coordinator.IsBusy(login.Id)) continue;
            var request = new SyncRequest(login.Id, transactions, statements.Count > 0, statements, Background: true);
            if (_coordinator.LaunchBackground(login.OwnerUserId, request, registration.FinTsBlz) == StartResult.Started)
            {
                _logger.LogInformation("Background sync of bank login {LoginId} started.", login.Id);
                started++;
            }
        }
        return started;
    }

    /// <summary>
    /// The logins background runs may sync (of one owner, or of everyone): switched on, needing nothing from the owner,
    /// with stored credentials, at a bank that allows silent runs and that no admin revoked.
    /// </summary>
    private async Task<List<(BankLogin Login, ConnectorRegistration Registration)>> EligibleAsync(
        BudgetDbContext db, string? ownerUserId, CancellationToken ct)
    {
        var revokedBanks = await OpenBudget.Services.BankLoginService.RevokedBanksAsync(db, ct);
        var query = db.BankLogins.AsNoTracking().Include(l => l.Accounts)
            .Where(l => l.BackgroundEnabled && !l.CredentialsInvalid && l.NeedsManualSync == null && l.EncryptedCredentials != null);
        if (ownerUserId != null) query = query.Where(l => l.OwnerUserId == ownerUserId);
        var result = new List<(BankLogin, ConnectorRegistration)>();
        foreach (var login in await query.OrderBy(l => l.Id).ToListAsync(ct))
        {
            if (_registry.Find(login.ConnectorType) is not { } registration || registration.Silent == SilentCapability.None) continue;
            if (registration.FinTsBlz is { } blz && revokedBanks.Contains(blz)) continue;
            result.Add((login, registration));
        }
        return result;
    }

    /// <summary>
    /// The user opened the app: starts background runs of all their eligible logins (bookings, plus statements where
    /// due), unless background syncs are off, a sync of theirs is running or waiting, or one of their eligible logins
    /// synced or such a run started within <see cref="BackgroundSyncOptions.OnOpenInterval"/>. Logins in their error
    /// backoff are left out. Quiet hours do not apply: the user is there. Several tabs opening at once start it once
    /// (per-user gate). Returns how many runs it started.
    /// </summary>
    public async Task<int> StartOnOpenAsync(string userId, CancellationToken ct = default)
    {
        if (!_options.Enabled || !_coordinator.IsEnabled) return 0;
        if (!_opening.TryAdd(userId, 0)) return 0;
        try
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            if (_openedAt.TryGetValue(userId, out var opened) && now - opened < _options.OnOpenInterval) return 0;
            if (_coordinator.GetStatuses(userId).Any(s => s.Phase != SyncPhase.Finished)) return 0;

            await using var db = await _system.CreateDbContextAsync(ct);
            var candidates = await EligibleAsync(db, userId, ct);
            if (candidates.Count == 0) return 0;
            var latest = candidates.Select(c => Latest(c.Login.LastSyncAt, c.Login.LastBackgroundSyncAt)).Max();
            if (latest is { } last && now - last < _options.OnOpenInterval) return 0;

            _openedAt[userId] = now;
            var started = 0;
            foreach (var (login, registration) in candidates)
            {
                if (login.NextBackgroundAttemptAt is { } next && now < next) continue;
                if (_coordinator.IsBusy(login.Id)) continue;
                var statements = DueStatements(login, registration, now);
                var request = new SyncRequest(login.Id, true, statements.Count > 0, statements, Background: true);
                if (_coordinator.LaunchBackground(userId, request, registration.FinTsBlz) == StartResult.Started)
                {
                    _logger.LogInformation("Background sync of bank login {LoginId} started as its owner opened the app.", login.Id);
                    started++;
                }
            }
            return started;
        }
        finally
        {
            _opening.TryRemove(userId, out _);
        }
    }

    /// <summary>
    /// After a payment: starts a background run that only refreshes the account that paid. The usual rules apply, except
    /// for the quiet hours and the interval. If they don't allow it or the login is in use, it's left to the next
    /// regular sync. Returns whether it started.
    /// </summary>
    public async Task<bool> StartAfterPaymentAsync(string userId, int loginId, long accountId, CancellationToken ct = default)
    {
        if (!_options.Enabled || !_coordinator.IsEnabled) return false;
        await using var db = await _system.CreateDbContextAsync(ct);
        var (login, registration) = (await EligibleAsync(db, userId, ct)).Find(c => c.Login.Id == loginId);
        if (login == null || (login.NextBackgroundAttemptAt is { } next && _clock.GetUtcNow().UtcDateTime < next)) return false;
        if (login.Accounts.FirstOrDefault(a => a.LinkedAccountId == accountId && !a.Closed) is not { } link || _coordinator.IsBusy(loginId)) return false;
        var request = new SyncRequest(loginId, Transactions: true, Statements: false, RefreshAccounts: [link.Id]);
        if (_coordinator.LaunchBackground(userId, request, registration.FinTsBlz) != StartResult.Started) return false;
        _logger.LogInformation("Background sync of bank login {LoginId} started after a payment.", loginId);
        return true;
    }

    /// <summary>
    /// The accounts whose statements are due, or none when the connector fetches statements only in syncs the owner starts:
    /// the runner skips them in background runs, so counting them would start a run at every tick.
    /// </summary>
    private static List<int> DueStatements(BankLogin login, ConnectorRegistration registration, DateTime nowUtc) =>
        registration.Background.Statements ? login.Accounts.Where(a => RefreshPolicy.StatementsDue(a, nowUtc)).Select(a => a.Id).ToList() : [];

    private static DateTime? Latest(DateTime? a, DateTime? b) => a is { } x && b is { } y ? (x > y ? x : y) : a ?? b;

    public static bool InQuietHours(TimeOnly local, BackgroundSyncOptions options) =>
        options.QuietFrom != options.QuietUntil && local.IsBetween(options.QuietFrom, options.QuietUntil);

    /// <summary>
    /// Whether a background run of <paramref name="login"/> is due: not in its error backoff, its interval is automatic,
    /// and the interval (at least <see cref="BackgroundSyncOptions.MinimumInterval"/>, moved by the login's jitter) has
    /// passed since its last sync of any kind.
    /// </summary>
    public static bool IsDue(BankLogin login, DateTime nowUtc, BackgroundSyncOptions options)
    {
        if (login.NextBackgroundAttemptAt is { } next && nowUtc < next) return false;
        if (RefreshPolicy.Period(login.RefreshInterval) is not { } period) return false;
        var last = login.LastSyncAt is { } a && login.LastBackgroundSyncAt is { } b ? (a > b ? a : b) : login.LastSyncAt ?? login.LastBackgroundSyncAt;
        if (last == null) return true;
        var interval = period < options.MinimumInterval ? options.MinimumInterval : period;
        var wait = interval * (1 + options.Jitter * JitterFactor(login.Id, last.Value));
        if (wait < options.MinimumInterval) wait = options.MinimumInterval;
        return nowUtc - last.Value >= wait;
    }

    /// <summary>A fixed value in [-1, 1) per login and last sync, so the due time does not move between ticks.</summary>
    internal static double JitterFactor(int loginId, DateTime last)
    {
        var x = unchecked((ulong)last.Ticks * 0x9E3779B97F4A7C15UL ^ (ulong)loginId * 0xC2B2AE3D27D4EB4FUL);
        x ^= x >> 31;
        x *= 0xBF58476D1CE4E5B9UL;
        x ^= x >> 29;
        return (x % 2_000_000UL) / 1_000_000.0 - 1.0;
    }
}
