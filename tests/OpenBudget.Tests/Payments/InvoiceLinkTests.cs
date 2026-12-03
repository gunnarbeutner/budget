using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenBudget.Connectors;
using OpenBudget.Models;
using OpenBudget.Payments;
using OpenBudget.Services;
using OpenBudget.Shared;
using Xunit;

namespace OpenBudget.Tests.Payments;

#pragma warning disable CA1001 // disposed in DisposeAsync

/// <summary>
/// The booking that paid an invoice links to the invoice's PDF in Seafile: found by the booking match, or later after a
/// payment or a scheduled transfer; one to one; only for who sees the account; and after the invoice is gone. All data is made up.
/// </summary>
public sealed class InvoiceLinkTests : IAsyncLifetime
{
    private const string Seafile = "https://files.example.test";
    private const string Purpose = "ReNr. 2026-17";
    private const string Link = Seafile + "/lib/lib-1/file/Rechnungen/x.pdf";
    private readonly PaymentRig _rig = new(settings: ("Seafile:BaseUrl", Seafile + "/"));
    private long _nextId = 910000;

    public Task InitializeAsync() => _rig.SeedAsync();

    public Task DisposeAsync()
    {
        _rig.Dispose();
        return Task.CompletedTask;
    }

    private InvoiceStore Store => _rig.Host.Services.GetRequiredService<InvoiceStore>();

    private static DateOnly Today => PaymentValidation.Today(DateTimeOffset.UtcNow);

