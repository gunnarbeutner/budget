using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace OpenBudget.Models;

/// <summary>
/// An OpenID Connect provider account (e.g. Pocket ID) linked to an OpenBudget user, identified by (issuer, sub). Single
/// sign-on and the MCP API's OIDC access tokens find the user only through such a link; there is no matching by e-mail
/// and no account is ever created from a sign-in. Linked by the user (Account page) or seeded by the operator
/// (<c>Auth:Oidc:Links</c>). The columns keep their original names: <see cref="TenantId"/> holds the issuer and
/// <see cref="ObjectId"/> the subject.
/// </summary>
[Table("external_logins")]
public class ExternalLogin
{
    /// <summary>The only provider that grants access (rows of the former provider were removed by a migration).</summary>
    public const string OidcProvider = "oidc";

    /// <summary>Longest issuer / subject that fits the columns.</summary>
    public const int MaxKeyLength = 64;

    [Key]
    public int Id { get; set; }

    [Required]
    [MaxLength(450)]
    public string OwnerUserId { get; set; } = string.Empty;

    [Required]
    [MaxLength(32)]
    public string Provider { get; set; } = OidcProvider;

    /// <summary>The issuer (iss) without trailing slash, e.g. https://id.beutner.name.</summary>
    [Required]
    [MaxLength(MaxKeyLength)]
    public string TenantId { get; set; } = string.Empty;

    /// <summary>The subject (sub) of the account at the issuer, an opaque string (Pocket ID: the user's UUID).</summary>
    [Required]
    [MaxLength(MaxKeyLength)]
    public string ObjectId { get; set; } = string.Empty;

    /// <summary>The account's name when it was linked (display only).</summary>
    [MaxLength(256)]
    public string? DisplayName { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
