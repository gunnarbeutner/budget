using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenBudget.Connectors;
using OpenBudget.Connectors.Sync;
using OpenBudget.Models;
using OpenBudget.Payments;
using Xunit;

namespace OpenBudget.Tests.Payments;

#pragma warning disable CA1001 // disposed in DisposeAsync

/// <summary>POST /matches: what counts as likely or possible, what is left out, whose data is searched, and how old it is.</summary>
public sealed class PaymentMatchTests : IAsyncLifetime
{
    private readonly PaymentRig _rig = new();
    private long _nextId = 900000;

    public Task InitializeAsync() => _rig.SeedAsync();

    public Task DisposeAsync()
    {
        _rig.Dispose();
        return Task.CompletedTask;
    }

    private static DateOnly Today => PaymentValidation.Today(DateTimeOffset.UtcNow);

    private async Task<List<JsonElement>> MatchesAsync(string purpose = "Rechnung 4711", string? token = null)
    {
        var body = new { recipient = "Beispiel GmbH", iban = PaymentRig.PayeeIban, amount = "20.00", currency = "EUR", purpose };
        var (status, json) = await _rig.SendAsync(HttpMethod.Post, "/matches", body, token);
        Assert.True(status == HttpStatusCode.OK, json.ToString());
        return [.. json.GetProperty("matches").EnumerateArray()];
    }

    private async Task<string?> OneAsync(string purpose = "Rechnung 4711") =>
        await MatchesAsync(purpose) is [var m] ? m.GetProperty("kind").GetString() + " " + m.GetProperty("strength").GetString() : null;

