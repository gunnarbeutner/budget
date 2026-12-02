using Microsoft.EntityFrameworkCore;
using OpenBudget.Services;

namespace OpenBudget.Payments;

/// <summary>The project the payments API names for an account (<c>"project"</c> in <c>GET /accounts</c> and <c>GET /invoices</c>).</summary>
internal static class AccountProjects
{
    /// <summary>
    /// For each account, the name of a project the user sees it in: one shared between users first (such as WP), then
    /// the one with the lowest id. Accounts in no visible project are left out. <paramref name="db"/> is a system context.
    /// </summary>
    public static async Task<Dictionary<long, string>> NamesAsync(BudgetDbContext db, AccessScope scope, IReadOnlyCollection<long> accountIds, CancellationToken ct)
    {
        var visible = scope.VisibleProjectIds;
        if (accountIds.Count == 0 || visible.Length == 0) return [];
        var rows = await db.ProjectAccountAssignments.AsNoTracking()
            .Where(a => accountIds.Contains(a.AccountId) && visible.Contains(a.ProjectId))
            .Select(a => new { a.AccountId, a.ProjectId, a.Project.Name, a.Project.OwnerUserId, Shared = a.Project.Shares.Any() })
            .ToListAsync(ct);
        return rows.GroupBy(r => r.AccountId).ToDictionary(g => g.Key, g => g
            .OrderBy(r => r.Shared || r.OwnerUserId != scope.UserId ? 0 : 1).ThenBy(r => r.ProjectId).First().Name);
    }
}
