#pragma warning disable CA2000 // test harness: lifetimes are owned by the world
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenBudget.Connectors.Receipts;
using OpenBudget.Connectors.Sync;
using OpenBudget.Models;
using OpenBudget.Services;
using OpenBudget.Tests.Connectors;
using Xunit;

namespace OpenBudget.Tests.Receipts;

/// <summary>Reading invoices from the users' (fake) JMAP Inboxes through the service account, and moving receipt items.</summary>
public sealed class MailReceiptTests
{
    private const string Alice = ReceiptWorld.Alice;
    private const string AliceMailbox = "alice@example.org";
    private static readonly long Debit = ReceiptWorld.Id(500);

    private sealed class World : IAsyncDisposable
    {
        private World(CloudFileWorld w, JmapOptions? options)
        {
            W = w;
            Http = new CloudFileWorld.FakeClientFactory(Fake);
            Store = new ReceiptStore();
            Options = options ?? new JmapOptions
            {
                Url = FakeJmap.BaseUrl,
                Username = FakeJmap.Username,
                Password = FakeJmap.Password,
                Accounts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["alice"] = AliceMailbox },
            };
            Mailbox = new JmapMailbox(Http, Options, w.Clock);
            Sync = new MailReceiptSync(w.T.System, Mailbox, Options, Store, new BackgroundSyncOptions(), new MailReceiptOptions(), w.Clock, w.T.Notifier,
                w.Loggers.CreateLogger<MailReceiptSync>());
        }

        public CloudFileWorld W { get; }
        public FakeJmap Fake { get; } = new();
        public CloudFileWorld.FakeClientFactory Http { get; }
        public JmapOptions Options { get; }
        public JmapMailbox Mailbox { get; }
        public ReceiptStore Store { get; }
        public MailReceiptSync Sync { get; }

        public static async Task<World> CreateAsync(JmapOptions? options = null)
        {
            var w = await CloudFileWorld.CreateAsync();
            await ReceiptWorld.SeedAsync(w.T, users: false);
            await ReceiptWorld.AllowAsync(w.T, ReceiptWorld.Drugstore);
            return new World(w, options);
        }

        public ReceiptService ServiceFor(string user)
        {
            var view = W.T.ForUser(user);
            return new ReceiptService(view.Factory, W.T.System, view.Access, Store, Sync, W.T.Notifier, new ChangeOrigin(), W.Clock, TestRegistry.Connectors);
        }

