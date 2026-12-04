#pragma warning disable CA2000, S1075 // test fakes
using System.Globalization;
using System.Text.Json;
using OpenBudget.Browser;
using OpenBudget.Connectors;
using OpenBudget.Connectors.Ing;

namespace OpenBudget.Tests.Payments;

internal enum FakePage
{
    SignIn,
    Overview,
    Account,
    List,
    Form,
    Approval,
    Confirmation,

    /// <summary>ING's banking summary for an ordinary transfer, on the form's address, waiting for the app.</summary>
    BankSummary,

    /// <summary>The banking confirmation, on the form's address.</summary>
    BankConfirmation,

    /// <summary>ING's warning that the name doesn't match, with a visible button to go on anyway.</summary>
    NameWarning,

    /// <summary>The banking summary after the approval was declined in the app: only its prompt's text changed.</summary>
    BankDeclined,

    /// <summary>ING's payee check after Next: which name to use, the one it has for the IBAN or the one entered.</summary>
    NameChoice,
    Other,
}

/// <summary>
/// A made-up ING with its two hosts for the transfer, as the browser's scripts see it (the real scripts run against real
/// pages in the E2E tests). Counts the clicks on Next, and lets a test change any page or break any step.
/// </summary>
internal sealed class FakeTransferBank : IBrowserHost
{
    public const string PayingIban = "DE02500105170137075030";
    public const string Session = "session-value-4711";

    public bool IsAvailable { get; set; } = true;

    public BrowserOptions Options { get; } = new();

    public List<FakeTransferBrowser> Browsers { get; } = [];

    public FakeTransferBrowser Browser => Browsers[^1];

    public int NextClicks;

    /// <summary>Clicks on "Trotzdem weiter" on the name warning.</summary>
    public int AnywayClicks;

    public int OpenBrowsers => Browsers.Count(b => !b.Disposed);

    /// <summary>Where a new browser starts: the sign-in page needs the user, the overview doesn't.</summary>
    public FakePage Start { get; set; } = FakePage.Overview;

    /// <summary>The account rows of the overview.</summary>
    public List<string> OverviewIbans { get; } = ["DE89370400440532013000", PayingIban];

    /// <summary>The IBANs in the form's header.</summary>
    public List<string> Headers { get; } = ["DE02 5001 0517 0137 0750 30"];

    /// <summary>How many fields of this name the form has (1 unless set).</summary>
    public Dictionary<string, int> FieldCounts { get; } = new(StringComparer.Ordinal);

    /// <summary>What ING makes of a typed value.</summary>
    public Func<string, string, string> Rewrite { get; set; } = (_, value) => value;

    /// <summary>Links with each text on the page.</summary>
    public Func<string, int> Links { get; set; } = _ => 1;

    /// <summary>Checkboxes in the form, and whether the first one is ticked (ING's instant transfer).</summary>
    public int Checkboxes { get; set; }

    /// <summary>Whether the only checkbox is ING's instant-transfer one.</summary>
    public bool InstantBox { get; set; } = true;

    /// <summary>The types of the name checks on the banking summary.</summary>
    public List<string> BankNames { get; } = ["success"];

    /// <summary>The text of the banking pages' warning or cancellation.</summary>
    public string NoticeText { get; set; } = "Der Name stimmt nicht mit dem Kontoinhaber überein.";

    /// <summary>The banking pages' main text; null: the values typed into the form.</summary>
    public string? BankText { get; set; }

    public bool Ticked { get; set; }

    /// <summary>Whether a click unticks it.</summary>
    public bool CanUntick { get; set; } = true;

    /// <summary>Clicks on the checkbox.</summary>
    public int Unticks;

    /// <summary>What ING says next to each field it marks invalid after Next; the form then stays.</summary>
    public Dictionary<string, string> RefuseOnNext { get; } = new(StringComparer.Ordinal);

