using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenBudget.Browser;
using OpenBudget.Connectors;
using OpenBudget.Connectors.Ing;
using OpenBudget.Connectors.Sync;
using OpenBudget.Models;
using OpenBudget.Payments;
using Xunit;

#pragma warning disable CA1001 // disposed in DisposeAsync

namespace OpenBudget.Tests.Payments;

/// <summary>Payments against the made-up ING: what is filled in, what stops them, and that Next is never clicked twice.</summary>
public sealed class PaymentRunTests : IAsyncLifetime
{
    private readonly PaymentRig _rig = new();

    public Task InitializeAsync() => _rig.SeedAsync();

    public Task DisposeAsync()
    {
        _rig.Dispose();
        return Task.CompletedTask;
    }

    private FakeTransferBank Bank => _rig.Bank;

    [Fact]
    public async Task A_payment_is_filled_in_checked_submitted_once_and_accepted()
    {
        var p = await _rig.PayAsync();
        Assert.Equal(PaymentState.Accepted, p.State);
        Assert.Equal(PaymentNameCheck.Match, p.NameCheck);
        Assert.Null(p.Reason);
        Assert.Null(p.TransferType);
        Assert.Equal(1, Bank.NextClicks);
        var values = Bank.Browser.Values;
        Assert.Equal(PaymentRig.Recipient, values[IngTransferPage.RecipientField]);
        Assert.Equal(PaymentRig.PayeeIban, values[IngTransferPage.IbanField]);
        Assert.Equal("20,00", values[IngTransferPage.AmountField]);
        Assert.Equal(p.ExecutionDate.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture), values[IngTransferPage.DateField]);
        Assert.Equal(p.Reference, values[IngTransferPage.ReferenceField]);
        Assert.Matches("^OB[0-9A-F]{30}$", p.Reference);
        Assert.Equal(2, Bank.Browser.Clicks.Count); // the account's row and Next, nothing else
        Assert.Equal(IngTransferPage.NextSelector, Bank.Browser.Clicks[1]);
    }

    [Fact]
    public async Task While_the_app_asks_only_a_matching_page_says_yes()
    {
        Bank.ApproveAfter = 0;
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        await _rig.WaitAsync(id, p => p.Approval == PaymentApproval.Yes);
        var (_, json) = await _rig.GetAsync(id);
        Assert.Equal("awaitingApproval", json.GetProperty("state").GetString());
        Assert.Equal("yes", json.GetProperty("approve").GetString());
        Assert.Equal("match", json.GetProperty("nameCheck").GetString());

        var p = await _rig.DoneAsync(id); // nobody approved: not known
        Assert.Equal(PaymentState.Unknown, p.State);
        Assert.Equal("wait", (await _rig.GetAsync(id)).Json.GetProperty("approve").GetString());
        Assert.Equal(1, Bank.NextClicks);
    }

    public static TheoryData<string, string> NameTexts => new()
    {
        { "success", "Der Name stimmt nicht mit dem Kontoinhaber überein" },
        { "success", "Der Name stimmt mit dem Kontoinhaber nicht überein" },
        { "success", "Der Name stimmt mit dem Kontoinhaber nahezu überein" },
        { "warning", "Der Name stimmt mit dem Kontoinhaber überein" },
        { "info", "Eine Prüfung ist nicht möglich" },
        { "success", "" },
    };

    [Theory]
    [MemberData(nameof(NameTexts))]
    public async Task Any_other_name_check_says_no(string type, string text)
    {
        Bank.ApproveAfter = 0;
        Bank.Notes.Clear();
        Bank.Notes.Add((type, text));
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        var p = await _rig.WaitAsync(id, p => p.Approval == PaymentApproval.No);
        Assert.Equal((PaymentState.AwaitingApproval, PaymentReason.NameCheck, PaymentNameCheck.Unclear), (p.State, p.Reason!.Value, p.NameCheck!.Value));
        Assert.Equal(PaymentState.Unknown, (await _rig.DoneAsync(id)).State);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task A_missing_or_second_name_check_says_no(int notes)
    {
        Bank.ApproveAfter = 0;
        while (Bank.Notes.Count < notes) Bank.Notes.Add(Bank.Notes[0]);
        if (notes == 0) Bank.Notes.Clear();
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        Assert.Equal(PaymentReason.NameCheck, (await _rig.WaitAsync(id, p => p.Approval == PaymentApproval.No)).Reason);
        await _rig.DoneAsync(id);
    }

    [Theory]
    [InlineData("Zahlungsempfänger", "Jemand anderes")]
    [InlineData("IBAN", FakeTransferBank.PayingIban)]
    [InlineData("IBAN", "DE89 **** 00")]
    [InlineData("Betrag", "20,01 EUR")]
    [InlineData("Betrag", "20.00 USD")]
    [InlineData("Ausführung am", "01.01.2030")]
    [InlineData("Ausführung am", "sofort")]
    [InlineData("Referenz", "NOTPROVIDED")]
    [InlineData("Verwendungszweck", "Etwas anderes")]
    [InlineData("Bank", null)]
    [InlineData("Auftraggeber", "")]
    public async Task A_different_or_incomplete_summary_is_never_approved_or_accepted(string label, string? value)
    {
        Bank.Summary = rows =>
        {
            rows.RemoveAll(r => r[0] == label);
            rows.Add([label, value]);
        };
        Bank.ApproveAfter = 0;
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        Assert.Equal(PaymentReason.SummaryMismatch, (await _rig.WaitAsync(id, p => p.Approval == PaymentApproval.No)).Reason);
        // "Vielen Dank" for that transfer isn't this payment's result
        Bank.ApproveAfter = 1;
        var p = await _rig.DoneAsync(id);
        Assert.Equal((PaymentState.Unknown, PaymentReason.SummaryMismatch), (p.State, p.Reason!.Value));
        Assert.Equal(1, Bank.NextClicks);
    }

    [Theory]
    [InlineData("Referenz")]
    [InlineData("Betrag")]
    public async Task A_missing_or_repeated_label_isnt_accepted(string label)
    {
        Bank.Summary = rows => rows.RemoveAll(r => r[0] == label);
        Assert.Equal((PaymentState.Unknown, PaymentReason.SummaryMismatch), StateOf(await _rig.PayAsync("a")));
        Bank.Summary = rows => rows.Add(rows.First(r => r[0] == label));
        Assert.Equal((PaymentState.Unknown, PaymentReason.SummaryMismatch), StateOf(await _rig.PayAsync("b")));
        Bank.Summary = rows => rows.Add(["Verwendungszweck", "c"]);
        Assert.Equal(PaymentState.Accepted, (await _rig.PayAsync("c")).State);
    }

    private static (PaymentState, PaymentReason) StateOf(Payment p) => (p.State, p.Reason!.Value);

    [Theory]
    [InlineData("Other", "Vielen Dank")]
    [InlineData("SignIn", "Vielen Dank")]
    [InlineData("Confirmation", "Der Auftrag wurde abgelehnt")]
    public async Task A_rejection_expiry_or_unknown_page_is_unknown_never_failed(string page, string heading)
    {
        Bank.AfterApproval = Enum.Parse<FakePage>(page);
        Bank.Heading = heading;
        var p = await _rig.PayAsync();
        Assert.Equal((PaymentState.Unknown, PaymentReason.PageChanged), StateOf(p));
        Assert.Equal(1, Bank.NextClicks);
    }

    [Fact]
    public async Task Another_host_never_shows_a_result()
    {
        Bank.AppsOrigin = "https://apps.ing.de.example.test";
        Bank.AfterNext = FakePage.Confirmation;
        Assert.Equal(PaymentState.Unknown, (await _rig.PayAsync("a")).State);
        Bank.AppsOrigin = "http://apps.ing.de";
        Assert.Equal(PaymentState.Unknown, (await _rig.PayAsync("b")).State);
    }

    // ---- ING's instant transfer and refusals ----

    [Fact]
    public async Task A_ticked_instant_transfer_is_unticked_before_Next()
    {
        (Bank.Checkboxes, Bank.Ticked) = (1, true);
        var p = await _rig.PayAsync();
        Assert.Equal(PaymentState.Accepted, p.State);
        Assert.False(Bank.Ticked);
        Assert.Equal((1, 1), (Bank.Unticks, Bank.NextClicks));

        // an unticked one is left alone
        Assert.Equal(PaymentState.Accepted, (await _rig.PayAsync("b")).State);
        Assert.Equal((1, 2), (Bank.Unticks, Bank.NextClicks));
    }

    [Theory]
    [InlineData(2, false, true)]
    [InlineData(2, true, true)]
    [InlineData(1, true, false)]
    public async Task Several_checkboxes_or_one_that_stays_ticked_stop_before_Next(int checkboxes, bool ticked, bool canUntick)
    {
        (Bank.Checkboxes, Bank.Ticked, Bank.CanUntick) = (checkboxes, ticked, canUntick);
        var p = await _rig.PayAsync();
        Assert.Equal((PaymentState.Failed, PaymentReason.PageChanged), StateOf(p));
        Assert.False(p.MayBeSubmitted);
        Assert.Equal(0, Bank.NextClicks);
        Assert.Equal(checkboxes == 1 ? 1 : 0, Bank.Unticks);
    }

    [Fact]
    public async Task An_ordinary_transfer_waits_on_INGs_summary_without_clicking_and_is_accepted_on_its_success()
    {
        (Bank.Checkboxes, Bank.Ticked) = (1, true);
        (Bank.AfterNext, Bank.AfterApproval, Bank.ApproveAfter) = (FakePage.BankSummary, FakePage.BankConfirmation, 0);
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        var p = await _rig.WaitAsync(id, p => p.Approval == PaymentApproval.Yes);
        Assert.Equal((PaymentState.AwaitingApproval, (PaymentNameCheck?)PaymentNameCheck.Match), (p.State, p.NameCheck));
        var json = (await _rig.GetAsync(id)).Json;
        Assert.Equal(("yes", false), (json.GetProperty("approve").GetString(), json.GetProperty("instant").GetBoolean()));
        Assert.Equal("match", json.GetProperty("nameCheck").GetString());

        Bank.Browser.GoTo(FakePage.BankConfirmation); // the user approved, and the page submitted itself
        p = await _rig.DoneAsync(id);
        Assert.Equal(PaymentState.Accepted, p.State);
        Assert.Equal(1, Bank.NextClicks);
        Assert.Equal(2, Bank.Browser.Clicks.Count); // the account's row and Next: Ausführen never
        Assert.False(Bank.Ticked);
    }

    [Theory]
    [InlineData]
    [InlineData("warning")]
    [InlineData("info")]
    [InlineData("success", "success")]
    [InlineData("success", "info")]
    public async Task INGs_summary_without_exactly_one_successful_name_check_is_never_approved(params string[] names)
    {
        (Bank.AfterNext, Bank.ApproveAfter) = (FakePage.BankSummary, 0);
        Bank.BankNames.Clear();
        Bank.BankNames.AddRange(names);
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        var p = await _rig.WaitAsync(id, p => p.Approval == PaymentApproval.No);
        Assert.Equal((PaymentReason.NameCheck, PaymentNameCheck.Unclear), (p.Reason!.Value, p.NameCheck!.Value));
        Assert.Equal(PaymentState.Unknown, (await _rig.DoneAsync(id)).State);
    }

    [Fact]
    public async Task INGs_name_warning_waits_for_its_owner_and_fails_unanswered_without_going_on()
    {
        _rig.Options.OpenLimit = TimeSpan.FromSeconds(2);
        Bank.AfterNext = FakePage.NameWarning;
        Bank.NoticeText = "Der Name stimmt nicht überein: " + PaymentRig.Recipient + ". Weiter auf eigenes Risiko.";
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        var waiting = await _rig.WaitAsync(id, p => p.State == PaymentState.NeedsUser);
        Assert.Equal((PaymentReason.NameCheck, PaymentNameCheck.NoMatch), (waiting.Reason, waiting.NameCheck));
        var json = (await _rig.GetAsync(id)).Json;
        Assert.Equal("Der Name stimmt nicht überein: …. Weiter auf eigenes Risiko.", json.GetProperty("message").GetString());
        var p = await _rig.DoneAsync(id);
        Assert.Equal((PaymentState.Failed, PaymentReason.NameCheck), StateOf(p)); // nothing was submitted
        Assert.Equal((1, 0), (Bank.NextClicks, Bank.AnywayClicks));
        Assert.Equal(FakePage.NameWarning, Bank.Browser.Page);
    }

    [Fact]
    public async Task The_owner_goes_on_past_INGs_name_warning_and_the_approval_follows()
    {
        _rig.Options.OpenLimit = TimeSpan.FromSeconds(10);
        (Bank.AfterNext, Bank.AfterApproval) = (FakePage.NameWarning, FakePage.BankConfirmation);
        Bank.BankNames.Clear();
        Bank.BankNames.Add("warning");
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        await _rig.WaitAsync(id, p => p.State == PaymentState.NeedsUser);
        Assert.Equal(HttpStatusCode.Conflict, (await _rig.SendAsync(HttpMethod.Post, $"/payments/{id:D}/name", new { option = 0 })).Status);
        Assert.False(await _rig.Service.ContinueAnywayAsync(_rig.Bob, id));
        Assert.Equal(HttpStatusCode.OK, (await _rig.SendAsync(HttpMethod.Post, $"/payments/{id:D}/continue")).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _rig.SendAsync(HttpMethod.Post, $"/payments/{id:D}/continue")).Status);
        Assert.Equal(1, Bank.AnywayClicks);
        var p = await _rig.DoneAsync(id);
        Assert.Equal(PaymentState.Accepted, p.State); // approved in the app
    }

    [Fact]
    public async Task A_payment_waiting_at_INGs_name_check_can_be_cancelled()
    {
        _rig.Options.OpenLimit = TimeSpan.FromSeconds(10);
        Bank.AfterNext = FakePage.NameWarning;
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        await _rig.WaitAsync(id, p => p.State == PaymentState.NeedsUser);
        Assert.Equal(HttpStatusCode.OK, (await _rig.SendAsync(HttpMethod.Post, $"/payments/{id:D}/cancel")).Status);
        Assert.Equal(PaymentState.Cancelled, (await _rig.DoneAsync(id)).State);
        Assert.Equal(0, Bank.AnywayClicks);
    }

    [Fact]
    public async Task INGs_choice_of_the_name_waits_for_its_owner_and_shows_both_names()
    {
        _rig.Options.OpenLimit = TimeSpan.FromSeconds(10);
        (Bank.AfterNext, Bank.AfterApproval) = (FakePage.NameChoice, FakePage.BankConfirmation);
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        var p = await _rig.WaitAsync(id, p => p.State == PaymentState.NeedsUser);
        Assert.Equal((PaymentState.NeedsUser, PaymentReason.NameCheck), StateOf(p));
        Assert.Equal(PaymentNameCheck.Near, p.NameCheck);
        Assert.Equal(PaymentApproval.Wait, p.Approval);
        Assert.Equal(string.Join('\n', Bank.NameOptions), _rig.Store.Message(p));
        var json = (await _rig.GetAsync(id)).Json;
        Assert.Equal(("needsUser", "nameCheck", "near"), (json.GetProperty("state").GetString(), json.GetProperty("reason").GetString(), json.GetProperty("nameCheck").GetString()));

        // the app chooses nothing: only Next was clicked
        await Task.Delay(_rig.Options.PollInterval * 4);
        Assert.Equal(1, Bank.NextClicks);
        Assert.Equal(2, Bank.Browser.Clicks.Count);
        Assert.Equal(FakePage.NameChoice, Bank.Browser.Page);

        // the owner takes over and chooses; a matching summary needs nobody any more, and an unknown page in between
        // doesn't ask for help again
        Assert.True(await UntilAsync(() => _rig.Service.TakeOverAsync(_rig.Alice, id)));
        Bank.ApproveAfter = 0;
        Bank.Browser.GoTo(FakePage.BankSummary);
        var waiting = await _rig.WaitAsync(id, p => p.State == PaymentState.AwaitingApproval);
        Assert.Equal((PaymentApproval.Yes, PaymentNameCheck.Match), (waiting.Approval, waiting.NameCheck));
        Bank.Browser.GoTo(FakePage.Other);
        await Task.Delay(_rig.Options.UnknownPageAfter * 2 + _rig.Options.PollInterval * 4);
        var unknown = (await _rig.Store.GetAsync(_rig.Alice, id))!;
        Assert.Equal((PaymentState.AwaitingApproval, PaymentApproval.Wait), (unknown.State, unknown.Approval));
        Bank.Browser.GoTo(FakePage.BankConfirmation);
        Assert.Equal(PaymentState.Accepted, (await _rig.DoneAsync(id)).State);
    }

    [Fact]
    public async Task The_owner_chooses_the_name_through_the_API_and_the_app_goes_on()
    {
        _rig.Options.OpenLimit = TimeSpan.FromSeconds(10);
        (Bank.AfterNext, Bank.AfterApproval) = (FakePage.NameChoice, FakePage.BankConfirmation);
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        await _rig.WaitAsync(id, p => p.State == PaymentState.NeedsUser);
        var json = (await _rig.GetAsync(id)).Json;
        Assert.Equal(Bank.NameOptions, json.GetProperty("nameOptions").EnumerateArray().Select(o => o.GetString()), StringComparer.Ordinal);

        Assert.Equal(HttpStatusCode.BadRequest, (await _rig.SendAsync(HttpMethod.Post, $"/payments/{id:D}/name", new { option = 2 })).Status);
        Assert.False(await _rig.Service.ChooseNameAsync(_rig.Bob, id, 0)); // only its owner
        var (status, chosen) = await _rig.SendAsync(HttpMethod.Post, $"/payments/{id:D}/name", new { option = 0 });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(JsonValueKind.Null, chosen.GetProperty("nameOptions").ValueKind);
        Assert.Equal(0, Bank.ChosenName);
        // once only
        Assert.Equal(HttpStatusCode.Conflict, (await _rig.SendAsync(HttpMethod.Post, $"/payments/{id:D}/name", new { option = 1 })).Status);

        var p = await _rig.DoneAsync(id);
        Assert.Equal((PaymentState.Accepted, PaymentNameCheck.Match), (p.State, p.NameCheck));
        Assert.Equal(1, Bank.NextClicks);
    }

    [Fact]
    public async Task The_name_on_file_becomes_the_recipient_and_INGs_summary_with_it_matches()
    {
        _rig.Options.OpenLimit = TimeSpan.FromSeconds(10);
        (Bank.AfterNext, Bank.AfterApproval, Bank.ApproveAfter) = (FakePage.NameChoice, FakePage.BankConfirmation, 0);
        Bank.NameOptions[0] = "Erika Musterfrau GmbH - Hinterlegter Empfängername";
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        await _rig.WaitAsync(id, p => p.State == PaymentState.NeedsUser);
        Bank.BankText = "Überweisungsdaten Empfänger Erika Musterfrau GmbH IBAN DE89 3704 0044 0532 0130 00 Betrag "
            + $"{Bank.Browser.Values[IngTransferPage.AmountField]} € Ausführung am {Bank.Browser.Values[IngTransferPage.DateField]} Freigabe";
        Assert.True(await _rig.Service.ChooseNameAsync(_rig.Alice, id, 0));
        var p = await _rig.WaitAsync(id, p => p.Approval == PaymentApproval.Yes);
        Assert.Equal((PaymentState.AwaitingApproval, "Erika Musterfrau GmbH"), (p.State, _rig.Store.Details(p)!.Recipient));
        Assert.Equal("Erika Musterfrau GmbH", (await _rig.GetAsync(id)).Json.GetProperty("recipient").GetString());
        Bank.Browser.GoTo(FakePage.BankConfirmation);
        Assert.Equal(PaymentState.Accepted, (await _rig.DoneAsync(id)).State);
    }

    [Theory]
    [InlineData("Lisa Hilbert - Hinterlegter Empfängername", "Lisa Hilbert")]
    [InlineData("Dr. Meindl u. Partner - Ihre Eingabe", "Dr. Meindl u. Partner")]
    [InlineData("Hans-Peter Muster - Ihre Eingabe", "Hans-Peter Muster")]
    [InlineData("Nur ein Name", null)]
    [InlineData("Sehr lange… - Ihre Eingabe", null)]
    public void The_name_of_an_option_is_its_text_before_INGs_note(string option, string? name) =>
        Assert.Equal(name, IngTransferPage.OptionName(option));

    [Fact]
    public async Task A_choice_of_the_name_that_doesnt_move_on_needs_the_owner()
    {
        _rig.Options.OpenLimit = TimeSpan.FromSeconds(10);
        (Bank.AfterNext, Bank.AfterNameChoice) = (FakePage.NameChoice, FakePage.NameChoice);
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        await _rig.WaitAsync(id, p => p.State == PaymentState.NeedsUser);
        Assert.True(await _rig.Service.ChooseNameAsync(_rig.Alice, id, 1));
        var p = await _rig.WaitAsync(id, p => p.State == PaymentState.NeedsUser && p.Reason == PaymentReason.PageChanged);
        Assert.Null(_rig.Store.NameOptions(p));
        Assert.True(await UntilAsync(() => _rig.Service.TakeOverAsync(_rig.Alice, id)));
    }

    [Fact]
    public async Task A_page_with_one_radio_or_three_isnt_INGs_choice_of_the_name()
    {
        _rig.Options.OpenLimit = TimeSpan.FromSeconds(3);
        Bank.AfterNext = FakePage.NameChoice;
        Bank.NameOptions.Add("Noch einer");
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        var p = await _rig.DoneAsync(id);
        Assert.NotEqual(PaymentNameCheck.Near, p.NameCheck);
        Assert.NotEqual(PaymentReason.NameCheck, p.Reason);
    }

    [Fact]
    public async Task INGs_summary_stays_pending_while_its_prompt_stays_the_same()
    {
        (Bank.AfterNext, Bank.ApproveAfter) = (FakePage.BankSummary, 0);
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        await _rig.WaitAsync(id, p => p.Approval == PaymentApproval.Yes);
        var p = await _rig.DoneAsync(id); // nobody approved or declined: not known
        Assert.Equal((PaymentState.Unknown, PaymentReason.Connection), StateOf(p));
    }

    [Fact]
    public async Task Declined_in_the_app_on_INGs_summary_fails_it_with_its_text()
    {
        (Bank.AfterNext, Bank.AfterApproval, Bank.ApproveAfter) = (FakePage.BankSummary, FakePage.BankDeclined, 3);
        Bank.NoticeText = "Der Auftrag wurde abgebrochen.";
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        var p = await _rig.DoneAsync(id);
        Assert.Equal((PaymentState.Failed, PaymentReason.Rejected), StateOf(p));
        Assert.Equal(1, Bank.NextClicks);
        var json = (await _rig.GetAsync(id)).Json;
        Assert.Equal(("rejected", "Der Auftrag wurde abgebrochen."), (json.GetProperty("reason").GetString(), json.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task INGs_summary_without_the_payments_values_is_never_approved()
    {
        (Bank.AfterNext, Bank.ApproveAfter, Bank.BankText) = (FakePage.BankSummary, 0, "Überweisungsdaten Freigabe");
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        var p = await _rig.WaitAsync(id, p => p.Approval == PaymentApproval.No);
        Assert.Equal(PaymentReason.SummaryMismatch, p.Reason);
        Assert.Equal(PaymentState.Unknown, (await _rig.DoneAsync(id)).State);
    }

    [Fact]
    public async Task Anything_but_INGs_success_after_its_summary_is_unknown_with_the_pages_text()
    {
        (Bank.AfterNext, Bank.AfterApproval, Bank.MainText) = (FakePage.BankSummary, FakePage.Other, "Sie haben die Freigabe abgebrochen");
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        Assert.Equal(PaymentState.Unknown, (await _rig.DoneAsync(id)).State);
        Assert.Equal("Sie haben die Freigabe abgebrochen", (await _rig.GetAsync(id)).Json.GetProperty("message").GetString());
        Assert.Equal(1, Bank.NextClicks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_instant_transfer_keeps_or_ticks_INGs_checkbox(bool ticked)
    {
        (Bank.Checkboxes, Bank.Ticked) = (1, ticked);
        var id = Guid.NewGuid();
        var request = PaymentRig.Request();
        request["instant"] = true;
        Assert.Equal(System.Net.HttpStatusCode.Accepted, (await _rig.PutAsync(id, request)).Status);
        var p = await _rig.DoneAsync(id);
        Assert.Equal((PaymentState.Accepted, true), (p.State, p.Instant));
        Assert.True(Bank.Ticked);
        Assert.Equal(ticked ? 0 : 1, Bank.Unticks);
        Assert.True((await _rig.GetAsync(id)).Json.GetProperty("instant").GetBoolean());
        // the same request again is the same payment, and one without "instant" isn't
        Assert.Equal(System.Net.HttpStatusCode.OK, (await _rig.PutAsync(id, request)).Status);
        request.Remove("instant");
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await _rig.PutAsync(id, request)).Status);
    }

    [Fact]
    public async Task An_instant_transfer_without_the_checkbox_or_another_checkbox_stops_before_Next()
    {
        var request = PaymentRig.Request();
        request["instant"] = true;
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, request);
        Assert.Equal((PaymentState.Failed, PaymentReason.PageChanged), StateOf(await _rig.DoneAsync(id)));

        (Bank.Checkboxes, Bank.Ticked, Bank.InstantBox) = (1, false, false);
        Assert.Equal((PaymentState.Failed, PaymentReason.PageChanged), StateOf(await _rig.PayAsync("b")));
        Assert.Equal(0, Bank.NextClicks);

        request["instant"] = "yes";
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await _rig.PutAsync(Guid.NewGuid(), request)).Status);
    }

    [Fact]
    public async Task A_field_ING_marks_invalid_after_Next_fails_it_with_its_message_and_the_next_date()
    {
        var id = Guid.NewGuid();
        var request = PaymentRig.Request();
        var date = DateOnly.ParseExact((string)request["executionDate"]!, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        static string D(DateOnly d) => d.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture);
        Bank.RefuseOnNext[IngTransferPage.DateField] = $"Das gewählte Datum ({D(date)}) ist kein Geschäftstag  für {PaymentRig.Recipient} "
            + $"(DE89 3704 0044 0532 0130 00). Der nächstmögliche Termin ist der {D(date.AddDays(3))}, nicht der {D(date.AddDays(-1))}.";
        await _rig.PutAsync(id, request);
        var p = await _rig.DoneAsync(id);
        Assert.Equal((PaymentState.Failed, PaymentReason.Refused), StateOf(p));
        Assert.Equal(date.AddDays(3), p.SuggestedDate);
        Assert.Equal(1, Bank.NextClicks);
        Assert.Equal(FakePage.Form, Bank.Browser.Page);
        Assert.Single(Bank.Browser.Clicks, IngTransferPage.NextSelector); // nothing else on the page after it, no Ausführen

        var json = (await _rig.GetAsync(id)).Json;
        Assert.Equal(("failed", "refused"), (json.GetProperty("state").GetString(), json.GetProperty("reason").GetString()));
        Assert.Equal($"Das gewählte Datum ({D(date)}) ist kein Geschäftstag für … (…). Der nächstmögliche Termin ist der {D(date.AddDays(3))}, nicht der {D(date.AddDays(-1))}.",
            json.GetProperty("message").GetString());
        Assert.Equal(date.AddDays(3).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), json.GetProperty("suggestedDate").GetString());
    }

    [Fact]
    public async Task A_refusal_without_a_later_date_or_text_and_one_before_Next()
    {
        Bank.RefuseOnNext[IngTransferPage.AmountField] = "";
        var p = await _rig.PayAsync();
        Assert.Equal((PaymentState.Failed, PaymentReason.Refused, (DateOnly?)null), (p.State, p.Reason!.Value, p.SuggestedDate));
        Assert.Equal("", _rig.Store.Message(p));

        // already marked before Next: never clicked
        Bank.RefuseOnNext.Clear();
        Bank.Invalid[IngTransferPage.IbanField] = new string('x', 400);
        p = await _rig.PayAsync("b");
        Assert.Equal((PaymentState.Failed, PaymentReason.Refused), StateOf(p));
        Assert.False(p.MayBeSubmitted);
        Assert.Equal(1, Bank.NextClicks);
        Assert.Equal(IngTransferPage.MessageLength, _rig.Store.Message(p)!.Length);
    }

    [Fact]
    public async Task An_unknown_page_after_Next_is_unknown_with_its_text()
    {
        Bank.AfterNext = FakePage.Other;
        Bank.MainText = "Ups da ist etwas schief gelaufen. Schalten Sie die Echtzeitüberweisung bitte aus. " + PaymentRig.PayeeIban;
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        var p = await _rig.DoneAsync(id);
        Assert.Equal((PaymentState.Unknown, PaymentReason.PageChanged), StateOf(p));
        Assert.Equal(1, Bank.NextClicks);
        var json = (await _rig.GetAsync(id)).Json;
        Assert.Equal("Ups da ist etwas schief gelaufen. Schalten Sie die Echtzeitüberweisung bitte aus. …", json.GetProperty("message").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, json.GetProperty("suggestedDate").ValueKind);
    }

    [Fact]
    public async Task A_declined_approval_passes_the_pages_text_on()
    {
        Bank.AfterApproval = FakePage.Other;
        Bank.MainText = "Sie haben die Freigabe abgebrochen";
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        Assert.Equal(PaymentState.Unknown, (await _rig.DoneAsync(id)).State);
        Assert.Equal("Sie haben die Freigabe abgebrochen", (await _rig.GetAsync(id)).Json.GetProperty("message").GetString());
    }

    [Fact]
    public async Task An_accepted_payment_has_no_message()
    {
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        Assert.Equal(PaymentState.Accepted, (await _rig.DoneAsync(id)).State);
        var json = (await _rig.GetAsync(id)).Json;
        Assert.Equal(System.Text.Json.JsonValueKind.Null, json.GetProperty("message").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, json.GetProperty("suggestedDate").ValueKind);
    }

    // ---- before Next ----

    [Fact]
    public async Task A_missing_account_header_stops_for_the_owner_and_a_wrong_one_ends_it()
    {
        Bank.Headers.Clear();
        Assert.Equal((PaymentState.Failed, PaymentReason.AccountMismatch), StateOf(await _rig.PayAsync("a")));
        Assert.All(Bank.Browser.Values.Values, v => Assert.NotEqual("", v, StringComparer.Ordinal)); // filled in, so the owner could have gone on
        Bank.Headers.AddRange([FakeTransferBank.PayingIban, FakeTransferBank.PayingIban]);
        Assert.Equal((PaymentState.Failed, PaymentReason.AccountMismatch), StateOf(await _rig.PayAsync("b")));
        Bank.Headers.Clear();
        Bank.Headers.Add("DE89 3704 0044 0532 0130 00");
        Assert.Equal((PaymentState.Failed, PaymentReason.AccountMismatch), StateOf(await _rig.PayAsync("c")));
        Assert.All(Bank.Browser.Values.Values, v => Assert.Equal("", v)); // nothing was typed
        Assert.Equal(0, Bank.NextClicks);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task The_account_is_found_by_its_full_iban(int rows)
    {
        Bank.OverviewIbans.RemoveAll(i => i == FakeTransferBank.PayingIban);
        for (var i = 0; i < rows; i++) Bank.OverviewIbans.Add(FakeTransferBank.PayingIban);
        Assert.Equal((PaymentState.Failed, PaymentReason.AccountMismatch), StateOf(await _rig.PayAsync()));
        Assert.Empty(Bank.Browser.Clicks);
    }

    [Fact]
    public void The_log_says_how_the_summary_differs_without_its_text()
    {
        var d = new PaymentDetails("Beispiel GmbH", PaymentRig.PayeeIban, "20.00", "EUR", "Rechnung 4711");
        static string?[][] Rows(string recipient, string purpose) =>
        [
            ["Auftraggeber", "Geheim Name"], ["Zahlungsempfänger", recipient], ["IBAN", PaymentRig.PayeeIban], ["Bank", "Geheim Bank"],
            ["Betrag", "20,00 EUR"], ["Ausführung am", "15.12.2026"], ["Referenz:", "OB1"], ["Verwendungszweck", purpose], ["Geheim Label", "x"],
        ];
        var date = new DateOnly(2026, 12, 15);
        Assert.Equal("lines=9 other=1", IngTransferPage.Problems(Rows("Beispiel GmbH", "Rechnung 4711"), d, date, "OB1"));
        var log = IngTransferPage.Problems(Rows("Beispiel GmbH Beispiel GmbH", "Geheim"), d, date, "OB1");
        Assert.Equal("lines=9 other=1; recipient: length=27 wanted=13 sameCompact=no contains=yes twice=yes starts=yes; "
            + "purpose: length=6 wanted=13 sameCompact=no contains=no twice=no starts=no", log);
        Assert.Equal("lines=0 other=0; payer: found=0 empty=no", IngTransferPage.Problems([], d, date, "OB1").Split("; recipient")[0]);
        Assert.Equal("no readable list", IngTransferPage.Problems(null, d, date, "OB1"));
    }

    [Fact]
    public async Task Only_known_formatting_differences_are_accepted()
    {
        Bank.Rewrite = (f, v) => f == IngTransferPage.IbanField ? "DE89 3704 0044 0532 0130 00" : f == IngTransferPage.AmountField ? "1.000,00" : v;
        Assert.Equal(PaymentState.Accepted, (await _rig.PayAsync(amount: "1000.00")).State);
        Assert.Equal(1, Bank.NextClicks);
    }

    [Fact]
    public async Task Every_changed_value_stops_before_Next()
    {
        foreach (var (field, i) in IngTransferPage.Fields.Select((f, i) => (f, i)))
        {
            foreach (var changed in new[] { "", "x", FakeTransferBank.PayingIban, "02.01.2031" })
            {
                Bank.Rewrite = (f, v) => f == field ? changed : v;
                Assert.Equal((PaymentState.Failed, PaymentReason.ValueMismatch), StateOf(await _rig.PayAsync($"Zweck {i} {changed.Length}")));
            }
        }
        Bank.Rewrite = (f, v) => f == IngTransferPage.AmountField ? "20" : v;
        Assert.Equal(PaymentReason.ValueMismatch, (await _rig.PayAsync("ohne Cent")).Reason);
        Assert.Equal(0, Bank.NextClicks);
    }

    [Fact]
    public async Task Missing_or_repeated_fields_and_links_stop_before_Next()
    {
        foreach (var field in IngTransferPage.Fields)
        {
            foreach (var count in new[] { 0, 2 })
            {
                Bank.FieldCounts[field] = count;
                Assert.Equal((PaymentState.Failed, PaymentReason.PageChanged), StateOf(await _rig.PayAsync(field.Length + " " + count + field[^3..])));
            }
            Bank.FieldCounts.Clear();
        }
        foreach (var text in new[] { "Terminüberweisungen", "Neue Terminüberweisung" })
        {
            foreach (var count in new[] { 0, 2 })
            {
                Bank.Links = t => t == text ? count : 1;
                Assert.Equal((PaymentState.Failed, PaymentReason.PageChanged), StateOf(await _rig.PayAsync(text + count)));
            }
        }
        Assert.Equal(0, Bank.NextClicks);
    }

    [Fact]
    public async Task A_value_that_changes_while_submitting_is_saved_is_not_submitted()
    {
        // The form's second check comes after the save: no click, but it counts as unknown.
        Bank.Before = async (step, b) =>
        {
            if (step != "page" || b.Page != FakePage.Form) return;
            if ((await _rig.Store.ListAsync(_rig.Alice))[0].State == PaymentState.Submitting) b.Values[IngTransferPage.AmountField] = "99,00";
        };
        var p = await _rig.PayAsync();
        Assert.Equal((PaymentState.Unknown, PaymentReason.ValueMismatch), StateOf(p));
        Assert.Equal(0, Bank.NextClicks);
    }

    // ---- never twice ----

    [Theory]
    [InlineData("throw")]
    [InlineData("lose")]
    [InlineData("hang")]
    [InlineData("restart")]
    public async Task Next_is_clicked_at_most_once_whatever_fails_at_whichever_step(string failure)
    {
        _rig.Options.OpenLimit = TimeSpan.FromMilliseconds(100);
        _rig.Options.StepTimeout = TimeSpan.FromMilliseconds(30);
        _rig.Options.PageTimeout = TimeSpan.FromMilliseconds(60);
        var states = new HashSet<PaymentState>();
        for (var at = 0; at < 60; at++)
        {
            var clicks = Bank.NextClicks;
            var step = -1;
            Bank.Before = async (_, b) =>
            {
                if (Interlocked.Increment(ref step) != at) return;
                await FailAsync(failure, b);
            };
            var p = await _rig.PayAsync($"Schritt {at}");
            var clicked = Bank.NextClicks - clicks;
            Assert.InRange(clicked, 0, 1);
            Assert.True(clicked == 0 || p.State is PaymentState.Unknown or PaymentState.Accepted, $"step {at}: {p.State} after a click");
            Assert.True(p.State is PaymentState.Unknown or PaymentState.Accepted or PaymentState.Failed);
            states.Add(p.State);
            if (step < at) break; // it ended before this step
        }
        Assert.Contains(PaymentState.Failed, states);
    }

    private async Task FailAsync(string failure, FakeTransferBrowser browser)
    {
        switch (failure)
        {
            case "throw": throw new BrowserActionException("lost");
            case "lose":
                browser.Lost = true;
                break;
            case "hang":
                await Task.Delay(120);
                break;
            default:
                // what a new process does with this database, while the old one still runs
                await _rig.Store.EndAfterRestartAsync(CancellationToken.None);
                break;
        }
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("lose")]
    [InlineData("hang")]
    [InlineData("restart")]
    public async Task A_failure_after_the_click_is_never_failed(string failure)
    {
        Bank.ApproveAfter = 0;
        _rig.Options.StepTimeout = TimeSpan.FromMilliseconds(50);
        Bank.AfterClick = b => FailAsync(failure, b);
        Assert.Equal(PaymentState.Unknown, (await _rig.PayAsync()).State);
        Assert.Equal(1, Bank.NextClicks);
    }

    [Fact]
    public async Task A_start_ends_what_was_open_by_whether_it_may_have_been_submitted()
    {
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        var expected = new Dictionary<Guid, PaymentState>();
        foreach (var state in Enum.GetValues<PaymentState>())
        {
            foreach (var submitted in new[] { false, true })
            {
                // submitting always comes with the mark, and the steps before it never do
                if (submitted != (state is PaymentState.Submitting or PaymentState.AwaitingApproval) && state != PaymentState.NeedsUser) continue;
                var id = Guid.NewGuid();
                db.Payments.Add(new Payment
                {
                    Id = id,
                    OwnerUserId = _rig.Alice,
                    DetailsHash = "x",
                    Reference = PaymentStore.ReferenceOf(id),
                    State = state,
                    MayBeSubmitted = submitted,
                });
                expected[id] = state >= PaymentState.Unknown ? state : submitted ? PaymentState.Unknown : PaymentState.Failed;
            }
        }
        await db.SaveChangesAsync();
        await _rig.Service.StartAsync(CancellationToken.None);
        foreach (var (id, state) in expected)
        {
            var p = (await _rig.Store.GetAsync(_rig.Alice, id))!;
            Assert.Equal(state, p.State);
            Assert.Equal(PaymentApproval.Wait, p.Approval);
        }
        Assert.Equal(3, await db.Payments.AsNoTracking().CountAsync(p => p.State == PaymentState.Unknown && p.Reason == PaymentReason.Restarted));
        Assert.Empty(Bank.Browsers); // nothing is resumed
    }

    [Fact]
    public async Task Stopping_the_app_ends_payments()
    {
        Bank.ApproveAfter = 0;
        _rig.Options.OpenLimit = TimeSpan.FromMinutes(1);
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        await _rig.WaitAsync(id, p => p.State == PaymentState.AwaitingApproval);
        await _rig.Service.StopAsync(CancellationToken.None);
        Assert.Equal((PaymentState.Unknown, PaymentReason.Restarted), StateOf(await _rig.DoneAsync(id)));
    }

    // ---- cancelling ----

    [Fact]
    public async Task Cancelling_and_submitting_exclude_each_other()
    {
        var results = new HashSet<bool>();
        for (var round = 0; round < 12; round++)
        {
            var id = Guid.NewGuid();
            var clicks = Bank.NextClicks;
            var cancels = new List<Task<(HttpStatusCode Status, System.Text.Json.JsonElement Json)>>();
            var delay = round;
            Bank.Before = async (step, b) =>
            {
                if (step != "page" || b.Page != FakePage.Form || cancels.Count > 0) return;
                if (b.Values[IngTransferPage.ReferenceField].Length == 0) return;
                cancels.Add(_rig.SendAsync(HttpMethod.Post, $"/payments/{id:D}/cancel"));
                await Task.Delay(delay);
            };
            await _rig.PutAsync(id, PaymentRig.Request(purpose: "Runde " + round));
            var p = await _rig.DoneAsync(id);
            var cancelled = (await cancels.Single()).Status == HttpStatusCode.OK;
            Assert.Equal(cancelled ? PaymentState.Cancelled : PaymentState.Accepted, p.State);
            Assert.Equal(cancelled ? 0 : 1, Bank.NextClicks - clicks);
            results.Add(cancelled);
        }
        Assert.NotEmpty(results);

        // and directly on the database, many times at once
        for (var i = 0; i < 20; i++)
        {
            var id = Guid.NewGuid();
            await using (var db = await _rig.Host.System.CreateDbContextAsync())
            {
                db.Payments.Add(new Payment { Id = id, OwnerUserId = _rig.Alice, DetailsHash = "x", Reference = PaymentStore.ReferenceOf(id), State = PaymentState.Checking });
                await db.SaveChangesAsync();
            }
            var cancel = Task.Run(() => _rig.Store.CancelAsync(_rig.Alice, id));
            var submits = Enumerable.Range(0, 3).Select(_ => Task.Run(() => _rig.Store.SubmitAsync(id))).ToList();
            Assert.Equal(1, (await Task.WhenAll([cancel, .. submits])).Count(ok => ok));
        }
    }

    [Fact]
    public async Task A_queued_payment_can_be_cancelled_and_one_after_submitting_cant()
    {
        using (_rig.Syncs.TryReserve(_rig.LoginId))
        {
            var id = Guid.NewGuid();
            await _rig.PutAsync(id, PaymentRig.Request());
            var (status, json) = await _rig.SendAsync(HttpMethod.Post, $"/payments/{id:D}/cancel");
            Assert.Equal((HttpStatusCode.OK, "cancelled"), (status, json.GetProperty("state").GetString()));
            Assert.Equal(HttpStatusCode.OK, (await _rig.SendAsync(HttpMethod.Post, $"/payments/{id:D}/cancel")).Status);
            await _rig.DoneAsync(id);
            Assert.Empty(Bank.Browsers);
        }
        Bank.ApproveAfter = 0;
        var second = Guid.NewGuid();
        await _rig.PutAsync(second, PaymentRig.Request());
        await _rig.WaitAsync(second, p => p.State >= PaymentState.Submitting);
        var (late, error) = await _rig.SendAsync(HttpMethod.Post, $"/payments/{second:D}/cancel");
        Assert.Equal((HttpStatusCode.Conflict, "too_late"), (late, error.GetProperty("error").GetProperty("code").GetString()));
        await _rig.DoneAsync(second);
    }

    // ---- one at a time ----

    [Fact]
    public async Task Payments_and_syncs_of_one_sign_in_never_overlap()
    {
        Bank.ApproveAfter = 0;
        _rig.Options.OpenLimit = TimeSpan.FromMilliseconds(300);
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        await _rig.PutAsync(a, PaymentRig.Request(purpose: "a"));
        await _rig.WaitAsync(a, p => p.State == PaymentState.AwaitingApproval);
        await _rig.PutAsync(b, PaymentRig.Request(purpose: "b"));
        Assert.True(_rig.Syncs.IsBusy(_rig.LoginId));
        Assert.Equal(StartResult.AlreadyRunning, await _rig.Syncs.SyncNowAsync(_rig.Alice, _rig.LoginId));
        Assert.Equal(PaymentState.Queued, (await _rig.Store.GetAsync(_rig.Alice, b))!.State);
        Assert.Single(Bank.Browsers);
        await _rig.Service.WhenDoneAsync(a);
        await _rig.DoneAsync(b);
        Assert.Equal(2, Bank.Browsers.Count);
        Assert.False(_rig.Syncs.IsBusy(_rig.LoginId));
        Assert.Equal(2, Bank.NextClicks);
    }

    [Fact]
    public async Task A_payment_that_waits_too_long_fails()
    {
        _rig.Options.QueueLimit = TimeSpan.FromMilliseconds(30);
        using (_rig.Syncs.TryReserve(_rig.LoginId))
            Assert.Equal((PaymentState.Failed, PaymentReason.Connection), StateOf(await _rig.PayAsync()));
        Assert.Empty(Bank.Browsers);
    }

    [Fact]
    public async Task The_sign_ins_cookies_are_kept_encrypted_for_the_next_sync()
    {
        await _rig.PayAsync();
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        var login = await db.BankLogins.SingleAsync(l => l.Id == _rig.LoginId);
        Assert.DoesNotContain("cookie-secret", login.EncryptedSession, StringComparison.Ordinal);
        Assert.True(_rig.Host.Services.GetRequiredService<SecretsProtector>().TryDecrypt(login.EncryptedSession, BankSyncRunner.SessionPurpose, out var json));
        Assert.Contains("cookie-secret", json, StringComparison.Ordinal);
    }

    // ---- the owner's view ----

    private RemoteScreen Screen => _rig.Host.Services.GetRequiredService<RemoteScreen>();

    private PaymentScreens Screens => _rig.Host.Services.GetRequiredService<PaymentScreens>();

    private async Task<ScreenView> ViewAsync(Guid id)
    {
        var screen = Screens.Find(_rig.Service.ScreenOf(_rig.Alice, id)!, _rig.Alice)!;
        return await Screen.ShowAsync(screen.Id, _rig.Alice, screen.ScreenId, screen.Ended, CancellationToken.None);
    }

    private bool MayWatch(string user) => Screen.Authorize(user, s => Screens.Find(s, user) != null, out _);

    [Fact]
    public async Task The_owner_takes_over_only_after_it_was_saved_and_the_app_never_acts_again()
    {
        _rig.Options.OpenLimit = TimeSpan.FromSeconds(20);
        Bank.Headers.Clear();
        var id = Guid.NewGuid();
        Assert.False(await _rig.Service.TakeOverAsync(_rig.Alice, id));
        await _rig.PutAsync(id, PaymentRig.Request());
        var stopped = await _rig.WaitAsync(id, p => p.State == PaymentState.NeedsUser);
        Assert.False(stopped.MayBeSubmitted);
        Assert.Null(_rig.Service.ScreenOf(_rig.Alice, id)); // stopping alone shows nothing
        Assert.False(await _rig.Service.TakeOverAsync(_rig.Bob, id));
        Assert.True(await UntilAsync(() => _rig.Service.TakeOverAsync(_rig.Alice, id)));

        var taken = (await _rig.Store.GetAsync(_rig.Alice, id))!;
        Assert.True(taken.MayBeSubmitted);
        Assert.Equal((PaymentState.NeedsUser, PaymentReason.UserTookOver), StateOf(taken));
        Assert.Null(_rig.Service.ScreenOf(_rig.Bob, id));
        Assert.Null(Screens.Find(_rig.Service.ScreenOf(_rig.Alice, id)!, _rig.Bob));
        Assert.Equal(HttpStatusCode.Conflict, (await _rig.SendAsync(HttpMethod.Post, $"/payments/{id:D}/cancel")).Status);

        var actions = Bank.Browser.Actions;
        await using (var view = await ViewAsync(id))
        {
            Assert.Equal(("chrome-1", view.Token), (_rig.Backend.Shown, _rig.Backend.ValidToken));
            Assert.True(MayWatch(_rig.Alice));
            Assert.False(MayWatch(_rig.Bob));
            // the stream: 404 for others, and only from this site
            using (var bob = await _rig.Host.LoggedInClientAsync("bob"))
                Assert.Equal(HttpStatusCode.NotFound, (await AppTestHost.GetAsync(bob, "/weblogin/desktop/")).Status);
            using (var alice = await _rig.Host.LoggedInClientAsync("alice"))
            {
                Assert.Equal(HttpStatusCode.BadGateway, (await AppTestHost.GetAsync(alice, "/weblogin/desktop/")).Status); // there's no sidecar
                alice.DefaultRequestHeaders.Add("Origin", "https://evil.example.test");
                Assert.Equal(HttpStatusCode.Forbidden, (await AppTestHost.GetAsync(alice, "/weblogin/desktop/")).Status);
            }
            // The owner submits it. The purpose isn't shown, and the app didn't check the form, so it can't confirm it.
            Bank.ApproveAfter = 0;
            Bank.Browser.GoTo(FakePage.Approval);
            Assert.Equal(PaymentReason.SummaryMismatch, (await _rig.WaitAsync(id, p => p.Approval == PaymentApproval.No)).Reason);
            // With the purpose it can, and it still only reads.
            Bank.Summary = rows => rows.Add(["Verwendungszweck", "Rechnung 1"]);
            await _rig.WaitAsync(id, p => p.Approval == PaymentApproval.Yes);
            Assert.Equal(actions, Bank.Browser.Actions);
            Bank.Browser.GoTo(FakePage.Confirmation);
            Assert.Equal(PaymentState.Accepted, (await _rig.DoneAsync(id)).State);
            Assert.True(view.Ended.IsCancellationRequested);
        }
        Assert.Null(_rig.Backend.ValidToken);
        Assert.False(MayWatch(_rig.Alice));
        Assert.False(await _rig.Service.TakeOverAsync(_rig.Alice, id));
        Assert.Equal(0, Bank.NextClicks);
    }

    [Fact]
    public async Task After_taking_over_without_a_result_it_is_unknown()
    {
        _rig.Options.OpenLimit = TimeSpan.FromMilliseconds(500);
        Bank.Headers.Clear();
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        await _rig.WaitAsync(id, p => p.State == PaymentState.NeedsUser);
        Assert.True(await UntilAsync(() => _rig.Service.TakeOverAsync(_rig.Alice, id)));
        Assert.Equal((PaymentState.Unknown, PaymentReason.UserTookOver), StateOf(await _rig.DoneAsync(id)));
    }

    [Fact]
    public async Task While_the_app_works_or_waits_for_a_good_approval_nobody_can_watch()
    {
        Bank.ApproveAfter = 0;
        Bank.Before = async (_, _) => Assert.False(await _rig.Service.TakeOverAsync(_rig.Alice, (await _rig.Store.ListAsync(_rig.Alice))[0].Id));
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        await _rig.WaitAsync(id, p => p.Approval == PaymentApproval.Yes);
        Assert.False(await _rig.Service.TakeOverAsync(_rig.Alice, id));
        Assert.Equal(PaymentState.Unknown, (await _rig.DoneAsync(id)).State);
    }

    [Fact]
    public async Task A_saved_session_that_still_works_never_asks_to_approve_the_sign_in()
    {
        var id = Guid.NewGuid();
        var seen = await ApprovesAsync(id, () => _rig.PutAsync(id, PaymentRig.Request()));
        Assert.Contains((PaymentState.SigningIn, "wait"), seen);
        Assert.DoesNotContain(seen, s => s.Approve == "signIn");
    }

    [Fact]
    public async Task A_sign_in_without_the_app_never_asks_to_approve_it()
    {
        Bank.Start = FakePage.SignIn;
        var id = Guid.NewGuid();
        var seen = await ApprovesAsync(id, async () =>
        {
            await _rig.PutAsync(id, PaymentRig.Request());
            Assert.True(await UntilAsync(() => Task.FromResult(_rig.Service.ScreenOf(_rig.Alice, id) != null)));
            Bank.Browser.GoTo(FakePage.Overview);
        });
        Assert.Contains((PaymentState.SigningIn, "wait"), seen);
        Assert.DoesNotContain(seen, s => s.Approve == "signIn");
    }

    [Fact]
    public async Task Approve_the_sign_in_shows_only_while_ING_waits_for_its_app()
    {
        Bank.Start = FakePage.SignIn;
        Bank.SignInApprovalReads = 60;
        var id = Guid.NewGuid();
        var seen = await ApprovesAsync(id, () => _rig.PutAsync(id, PaymentRig.Request()));
        Assert.Equal(PaymentState.Accepted, (await _rig.DoneAsync(id)).State);
        Assert.All(seen.Where(s => s.Approve == "signIn"), s => Assert.Equal(PaymentState.SigningIn, s.State));
        var first = seen.FindIndex(s => s.Approve == "signIn");
        Assert.True(first > 0, "never asked to approve the sign-in");
        Assert.Equal("wait", seen.First(s => s.State == PaymentState.SigningIn).Approve); // not before ING asks
        var after = seen.FindLastIndex(s => s.Approve == "signIn") + 1;
        Assert.True(after < seen.Count && seen[after].Approve != "signIn");
        Assert.DoesNotContain(seen.Skip(after), s => s.Approve == "signIn");
        Assert.False((await _rig.DoneAsync(id)).SignInApproval);
    }

    /// <summary>The changes of the payment's state and <c>approve</c>, from the first reading until it ended.</summary>
    private async Task<List<(PaymentState State, string Approve)>> ApprovesAsync(Guid id, Func<Task> run)
    {
        var seen = new List<(PaymentState State, string Approve)>();
        using var stop = new CancellationTokenSource();
        var watch = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (await _rig.Store.GetAsync(_rig.Alice, id) is { } p)
                {
                    var now = (p.State, PaymentText.Approve(p));
                    if (seen.Count == 0 || seen[^1] != now) seen.Add(now);
                }
                await Task.Delay(1);
            }
        });
        await run();
        await _rig.DoneAsync(id);
        await stop.CancelAsync();
        await watch;
        return seen;
    }

    private static async Task<bool> UntilAsync(Func<Task<bool>> action)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await action()) return true;
            await Task.Delay(5);
        }
        return false;
    }

    [Fact]
    public async Task The_owner_signs_in_on_the_page_and_loses_it_before_the_app_goes_on()
    {
        Bank.Start = FakePage.SignIn;
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        var p = await _rig.WaitAsync(id, p => p.Reason == PaymentReason.SignIn);
        Assert.Equal((PaymentState.NeedsUser, false), (p.State, p.MayBeSubmitted));
        Assert.True(await UntilAsync(() => Task.FromResult(_rig.Service.ScreenOf(_rig.Alice, id) != null)));
        Assert.Null(_rig.Service.ScreenOf(_rig.Bob, id));
        Assert.False(await _rig.Service.TakeOverAsync(_rig.Alice, id)); // signing in isn't taking over
        await using var view = await ViewAsync(id);
        var watched = false;
        Bank.Before = (step, _) =>
        {
            watched |= step != "navigate" && (MayWatch(_rig.Alice) || _rig.Backend.ValidToken != null || !view.Ended.IsCancellationRequested);
            return Task.CompletedTask;
        };
        Bank.Browser.GoTo(FakePage.Overview);
        Assert.Equal(PaymentState.Accepted, (await _rig.DoneAsync(id)).State);
        Assert.False(watched);
        Assert.Equal(1, Bank.NextClicks);
    }

    [Theory]
    [InlineData("transfer")]
    [InlineData("tab")]
    [InlineData("site")]
    public async Task Leaving_the_sign_in_for_somewhere_one_could_pay_ends_it_as_unknown(string where)
    {
        Bank.Start = FakePage.SignIn;
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        Assert.True(await UntilAsync(() => Task.FromResult(_rig.Service.ScreenOf(_rig.Alice, id) != null)));
        if (where == "transfer") Bank.Browser.GoTo(FakePage.Form);
        else Bank.Browser.Report(where == "tab" ? null : new Uri("https://example.test/"));
        Bank.Browser.GoTo(FakePage.Overview); // going back doesn't help
        Assert.Equal((PaymentState.Unknown, PaymentReason.UserTookOver), StateOf(await _rig.DoneAsync(id)));
        Assert.Equal((0, 0), (Bank.NextClicks, Bank.Browser.Actions));
    }

    [Fact]
    public async Task A_sign_in_can_be_cancelled()
    {
        Bank.Start = FakePage.SignIn;
        var id = Guid.NewGuid();
        await _rig.PutAsync(id, PaymentRig.Request());
        await _rig.WaitAsync(id, p => p.Reason == PaymentReason.SignIn);
        Assert.Equal(HttpStatusCode.OK, (await _rig.SendAsync(HttpMethod.Post, $"/payments/{id:D}/cancel")).Status);
        Assert.Equal(PaymentState.Cancelled, (await _rig.DoneAsync(id)).State);
        Assert.Null(_rig.Service.ScreenOf(_rig.Alice, id));
    }
}

