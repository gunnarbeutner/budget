using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace OpenBudget.Models;

/// <summary>
/// A file on Seafile that OpenBudget reads server-side with its service account, identified by library (repo) id and
/// path in the library. The file is a PortfolioPerformance file whose data it updates for its owner. Strictly personal:
/// only the owner can see or change it (query filter and write guard in <see cref="Services.BudgetDbContext"/>).
/// </summary>
[Table("cloud_file_links")]
public class CloudFileLink
{
    [Key]
    public int Id { get; set; }

    [Required]
    [MaxLength(450)]
    public string OwnerUserId { get; set; } = string.Empty;

    /// <summary>The Seafile library (repo) id.</summary>
    [Required]
    [MaxLength(64)]
    public string RepoId { get; set; } = string.Empty;

    /// <summary>The file's path in the library, starting with "/".</summary>
    [Required]
    [MaxLength(1000)]
    public string Path { get; set; } = string.Empty;

    /// <summary>Path shown to the user when the file was picked (informational; library id and path are authoritative).</summary>
    [MaxLength(1000)]
    public string DisplayPath { get; set; } = string.Empty;

    /// <summary>Content tag (Seafile file id) of the last processed version; an unchanged tag skips the download.</summary>
    [MaxLength(200)]
    public string? LastCTag { get; set; }

    [MaxLength(200)]
    public string? LastETag { get; set; }

    public DateTime? RemoteModifiedAt { get; set; }

    public DateTime? LastCheckedAt { get; set; }

    public DateTime? LastImportedAt { get; set; }

    [MaxLength(1000)]
    public string? LastError { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