    /// <summary>Fields marked invalid on the form right now.</summary>
    public Dictionary<string, string> Invalid { get; } = new(StringComparer.Ordinal);

    /// <summary>The main text of any page.</summary>
    public string MainText { get; set; } = "Ups da ist etwas schief gelaufen";

    /// <summary>The page after Next.</summary>
    public FakePage AfterNext { get; set; } = FakePage.Approval;

    /// <summary>The user approves in the app after this many readings of the approval page (0: never).</summary>
    public int ApproveAfter { get; set; } = 3;

    /// <summary>The page after approving.</summary>
    public FakePage AfterApproval { get; set; } = FakePage.Confirmation;

    /// <summary>Changes the summary's rows.</summary>
    public Action<List<string?[]>> Summary { get; set; } = _ => { };

    public List<(string Type, string Text)> Notes { get; } = [("success", "Der Name stimmt mit dem Kontoinhaber überein.")];

    public string Heading { get; set; } = "Vielen Dank, Ihr Auftrag ist eingegangen";

    /// <summary>The two options on <see cref="FakePage.NameChoice"/>.</summary>
    public List<string> NameOptions { get; } = ["Muster Verrechnungsstelle GmbH - Hinterlegter Empfängername", "Muster - Ihre Eingabe"];

    /// <summary>The option chosen on <see cref="FakePage.NameChoice"/>, and the page after it.</summary>
    public int? ChosenName;

    public FakePage AfterNameChoice { get; set; } = FakePage.BankSummary;

    public string AppsOrigin { get; set; } = "https://apps.ing.de";

    /// <summary>
    /// On the sign-in page, ING waits for the sign-in's approval in its app for this many runs of the login's waiting
    /// script (which says so with "waiting:"), then shows the overview; 0: no such step.
    /// </summary>
    public int SignInApprovalReads { get; set; }

    /// <summary>Runs before each step (its name and the browser); may throw.</summary>
    public Func<string, FakeTransferBrowser, Task> Before { get; set; } = (_, _) => Task.CompletedTask;

    /// <summary>Runs after each click on Next; may throw.</summary>
    public Func<FakeTransferBrowser, Task> AfterClick { get; set; } = _ => Task.CompletedTask;

    public Task<IBrowserSession> OpenSessionAsync(CancellationToken ct)
    {
        var browser = new FakeTransferBrowser(this);
        lock (Browsers) Browsers.Add(browser);
        return Task.FromResult<IBrowserSession>(browser);
    }
}

internal sealed class FakeTransferBrowser(FakeTransferBank bank) : IBrowserSession
{
    private readonly List<Action<Uri?>> _observers = [];
    private int _approvalReads;

    public FakePage Page { get; private set; } = bank.Start;

    public bool Disposed { get; private set; }

    public bool Lost { get; set; }

    public bool IsConnected => !Disposed && !Lost;

    public string? ScreenId => "chrome-1";

    public Dictionary<string, string> Values { get; } = IngTransferPage.Fields.ToDictionary(f => f, _ => "", StringComparer.Ordinal);

    public List<string> Clicks { get; } = [];

    /// <summary>Steps that used the page, not counting readings.</summary>
    public int Actions { get; private set; }

    public Uri Url => new(Page switch
    {
        FakePage.SignIn => "https://banking.ing.de/app/login",
        FakePage.Overview => "https://banking.ing.de/app/obligo/obligo?x=" + FakeTransferBank.Session,
        FakePage.Account => "https://banking.ing.de/app/obligo/umsatzanzeige?x=" + FakeTransferBank.Session,
        FakePage.List => "https://banking.ing.de/app/zahlungsverkehr/terminueberweisungen?x=" + FakeTransferBank.Session,
        FakePage.Form or FakePage.BankSummary or FakePage.BankConfirmation or FakePage.NameWarning or FakePage.BankDeclined or FakePage.NameChoice => "https://banking.ing.de/app/zahlungsverkehr/ueberweisung_giro?x=" + FakeTransferBank.Session,
        FakePage.Approval or FakePage.Confirmation => bank.AppsOrigin + "/zahlungsverkehr?iban=" + FakeTransferBank.PayingIban + "&x=" + FakeTransferBank.Session,
        _ => "https://apps.ing.de/fehler?iban=" + FakeTransferBank.PayingIban,
    });

