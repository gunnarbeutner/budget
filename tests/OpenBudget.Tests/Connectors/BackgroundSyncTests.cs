#pragma warning disable CA2000 // test objects live for the test
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OpenBudget.Connectors;
using OpenBudget.Connectors.FakeBank;
using OpenBudget.Connectors.Sync;
using OpenBudget.Models;
using OpenBudget.Services;
using Xunit;

namespace OpenBudget.Tests.Connectors;

/// <summary>Background runs through the runner and coordinator, and the scheduler's rules.</summary>
public sealed class BackgroundSyncTests
{
    private static SyncRequest Background(int id) => new(id, Transactions: true, Statements: false, Background: true);

    private static async Task<BankSyncStatus> RunBackgroundAsync(BankWorld w, int id)
    {
        Assert.Equal(StartResult.Started, w.Coordinator.LaunchBackground(BankWorld.Alice, Background(id), null));
        await w.Coordinator.WhenIdleAsync(id);
        return w.Coordinator.GetStatus(BankWorld.Alice, id)!;
    }

    private static async Task<BankLogin> StoredAsync(BankWorld w, int id)
    {
        await using var db = await w.T.System.CreateDbContextAsync();
        return await db.BankLogins.AsNoTracking().SingleAsync(l => l.Id == id);
    }

    private static async Task<List<BackgroundSyncRun>> RunsAsync(BankWorld w, int id)
    {
        await using var db = await w.T.System.CreateDbContextAsync();
        return await db.BackgroundSyncRuns.AsNoTracking().Where(r => r.BankLoginId == id).OrderBy(r => r.Id).ToListAsync();
    }

    [Theory]
    [InlineData("demo+code")]
    [InlineData("demo+approve")]
    [InlineData("demo+choice")]
    [InlineData("demo+refreshcode")]
    public async Task A_step_that_needs_the_owner_marks_the_login_and_leaves_its_schedule_alone(string username)
    {
        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice, username);
        if (username.EndsWith("refreshcode", StringComparison.Ordinal))
        {
            await w.SyncAsync(BankWorld.Alice, id, null, "123456");
            await w.LinkAllAsync(BankWorld.Alice, id);
        }
        var before = await StoredAsync(w, id);

        var status = await RunBackgroundAsync(w, id);

