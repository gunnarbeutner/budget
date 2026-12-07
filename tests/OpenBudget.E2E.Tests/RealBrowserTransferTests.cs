using System.Net;
using System.Text;
using System.Web;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OpenBudget.Browser;
using OpenBudget.Connectors.Ing;
using OpenBudget.Models;
using OpenBudget.Payments;

namespace OpenBudget.E2E.Tests;

/// <summary>
/// The transfer's real scripts, clicks and typing in a real Chromium, on made-up pages served locally: Wicket-like ones
/// on one host, and nested shadow DOM on another. The server counts the submitted forms. Skipped when no Chromium is
/// present. No bank is contacted.
/// </summary>
#pragma warning disable CA1001 // the listeners are closed in TearDown
[TestFixture]
public sealed class RealBrowserTransferTests
{
    private const string PayingIban = "DE02500105170137075030";
    private static readonly PaymentDetails Details = new("Müller & Söhne GmbH", "DE89370400440532013000", "1000.00", "EUR", "Rechnung 1");
    private static readonly DateOnly Date = new(2027, 1, 15);
    private const string Reference = "OB0123456789ABCDEF0123456789ABCD";

    private HttpListener _banking = null!;
    private HttpListener _apps = null!;
    private Task _serving = Task.CompletedTask;
    private IngSites _sites = null!;
    private string _chrome = "";
    private int _submits;
    private string _submitted = "";
    private bool _confirmed;

    /// <summary>The user approved an ordinary transfer: its page shows the banking confirmation.</summary>
    private bool _bankConfirmed;

    /// <summary>The text of the summary's approval prompt (it changes when the approval is declined).</summary>
    private string _prompt = "Jetzt die ING App öffnen und dort den Auftrag freigeben.";

    /// <summary>The summary's name check, or none.</summary>
    private string _nameCheck = """<ing-notification-inline type="success" light><template shadowrootmode="open"><div class="notification-inline notification-inline--success">IBAN stimmt mit Namen des Zahlungsempfängers überein</div></template></ing-notification-inline>""";

    /// <summary>ING warns that the name doesn't match, instead of its summary.</summary>
    private bool _nameWarning;

    /// <summary>Changes the form's page.</summary>
    private Func<string, string> _form = html => html;

    /// <summary>When set, ING refuses a submitted form: the form again, changed by this.</summary>
    private Func<string, string>? _refuse;

    /// <summary>Changes the page on the other host.</summary>
    private Func<string, string> _result = html => html;

    [SetUp]
    public void SetUp()
    {
        _chrome = ChromiumLocator.Find() ?? "";
        if (_chrome.Length == 0) Assert.Ignore("No Chromium found (set CHROME_PATH or run `playwright install chromium`).");
        (_banking, var banking) = LocalHttpListener.Start();
        (_apps, var apps) = LocalHttpListener.Start("localhost");
        _sites = new IngSites(new Uri(banking), new Uri(apps));
        (_submits, _submitted, _confirmed) = (0, "", false);
        _form = html => html;
        _result = html => html;
        _refuse = null;
        _bankConfirmed = false;
        _nameWarning = false;
        _serving = Task.WhenAll(ServeAsync(_banking, Banking), ServeAsync(_apps, _ => _result(Apps())));
    }

    [TearDown]
    public async Task TearDown()
    {
        _banking?.Close();
        _apps?.Close();
        try { await _serving; } catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { /* closed */ }
    }

    private static async Task ServeAsync(HttpListener listener, Func<HttpListenerContext, string?> page)
    {
        while (listener.IsListening)
        {
            var ctx = await listener.GetContextAsync();
            try
            {
                if (page(ctx) is { } html)
                {
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(html));
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or IOException)
            {
                // the browser went away
            }
            finally { ctx.Response.Close(); }
        }
    }

    private static string Html(string title, string body) => $"<!doctype html><html><head><meta charset=utf-8><title>{title}</title></head><body>{body}</body></html>";

