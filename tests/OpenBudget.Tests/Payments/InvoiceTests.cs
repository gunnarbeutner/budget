using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenBudget.Connectors;
using OpenBudget.Models;
using OpenBudget.Payments;
using OpenBudget.Services;
using Xunit;

namespace OpenBudget.Tests.Payments;

#pragma warning disable CA1001 // disposed in DisposeAsync

/// <summary>
/// Open invoices in the payments API, the Scheduled list and the cash flow: who sees and changes them, repeated
/// requests, moving, dismissing, matching and cleaning up. Alice owns the shared account; Bob is an Editor (or Viewer)
/// of its project. All data is made up.
/// </summary>
public sealed class InvoiceTests : IAsyncLifetime
{
    private const string Purpose = "ReNr. 2026-17";
    private const string OtherIban = "DE12500105170648489890";
    private readonly PaymentRig _rig = new();
    private long _nextId = 900000;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _rig.Dispose();
        return Task.CompletedTask;
    }

    private InvoiceStore Store => _rig.Host.Services.GetRequiredService<InvoiceStore>();

    private static string Fingerprint(string name) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)));

    private static DateOnly Today => PaymentValidation.Today(DateTimeOffset.UtcNow);

    private static Dictionary<string, object?> Body(string accountId = "", string amount = "130.13", string purpose = Purpose, string? due = "2026-12-18") => new(StringComparer.Ordinal)
    {
        ["accountId"] = accountId.Length == 0 ? PaymentRig.AccountId : accountId,
        ["recipient"] = PaymentRig.Recipient,
        ["iban"] = PaymentRig.PayeeIban,
        ["amount"] = amount,
        ["currency"] = "EUR",
        ["purpose"] = purpose,
        ["invoiceNumber"] = "2026-17",
        ["dueDate"] = due,
        ["file"] = new { libraryId = "lib-1", path = "/Rechnungen/x.pdf" },
    };

    private string Token(string who) => _rig.Token(who == "bob" ? FakeIdp.BobSub : FakeIdp.AliceSub);

    private Task<(HttpStatusCode Status, JsonElement Json)> PutAsync(string fingerprint, object body, string who = "alice") =>
        _rig.SendAsync(HttpMethod.Put, "/invoices/" + fingerprint, body, Token(who));

    private async Task<List<JsonElement>> ListAsync(string who = "alice")
    {
        var (status, json) = await _rig.SendAsync(HttpMethod.Get, "/invoices", null, Token(who));
        Assert.Equal(HttpStatusCode.OK, status);
        return [.. json.GetProperty("invoices").EnumerateArray()];
    }

    private async Task<string> AddAsync(string name = "a.pdf", object? body = null, string who = "alice")
    {
        var fingerprint = Fingerprint(name);
        var (status, json) = await PutAsync(fingerprint, body ?? Body(), who);
        Assert.True(status == HttpStatusCode.Created, json.ToString());
        return fingerprint;
    }

    private static string State(JsonElement json) => json.GetProperty("state").GetString()!;

    private async Task<OpenInvoice> RowAsync(string fingerprint)
    {
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        return await db.OpenInvoices.AsNoTracking().SingleAsync(i => i.Fingerprint == fingerprint);
    }

    private async Task AddRowsAsync(params object[] rows)
    {
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        db.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private Transaction Booking(long account, string owner, string purpose = Purpose, long cents = -13013) => new()
    {
        Id = _nextId++,
        OwnerUserId = owner,
        AccountId = account,
        Amount = cents,
        Currency = "EUR",
        CounterpartyIban = PaymentRig.PayeeIban,
        Purpose = purpose,
        Name = PaymentRig.Recipient,
        Timestamp = new DateTimeOffset(DateTime.UtcNow.AddDays(-1)).ToUnixTimeSeconds(),
    };

    /// <summary>Alice's private account becomes an ING current account she can pay from, too.</summary>
    private async Task AlicesSecondAccountAsync()
    {
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        var account = await db.Accounts.SingleAsync(a => a.Id == AccessWorld.AccountPrivate);
        (account.Provider, account.Type, account.Iban) = ("ing", (long)AccountType.Giro, OtherIban);
        db.BankLoginAccounts.Add(new BankLoginAccount
        {
            BankLoginId = _rig.LoginId,
            RemoteId = OtherIban,
            Name = "Privat",
            Type = RemoteAccountType.Giro,
            Iban = OtherIban,
            Currency = "EUR",
            LinkedAccountId = account.Id,
        });
        await db.SaveChangesAsync();
    }

    // ---- adding and reading ----

    [Fact]
    public async Task A_new_invoice_is_201_open_listed_and_stored_encrypted()
    {
        await _rig.SeedAsync();
        var fingerprint = Fingerprint("a.pdf");
        var (status, json) = await PutAsync(fingerprint, Body());
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("open", State(json));

        var listed = Assert.Single(await ListAsync());
        Assert.Equal(fingerprint, listed.GetProperty("fingerprint").GetString());
        Assert.Equal((PaymentRig.AccountId, "Giro Shared", "Shared", "alice"), (listed.GetProperty("accountId").GetString(),
            listed.GetProperty("accountName").GetString(), listed.GetProperty("project").GetString(), listed.GetProperty("addedBy").GetString()));
        Assert.Equal((PaymentRig.Recipient, PaymentRig.PayeeIban, "130.13", "EUR", Purpose, "2026-17", "2026-12-18"), (
            listed.GetProperty("recipient").GetString(), listed.GetProperty("iban").GetString(), listed.GetProperty("amount").GetString(),
            listed.GetProperty("currency").GetString(), listed.GetProperty("purpose").GetString(), listed.GetProperty("invoiceNumber").GetString(),
            listed.GetProperty("dueDate").GetString()));
        Assert.Equal("/Rechnungen/x.pdf", listed.GetProperty("file").GetProperty("path").GetString());

        var row = await RowAsync(fingerprint);
        Assert.Equal((13013L, _rig.Alice, _rig.Alice), (row.Cents, row.OwnerUserId, row.AddedByUserId));
        foreach (var secret in new[] { PaymentRig.Recipient, PaymentRig.PayeeIban, Purpose, "Rechnungen" })
            Assert.DoesNotContain(secret, row.EncryptedDetails, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_same_fingerprint_returns_the_existing_invoice_and_changes_nothing()
    {
        await _rig.SeedAsync();
        await _rig.AddBobsLoginAsync();
        var fingerprint = await AddAsync();
        var before = await RowAsync(fingerprint);

        // again, from the other Mac, with other details and even from Bob: 200 and the invoice as it is
        foreach (var who in new[] { "alice", "bob" })
        {
            var (status, json) = await PutAsync(fingerprint, Body(amount: "1.00", purpose: "anders", due: null), who);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(("130.13", "open"), (json.GetProperty("amount").GetString(), State(json)));
        }
        Assert.Equal(before.UpdatedAt, (await RowAsync(fingerprint)).UpdatedAt);

        // a dismissed one is returned with its state, and isn't added again
        Assert.Equal(HttpStatusCode.NoContent, (await _rig.SendAsync(HttpMethod.Delete, "/invoices/" + fingerprint)).Status);
        var (again, dismissed) = await PutAsync(fingerprint, Body());
        Assert.Equal((HttpStatusCode.OK, "dismissed"), (again, State(dismissed)));
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        Assert.Equal(1, await db.OpenInvoices.CountAsync());
    }

    [Theory]
    [InlineData("amount", "0.00")]
    [InlineData("iban", "DE00000000000000000000")]
    [InlineData("purpose", "  zwei")]
    [InlineData("dueDate", "18.12.2026")]
    [InlineData("invoiceNumber", 17)]
    [InlineData("accountId", "999")]
    public async Task Invalid_fields_are_named_and_nothing_is_saved(string field, object value)
    {
        await _rig.SeedAsync();
        var body = Body();
        body[field] = value;
        var (status, json) = await PutAsync(Fingerprint("a.pdf"), body);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, field), (status, json.GetProperty("error").GetProperty("field").GetString()));
        Assert.Empty(await ListAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await PutAsync("ABC", Body())).Status);
    }

    // ---- access ----

    [Theory]
    [InlineData(ProjectRole.Editor)]
    [InlineData(ProjectRole.Viewer)]
    [InlineData(null)]
    public async Task Who_sees_and_changes_an_invoice_on_the_shared_account(ProjectRole? bob)
    {
        await _rig.SeedAsync(bob);
        await _rig.AddBobsLoginAsync();
        var fingerprint = await AddAsync();

        // Alice owns the account: she sees it in every case.
        Assert.Single(await ListAsync());
        var seen = await ListAsync("bob");
        Assert.Equal(bob == null ? 0 : 1, seen.Count);
        if (bob != null) Assert.Equal("Shared", seen[0].GetProperty("project").GetString());

        // Only an editor may add one to it.
        var (added, _) = await PutAsync(Fingerprint("b.pdf"), Body(), "bob");
        Assert.Equal(bob == ProjectRole.Editor ? HttpStatusCode.Created : HttpStatusCode.UnprocessableEntity, added);

        // Only an editor may dismiss it; without a share it doesn't exist.
        var (dismissed, _) = await _rig.SendAsync(HttpMethod.Delete, "/invoices/" + fingerprint, null, Token("bob"));
        Assert.Equal(bob switch { ProjectRole.Editor => HttpStatusCode.NoContent, ProjectRole.Viewer => HttpStatusCode.Forbidden, _ => HttpStatusCode.NotFound },
            dismissed);
        Assert.Equal(bob == ProjectRole.Editor ? InvoiceState.Dismissed : InvoiceState.Open, (await RowAsync(fingerprint)).State);
    }

    [Fact]
    public async Task An_invoice_on_bobs_own_account_stays_his()
    {
        await _rig.SeedAsync();
        // Bob's own ING account
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
        {
            var account = await db.Accounts.SingleAsync(a => a.Id == AccessWorld.AccountBob);
            (account.Provider, account.Type, account.Iban) = ("ing", (long)AccountType.Giro, OtherIban);
            await db.SaveChangesAsync();
        }
        await _rig.AddBobsLoginAsync(iban: OtherIban, linked: AccessWorld.AccountBob);
        var bobsAccount = AccessWorld.AccountBob.ToString(CultureInfo.InvariantCulture);
        var fingerprint = await AddAsync(body: Body(accountId: bobsAccount), who: "bob");
        Assert.Single(await ListAsync("bob"));
        Assert.Empty(await ListAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.SendAsync(HttpMethod.Delete, "/invoices/" + fingerprint)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.SendAsync(HttpMethod.Put, $"/invoices/{fingerprint}/account", new { accountId = PaymentRig.AccountId })).Status);
        // Alice can't pay from Bob's account
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PutAsync(Fingerprint("c.pdf"), Body(accountId: bobsAccount))).Status);

        // The same PDF on an account Alice sees is a separate invoice.
        Assert.Equal(HttpStatusCode.Created, (await PutAsync(fingerprint, Body())).Status);
    }

    // ---- moving ----

    [Fact]
    public async Task Moving_needs_an_account_to_pay_from_and_the_current_one_visible()
    {
        await _rig.SeedAsync();
        await _rig.AddBobsLoginAsync();
        await AlicesSecondAccountAsync();
        var fingerprint = await AddAsync(who: "bob");
        var privateId = AccessWorld.AccountPrivate.ToString(CultureInfo.InvariantCulture);

        // Bob can't pay from Alice's private account
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _rig.SendAsync(HttpMethod.Put, $"/invoices/{fingerprint}/account", new { accountId = privateId }, Token("bob"))).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _rig.SendAsync(HttpMethod.Put, $"/invoices/{fingerprint}/account", new { }, Token("alice"))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.SendAsync(HttpMethod.Put, $"/invoices/{Fingerprint("x")}/account", new { accountId = privateId })).Status);

        var (status, json) = await _rig.SendAsync(HttpMethod.Put, $"/invoices/{fingerprint}/account", new { accountId = privateId });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((privateId, "Giro Private", "Alice Private"), (json.GetProperty("accountId").GetString(), json.GetProperty("accountName").GetString(),
            json.GetProperty("project").GetString()));
        Assert.Equal((AccessWorld.AccountPrivate, _rig.Alice, _rig.Bob), ((await RowAsync(fingerprint)).AccountId, (await RowAsync(fingerprint)).OwnerUserId,
            (await RowAsync(fingerprint)).AddedByUserId));

        // Now Bob doesn't see it any more, and can't move it back.
        Assert.Empty(await ListAsync("bob"));
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.SendAsync(HttpMethod.Put, $"/invoices/{fingerprint}/account", new { accountId = PaymentRig.AccountId }, Token("bob"))).Status);

        // A dismissed one isn't moved.
        Assert.Equal(HttpStatusCode.NoContent, (await _rig.SendAsync(HttpMethod.Delete, "/invoices/" + fingerprint)).Status);
        var (moved, error) = await _rig.SendAsync(HttpMethod.Put, $"/invoices/{fingerprint}/account", new { accountId = PaymentRig.AccountId });
        Assert.Equal((HttpStatusCode.Conflict, "not_open"), (moved, error.GetProperty("error").GetProperty("code").GetString()));
    }

    // ---- dismissing ----

    [Fact]
    public async Task Dismissing_hides_it_and_can_be_repeated_but_a_paid_one_stays_paid()
    {
        await _rig.SeedAsync();
        var fingerprint = await AddAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.SendAsync(HttpMethod.Delete, "/invoices/" + Fingerprint("x"))).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await _rig.SendAsync(HttpMethod.Delete, "/invoices/" + fingerprint)).Status);
        Assert.Empty(await ListAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await _rig.SendAsync(HttpMethod.Delete, "/invoices/" + fingerprint)).Status);
        var row = await RowAsync(fingerprint);
        Assert.Equal(InvoiceState.Dismissed, row.State);
        Assert.NotNull(row.ClosedAt);

        await AddRowsAsync(Booking(AccessWorld.AccountWp, _rig.Alice, "ReNr. 2026-18"));
        var paid = await AddAsync("b.pdf", Body(purpose: "ReNr. 2026-18"));
        var (status, error) = await _rig.SendAsync(HttpMethod.Delete, "/invoices/" + paid);
        Assert.Equal((HttpStatusCode.Conflict, "not_open"), (status, error.GetProperty("error").GetProperty("code").GetString()));
    }

    [Fact]
    public async Task A_dismissed_invoice_can_be_put_back_but_a_paid_one_stays_paid()
    {
        await _rig.SeedAsync();
        var fingerprint = await AddAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await _rig.SendAsync(HttpMethod.Delete, "/invoices/" + fingerprint)).Status);
        var (reopened, body) = await _rig.SendAsync(HttpMethod.Post, "/invoices/" + fingerprint + "/reopen");
        Assert.Equal(HttpStatusCode.OK, reopened);
        Assert.Equal("open", body.GetProperty("state").GetString());
        Assert.Single(await ListAsync());
        var row = await RowAsync(fingerprint);
        Assert.Equal((InvoiceState.Open, (DateTime?)null), (row.State, row.ClosedAt));
        // Again: nothing changes.
        Assert.Equal(HttpStatusCode.OK, (await _rig.SendAsync(HttpMethod.Post, "/invoices/" + fingerprint + "/reopen")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.SendAsync(HttpMethod.Post, "/invoices/" + Fingerprint("x") + "/reopen")).Status);

        // Paid meanwhile: it's checked right away when put back.
        Assert.Equal(HttpStatusCode.NoContent, (await _rig.SendAsync(HttpMethod.Delete, "/invoices/" + fingerprint)).Status);
        await AddRowsAsync(Booking(AccessWorld.AccountWp, _rig.Alice, "ReNr. 2026-17"));
        var (_, again) = await _rig.SendAsync(HttpMethod.Post, "/invoices/" + fingerprint + "/reopen");
        Assert.Equal("paid", again.GetProperty("state").GetString());
        var (status, error) = await _rig.SendAsync(HttpMethod.Post, "/invoices/" + fingerprint + "/reopen");
        Assert.Equal((HttpStatusCode.Conflict, "not_dismissed"), (status, error.GetProperty("error").GetProperty("code").GetString()));
    }

    // ---- matching ----

    [Fact]
    public async Task A_booking_with_the_same_iban_amount_and_invoice_number_pays_it_right_away()
    {
        await _rig.SeedAsync();
        await AddRowsAsync(Booking(AccessWorld.AccountWp, _rig.Alice, "Rechnung 2026-17 vielen Dank"));
        var (status, json) = await PutAsync(Fingerprint("a.pdf"), Body());
        Assert.Equal((HttpStatusCode.Created, "paid"), (status, State(json)));
        var row = await RowAsync(Fingerprint("a.pdf"));
        Assert.Equal(("transaction", Today.AddDays(-1)), (row.PaidBy, row.PaidDate));
        Assert.Empty(await ListAsync());
    }

    [Fact]
    public async Task Only_likely_matches_count_and_the_sync_finds_them_later()
    {
        await _rig.SeedAsync();
        // another invoice number, another amount: not paid
        await AddRowsAsync(Booking(AccessWorld.AccountWp, _rig.Alice, "ReNr. 2026-1"), Booking(AccessWorld.AccountWp, _rig.Alice, cents: -100));
        var fingerprint = await AddAsync();
        Assert.Equal(InvoiceState.Open, (await RowAsync(fingerprint)).State);

        // a scheduled transfer to the same IBAN with the same amount arrives with a sync
        await AddRowsAsync(new ScheduledPayment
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
        await Store.MatchOpenAsync(default);
        var row = await RowAsync(fingerprint);
        Assert.Equal((InvoiceState.Paid, "scheduledTransfer", Today.AddDays(3)), (row.State, row.PaidBy, row.PaidDate));
    }

    [Fact]
    public async Task Matching_looks_at_what_the_person_who_added_it_can_see()
    {
        await _rig.SeedAsync();
        await _rig.AddBobsLoginAsync();
        // Bob paid it from his own account, which Alice can't see.
        await AddRowsAsync(Booking(AccessWorld.AccountBob, _rig.Bob));
        Assert.Equal("open", State((await PutAsync(Fingerprint("a.pdf"), Body())).Json));
        Assert.Equal("paid", State((await PutAsync(Fingerprint("b.pdf"), Body(), "bob")).Json));
    }

    [Fact]
    public async Task An_accepted_payment_with_the_same_iban_amount_and_purpose_pays_it()
    {
        await _rig.SeedAsync();
        await _rig.AddBobsLoginAsync();
        var same = await AddAsync("a.pdf", Body(amount: "20.00", purpose: "Rechnung 1"));
        var otherPurpose = await AddAsync("b.pdf", Body(amount: "20.00", purpose: "Rechnung 2"));
        var failedOne = await AddAsync("c.pdf", Body(amount: "20.00", purpose: "Rechnung 3"));

        // Bob pays from the shared account: Alice's invoice on it is paid
        Assert.Equal(PaymentState.Accepted, (await _rig.BobPaysAsync("Rechnung 1")).State);
        Assert.Equal((InvoiceState.Paid, "payment"), ((await RowAsync(same)).State, (await RowAsync(same)).PaidBy));
        Assert.Equal(InvoiceState.Open, (await RowAsync(otherPurpose)).State);

        _rig.Bank.Links = _ => 0;
        Assert.Equal(PaymentState.Failed, (await _rig.PayAsync("Rechnung 3")).State);
        Assert.Equal(InvoiceState.Open, (await RowAsync(failedOne)).State);
    }

    // ---- cleaning up ----

    [Fact]
    public async Task Paid_and_dismissed_invoices_are_deleted_after_a_year_and_open_ones_stay()
    {
        await _rig.SeedAsync();
        var (open, old, recent) = (await AddAsync("a.pdf"), await AddAsync("b.pdf"), await AddAsync("c.pdf"));
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
        {
            await db.OpenInvoices.Where(i => i.Fingerprint == old).ExecuteUpdateAsync(s => s.SetProperty(i => i.State, InvoiceState.Paid)
                .SetProperty(i => i.ClosedAt, DateTime.UtcNow.AddDays(-366)));
            await db.OpenInvoices.Where(i => i.Fingerprint == recent).ExecuteUpdateAsync(s => s.SetProperty(i => i.State, InvoiceState.Dismissed)
                .SetProperty(i => i.ClosedAt, DateTime.UtcNow.AddDays(-364)));
            await db.OpenInvoices.Where(i => i.Fingerprint == open).ExecuteUpdateAsync(s => s.SetProperty(i => i.CreatedAt, DateTime.UtcNow.AddYears(-3)));
        }
        await Store.CleanUpAsync(default);
        await using var check = await _rig.Host.System.CreateDbContextAsync();
        Assert.Equal(new[] { open, recent }.Order(StringComparer.Ordinal), (await check.OpenInvoices.Select(i => i.Fingerprint).ToListAsync()).Order(StringComparer.Ordinal));
        Assert.Equal(2, await check.OpenInvoices.CountAsync());
    }

    // ---- the Scheduled page and the cash flow ----

    private async Task<ScheduledOverview> ScheduledAsync(string userId)
    {
        using var scope = _rig.Host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ActingUser>().Set(userId);
        return await scope.ServiceProvider.GetRequiredService<ScheduledPaymentService>().GetAsync(AccessWorld.Shared, Today);
    }

    [Theory]
    [InlineData(ProjectRole.Editor)]
    [InlineData(ProjectRole.Viewer)]
    public async Task The_scheduled_list_shows_open_invoices_as_expected_and_editors_can_dismiss_them(ProjectRole bob)
    {
        await _rig.SeedAsync(bob);
        var due = Today.AddDays(10);
        await AddAsync("a.pdf", Body(due: due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        await AddAsync("b.pdf", Body(due: null, purpose: "ReNr. 2026-99"));

        var alices = (await ScheduledAsync(_rig.Alice)).Items.Where(i => i.Kind == ScheduledPaymentKind.Invoice).OrderBy(i => i.NextDate).ToList();
        Assert.Equal([Today, due], alices.Select(i => i.NextDate).ToList());
        Assert.All(alices, i => Assert.Equal((-130.13m, PaymentRig.Recipient, AccessWorld.AccountWp, true), (i.Amount, i.CounterpartyName, i.AccountId, i.CanDismiss)));

        var bobs = (await ScheduledAsync(_rig.Bob)).Items.Where(i => i.Kind == ScheduledPaymentKind.Invoice).ToList();
        Assert.Equal(2, bobs.Count);
        Assert.All(bobs, i => Assert.Equal(bob == ProjectRole.Editor, i.CanDismiss));

        // dismissing from the page: only with the right to edit
        var scope = await AccessScopeProvider.ComputeAsync(_rig.Host.System, _rig.Bob);
        var expected = bob == ProjectRole.Editor ? InvoiceResult.Existing : InvoiceResult.Forbidden;
        Assert.Equal(expected, await Store.DismissAsync(scope, bobs[0].InvoiceId!.Value, default));
        Assert.Equal(bob == ProjectRole.Editor ? 1 : 2, (await ScheduledAsync(_rig.Alice)).Items.Count(i => i.Kind == ScheduledPaymentKind.Invoice));

        // the page itself
        using var client = await _rig.Host.LoggedInClientAsync("bob");
        var (status, html) = await AppTestHost.GetAsync(client, $"/projects/{AccessWorld.Shared}/scheduled?kind=invoice");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("data-kind=\"invoice\"", html, StringComparison.Ordinal);
        Assert.Equal(bob == ProjectRole.Editor, html.Contains("scheduled-dismiss", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_cash_flow_expects_open_invoices_on_their_due_date_or_tomorrow()
    {
        await _rig.SeedAsync();
        var due = Today.AddDays(10);
        await AddAsync("a.pdf", Body(due: due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        await AddAsync("b.pdf", Body(due: Today.AddDays(-3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), purpose: "ReNr. 2026-98"));
        var dismissed = await AddAsync("c.pdf", Body(due: null, purpose: "ReNr. 2026-99"));
        Assert.Equal(HttpStatusCode.NoContent, (await _rig.SendAsync(HttpMethod.Delete, "/invoices/" + dismissed)).Status);

        using var scope = _rig.Host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ActingUser>().Set(_rig.Bob);
        var cashflow = scope.ServiceProvider.GetRequiredService<CashflowProjectionService>();
        var occurrences = new List<ScheduledOccurrence>();
        foreach (var year in new[] { Today.Year, Today.Year + 1 }.Distinct())
            occurrences.AddRange((await cashflow.GetScheduledCashflowAsync(AccessWorld.Shared, year, Today, [])).Occurrences);
        var invoices = occurrences.Where(o => o.Kind == ScheduledPaymentKind.Invoice).OrderBy(o => o.Date).ToList();
        Assert.Equal([Today.AddDays(1), due], invoices.Select(o => o.Date).ToList());
        Assert.All(invoices, o => Assert.Equal(-130.13m, o.Amount));
    }
}
