using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenBudget.Connectors;
using OpenBudget.Connectors.Sync;
using OpenBudget.Models;
using OpenBudget.Payments;
using Xunit;

namespace OpenBudget.Tests.Payments;

#pragma warning disable CA1001 // disposed in DisposeAsync

/// <summary>The paying account's background refresh after a payment, with a made-up connector in place of ING's FinTS.</summary>
public sealed class PaymentRefreshTests : IAsyncLifetime
{
    private readonly FakeFinTs _fints = new();
    private readonly PaymentRig _rig;

    public PaymentRefreshTests()
    {
        _rig = new PaymentRig(configure: s => s.AddSingleton(new ConnectorRegistration("ing", "ING", "", ctx =>
        {
            _fints.OpenBrowsers = _rig!.Bank.OpenBrowsers;
            _fints.Silent.Enqueue(ctx.Silent);
            return _fints;
        })
        { Silent = SilentCapability.Full }), settings: ("OPENBUDGET_BACKGROUND_SYNC", "true"));
    }

    public async Task InitializeAsync()
    {
        await _rig.SeedAsync();
        await SetLoginAsync(l => l.BackgroundEnabled = true);
        _rig.Options.OpenLimit = TimeSpan.FromMilliseconds(150);
    }

    public Task DisposeAsync()
    {
        _rig.Dispose();
        return Task.CompletedTask;
    }

    private async Task SetLoginAsync(Action<BankLogin> change)
    {
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        change(await db.BankLogins.SingleAsync());
        await db.SaveChangesAsync();
    }

    private sealed class FakeFinTs : IBankConnector
    {
        public string ConnectorType => "ing";
        public ConcurrentQueue<bool> Silent { get; } = new();
        public ConcurrentQueue<string> Refreshed { get; } = new();
        public int OpenBrowsers { get; set; }
        public Func<ConnectorStep<AccountRefresh>> Result { get; set; } = () => ConnectorStep.Done(new AccountRefresh(null, [], [], []));

        public Task<ConnectorStep<ConnectorSession?>> LoginAsync(ConnectorCredentials credentials, ConnectorSession? storedSession, ChallengeAnswer? answer, CancellationToken ct) =>
            Task.FromResult(ConnectorStep.Done<ConnectorSession?>(new ConnectorSession()));

        public Task<IReadOnlyList<RemoteAccount>> ListAccountsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RemoteAccount>>(
            [new RemoteAccount(FakeTransferBank.PayingIban, "Girokonto", RemoteAccountType.Giro, FakeTransferBank.PayingIban, "EUR")]);

        public Task<ConnectorStep<AccountRefresh>> RefreshAsync(RemoteAccount account, DateOnly? since, ChallengeAnswer? answer, CancellationToken ct)
        {
            Refreshed.Enqueue(account.RemoteId);
            return Task.FromResult(Result());
        }

        public Task<ConnectorStep<IReadOnlyList<RemoteStatement>>> FetchStatementsAsync(
            IReadOnlyList<RemoteAccount> accounts, IReadOnlySet<string> knownIdentifiers, ChallengeAnswer? answer, CancellationToken ct) => throw new InvalidOperationException();

        public Task<ConnectorSession?> LogoutAsync(CancellationToken ct) => Task.FromResult<ConnectorSession?>(new ConnectorSession());
    }

    /// <summary>Waits for the refresh that should come, or long enough to see that none does.</summary>
    private async Task RefreshesAsync(int expected)
    {
        for (var i = 0; i < 60 && (expected == 0 || _fints.Refreshed.Count < expected); i++) await Task.Delay(5);
        await _rig.Syncs.WhenIdleAsync(_rig.LoginId);
        await Task.Delay(50);
        Assert.Equal(expected, _fints.Refreshed.Count);
    }

    private async Task<Payment> UnknownAsync(string purpose)
    {
        _rig.Bank.AfterNext = FakePage.Other;
        var p = await _rig.PayAsync(purpose);
        Assert.Equal(PaymentState.Unknown, p.State);
        return p;
    }

