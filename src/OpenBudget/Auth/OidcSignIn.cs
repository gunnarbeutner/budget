using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OpenBudget.Models;
using OpenBudget.Services;

namespace OpenBudget.Auth;

/// <summary>
/// Single sign-on through a generic OpenID Connect provider (in production Pocket ID) and the MCP API's access tokens
/// from that provider (docs/oidc-signin.md, docs/mcp-api.md). A provider account reaches OpenBudget only through an
/// <see cref="ExternalLogin"/> link identified by (issuer, sub): it never creates or auto-links a user.
/// </summary>
public static class OidcSignIn
{
    public const string Scheme = "Oidc";
    public const string McpJwtScheme = "McpOidc";
    /// <summary>The payments API's scheme: access tokens only.</summary>
    public const string PaymentsJwtScheme = "PaymentsOidc";
    /// <summary>The scheme the MCP API uses: picks the API-token or the JWT handler by the bearer's form.</summary>
    public const string McpBearerScheme = "McpBearer";

    public const string CallbackPath = "/signin-oidc";
    public const string LoginPath = "/Account/Oidc/Login";
    public const string LinkPath = "/Account/Oidc/Link";
    public const string CompletePath = "/Account/Oidc/Complete";
    /// <summary>The query flag carrying a sign-in or link outcome (not_linked, failed, linked, taken).</summary>
    public const string OutcomeQuery = "sso";

    public const string EnabledSetting = "Auth:Oidc:Enabled";
    public const string AuthoritySetting = "Auth:Oidc:Authority";
    public const string ClientIdSetting = "Auth:Oidc:ClientId";
    public const string ClientSecretSetting = "Auth:Oidc:ClientSecret";
    public const string DisplayNameSetting = "Auth:Oidc:DisplayName";
    public const string LinksSection = "Auth:Oidc:Links";
    public const string McpEnabledSetting = "McpApi:Oidc:Enabled";
    public const string McpAudiencesSetting = "McpApi:Oidc:Audiences";
    public const string McpRequiredScopeSetting = "McpApi:Oidc:RequiredScope";
    public const string McpAllowedClientSetting = "McpApi:AllowedClientId";
    public const string DefaultMcpScope = "mcp.access";
    public const string DefaultDisplayName = "Pocket ID";

    /// <summary>Password and passkey sign-in (and their management); default on.</summary>
    public const string LocalLoginSetting = "Auth:LocalLogin:Enabled";

    private const string ForbiddenItem = "OpenBudget.TokenForbidden";

    public static bool LoginEnabled(IConfiguration c) => c.GetValue<bool>(EnabledSetting);
    public static bool LocalLoginEnabled(IConfiguration c) => c.GetValue(LocalLoginSetting, true);
    public static bool McpEnabled(IConfiguration c) => c.GetValue<bool>(McpEnabledSetting);