    /// <summary>The browser goes to a page, also when the user does it.</summary>
    public void GoTo(FakePage page)
    {
        Page = page;
        Report(Url);
    }

    public void Report(Uri? url)
    {
        foreach (var o in _observers) o(url);
    }

    public void ObservePages(Action<Uri?> onPage) => _observers.Add(onPage);

    public async Task NavigateAsync(Uri url, CancellationToken ct) => await bank.Before("navigate", this);

    public Task SetCookiesAsync(IReadOnlyList<CookieState> cookies) => Task.CompletedTask;

    public async Task<IReadOnlyList<CookieState>> GetCookiesAsync()
    {
        if (Lost) throw new BrowserActionException("gone: " + Url);
        await Task.Yield();
        return [new CookieState("ing", "cookie-secret", "banking.ing.de", "/", null, true, true)];
    }

    public Task DispatchKeyAsync(string type, string key, string? code, string? text, int modifiers, string[]? commands) => Task.CompletedTask;

    public Task<bool> FillAsync(string selector, string value, TimeSpan timeout) => Task.FromResult(false);

    public Task<bool> ClickAsync(string selector) => Task.FromResult(false);

    public Task<bool> IsVisibleAsync(string selector) => Task.FromResult(false);

    public Task<bool> HasVisibleTextAsync(string selector, IReadOnlyList<string> texts) => Task.FromResult(false);

    private int _signInApprovalReads;

    public Task<WebLoginCheck> CheckAsync(string function, string argument)
    {
        // the login's waiting script, on the page where ING waits for its app
        if (Page == FakePage.SignIn && bank.SignInApprovalReads > 0 && function.Contains("__openbudgetIng", StringComparison.Ordinal))
        {
            if (++_signInApprovalReads <= bank.SignInApprovalReads) return Task.FromResult(new WebLoginCheck(true, "waiting: the confirmation in the ING app"));
            GoTo(FakePage.Overview);
        }
        return Task.FromResult(new WebLoginCheck(function != IngWebClient.ChosenDevice, ""));
    }

    public async Task<string> GetHtmlAsync()
    {
        await StepAsync("html");
        return string.Concat(bank.OverviewIbans.Select((iban, i) => string.Create(CultureInfo.InvariantCulture,
            $"""<a class="g2p-account__row" href="./umsatz?{i}&amp;x={FakeTransferBank.Session}"><span class="g2p-account__headline"><span>Girokonto</span></span><span class="g2p-account__iban">{iban}</span></a>""")));
    }

    private async Task StepAsync(string name)
    {
        await bank.Before(name, this);
        if (!IsConnected) throw new BrowserActionException("lost at " + Url);
    }