        Assert.True(status.Background);
        Assert.True(status.NeedsUser);
        Assert.Null(status.Challenge);
        var login = await StoredAsync(w, id);
        Assert.NotNull(login.NeedsManualSync);
        Assert.NotNull(login.NeedsManualSince);
        Assert.Equal(before.LastSyncAt, login.LastSyncAt);
        Assert.Equal(before.EncryptedSession, login.EncryptedSession);
        Assert.Equal(SyncRunResult.NeedsUser, (await RunsAsync(w, id)).Last().Result);
        // background syncs were on automatically: the stop switches them off, and the login still waits for its owner
        Assert.False(login.BackgroundEnabled);
        Assert.False(login.BackgroundByUser);
        Assert.True(await w.For(BankWorld.Alice).AnyNeedsManualSyncAsync());
    }

    [Fact]
    public async Task A_manual_sync_clears_the_flag_and_a_remembered_session_then_syncs_in_the_background()
    {
        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice, "demo+session");
        await w.For(BankWorld.Alice).SetBackgroundAsync(id, true);

        Assert.True((await RunBackgroundAsync(w, id)).NeedsUser);
        Assert.True(await w.For(BankWorld.Alice).AnyNeedsManualSyncAsync());

        Assert.True((await w.SyncAsync(BankWorld.Alice, id, null, FakeBankConnector.CodeAnswer)).Succeeded);
        var cleared = await StoredAsync(w, id);
        Assert.Null(cleared.NeedsManualSync);
        Assert.False(await w.For(BankWorld.Alice).AnyNeedsManualSyncAsync());

        w.Clock.Offset += TimeSpan.FromHours(7);
        var status = await RunBackgroundAsync(w, id);
        Assert.True(status.Succeeded, status.Error);
        var login = await StoredAsync(w, id);
        Assert.NotNull(login.LastBackgroundSyncAt);
        Assert.Equal(login.LastBackgroundSyncAt.Value, login.LastSyncAt!.Value, TimeSpan.FromSeconds(1));
        Assert.Equal(SyncRunResult.Done, (await RunsAsync(w, id)).Last().Result);
    }

    [Fact]
    public async Task Rejected_credentials_switch_background_syncs_off_without_retrying()
    {
        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice, "demo+loginfail");
        await w.For(BankWorld.Alice).SetBackgroundAsync(id, true);

        var status = await RunBackgroundAsync(w, id);

        Assert.False(status.Succeeded);
        var login = await StoredAsync(w, id);
        Assert.True(login.CredentialsInvalid);
        Assert.False(login.BackgroundEnabled);
        Assert.Equal(SyncRunResult.Failed, (await RunsAsync(w, id)).Single().Result);
    }

    [Fact]
    public async Task A_failed_run_backs_off_one_hour_then_doubling_up_to_a_day()
    {
        Assert.Equal(TimeSpan.FromHours(1), BankSyncRunner.BackgroundBackoff(1));
        Assert.Equal(TimeSpan.FromHours(2), BankSyncRunner.BackgroundBackoff(2));
        Assert.Equal(TimeSpan.FromHours(16), BankSyncRunner.BackgroundBackoff(5));
        Assert.Equal(TimeSpan.FromHours(24), BankSyncRunner.BackgroundBackoff(9));

        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice, "demo+syncerror");
        await w.SyncAsync(BankWorld.Alice, id);
        await w.LinkAllAsync(BankWorld.Alice, id);
        await RunBackgroundAsync(w, id);
        var login = await StoredAsync(w, id);
        Assert.Equal(1, login.BackgroundFailures);
        Assert.Equal(w.Clock.GetUtcNow().UtcDateTime.AddHours(1), login.NextBackgroundAttemptAt!.Value, TimeSpan.FromSeconds(5));
    }

    // ---- scheduler ----

    private static BankLogin Due(RefreshInterval interval, DateTime? last) => new() { Id = 7, RefreshInterval = interval, LastSyncAt = last };

    [Fact]
    public void Due_needs_at_least_six_hours_with_jitter_and_respects_the_backoff()
    {
        var options = new BackgroundSyncOptions();
        var now = new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(BackgroundSyncService.IsDue(Due(RefreshInterval.EveryTwoHours, null), now, options));
        Assert.False(BackgroundSyncService.IsDue(Due(RefreshInterval.EveryTwoHours, now.AddHours(-5.9)), now, options));
        Assert.True(BackgroundSyncService.IsDue(Due(RefreshInterval.EveryTwoHours, now.AddHours(-6.95)), now, options));
        Assert.False(BackgroundSyncService.IsDue(Due(RefreshInterval.Daily, now.AddHours(-20)), now, options));
        Assert.True(BackgroundSyncService.IsDue(Due(RefreshInterval.Daily, now.AddHours(-28)), now, options));
        Assert.False(BackgroundSyncService.IsDue(Due(RefreshInterval.ManualOnly, null), now, options));
        var backingOff = Due(RefreshInterval.EveryTwoHours, null);
        backingOff.NextBackgroundAttemptAt = now.AddMinutes(10);
        Assert.False(BackgroundSyncService.IsDue(backingOff, now, options));
    }

    [Fact]
    public void Jitter_stays_within_fifteen_percent_and_is_stable_per_login_and_sync()
    {
        var last = new DateTime(2026, 11, 9, 3, 0, 0, DateTimeKind.Utc);
        var factors = Enumerable.Range(1, 200).Select(i => BackgroundSyncService.JitterFactor(i, last)).ToList();
        Assert.All(factors, f => Assert.InRange(f, -1.0, 1.0));
        Assert.True(factors.Distinct().Count() > 150);
        Assert.Equal(BackgroundSyncService.JitterFactor(3, last), BackgroundSyncService.JitterFactor(3, last));
    }

    [Fact]
    public void Quiet_hours_are_midnight_to_six_by_default()
    {
        var options = new BackgroundSyncOptions();
        Assert.True(BackgroundSyncService.InQuietHours(new TimeOnly(0, 30), options));
        Assert.True(BackgroundSyncService.InQuietHours(new TimeOnly(5, 59), options));
        Assert.False(BackgroundSyncService.InQuietHours(new TimeOnly(6, 0), options));
        Assert.False(BackgroundSyncService.InQuietHours(new TimeOnly(23, 0), options));
        Assert.False(BackgroundSyncService.InQuietHours(new TimeOnly(3, 0), new BackgroundSyncOptions { QuietFrom = new(1, 0), QuietUntil = new(1, 0) }));
    }

    private static BackgroundSyncService Scheduler(BankWorld w, BackgroundSyncOptions? options = null) =>
        new(w.T.System, w.Coordinator, w.Registry, options ?? new BackgroundSyncOptions { QuietFrom = new(0, 0), QuietUntil = new(0, 0) },
            w.Options, w.Clock, NullLogger<BackgroundSyncService>.Instance);

    [Fact]
    public async Task A_tick_starts_only_switched_on_due_logins_and_at_most_as_many_as_may_run()
    {
        await using var w = await BankWorld.CreateAsync();
        w.Options.BackgroundConcurrency = 1;
        var off = await w.AddLoginAsync(BankWorld.Alice);
        var first = await w.AddLoginAsync(BankWorld.Alice);
        var second = await w.AddLoginAsync(BankWorld.Alice);
        var flagged = await w.AddLoginAsync(BankWorld.Alice);
        await w.For(BankWorld.Alice).SetBackgroundAsync(off, false); // the others are on by default
        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            await db.BankLogins.Where(l => l.Id == flagged).ExecuteUpdateAsync(s => s.SetProperty(l => l.NeedsManualSync, "TAN"));
        }

        Assert.Equal(1, await Scheduler(w).TickAsync(default));
        await w.Coordinator.WhenIdleAsync(first);
        Assert.Equal(1, await Scheduler(w).TickAsync(default));
        await w.Coordinator.WhenIdleAsync(second);
        Assert.Equal(0, await Scheduler(w).TickAsync(default));
        Assert.Null(w.Coordinator.GetStatus(BankWorld.Alice, off));
        Assert.Null(w.Coordinator.GetStatus(BankWorld.Alice, flagged));
        Assert.NotNull((await StoredAsync(w, first)).LastBackgroundSyncAt);
    }

    [Fact]
    public async Task Statements_run_on_their_own_schedule_when_bookings_are_not_due()
    {
        await using var w = await BankWorld.CreateAsync();
        // No "statements" flag: the bank has nothing new, so the daily retry must kick in.
        var id = await w.AddLoginAsync(BankWorld.Alice, "demo", RefreshInterval.Never);
        await w.SyncAsync(BankWorld.Alice, id, new SyncRequest(id, true, false));
        await w.LinkAllAsync(BankWorld.Alice, id);
        var giro = await w.RemoteAsync(BankWorld.Alice, id, FakeBankConnector.GiroId);
        await w.For(BankWorld.Alice).SetStatementsAsync(giro.Id, true, StatementsInterval.Monthly);
        var lastSync = (await StoredAsync(w, id)).LastSyncAt;

        Assert.Equal(1, await Scheduler(w).TickAsync(default)); // statements only: bookings never run automatically
        await w.Coordinator.WhenIdleAsync(id);
        Assert.Equal(lastSync, (await StoredAsync(w, id)).LastSyncAt);
        Assert.Equal(0, await Scheduler(w).TickAsync(default)); // nothing arrived, but not again within a day
        w.Clock.Offset += TimeSpan.FromHours(25);
        Assert.Equal(1, await Scheduler(w).TickAsync(default)); // daily retry
        await w.Coordinator.WhenIdleAsync(id);

        // A statement for the current month arrives: afterwards nothing is due until next month.
        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            var row = await db.BankLoginAccounts.SingleAsync(a => a.Id == giro.Id);
            row.LastStatementAt = w.Clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync();
        }
        w.Clock.Offset += TimeSpan.FromHours(30);
        Assert.Equal(0, await Scheduler(w).TickAsync(default));
        w.Clock.Offset += TimeSpan.FromDays(40);
        Assert.Equal(1, await Scheduler(w).TickAsync(default)); // a new month began
        await w.Coordinator.WhenIdleAsync(id);
    }

    [Fact]
    public async Task Statements_a_connector_fetches_only_in_the_owners_syncs_start_no_background_run()
    {
        var registration = FakeBankConnector.Registration with
        {
            ConnectorType = "fake-foreground-statements",
            Background = new BackgroundCapabilities(Statements: false),
        };
        await using var w = await BankWorld.CreateAsync(extras: new BankWorldExtras { Registrations = [registration] });
        var id = (await w.For(BankWorld.Alice).CreateLoginAsync(registration.ConnectorType, "Fake", "demo", "1234", RefreshInterval.Never)).Id;
        await w.SyncAsync(BankWorld.Alice, id, new SyncRequest(id, true, false));
        await w.LinkAllAsync(BankWorld.Alice, id);
        var giro = await w.RemoteAsync(BankWorld.Alice, id, FakeBankConnector.GiroId);
        await w.For(BankWorld.Alice).SetStatementsAsync(giro.Id, true, StatementsInterval.Monthly);

        Assert.Equal(0, await Scheduler(w).TickAsync(default));
    }

    [Fact]
    public async Task No_runs_in_quiet_hours()
    {
        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice);
        await w.For(BankWorld.Alice).SetBackgroundAsync(id, true);
        var always = new BackgroundSyncOptions { QuietFrom = new(0, 0), QuietUntil = new(23, 59, 59, 999) };
        Assert.Equal(0, await Scheduler(w, always).TickAsync(default));
    }

    [Fact]
    public async Task Fints_banks_run_in_the_background_unless_an_admin_revoked_the_bank()
    {
        var registration = FinTs.FinTsTestRegistration.Create();
        var blz = registration.FinTsBlz!;
        await using var w = await BankWorld.CreateAsync(extras: new BankWorldExtras { Registrations = [registration] });
        var view = await w.For(BankWorld.Alice).CreateLoginAsync(registration.ConnectorType, "Bank", "user", "pin");
        Assert.True(view.BackgroundEnabled);
        Assert.True((await w.For(BankWorld.Alice).GetLoginAsync(view.Id))!.FinTsBankAllowed);

        // only an admin may revoke a bank
        await Assert.ThrowsAsync<OpenBudget.Services.AccessDeniedException>(() => w.For(BankWorld.Alice).SetFinTsBankAsync(blz, false));
        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            db.FinTsBankSettings.Add(new FinTsBankSetting { Blz = blz, BackgroundEnabled = false });
            await db.SaveChangesAsync();
        }
        Assert.False((await w.For(BankWorld.Alice).GetLoginAsync(view.Id))!.FinTsBankAllowed);
        Assert.Equal(0, await Scheduler(w).TickAsync(default));

        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            await db.FinTsBankSettings.ExecuteDeleteAsync();
        }
        Assert.Equal(1, await Scheduler(w).TickAsync(default));
        await w.Coordinator.WhenIdleAsync(view.Id);
        // the gate stops before the first dialog: the login was never set up by a manual sync
        Assert.True(w.Coordinator.GetStatus(BankWorld.Alice, view.Id)!.NeedsUser);
    }

    [Fact]
    public void Fints_evidence_counts_runs_without_a_tan_request_and_the_last_request()
    {
        var at = new DateTime(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new FinTsEvidence(0, 0, null), FinTsEvidence.From([]));
        Assert.Equal(new FinTsEvidence(3, 3, null), FinTsEvidence.From([(at, "3076"), (at.AddHours(-1), "-"), (at.AddHours(-2), "3076, -")]));
        Assert.Equal(new FinTsEvidence(3, 1, at.AddHours(-1)),
            FinTsEvidence.From([(at, "3076"), (at.AddHours(-1), "0030 3955"), (at.AddHours(-2), "-, 3955")]));
        Assert.False(FinTsEvidence.AsksForTan(null));
        Assert.True(FinTsEvidence.AsksForTan("3076, 0030"));
    }

    [Fact]
    public async Task Fints_evidence_spans_all_users_and_is_for_admins_only()
    {
        var registration = FinTs.FinTsTestRegistration.Create();
        var blz = registration.FinTsBlz!;
        await using var w = await BankWorld.CreateAsync(extras: new BankWorldExtras { Registrations = [registration] });
        var alice = await w.For(BankWorld.Alice).CreateLoginAsync(registration.ConnectorType, "Bank", "user", "pin");
        var bob = await w.For(BankWorld.Bob).CreateLoginAsync(registration.ConnectorType, "Bank", "user", "pin");
        var now = DateTime.UtcNow;
        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            db.BackgroundSyncRuns.Add(new BackgroundSyncRun { BankLoginId = alice.Id, OwnerUserId = BankWorld.Alice, StartedAt = now, FinishedAt = now, FinTsCodes = "3076", Blz = blz });
            db.BackgroundSyncRuns.Add(new BackgroundSyncRun { BankLoginId = bob.Id, OwnerUserId = BankWorld.Bob, StartedAt = now.AddHours(-1), FinishedAt = now, FinTsCodes = "0030", Blz = blz });
            (await db.Users.SingleAsync(u => u.Id == BankWorld.Alice)).IsAdmin = true;
            await db.SaveChangesAsync();
        }
        var evidence = await w.For(BankWorld.Alice).GetFinTsEvidenceAsync(blz);
        Assert.Equal(2, evidence.Runs);
        Assert.Equal(1, evidence.WithoutTan);
        await Assert.ThrowsAsync<OpenBudget.Services.AccessDeniedException>(() => w.For(BankWorld.Bob).GetFinTsEvidenceAsync(blz));
    }

    [Fact]
    public async Task A_new_login_has_its_background_default_settled_without_the_data_fix()
    {
        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice);
        Assert.True((await StoredAsync(w, id)).BackgroundDefaulted);
    }

    [Fact]
    public async Task Existing_full_logins_get_background_syncs_once()
    {
        await using var w = await BankWorld.CreateAsync();
        var fresh = await w.AddLoginAsync(BankWorld.Alice);
        var invalid = await w.AddLoginAsync(BankWorld.Alice);
        var ran = await w.AddLoginAsync(BankWorld.Alice);
        var now = DateTime.UtcNow;
        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            await db.BankLogins.ExecuteUpdateAsync(s => s.SetProperty(l => l.BackgroundEnabled, false).SetProperty(l => l.BackgroundDefaulted, false));
            await db.BankLogins.Where(l => l.Id == invalid).ExecuteUpdateAsync(s => s.SetProperty(l => l.CredentialsInvalid, true));
            db.BackgroundSyncRuns.Add(new BackgroundSyncRun { BankLoginId = ran, OwnerUserId = BankWorld.Alice, Background = true, StartedAt = now, FinishedAt = now });
            await db.SaveChangesAsync();
            Assert.Equal(1, await OpenBudget.Services.BackgroundDefaults.ApplyAsync(db, w.Registry, w.Secrets));
        }
        Assert.True((await StoredAsync(w, fresh)).BackgroundEnabled);
        Assert.False((await StoredAsync(w, invalid)).BackgroundEnabled);
        Assert.False((await StoredAsync(w, ran)).BackgroundEnabled);

        // the owner's later choice stays
        await w.For(BankWorld.Alice).SetBackgroundAsync(fresh, false);
        await using (var db = await w.T.System.CreateDbContextAsync())
            Assert.Equal(0, await OpenBudget.Services.BackgroundDefaults.ApplyAsync(db, w.Registry, w.Secrets));
        Assert.False((await StoredAsync(w, fresh)).BackgroundEnabled);
    }

    // ---- interactive and background runs of one login ----

    /// <summary>A bank whose login waits until the test lets it go (keeps a background slot busy).</summary>
    private sealed class GatedConnector(TaskCompletionSource gate) : IBankConnector
    {
        public string ConnectorType => "gated";

        public async Task<ConnectorStep<ConnectorSession?>> LoginAsync(ConnectorCredentials credentials, ConnectorSession? storedSession, ChallengeAnswer? answer, CancellationToken ct)
        {
            await gate.Task.WaitAsync(ct);
            return ConnectorStep.Done<ConnectorSession?>(new ConnectorSession());
        }

        public Task<IReadOnlyList<RemoteAccount>> ListAccountsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RemoteAccount>>([]);

        public Task<ConnectorStep<AccountRefresh>> RefreshAsync(RemoteAccount account, DateOnly? since, ChallengeAnswer? answer, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ConnectorStep<IReadOnlyList<RemoteStatement>>> FetchStatementsAsync(
            IReadOnlyList<RemoteAccount> accounts, IReadOnlySet<string> knownIdentifiers, ChallengeAnswer? answer, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ConnectorSession?> LogoutAsync(CancellationToken ct) => Task.FromResult<ConnectorSession?>(null);
    }

    [Fact]
    public async Task Sync_now_replaces_a_background_run_that_only_waits_and_reports_one_that_runs()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = new ConnectorRegistration("gated", "Gated", "test", _ => new GatedConnector(gate)) { Silent = SilentCapability.Full };
        await using var w = await BankWorld.CreateAsync(extras: new BankWorldExtras { Registrations = [registration] });
        w.Options.BackgroundConcurrency = 1;
        var busy = (await w.For(BankWorld.Alice).CreateLoginAsync("gated", "Busy", "u", "p")).Id;
        var waiting = await w.AddLoginAsync(BankWorld.Alice, "demo+code");

        Assert.Equal(StartResult.Started, w.Coordinator.LaunchBackground(BankWorld.Alice, Background(busy), null));
        Assert.Equal(StartResult.Started, w.Coordinator.LaunchBackground(BankWorld.Alice, Background(waiting), null));
        await Task.Delay(100);

        // the running one stays and is reported as running
        Assert.Equal(StartResult.AlreadyRunning, await w.Coordinator.SyncNowAsync(BankWorld.Alice, busy));
        // the waiting one gives way: the owner's sync asks its code and finishes
        Assert.Equal(StartResult.Started, await w.Coordinator.SyncNowAsync(BankWorld.Alice, waiting));
        var status = await w.WaitAsync(BankWorld.Alice, waiting, [FakeBankConnector.CodeAnswer]);
        Assert.True(status.Succeeded, status.Error);
        Assert.False(status.Background);
        Assert.Null((await StoredAsync(w, waiting)).NeedsManualSync);

        gate.SetResult();
        await w.Coordinator.WhenIdleAsync(busy);
        Assert.True(w.Coordinator.GetStatus(BankWorld.Alice, busy)!.Succeeded);
    }

    [Fact]
    public async Task Background_runs_never_accept_an_answer()
    {
        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice, "demo+code");
        var status = await RunBackgroundAsync(w, id);
        Assert.False(w.Coordinator.SubmitAnswer(BankWorld.Alice, id, status.ChallengeId, FakeBankConnector.CodeAnswer));
    }

    [Fact]
    public async Task Opening_the_app_syncs_only_the_users_eligible_logins_in_the_background()
    {
        await using var w = await BankWorld.CreateAsync();
        var mine = await w.AddLoginAsync(BankWorld.Alice);
        var off = await w.AddLoginAsync(BankWorld.Alice);
        var bobs = await w.AddLoginAsync(BankWorld.Bob);
        await w.For(BankWorld.Alice).SetBackgroundAsync(off, false);
        // Quiet hours do not hold back a run the user's visit starts.
        var always = new BackgroundSyncOptions { QuietFrom = new(0, 0), QuietUntil = new(23, 59, 59, 999) };

        Assert.Equal(1, await Scheduler(w, always).StartOnOpenAsync(BankWorld.Alice));
        await w.Coordinator.WhenIdleAsync(mine);

        Assert.True(w.Coordinator.GetStatus(BankWorld.Alice, mine)!.Background);
        Assert.NotNull((await StoredAsync(w, mine)).LastBackgroundSyncAt);
        Assert.Null(w.Coordinator.GetStatus(BankWorld.Alice, off));
        Assert.Null(w.Coordinator.GetStatus(BankWorld.Bob, bobs));
    }

    [Fact]
    public async Task Opening_the_app_again_soon_after_a_sync_starts_nothing()
    {
        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice);
        await w.SyncAsync(BankWorld.Alice, id, new SyncRequest(id, true, false));
        var scheduler = Scheduler(w);

        Assert.Equal(0, await scheduler.StartOnOpenAsync(BankWorld.Alice)); // the interactive sync just ran
        w.Clock.Offset += TimeSpan.FromHours(2);
        Assert.Equal(1, await scheduler.StartOnOpenAsync(BankWorld.Alice));
        await w.Coordinator.WhenIdleAsync(id);
        Assert.Equal(0, await scheduler.StartOnOpenAsync(BankWorld.Alice)); // the background run just ran
    }

    [Fact]
    public async Task Opening_the_app_while_a_sync_runs_starts_nothing()
    {
        await using var w = await BankWorld.CreateAsync();
        var waiting = await w.AddLoginAsync(BankWorld.Alice, "demo+code");
        var other = await w.AddLoginAsync(BankWorld.Alice);
        await w.For(BankWorld.Alice).SetBackgroundAsync(waiting, false);
        Assert.Equal(StartResult.Started, await w.Coordinator.StartAsync(BankWorld.Alice, new SyncRequest(waiting, true, false)));

        Assert.Equal(0, await Scheduler(w).StartOnOpenAsync(BankWorld.Alice));
        Assert.Null(w.Coordinator.GetStatus(BankWorld.Alice, other));
        w.Coordinator.Cancel(BankWorld.Alice, waiting);
        await w.Coordinator.WhenIdleAsync(waiting);
    }

    [Fact]
    public async Task Several_tabs_opening_at_once_start_one_run()
    {
        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice, "demo+code"); // needs the owner, so the run records no sync
        var scheduler = Scheduler(w);

        var counts = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => scheduler.StartOnOpenAsync(BankWorld.Alice))));
        Assert.Equal(1, counts.Sum());
        await w.Coordinator.WhenIdleAsync(id);
        // Neither the run's flag nor a missing sync time lets the next visit within the interval start another.
        Assert.Equal(0, await scheduler.StartOnOpenAsync(BankWorld.Alice));
    }
}
