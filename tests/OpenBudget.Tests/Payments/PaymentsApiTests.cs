using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenBudget.Auth;
using OpenBudget.Connectors;
using OpenBudget.Models;
using OpenBudget.Payments;
using OpenBudget.Services;
using Xunit;

namespace OpenBudget.Tests.Payments;

#pragma warning disable CA1001 // disposed in DisposeAsync

/// <summary>The payments API: access, validation, repeated and simultaneous requests, duplicates and other users' payments.</summary>
public sealed class PaymentsApiTests : IAsyncLifetime
{
    private readonly PaymentRig _rig = new();

    public Task InitializeAsync() => _rig.SeedAsync();

    public Task DisposeAsync()
    {
        _rig.Dispose();
        return Task.CompletedTask;
    }

    private static string? Code(JsonElement json) => json.GetProperty("error").GetProperty("code").GetString();

    private async Task<(HttpStatusCode Status, string? Code)> AccountsAsync(string token)
    {
        var (status, json) = await _rig.SendAsync(HttpMethod.Get, "/accounts", null, token);
        return (status, status == HttpStatusCode.OK ? null : Code(json));
    }

    // ---- access ----

    [Fact]
    public async Task Only_this_apis_access_tokens_work()
    {
        Assert.Equal(HttpStatusCode.OK, (await AccountsAsync(_rig.Token())).Status);
        Assert.Equal(HttpStatusCode.OK, (await AccountsAsync(_rig.Idp.AccessToken(FakeIdp.AliceSub, PaymentRig.Audience, null, "x payments.create", null, PaymentRig.Client))).Status);

        var unauthorized = (HttpStatusCode.Unauthorized, "unauthorized");
        Assert.Equal(unauthorized, await AccountsAsync(_rig.Token(aud: "something-else")));
        Assert.Equal(unauthorized, await AccountsAsync(_rig.Token(aud: FakeIdp.ClientId)));
        Assert.Equal(unauthorized, await AccountsAsync(_rig.Idp.AccessToken(FakeIdp.AliceSub, PaymentRig.Audience, "payments.create", azp: PaymentRig.Client, nonce: "n")));
        Assert.Equal(unauthorized, await AccountsAsync(_rig.Idp.AccessToken(FakeIdp.AliceSub, PaymentRig.Audience, "payments.create", azp: PaymentRig.Client, otherKey: true)));
        Assert.Equal(unauthorized, await AccountsAsync(_rig.Idp.AccessToken(FakeIdp.AliceSub, PaymentRig.Audience, "payments.create", azp: PaymentRig.Client, issuer: FakeIdp.OtherIssuer)));
        Assert.Equal(unauthorized, await AccountsAsync("not.a.jwt"));
        Assert.Equal((HttpStatusCode.Forbidden, "insufficient_scope"), await AccountsAsync(_rig.Token(scope: "openid mcp.access")));
        Assert.Equal((HttpStatusCode.Forbidden, "insufficient_scope"), await AccountsAsync(_rig.Token(scope: null)));
        Assert.Equal((HttpStatusCode.Forbidden, "client_not_allowed"), await AccountsAsync(_rig.Token(azp: FakeIdp.GatewayClient)));
        Assert.Equal((HttpStatusCode.Forbidden, "client_not_allowed"), await AccountsAsync(_rig.Token(azp: null)));
        Assert.Equal((HttpStatusCode.Forbidden, "user_not_linked"), await AccountsAsync(_rig.Token(FakeIdp.StrangerSub)));

        // an expired token
        var old = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(_rig.Token());
        Assert.True(old.ValidTo > DateTime.UtcNow);
        Assert.Equal(unauthorized, await AccountsAsync(_rig.Idp.Sign(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["iss"] = FakeIdp.Issuer,
            ["aud"] = PaymentRig.Audience,
            ["sub"] = FakeIdp.AliceSub,
            ["scope"] = "payments.create",
            ["azp"] = PaymentRig.Client,
        }, expires: DateTime.UtcNow.AddMinutes(-10))));
    }

    [Fact]
    public async Task A_locked_out_user_cookies_and_personal_tokens_are_refused()
    {
        string apiToken;
        await using (var scope = _rig.Host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<ActingUser>().Set(_rig.Alice);
            apiToken = (await scope.ServiceProvider.GetRequiredService<ApiTokenService>().CreateAsync("t", null)).Token;
        }
        Assert.Equal((HttpStatusCode.Unauthorized, "unauthorized"), await AccountsAsync(apiToken));
        using (var alice = await _rig.Host.LoggedInClientAsync("alice"))
        {
            foreach (var path in new[] { "/accounts", "/payments/" + Guid.NewGuid(), "/other" })
                Assert.Equal(HttpStatusCode.Unauthorized, (await AppTestHost.GetAsync(alice, "/api/payments/v1" + path)).Status);
        }
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
            await db.Users.Where(u => u.Id == _rig.Alice).ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Equal((HttpStatusCode.Forbidden, "user_not_linked"), await AccountsAsync(_rig.Token()));
    }

    [Fact]
    public async Task The_two_apis_never_accept_each_others_tokens()
    {
        async Task<HttpStatusCode> McpAsync(string token)
        {
            using var client = _rig.Host.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return (await AppTestHost.GetAsync(client, "/api/mcp/v1/accounts")).Status;
        }
        var mcp = _rig.Idp.AccessToken(FakeIdp.AliceSub);
        Assert.Equal(HttpStatusCode.OK, await McpAsync(mcp));
        Assert.Equal(HttpStatusCode.Unauthorized, (await AccountsAsync(mcp)).Status);
        Assert.Equal(HttpStatusCode.OK, (await AccountsAsync(_rig.Token())).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, await McpAsync(_rig.Token()));
        foreach (var (method, path) in new[] { (HttpMethod.Post, "/matches"), (HttpMethod.Put, "/payments/" + Guid.NewGuid()), (HttpMethod.Get, "/payments/" + Guid.NewGuid()),
            (HttpMethod.Post, $"/payments/{Guid.NewGuid()}/cancel") })
            Assert.Equal(HttpStatusCode.Unauthorized, (await _rig.SendAsync(method, path, method == HttpMethod.Get ? null : PaymentRig.Request(), mcp)).Status);

        // not even with both scopes, the right client, and both audiences at once
        Assert.Equal(HttpStatusCode.Unauthorized, (await AccountsAsync(_rig.Token(aud: FakeIdp.McpAudience, scope: "mcp.access payments.create"))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, await McpAsync(_rig.Token(scope: "mcp.access payments.create", azp: FakeIdp.GatewayClient)));
        string Both(string client) => _rig.Idp.Sign(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["iss"] = FakeIdp.Issuer,
            ["aud"] = new[] { FakeIdp.McpAudience, PaymentRig.Audience },
            ["sub"] = FakeIdp.AliceSub,
            ["scope"] = "mcp.access payments.create",
            ["azp"] = client,
        });
        Assert.Equal(HttpStatusCode.Unauthorized, (await AccountsAsync(Both(PaymentRig.Client))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, await McpAsync(Both(FakeIdp.GatewayClient)));
    }

    [Fact]
    public async Task It_is_off_by_default_and_doesnt_start_with_settings_missing_or_shared()
    {
        using (var host = new AppTestHost())
        {
            await host.AddUserAsync("alice");
            using var client = host.CreateClient();
            Assert.Equal(HttpStatusCode.NotFound, (await AppTestHost.GetAsync(client, "/api/payments/v1/accounts")).Status);
        }
        static void Validate(params (string Key, string? Value)[] change)
        {
            var settings = FakeIdp.Settings(extra: PaymentRig.Settings()).ToDictionary(s => s.Key, s => (string?)s.Value, StringComparer.Ordinal);
            foreach (var (key, value) in change) settings[key] = value;
            OidcSignIn.ValidateConfiguration(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        }
        Validate();
        foreach (var (key, value) in new[]
        {
            ("Auth:Oidc:Authority", (string?)null), ("PaymentsApi:Oidc:Audiences", null), ("PaymentsApi:AllowedClientId", " "), ("PaymentsApi:PublicUrl", null),
            ("PaymentsApi:PublicUrl", "http://budget.example.test"), ("PaymentsApi:Oidc:RequiredScope", ""), ("PaymentsApi:MaxAmount", "0"), ("PaymentsApi:MaxAmount", "1,5"),
            ("PaymentsApi:Oidc:Audiences", "a, " + FakeIdp.McpAudience),
        })
        {
            var ex = Assert.Throws<InvalidOperationException>(() => Validate(("Auth:Oidc:Enabled", "false"), ("McpApi:Oidc:Enabled", "false"), (key, value)));
            Assert.Contains(key, ex.Message, StringComparison.Ordinal);
            Validate(("PaymentsApi:Enabled", "false"), ("Auth:Oidc:Enabled", "false"), ("McpApi:Oidc:Enabled", "false"), (key, value)); // fine while it's off
        }
    }

    // ---- accounts ----

    [Fact]
    public async Task Only_the_users_own_open_ING_current_accounts_can_pay()
    {
        var (_, json) = await _rig.SendAsync(HttpMethod.Get, "/accounts");
        Assert.Equal("1000.00", json.GetProperty("maxAmount").GetString());
        var account = Assert.Single(json.GetProperty("accounts").EnumerateArray());
        Assert.Equal((PaymentRig.AccountId, "Giro Shared", "ING", "5030"), (account.GetProperty("id").GetString(), account.GetProperty("name").GetString(),
            account.GetProperty("bank").GetString(), account.GetProperty("ibanEnd").GetString()));

        // Bob sees the account through a project, but can't pay from it.
        var bob = _rig.Token(FakeIdp.BobSub);
        Assert.Empty((await _rig.SendAsync(HttpMethod.Get, "/accounts", null, bob)).Json.GetProperty("accounts").EnumerateArray());
        var (status, error) = await _rig.PutAsync(Guid.NewGuid(), PaymentRig.Request(), bob);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "accountId"), (status, error.GetProperty("error").GetProperty("field").GetString()));

        async Task RefusedAsync(Action<BudgetDbContext, Account, BankLoginAccount> change, Action<BudgetDbContext, Account, BankLoginAccount> undo)
        {
            foreach (var (step, expected) in new[] { (change, 0), (undo, 1) })
            {
                await using (var db = await _rig.Host.System.CreateDbContextAsync())
                {
                    step(db, await db.Accounts.SingleAsync(a => a.Id == AccessWorld.AccountWp), await db.BankLoginAccounts.SingleAsync());
                    await db.SaveChangesAsync();
                }
                Assert.Equal(expected, (await _rig.SendAsync(HttpMethod.Get, "/accounts")).Json.GetProperty("accounts").GetArrayLength());
                if (expected == 0) Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _rig.PutAsync(Guid.NewGuid(), PaymentRig.Request())).Status);
            }
        }
        await RefusedAsync((_, a, _) => a.Closed = true, (_, a, _) => a.Closed = false);
        await RefusedAsync((_, a, _) => a.Provider = "manual", (_, a, _) => a.Provider = "ing");
        await RefusedAsync((_, a, _) => a.OwnerUserId = _rig.Bob, (_, a, _) => a.OwnerUserId = _rig.Alice);
        await RefusedAsync((_, _, l) => l.Closed = true, (_, _, l) => l.Closed = false);
        await RefusedAsync((_, _, l) => l.Type = RemoteAccountType.Savings, (_, _, l) => l.Type = RemoteAccountType.Giro);
        await RefusedAsync((_, _, l) => l.Currency = "USD", (_, _, l) => l.Currency = "EUR");
    }

    [Fact]
    public async Task Without_a_browser_or_a_saved_sign_in_nothing_is_saved()
    {
        async Task UnavailableAsync()
        {
            var (status, json) = await _rig.PutAsync(Guid.NewGuid(), PaymentRig.Request());
            Assert.Equal((HttpStatusCode.ServiceUnavailable, "unavailable"), (status, Code(json)));
            Assert.Empty(await _rig.Store.ListAsync(_rig.Alice));
        }
        _rig.Bank.IsAvailable = false;
        await UnavailableAsync();
        _rig.Bank.IsAvailable = true;
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        var login = await db.BankLogins.SingleAsync();
        login.CredentialsInvalid = true;
        await db.SaveChangesAsync();
        await UnavailableAsync();
        (login.CredentialsInvalid, login.EncryptedCredentials) = (false, "v1:unreadable");
        await db.SaveChangesAsync();
        await UnavailableAsync();
        Assert.Empty((await _rig.SendAsync(HttpMethod.Get, "/accounts")).Json.GetProperty("accounts").EnumerateArray());
    }

    // ---- validation ----

    [Theory]
    [InlineData("accountId", "1")]
    [InlineData("accountId", 5)]
    [InlineData("recipient", "")]
    [InlineData("recipient", " Beispiel")]
    [InlineData("recipient", "Zwei  Leerzeichen")]
    [InlineData("recipient", "Zeile\nzwei")]
    [InlineData("recipient", "Emoji ☺")]
    [InlineData("recipient", null)]
    [InlineData("recipient", "12345678901234567890123456789012345678901234567890123456789012345678901")]
    [InlineData("iban", "DE89370400440532013001")]
    [InlineData("iban", "DE8937040044053201300")]
    [InlineData("iban", "")]
    [InlineData("amount", "0.00")]
    [InlineData("amount", "-1.00")]
    [InlineData("amount", "1.0")]
    [InlineData("amount", "1,00")]
    [InlineData("amount", "01.00")]
    [InlineData("amount", "1.00\n")]
    [InlineData("amount", "1000.01")]
    [InlineData("amount", 20.00)]
    [InlineData("currency", "USD")]
    [InlineData("purpose", "Trailing ")]
    [InlineData("purpose", "<b>")]
    [InlineData("executionDate", "2020-01-01")]
    [InlineData("executionDate", "today")]
    [InlineData("executionDate", "far")]
    [InlineData("executionDate", "15.12.2030")]
    [InlineData("allowDuplicate", "true")]
    public async Task Invalid_fields_are_named_and_nothing_is_saved(string field, object? value)
    {
        var body = PaymentRig.Request();
        var today = PaymentValidation.Today(DateTimeOffset.UtcNow);
        body[field] = value switch
        {
            "today" => today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "far" => today.AddYears(1).AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => value,
        };
        foreach (var missing in new[] { false, true })
        {
            if (missing) body.Remove(field);
            var (status, json) = await _rig.PutAsync(Guid.NewGuid(), body);
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "invalid"), (status, Code(json)));
            Assert.Equal(field == "allowDuplicate" ? null : field, json.GetProperty("error").GetProperty("field").GetString());
        }
        Assert.Empty(await _rig.Store.ListAsync(_rig.Alice));
    }

    [Fact]
    public async Task Broken_bodies_and_ids_are_refused()
    {
        foreach (var text in new[] { "", "{", "[]", "\"DE89370400440532013000\"", new string(' ', 20000) + "{}" })
        {
            using var client = _rig.Host.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _rig.Token());
            using var content = new StringContent(text, Encoding.UTF8, "application/json");
            using var response = await client.PutAsync(new Uri("/api/payments/v1/payments/" + Guid.NewGuid(), UriKind.Relative), content);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.DoesNotContain("DE89", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.SendAsync(HttpMethod.Put, "/payments/abc", PaymentRig.Request())).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.SendAsync(HttpMethod.Get, "/payments/abc")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.SendAsync(HttpMethod.Get, "/nothing")).Status);
    }

    // ---- creating ----

    [Fact]
    public async Task A_new_payment_is_202_and_the_same_request_gets_it_without_starting_it_again()
    {
        var id = Guid.Parse("0f0e0d0c-0b0a-4908-8706-050403020100");
        var body = PaymentRig.Request();
        var (status, json) = await _rig.PutAsync(id, body);
        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal(["approve", "executionDate", "id", "nameCheck", "openUrl", "reason", "state", "transferType", "updatedAt"],
            json.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(id.ToString("D"), json.GetProperty("id").GetString());
        Assert.Equal((string)body["executionDate"]!, json.GetProperty("executionDate").GetString());
        Assert.Equal("https://budget.example.test/payments/" + id.ToString("D"), json.GetProperty("openUrl").GetString());
        Assert.EndsWith("+00:00", json.GetProperty("updatedAt").GetString(), StringComparison.Ordinal);
        Assert.Equal(PaymentState.Accepted, (await _rig.DoneAsync(id)).State);

        body["allowDuplicate"] = true; // not part of the details
        var (again, same) = await _rig.PutAsync(id, body);
        Assert.Equal((HttpStatusCode.OK, "accepted"), (again, same.GetProperty("state").GetString()));
        body["iban"] = "DE89 3704 0044 0532 0130 00"; // only written differently
        Assert.Equal(HttpStatusCode.OK, (await _rig.PutAsync(id, body)).Status);
        foreach (var (field, value) in new[]
        {
            ("accountId", "1"), ("recipient", "Andere GmbH"), ("iban", FakeTransferBank.PayingIban), ("amount", "20.01"), ("purpose", "Rechnung 2"),
            ("executionDate", "2099-01-01"),
        })
        {
            var other = PaymentRig.Request(allowDuplicate: true);
            other[field] = value;
            var (conflict, error) = await _rig.PutAsync(id, other);
            Assert.Equal((HttpStatusCode.Conflict, "id_conflict"), (conflict, Code(error)));
        }
        // another user with exactly the same request can't tell whose it is
        var (theirs, theirError) = await _rig.PutAsync(id, PaymentRig.Request(), _rig.Token(FakeIdp.BobSub));
        Assert.Equal((HttpStatusCode.Conflict, "id_conflict"), (theirs, Code(theirError)));
        Assert.Equal(JsonValueKind.Null, theirError.GetProperty("error").GetProperty("existingId").ValueKind);
        Assert.Equal(1, _rig.Bank.NextClicks);
        Assert.Single(_rig.Bank.Browsers);
    }

    [Fact]
    public async Task Simultaneous_requests_create_one_payment()
    {
        var id = Guid.NewGuid();
        var same = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => _rig.PutAsync(id, PaymentRig.Request())));
        Assert.Equal(1, same.Count(r => r.Status == HttpStatusCode.Accepted));
        Assert.Equal(11, same.Count(r => r.Status == HttpStatusCode.OK));
        await _rig.DoneAsync(id);

        using (_rig.Syncs.TryReserve(_rig.LoginId))
        {
            var ids = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid()).ToList();
            var other = await Task.WhenAll(ids.Select(i => _rig.PutAsync(i, PaymentRig.Request(purpose: "x", allowDuplicate: true))));
            Assert.Equal(1, other.Count(r => r.Status == HttpStatusCode.Accepted));
            Assert.All(other.Where(r => r.Status != HttpStatusCode.Accepted), r => Assert.Equal((HttpStatusCode.Conflict, "duplicate"), (r.Status, Code(r.Json))));
        }
        foreach (var p in await _rig.Store.ListAsync(_rig.Alice)) await _rig.Service.WhenDoneAsync(p.Id);
        Assert.Equal(2, _rig.Bank.NextClicks);
    }

    [Fact]
    public async Task A_payment_that_was_saved_still_starts_when_the_client_hangs_up_and_old_dates_still_find_it()
    {
        var p = await _rig.PayAsync();
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
            await db.Accounts.Where(a => a.Id == AccessWorld.AccountWp).ExecuteUpdateAsync(s => s.SetProperty(a => a.Closed, true));
        Assert.Equal(HttpStatusCode.OK, (await _rig.PutAsync(p.Id, PaymentRig.Request())).Status); // although it couldn't be created now
    }

    [Fact]
    public async Task Duplicates_are_refused_by_state()
    {
        var first = await _rig.PayAsync();
        async Task<(HttpStatusCode, string?, string?)> DuplicateAsync(bool allow)
        {
            var (status, json) = await _rig.PutAsync(Guid.NewGuid(), PaymentRig.Request(allowDuplicate: allow));
            if (status == HttpStatusCode.Accepted) return (status, null, null);
            var error = json.GetProperty("error");
            return (status, error.GetProperty("existingId").GetString(), error.GetProperty("existingState").GetString());
        }
        Assert.Equal((HttpStatusCode.Conflict, first.Id.ToString("D"), "accepted"), await DuplicateAsync(false));

        // an open one always blocks, even beside an accepted one
        var open = Guid.NewGuid();
        using (_rig.Syncs.TryReserve(_rig.LoginId))
        {
            Assert.Equal(HttpStatusCode.Accepted, (await _rig.PutAsync(open, PaymentRig.Request(allowDuplicate: true))).Status);
            Assert.Equal((HttpStatusCode.Conflict, open.ToString("D"), "queued"), await DuplicateAsync(true));
            Assert.True(await _rig.Service.CancelAsync(_rig.Alice, open));
            await _rig.DoneAsync(open);
        }

        // so does an unknown one, until its owner resolves it
        _rig.Bank.AfterNext = FakePage.Other;
        var unknown = Guid.NewGuid();
        await _rig.PutAsync(unknown, PaymentRig.Request(allowDuplicate: true));
        Assert.Equal(PaymentState.Unknown, (await _rig.DoneAsync(unknown)).State);
        Assert.Equal((HttpStatusCode.Conflict, unknown.ToString("D"), "unknown"), await DuplicateAsync(true));
        Assert.False(await _rig.Service.ResolveAsync(_rig.Bob, unknown, sent: false));
        Assert.True(await _rig.Service.ResolveAsync(_rig.Alice, unknown, sent: false));
        Assert.Equal("failed", (await _rig.GetAsync(unknown)).Json.GetProperty("state").GetString());
        Assert.Equal(2, _rig.Bank.NextClicks); // resolving never sends anything
        Assert.Equal((HttpStatusCode.Conflict, first.Id.ToString("D"), "accepted"), await DuplicateAsync(false));

        // the unique index holds even without the check
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        foreach (var state in new[] { PaymentState.Queued, PaymentState.Unknown })
        {
            var id = Guid.NewGuid();
            db.Payments.Add(new Payment { Id = id, OwnerUserId = _rig.Alice, DetailsHash = "x", DuplicateKey = "same", Reference = PaymentStore.ReferenceOf(id), State = state });
        }
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task With_another_secrets_key_nothing_is_paid()
    {
        var p = await _rig.PayAsync();
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
            await db.Payments.ExecuteUpdateAsync(s => s.SetProperty(x => x.EncryptedDetails, "v1:AAAA").SetProperty(x => x.DetailsHash, "x"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await _rig.PutAsync(Guid.NewGuid(), PaymentRig.Request(allowDuplicate: true))).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _rig.PutAsync(p.Id, PaymentRig.Request())).Status);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await _rig.SendAsync(HttpMethod.Post, "/matches", PaymentRig.Request())).Status);
        Assert.Equal(1, _rig.Bank.NextClicks);
    }

    // ---- other users, deleting, the pages ----

    [Fact]
    public async Task Someone_elses_payment_doesnt_exist()
    {
        var p = await _rig.PayAsync();
        var bob = _rig.Token(FakeIdp.BobSub);
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.GetAsync(p.Id, bob)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.SendAsync(HttpMethod.Post, $"/payments/{p.Id:D}/cancel", null, bob)).Status);
        Assert.Empty(await _rig.Store.ListAsync(_rig.Bob));
        Assert.False(await _rig.Store.DeleteAsync(_rig.Bob, p.Id));

        await using (var db = await _rig.Host.System.CreateDbContextAsync())
        {
            db.Scope = await AccessScopeProvider.ComputeAsync(_rig.Host.System, _rig.Bob);
            Assert.Empty(await db.Payments.ToListAsync());
        }
        using var alice = await _rig.Host.LoggedInClientAsync("alice");
        using var bobsPage = await _rig.Host.LoggedInClientAsync("bob");
        foreach (var path in new[] { "/payments", "/payments/" + p.Id.ToString("D") })
        {
            Assert.Contains(PaymentRig.Recipient, (await AppTestHost.GetAsync(alice, path)).Body, StringComparison.Ordinal);
            Assert.DoesNotContain(PaymentRig.Recipient, (await AppTestHost.GetAsync(bobsPage, path)).Body, StringComparison.Ordinal);
        }
        using var anonymous = _rig.Host.CreateClient();
        Assert.Equal(HttpStatusCode.Redirect, (await AppTestHost.GetAsync(anonymous, "/payments/" + p.Id.ToString("D"))).Status);
    }

    [Fact]
    public async Task Deleting_forgets_the_details_but_the_id_never_runs_again()
    {
        var p = await _rig.PayAsync();
        Assert.True(await _rig.Store.DeleteAsync(_rig.Alice, p.Id));
        Assert.False(await _rig.Store.DeleteAsync(_rig.Alice, p.Id));
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.GetAsync(p.Id)).Status);
        Assert.Empty(await _rig.Store.ListAsync(_rig.Alice));
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
        {
            var row = await db.Payments.SingleAsync(x => x.Id == p.Id);
            Assert.Equal((null, null, 0L, _rig.Alice), (row.EncryptedDetails, row.DuplicateKey, row.AccountId, row.OwnerUserId));
        }
        // what a client does after the 404: the same request again
        var (status, json) = await _rig.PutAsync(p.Id, PaymentRig.Request());
        Assert.Equal((HttpStatusCode.OK, "accepted"), (status, json.GetProperty("state").GetString()));
        Assert.Equal(HttpStatusCode.Conflict, (await _rig.PutAsync(p.Id, PaymentRig.Request("30.00"))).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _rig.PutAsync(p.Id, PaymentRig.Request(), _rig.Token(FakeIdp.BobSub))).Status);
        Assert.Equal(1, _rig.Bank.NextClicks);
        // the duplicate check is gone with it
        Assert.Equal(PaymentState.Accepted, (await _rig.PayAsync()).State);

        _rig.Bank.AfterNext = FakePage.Other;
        var unknown = await _rig.PayAsync("unknown");
        Assert.False(await _rig.Store.DeleteAsync(_rig.Alice, unknown.Id));
        using (_rig.Syncs.TryReserve(_rig.LoginId))
        {
            var open = Guid.NewGuid();
            await _rig.PutAsync(open, PaymentRig.Request(purpose: "open"));
            Assert.False(await _rig.Store.DeleteAsync(_rig.Alice, open));
            await _rig.Service.CancelAsync(_rig.Alice, open);
            Assert.True(await _rig.Store.DeleteAsync(_rig.Alice, open));
        }
    }
}
