using Microsoft.EntityFrameworkCore;
using OpenBudget.Connectors;
using OpenBudget.Connectors.FakeBank;
using OpenBudget.Connectors.Sync;
using OpenBudget.Models;
using OpenBudget.Services;
using Xunit;

namespace OpenBudget.Tests.Connectors;

/// <summary>Edits of pending bookings survive a sync: matching, split scaling and the round trip through the store.</summary>
public sealed class PendingCarryOverTests
{
    private const long Day = 86400;
    private static readonly long T0 = BankTransactionStore.ToTimestamp(new DateOnly(2026, 6, 1));

    private static PendingEdit Edit(long cents, string? name, long ts, string? bankRef = null) =>
        new(cents, ts, name, "EUR", bankRef, null, 7, true, null, false, []);

    private static CarryCandidate Cand(long cents, string? name, long ts, string? bankRef = null) => new(cents, ts, name, bankRef, null);

    [Fact]
    public void An_exact_booking_matches()
    {
        var m = PendingCarryOver.Match([Edit(-2500, "Example Market", T0)], [Cand(-999, "Other Shop", T0), Cand(-2500, "EXAMPLE MARKET", T0)]);
        Assert.Equal(1, m[0]);
    }

    [Fact]
    public void A_changed_amount_within_tolerance_matches_and_beyond_it_does_not()
    {
        Assert.Equal(0, PendingCarryOver.Match([Edit(-5000, "Example Fuel", T0)], [Cand(-5700, "Example Fuel Station", T0)])[0]);
        Assert.Null(PendingCarryOver.Match([Edit(-5000, "Example Fuel", T0)], [Cand(-5800, "Example Fuel", T0)])[0]);
        // Small amounts: up to 1.00 apart.
        Assert.Equal(0, PendingCarryOver.Match([Edit(-300, "Example Cafe", T0)], [Cand(-400, "Example Cafe", T0)])[0]);
        Assert.Null(PendingCarryOver.Match([Edit(-300, "Example Cafe", T0)], [Cand(300, "Example Cafe", T0)])[0]);
    }

    [Fact]
    public void A_shifted_date_matches_within_the_window()
    {
        Assert.Equal(0, PendingCarryOver.Match([Edit(-2500, "Example Market", T0)], [Cand(-2500, "Example Market", T0 + (7 * Day))])[0]);
        Assert.Equal(0, PendingCarryOver.Match([Edit(-2500, "Example Market", T0)], [Cand(-2500, "Example Market", T0 - (3 * Day))])[0]);
        Assert.Null(PendingCarryOver.Match([Edit(-2500, "Example Market", T0)], [Cand(-2500, "Example Market", T0 + (8 * Day))])[0]);
        Assert.Null(PendingCarryOver.Match([Edit(-2500, "Example Market", T0)], [Cand(-2500, "Example Market", T0 - (4 * Day))])[0]);
    }

    [Fact]
    public void A_reservation_dated_ahead_matches_from_three_days_before_the_sync_day()
    {
        // The bank dates the reservation at its expected booking, a week after the sync; the booking arrives earlier.
        var edit = Edit(-3500, "Example Salon City", T0 + (7 * Day));
        Assert.Equal(0, PendingCarryOver.Match([edit], [Cand(-3500, "VISA EXAMPLE SALON", T0 - (2 * Day))], today: T0)[0]);
        Assert.Equal(0, PendingCarryOver.Match([edit], [Cand(-3500, "VISA EXAMPLE SALON", T0 - (3 * Day))], today: T0)[0]);
        Assert.Null(PendingCarryOver.Match([edit], [Cand(-3500, "VISA EXAMPLE SALON", T0 - (4 * Day))], today: T0)[0]);
        Assert.Null(PendingCarryOver.Match([edit], [Cand(-3500, "VISA EXAMPLE SALON", T0 + (15 * Day))], today: T0)[0]);
        // Without the sync day the reservation's own date bounds the window.
        Assert.Null(PendingCarryOver.Match([edit], [Cand(-3500, "VISA EXAMPLE SALON", T0 - (2 * Day))])[0]);
    }

