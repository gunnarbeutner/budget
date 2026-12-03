using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace OpenBudget.Models;

/// <summary>
/// Assigns a category group (with everything under it) to a project; <see cref="CategoryId"/> holds the group's id,
/// never a category's. Budget amounts live on the Budget / MonthlyBudgetEntry models — this record only expresses
/// membership. A booking's project among several: <see cref="OpenBudget.Services.BookingProjects"/>.
/// </summary>
[Table("project_category_assignments")]
public class ProjectCategoryAssignment
{
    [Key]
    public int Id { get; set; }

    public int ProjectId { get; set; }

    /// <summary>The assigned category group's id.</summary>
    public long CategoryId { get; set; }

    // Navigation properties
    public Project Project { get; set; } = null!;
}