    private string? Banking(HttpListenerContext ctx)
    {
        switch (ctx.Request.Url!.AbsolutePath)
        {
            case "/app/obligo/obligo":
                return Html("Meine Konten - ING Internetbanking", string.Concat(new[] { "DE89370400440532013000", PayingIban }.Select((iban, i) => $"""
                    <p><a class="g2p-account__row" href="umsatzanzeige?k={i}&amp;s=1"><span class="g2p-account__headline"><span>Girokonto</span></span>
                    <span class="g2p-account__iban">{iban}</span></a></p>
                    """)));
            case "/app/obligo/umsatzanzeige":
                return Html("Umsatzanzeige - ING Internetbanking",
                    """<div style="display:none"><a href="/app/zahlungsverkehr/terminueberweisungen">  Terminüberweisungen </a><a href="/wrong">Überweisung</a></div>""");
            case "/app/zahlungsverkehr/terminueberweisungen":
                return Html("Übersicht Terminüberweisung - ING Internetbanking", """
                    <a class="button grey" href="/wrong">Löschen</a><a href="/app/zahlungsverkehr/ueberweisung_giro">Neue Terminüberweisung</a>
                    """);
            case "/app/zahlungsverkehr/ueberweisung_giro" when ctx.Request.HttpMethod == "POST":
                using (var reader = new StreamReader(ctx.Request.InputStream)) _submitted = reader.ReadToEnd();
                Interlocked.Increment(ref _submits);
                if (_refuse != null) return _refuse(_form(Form()));
                // an ordinary transfer: ING's summary on the same address; an instant one goes to the other host
                if (HttpUtility.ParseQueryString(_submitted)[P + "instantpayment:instantpayment"] == null) return _nameWarning ? NameWarning() : Summary();
                ctx.Response.Redirect(new Uri(_sites.Apps, "zahlungsverkehr?iban=" + PayingIban).ToString());
                return null;
            case "/app/zahlungsverkehr/ueberweisung_giro":
                return _bankConfirmed ? BankConfirmation() : _form(Form());
            default:
                return Html("Other", "other");
        }
    }

    private const string P = "view:panel:form:";

    /// <summary>ING's checkbox for an instant transfer, which appears ticked once a date is typed, in ING's markup.</summary>
    private const string Instant = """
        <script>document.querySelector('[name="view:panel:form:ausfuehrungsdatum:ausfuehrungsdatum"]').addEventListener('input', () => setTimeout(() => {
          if (document.getElementById('ipbox')) return;
          const row = document.createElement('div');
          row.className = 'form-group';
          row.innerHTML = '<span class="form-group__controls"><label class="label--checkbox"><span><input id="ipbox" class="input-field__radio" type="checkbox" name="view:panel:form:instantpayment:instantpayment" checked></span>Als kostenlose Echtzeitüberweisung ausführen</label></span>';
          document.querySelector('form').insertBefore(row, document.querySelector('[name="buttons:cancel"]'));
        }, 200));</script>
        """;

    /// <summary>One of the form's rows, as ING marks them up.</summary>
    private static string Row(string label, string control) =>
        $"""<div class="form-group"><label class="form-group__label">{label}</label><span class="form-group__controls">{control}</span></div>""";

    private const string DateInput = "<input name=\"view:panel:form:ausfuehrungsdatum:ausfuehrungsdatum\" value=\"01.01.2027\">";

    private static string Form() => Html("ING Internetbanking", $"""
                    <div class="g2p-banking-header__account__iban">DE02 5001 0517 0137 0750 30</div>
                    <div class="content-container" style="padding-top:1200px"><form method="post">
                    <select name="{P}vorlage:vorlage"><option>-</option></select>
                    <button type="button">Suchen</button>
                    {Row("Empfänger", $"<textarea maxlength=\"70\" name=\"{P}zahlungsempfaenger:zahlungsempfaenger\">alt</textarea>")}
                    {Row("IBAN", $"<input name=\"{P}ibanBic:container:ibanBic:ibanBic\" onchange=\"this.value = this.value.replace(/(.{"{4}"})(?=.)/g, '$1 ')\">")}
                    {Row("Betrag", $"<input maxlength=\"12\" name=\"{P}betrag:betrag\" onchange=\"this.value = this.value.replace('1000', '1.000')\">")}
                    {Row("Verwendungszweck", $"<textarea maxlength=\"140\" name=\"{P}verwendungszweck:verwendungszweck\"></textarea>")}
                    {Row("Ausführungsdatum", DateInput)}
                    {Row("Referenz", $"<input maxlength=\"35\" name=\"{P}e2eReferenz:e2eReferenz\">")}
                    <button type="submit" name="buttons:cancel">Abbrechen</button><button type="submit" name="buttons:next">Übernehmen</button>
                    </form></div>
                    """);

    /// <summary>The refused date, exactly as ING marks it up: the field, its row, and the text tied to it.</summary>
    private static string RefusedDate(string text) =>
        $"""<div class="form-group form-group--has-error"><label class="form-group__label">Ausführungsdatum</label><span class="form-group__controls"><input id="d1" class="form-group--error-field" aria-invalid="true" aria-describedby="d1err" name="{P}ausfuehrungsdatum:ausfuehrungsdatum" value="17.01.2027"><small id="d1err" class="form-group__error">{text}</small></span></div>""";