    [Fact]
    public void Two_similar_candidates_pair_up_closest_first_and_once_each()
    {
        var edits = new[] { Edit(-1000, "Example Kiosk", T0), Edit(-1200, "Example Kiosk", T0) };
        var cands = new[] { Cand(-1190, "Example Kiosk", T0 + Day), Cand(-1010, "Example Kiosk", T0 + Day), Cand(-1000, "Example Kiosk", T0 + (5 * Day)) };
        var m = PendingCarryOver.Match(edits, cands);
        Assert.Equal(2, m[0]); // exact amount wins over the closer date
        Assert.Equal(0, m[1]);
    }

    [Fact]
    public void A_bank_reference_wins_over_a_closer_amount()
    {
        var m = PendingCarryOver.Match([Edit(-1000, "Example Kiosk", T0, "REF-1")], [Cand(-1000, "Example Kiosk", T0), Cand(-1100, "Changed Name", T0, "REF-1")]);
        Assert.Equal(1, m[0]);
    }

    [Fact]
    public void A_reference_several_bookings_share_does_not_pair_them()
    {
        // A placeholder reference on every reservation: amount and payee decide instead.
        var m = PendingCarryOver.Match(
            [Edit(-1935, "Example Shop", T0, "REF-0"), Edit(-1900, "Example Cafe", T0, "REF-0")],
            [Cand(-1900, "Example Cafe", T0, "REF-0"), Cand(-1935, "Example Shop", T0, "REF-1")]);
        Assert.Equal(1, m[0]);
        Assert.Equal(0, m[1]);
    }

    [Fact]
    public void A_cancelled_reservation_matches_nothing()
    {
        var m = PendingCarryOver.Match([Edit(-2500, "Corner Market", T0)], [Cand(-2500, "Sunrise Bakery", T0)]);
        Assert.Null(m[0]);
    }

    [Fact]
    public void Payees_are_alike_only_by_a_telling_word()
    {
        Assert.False(PendingCarryOver.SimilarPayee("Müller GmbH", "Schmidt GmbH"));
        Assert.False(PendingCarryOver.SimilarPayee("Corner Shop 4711", "Sunrise Shop 4711"));
        Assert.True(PendingCarryOver.SimilarPayee("REWE Markt 123", "REWE SAGT DANKE"));
        Assert.True(PendingCarryOver.SimilarPayee("Example Fuel", "EXAMPLE FUEL"));
    }

    [Fact]
    public void Split_parts_scale_with_the_remainder_on_the_largest_part()
    {
        Assert.Equal(new long[] { -2000, -1000 }, PendingCarryOver.Scale([-2000, -1000], -3000));
        Assert.Equal(new long[] { -2200, -1100 }, PendingCarryOver.Scale([-2000, -1000], -3300));
        // 1000/3 does not divide: the cent goes to the largest part.
        Assert.Equal(new long[] { -334, -333, -333 }, PendingCarryOver.Scale([-300, -300, -300], -1000));
        var scaled = PendingCarryOver.Scale([-777, -123, -100], -1234);
        Assert.Equal(-1234, scaled.Sum());
    }