    /// <summary>The issuer URL without a trailing slash (e.g. https://id.beutner.name), or null when unset/invalid.</summary>
    public static string? Authority(IConfiguration c)
    {
        var raw = c[AuthoritySetting]?.Trim();
        if (string.IsNullOrEmpty(raw) || !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
            return null;
        return NormalizeIssuer(raw);
    }

    public static string NormalizeIssuer(string issuer) => issuer.Trim().TrimEnd('/');

    public static string? ClientId(IConfiguration c) => c[ClientIdSetting]?.Trim() is { Length: > 0 } id ? id : null;
    private static string? ClientSecret(IConfiguration c) => c[ClientSecretSetting]?.Trim() is { Length: > 0 } s ? s : null;
    public static string DisplayName(IConfiguration c) => c[DisplayNameSetting]?.Trim() is { Length: > 0 } n ? n : DefaultDisplayName;

    // Required, no fallback to the sign-in client id (its id tokens carry that audience).
    public static string[] McpAudiences(IConfiguration c) => SplitList(c[McpAudiencesSetting]);

    internal static string[] SplitList(string? list) =>
        (list ?? "").Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static string? McpAllowedClient(IConfiguration c) => c[McpAllowedClientSetting]?.Trim() is { Length: > 0 } id ? id : null;

    /// <summary>The scope an MCP token must carry; null (set to empty) skips the check.</summary>
    public static string? McpRequiredScope(IConfiguration c)
    {
        var raw = c[McpRequiredScopeSetting];
        if (raw == null) return DefaultMcpScope;
        return raw.Trim() is { Length: > 0 } s ? s : null;
    }

    /// <summary>Refuses to start with OIDC sign-in or MCP OIDC tokens turned on but not configured.</summary>
    public static void ValidateConfiguration(IConfiguration c)
    {
        var problems = new List<string>();
        if (LoginEnabled(c) || McpEnabled(c) || Payments.PaymentsApiOptions.Enabled(c))
        {
            if (Authority(c) == null) problems.Add($"{AuthoritySetting} (the issuer URL) is required");
            else if (Authority(c)!.Length > ExternalLogin.MaxKeyLength) problems.Add($"{AuthoritySetting} must be at most {ExternalLogin.MaxKeyLength} characters");
        }
        if (LoginEnabled(c))
        {
            if (ClientId(c) == null) problems.Add($"{ClientIdSetting} is required for OIDC sign-in");
            if (ClientSecret(c) == null) problems.Add($"{ClientSecretSetting} is required for OIDC sign-in");
        }
        if (McpEnabled(c))
        {
            if (McpAllowedClient(c) == null) problems.Add($"{McpAllowedClientSetting} is required for MCP OIDC tokens");
            if (McpAudiences(c).Length == 0) problems.Add($"{McpAudiencesSetting} is required for MCP OIDC tokens");
        }
        problems.AddRange(Payments.PaymentsApiOptions.Problems(c));
        if (!LocalLoginEnabled(c) && !LoginEnabled(c))
            problems.Add($"{LocalLoginSetting}=false requires {EnabledSetting}=true (otherwise nobody could sign in)");
        foreach (var link in c.GetSection(LinksSection).GetChildren())
            if (string.IsNullOrWhiteSpace(link.Key) || link.Key.Trim().Length > ExternalLogin.MaxKeyLength || string.IsNullOrWhiteSpace(link.Value))
                problems.Add($"{LinksSection}: '{link.Key}' must be a subject (sub) mapped to a user name");
        if (problems.Count > 0)
            throw new InvalidOperationException("OIDC sign-in configuration: " + string.Join("; ", problems) + ".");
    }

    /// <summary>Registers the OpenID Connect sign-in, the MCP JWT bearer scheme and the MCP scheme selector.</summary>
    public static AuthenticationBuilder AddOidcSignIn(this AuthenticationBuilder auth)
    {
        auth.AddOpenIdConnect(Scheme, o =>
        {
            o.SignInScheme = IdentityConstants.ExternalScheme;
            o.CallbackPath = CallbackPath;
            o.ResponseType = OpenIdConnectResponseType.Code;
            o.UsePkce = true;
            // The code comes back as a GET (works with the Lax correlation/nonce cookies; no cross-site POST).
            o.ResponseMode = OpenIdConnectResponseMode.Query;
            o.Scope.Clear();
            o.Scope.Add("openid");
            o.Scope.Add("profile");
            o.MapInboundClaims = false;
            o.SaveTokens = false;
            o.GetClaimsFromUserInfoEndpoint = false;
            o.Events.OnRemoteFailure = ctx =>
            {
                ctx.Response.Redirect($"/Account/Login?{OutcomeQuery}=failed");
                ctx.HandleResponse();
                return Task.CompletedTask;
            };
        });
        auth.Services.AddOptions<OpenIdConnectOptions>(Scheme).Configure<IConfiguration>((o, c) =>
        {
            var issuer = Authority(c) ?? "https://invalid.invalid";
            o.Authority = issuer;
            o.ClientId = ClientId(c) ?? "not-configured";
            o.ClientSecret = ClientSecret(c);
            o.TokenValidationParameters.ValidIssuers = [issuer, issuer + "/"];
        });

        AddAccessTokens(auth, new TokenApi(McpJwtScheme, "MCP", "OpenBudget.McpAuth", McpAudiences,
            c => Payments.PaymentsApiOptions.Enabled(c) ? Payments.PaymentsApiOptions.Audiences(c) : [], McpRequiredScope, McpAllowedClient, WriteMcpErrorAsync));
        AddAccessTokens(auth, new TokenApi(PaymentsJwtScheme, "Payments", "OpenBudget.PaymentsAuth", Payments.PaymentsApiOptions.Audiences, McpAudiences,
            Payments.PaymentsApiOptions.RequiredScope, Payments.PaymentsApiOptions.AllowedClient, Api.PaymentsApiEndpoints.WriteErrorAsync));

        auth.AddPolicyScheme(McpBearerScheme, null, o => o.ForwardDefaultSelector = ctx =>
        {
            var header = ctx.Request.Headers.Authorization.ToString();
            var isApiToken = header.StartsWith("Bearer " + Services.ApiTokenService.TokenPrefix, StringComparison.OrdinalIgnoreCase);
            return !isApiToken && McpEnabled(ctx.RequestServices.GetRequiredService<IConfiguration>())
                ? McpJwtScheme
                : ApiTokenAuthenticationHandler.SchemeName;
        });
        return auth;
    }

    /// <summary>
    /// An API that takes access tokens: its audiences, the other API's audiences (never accepted, not even beside its
    /// own), the required scope (null: none) and client, and how it writes an error (status, code, message).
    /// </summary>
    private sealed record TokenApi(
        string BearerScheme, string Name, string LogCategory, Func<IConfiguration, string[]> Audiences, Func<IConfiguration, string[]> OtherAudiences,
        Func<IConfiguration, string?> Scope, Func<IConfiguration, string?> Client, Func<HttpContext, int, string, string, Task> WriteErrorAsync);

    private static void AddAccessTokens(AuthenticationBuilder auth, TokenApi api)
    {
        auth.AddJwtBearer(api.BearerScheme, o =>
        {
            o.MapInboundClaims = false;
            o.IncludeErrorDetails = false;
            o.Events = new JwtBearerEvents
            {
                // obk_ tokens belong to the API-token handler (the selector never sends them here; belt and braces).
                OnMessageReceived = ctx =>
                {
                    if (ctx.Request.Headers.Authorization.ToString() is var h && h.Contains(" " + Services.ApiTokenService.TokenPrefix, StringComparison.Ordinal))
                        ctx.NoResult();
                    return Task.CompletedTask;
                },
                OnTokenValidated = ctx => ValidateAccessTokenAsync(ctx, api),
                OnAuthenticationFailed = ctx =>
                {
                    ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(api.LogCategory)
                        .LogInformation("{Api} OIDC token rejected ({Kind})", api.Name, ctx.Exception.GetType().Name);
                    return Task.CompletedTask;
                },
                OnChallenge = async ctx =>
                {
                    ctx.HandleResponse();
                    await WriteChallengeAsync(ctx.HttpContext, api);
                },
            };
        });
        auth.Services.AddOptions<JwtBearerOptions>(api.BearerScheme).Configure<IConfiguration>((o, c) =>
        {
            var issuer = Authority(c) ?? "https://invalid.invalid";
            o.Authority = issuer;
            o.TokenValidationParameters.ValidIssuers = [issuer, issuer + "/"];
            o.TokenValidationParameters.ValidAudiences = api.Audiences(c);
            o.TokenValidationParameters.ClockSkew = TimeSpan.FromMinutes(2);
        });
    }

    /// <summary>A validated access token: not meant for the other API, the required scope, the allowed client, a linked user.</summary>
    private static async Task ValidateAccessTokenAsync(Microsoft.AspNetCore.Authentication.JwtBearer.TokenValidatedContext ctx, TokenApi api)
    {
        var config = ctx.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var log = ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(api.LogCategory);
        var principal = ctx.Principal!;
        string? Claim(string type) => principal.FindFirst(type)?.Value;

        void Forbid(string code, string message)
        {
            log.LogInformation("{Api} OIDC token refused: {Code}", api.Name, code);
            ctx.HttpContext.Items[ForbiddenItem] = (code, message);
            ctx.Fail(code);
        }

        // An id token (it carries a nonce) is never an access token, whatever its audience.
        if (Claim("nonce") != null)
        {
            ctx.Fail("id_token");
            return;
        }
        if (principal.FindAll("aud").Any(a => api.OtherAudiences(config).Contains(a.Value, StringComparer.Ordinal)))
        {
            ctx.Fail("other_api");
            return;
        }
        if (api.Scope(config) is { } required)
        {
            var scopes = principal.FindAll("scope").Concat(principal.FindAll("scp"))
                .SelectMany(s => s.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (!scopes.Contains(required, StringComparer.Ordinal))
            {
                Forbid("insufficient_scope", $"The token lacks the '{required}' scope.");
                return;
            }
        }
        var client = Claim("azp") ?? Claim("client_id");
        if (!string.Equals(client, api.Client(config), StringComparison.Ordinal))
        {
            Forbid("client_not_allowed", "The token was not issued to the allowed client.");
            return;
        }
        var userId = await FindLinkedUserAsync(ctx.HttpContext.RequestServices.GetRequiredService<SystemDbContextFactory>(),
            Claim("iss"), Claim("sub"), ctx.HttpContext.RequestAborted);
        if (userId == null)
        {
            Forbid("user_not_linked", "This account is not linked to an OpenBudget user.");
            return;
        }
        log.LogInformation("{Api} request authenticated via OIDC access token", api.Name);
        ctx.Principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId), new Claim(ApiTokenAuthenticationHandler.MethodClaim, "oidc")], api.BearerScheme));
    }

    private static Task WriteChallengeAsync(HttpContext http, TokenApi api)
    {
        if (http.Items[ForbiddenItem] is ValueTuple<string, string>(var code, var message))
            return api.WriteErrorAsync(http, StatusCodes.Status403Forbidden, code, message);
        http.Response.Headers.WWWAuthenticate = "Bearer";
        return api.WriteErrorAsync(http, StatusCodes.Status401Unauthorized, "unauthorized", "A valid token is required.");
    }

    private static Task WriteMcpErrorAsync(HttpContext http, int status, string code, string message)
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(new { error = code, message }, JsonSerializerOptions.Web, http.RequestAborted);
    }

    /// <summary>The user a provider account (issuer, sub) is linked to, if that user still exists and isn't locked out.</summary>
    public static async Task<string?> FindLinkedUserAsync(SystemDbContextFactory system, string? issuer, string? subject, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrEmpty(subject)) return null;
        var iss = NormalizeIssuer(issuer);
        await using var db = await system.CreateDbContextAsync(ct);
        var user = await db.ExternalLogins.AsNoTracking()
            .Where(l => l.Provider == ExternalLogin.OidcProvider && l.TenantId == iss && l.ObjectId == subject)
            .Join(db.Users, l => l.OwnerUserId, u => u.Id, (l, u) => new { u.Id, u.LockoutEnd })
            .FirstOrDefaultAsync(ct);
        if (user == null || (user.LockoutEnd is { } end && end > DateTimeOffset.UtcNow)) return null;
        return user.Id;
    }

    /// <summary>
    /// Applies <c>Auth:Oidc:Links</c> (sub → user name, at the configured issuer): adds the missing links, leaves existing
    /// ones, never moves a link from one user to another. Idempotent; runs at startup.
    /// </summary>
    public static async Task SeedLinksAsync(IServiceProvider services, CancellationToken ct = default)
    {
        var config = services.GetRequiredService<IConfiguration>();
        var links = config.GetSection(LinksSection).GetChildren().ToList();
        if (links.Count == 0) return;
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger("OpenBudget.OidcSignIn");
        if (Authority(config) is not { } issuer)
        {
            log.LogWarning("{Section} is set but no {Authority} is configured; links not applied", LinksSection, AuthoritySetting);
            return;
        }
        await using var db = await services.GetRequiredService<SystemDbContextFactory>().CreateDbContextAsync(ct);
        foreach (var link in links)
        {
            var sub = link.Key.Trim();
            if (sub.Length == 0 || string.IsNullOrWhiteSpace(link.Value)) continue;
            var normalized = link.Value.Trim().ToUpperInvariant();
            var userId = await db.Users.Where(u => u.NormalizedUserName == normalized).Select(u => u.Id).FirstOrDefaultAsync(ct);
            if (userId == null)
            {
                log.LogWarning("OIDC link for subject {Subject}: user '{User}' does not exist", sub, link.Value.Trim());
                continue;
            }
            var existing = await db.ExternalLogins.FirstOrDefaultAsync(
                l => l.Provider == ExternalLogin.OidcProvider && l.TenantId == issuer && l.ObjectId == sub, ct);
            if (existing != null)
            {
                if (existing.OwnerUserId != userId)
                    log.LogWarning("OIDC link for subject {Subject} belongs to another user; left unchanged", sub);
                continue;
            }
            db.ExternalLogins.Add(new ExternalLogin { OwnerUserId = userId, TenantId = issuer, ObjectId = sub, DisplayName = "(configured)" });
            log.LogInformation("OIDC link for subject {Subject} added from configuration", sub);
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The sign-in and link endpoints (the account page unlinks).</summary>
    public static void MapOidcSignInEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(LoginPath, (HttpContext http, IConfiguration config, string? returnUrl) =>
        {
            if (!LoginEnabled(config)) return Results.NotFound();
            var props = new AuthenticationProperties { RedirectUri = CompletePath };
            props.Items["mode"] = "login";
            if (IsLocal(returnUrl)) props.Items["returnUrl"] = returnUrl;
            return Results.Challenge(props, [Scheme]);
        }).AllowAnonymous();

        app.MapGet(LinkPath, (HttpContext http, IConfiguration config) =>
        {
            if (!LoginEnabled(config) || http.User.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } userId) return Results.NotFound();
            var props = new AuthenticationProperties { RedirectUri = CompletePath };
            props.Items["mode"] = "link";
            props.Items["user"] = userId;
            return Results.Challenge(props, [Scheme]);
        });

        app.MapGet(CompletePath, async (HttpContext http, IConfiguration config, SystemDbContextFactory system,
            SignInManager<AppUser> signIn, CancellationToken ct) =>
        {
            if (!LoginEnabled(config)) return Results.NotFound();
            var external = await http.AuthenticateAsync(IdentityConstants.ExternalScheme);
            await http.SignOutAsync(IdentityConstants.ExternalScheme);
            var failed = $"/Account/Login?{OutcomeQuery}=failed";
            if (!external.Succeeded || external.Principal is not { } p) return Results.Redirect(failed);
            var issuer = Authority(config);
            // The handler validated the id token's issuer; it is kept as the claims' Issuer (the "iss" claim itself is removed).
            var subClaim = p.FindFirst("sub");
            var sub = subClaim?.Value;
            var iss = subClaim?.Issuer;
            if (issuer == null || iss == null || NormalizeIssuer(iss) != issuer || string.IsNullOrEmpty(sub) || sub.Length > ExternalLogin.MaxKeyLength)
                return Results.Redirect(failed);
            var mode = external.Properties?.Items.TryGetValue("mode", out var m) == true ? m : "login";

            if (mode == "link")
            {
                var current = await http.AuthenticateAsync(IdentityConstants.ApplicationScheme);
                var userId = current.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                if (userId == null || Item(external.Properties, "user") != userId)
                    return Results.Redirect("/Account/Login");
                await using var db = await system.CreateDbContextAsync(ct);
                var existing = await db.ExternalLogins.FirstOrDefaultAsync(
                    l => l.Provider == ExternalLogin.OidcProvider && l.TenantId == issuer && l.ObjectId == sub, ct);
                if (existing != null)
                    return Results.Redirect(existing.OwnerUserId == userId ? $"/Account?{OutcomeQuery}=linked" : $"/Account?{OutcomeQuery}=taken");
                db.ExternalLogins.Add(new ExternalLogin
                {
                    OwnerUserId = userId,
                    TenantId = issuer,
                    ObjectId = sub,
                    DisplayName = p.FindFirstValue("preferred_username") ?? p.FindFirstValue("email") ?? p.FindFirstValue("name"),
                });
                await db.SaveChangesAsync(ct);
                return Results.Redirect($"/Account?{OutcomeQuery}=linked");
            }

            var linked = await FindLinkedUserAsync(system, issuer, sub, ct);
            if (linked == null) return Results.Redirect($"/Account/Login?{OutcomeQuery}=not_linked");
            var user = await signIn.UserManager.FindByIdAsync(linked);
            if (user == null) return Results.Redirect($"/Account/Login?{OutcomeQuery}=not_linked");
            await signIn.SignInAsync(user, isPersistent: true, authenticationMethod: Scheme);
            var back = Item(external.Properties, "returnUrl");
            return Results.Redirect(IsLocal(back) ? back! : "/");
        }).AllowAnonymous();
    }

    private static string? Item(AuthenticationProperties? props, string key) =>
        props != null && props.Items.TryGetValue(key, out var v) ? v : null;

    private static bool IsLocal(string? url) =>
        !string.IsNullOrEmpty(url) && url[0] == '/' && (url.Length == 1 || (url[1] != '/' && url[1] != '\\'));
}
