using OpenBudget.Connectors;
using Microsoft.EntityFrameworkCore;
using OpenBudget.Connectors.FakeBank;
using OpenBudget.Connectors.Sync;
using Xunit;

namespace OpenBudget.Tests.Connectors;

/// <summary>How far back a sync compares an account's bookings.</summary>
public sealed class SyncWindowTests
{
    [Fact]
    public async Task Bookings_that_miss_the_banks_balance_are_compared_again_from_the_floor()
    {
        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice);
        await w.SyncAsync(BankWorld.Alice, id, new SyncRequest(id, false, false));
        await w.LinkAllAsync(BankWorld.Alice, id);
        await w.SyncAsync(BankWorld.Alice, id, new SyncRequest(id, true, false));
        var accountId = (await w.RemoteAsync(BankWorld.Alice, id, FakeBankConnector.GiroId)).LinkedAccountId!.Value;

        await using var db = await w.T.System.CreateDbContextAsync();
        var account = await db.Accounts.SingleAsync(a => a.Id == accountId);
        var link = await db.BankLoginAccounts.SingleAsync(l => l.LinkedAccountId == accountId);
        var newest = await db.Transactions.Where(t => t.AccountId == accountId && t.Booked).MaxAsync(t => t.Timestamp);
        var newestDay = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(newest).UtcDateTime);
        link.SyncFloorUtc = newestDay.AddDays(-60).ToDateTime(TimeOnly.MinValue);
        // A split booking with an unsplit remainder: the parts and the remainder each count.
        var parentId = OpenBudget.Services.RowIds.Namespace(BankWorld.SourceAlice, 9100);
        db.Transactions.Add(new OpenBudget.Models.Transaction { Id = parentId, OwnerUserId = BankWorld.Alice, AccountId = accountId, Amount = -500, Booked = true, Timestamp = newest - (30 * 86400), Splitted = OpenBudget.Models.SplitState.Remainder, Name = "Example Split" });
        db.Transactions.Add(new OpenBudget.Models.Transaction { Id = parentId + 1, OwnerUserId = BankWorld.Alice, AccountId = accountId, Amount = -1000, Booked = true, Timestamp = newest - (30 * 86400), Splitted = OpenBudget.Models.SplitState.Child, SplitParentId = parentId, Name = "Example Split" });
        db.Transactions.Add(new OpenBudget.Models.Transaction { Id = parentId + 2, OwnerUserId = BankWorld.Alice, AccountId = accountId, Amount = -2000, Booked = true, Timestamp = newest - (30 * 86400), Splitted = OpenBudget.Models.SplitState.Child, SplitParentId = parentId, Name = "Example Split" });
        await db.SaveChangesAsync();
        var booked = await db.Transactions.Where(t => t.AccountId == accountId && t.Booked && t.Splitted != OpenBudget.Models.SplitState.Parent).SumAsync(t => t.Amount);
        account.InitialBalance = (long)Math.Round(account.CurrentBalance!.Value * 100m) - booked;

        Assert.Equal(newestDay.AddDays(-7), await BankSyncRunner.ComputeSinceAsync(db, link, account, CancellationToken.None));

        account.InitialBalance -= 1234;
        Assert.Equal(newestDay.AddDays(-60), await BankSyncRunner.ComputeSinceAsync(db, link, account, CancellationToken.None));
    }
    [Fact]
    public async Task The_sync_history_holds_the_recent_bookings_and_reaches_back_to_the_newest_one()
    {
        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice);
        await w.SyncAsync(BankWorld.Alice, id, new SyncRequest(id, false, false));
        await w.LinkAllAsync(BankWorld.Alice, id);
        await w.SyncAsync(BankWorld.Alice, id, new SyncRequest(id, true, false));

        await using var db = await w.T.System.CreateDbContextAsync();
        var login = await db.BankLogins.Include(l => l.Accounts).SingleAsync(l => l.Id == id);
        var accountIds = login.Accounts.Where(a => a.LinkedAccountId != null).Select(a => a.LinkedAccountId!.Value).ToList();
        var accountId = accountIds[0];
        await db.Transactions.Where(t => accountIds.Contains(t.AccountId!.Value)).ExecuteDeleteAsync();
        var day = new DateOnly(2026, 3, 10);
        static long At(DateOnly d) => new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds() + 3600;
        var parentId = OpenBudget.Services.RowIds.Namespace(BankWorld.SourceAlice, 9200);
        db.Transactions.AddRange(
            new OpenBudget.Models.Transaction { Id = parentId, OwnerUserId = BankWorld.Alice, AccountId = accountId, Amount = -3000, SplitOriginalAmount = -3000, Booked = true, Timestamp = At(day), Splitted = OpenBudget.Models.SplitState.Parent, ExternalId = "id:PARENT" },
            new OpenBudget.Models.Transaction { Id = parentId + 1, OwnerUserId = BankWorld.Alice, AccountId = accountId, Amount = -1000, Booked = true, Timestamp = At(day), Splitted = OpenBudget.Models.SplitState.Child, SplitParentId = parentId },
            new OpenBudget.Models.Transaction { Id = parentId + 2, OwnerUserId = BankWorld.Alice, AccountId = accountId, Amount = -2000, Booked = true, Timestamp = At(day), Splitted = OpenBudget.Models.SplitState.Child, SplitParentId = parentId },
            new OpenBudget.Models.Transaction { Id = parentId + 3, OwnerUserId = BankWorld.Alice, AccountId = accountId, Amount = 3000, Booked = true, Timestamp = At(day), ExternalId = "id:FUNDING" },
            new OpenBudget.Models.Transaction { Id = parentId + 4, OwnerUserId = BankWorld.Alice, AccountId = accountId, Amount = -500, Booked = true, Timestamp = At(day.AddDays(-40)), ExternalId = "id:OLD" },
            new OpenBudget.Models.Transaction { Id = parentId + 5, OwnerUserId = BankWorld.Alice, AccountId = accountId, Amount = -700, Booked = false, Timestamp = At(day) });
        foreach (var link in login.Accounts) link.LastSuccessAt = day.AddDays(20).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        await db.SaveChangesAsync();

        var history = await BankSyncRunner.SyncHistoryAsync(db, login, login.ConnectorType, 3, CancellationToken.None);
        Assert.Equal(["FUNDING", "PARENT"], history.KnownTransactionIds.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Equal([new StoredBooking(day, -3000), new StoredBooking(day, 3000)], history.RecentBookings.OrderBy(b => b.Amount));
        Assert.Equal(1, history.PendingCount);
    }
}
