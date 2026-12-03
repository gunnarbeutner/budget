using OpenBudget.Services;
using Xunit;

namespace OpenBudget.Tests.Services;

/// <summary>A booking's project: the project assigned the nearest group above its category, among its account's projects.</summary>
public sealed class BookingProjectsTests
{
    // Groups: 14 personal (root), 6 flat and 7 house under 14, 21 shared (root).
    // Categories: 7 dividends in 14 (same id as the house group), 100 repairs in 7, 101 rent in 6, 102 food in 14, 103 hobby in 21.
    private static readonly Dictionary<long, long?> Parents = new() { [14] = null, [6] = 14, [7] = 14, [21] = null };
    private static readonly Dictionary<long, long?> GroupOf = new() { [7] = 14, [100] = 7, [101] = 6, [102] = 14, [103] = 21 };
    private const int Personal = 2, Flat = 3, House = 4, Shared = 1;

    private static BookingProjects World(params (long Account, int Project, int Sort)[] accounts) =>
        new(accounts.Select(a => (a.Account, a.Project, a.Sort)),
            [(Personal, 14), (Flat, 6), (House, 7), (Shared, 21)], Parents, GroupOf);

    [Fact]
    public void The_nearest_assigned_group_wins_over_an_enclosing_one_earlier_in_order()
    {
        var r = World((1, Personal, 0), (1, House, 1), (1, Flat, 2));
        Assert.Equal(House, r.Resolve(1, 100));
        Assert.Equal(Flat, r.Resolve(1, 101));
        Assert.Equal(Personal, r.Resolve(1, 102));
    }

    [Fact]
    public void A_category_id_equal_to_a_group_id_is_not_taken_for_that_group()
    {
        var r = World((1, House, 0), (1, Personal, 1));
        Assert.Equal(Personal, r.Resolve(1, 7));
        Assert.False(r.Contains(House, 7));
        Assert.True(r.Contains(Personal, 7));
    }

    [Fact]
    public void Only_projects_of_the_bookings_account_count()
    {
        var r = World((1, Personal, 0), (2, House, 0));
        Assert.Equal(Personal, r.Resolve(1, 100));
        Assert.Equal(House, r.Resolve(2, 102));
        Assert.Null(r.Resolve(3, 100));
        Assert.Null(r.Resolve(null, 100));
    }

    [Fact]
    public void Without_a_match_or_a_category_the_first_project_by_order_is_taken()
    {
        var r = World((1, House, 5), (1, Flat, 1));
        Assert.Equal(Flat, r.Resolve(1, 103));
        Assert.Equal(Flat, r.Resolve(1, null));
    }

    [Fact]
    public void A_group_assigned_to_several_projects_goes_to_the_first_by_order()
    {
        var r = new BookingProjects([(1, 8, 2), (1, 9, 1)], [(8, 7), (9, 7)], Parents, GroupOf);
        Assert.Equal(9, r.Resolve(1, 100));
    }
}