    [Fact]
    public async Task Edits_of_a_pending_booking_move_to_the_booked_one_and_a_dropped_reservation_is_recorded()
    {
        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice);
        await w.SyncAsync(BankWorld.Alice, id, new SyncRequest(id, false, false));
        await w.LinkAllAsync(BankWorld.Alice, id);
        var account = (await w.RemoteAsync(BankWorld.Alice, id, FakeBankConnector.GiroId)).LinkedAccountId!.Value;
        var store = new BankTransactionStore();
        var day = new DateOnly(2026, 6, 1);
        var food = RowIds.Namespace(BankWorld.SourceAlice, 9001);
        var home = RowIds.Namespace(BankWorld.SourceAlice, 9002);

        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            var group = RowIds.Namespace(BankWorld.SourceAlice, 9000);
            db.CategoryGroups.Add(new CategoryGroup { Id = group, OwnerUserId = BankWorld.Alice, Name = "Example Group" });
            db.Categories.Add(new Category { Id = food, OwnerUserId = BankWorld.Alice, Name = "Example Food", GroupId = group, Type = 1 });
            db.Categories.Add(new Category { Id = home, OwnerUserId = BankWorld.Alice, Name = "Example Home", GroupId = group, Type = 1 });
            await db.SaveChangesAsync();
            await store.ApplyAsync(db, account, new AccountRefresh(null,
            [
                new(-30m, "EUR", day, null, "Example Market", "Card payment", false),
                new(-12m, "EUR", day, null, "Example Bakery", "Card payment", false),
                new(-5m, "EUR", day, null, "Example Kiosk", "Card payment", false),
            ], []), day, DateTime.UtcNow, CancellationToken.None);
        }

        // The user splits the market booking, notes the bakery one and leaves the kiosk one alone.
        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            var market = await db.Transactions.SingleAsync(t => t.AccountId == account && t.Name == "Example Market");
            market.Splitted = SplitState.Parent;
            market.SplitOriginalAmount = market.Amount;
            market.Note = "Weekly shop";
            var partBase = RowIds.Namespace(BankWorld.SourceAlice, BankTransactionStore.ConnectorRowBase + 5000);
            foreach (var (i, cents, cat) in new[] { (0, -2000L, food), (1, -1000L, home) })
            {
                db.Transactions.Add(new Transaction
                {
                    Id = partBase + i,
                    OwnerUserId = market.OwnerUserId,
                    AccountId = account,
                    Amount = cents,
                    Timestamp = market.Timestamp,
                    Name = market.Name,
                    Booked = false,
                    Splitted = SplitState.Child,
                    SplitParentId = market.Id,
                    CategoryId = cat,
                    CategorySetBy = TransactionCategorySource.Manual,
                });
            }
            var bakery = await db.Transactions.SingleAsync(t => t.AccountId == account && t.Name == "Example Bakery");
            bakery.CategoryId = food;
            bakery.CategorySetBy = TransactionCategorySource.Manual;
            await db.SaveChangesAsync();
        }

        // Next sync: the market booking is booked two days later at 33.00; the bakery reservation is gone.
        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            await store.ApplyAsync(db, account, new AccountRefresh(null,
            [
                new(-33m, "EUR", day.AddDays(2), null, "EXAMPLE MARKET 123", "Card payment", true, BankTransactionId: "B-1"),
                new(-5m, "EUR", day, null, "Example Kiosk", "Card payment", false),
            ], []), day, DateTime.UtcNow, CancellationToken.None);
        }

        var rows = await w.TransactionsAsync(account);
        var booked = rows.Single(t => t.ExternalId == "id:B-1");
        Assert.Equal(SplitState.Parent, booked.Splitted);
        Assert.True(booked.SplitCheck);
        Assert.Equal("Weekly shop", booked.Note);
        var parts = rows.Where(t => t.SplitParentId == booked.Id).OrderBy(t => t.Id).ToList();
        Assert.Equal(new long[] { -2200, -1100 }, parts.Select(p => p.Amount));
        Assert.Equal(new long?[] { food, home }, parts.Select(p => p.CategoryId));
        Assert.All(parts, p => Assert.True(p.SplitCheck && p.IsNew && p.Booked));
        Assert.Null(rows.Single(t => t.Name == "Example Kiosk").CategoryId);
        Assert.DoesNotContain(rows, t => t.Name == "Example Bakery");

        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            var cancelled = Assert.Single(await db.CancelledReservations.ToListAsync());
            Assert.Equal("Example Bakery", cancelled.Name);
            Assert.Equal(-1200, cancelled.Amount);
            Assert.Equal(account, cancelled.AccountId);
        }
    }

    [Fact]
    public async Task A_suggested_category_stays_a_suggestion_with_its_reason_and_a_dropped_one_is_no_cancelled_reservation()
    {
        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice);
        await w.SyncAsync(BankWorld.Alice, id, new SyncRequest(id, false, false));
        await w.LinkAllAsync(BankWorld.Alice, id);
        var account = (await w.RemoteAsync(BankWorld.Alice, id, FakeBankConnector.GiroId)).LinkedAccountId!.Value;
        var store = new BankTransactionStore();
        var day = new DateOnly(2026, 6, 1);
        var food = RowIds.Namespace(BankWorld.SourceAlice, 9001);

        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            var group = RowIds.Namespace(BankWorld.SourceAlice, 9000);
            db.CategoryGroups.Add(new CategoryGroup { Id = group, OwnerUserId = BankWorld.Alice, Name = "Example Group" });
            db.Categories.Add(new Category { Id = food, OwnerUserId = BankWorld.Alice, Name = "Example Food", GroupId = group, Type = 1 });
            await db.SaveChangesAsync();
            await store.ApplyAsync(db, account, new AccountRefresh(null,
            [
                new(-30m, "EUR", day, null, "Example Market", "Card payment", false),
                new(-12m, "EUR", day, null, "Example Bakery", "Card payment", false),
            ], []), day, DateTime.UtcNow, CancellationToken.None);
        }

        // Both got a suggestion after the sync.
        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            foreach (var row in await db.Transactions.Where(t => t.AccountId == account).ToListAsync())
            {
                row.CategoryId = food;
                row.CategorySetBy = TransactionCategorySource.Suggested;
                db.CategorySuggestions.Add(new CategorySuggestion { TransactionId = row.Id, CategoryId = food, Confidence = 0.7, Source = "ai", Rationale = "Groceries", TreeHash = "h", CreatedAt = DateTime.UtcNow });
            }
            await db.SaveChangesAsync();
        }

        // Next sync: the market booking is still pending, the bakery reservation is gone.
        await using (var db = await w.T.System.CreateDbContextAsync())
            await store.ApplyAsync(db, account, new AccountRefresh(null,
                [new(-30m, "EUR", day, null, "Example Market", "Card payment", false)], []), day, DateTime.UtcNow, CancellationToken.None);

        // The new row may reuse the old one's id; either way the reason moves to it.
        var market = Assert.Single(await w.TransactionsAsync(account));
        Assert.Equal((food, TransactionCategorySource.Suggested), (market.CategoryId!.Value, market.CategorySetBy));
        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            var reason = await db.CategorySuggestions.SingleAsync(s => s.TransactionId == market.Id);
            Assert.Equal(("ai", "Groceries"), (reason.Source, reason.Rationale));
            Assert.Empty(await db.CancelledReservations.ToListAsync());
        }
    }

    [Fact]
    public async Task A_vanished_reservation_leaves_no_suggestion_for_the_row_that_takes_its_id()
    {
        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice);
        await w.SyncAsync(BankWorld.Alice, id, new SyncRequest(id, false, false));
        await w.LinkAllAsync(BankWorld.Alice, id);
        var account = (await w.RemoteAsync(BankWorld.Alice, id, FakeBankConnector.GiroId)).LinkedAccountId!.Value;
        var store = new BankTransactionStore();
        var day = new DateOnly(2026, 6, 1);
        var food = RowIds.Namespace(BankWorld.SourceAlice, 9001);

        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            var group = RowIds.Namespace(BankWorld.SourceAlice, 9000);
            db.CategoryGroups.Add(new CategoryGroup { Id = group, OwnerUserId = BankWorld.Alice, Name = "Example Group" });
            db.Categories.Add(new Category { Id = food, OwnerUserId = BankWorld.Alice, Name = "Example Food", GroupId = group, Type = 1 });
            await db.SaveChangesAsync();
            await store.ApplyAsync(db, account, new AccountRefresh(null,
                [new(-12m, "EUR", day, null, "Example Bakery", "Card payment", false)], []), day, DateTime.UtcNow, CancellationToken.None);
        }
        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            var row = await db.Transactions.SingleAsync(t => t.AccountId == account);
            row.CategoryId = food;
            row.CategorySetBy = TransactionCategorySource.Suggested;
            db.CategorySuggestions.Add(new CategorySuggestion { TransactionId = row.Id, CategoryId = food, Confidence = 0.7, Source = "ai", Rationale = "Bakery", TreeHash = "h", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        // The reservation is gone; an unrelated pending booking arrives.
        await using (var db = await w.T.System.CreateDbContextAsync())
            await store.ApplyAsync(db, account, new AccountRefresh(null,
                [new(-80m, "EUR", day, null, "Unrelated Hardware", "Card payment", false)], []), day, DateTime.UtcNow, CancellationToken.None);

        var other = Assert.Single(await w.TransactionsAsync(account));
        Assert.NotEqual(TransactionCategorySource.Suggested, other.CategorySetBy, StringComparer.Ordinal);
        await using (var db = await w.T.System.CreateDbContextAsync())
            Assert.Empty(await db.CategorySuggestions.ToListAsync());
    }
    [Fact]
    public async Task A_reservation_whose_booking_arrived_a_sync_earlier_moves_to_that_booking()
    {
        await using var w = await BankWorld.CreateAsync();
        var id = await w.AddLoginAsync(BankWorld.Alice);
        await w.SyncAsync(BankWorld.Alice, id, new SyncRequest(id, false, false));
        await w.LinkAllAsync(BankWorld.Alice, id);
        var account = (await w.RemoteAsync(BankWorld.Alice, id, FakeBankConnector.GiroId)).LinkedAccountId!.Value;
        var store = new BankTransactionStore();
        var day = new DateOnly(2026, 6, 1);
        var food = RowIds.Namespace(BankWorld.SourceAlice, 9001);
        var pending = new RemoteTransaction(-110m, "EUR", day, null, "Example Hotel Town", "Card payment", false);
        var booked = new RemoteTransaction(-110m, "EUR", day.AddDays(1), null, "VISA EXAMPLE HOTEL", "Card payment", true);

        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            var group = RowIds.Namespace(BankWorld.SourceAlice, 9000);
            db.CategoryGroups.Add(new CategoryGroup { Id = group, OwnerUserId = BankWorld.Alice, Name = "Example Group" });
            db.Categories.Add(new Category { Id = food, OwnerUserId = BankWorld.Alice, Name = "Example Travel", GroupId = group, Type = 1 });
            await db.SaveChangesAsync();
            await store.ApplyAsync(db, account, new AccountRefresh(null, [pending], []), day, DateTime.UtcNow, CancellationToken.None);
        }
        await using (var db = await w.T.System.CreateDbContextAsync())
        {
            var row = await db.Transactions.SingleAsync(t => t.AccountId == account);
            row.CategoryId = food;
            row.CategorySetBy = TransactionCategorySource.Manual;
            row.Note = "Weekend trip";
            await db.SaveChangesAsync();
        }

        // The bank books it while the reservation is still listed, and drops the reservation one sync later.
        await using (var db = await w.T.System.CreateDbContextAsync())
            await store.ApplyAsync(db, account, new AccountRefresh(null, [pending, booked], []), day, DateTime.UtcNow, CancellationToken.None);
        await using (var db = await w.T.System.CreateDbContextAsync())
            await store.ApplyAsync(db, account, new AccountRefresh(null, [booked], []), day, DateTime.UtcNow, CancellationToken.None);

        var row2 = Assert.Single(await w.TransactionsAsync(account));
        Assert.Equal((food, TransactionCategorySource.Manual, "Weekend trip"), (row2.CategoryId!.Value, row2.CategorySetBy, row2.Note));
        await using (var db = await w.T.System.CreateDbContextAsync())
            Assert.Empty(await db.CancelledReservations.ToListAsync());
    }
}
