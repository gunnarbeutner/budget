using Microsoft.EntityFrameworkCore;

namespace OpenBudget.Services;

/// <summary>
/// Which of an owner's projects a booking belongs to.
///
/// Project category assignments hold category-group ids (never category ids). A booking's candidates are the owner's
/// projects its account is assigned to. Among them, the booking belongs to the project assigned the nearest group above
/// its category: walking up from the category's group, the first group assigned to a candidate wins, so a property's
/// group (nested under the owner's whole tree) beats the tree's root. When several candidates are assigned that same
/// group, or none matches (no category, or a category outside all of them), the first candidate by the projects' order,
/// then id, is taken. A booking on an account of none of the owner's projects has no project.
/// </summary>
public sealed class BookingProjects
{
    private readonly Dictionary<long, List<int>> _byAccount;
    private readonly Dictionary<long, HashSet<int>> _byGroup;
    private readonly Dictionary<long, long?> _parentOf;
    private readonly Dictionary<long, long?> _groupOf;

    public BookingProjects(
        IEnumerable<(long AccountId, int ProjectId, int SortOrder)> accounts,
        IEnumerable<(int ProjectId, long GroupId)> assignments,
        IReadOnlyDictionary<long, long?> parentOfGroup,
        IReadOnlyDictionary<long, long?> groupOfCategory)
    {
        _byAccount = accounts.GroupBy(a => a.AccountId).ToDictionary(g => g.Key,
            g => g.OrderBy(a => a.SortOrder).ThenBy(a => a.ProjectId).Select(a => a.ProjectId).Distinct().ToList());
        _byGroup = assignments.GroupBy(a => a.GroupId).ToDictionary(g => g.Key, g => g.Select(a => a.ProjectId).ToHashSet());
        _parentOf = new Dictionary<long, long?>(parentOfGroup);
        _groupOf = new Dictionary<long, long?>(groupOfCategory);
    }

    /// <summary>The owner's projects and categories.</summary>
    public static async Task<BookingProjects> LoadAsync(BudgetDbContext db, string ownerUserId, CancellationToken ct)
    {
        var accounts = (await db.ProjectAccountAssignments.AsNoTracking().Where(a => a.Project.OwnerUserId == ownerUserId)
            .Select(a => new { a.AccountId, a.ProjectId, a.Project.SortOrder }).ToListAsync(ct))
            .Select(a => (a.AccountId, a.ProjectId, a.SortOrder)).ToList();
        var projectIds = accounts.Select(a => a.ProjectId).Distinct().ToList();
        var assignments = (await db.ProjectCategoryAssignments.AsNoTracking().Where(a => projectIds.Contains(a.ProjectId))
            .Select(a => new { a.ProjectId, a.CategoryId }).ToListAsync(ct)).Select(a => (a.ProjectId, a.CategoryId)).ToList();
        var parents = await db.CategoryGroups.AsNoTracking().Where(g => g.OwnerUserId == ownerUserId)
            .Select(g => new { g.Id, g.ParentGroupId }).ToDictionaryAsync(g => g.Id, g => g.ParentGroupId, ct);
        var groups = await db.Categories.AsNoTracking().Where(c => c.OwnerUserId == ownerUserId)
            .Select(c => new { c.Id, c.GroupId }).ToDictionaryAsync(c => c.Id, c => c.GroupId, ct);
        return new BookingProjects(accounts, assignments, parents, groups);
    }

    /// <summary>The projects the account is assigned to, in the projects' order.</summary>
    public IReadOnlyList<int> ProjectsOf(long accountId) => _byAccount.TryGetValue(accountId, out var l) ? l : [];

    /// <summary>The project of a booking on <paramref name="accountId"/> in <paramref name="categoryId"/> (see the class remarks), or null.</summary>
    public int? Resolve(long? accountId, long? categoryId)
    {
        if (accountId is not { } account || !_byAccount.TryGetValue(account, out var candidates) || candidates.Count == 0) return null;
        if (candidates.Count > 1 && categoryId is { } category)
        {
            var seen = new HashSet<long>();
            for (var g = _groupOf.GetValueOrDefault(category); g is { } gid && seen.Add(gid); g = _parentOf.GetValueOrDefault(gid))
                if (_byGroup.TryGetValue(gid, out var assigned) && candidates.FirstOrDefault(assigned.Contains) is var hit and > 0)
                    return hit;
        }
        return candidates[0];
    }

    /// <summary>Whether the category lies under a group assigned to the project.</summary>
    public bool Contains(int projectId, long categoryId)
    {
        var seen = new HashSet<long>();
        for (var g = _groupOf.GetValueOrDefault(categoryId); g is { } gid && seen.Add(gid); g = _parentOf.GetValueOrDefault(gid))
            if (_byGroup.TryGetValue(gid, out var assigned) && assigned.Contains(projectId)) return true;
        return false;
    }
}