    /// <summary>ING's summary of an ordinary transfer, which waits for the approval in the app, with the submitted values.</summary>
    private string Summary()
    {
        var form = HttpUtility.ParseQueryString(_submitted);
        string V(string name) => HttpUtility.HtmlEncode(form[P + name] ?? "");
        return Html("ING Internetbanking", $"""
            <div class="g2p-banking-header__account__iban">DE02 5001 0517 0137 0750 30</div>
            <main><div class="content-container"><section class="notification notification--info"><div class="notification__content">Bitte achten Sie am Ausführungstermin auf ausreichende Kontodeckung.</div></section>
            <h2>Überweisungsdaten</h2>
            <div class="form-group"><label>Empfänger</label><span class="form-group__controls form-group--static"><span class="form-group--text-bold u-line-break">{V("zahlungsempfaenger:zahlungsempfaenger")}</span>{_nameCheck}</span></div><div>IBAN</div><div>{V("ibanBic:container:ibanBic:ibanBic")}</div>
            <div>Betrag</div><div>{V("betrag:betrag")} €</div><div>Ausführung am</div><div>{V("ausfuehrungsdatum:ausfuehrungsdatum")}</div>
            <h2>Freigabe</h2><section title="Information" class="notification notification--smartsecure"><div id="ss1" class="notification__content" aria-live="polite"><h2 class="heading--xs">{_prompt}</h2></div></section>
            <form method="post"><button class="u-visuallyhidden button orange" style="position:absolute;width:1px;height:1px;overflow:hidden;clip:rect(0 0 0 0)" name="buttons:next" type="submit">Ausführen</button>
            <button class="button grey" name="buttons:cancel" type="submit">Abbrechen</button><button class="button grey" name="buttons:previous" type="submit">Zurück</button></form>
            </div></main>
            """);
    }

    /// <summary>ING's warning that the name doesn't match the IBAN's holder, on the same address.</summary>
    private static string NameWarning() => Html("ING Internetbanking", """
        <main><section class="notification notification--warning"><div class="notification__content"><h2 class="heading--xs">Name und IBAN passen nicht zusammen.</h2>
        <p>Wenn Sie fortfahren, kann das Geld an die falsche Person gehen.</p>
        <ing-collapsible><ing-collapsible-invoker slot="invoker">Warum sehe ich diesen Hinweis?</ing-collapsible-invoker><div slot="content" hidden>Erklärung</div></ing-collapsible></div></section>
        <form method="post"><button class="button orange" name="buttons:previous" type="submit">Empfänger-/in korrigieren</button>
        <button class="button grey" name="buttons:next" type="submit">Trotzdem weiter</button></form></main>
        """);

    /// <summary>ING's confirmation of an ordinary transfer, on the same address.</summary>
    private string BankConfirmation()
    {
        var form = HttpUtility.ParseQueryString(_submitted);
        string V(string name) => HttpUtility.HtmlEncode(form[P + name] ?? "");
        return Html("ING Internetbanking", $"""
            <main><div class="feedbackPanelSUCCESS"><div><section class="notification notification--success"><div class="notification__content">
            <h2 class="heading--xs">Vielen Dank. Ihr Auftrag wurde angenommen.</h2></div></section></div></div>
            <div>Betrag {V("betrag:betrag")} €</div><div>Ausführung am {V("ausfuehrungsdatum:ausfuehrungsdatum")}</div>
            <a class="button orange" href="/app/obligo">Zur Übersicht</a><a class="button grey" href="/app/obligo/umsatzanzeige">Zur Umsatzanzeige</a>
            <a class="button grey" href="/app/zahlungsverkehr/ueberweisung_giro">Neue Überweisung</a><a class="button grey" href="/vorlage">Als Vorlage speichern</a></main>
            """);
    }

    /// <summary>The result of the name check, which ING shows inside the recipient's value.</summary>
    private const string Note = "<ing-notification-inline type=\"success\">Der Name stimmt mit dem Kontoinhaber überein.</ing-notification-inline>";

    /// <summary>ING's approval or confirmation page: the same nesting as the real one, with the approval's parts on both.</summary>
    private string Apps()
    {
        var form = HttpUtility.ParseQueryString(_submitted);
        string V(string name) => HttpUtility.HtmlEncode(form["view:panel:form:" + name] ?? "");
        var rows = string.Concat(new[]
        {
            ("Auftraggeber", "Erika Muster"), ("Zahlungsempfänger", V("zahlungsempfaenger:zahlungsempfaenger")), ("IBAN", V("ibanBic:container:ibanBic:ibanBic")),
            ("Bank", "Example Bank"), ("Betrag", V("betrag:betrag") + "&nbsp;€"), ("Ausführung am", V("ausfuehrungsdatum:ausfuehrungsdatum")),
            ("Referenz", V("e2eReferenz:e2eReferenz")),
        }.Select(r => $"<dt>{r.Item1}</dt><dd>\n  <span>{r.Item2}</span>\n{(r.Item1 == "Zahlungsempfänger" ? Note : "")}</dd>"));
        static string Shadow(string tag, string inner, string attributes = "") =>
            $"<{tag} {attributes}><template shadowrootmode=\"open\"><style>:host {{ display: block }}</style>{inner}</template></{tag}>";
        var push = _confirmed ? "" : Shadow("ing-push-means", Shadow("ing-push-means", "Freigabe in der App"));
        var complete = _confirmed ? Shadow("ing-approval-complete", Shadow("ing-approval-success-img", "ok") + "<h2>Vielen Dank, das hat geklappt</h2>") : "";
        return Html("ING - Credit transfer", Shadow("ing-feat-payment", Shadow("ing-transfer-main",
            complete
            + Shadow("ing-payment-preview", $"<dl>{rows}</dl>")
            + Shadow("ing-payment-approval", Shadow("ing-feat-approval", Shadow("ing-feat-consent", Shadow("ing-consent-means-container",
                push + "<button>Neue Überweisung</button>")))))));
    }

