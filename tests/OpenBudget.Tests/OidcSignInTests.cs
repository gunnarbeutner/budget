using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Web;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using OpenBudget.Auth;
using OpenBudget.Models;
using OpenBudget.Services;
using Xunit;

namespace OpenBudget.Tests;

/// <summary>
/// A stand-in for an OpenID Connect provider such as Pocket ID: signs id tokens for the sign-in (served from a fake
/// token endpoint) and access tokens for the MCP API, with its own key, so the app's real handlers validate them offline.
/// </summary>
internal sealed class FakeIdp : IDisposable
{
    public const string Issuer = "https://id.example.test";
    public const string OtherIssuer = "https://evil.example.test";
    public const string ClientId = "openbudget-client";
    public const string GatewayClient = "mcp-gateway-client";
    public const string McpAudience = "https://budget.example.test/api/mcp";
    public const string AliceSub = "6f1f7a2e-1111-4c1a-9d39-0a0a0a0a0001";
    public const string BobSub = "6f1f7a2e-2222-4c1a-9d39-0a0a0a0a0002";
    public const string StrangerSub = "stranger-subject";

    private readonly RSA _rsa = RSA.Create(2048);
    private readonly RsaSecurityKey _key;
    private readonly RsaSecurityKey _otherKey = new(RSA.Create(2048)) { KeyId = "other" };

    public FakeIdp() => _key = new RsaSecurityKey(_rsa) { KeyId = "test-key" };

    /// <summary>The subject the next sign-in at the fake authorize page signs in as.</summary>
    public string NextSub { get; set; } = AliceSub;
    public string NextIssuer { get; set; } = Issuer;

    /// <summary>Nonce of the last authorize request (echoed into the id token).</summary>
    public string? Nonce { get; set; }
    public bool SawPkceVerifier { get; private set; }

    public static (string Key, string Value)[] Settings(bool login = true, bool mcp = true, params (string, string)[] extra) =>
    [
        ("McpApi:Enabled", "true"),
        ("Auth:Oidc:Enabled", login ? "true" : "false"),
        ("Auth:Oidc:Authority", Issuer + "/"),
        ("Auth:Oidc:ClientId", ClientId),
        ("Auth:Oidc:ClientSecret", "test-secret"),
        ("Auth:Oidc:DisplayName", "Test ID"),
        ("McpApi:Oidc:Enabled", mcp ? "true" : "false"),
        ("McpApi:Oidc:Audiences", McpAudience),
        ("McpApi:AllowedClientId", GatewayClient),
        .. extra,
    ];

    public void Configure(IServiceCollection services)
    {
        var config = new OpenIdConnectConfiguration
        {
            Issuer = Issuer,
            AuthorizationEndpoint = Issuer + "/authorize",
            TokenEndpoint = Issuer + "/api/oidc/token",
        };
        config.SigningKeys.Add(_key);
        services.Configure<OpenIdConnectOptions>(OidcSignIn.Scheme, o =>
        {
            o.Configuration = config;
            o.Backchannel = new HttpClient(new TokenEndpoint(this));
        });
        services.Configure<JwtBearerOptions>(OidcSignIn.McpJwtScheme, o => o.Configuration = config);
        services.Configure<JwtBearerOptions>(OidcSignIn.PaymentsJwtScheme, o => o.Configuration = config);
    }