/// <summary>Logs at every level, including the framework's, of good, bad and broken payments.</summary>
public sealed class PaymentLogTests
{
    [Fact]
    public async Task Logs_never_contain_payment_details_page_texts_addresses_or_secrets()
    {
        using var rig = new PaymentRig(allLogs: true);
        await rig.SeedAsync();
        lock (rig.Logs.Lines) rig.Logs.Lines.Clear();
        var token = rig.Token();
        const string Purpose = "Geheimzweck 778899";
        var id = Guid.NewGuid();
        var body = PaymentRig.Request("123.45", Purpose);
        await rig.PutAsync(id, body, token);
        await rig.DoneAsync(id);
        await rig.PutAsync(Guid.NewGuid(), body, token); // a duplicate
        await rig.SendAsync(HttpMethod.Post, "/matches", body, token);
        await rig.SendAsync(HttpMethod.Put, "/payments/" + Guid.NewGuid(), new[] { PaymentRig.PayeeIban }, token);
        rig.Bank.Summary = rows => rows[1][1] = "Seitentext-Geheim";
        rig.Bank.Heading = "Seitentext-Geheim Vielen Dank";
        await rig.PayAsync(Purpose + " 2", "123.45");
        rig.Bank.Rewrite = (_, _) => "Seitentext-Geheim";
        await rig.PayAsync(Purpose + " 3", "123.45");
        rig.Bank.Links = _ => 0;
        await rig.PayAsync(Purpose + " 4", "123.45");
        rig.Bank.Links = _ => 1;
        rig.Bank.Rewrite = (_, v) => v;
        rig.Bank.RefuseOnNext[IngTransferPage.DateField] = "Seitentext-Geheim 07.12.2099";
        await rig.PayAsync(Purpose + " refused", "123.45");
        rig.Bank.RefuseOnNext.Clear();
        rig.Bank.AfterNext = FakePage.Other;
        rig.Bank.MainText = "Seitentext-Geheim Ups";
        await rig.PayAsync(Purpose + " other", "123.45");
        rig.Bank.AfterNext = FakePage.Approval;
        foreach (var at in new[] { "navigate", "html", "type", "click next", "result" })
        {
            rig.Bank.Before = (step, b) => step == at ? throw new InvalidOperationException($"Seitentext-Geheim {b.Url}") : Task.CompletedTask;
            await rig.PayAsync($"{Purpose} {at}", "123.45");
        }

        List<string> lines;
        lock (rig.Logs.Lines) lines = [.. rig.Logs.Lines];
        Assert.Contains(lines, l => l.Contains("PaymentService", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("UPDATE \"payments\"", StringComparison.Ordinal)); // EF's commands are there too
        foreach (var secret in new[]
        {
            PaymentRig.Recipient, PaymentRig.PayeeIban, "DE89 3704", FakeTransferBank.PayingIban, "DE02 5001", "123.45", "123,45", "Geheimzweck", "778899",
            PaymentStore.ReferenceOf(id), "Seitentext-Geheim", FakeTransferBank.Session, "Erika Muster", "stimmt mit dem", "Vielen Dank",
            PaymentRig.Pin, PaymentRig.Username, "cookie-secret", token, "0123456789abcdef0123456789abcdef", "umsatzanzeige", "zahlungsverkehr?",
        })
            Assert.DoesNotContain(lines, l => l.Contains(secret, StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("07.12.2099", StringComparison.Ordinal) || l.Contains("Ups", StringComparison.Ordinal));

        // and the database only holds them encrypted
        await using var db = await rig.Host.System.CreateDbContextAsync();
        var row = await db.Payments.AsNoTracking().SingleAsync(p => p.Id == id);
        var text = System.Text.Json.JsonSerializer.Serialize(row);
        foreach (var secret in new[] { PaymentRig.Recipient, PaymentRig.PayeeIban, "123.45", "Geheimzweck" })
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
    }
}