        public async ValueTask DisposeAsync()
        {
            Sync.Dispose();
            Mailbox.Dispose();
            Http.Dispose();
            await W.DisposeAsync();
        }
    }

    private static FakeJmap.FakeMail InvoiceMail(string id, byte[] pdf, string name = "Rechnung_PN10000000000001.pdf") =>
        new(id, "Deine Rechnung zu B-AAA-BBB-CC1", new DateTime(2026, 11, 9, 18, 0, 0, DateTimeKind.Utc), [("att-" + id, name, pdf), ("agb-" + id, "AGB.pdf", [1, 2, 3])]);

    [Fact]
    public async Task Reads_invoices_from_the_mailbox_and_splits_the_booking()
    {
        await using var x = await World.CreateAsync();
        await ReceiptWorld.AddDebitAsync(x.W.T, Debit, -1428);

        var pdf = SyntheticInvoice.Pdf(SyntheticInvoice.StandardLines(), bonus: -1.00m);
        x.Fake.AddMail(AliceMailbox, InvoiceMail("m1", pdf));
        x.Fake.AddMail(AliceMailbox, new("m2", "Dein Newsletter", new DateTime(2026, 11, 9, 8, 0, 0, DateTimeKind.Utc), [("a", "Rechnung_PN1.pdf", pdf)]));
        x.Fake.AddMail(AliceMailbox, new("m3", "Deine Rechnung zu B-AAA-BBB-CC2", new DateTime(2026, 11, 9, 8, 0, 0, DateTimeKind.Utc), [("b", "Info.pdf", pdf)]));
        x.Fake.AddMail(AliceMailbox, new("m4", "Deine Rechnung zu B-AAA-BBB-CC4", new DateTime(2026, 11, 9, 8, 0, 0, DateTimeKind.Utc), [("c", "Rechnung_PN4.pdf", pdf)], Folder: "trash"));
        x.Fake.AddMail("bob@example.org", InvoiceMail("b1", pdf));

        var result = await x.Sync.CheckNowAsync(Alice);
        Assert.Equal(new MailCheckResult(2, 1, 0, null), result);
        Assert.Equal(1, x.Fake.AttachmentDownloads); // only the invoice PDF

        await using (var db = await x.W.T.System.CreateDbContextAsync())
        {
            var invoice = await db.ReceiptInvoices.SingleAsync();
            Assert.Equal(("m1", Debit), (invoice.MessageId, invoice.TransactionId!.Value));
            Assert.Equal(2, await db.Transactions.CountAsync(t => t.SplitParentId == Debit));
            Assert.NotNull((await db.ReceiptSettings.SingleAsync(s => s.OwnerUserId == Alice)).MailCheckedAt);
        }

        // A second read finds the same mail but neither downloads nor stores it again; the session is reused.
        Assert.Equal(new MailCheckResult(2, 0, 0, null), await x.Sync.CheckNowAsync(Alice));
        Assert.Equal(1, x.Fake.AttachmentDownloads);
        Assert.Equal(1, x.Fake.SessionFetches);

        // Nothing of the mail, the invoice or the password reaches the log.
        Assert.DoesNotContain(x.W.Logged, l => l.Contains("Gouda", StringComparison.Ordinal) || l.Contains("Rechnung zu", StringComparison.Ordinal)
            || l.Contains(FakeJmap.Password, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Invoices_filed_into_another_folder_by_a_mail_rule_are_found()
    {
        await using var x = await World.CreateAsync();
        await ReceiptWorld.AddDebitAsync(x.W.T, Debit, -1428);
        var pdf = SyntheticInvoice.Pdf(SyntheticInvoice.StandardLines(), bonus: -1.00m);
        x.Fake.AddMail(AliceMailbox, InvoiceMail("m1", pdf) with { Folder = "rewe" });

        var result = await x.Sync.CheckNowAsync(Alice);
        Assert.Equal(new MailCheckResult(1, 1, 0, null), result);
    }

    [Fact]
    public async Task Later_reads_only_ask_for_mails_since_the_last_read()
    {
        await using var x = await World.CreateAsync();
        x.Fake.AddMail(AliceMailbox, InvoiceMail("m1", SyntheticInvoice.Pdf(SyntheticInvoice.StandardLines())));
        await x.Sync.CheckNowAsync(Alice);
        x.W.Clock.Offset += TimeSpan.FromDays(10);
        // An old mail (before the last read minus the overlap) is no longer asked for.
        x.Fake.AddMail(AliceMailbox, new("old", "Deine Rechnung zu B-AAA-BBB-CC9", new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc),
            [("old-a", "Rechnung_PN9.pdf", SyntheticInvoice.Pdf(SyntheticInvoice.StandardLines()))]));
        Assert.Equal(new MailCheckResult(1, 0, 0, null), await x.Sync.CheckNowAsync(Alice));
    }

    [Fact]
    public async Task A_read_that_hits_the_message_cap_does_not_advance_the_read_window()
    {
        await using var x = await World.CreateAsync();
        var capped = new MailReceiptSync(x.W.T.System, x.Mailbox, x.Options, x.Store, new BackgroundSyncOptions(), new MailReceiptOptions { MaxMessages = 1 },
            x.W.Clock, x.W.T.Notifier, x.W.Loggers.CreateLogger<MailReceiptSync>());
        x.Fake.AddMail(AliceMailbox, InvoiceMail("m1", SyntheticInvoice.Pdf(SyntheticInvoice.StandardLines())));
        x.Fake.AddMail(AliceMailbox, new("m0", "Deine Rechnung zu B-AAA-BBB-CC0", new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc),
            [("m0-a", "Rechnung_PN10000000000002.pdf", SyntheticInvoice.Pdf(SyntheticInvoice.StandardLines(), invoice: "PN10000000000002"))]));
        Assert.Null((await capped.CheckNowAsync(Alice)).Error);
        await using var db = await x.W.T.System.CreateDbContextAsync();
        Assert.Null((await db.ReceiptSettings.SingleAsync(s => s.OwnerUserId == Alice)).MailCheckedAt);
        capped.Dispose();
    }

    [Fact]
    public async Task Credentials_never_leave_the_configured_host_and_only_shared_mail_accounts_are_used()
    {
        await using var x = await World.CreateAsync();
        x.Fake.AddMail(AliceMailbox, InvoiceMail("m1", SyntheticInvoice.Pdf(SyntheticInvoice.StandardLines())));
        x.Fake.ApiUrl = "https://evil.test/jmap/api";
        Assert.Contains("another host", (await x.Sync.CheckNowAsync(Alice)).Error, StringComparison.Ordinal);
        Assert.DoesNotContain(x.Fake.Requests, r => r.Contains("evil", StringComparison.Ordinal));

        // The service account's own (personal) mailbox is never selected, even when mapped.
        await using var self = await World.CreateAsync(new JmapOptions
        {
            Url = FakeJmap.BaseUrl,
            Username = FakeJmap.Username,
            Password = FakeJmap.Password,
            Accounts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["alice"] = FakeJmap.Username + "@example.test" }
        });
        Assert.Contains("not shared", (await self.Sync.CheckNowAsync(Alice)).Error, StringComparison.Ordinal);

        // A /.well-known/jmap redirect is followed on the same host only.
        await using var wellKnown = await World.CreateAsync(new JmapOptions
        {
            Url = FakeJmap.BaseUrl + "/.well-known/jmap",
            Username = FakeJmap.Username,
            Password = FakeJmap.Password,
            Accounts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["alice"] = AliceMailbox }
        });
        wellKnown.Fake.AddMail(AliceMailbox, InvoiceMail("m1", SyntheticInvoice.Pdf(SyntheticInvoice.StandardLines())));
        Assert.Null((await wellKnown.Sync.CheckNowAsync(Alice)).Error);
        Assert.False(new JmapOptions { Url = "http://mail.test", Username = "u", Password = "p" }.IsConfigured); // https only
    }

    [Fact]
    public async Task The_background_reads_the_configured_mailboxes_when_due()
    {
        await using var x = await World.CreateAsync();
        x.Fake.AddMail(AliceMailbox, InvoiceMail("m1", SyntheticInvoice.Pdf(SyntheticInvoice.StandardLines())));

        Assert.Equal(1, await x.Sync.TickAsync(default)); // alice only: bob has no mailbox configured
        Assert.Equal(0, await x.Sync.TickAsync(default)); // read within the interval
        await using var db = await x.W.T.System.CreateDbContextAsync();
        Assert.Equal(1, await db.ReceiptInvoices.CountAsync());
        Assert.Equal(ReceiptMatchState.Unmatched, (await db.ReceiptInvoices.SingleAsync()).State);
    }

    [Fact]
    public async Task Users_without_a_mailbox_or_an_unshared_mailbox_are_reported()
    {
        await using var x = await World.CreateAsync();
        Assert.Equal("No mailbox is set up for you on this server.", (await x.Sync.CheckNowAsync(ReceiptWorld.Bob)).Error);
        var settings = await x.ServiceFor(ReceiptWorld.Bob).GetSettingsAsync();
        Assert.Equal((true, (string?)null), (settings.MailAvailable, settings.MailAccount));
        Assert.Equal(AliceMailbox, (await x.ServiceFor(Alice).GetSettingsAsync()).MailAccount);

        // Configured, but the admin has not shared the Inbox with the service account.
        var unshared = await x.Sync.CheckNowAsync(Alice);
        Assert.Contains("not shared", unshared.Error, StringComparison.Ordinal);
        await using var db = await x.W.T.System.CreateDbContextAsync();
        var row = await db.ReceiptSettings.SingleAsync(s => s.OwnerUserId == Alice);
        Assert.Null(row.MailCheckedAt);
        Assert.NotNull(row.MailLastError);
    }

    [Fact]
    public async Task Without_a_mail_server_nothing_is_read()
    {
        await using var x = await World.CreateAsync(new JmapOptions());
        Assert.False(x.Sync.IsEnabled);
        Assert.Equal(0, await x.Sync.TickAsync(default));
        Assert.False((await x.ServiceFor(Alice).GetSettingsAsync()).MailAvailable);

        await using var wrong = await World.CreateAsync(new JmapOptions
        {
            Url = FakeJmap.BaseUrl,
            Username = FakeJmap.Username,
            Password = "wrong",
            Accounts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["alice"] = AliceMailbox }
        });
        wrong.Fake.Share(AliceMailbox);
        Assert.Contains("Mail:Jmap", (await wrong.Sync.CheckNowAsync(Alice)).Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Moving_all_uncategorized_items_moves_and_remembers_each_and_resplits()
    {
        await using var x = await World.CreateAsync();
        await ReceiptWorld.AddDebitAsync(x.W.T, Debit, -1428);
        await using (var db = await x.W.T.System.CreateDbContextAsync())
        {
            await ReceiptStore.AddAsync(db, Alice, ReceiptShops.Rewe, ReceiptWorld.Invoice(), null, DateTime.UtcNow, default);
            await x.Store.MatchAsync(db, Alice, default);
        }
        var alice = x.ServiceFor(Alice);
        var view = (await alice.GetForBookingAsync(Debit))!;
        var open = view.Groups.SelectMany(g => g.Lines).Where(l => l.Kind == ReceiptItemKind.Product && l.CategoryId == null).ToList();
        Assert.True(open.Count >= 2);

        await Assert.ThrowsAsync<AccessDeniedException>(() => x.ServiceFor(ReceiptWorld.Bob).MoveUncategorizedAsync(view.ReceiptId, ReceiptWorld.Groceries));
        await alice.MoveUncategorizedAsync(view.ReceiptId, ReceiptWorld.Groceries);

        view = (await alice.GetForBookingAsync(Debit))!;
        Assert.DoesNotContain(view.Groups.SelectMany(g => g.Lines), l => l.Kind == ReceiptItemKind.Product && l.CategoryId == null);
        Assert.Equal([ReceiptWorld.Groceries, ReceiptWorld.Drugstore], view.Groups.Select(g => g.CategoryId!.Value));
        Assert.Equal(-1428, view.Groups.Sum(g => g.AmountCents));
        await using (var db = await x.W.T.System.CreateDbContextAsync())
        {
            var parts = await db.Transactions.Where(t => t.SplitParentId == Debit).ToListAsync();
            Assert.Equal([ReceiptWorld.Groceries, ReceiptWorld.Drugstore], parts.Select(p => p.CategoryId!.Value).Order());
            var remembered = await db.ItemCategoryMemory.Select(m => m.NormalizedName).ToListAsync();
            Assert.Equal(open.Select(l => ReceiptCategorizer.Normalize(l.Name)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), remembered.Order(StringComparer.Ordinal));
            Assert.All(await db.ItemCategoryMemory.ToListAsync(), m => Assert.Equal(ReceiptWorld.Groceries, m.CategoryId));
        }

        // Nothing left to move: a second call changes nothing.
        await alice.MoveUncategorizedAsync(view.ReceiptId, ReceiptWorld.Drinks);
        Assert.Equal([ReceiptWorld.Groceries, ReceiptWorld.Drugstore], (await alice.GetForBookingAsync(Debit))!.Groups.Select(g => g.CategoryId!.Value));
    }

    [Fact]
    public async Task Moving_an_item_resplits_and_is_remembered_for_later_receipts()
    {
        await using var x = await World.CreateAsync();
        await ReceiptWorld.AddDebitAsync(x.W.T, Debit, -1428);
        await using (var db = await x.W.T.System.CreateDbContextAsync())
        {
            await ReceiptStore.AddAsync(db, Alice, ReceiptShops.Rewe, ReceiptWorld.Invoice(), null, DateTime.UtcNow, default);
            await x.Store.MatchAsync(db, Alice, default);
        }
        var alice = x.ServiceFor(Alice);
        var view = (await alice.GetForBookingAsync(Debit))!;
        Assert.Equal([null, ReceiptWorld.Drugstore], view.Groups.Select(g => g.CategoryId));
        var schorle = view.Groups.SelectMany(g => g.Lines).Single(l => l.Name == "Apfelschorle 0,5l");

        // Bob sees nothing of Alice's receipt and cannot move its lines.
        Assert.Null(await x.ServiceFor(ReceiptWorld.Bob).GetForBookingAsync(Debit));
        await Assert.ThrowsAsync<AccessDeniedException>(() => x.ServiceFor(ReceiptWorld.Bob).MoveItemAsync(schorle.Id, ReceiptWorld.Drinks));

        await alice.MoveItemAsync(schorle.Id, ReceiptWorld.Drinks);
        view = (await alice.GetForBookingAsync(Debit))!;
        Assert.Equal(3, view.Groups.Count);
        Assert.Equal(-1428, view.Groups.Sum(g => g.AmountCents));
        await using (var db = await x.W.T.System.CreateDbContextAsync())
        {
            var parts = await db.Transactions.Where(t => t.SplitParentId == Debit).ToListAsync();
            Assert.Equal(3, parts.Count);
            Assert.Equal("Apfelschorle 0,5l ×2", parts.Single(p => p.CategoryId == ReceiptWorld.Drinks).OrderItems);
            Assert.Equal(ReceiptWorld.Drinks, (await db.ItemCategoryMemory.SingleAsync()).CategoryId);
        }

        // A later receipt with the same product in another size goes to the remembered category.
        var second = ReweInvoice.Parse(SyntheticInvoice.Pdf(
            [SyntheticInvoice.Item("Beispiel Gouda gerieben 150g", "1", "B", 1.89m, 1.89m), SyntheticInvoice.Item("Apfelschorle 1,0l", "1", "A", 1.50m, 1.50m)],
            invoice: "PN10000000000002", order: "B-AAA-BBB-CC2"));
        await ReceiptWorld.AddDebitAsync(x.W.T, ReceiptWorld.Id(501), -339, days: 4);
        await using (var db = await x.W.T.System.CreateDbContextAsync())
        {
            await ReceiptStore.AddAsync(db, Alice, ReceiptShops.Rewe, second, null, DateTime.UtcNow, default);
            await x.Store.MatchAsync(db, Alice, default);
            var parts = await db.Transactions.Where(t => t.SplitParentId == ReceiptWorld.Id(501)).ToListAsync();
            Assert.Equal(-150, parts.Single(p => p.CategoryId == ReceiptWorld.Drinks).Amount);
        }

        // The receipts page lists both.
        Assert.Equal(2, (await alice.ListAsync()).Count(r => r.State == ReceiptMatchState.Matched && r.Split));
    }

    [Fact]
    public async Task A_receipt_without_a_fitting_booking_is_assigned_by_hand_or_dismissed()
    {
        await using var x = await World.CreateAsync();
        // a booking of another amount: not matched automatically
        await ReceiptWorld.AddDebitAsync(x.W.T, Debit, -1500);
        await using (var db = await x.W.T.System.CreateDbContextAsync())
        {
            await ReceiptStore.AddAsync(db, Alice, ReceiptShops.Rewe, ReceiptWorld.Invoice(), null, DateTime.UtcNow, default);
            await x.Store.MatchAsync(db, Alice, default);
        }
        var alice = x.ServiceFor(Alice);
        var row = Assert.Single(await alice.ListAllAsync(ReceiptSources.Mail));
        Assert.Contains(row.State, new[] { ReceiptReviewState.Unmatched, ReceiptReviewState.Waiting });
        Assert.Equal(Debit, (await alice.CandidatesAsync(row.Id)).First().TransactionId);
        await Assert.ThrowsAsync<AccessDeniedException>(() => x.ServiceFor(ReceiptWorld.Bob).AssignAsync(row.Id, Debit));

        await alice.AssignAsync(row.Id, Debit);
        Assert.Equal(ReceiptReviewState.Split, Assert.Single(await alice.ListAllAsync()).State);
        Assert.Equal(-1500, (await alice.GetForBookingAsync(Debit))!.Groups.Sum(g => g.AmountCents));
        // the manual match stays on the next sync
        await using (var db = await x.W.T.System.CreateDbContextAsync())
            await x.Store.MatchAsync(db, Alice, default);
        Assert.Equal(ReceiptReviewState.Split, Assert.Single(await alice.ListAllAsync()).State);

        await alice.AssignAsync(row.Id, null);
        Assert.Equal(ReceiptReviewState.Dismissed, Assert.Single(await alice.ListAllAsync(state: ReceiptReviewState.Dismissed)).State);
        await alice.ResetAssignmentAsync(row.Id);
        Assert.Empty(await alice.ListAllAsync(state: ReceiptReviewState.Dismissed));
    }

    [Fact]
    public async Task Reads_ebon_mails_too()
    {
        await using var x = await World.CreateAsync();
        x.Fake.AddMail(AliceMailbox, new("e1", "Dein REWE eBon vom 03.11.2026", new DateTime(2026, 11, 9, 18, 0, 0, DateTimeKind.Utc),
    [("e1-pdf", "REWE-eBon.pdf", ReweEbonTests.Pdf()), ("e1-ad", "Angebote.pdf", [1, 2])]));

        Assert.Equal(new MailCheckResult(1, 1, 0, null), await x.Sync.CheckNowAsync(Alice));
        Assert.Equal(1, x.Fake.AttachmentDownloads);
        await using var db = await x.W.T.System.CreateDbContextAsync();
        var receipt = await db.ReceiptInvoices.SingleAsync();
        Assert.Equal((ReceiptShops.ReweEbon, 1800L, "REWE Beispielweg 9, 12345 Musterstadt"), (receipt.Shop, receipt.PaymentCents, receipt.Store));
    }
}