    [Fact]
    public async Task An_accepted_payment_refreshes_its_account_once_silently_after_the_browser_closed()
    {
        var reserved = false;
        _rig.Bank.Before = (_, _) =>
        {
            reserved |= _rig.Syncs.IsBusy(_rig.LoginId);
            return Task.CompletedTask;
        };
        var p = await _rig.PayAsync();
        Assert.True(reserved);
        await RefreshesAsync(1);
        Assert.Equal(FakeTransferBank.PayingIban, Assert.Single(_fints.Refreshed));
        Assert.True(Assert.Single(_fints.Silent));
        Assert.Equal(0, _fints.OpenBrowsers);
        Assert.Single(_rig.Bank.Browsers); // the payment's: no other sign-in on the website
        Assert.True(_rig.Syncs.GetStatus(_rig.Alice, _rig.LoginId)!.Background);

        // An empty list is a successful reading, but says nothing about the payment.
        Assert.Equal(PaymentState.Accepted, (await _rig.Store.GetAsync(_rig.Alice, p.Id))!.State);
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        Assert.NotNull((await db.Accounts.SingleAsync(a => a.Id == p.AccountId)).ScheduledTransfersReadAt);
        Assert.Null((await db.BankLogins.SingleAsync()).LastBackgroundSyncAt); // the regular sync isn't put off
    }

    [Fact]
    public async Task Marking_as_sent_refreshes_once_and_nothing_else_does()
    {
        var unknown = await UnknownAsync("a");
        var notSent = await UnknownAsync("b");
        await RefreshesAsync(0);
        Assert.True(await _rig.Service.ResolveAsync(_rig.Alice, notSent.Id, sent: false));
        Assert.False(await _rig.Service.ResolveAsync(_rig.Bob, unknown.Id, sent: true));
        _rig.Bank.Links = _ => 0;
        Assert.Equal(PaymentState.Failed, (await _rig.PayAsync("c")).State);
        using (_rig.Syncs.TryReserve(_rig.LoginId))
        {
            var id = Guid.NewGuid();
            await _rig.PutAsync(id, PaymentRig.Request(purpose: "d"));
            Assert.True(await _rig.Service.CancelAsync(_rig.Alice, id));
            await _rig.DoneAsync(id);
        }
        await RefreshesAsync(0);

        Assert.True(await _rig.Service.ResolveAsync(_rig.Alice, unknown.Id, sent: true));
        Assert.False(await _rig.Service.ResolveAsync(_rig.Alice, unknown.Id, sent: true));
        await RefreshesAsync(1);
    }

    [Theory]
    [InlineData("fails")]
    [InlineData("throws")]
    [InlineData("tan")]
    [InlineData("web")]
    public async Task A_refresh_that_fails_or_needs_something_changes_nothing_and_isnt_repeated(string how)
    {
        _fints.Result = () => how switch
        {
            "fails" => ConnectorStep.Fail<AccountRefresh>("no"),
            "throws" => throw new InvalidOperationException("no"),
            "tan" => ConnectorStep.Ask<AccountRefresh>(ConnectorChallenge.Code("TAN", 6, true, "tan")),
            _ => ConnectorStep.Ask<AccountRefresh>(ConnectorChallenge.WebLogin("web",
                new WebLoginSpec(new Uri("https://banking.ing.de/app/obligo"), ["ing.de"], new Uri("https://banking.ing.de/app/obligo")), "web")),
        };
        var p = await _rig.PayAsync();
        await RefreshesAsync(1);
        Assert.Equal(PaymentState.Accepted, (await _rig.Store.GetAsync(_rig.Alice, p.Id))!.State);
        Assert.Null(_rig.Syncs.GetStatus(_rig.Alice, _rig.LoginId)!.Challenge);
        Assert.Single(_rig.Bank.Browsers);
    }

    [Fact]
    public async Task The_background_rules_still_apply()
    {
        await SetLoginAsync(l => l.BackgroundEnabled = false);
        Assert.Equal(PaymentState.Accepted, (await _rig.PayAsync("a")).State);
        await SetLoginAsync(l => (l.BackgroundEnabled, l.NeedsManualSync) = (true, "a TAN"));
        Assert.Equal(PaymentState.Accepted, (await _rig.PayAsync("b")).State);
        await SetLoginAsync(l => (l.NeedsManualSync, l.NextBackgroundAttemptAt) = (null, DateTime.UtcNow.AddHours(1)));
        Assert.Equal(PaymentState.Accepted, (await _rig.PayAsync("c")).State);
        await RefreshesAsync(0);
    }
}