    private async Task WithPageAsync(Func<IngTransferPage, IBrowserSession, Task> test)
    {
        await using var service = new BrowserService(NullLogger<BrowserService>.Instance, new LocalChromeLauncher(_chrome));
        await using var browser = await service.OpenSessionAsync(CancellationToken.None);
        var options = new PaymentOptions { PageTimeout = TimeSpan.FromSeconds(5), PollInterval = TimeSpan.FromMilliseconds(50), StableFor = TimeSpan.FromMilliseconds(300) };
        await browser.NavigateAsync(new Uri(_sites.Banking, "app/obligo/obligo"), CancellationToken.None);
        await test(new IngTransferPage(browser, _sites, options, NullLogger.Instance), browser);
    }

    /// <summary>Why the app stopped, or null when it didn't.</summary>
    private static async Task<string?> StopAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (TransferStoppedException ex) { return ex.Reason.ToString(); }
    }

    private static async Task FillAndCheckAsync(IngTransferPage page, bool instant = false)
    {
        await page.OpenFormAsync(PayingIban, CancellationToken.None);
        await page.FillAsync(Details, Date, Reference, CancellationToken.None, instant);
        await page.CheckAsync(Details, Date, Reference, PayingIban, CancellationToken.None, instant);
    }

    private static Task<TransferResult> ResultAsync(IngTransferPage page) => page.ResultAsync(Details, Date, Reference, CancellationToken.None);

    [Test]
    public Task The_form_is_filled_in_checked_and_submitted_once_and_both_result_pages_are_read() => WithPageAsync(async (page, browser) =>
    {
        var seen = new List<Uri?>();
        browser.ObservePages(u => { lock (seen) seen.Add(u); });
        _form = WithInstant();
        await FillAndCheckAsync(page, instant: true);
        Assert.That(_submits, Is.Zero, "filling in must not submit");
        Assert.That(await ResultAsync(page), Is.EqualTo(TransferResult.None));
        await page.ClickNextAsync(CancellationToken.None);

        var result = TransferResult.None;
        for (var i = 0; i < 100 && result.Page != TransferPage.Approval; i++)
        {
            await Task.Delay(50);
            result = await ResultAsync(page);
        }
        Assert.That(result, Is.EqualTo(new TransferResult(TransferPage.Approval, TransferMatch.Same, false, true)));
        Assert.That(_submits, Is.EqualTo(1));
        Assert.That(HttpUtility.ParseQueryString(_submitted)["view:panel:form:zahlungsempfaenger:zahlungsempfaenger"], Is.EqualTo(Details.Recipient));
        Assert.That(HttpUtility.ParseQueryString(_submitted)["view:panel:form:betrag:betrag"], Is.EqualTo("1.000,00"));

        // Next isn't there any more, so another click does nothing.
        await page.ClickNextAsync(CancellationToken.None);
        _confirmed = true;
        await browser.NavigateAsync(new Uri(_sites.Apps, "zahlungsverkehr"), CancellationToken.None);
        Assert.That(await ResultAsync(page), Is.EqualTo(new TransferResult(TransferPage.Confirmation, TransferMatch.Same, false, true)));
        Assert.That(_submits, Is.EqualTo(1));
        lock (seen)
        {
            Assert.That(seen, Has.Some.Matches<Uri?>(u => u?.AbsolutePath == "/app/zahlungsverkehr/ueberweisung_giro"));
            Assert.That(seen, Has.Some.Matches<Uri?>(u => u?.AbsolutePath == "/zahlungsverkehr"));
            Assert.That(seen, Has.None.Null);
        }

        // the wrong path, a hidden confirmation, another name check, and the approval's parts without "Vielen Dank"
        await browser.NavigateAsync(new Uri(_sites.Apps, "other"), CancellationToken.None);
        Assert.That(await ResultAsync(page), Is.EqualTo(TransferResult.None));
        foreach (var (from, to, expected) in new[]
        {
            ("<body>", "<body style=\"visibility:hidden\">", TransferPage.Other),
            ("Vielen Dank, das", "Leider nicht, das", TransferPage.Other),
            ("<ing-approval-success-img ", "<ing-approval-error-img ", TransferPage.Other),
            ("stimmt mit dem", "stimmt nicht mit dem", TransferPage.Confirmation),
        })
        {
            _result = html => html.Replace(from, to, StringComparison.Ordinal);
            await browser.NavigateAsync(new Uri(_sites.Apps, "zahlungsverkehr"), CancellationToken.None);
            var read = await ResultAsync(page);
            Assert.That((read.Page, read.NameMatches), Is.EqualTo((expected, false)), to);
        }
        _result = html => html.Replace("<dt>Referenz</dt>", "<dt>Referenz</dt><p></p>", StringComparison.Ordinal);
        await browser.NavigateAsync(new Uri(_sites.Apps, "zahlungsverkehr"), CancellationToken.None);
        Assert.That((await ResultAsync(page)).Summary, Is.EqualTo(TransferMatch.Unclear));
        // only the name check's result may be in the recipient's value, nothing else
        _result = html => html.Replace(Note, Note + "<span>oder jemand anders</span>", StringComparison.Ordinal);
        await browser.NavigateAsync(new Uri(_sites.Apps, "zahlungsverkehr"), CancellationToken.None);
        Assert.That((await ResultAsync(page)).Summary, Is.EqualTo(TransferMatch.Different));
    });

    [Test]
    public async Task A_changed_form_is_never_submitted()
    {
        const string Header = "<div class=\"g2p-banking-header__account__iban\">DE02 5001 0517 0137 0750 30</div>";
        foreach (var (name, change, expected) in new (string, Func<string, string>, string)[]
        {
            ("no header", h => h.Replace(Header, "", StringComparison.Ordinal), "AccountMismatch"),
            ("two headers", h => h.Replace(Header, Header + Header, StringComparison.Ordinal), "AccountMismatch"),
            ("another account", h => h.Replace("DE02 5001 0517 0137 0750 30", "DE89 3704 0044 0532 0130 00", StringComparison.Ordinal), "AccountMismatch"),
            ("shortened", h => h.Replace("maxlength=\"70\"", "maxlength=\"10\"", StringComparison.Ordinal), "ValueMismatch"),
            ("renamed", h => h.Replace("e2eReferenz:e2eReferenz", "e2e:e2e", StringComparison.Ordinal), "PageChanged"),
            ("hidden", h => h.Replace("<input maxlength=\"35\"", "<input type=\"hidden\"", StringComparison.Ordinal), "PageChanged"),
            ("two buttons", h => h.Replace("</form>", "<button type=\"submit\" name=\"buttons:next\">Weiter</button></form>", StringComparison.Ordinal), "PageChanged"),
        })
        {
            _form = change;
            await WithPageAsync(async (page, _) => Assert.That(await StopAsync(() => FillAndCheckAsync(page)), Is.EqualTo(expected), name));
        }
        Assert.That(_submits, Is.Zero);
    }

    private static Func<string, string> WithInstant(int count = 1) =>
        h => h.Replace("</body>", string.Concat(Enumerable.Range(0, count).Select(i => i == 0 ? Instant : Instant.Replace("ipbox", "ipbox" + i, StringComparison.Ordinal)))
            + "</body>", StringComparison.Ordinal);

    [Test]
    public Task A_ticked_instant_transfer_appearing_after_the_date_is_unticked() => WithPageAsync(async (page, browser) =>
    {
        _form = WithInstant();
        await FillAndCheckAsync(page);
        Assert.That(await browser.ReadAsync("() => String(document.querySelectorAll('input[type=checkbox]:checked').length + '/' + document.querySelectorAll('input[type=checkbox]').length)", ""),
            Is.EqualTo("0/1"));
        await page.ClickNextAsync(CancellationToken.None);
        Assert.That(await page.RefusalAsync(Details, Date, Reference, CancellationToken.None), Is.Null);
        Assert.That(_submits, Is.EqualTo(1));
        Assert.That(HttpUtility.ParseQueryString(_submitted)[P + "instantpayment:instantpayment"], Is.Null, "sent as an ordinary transfer");
    });

    [Test]
    public Task An_ordinary_transfer_waits_on_INGs_summary_and_its_success_is_read() => WithPageAsync(async (page, browser) =>
    {
        _form = WithInstant();
        await FillAndCheckAsync(page);
        await page.ClickNextAsync(CancellationToken.None);
        Assert.That(await page.RefusalAsync(Details, Date, Reference, CancellationToken.None), Is.Null);
        var result = TransferResult.None;
        for (var i = 0; i < 100 && result.Page != TransferPage.Approval; i++)
        {
            await Task.Delay(50);
            result = await ResultAsync(page);
        }
        Assert.That(result, Is.EqualTo(new TransferResult(TransferPage.Approval, TransferMatch.Same, false, true, "Jetzt die ING App öffnen und dort den Auftrag freigeben.")));
        Assert.That(browser.Url.AbsolutePath, Is.EqualTo("/app/zahlungsverkehr/ueberweisung_giro"));

        // declined: only the prompt's text changes; without a name check, or with another one, the name isn't confirmed
        foreach (var (prompt, check, name) in new[]
        {
            ("Der Auftrag wurde abgebrochen.", _nameCheck, true),
            (_prompt, "", false),
            (_prompt, _nameCheck.Replace("type=\"success\"", "type=\"warning\"", StringComparison.Ordinal), false),
        })
        {
            (_prompt, _nameCheck) = (prompt, check);
            await browser.ReadAsync("(h) => { document.open(); document.write(h); document.close(); return ''; }", Summary());
            var read = await ResultAsync(page);
            Assert.That((read.Page, read.NameMatches, read.Text), Is.EqualTo((TransferPage.Approval, name, prompt)), prompt + check);
        }

        // the hidden "Ausführen" is never clicked: the page submits itself after the approval
        await page.ClickNextAsync(CancellationToken.None);
        await Task.Delay(300);
        Assert.That(_submits, Is.EqualTo(1));
        _bankConfirmed = true;
        await browser.NavigateAsync(new Uri(_sites.Banking, "app/zahlungsverkehr/ueberweisung_giro"), CancellationToken.None);
        Assert.That(await ResultAsync(page), Is.EqualTo(new TransferResult(TransferPage.Confirmation, TransferMatch.Same, false, false)));

        // without the success notification, or with another value, it's no confirmation
        _form = h => h;
        foreach (var (from, to, expected) in new[]
        {
            ("notification--success", "notification--error", TransferPage.Other),
            ("feedbackPanelSUCCESS", "feedbackPanelERROR", TransferPage.Other),
        })
        {
            var html = BankConfirmation().Replace(from, to, StringComparison.Ordinal);
            await browser.ReadAsync("(h) => { document.open(); document.write(h); document.close(); return ''; }", html);
            Assert.That((await ResultAsync(page)).Page, Is.EqualTo(expected), to);
        }
        Assert.That(_submits, Is.EqualTo(1));
    });

    [Test]
    public Task INGs_name_warning_is_read_and_nothing_is_clicked() => WithPageAsync(async (page, _) =>
    {
        _nameWarning = true;
        _form = WithInstant();
        await FillAndCheckAsync(page);
        await page.ClickNextAsync(CancellationToken.None);
        Assert.That(await page.RefusalAsync(Details, Date, Reference, CancellationToken.None), Is.Null); // the result decides
        var r = await ResultAsync(page);
        Assert.That((r.Page, r.Text), Is.EqualTo((TransferPage.NameWarning,
            "Name und IBAN passen nicht zusammen. Wenn Sie fortfahren, kann das Geld an die falsche Person gehen.")));
        Assert.That(_submits, Is.EqualTo(1));
    });

    /// <summary>ING's payee check when the name only nearly matches: which name to use, as ING's newer pages show it.</summary>
    private static string NameChoice(bool shadow) => Html("ING Internetbanking", shadow
        ? """
          <main><h1>Empfängername überprüfen</h1><p>Der eingegebene Empfängername stimmt nur nahezu mit dem für diese IBAN hinterlegten Namen überein.</p>
          <ing-choice data-name="Muster Verrechnungsstelle GmbH" data-hint="- Hinterlegter Empfängername" data-checked="true"></ing-choice>
          <ing-choice data-name="Muster" data-hint="- Ihre Eingabe (DE89 3704 0044 0532 0130 00)"></ing-choice>
          <button>Abbrechen</button><button>Mit diesem Namen weiter</button></main>
          <script>customElements.define('ing-choice', class extends HTMLElement { connectedCallback() {
            const r = this.attachShadow({ mode: 'open' });
            r.innerHTML = '<div role="radio" aria-checked="' + (this.dataset.checked || 'false') + '" tabindex="0"><strong></strong> <span></span><input type="radio" name="n" style="opacity:0;position:absolute"></div>';
            r.querySelector('strong').textContent = this.dataset.name; r.querySelector('span').textContent = this.dataset.hint; } });</script>
          """
        : """
          <main class="main" role="main"><div class="content-container g2p-no-background"><section class="g2p-content-card">
          <form method="post" action="./ueberweisung_giro" novalidate="novalidate"><div class="form-container">
          <h2 class="form-container_legend">Empfängername überprüfen</h2><div class="form-container_content">
          <p><strong>Welchen Empfängernamen wollen Sie verwenden?</strong></p>
          <p>Der eingegebene Empfängername stimmt nur nahezu mit dem für diese IBAN hinterlegten Namen überein.</p>
          <div><div class="form-group__controls gap-top-2">
          <label class="form-group__controls-radio form-group__controls-radio--right"><span><strong>Muster Verrechnungsstelle GmbH</strong> - Hinterlegter Empfängername</span>
          <input class="input-field__radio--right" type="radio" name="view:panel:form:radioGroup" checked="checked" value="radio0"></label>
          <label class="form-group__controls-radio form-group__controls-radio--right"><span><strong>Muster</strong> - Ihre Eingabe</span>
          <input class="input-field__radio--right" type="radio" name="view:panel:form:radioGroup" value="radio1"></label>
          </div></div></div></div>
          <button class="button orange font19" name="buttons:next" type="submit">Auswahl übernehmen</button>
          <button class="button grey font19" name="buttons:previous" type="submit">Zurück</button></form></section></div></main>
          """);

    [Test]
    public Task INGs_choice_of_the_name_is_read_with_both_names_and_nothing_is_clicked() => WithPageAsync(async (page, browser) =>
    {
        _form = WithInstant();
        await FillAndCheckAsync(page);
        Assert.That((await ResultAsync(page)).Page, Is.Not.EqualTo(TransferPage.NameChoice)); // the form isn't it
        await page.ClickNextAsync(CancellationToken.None);
        for (var i = 0; i < 100 && Volatile.Read(ref _submits) == 0; i++) await Task.Delay(50);
        await Task.Delay(500); // the summary loads
        foreach (var shadow in new[] { false, true })
        {
            await browser.ReadAsync("(h) => { document.open(); document.write(h); document.close(); return ''; }", NameChoice(shadow));
            var r = await ResultAsync(page);
            Assert.That(r.Page, Is.EqualTo(TransferPage.NameChoice), shadow ? "shadow" : "plain");
            Assert.That(r.Options, Is.EqualTo(new[] { "Muster Verrechnungsstelle GmbH - Hinterlegter Empfängername", shadow ? "Muster - Ihre Eingabe (…)" : "Muster - Ihre Eingabe" }));
        }
        // a third option: not it
        await browser.ReadAsync("(h) => { document.open(); document.write(h); document.close(); return ''; }",
            NameChoice(false).Replace("value=\"radio1\"></label>", "value=\"radio1\"></label><label>Andere<input type=\"radio\" name=\"view:panel:form:radioGroup\" value=\"radio2\"></label>", StringComparison.Ordinal));
        Assert.That((await ResultAsync(page)).Page, Is.Not.EqualTo(TransferPage.NameChoice));
        Assert.That(_submits, Is.EqualTo(1));
    });

    [Test]
    public Task The_owners_choice_of_the_name_is_ticked_and_sent_with_INGs_button() => WithPageAsync(async (page, browser) =>
    {
        _form = WithInstant();
        await FillAndCheckAsync(page);
        await page.ClickNextAsync(CancellationToken.None);
        for (var i = 0; i < 100 && Volatile.Read(ref _submits) == 0; i++) await Task.Delay(50);
        await Task.Delay(500);
        await browser.ReadAsync("(h) => { document.open(); document.write(h); document.close(); return ''; }", NameChoice(false));
        var options = (await ResultAsync(page)).Options!;
        Assert.That(await page.ChooseNameAsync(1, ["Muster", "x"], CancellationToken.None), Is.False); // another page
        Assert.That(Volatile.Read(ref _submits), Is.EqualTo(1));
        Assert.That(await page.ChooseNameAsync(1, options, CancellationToken.None), Is.True);
        for (var i = 0; i < 100 && Volatile.Read(ref _submits) == 1; i++) await Task.Delay(50);
        Assert.That(_submits, Is.EqualTo(2));
        var sent = HttpUtility.ParseQueryString(_submitted);
        Assert.That((sent["view:panel:form:radioGroup"], sent["buttons:next"]), Is.EqualTo(("radio1", "")));
    });

    [Test]
    public async Task Two_checkboxes_or_one_ticked_again_stop_before_Next()
    {
        _form = WithInstant(2);
        await WithPageAsync(async (page, _) => Assert.That(await StopAsync(() => FillAndCheckAsync(page)), Is.EqualTo("PageChanged")));
        // ticked again by the page after it was unticked: CheckAsync notices
        _form = h => WithInstant()(h).Replace("</body>",
            "<script>setInterval(() => document.querySelectorAll('input[type=checkbox]').forEach(c => c.checked = true), 20)</script></body>", StringComparison.Ordinal);
        await WithPageAsync(async (page, _) => Assert.That(await StopAsync(() => FillAndCheckAsync(page)), Is.EqualTo("PageChanged")));
        Assert.That(_submits, Is.Zero);
    }

    private const string Refusal = "Das gewählte Datum ist kein Geschäftstag. Der nächstmögliche Ausführungstermin nach dem gewählten Datum ist der 18.01.2027.";

    [Test]
    public async Task A_field_marked_invalid_after_Next_is_a_refusal_with_its_text_and_date()
    {
        foreach (var (name, marked) in new (string, string)[]
        {
            ("ING's markup", RefusedDate(Refusal)),
            ("aria", $"""<span><input aria-invalid="true" aria-describedby="hint err" name="{P}ausfuehrungsdatum:ausfuehrungsdatum" value="15.01.2027"><span id="hint" style="display:none">TT.MM.JJJJ</span><span id="err">{Refusal}</span></span>"""),
            ("row class", $"""<div class="g2p-form__row g2p-form__row--error"><label>Ausführungsdatum</label>{DateInput}<div class="g2p-form__error-text"><p>{Refusal}</p></div></div>"""),
            ("wicket", $"""<div class="error"><label>Datum</label>{DateInput}<ul class="feedbackPanel"><li class="feedbackPanelERROR"><span>{Refusal}</span></li></ul></div>"""),
        })
        {
            _refuse = h => h.Replace(DateInput, marked, StringComparison.Ordinal);
            await WithPageAsync(async (page, _) =>
            {
                await FillAndCheckAsync(page);
                await page.ClickNextAsync(CancellationToken.None);
                var refusal = await page.RefusalAsync(Details, Date, Reference, CancellationToken.None);
                Assert.That(refusal, Is.EqualTo(new TransferRefusal(Refusal, new DateOnly(2027, 1, 18))), name);
                Assert.That(await ResultAsync(page), Is.EqualTo(TransferResult.None));
            });
        }
        Assert.That(_submits, Is.EqualTo(4));
    }

    [Test]
    public async Task A_field_marked_invalid_before_Next_is_never_submitted()
    {
        _form = h => h.Replace(DateInput, $"""<div class="has-error">{DateInput}<span role="alert">kein Geschäftstag {Details.Iban}</span></div>""", StringComparison.Ordinal);
        await WithPageAsync(async (page, _) =>
        {
            await page.OpenFormAsync(PayingIban, CancellationToken.None);
            await page.FillAsync(Details, Date, Reference, CancellationToken.None);
            var ex = await Assert.ThrowsAsync<TransferStoppedException>(() => page.CheckAsync(Details, Date, Reference, PayingIban, CancellationToken.None));
            Assert.That(ex!.Refusal, Is.EqualTo(new TransferRefusal("kein Geschäftstag …", null)));
        });
        Assert.That(_submits, Is.Zero);
    }

    [Test]
    public Task An_error_page_on_the_other_host_is_no_refusal_but_its_text_is_read() => WithPageAsync(async (page, _) =>
    {
        _result = _ => Html("ING", "<header>Menü</header><main><h1>Ups da ist etwas schief gelaufen</h1><p>Schalten Sie die Echtzeitüberweisung bitte aus und versuchen Sie es erneut.</p><button>OK</button></main>");
        _form = WithInstant();
        await FillAndCheckAsync(page, instant: true);
        await page.ClickNextAsync(CancellationToken.None);
        Assert.That(await page.RefusalAsync(Details, Date, Reference, CancellationToken.None), Is.Null);
        Assert.That(await ResultAsync(page), Is.EqualTo(TransferResult.None));
        Assert.That(await page.MessageAsync(Details, Reference, CancellationToken.None),
            Is.EqualTo("Ups da ist etwas schief gelaufen Schalten Sie die Echtzeitüberweisung bitte aus und versuchen Sie es erneut."));
        Assert.That(_submits, Is.EqualTo(1));
    });

    [Test]
    public async Task A_covered_button_isnt_clicked_and_a_new_tab_is_noticed()
    {
        _form = h => h.Replace("</body>", "<div style=\"position:fixed;inset:0;background:#fff\"></div></body>", StringComparison.Ordinal);
        await WithPageAsync(async (page, browser) =>
        {
            await FillAndCheckAsync(page);
            await page.ClickNextAsync(CancellationToken.None);
            await Task.Delay(300);
            Assert.That(_submits, Is.Zero);

            var tab = new TaskCompletionSource();
            browser.ObservePages(u => { if (u == null) tab.TrySetResult(); });
            await browser.ReadAsync("() => { const b = document.createElement('button'); b.id = 'tab'; b.textContent = 'Tab'; b.style = 'position:fixed;z-index:9;top:0'; b.onclick = () => window.open('about:blank'); document.body.append(b); return ''; }", "");
            Assert.That(await browser.ClickOnlyAsync("#tab"), Is.True);
            await tab.Task.WaitAsync(TimeSpan.FromSeconds(5));
        });
    }
}
