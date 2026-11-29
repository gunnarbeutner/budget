using OpenBudget.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using OpenBudget.Models;

namespace OpenBudget.AccountPages;

[AllowAnonymous]
public class LoginModel : PageModel
{
    private readonly SignInManager<AppUser> _signIn;
    private readonly UserManager<AppUser> _users;
    private readonly IStringLocalizer<LoginModel> _l;
    private readonly ILogger<LoginModel> _logger;
    private readonly SystemDbContextFactory _db;

    public LoginModel(SignInManager<AppUser> signIn, UserManager<AppUser> users, IStringLocalizer<LoginModel> l, ILogger<LoginModel> logger,
        SystemDbContextFactory db)
    {
        _signIn = signIn;
        _users = users;
        _l = l;
        _logger = logger;
        _db = db;
    }

    // A string, not a Uri: it round-trips through a form field and is validated by Url.IsLocalUrl.
#pragma warning disable CA1056
    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }
#pragma warning restore CA1056

    [BindProperty]
    public string? UserName { get; set; }

    [BindProperty]
    public string? Password { get; set; }

    public string? Error { get; private set; }

    /// <summary>Whether single sign-on (OIDC) is offered.</summary>
    public bool SsoEnabled => OpenBudget.Auth.OidcSignIn.LoginEnabled(HttpContext.RequestServices.GetRequiredService<IConfiguration>());

    /// <summary>The provider's name on the button (Auth:Oidc:DisplayName).</summary>
    public string SsoDisplayName => OpenBudget.Auth.OidcSignIn.DisplayName(HttpContext.RequestServices.GetRequiredService<IConfiguration>());

    /// <summary>The outcome of a single sign-on that came back here (?sso=not_linked|failed).</summary>
    public string? SsoMessage => Request.Query[OpenBudget.Auth.OidcSignIn.OutcomeQuery].ToString() switch
    {
        "not_linked" => _l["Sso_NotLinked", SsoDisplayName].Value,
        "failed" => _l["Sso_Failed", SsoDisplayName].Value,
        _ => null,
    };

    /// <summary>Whether password and passkey sign-in are offered (Auth:LocalLogin:Enabled).</summary>
    public bool LocalLoginEnabled => OpenBudget.Auth.OidcSignIn.LocalLoginEnabled(HttpContext.RequestServices.GetRequiredService<IConfiguration>());

    /// <summary>With local sign-in off, every password and passkey handler is refused (not only hidden).</summary>
    public override async Task OnPageHandlerExecutionAsync(
        Microsoft.AspNetCore.Mvc.Filters.PageHandlerExecutingContext context, Microsoft.AspNetCore.Mvc.Filters.PageHandlerExecutionDelegate next)
    {
        if (!LocalLoginEnabled && !HttpMethods.IsGet(Request.Method))
        {
            context.Result = NotFound();
            return;
        }
        await next();
    }

    public IActionResult OnGet()
    {
        if (User.Identity?.IsAuthenticated == true) return LocalRedirect(SafeReturnUrl());
        // Single sign-on is the only way in: go there directly, unless the page has to show how a sign-in ended.
        if (!LocalLoginEnabled && SsoEnabled && string.IsNullOrEmpty(Request.Query[OpenBudget.Auth.OidcSignIn.OutcomeQuery]))
            return Redirect(OpenBudget.Auth.OidcSignIn.LoginPath + (string.IsNullOrEmpty(ReturnUrl) || !Url.IsLocalUrl(ReturnUrl) ? "" : "?returnUrl=" + Uri.EscapeDataString(ReturnUrl)));
        return Page();
    }

    /// <summary>Only local URLs are honoured as post-login destinations (no open redirect).</summary>
    private string SafeReturnUrl() =>
        !string.IsNullOrEmpty(ReturnUrl) && Url.IsLocalUrl(ReturnUrl) ? ReturnUrl : "/";

    /// <summary>
    /// Where a sign-in leads: the requested page, else Get started while the user has not finished it, else "/".
    /// </summary>
    private async Task<IActionResult> SignedInRedirectAsync(AppUser user)
    {
        await using var db = await _db.CreateDbContextAsync();
        var state = await db.UserDataStates.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == user.Id);
        return LocalRedirect(OnboardingState.IsFinished(state) ? SafeReturnUrl() : "/get-started");
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (string.IsNullOrWhiteSpace(UserName) || string.IsNullOrEmpty(Password))
        {
            Error = _l["Login_Invalid"].Value;
            return Page();
        }

        var user = await _users.FindByNameAsync(UserName.Trim());
        if (user == null)
        {
            // Burn comparable time so unknown names aren't distinguishable by latency.
            _users.PasswordHasher.HashPassword(new AppUser(), Password);
            Error = _l["Login_Invalid"].Value;
            return Page();
        }

        // Lockout after repeated failures (Identity defaults); always a persistent 30-day sliding session.
        var result = await _signIn.PasswordSignInAsync(user, Password, isPersistent: true, lockoutOnFailure: true);
        if (result.Succeeded) return await SignedInRedirectAsync(user);

        if (result.IsLockedOut)
        {
            _logger.LogWarning("User {User} is locked out after repeated failed logins.", user.UserName);
            Error = _l["Login_LockedOut"].Value;
        }
        else
        {
            Error = _l["Login_Invalid"].Value;
        }
        return Page();
    }

    /// <summary>Passkey assertion options for a username-less (discoverable credential) sign-in.</summary>
    public async Task<IActionResult> OnPostPasskeyOptionsAsync()
    {
        var optionsJson = await _signIn.MakePasskeyRequestOptionsAsync(user: null);
        return Content(optionsJson, "application/json");
    }

    public async Task<IActionResult> OnPostPasskeyLoginAsync(string? credentialJson)
    {
        if (string.IsNullOrEmpty(credentialJson))
        {
            Error = _l["Passkey_Failed"].Value;
            return Page();
        }

        // Verify the assertion ourselves (rather than PasskeySignInAsync) so a rejection is logged
        // with its reason; the sign-in steps below mirror what PasskeySignInAsync does.
        var assertion = await _signIn.PerformPasskeyAssertionAsync(credentialJson);
        if (!assertion.Succeeded)
        {
            _logger.LogWarning("Passkey sign-in rejected: {Reason}", assertion.Failure?.Message);
            Error = _l["Passkey_Failed"].Value;
            return Page();
        }

        var user = assertion.User;
        if (await _users.IsLockedOutAsync(user))
        {
            Error = _l["Login_LockedOut"].Value;
            return Page();
        }
        if (!await _signIn.CanSignInAsync(user))
        {
            _logger.LogWarning("Passkey sign-in for {User} refused: the account cannot sign in.", user.UserName);
            Error = _l["Passkey_Failed"].Value;
            return Page();
        }

        // Store the updated signature counter / flags before signing in.
        var updated = await _users.AddOrUpdatePasskeyAsync(user, assertion.Passkey);
        if (!updated.Succeeded)
        {
            _logger.LogWarning("Passkey sign-in for {User} failed to update the passkey: {Errors}",
                user.UserName, string.Join("; ", updated.Errors.Select(e => e.Description)));
            Error = _l["Passkey_Failed"].Value;
            return Page();
        }

        await _signIn.SignInAsync(user, isPersistent: true, authenticationMethod: "passkey");
        return await SignedInRedirectAsync(user);
    }
}
