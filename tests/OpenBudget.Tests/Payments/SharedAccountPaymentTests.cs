using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenBudget.Connectors;
using OpenBudget.Models;
using OpenBudget.Payments;
using Xunit;

namespace OpenBudget.Tests.Payments;

#pragma warning disable CA1001 // disposed in DisposeAsync

/// <summary>
/// Paying from an account shared through a project (like Lisa and the joint account): Bob's own ING sign-in sees the IBAN
/// of Alice's account without being linked to it. Only an Editor of the project may pay from it, with his own sign-in.
/// </summary>
public sealed class SharedAccountPaymentTests : IAsyncLifetime
{
    private readonly PaymentRig _rig = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _rig.Dispose();
        return Task.CompletedTask;
    }

    private async Task<List<JsonElement>> AccountsAsync(string sub)
    {
        var (status, json) = await _rig.SendAsync(HttpMethod.Get, "/accounts", null, _rig.Token(sub));
        Assert.Equal(HttpStatusCode.OK, status);
        return [.. json.GetProperty("accounts").EnumerateArray()];
    }

    private static (string?, string?, bool, string?) Describe(JsonElement a) =>
        (a.GetProperty("id").GetString(), a.GetProperty("project").GetString(), a.GetProperty("shared").GetBoolean(), a.GetProperty("ibanEnd").GetString());

    [Fact]
    public async Task An_editor_sees_and_pays_from_the_shared_account_with_their_own_sign_in()
    {
        await _rig.SeedAsync();
        await _rig.AddBobsLoginAsync();

        Assert.Equal((PaymentRig.AccountId, "Shared", false, "5030"), Describe(Assert.Single(await AccountsAsync(FakeIdp.AliceSub))));
        Assert.Equal((PaymentRig.AccountId, "Shared", true, "5030"), Describe(Assert.Single(await AccountsAsync(FakeIdp.BobSub))));

        var payment = await _rig.BobPaysAsync();
        Assert.Equal(PaymentState.Accepted, payment.State);
        Assert.Equal((_rig.Bob, _rig.BobLoginId, AccessWorld.AccountWp), (payment.OwnerUserId, payment.BankLoginId, payment.AccountId));
        // It's Bob's payment: Alice doesn't see it.
        Assert.Null(await _rig.Store.GetAsync(_rig.Alice, payment.Id));

        // Paying never links Bob's sign-in, so it never syncs the account.
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        Assert.Null((await db.BankLoginAccounts.SingleAsync(l => l.BankLoginId == _rig.BobLoginId)).LinkedAccountId);
    }

    [Fact]
    public async Task A_viewer_is_never_offered_the_account_and_cant_pay_from_it()
    {
        await _rig.SeedAsync(ProjectRole.Viewer);
        await _rig.AddBobsLoginAsync();
        Assert.Empty(await AccountsAsync(FakeIdp.BobSub));
        var (status, error) = await _rig.PutAsync(Guid.NewGuid(), PaymentRig.Request(), _rig.Token(FakeIdp.BobSub));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "accountId"), (status, error.GetProperty("error").GetProperty("field").GetString()));
        Assert.Empty(await _rig.Store.ListAsync(_rig.Bob));
    }

    [Fact]
    public async Task Without_a_share_nothing_is_offered()
    {
        await _rig.SeedAsync(bobOnWp: null);
        await _rig.AddBobsLoginAsync();
        Assert.Empty(await AccountsAsync(FakeIdp.BobSub));
    }

    [Theory]
    [InlineData("other-iban")]
    [InlineData("savings")]
    [InlineData("linked")]
    [InlineData("closed-account")]
    [InlineData("manual-account")]
    public async Task Only_an_unlinked_current_account_with_the_same_iban_counts(string how)
    {
        await _rig.SeedAsync();
        await (how switch
        {
            "other-iban" => _rig.AddBobsLoginAsync(iban: "DE89370400440532013000"),
            "savings" => _rig.AddBobsLoginAsync(type: RemoteAccountType.Savings),
            "linked" => _rig.AddBobsLoginAsync(linked: AccessWorld.AccountBob),
            _ => _rig.AddBobsLoginAsync(),
        });
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
        {
            var account = await db.Accounts.SingleAsync(a => a.Id == AccessWorld.AccountWp);
            if (how == "closed-account") account.Closed = true;
            if (how == "manual-account") account.Provider = AccountProviders.Manual;
            await db.SaveChangesAsync();
        }
        Assert.Empty(await AccountsAsync(FakeIdp.BobSub));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _rig.PutAsync(Guid.NewGuid(), PaymentRig.Request(), _rig.Token(FakeIdp.BobSub))).Status);
    }

    [Fact]
    public async Task The_refresh_uses_the_sign_in_that_is_linked_to_the_account()
    {
        await _rig.SeedAsync();
        await _rig.AddBobsLoginAsync();
        var payment = await _rig.BobPaysAsync();
        Assert.Equal((_rig.Alice, _rig.LoginId), await _rig.Service.SyncingLoginAsync(payment));

        // the user's own account: the paying sign-in is the linked one
        var own = await _rig.PayAsync("Rechnung 2");
        Assert.Equal((_rig.Alice, _rig.LoginId), await _rig.Service.SyncingLoginAsync(own));

        // nothing is linked: no refresh
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
            await db.BankLoginAccounts.Where(l => l.BankLoginId == _rig.LoginId).ExecuteUpdateAsync(s => s.SetProperty(l => l.LinkedAccountId, (long?)null));
        Assert.Null(await _rig.Service.SyncingLoginAsync(payment));
    }
}