    public string Sign(IDictionary<string, object> claims, bool otherKey = false, DateTime? expires = null) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = claims,
            SigningCredentials = new SigningCredentials(otherKey ? _otherKey : _key, SecurityAlgorithms.RsaSha256),
            IssuedAt = DateTime.UtcNow,
            NotBefore = DateTime.UtcNow.AddMinutes(expires == null ? -1 : -60),
            Expires = expires ?? DateTime.UtcNow.AddMinutes(30),
        });

    /// <summary>An MCP access token; each argument can be spoiled for the negative cases.</summary>
    public string AccessToken(string sub, string aud = McpAudience, string? scope = "openid mcp.access", string? scp = null,
        string? azp = GatewayClient, string? clientIdClaim = null, string issuer = Issuer, bool otherKey = false, string? nonce = null)
    {
        var claims = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["iss"] = issuer,
            ["aud"] = aud,
            ["sub"] = sub,
        };
        if (scope != null) claims["scope"] = scope;
        if (scp != null) claims["scp"] = scp;
        if (azp != null) claims["azp"] = azp;
        if (clientIdClaim != null) claims["client_id"] = clientIdClaim;
        if (nonce != null) claims["nonce"] = nonce;
        return Sign(claims, otherKey);
    }

    private sealed class TokenEndpoint(FakeIdp idp) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
            idp.SawPkceVerifier = !string.IsNullOrEmpty(form["code_verifier"]);
            var idToken = idp.Sign(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["iss"] = idp.NextIssuer,
                ["aud"] = ClientId,
                ["sub"] = idp.NextSub,
                ["nonce"] = idp.Nonce!,
                ["name"] = "Test Person",
                ["preferred_username"] = "person@example.org",
            });
            var body = JsonSerializer.Serialize(new { access_token = "unused", token_type = "Bearer", expires_in = 3600, id_token = idToken });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>
    /// Runs the browser's part of the OpenID Connect round trip: start at <paramref name="startPath"/>, "sign in" at the
    /// fake authorize page, return to the callback, and follow to the app's completion. Returns where it finally leads.
    /// </summary>
    public async Task<string> RoundTripAsync(AppTestHost host, HttpClient client, string startPath)
    {
        using var start = await client.GetAsync(new Uri(startPath, UriKind.Relative));
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var authorize = start.Headers.Location!;
        Assert.StartsWith(Issuer + "/authorize", authorize.AbsoluteUri, StringComparison.Ordinal);
        var q = HttpUtility.ParseQueryString(authorize.Query);
        Assert.Equal("openid profile", q["scope"]);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.False(string.IsNullOrEmpty(q["code_challenge"]));
        Assert.Equal(ClientId, q["client_id"]);
        Assert.EndsWith(OidcSignIn.CallbackPath, q["redirect_uri"], StringComparison.Ordinal);
        Nonce = q["nonce"];

        using var callback = await client.GetAsync(new Uri($"{OidcSignIn.CallbackPath}?code=the-code&state={Uri.EscapeDataString(q["state"]!)}", UriKind.Relative));
        Assert.True(callback.StatusCode == HttpStatusCode.Redirect, $"callback -> {(int)callback.StatusCode}: {string.Join("\n", host.LoggedProblems)}");
        Assert.True(SawPkceVerifier);
        var complete = callback.Headers.Location!.OriginalString;
        if (!complete.StartsWith(OidcSignIn.CompletePath, StringComparison.Ordinal)) return complete;
        using var done = await client.GetAsync(new Uri(complete, UriKind.Relative));
        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        return done.Headers.Location!.OriginalString;
    }

    public void Dispose()
    {
        _rsa.Dispose();
        _otherKey.Rsa?.Dispose();
    }
}

public sealed class OidcSignInTests : IDisposable
{
    private readonly FakeIdp _idp = new();
    private readonly AppTestHost _host;

    public OidcSignInTests()
    {
        _host = new AppTestHost(_idp.Configure, FakeIdp.Settings());
    }

    public void Dispose()
    {
        _host.Dispose();
        _idp.Dispose();
    }

    private async Task<string> UserIdAsync(string name)
    {
        await using var db = await _host.System.CreateDbContextAsync();
        return await db.Users.Where(u => u.UserName == name).Select(u => u.Id).SingleAsync();
    }

    private async Task LinkAsync(string userName, string sub, string issuer = FakeIdp.Issuer, string provider = ExternalLogin.OidcProvider)
    {
        await using var db = await _host.System.CreateDbContextAsync();
        db.ExternalLogins.Add(new ExternalLogin { OwnerUserId = await UserIdAsync(userName), Provider = provider, TenantId = issuer, ObjectId = sub });
        await db.SaveChangesAsync();
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string url) =>
        await client.GetAsync(new Uri(url, UriKind.RelativeOrAbsolute));

    private static async Task<bool> IsSignedInAsync(HttpClient client)
    {
        using var account = await GetAsync(client, "/Account");
        return account.StatusCode == HttpStatusCode.OK;
    }