    public async Task<string?> ReadAsync(string function, string argument)
    {
        if (function == IngTransferPage.InstantScript)
        {
            await StepAsync("untick");
            if (Page != FakePage.Form) return "0";
            if (bank.Checkboxes == 1 && !bank.InstantBox) return "x";
            if (bank.Checkboxes == 1 && bank.Ticked != (argument == "true"))
            {
                Actions++;
                Interlocked.Increment(ref bank.Unticks);
                if (bank.CanUntick) bank.Ticked = !bank.Ticked;
            }
            return bank.Checkboxes.ToString(CultureInfo.InvariantCulture);
        }
        if (function == IngTransferPage.MainTextScript)
        {
            await bank.Before("text", this);
            return IsConnected ? JsonSerializer.Serialize(new { origin = Url.GetLeftPart(UriPartial.Authority), text = bank.MainText }) : null;
        }
        if (function == IngTransferPage.ChooseNameScript)
        {
            await StepAsync("choose");
            Actions++;
            if (Page != FakePage.NameChoice || bank.NameOptions.Count != 2) return "radios";
            bank.ChosenName = int.Parse(argument, CultureInfo.InvariantCulture);
            GoTo(bank.AfterNameChoice);
            return "ok";
        }
        if (function == IngTransferPage.NameChoiceScript)
        {
            await bank.Before("choice", this);
            if (!IsConnected) return null;
            var choice = Page == FakePage.NameChoice;
            return JsonSerializer.Serialize(new
            {
                origin = Url.GetLeftPart(UriPartial.Authority),
                textFields = Page == FakePage.Form ? 6 : 0,
                choices = choice && bank.NameOptions.Count == 2 ? bank.NameOptions : [],
                radios = choice ? bank.NameOptions.Count : 0,
            });
        }
        if (function == IngTransferPage.LinkScript)
        {
            await StepAsync("link " + argument);
            Actions++;
            var count = bank.Links(argument);
            var next = (Page, argument) switch
            {
                (FakePage.Account, "Terminüberweisungen") => FakePage.List,
                (FakePage.List, "Neue Terminüberweisung") => FakePage.Form,
                _ => FakePage.Other,
            };
            if (count == 1) GoTo(next);
            return count.ToString(CultureInfo.InvariantCulture);
        }
        await bank.Before(function == IngTransferPage.PageScript ? "page" : "result", this);
        if (!IsConnected) return null;
        if (function == IngTransferPage.BankingResultScript) return BankingJson();
        return function == IngTransferPage.PageScript ? PageJson() : ResultJson();
    }

    private string PageJson() => JsonSerializer.Serialize(new
    {
        origin = Url.GetLeftPart(UriPartial.Authority),
        path = Url.AbsolutePath,
        title = Page switch
        {
            FakePage.Overview => "Meine Konten - ING Internetbanking",
            FakePage.Account => "Umsatzanzeige - ING Internetbanking",
            FakePage.List => "Übersicht Terminüberweisung - ING Internetbanking",
            _ => "ING Internetbanking",
        },
        ready = true,
        overview = Page == FakePage.Overview ? 2 : 0,
        container = Page == FakePage.Form ? 1 : 0,
        values = IngTransferPage.Fields.Select(f => Page == FakePage.Form && bank.FieldCounts.GetValueOrDefault(f, 1) == 1 ? Values[f] : null),
        next = Page == FakePage.Form,
        headers = bank.Headers.Count,
        payingAccount = bank.Headers.Count == 1 ? bank.Headers[0] : null,
        invalid = IngTransferPage.Fields.Select(f => Page == FakePage.Form ? bank.Invalid.GetValueOrDefault(f) : null),
        checkboxes = Page == FakePage.Form ? bank.Checkboxes : 0,
        ticked = Page == FakePage.Form && bank.Checkboxes > 0 && bank.Ticked ? 1 : 0,
        instantBox = Page == FakePage.Form && bank.Checkboxes == 1 && bank.InstantBox,
    });

    private string BankingJson()
    {
        if (Page == FakePage.BankSummary && bank.ApproveAfter > 0 && _approvalReads++ >= bank.ApproveAfter) GoTo(bank.AfterApproval);
        var summary = Page is FakePage.BankSummary or FakePage.BankDeclined;
        var confirmed = Page == FakePage.BankConfirmation;
        var warning = Page == FakePage.NameWarning;
        return JsonSerializer.Serialize(new
        {
            origin = Url.GetLeftPart(UriPartial.Authority),
            path = Url.AbsolutePath,
            ready = true,
            inputs = Page == FakePage.Form ? 7 : 0,
            next = summary || warning || Page == FakePage.Form ? 1 : 0,
            nextButton = summary || warning || Page == FakePage.Form ? 1 : 0,
            nextHidden = summary,
            nextVisible = warning || Page == FakePage.Form,
            names = summary ? bank.BankNames : [],
            warnings = warning ? 1 : 0,
            warning = warning ? bank.NoticeText : "",
            prompts = summary ? 1 : 0,
            prompt = Page == FakePage.BankDeclined ? bank.NoticeText : summary ? "Jetzt die ING App öffnen und dort den Auftrag freigeben." : "",
            success = confirmed ? 1 : 0,
            successShown = confirmed,
            successAny = confirmed ? 1 : 0,
            text = bank.BankText ?? $"Überweisungsdaten Empfänger {Values[IngTransferPage.RecipientField]} IBAN DE89 3704 0044 0532 0130 00 "
                + $"Betrag {Values[IngTransferPage.AmountField]} € Ausführung am {Values[IngTransferPage.DateField]} Freigabe",
        });
    }