    private async Task SetAsync(params object[] rows)
    {
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        await db.Transactions.Where(t => t.Id >= 900000).ExecuteDeleteAsync();
        await db.ScheduledPayments.ExecuteDeleteAsync();
        db.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private Transaction Tx(string? iban = PaymentRig.PayeeIban, long cents = -2000, string? purpose = "Rechnung 4711", string? name = "Beispiel GmbH",
        int daysAgo = 5, string? currency = "EUR", long? account = null, string? owner = null) => new()
        {
            Id = _nextId++,
            OwnerUserId = owner ?? _rig.Alice,
            AccountId = account ?? AccessWorld.AccountWp,
            Amount = cents,
            Currency = currency,
            CounterpartyIban = iban,
            Purpose = purpose,
            Name = name,
            Timestamp = new DateTimeOffset(Today.AddDays(-daysAgo).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds(),
        };

    private ScheduledPayment Order(ScheduledPaymentKind kind, string? iban = PaymentRig.PayeeIban, long cents = -2000, string? name = "Beispiel GmbH",
        int inDays = 5, int? lastInDays = null, string currency = "EUR", long? account = null) => new()
        {
            OwnerUserId = _rig.Alice,
            AccountId = account ?? AccessWorld.AccountWp,
            Kind = kind,
            NextDate = Today.AddDays(inDays),
            LastDate = lastInDays is { } l ? Today.AddDays(l) : null,
            IntervalUnit = kind == ScheduledPaymentKind.Standing ? ScheduleUnit.Month : null,
            IntervalCount = kind == ScheduledPaymentKind.Standing ? 1 : null,
            Amount = cents,
            Currency = currency,
            CounterpartyIban = iban,
            CounterpartyName = name,
        };

    [Theory]
    [InlineData(ScheduledPaymentKind.Standing, "standingOrder")]
    [InlineData(ScheduledPaymentKind.Scheduled, "scheduledTransfer")]
    public async Task Orders_match_by_iban_or_else_by_name_and_amount(ScheduledPaymentKind kind, string name)
    {
        await SetAsync(Order(kind));
        Assert.Equal(name + " likely", await OneAsync());
        await SetAsync(Order(kind, iban: "DE89 3704 0044 0532 0130 00", cents: -500)); // an instalment
        Assert.Equal(name + " possible", await OneAsync());
        await SetAsync(Order(kind, iban: null, name: "BEISPIEL Gmbh & Co. KG"));
        Assert.Equal(name + " possible", await OneAsync());
        foreach (var none in new[]
        {
            Order(kind, iban: null, cents: -500), Order(kind, iban: null, name: "Andere AG"), Order(kind, iban: null, name: null),
            Order(kind, iban: FakeTransferBank.PayingIban), Order(kind, cents: 2000), Order(kind, currency: "USD"),
        })
        {
            await SetAsync(none);
            Assert.Null(await OneAsync());
        }
    }

    [Fact]
    public async Task A_standing_orders_next_payment_is_shown_and_an_ended_one_doesnt_match()
    {
        await SetAsync(Order(ScheduledPaymentKind.Standing, inDays: -40, lastInDays: 100));
        var m = Assert.Single(await MatchesAsync());
        Assert.True(string.CompareOrdinal(m.GetProperty("date").GetString(), Today.ToString("yyyy-MM-dd", null)) >= 0);
        Assert.Equal(("month", 1, "20.00", "Giro Shared"), (m.GetProperty("intervalUnit").GetString(), m.GetProperty("intervalCount").GetInt32(),
            m.GetProperty("amount").GetString(), m.GetProperty("accountName").GetString()));
        Assert.Equal(Today.AddDays(100).ToString("yyyy-MM-dd", null), m.GetProperty("lastDate").GetString());
        Assert.Equal(["accountName", "amount", "currency", "date", "intervalCount", "intervalUnit", "kind", "lastDate", "paymentId", "purpose", "recipient", "state", "strength"],
            m.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal), StringComparer.Ordinal);

        await SetAsync(Order(ScheduledPaymentKind.Standing, inDays: -40, lastInDays: -1));
        Assert.Empty(await MatchesAsync());
    }

    [Fact]
    public async Task A_transaction_is_likely_only_with_the_same_invoice()
    {
        foreach (var same in new[] { "RECHNUNG-4711 vom 1.12.", "SVWZ+Rechnung 4711", "Rech nung 47 11", "Kunde 5, Rechnung: 4711, Danke" })
        {
            await SetAsync(Tx(purpose: same));
            Assert.Equal("transaction likely", await OneAsync());
        }
        var byReference = Tx(purpose: "Danke");
        byReference.EndToEndReference = "RE-4711";
        await SetAsync(byReference);
        Assert.Equal("transaction likely", await OneAsync("RE 4711"));

        foreach (var other in new[] { "Rechnung 4712", "Rechnung 47110", "Rechnung 14711", "Rechnung 4711-2", "", null })
        {
            await SetAsync(Tx(purpose: other));
            Assert.Equal("transaction possible", await OneAsync());
        }
        // a monthly bill: the same amount and customer number, but another invoice
        await SetAsync(Tx(purpose: "Kunde 998877 Rechnung 2026-11"));
        Assert.Equal("transaction possible", await OneAsync("Kunde 998877 Rechnung 2026-12"));
        Assert.Equal("transaction likely", await OneAsync("Kunde 998877 Rechnung 2026-11"));
        await SetAsync(Tx(purpose: "Rechnung 12"));
        Assert.Equal("transaction possible", await OneAsync("Rechnung 1"));
        Assert.Equal("transaction possible", await OneAsync(""));
        await SetAsync(Tx(iban: null));
        Assert.Equal("transaction likely", await OneAsync()); // without an IBAN: the same name, amount and purpose
        await SetAsync(Tx(iban: null, purpose: "Rechnung 4712"));
        Assert.Equal("transaction possible", await OneAsync());
    }

    [Theory]
    // the same invoice, whatever its label is
    [InlineData("KdNr. 10877, ReNr. 20260318", "KdNr. 10877, ReNr. 20260318", true)]
    [InlineData("KdNr. 10877, ReNr. 20260318", "Rechnung 20260318", true)]
    [InlineData("KdNr. 10877, ReNr. 20260318", "20260318", true)]
    [InlineData("ReNr. 20260318", "SVWZ+INVOICE:20260318/10877 DANKE", false)]
    [InlineData("ReNr. 20260318", "SVWZ+INVOICE:20260318, 10877 DANKE", true)]
    [InlineData("ReNr. 20260318, KdNr. 10877", "Re.Nr.20260318.", true)]
    [InlineData("renr 20260318", "Rechnung 20260318 01.12.2026", true)]
    // spaces and punctuation
    [InlineData("ReNr. 20260318", "RENR.2026 0318 KDNR.1", true)]
    [InlineData("KdNr. 10877, ReNr. 20260318", "Kundennr.: 10877 / Rechnungsnr.: 20\n260318", true)]
    [InlineData("KdNr. 10877, ReNr. 20260318", "Kundennr.: 10877 / Rechnungsnr.: 20\n260363", false)]
    [InlineData("ReNr. 2026/00981", "Rechnung 2026/00981", true)]
    [InlineData("ReNr. 2026/00981", "Rechnung 2026-00981", true)]
    [InlineData("ReNr. 2026/00981", "Rechnung 2026 00981", true)]
    [InlineData("ReNr. 2026/00981", "Rechnung 202600981", true)]
    [InlineData("ReNr. VR-2026-5512", "Rechnung vr 2026/5512", true)]
    [InlineData("ReNr. VR-2026-5512", "VR2026 55 12", true)]
    // another invoice of the same customer
    [InlineData("KdNr. 10877, ReNr. 20260318", "KdNr. 10877, ReNr. 20260218", false)]
    [InlineData("KdNr. 10877, ReNr. 20260318", "KdNr. 10877", false)]
    // only the customer number
    [InlineData("KdNr. 10877", "KdNr. 10877", false)]
    [InlineData("KdNr. 10877", "KdNr. 10877, ReNr. 20260318", false)]
    [InlineData("KdNr. 10877, ReNr.", "KdNr. 10877, ReNr.", false)]
    // part of a longer number
    [InlineData("ReNr. 20260318", "Rechnung 120260318", false)]
    [InlineData("ReNr. 20260318", "Rechnung 202603181", false)]
    [InlineData("ReNr. 20260318", "Rechnung 20260318-2", false)]
    [InlineData("ReNr. 20260318", "Rechnung 20260318a", false)]
    [InlineData("ReNr. 20260318", "Rechnung VR-20260318", false)]
    [InlineData("ReNr. 5512", "VR-2026-5512", false)]
    [InlineData("ReNr. VR-2026-5512", "XVR-2026-5512", false)]
    // other purposes
    [InlineData("Miete Dezember", "MIETE  DEZEMBER 2026", true)]
    [InlineData("Miete Dezember", "Miete November", false)]
    [InlineData("Kunde 998877 Rechnung 12", "Rechnung 12 Kunde 998877", false)]
    [InlineData("Ferienrechnung 5", "5", false)]
    [InlineData("", "", false)]
    [InlineData("", "Rechnung 20260318", false)]
    [InlineData("ReNr. 20260318", "", false)]
    [InlineData("ReNr. 20260318", null, false)]
    public void Purposes_are_compared_by_invoice_number_or_in_full(string purpose, string? stored, bool same) =>
        Assert.Equal(same, PaymentMatchService.SamePurpose(purpose, stored));

    [Fact]
    public async Task The_same_customer_and_amount_with_another_invoice_is_only_possible()
    {
        await SetAsync(Tx(purpose: "KdNr. 10877, ReNr. 20260218"));
        Assert.Equal("transaction possible", await OneAsync("KdNr. 10877, ReNr. 20260318"));
        Assert.Equal("transaction possible", await OneAsync("KdNr. 10877"));
        Assert.Equal("transaction likely", await OneAsync("KdNr. 10877, ReNr. 20260218"));
    }

    [Fact]
    public async Task Other_transactions_dont_match()
    {
        foreach (var none in new[]
        {
            Tx(cents: 2000), Tx(cents: -2001), Tx(currency: "USD"), Tx(iban: FakeTransferBank.PayingIban), Tx(iban: null, name: "Andere AG"),
            Tx(iban: "", name: null), Tx(daysAgo: 181, purpose: "Rechnung 4712"), Tx(daysAgo: 1000, iban: FakeTransferBank.PayingIban),
        })
        {
            await SetAsync(none);
            Assert.Null(await OneAsync());
        }
        await SetAsync(Tx(daysAgo: 180, purpose: "Rechnung 4712"));
        Assert.Equal("transaction possible", await OneAsync());
        // the same invoice, however old
        await SetAsync(Tx(daysAgo: 1000));
        Assert.Equal("transaction likely", await OneAsync());
        await SetAsync(Tx(daysAgo: 238, iban: null, name: "BEISPIEL GMBH", purpose: "Kundennr.: 10877 / Rechnungsnr.: 20\n260318"));
        Assert.Equal("transaction likely", await OneAsync("KdNr. 10877, ReNr. 20260318"));
        // pending ones count, and so does a split booking, once and as a whole
        var pending = Tx(currency: null);
        pending.Booked = false;
        await SetAsync(pending);
        Assert.Equal("transaction likely", await OneAsync());
        var parent = Tx(cents: 0);
        (parent.Splitted, parent.SplitOriginalAmount) = (SplitState.Parent, -2000);
        var part = Tx();
        (part.Splitted, part.SplitParentId) = (SplitState.Child, parent.Id);
        await SetAsync(parent, part);
        Assert.Equal("transaction likely", await OneAsync());
    }

    [Fact]
    public async Task Own_open_and_unknown_payments_match_and_never_someone_elses()
    {
        var p = await _rig.PayAsync("Rechnung 4711");
        foreach (var state in Enum.GetValues<PaymentState>())
        {
            await using (var db = await _rig.Host.System.CreateDbContextAsync())
                await db.Payments.ExecuteUpdateAsync(s => s.SetProperty(x => x.State, state));
            var found = await MatchesAsync();
            if (state > PaymentState.Unknown)
            {
                Assert.Empty(found);
                continue;
            }
            var m = Assert.Single(found);
            Assert.Equal(("payment", "likely", p.Id.ToString("D"), PaymentText.Of(state)), (m.GetProperty("kind").GetString(),
                m.GetProperty("strength").GetString(), m.GetProperty("paymentId").GetString(), m.GetProperty("state").GetString()));
            Assert.Empty(await MatchesAsync(token: _rig.Token(FakeIdp.BobSub)));
        }
        // An accepted payment's order or booking is shown once.
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
            await db.Payments.ExecuteUpdateAsync(s => s.SetProperty(x => x.State, PaymentState.Accepted));
        await SetAsync(Order(ScheduledPaymentKind.Scheduled));
        Assert.Equal("scheduledTransfer likely", await OneAsync());
        await SetAsync(Tx());
        Assert.Equal("transaction likely", await OneAsync());
    }

    [Fact]
    public async Task Shared_accounts_are_searched_and_invisible_ones_arent()
    {
        await SetAsync(Tx(), Order(ScheduledPaymentKind.Scheduled), Tx(account: AccessWorld.AccountPrivate), Order(ScheduledPaymentKind.Standing, account: AccessWorld.AccountPrivate),
            Tx(account: AccessWorld.AccountBob, owner: _rig.Bob));
        foreach (var id in new[] { AccessWorld.AccountWp, AccessWorld.AccountPrivate, AccessWorld.AccountBob }) await SyncedAsync(id);
        var bob = _rig.Token(FakeIdp.BobSub);
        Assert.Equal(["Bob Giro", "Giro Shared", "Giro Shared"], (await MatchesAsync(token: bob)).Select(m => m.GetProperty("accountName").GetString()).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Equal(["Giro Private", "Giro Private", "Giro Shared", "Giro Shared"],
            (await MatchesAsync()).Select(m => m.GetProperty("accountName").GetString()).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.DoesNotContain("Giro Private", (await SourcesAsync(bob)).Keys, StringComparer.Ordinal);
        Assert.DoesNotContain("Bob Giro", (await SourcesAsync()).Keys, StringComparer.Ordinal);
        Assert.Contains("Giro Shared", (await SourcesAsync(bob)).Keys, StringComparer.Ordinal);
    }

    [Fact]
    public async Task At_most_ten_likely_first_then_by_date()
    {
        await SetAsync([.. Enumerable.Range(1, 8).Select(i => Tx(daysAgo: i, purpose: "x")), .. Enumerable.Range(20, 5).Select(i => Tx(daysAgo: i))]);
        var found = await MatchesAsync();
        Assert.Equal(10, found.Count);
        Assert.Equal([.. Enumerable.Repeat("likely", 5), .. Enumerable.Repeat("possible", 5)], found.Select(m => m.GetProperty("strength").GetString()), StringComparer.Ordinal);
        var dates = found.Select(m => m.GetProperty("date").GetString()).ToList();
        Assert.Equal(dates[..5].OrderDescending(StringComparer.Ordinal), dates[..5], StringComparer.Ordinal);
        Assert.Equal(dates[5..].OrderDescending(StringComparer.Ordinal), dates[5..], StringComparer.Ordinal);
        Assert.Equal(Today.AddDays(-1).ToString("yyyy-MM-dd", null), dates[5]);
    }

    private const string Synced = "2026-11-03T06:00:00+00:00";

    /// <summary>Makes it an open current account that a bank sync keeps up to date, after <paramref name="change"/>.</summary>
    private async Task SyncedAsync(long id, Action<Account>? change = null)
    {
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        var account = await db.Accounts.SingleAsync(a => a.Id == id);
        (account.Type, account.Closed, account.Provider) = ((long)AccountType.Giro, false, "ing");
        account.RefreshTimestamp = DateTimeOffset.Parse(Synced, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeSeconds();
        change?.Invoke(account);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Sources_are_open_current_accounts_that_sync()
    {
        foreach (var change in new Action<Account>[] { a => a.RefreshTimestamp = null, a => a.Type = (long)AccountType.Savings, a => a.Closed = true,
            a => a.Provider = AccountProviders.Manual })
        {
            await SyncedAsync(AccessWorld.AccountWp, change);
            Assert.DoesNotContain("Giro Shared", (await SourcesAsync()).Keys, StringComparer.Ordinal);
        }
        await SyncedAsync(AccessWorld.AccountWp);
        Assert.Equal((Synced, null, null), (await SourcesAsync())["Giro Shared"]);
    }

    private async Task<Dictionary<string, (string?, string?, string?)>> SourcesAsync(string? token = null)
    {
        var (_, json) = await _rig.SendAsync(HttpMethod.Post, "/matches", PaymentRig.Request(), token);
        return json.GetProperty("sources").EnumerateArray().ToDictionary(s => s.GetProperty("accountName").GetString()!,
            s => (s.GetProperty("transactionsAsOf").GetString(), s.GetProperty("standingOrdersAsOf").GetString(), s.GetProperty("scheduledTransfersAsOf").GetString()),
            StringComparer.Ordinal);
    }

    [Fact]
    public async Task Each_kind_of_order_is_known_only_after_a_successful_reading_also_an_empty_one()
    {
        await SyncedAsync(AccessWorld.AccountWp);
        Assert.Equal((Synced, null, null), (await SourcesAsync())["Giro Shared"]);
        var first = new DateTime(2026, 11, 1, 6, 0, 0, DateTimeKind.Utc);
        async Task ReadAsync(AccountRefresh refresh, DateTime at, bool web = false)
        {
            await using var db = await _rig.Host.System.CreateDbContextAsync();
            var account = await db.Accounts.SingleAsync(a => a.Id == AccessWorld.AccountWp);
            if (web) await ScheduledPaymentStore.ApplyWebAsync(db, account, refresh.Scheduled ?? [], at, default);
            else await ScheduledPaymentStore.ApplyAsync(db, account, refresh, at, default);
            await db.SaveChangesAsync();
        }
        await ReadAsync(new AccountRefresh(null, [], [], []), first, web: true); // the website doesn't make them known
        await ReadAsync(new AccountRefresh(null, [], []), first); // skipped or failed
        Assert.Equal((Synced, null, null), (await SourcesAsync())["Giro Shared"]);
        await ReadAsync(new AccountRefresh(null, [], [], []) { ScheduledKinds = [ScheduledPaymentKind.Scheduled] }, first);
        Assert.Equal((Synced, null, "2026-11-01T06:00:00+00:00"), (await SourcesAsync())["Giro Shared"]);
        await ReadAsync(new AccountRefresh(null, [], [], []) { ScheduledKinds = [ScheduledPaymentKind.Standing] }, first.AddDays(1));
        Assert.Equal((Synced, "2026-11-02T06:00:00+00:00", "2026-11-01T06:00:00+00:00"), (await SourcesAsync())["Giro Shared"]);
        await ReadAsync(new AccountRefresh(null, [], [], null, "failed"), first.AddDays(2));
        Assert.Equal((Synced, "2026-11-02T06:00:00+00:00", "2026-11-01T06:00:00+00:00"), (await SourcesAsync())["Giro Shared"]);
    }

    [Fact]
    public async Task Reading_one_kind_keeps_the_stored_orders_of_the_other()
    {
        await SetAsync(Order(ScheduledPaymentKind.Standing), Order(ScheduledPaymentKind.Scheduled));
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
        {
            var account = await db.Accounts.SingleAsync(a => a.Id == AccessWorld.AccountWp);
            await ScheduledPaymentStore.ApplyAsync(db, account, new AccountRefresh(null, [], [], []) { ScheduledKinds = [ScheduledPaymentKind.Standing] }, DateTime.UtcNow, default);
            await db.SaveChangesAsync();
        }
        Assert.Equal("scheduledTransfer likely", await OneAsync());
    }

    [Fact]
    public async Task It_changes_nothing_and_checks_its_fields()
    {
        var body = PaymentRig.Request("5000.00");
        Assert.Equal(HttpStatusCode.OK, (await _rig.SendAsync(HttpMethod.Post, "/matches", body)).Status);
        body["iban"] = "DE00";
        var (status, json) = await _rig.SendAsync(HttpMethod.Post, "/matches", body);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "iban"), (status, json.GetProperty("error").GetProperty("field").GetString()));
        Assert.Empty(_rig.Bank.Browsers);
        Assert.Empty(_rig.Syncs.GetStatuses(_rig.Alice));
        Assert.Empty(await _rig.Store.ListAsync(_rig.Alice));
    }
}
