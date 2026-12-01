using System.Globalization;
using OpenBudget.Auth;

namespace OpenBudget.Payments;

/// <summary>The settings of the payments API (docs/payments-api.md).</summary>
public static class PaymentsApiOptions
{
    public const string EnabledSetting = "PaymentsApi:Enabled";
    public const string AudiencesSetting = "PaymentsApi:Oidc:Audiences";
    public const string RequiredScopeSetting = "PaymentsApi:Oidc:RequiredScope";
    public const string AllowedClientSetting = "PaymentsApi:AllowedClientId";
    public const string MaxAmountSetting = "PaymentsApi:MaxAmount";
    public const string PublicUrlSetting = "PaymentsApi:PublicUrl";
    public const string DefaultScope = "payments.create";
    private const string DefaultMaxAmount = "1000.00";

    public static bool Enabled(IConfiguration c) => c.GetValue<bool>(EnabledSetting);

    public static string[] Audiences(IConfiguration c) => OidcSignIn.SplitList(c[AudiencesSetting]);

    /// <summary>The scope every token needs. An empty setting doesn't turn the check off: the app refuses to start.</summary>
    public static string RequiredScope(IConfiguration c) => (c[RequiredScopeSetting] ?? DefaultScope).Trim();

    public static string? AllowedClient(IConfiguration c) => c[AllowedClientSetting]?.Trim() is { Length: > 0 } id ? id : null;

    public static decimal? MaxAmount(IConfiguration c) =>
        decimal.TryParse(c[MaxAmountSetting] ?? DefaultMaxAmount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var max)
        && max > 0 && decimal.Round(max, 2) == max ? max : null;

    /// <summary>OpenBudget's own address, e.g. https://budget.example.org (without a slash at the end), or null.</summary>
    public static string? PublicAddress(IConfiguration c) =>
        Uri.TryCreate(c[PublicUrlSetting]?.Trim(), UriKind.Absolute, out var url) && url.Query.Length == 0 && url.Fragment.Length == 0
        && (url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback))
            ? url.AbsoluteUri.TrimEnd('/')
            : null;

    /// <summary>What is missing or wrong while the API is on.</summary>
    public static IEnumerable<string> Problems(IConfiguration c)
    {
        if (!Enabled(c)) yield break;
        var audiences = Audiences(c);
        if (audiences.Length == 0) yield return $"{AudiencesSetting} is required for the payments API";
        if (audiences.Intersect(OidcSignIn.McpAudiences(c), StringComparer.OrdinalIgnoreCase).Any())
            yield return $"{AudiencesSetting} and {OidcSignIn.McpAudiencesSetting} must not share an audience";
        if (RequiredScope(c).Length == 0) yield return $"{RequiredScopeSetting} can't be empty";
        if (AllowedClient(c) == null) yield return $"{AllowedClientSetting} is required for the payments API";
        if (PublicAddress(c) == null) yield return $"{PublicUrlSetting} (OpenBudget's https address) is required for the payments API";
        if (MaxAmount(c) == null) yield return $"{MaxAmountSetting} must be an amount above zero, such as {DefaultMaxAmount}";
    }
}