    private static string Fingerprint(string name) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)));

    private static Dictionary<string, object?> Body(bool file = true) => new(StringComparer.Ordinal)
    {
        ["accountId"] = PaymentRig.AccountId,
        ["recipient"] = PaymentRig.Recipient,
        ["iban"] = PaymentRig.PayeeIban,
        ["amount"] = "130.13",
        ["currency"] = "EUR",
        ["purpose"] = Purpose,
        ["file"] = file ? new { libraryId = "lib-1", path = "/Rechnungen/x.pdf" } : null,
    };

    private async Task<string> AddAsync(string name = "a.pdf", bool file = true)
    {
        var fingerprint = Fingerprint(name);
        var (status, json) = await _rig.SendAsync(HttpMethod.Put, "/invoices/" + fingerprint, Body(file), _rig.Token());
        Assert.True(status == HttpStatusCode.Created, json.ToString());
        return fingerprint;
    }

    private async Task<long> BookAsync(DateOnly date)
    {
        var id = _nextId++;
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        db.Transactions.Add(new Transaction
        {
            Id = id,
            OwnerUserId = _rig.Alice,
            AccountId = AccessWorld.AccountWp,
            Amount = -13013,
            Currency = "EUR",
            CounterpartyIban = PaymentRig.PayeeIban,
            Purpose = "Rechnung 2026-17",
            Name = PaymentRig.Recipient,
            Timestamp = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero).ToUnixTimeSeconds(),
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<OpenInvoice> RowAsync(string fingerprint)
    {
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        return await db.OpenInvoices.AsNoTracking().SingleAsync(i => i.Fingerprint == fingerprint);
    }

    /// <summary>The bookings' links, as <paramref name="userId"/> sees them.</summary>
    private async Task<Dictionary<long, IReadOnlyList<InvoiceLink>>> LinksAsync(string userId, params long[] bookings)
    {
        using var scope = _rig.Host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ActingUser>().Set(userId);
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<BudgetDbContext>>().CreateDbContextAsync();
        return await _rig.Host.Services.GetRequiredService<InvoiceLinks>().ForAsync(db, bookings, default);
    }

    private async Task<string?> LinkAsync(long booking) => (await LinksAsync(_rig.Alice, booking)).GetValueOrDefault(booking)?.Single().Href;

    private async Task PaidAsync(string fingerprint, string by, DateOnly date)
    {
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        await db.OpenInvoices.Where(i => i.Fingerprint == fingerprint).ExecuteUpdateAsync(s => s.SetProperty(i => i.State, InvoiceState.Paid)
            .SetProperty(i => i.PaidBy, by).SetProperty(i => i.PaidDate, date).SetProperty(i => i.ClosedAt, DateTime.UtcNow));
    }

    [Fact]
    public async Task The_booking_that_pays_it_right_away_links_to_its_pdf()
    {
        var booking = await BookAsync(Today.AddDays(-1));
        var fingerprint = await AddAsync();
        var row = await RowAsync(fingerprint);
        Assert.Equal((InvoiceState.Paid, "transaction", booking), (row.State, row.PaidBy, row.TransactionId));
        var link = (await LinksAsync(_rig.Alice, booking))[booking].Single();
        Assert.Equal(("x.pdf", Link), (link.FileName, link.Href));

        // the file is stored encrypted, with the account's owner
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        var stored = await db.TransactionDocuments.SingleAsync();
        Assert.Equal((AccessWorld.AccountWp, _rig.Alice, fingerprint), (stored.AccountId, stored.OwnerUserId, stored.Fingerprint));
        Assert.DoesNotContain("Rechnungen", stored.EncryptedFile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_invoice_without_a_file_gets_no_link()
    {
        var booking = await BookAsync(Today.AddDays(-1));
        var fingerprint = await AddAsync(file: false);
        Assert.Equal((InvoiceState.Paid, (long?)null), ((await RowAsync(fingerprint)).State, (await RowAsync(fingerprint)).TransactionId));
        await Store.MatchOpenAsync(default);
        Assert.Null(await LinkAsync(booking));
    }

    [Fact]
    public async Task After_a_payment_the_sync_links_its_booking_from_the_day_it_was_paid_on()
    {
        var fingerprint = await AddAsync();
        await Store.PaidByPaymentAsync(_rig.Alice, new PaymentDetails(PaymentRig.Recipient, PaymentRig.PayeeIban, "130.13", "EUR", Purpose), Today, default);
        Assert.Equal((InvoiceState.Paid, "payment"), ((await RowAsync(fingerprint)).State, (await RowAsync(fingerprint)).PaidBy));

        // an older booking with the same details was another one
        var before = await BookAsync(Today.AddDays(-1));
        await Store.MatchOpenAsync(default);
        Assert.Null((await RowAsync(fingerprint)).TransactionId);
        Assert.Null(await LinkAsync(before));

        var booking = await BookAsync(Today);
        await Store.MatchOpenAsync(default);
        Assert.Equal(booking, (await RowAsync(fingerprint)).TransactionId);
        Assert.Equal(Link, await LinkAsync(booking));
        Assert.Null(await LinkAsync(before));
    }

    [Fact]
    public async Task An_invoice_whose_order_was_deleted_is_open_again_after_a_while()
    {
        var fingerprint = await AddAsync();
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
        {
            db.ScheduledPayments.Add(new ScheduledPayment
            {
                OwnerUserId = _rig.Alice,
                AccountId = AccessWorld.AccountWp,
                Kind = ScheduledPaymentKind.Scheduled,
                NextDate = Today.AddDays(3),
                Amount = -13013,
                CounterpartyIban = PaymentRig.PayeeIban,
                CounterpartyName = PaymentRig.Recipient,
                FetchedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        await Store.MatchOpenAsync(default);
        Assert.Equal(InvoiceState.Paid, (await RowAsync(fingerprint)).State);

        // deleted at the bank: right after it was paid, nothing changes yet
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
            await db.ScheduledPayments.ExecuteDeleteAsync();
        await Store.MatchOpenAsync(default);
        Assert.Equal(InvoiceState.Paid, (await RowAsync(fingerprint)).State);

        // later, with still nothing that pays it, it's open again
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
            await db.OpenInvoices.ExecuteUpdateAsync(x => x.SetProperty(i => i.ClosedAt, DateTime.UtcNow.AddHours(-1)));
        await Store.MatchOpenAsync(default);
        var row = await RowAsync(fingerprint);
        Assert.Equal((InvoiceState.Open, (string?)null, (DateOnly?)null, (DateTime?)null), (row.State, row.PaidBy, row.PaidDate, row.ClosedAt));
    }

    [Fact]
    public async Task A_payment_with_its_order_still_there_stays_paid()
    {
        var fingerprint = await AddAsync();
        await Store.PaidByPaymentAsync(_rig.Alice, new PaymentDetails(PaymentRig.Recipient, PaymentRig.PayeeIban, "130.13", "EUR", Purpose), Today, default);
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
        {
            db.ScheduledPayments.Add(new ScheduledPayment
            {
                OwnerUserId = _rig.Alice,
                AccountId = AccessWorld.AccountWp,
                Kind = ScheduledPaymentKind.Scheduled,
                NextDate = Today.AddDays(3),
                Amount = -13013,
                CounterpartyIban = PaymentRig.PayeeIban,
                CounterpartyName = PaymentRig.Recipient,
                FetchedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            await db.OpenInvoices.ExecuteUpdateAsync(x => x.SetProperty(i => i.ClosedAt, DateTime.UtcNow.AddHours(-1)));
        }
        await Store.MatchOpenAsync(default);
        Assert.Equal((InvoiceState.Paid, "payment"), ((await RowAsync(fingerprint)).State, (await RowAsync(fingerprint)).PaidBy));
    }

    [Fact]
    public async Task After_a_scheduled_transfer_its_booking_is_linked_when_it_comes()
    {
        var fingerprint = await AddAsync();
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
        {
            db.ScheduledPayments.Add(new ScheduledPayment
            {
                OwnerUserId = _rig.Alice,
                AccountId = AccessWorld.AccountWp,
                Kind = ScheduledPaymentKind.Scheduled,
                NextDate = Today.AddDays(3),
                Amount = -13013,
                CounterpartyIban = PaymentRig.PayeeIban,
                CounterpartyName = PaymentRig.Recipient,
                FetchedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        await Store.MatchOpenAsync(default);
        Assert.Equal(("scheduledTransfer", Today.AddDays(3), (long?)null), ((await RowAsync(fingerprint)).PaidBy, (await RowAsync(fingerprint)).PaidDate,
            (await RowAsync(fingerprint)).TransactionId));

        // executed: the order is gone and the booking is there
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
            await db.ScheduledPayments.ExecuteDeleteAsync();
        var booking = await BookAsync(Today.AddDays(3));
        await Store.MatchOpenAsync(default);
        Assert.Equal(Link, await LinkAsync(booking));
    }

    [Theory]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public async Task The_booking_is_looked_for_up_to_60_days_after_it_was_paid(int daysAgo, bool linked)
    {
        var fingerprint = await AddAsync();
        await PaidAsync(fingerprint, "payment", Today.AddDays(-daysAgo));
        var booking = await BookAsync(Today.AddDays(-daysAgo + 1));
        await Store.MatchOpenAsync(default);
        Assert.Equal(linked ? booking : null, (await RowAsync(fingerprint)).TransactionId);
        Assert.Equal(linked, await LinkAsync(booking) != null);
    }

    [Fact]
    public async Task One_booking_links_to_one_invoice_and_one_invoice_to_one_booking()
    {
        var first = await BookAsync(Today.AddDays(-2));
        var a = await AddAsync("a.pdf");
        // the same invoice details in another PDF: paid by the same booking, but it isn't linked twice
        var b = await AddAsync("b.pdf");
        Assert.Equal((first, InvoiceState.Paid, (long?)null), ((await RowAsync(a)).TransactionId, (await RowAsync(b)).State, (await RowAsync(b)).TransactionId));

        // the next booking is the second invoice's
        var second = await BookAsync(Today.AddDays(-1));
        await Store.MatchOpenAsync(default);
        await Store.MatchOpenAsync(default);
        Assert.Equal((first, second), ((await RowAsync(a)).TransactionId, (await RowAsync(b)).TransactionId));
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        Assert.Equal([(first, a), (second, b)], (await db.TransactionDocuments.OrderBy(d => d.TransactionId).ToListAsync()).Select(d => (d.TransactionId, d.Fingerprint)).ToList());
    }

    [Fact]
    public async Task A_link_moved_or_removed_by_hand_stays_so()
    {
        var booking = await BookAsync(Today.AddDays(-2));
        var fingerprint = await AddAsync();
        var right = await BookAsync(Today.AddDays(-1));
        var documents = _rig.Host.Services.GetRequiredService<BookingDocuments>();
        var id = (await LinksAsync(_rig.Alice, booking))[booking].Single().Id;
        Assert.True(await documents.MoveAsync(_rig.Alice, id, right));
        await Store.MatchOpenAsync(default);
        Assert.Equal(right, (await RowAsync(fingerprint)).TransactionId);
        Assert.Equal((null, Link), (await LinkAsync(booking), await LinkAsync(right)));

        Assert.True(await documents.UnlinkAsync(_rig.Alice, id));
        await Store.MatchOpenAsync(default);
        Assert.Equal((null, null), (await LinkAsync(booking), await LinkAsync(right)));
    }

    [Fact]
    public async Task A_booking_with_the_pdf_linked_by_hand_keeps_one_link()
    {
        var booking = await BookAsync(Today.AddDays(-1));
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
        {
            db.TransactionDocuments.Add(new TransactionDocument
            {
                TransactionId = booking,
                AccountId = AccessWorld.AccountWp,
                OwnerUserId = _rig.Alice,
                Fingerprint = Fingerprint("a.pdf"),
                EncryptedFile = _rig.Host.Services.GetRequiredService<InvoiceLinks>().Encrypt(Fingerprint("a.pdf"), new InvoiceFile("lib-1", "/Rechnungen/x.pdf")),
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var fingerprint = await AddAsync();
        Assert.Equal(booking, (await RowAsync(fingerprint)).TransactionId);
        Assert.Equal(Link, await LinkAsync(booking));
    }

    [Fact]
    public async Task Invoices_paid_by_a_booking_before_links_existed_are_linked_by_the_sync()
    {
        var booking = await BookAsync(Today.AddDays(-5));
        var fingerprint = await AddAsync();
        // as if it had been paid before this change: no link yet
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
        {
            await db.TransactionDocuments.ExecuteDeleteAsync();
            await db.OpenInvoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.TransactionId, (long?)null));
        }
        Assert.Null(await LinkAsync(booking));
        await Store.MatchOpenAsync(default);
        Assert.Equal(booking, (await RowAsync(fingerprint)).TransactionId);
        Assert.Equal(Link, await LinkAsync(booking));
    }

    [Fact]
    public async Task Only_who_sees_the_account_sees_the_link()
    {
        var booking = await BookAsync(Today.AddDays(-1));
        await AddAsync();
        Assert.Equal(Link, (await LinksAsync(_rig.Bob, booking))[booking].Single().Href); // an Editor of the project

        await using (var db = await _rig.Host.System.CreateDbContextAsync())
            await db.ProjectShares.Where(m => m.UserId == _rig.Bob).ExecuteDeleteAsync();
        Assert.Empty(await LinksAsync(_rig.Bob, booking));
        Assert.Single(await LinksAsync(_rig.Alice, booking));
    }

    [Fact]
    public async Task The_link_stays_after_the_invoice_is_deleted_a_year_later_and_goes_with_the_booking()
    {
        var booking = await BookAsync(Today.AddDays(-1));
        var fingerprint = await AddAsync();
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
            await db.OpenInvoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.ClosedAt, DateTime.UtcNow.AddDays(-366)));
        await Store.CleanUpAsync(default);
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
            Assert.False(await db.OpenInvoices.AnyAsync(i => i.Fingerprint == fingerprint));
        Assert.Equal(Link, await LinkAsync(booking));

        await using (var db = await _rig.Host.System.CreateDbContextAsync())
        {
            await db.Transactions.Where(t => t.Id == booking).ExecuteDeleteAsync();
            Assert.False(await db.TransactionDocuments.AnyAsync());
        }
    }

    [Fact]
    public void The_link_encodes_each_part_of_the_path()
    {
        Assert.Equal("https://files.example.test/lib/lib%201/file/Rechnungen%202026/M%C3%BCller%20%26%20S%C3%B6hne%20%2311.pdf",
            InvoiceLinks.Href("https://files.example.test/", new InvoiceFile("lib 1", "/Rechnungen 2026/Müller & Söhne #11.pdf")));
        Assert.Equal("Müller & Söhne #11.pdf", InvoiceLinks.FileName("/Rechnungen 2026/Müller & Söhne #11.pdf"));
    }

    [Fact]
    public async Task Without_a_seafile_address_there_is_no_link()
    {
        using var rig = new PaymentRig();
        await rig.SeedAsync();
        var booking = new Transaction
        {
            Id = 920000,
            OwnerUserId = rig.Alice,
            AccountId = AccessWorld.AccountWp,
            Amount = -13013,
            Currency = "EUR",
            CounterpartyIban = PaymentRig.PayeeIban,
            Purpose = Purpose,
            Name = PaymentRig.Recipient,
            Timestamp = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds(),
        };
        await using (var db = await rig.Host.System.CreateDbContextAsync())
        {
            db.Transactions.Add(booking);
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Created, (await rig.SendAsync(HttpMethod.Put, "/invoices/" + Fingerprint("a.pdf"), Body(), rig.Token())).Status);
        await using var check = await rig.Host.System.CreateDbContextAsync();
        Assert.Equal(1, await check.TransactionDocuments.CountAsync()); // stored, in case the address is set later
        Assert.Empty(await rig.Host.Services.GetRequiredService<InvoiceLinks>().ForAsync(check, [booking.Id], default));
    }

    [Fact]
    public async Task The_booking_list_and_its_details_show_the_link()
    {
        var booking = await BookAsync(Today.AddDays(-1));
        await AddAsync();

        using var scope = _rig.Host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ActingUser>().Set(_rig.Alice);
        var page = await scope.ServiceProvider.GetRequiredService<TransactionQueryService>().QueryAsync(new TransactionQuery
        {
            OwnerUserId = _rig.Alice,
            AccountIds = [AccessWorld.AccountWp],
            Take = 500,
        });
        var row = page.Rows.Single(r => r.Id == booking);
        Assert.Equal(("x.pdf", Link), (row.Documents.Single().FileName, row.Documents.Single().Href));
        Assert.All(page.Rows.Where(r => r.Id != booking), r => Assert.Empty(r.Documents));

        var culture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("en");
        try
        {
            await using var renderer = new HtmlRenderer(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
            var html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<TxDetails>(
                ParameterView.FromDictionary(new Dictionary<string, object?>(StringComparer.Ordinal) { [nameof(TxDetails.Row)] = row }))).ToHtmlString());
            Assert.Contains("data-testid=\"tx-details-documents\"", html, StringComparison.Ordinal);
            Assert.Contains($"href=\"{Link}\"", html, StringComparison.Ordinal);
            Assert.Contains("target=\"_blank\"", html, StringComparison.Ordinal);
            Assert.Contains("title=\"Open x.pdf\"", html, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = culture;
        }
    }
}