    [Fact]
    public async Task A_linked_account_signs_in_with_pkce_and_only_openid_profile()
    {
        await _host.SeedWorldAsync();
        await LinkAsync("alice", FakeIdp.AliceSub);
        using var client = _host.CreateClient();

        var target = await _idp.RoundTripAsync(_host, client, OidcSignIn.LoginPath + "?returnUrl=%2Fabout");
        Assert.Equal("/about", target);
        var (status, html) = await AppTestHost.GetAsync(client, "/Account");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("alice", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unlinked_account_is_refused_and_nothing_is_created()
    {
        await _host.SeedWorldAsync();
        _idp.NextSub = FakeIdp.StrangerSub;
        using var client = _host.CreateClient();
        int usersBefore;
        await using (var db = await _host.System.CreateDbContextAsync()) usersBefore = await db.Users.CountAsync();

        var target = await _idp.RoundTripAsync(_host, client, OidcSignIn.LoginPath);
        Assert.Equal("/Account/Login?sso=not_linked", target);
        Assert.False(await IsSignedInAsync(client));
        var (_, login) = await AppTestHost.GetAsync(client, target);
        Assert.Contains("sso-message", login, StringComparison.Ordinal);

        await using (var db = await _host.System.CreateDbContextAsync())
        {
            Assert.Equal(usersBefore, await db.Users.CountAsync());
            Assert.Equal(0, await db.ExternalLogins.CountAsync());
        }
    }

    [Fact]
    public async Task A_token_from_another_issuer_is_refused()
    {
        await _host.SeedWorldAsync();
        await LinkAsync("alice", FakeIdp.AliceSub, FakeIdp.OtherIssuer);
        _idp.NextIssuer = FakeIdp.OtherIssuer;
        using var client = _host.CreateClient();
        var target = await _idp.RoundTripAsync(_host, client, OidcSignIn.LoginPath);
        Assert.StartsWith("/Account/Login?sso=failed", target, StringComparison.Ordinal);
        Assert.False(await IsSignedInAsync(client));
    }

    [Fact]
    public async Task Old_microsoft_links_grant_nothing()
    {
        await _host.SeedWorldAsync();
        await LinkAsync("alice", FakeIdp.AliceSub, provider: "microsoft");
        using var client = _host.CreateClient();
        Assert.Equal("/Account/Login?sso=not_linked", await _idp.RoundTripAsync(_host, client, OidcSignIn.LoginPath));
        Assert.False(await IsSignedInAsync(client));
        var (status, json) = await McpAsync(_idp.AccessToken(FakeIdp.AliceSub));
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("user_not_linked", json.GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_signed_in_user_links_and_unlinks_their_account()
    {
        await _host.SeedWorldAsync();
        using var alice = await _host.LoggedInClientAsync("alice");
        Assert.Equal("/Account?sso=linked", await _idp.RoundTripAsync(_host, alice, OidcSignIn.LinkPath));

        int linkId;
        await using (var db = await _host.System.CreateDbContextAsync())
        {
            var link = await db.ExternalLogins.SingleAsync();
            Assert.Equal(await UserIdAsync("alice"), link.OwnerUserId);
            Assert.Equal(FakeIdp.Issuer, link.TenantId);
            Assert.Equal(FakeIdp.AliceSub, link.ObjectId);
            linkId = link.Id;
        }
        var (_, page) = await AppTestHost.GetAsync(alice, "/Account");
        Assert.Contains("person@example.org", page, StringComparison.Ordinal);

        // Now single sign-on signs alice in.
        using (var fresh = _host.CreateClient())
        {
            await _idp.RoundTripAsync(_host, fresh, OidcSignIn.LoginPath);
            Assert.True(await IsSignedInAsync(fresh));
        }

        // Bob can't take the same provider account.
        using (var bob = await _host.LoggedInClientAsync("bob"))
            Assert.Equal("/Account?sso=taken", await _idp.RoundTripAsync(_host, bob, OidcSignIn.LinkPath));

        // Unlink through the account page's form.
        var token = await AppTestHost.FetchAntiforgeryTokenAsync(alice, "/Account");
        using (var unlink = await AppTestHost.PostFormAsync(alice, "/Account?handler=UnlinkSso",
                   KeyValuePair.Create("linkId", linkId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                   KeyValuePair.Create("__RequestVerificationToken", token)))
            Assert.Equal(HttpStatusCode.Redirect, unlink.StatusCode);
        await using (var db = await _host.System.CreateDbContextAsync())
            Assert.Equal(0, await db.ExternalLogins.CountAsync());

        using var after = _host.CreateClient();
        Assert.Equal("/Account/Login?sso=not_linked", await _idp.RoundTripAsync(_host, after, OidcSignIn.LoginPath));
    }

    [Fact]
    public async Task Password_login_is_unchanged_and_the_login_page_offers_sso()
    {
        await _host.SeedWorldAsync();
        using var anonymous = _host.CreateClient();
        var (_, login) = await AppTestHost.GetAsync(anonymous, "/Account/Login");
        Assert.Contains("sso-login", login, StringComparison.Ordinal);
        Assert.Contains("passkey-login", login, StringComparison.Ordinal);

        using var alice = await _host.LoggedInClientAsync("alice");
        Assert.True(await IsSignedInAsync(alice));
        using var wrong = _host.CreateClient();
        using var refused = await AppTestHost.LoginAsync(wrong, "alice", "wrong-password");
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);   // the form again, with an error
        Assert.False(await IsSignedInAsync(wrong));
    }

    // ---- MCP API with OIDC access tokens ----

    private HttpClient Bearer(string token)
    {
        var client = _host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<(HttpStatusCode Status, JsonElement Json)> McpAsync(string token, string path = "/api/mcp/v1/accounts")
    {
        using var client = Bearer(token);
        var (status, body) = await AppTestHost.GetAsync(client, path);
        Assert.True(status != HttpStatusCode.InternalServerError, string.Join("\n", _host.LoggedProblems));
        return (status, body.Length == 0 ? default : JsonElement.Parse(body));
    }

    [Fact]
    public async Task Oidc_access_tokens_open_the_mcp_api_only_when_valid_and_linked()
    {
        await _host.SeedWorldAsync();
        await LinkAsync("alice", FakeIdp.AliceSub);

        Assert.Equal(HttpStatusCode.OK, (await McpAsync(_idp.AccessToken(FakeIdp.AliceSub))).Status);
        Assert.Equal(HttpStatusCode.OK, (await McpAsync(_idp.AccessToken(FakeIdp.AliceSub, scope: null, scp: "other mcp.access"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await McpAsync(_idp.AccessToken(FakeIdp.AliceSub, azp: null, clientIdClaim: FakeIdp.GatewayClient))).Status);
        Assert.Equal(HttpStatusCode.OK, (await McpAsync(_idp.AccessToken(FakeIdp.AliceSub, issuer: FakeIdp.Issuer + "/"))).Status);

        Assert.Equal(HttpStatusCode.Unauthorized, (await McpAsync(_idp.AccessToken(FakeIdp.AliceSub, aud: "something-else"))).Status);
        // The sign-in client's audience (an id token's) is not accepted, nor is anything carrying a nonce.
        Assert.Equal(HttpStatusCode.Unauthorized, (await McpAsync(_idp.AccessToken(FakeIdp.AliceSub, aud: FakeIdp.ClientId))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await McpAsync(_idp.AccessToken(FakeIdp.AliceSub, nonce: "n"))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await McpAsync(_idp.AccessToken(FakeIdp.AliceSub, issuer: FakeIdp.OtherIssuer))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await McpAsync(_idp.AccessToken(FakeIdp.AliceSub, otherKey: true))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await McpAsync("not.a.jwt")).Status);

        var (azpStatus, azp) = await McpAsync(_idp.AccessToken(FakeIdp.AliceSub, azp: "someone-else"));
        Assert.Equal(HttpStatusCode.Forbidden, azpStatus);
        Assert.Equal("client_not_allowed", azp.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await McpAsync(_idp.AccessToken(FakeIdp.AliceSub, azp: null))).Status);

        var (scopeStatus, scope) = await McpAsync(_idp.AccessToken(FakeIdp.AliceSub, scope: "openid profile"));
        Assert.Equal(HttpStatusCode.Forbidden, scopeStatus);
        Assert.Equal("insufficient_scope", scope.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await McpAsync(_idp.AccessToken(FakeIdp.AliceSub, scope: null))).Status);

        var (unlinkedStatus, unlinked) = await McpAsync(_idp.AccessToken(FakeIdp.StrangerSub));
        Assert.Equal(HttpStatusCode.Forbidden, unlinkedStatus);
        Assert.Equal("user_not_linked", unlinked.GetProperty("error").GetString());

        // API tokens keep working alongside.
        var userId = await UserIdAsync("alice");
        await using var scopeSvc = _host.Services.CreateAsyncScope();
        scopeSvc.ServiceProvider.GetRequiredService<ActingUser>().Set(userId);
        var apiToken = await scopeSvc.ServiceProvider.GetRequiredService<ApiTokenService>().CreateAsync("t", null);
        Assert.Equal(HttpStatusCode.OK, (await McpAsync(apiToken.Token)).Status);
    }

    [Fact]
    public async Task Two_linked_users_see_only_their_own_data()
    {
        await _host.SeedWorldAsync(ProjectRole.Viewer);
        await LinkAsync("alice", FakeIdp.AliceSub);
        await LinkAsync("bob", FakeIdp.BobSub);

        static List<string> Names(JsonElement json) => json.GetProperty("accounts").EnumerateArray().Select(a => a.GetProperty("name").GetString()!).ToList();
        var alice = Names((await McpAsync(_idp.AccessToken(FakeIdp.AliceSub))).Json);
        var bob = Names((await McpAsync(_idp.AccessToken(FakeIdp.BobSub))).Json);
        Assert.Contains("Giro Private", alice, StringComparer.Ordinal);
        Assert.DoesNotContain("Bob Giro", alice, StringComparer.Ordinal);
        Assert.Contains("Bob Giro", bob, StringComparer.Ordinal);
        Assert.DoesNotContain("Giro Private", bob, StringComparer.Ordinal);

        var bobTx = (await McpAsync(_idp.AccessToken(FakeIdp.BobSub), "/api/mcp/v1/transactions")).Json.GetProperty("transactions");
        Assert.DoesNotContain("Payee Private", bobTx.EnumerateArray().Select(t => t.GetProperty("payee").GetString()), StringComparer.Ordinal);
    }

    [Fact]
    public async Task Oidc_access_tokens_open_nothing_outside_the_mcp_api()
    {
        await _host.SeedWorldAsync();
        await LinkAsync("alice", FakeIdp.AliceSub);
        using var client = Bearer(_idp.AccessToken(FakeIdp.AliceSub));
        foreach (var path in new[] { "/", "/projects/1/browse", "/Account", "/api-tokens", "/statements/1", "/api/other", OidcSignIn.LinkPath })
        {
            using var response = await GetAsync(client, path);
            Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized, $"{path} -> {(int)response.StatusCode}");
            if (response.StatusCode == HttpStatusCode.Redirect)
                Assert.Contains("/Account/Login", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Configured_links_are_seeded_idempotently()
    {
        await _host.SeedWorldAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            FakeIdp.Settings().Select(s => KeyValuePair.Create(s.Key, (string?)s.Value)).Concat(
            [
                KeyValuePair.Create($"Auth:Oidc:Links:{FakeIdp.AliceSub}", (string?)"alice"),
                KeyValuePair.Create($"Auth:Oidc:Links:{FakeIdp.StrangerSub}", (string?)"nobody"),
            ])).Build();
        var services = new ServiceCollection()
            .AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(config)
            .AddSingleton(_host.System)
            .AddLogging()
            .BuildServiceProvider();
        await OidcSignIn.SeedLinksAsync(services);
        await OidcSignIn.SeedLinksAsync(services);

        await using (var db = await _host.System.CreateDbContextAsync())
        {
            var link = await db.ExternalLogins.SingleAsync();
            Assert.Equal(await UserIdAsync("alice"), link.OwnerUserId);
            Assert.Equal(FakeIdp.Issuer, link.TenantId);
        }
        // The seeded link signs alice in.
        using var client = _host.CreateClient();
        await _idp.RoundTripAsync(_host, client, OidcSignIn.LoginPath);
        Assert.True(await IsSignedInAsync(client));
    }
}

/// <summary>OIDC sign-in and MCP OIDC tokens switched off, and misconfiguration at startup.</summary>
public sealed class OidcSignInDisabledTests
{
    [Fact]
    public async Task Disabled_features_offer_nothing_and_api_tokens_still_work()
    {
        using var idp = new FakeIdp();
        using var host = new AppTestHost(idp.Configure, FakeIdp.Settings(login: false, mcp: false));
        await host.SeedWorldAsync();
        using var anonymous = host.CreateClient();
        var (_, login) = await AppTestHost.GetAsync(anonymous, "/Account/Login");
        Assert.DoesNotContain("sso-login", login, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await AppTestHost.GetAsync(anonymous, OidcSignIn.LoginPath)).Status);

        string userId;
        await using (var db = await host.System.CreateDbContextAsync())
        {
            userId = await db.Users.Where(u => u.UserName == "alice").Select(u => u.Id).SingleAsync();
            db.ExternalLogins.Add(new ExternalLogin { OwnerUserId = userId, TenantId = FakeIdp.Issuer, ObjectId = FakeIdp.AliceSub });
            await db.SaveChangesAsync();
        }
        using var jwt = host.CreateClient();
        jwt.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", idp.AccessToken(FakeIdp.AliceSub));
        Assert.Equal(HttpStatusCode.Unauthorized, (await AppTestHost.GetAsync(jwt, "/api/mcp/v1/accounts")).Status);

        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ActingUser>().Set(userId);
        var token = await scope.ServiceProvider.GetRequiredService<ApiTokenService>().CreateAsync("t", null);
        using var api = host.CreateClient();
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        Assert.Equal(HttpStatusCode.OK, (await AppTestHost.GetAsync(api, "/api/mcp/v1/accounts")).Status);
    }

    [Fact]
    public async Task An_empty_required_scope_skips_the_scope_check()
    {
        using var idp = new FakeIdp();
        using var host = new AppTestHost(idp.Configure, FakeIdp.Settings(extra: ("McpApi:Oidc:RequiredScope", "")));
        await host.SeedWorldAsync();
        await using (var db = await host.System.CreateDbContextAsync())
        {
            var userId = await db.Users.Where(u => u.UserName == "alice").Select(u => u.Id).SingleAsync();
            db.ExternalLogins.Add(new ExternalLogin { OwnerUserId = userId, TenantId = FakeIdp.Issuer, ObjectId = FakeIdp.AliceSub });
            await db.SaveChangesAsync();
        }
        using var jwt = host.CreateClient();
        jwt.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", idp.AccessToken(FakeIdp.AliceSub, scope: null));
        Assert.Equal(HttpStatusCode.OK, (await AppTestHost.GetAsync(jwt, "/api/mcp/v1/accounts")).Status);
    }

    [Fact]
    public async Task An_empty_link_value_stops_the_start()
    {
        using var host = new AppTestHost([.. FakeIdp.Settings(), ("Auth:Oidc:Links:some-sub", " ")]);
        var e = await Assert.ThrowsAnyAsync<Exception>(host.StartAsync);
        Assert.Contains("Auth:Oidc:Links", e.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mcp_tokens_without_configured_audiences_stop_the_start()
    {
        using var host = new AppTestHost([.. FakeIdp.Settings().Where(s => s.Key != "McpApi:Oidc:Audiences")]);
        var e = await Assert.ThrowsAnyAsync<Exception>(host.StartAsync);
        Assert.Contains("McpApi:Oidc:Audiences", e.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Enabling_mcp_oidc_tokens_without_their_settings_stops_the_start()
    {
        using var host = new AppTestHost(("McpApi:Oidc:Enabled", "true"));
        var e = await Assert.ThrowsAnyAsync<Exception>(host.StartAsync);
        Assert.Contains("McpApi:AllowedClientId", e.ToString(), StringComparison.Ordinal);
    }
}