    private string ResultJson()
    {
        if (Page == FakePage.Approval && bank.ApproveAfter > 0 && _approvalReads++ >= bank.ApproveAfter) GoTo(bank.AfterApproval);
        List<string?[]> rows =
        [
            ["Auftraggeber", "Erika Muster"],
            ["Zahlungsempfänger", Values[IngTransferPage.RecipientField]],
            ["IBAN", "DE89 3704 0044 0532 0130 00"],
            ["Bank", "Example Bank"],
            ["Betrag", Values[IngTransferPage.AmountField] + " EUR"],
            ["Ausführung am", Values[IngTransferPage.DateField]],
            ["Referenz", Values[IngTransferPage.ReferenceField]],
        ];
        bank.Summary(rows);
        var confirmed = Page == FakePage.Confirmation;
        return JsonSerializer.Serialize(new
        {
            origin = Url.GetLeftPart(UriPartial.Authority),
            path = Url.AbsolutePath,
            push = Page == FakePage.Approval ? 2 : 0,
            pushVisible = Page == FakePage.Approval,
            complete = confirmed,
            completeAny = confirmed ? 1 : 0,
            image = confirmed,
            heading = confirmed ? bank.Heading : null,
            rows,
            notes = bank.Notes.Select(n => new { type = n.Type, text = n.Text }),
        });
    }

    public async Task<bool> ClickOnlyAsync(string selector)
    {
        await StepAsync("click " + (selector == IngTransferPage.NextSelector ? "next" : "row"));
        Actions++;
        lock (Clicks) Clicks.Add(selector);
        if (selector == IngTransferPage.NextSelector && Page == FakePage.NameWarning)
        {
            // "Trotzdem weiter"
            Interlocked.Increment(ref bank.AnywayClicks);
            GoTo(bank.AfterNameChoice);
            return true;
        }
        if (selector == IngTransferPage.NextSelector)
        {
            if (Page != FakePage.Form) return false;
            Interlocked.Increment(ref bank.NextClicks);
            if (bank.RefuseOnNext.Count > 0)
            {
                foreach (var (field, text) in bank.RefuseOnNext) bank.Invalid[field] = text;
                GoTo(FakePage.Form);
                return true;
            }
            GoTo(bank.AfterNext);
            await bank.AfterClick(this);
            return true;
        }
        var own = bank.OverviewIbans.IndexOf(FakeTransferBank.PayingIban);
        if (Page != FakePage.Overview || !selector.Contains(string.Create(CultureInfo.InvariantCulture, $"./umsatz?{own}&x="), StringComparison.Ordinal)) return false;
        GoTo(FakePage.Account);
        return true;
    }

    public async Task<bool> TypeOnlyAsync(string selector, string value, bool whole = false)
    {
        await StepAsync("type");
        Actions++;
        var field = IngTransferPage.Fields.Single(f => selector == $"[name=\"{f}\"]");
        if (Page != FakePage.Form || bank.FieldCounts.GetValueOrDefault(field, 1) != 1) return false;
        Values[field] = bank.Rewrite(field, value);
        return true;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
