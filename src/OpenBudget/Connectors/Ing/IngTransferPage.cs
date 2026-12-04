#pragma warning disable S1075 // ING's web banking lives at fixed, published addresses
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenBudget.Browser;
using OpenBudget.Models;
using OpenBudget.Payments;

namespace OpenBudget.Connectors.Ing;

/// <summary>Where ING's two sites live. Only these exact origins are accepted (tests use local ones).</summary>
public sealed record IngSites(Uri Banking, Uri Apps)
{
    public static readonly IngSites Default = new(IngWebClient.DefaultBase, new Uri("https://apps.ing.de/"));

    internal static string Origin(Uri url) => url.GetLeftPart(UriPartial.Authority);
}

/// <summary>The app stopped before submitting: it never clicks again, but its owner can.</summary>
public sealed class TransferStoppedException : Exception
{
    public TransferStoppedException()
    {
    }

    public TransferStoppedException(string message) : base(message)
    {
    }

    public TransferStoppedException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public TransferStoppedException(PaymentReason reason, bool final = false) : base(reason.ToString()) => (Reason, Final) = (reason, final);

    /// <summary>ING refused the form before it was submitted. The message isn't this exception's, so it's never logged.</summary>
    public TransferStoppedException(TransferRefusal refusal) : base(nameof(PaymentReason.Refused)) =>
        (Reason, Final, Refusal) = (PaymentReason.Refused, true, refusal);

    public PaymentReason Reason { get; }

    /// <summary>Something is certainly wrong (another account pays), so the owner isn't asked to go on with this page.</summary>
    public bool Final { get; }

    /// <summary>What ING said, when it refused the form.</summary>
    public TransferRefusal? Refusal { get; }
}

/// <summary>
/// ING showed the form again with fields marked invalid: what it said next to them (cut short, without the payment's
/// details), and the last date in it after the requested one. Never logged.
/// </summary>
/// <param name="Reason">
/// <see cref="PaymentReason.Refused"/>, or <see cref="PaymentReason.NameCheck"/> when ING warned that the name doesn't
/// match the IBAN and asked whether to go on anyway (never done).
/// </param>
public sealed record TransferRefusal(string Message, DateOnly? SuggestedDate, PaymentReason Reason = PaymentReason.Refused)
{
    public override string ToString() => nameof(TransferRefusal);
}

/// <summary>How a value on the page compares with the payment.</summary>
public enum TransferMatch
{
    /// <summary>The same.</summary>
    Same,

    /// <summary>Missing, or written in a way the app doesn't know.</summary>
    Unclear,

    /// <summary>Certainly something else.</summary>
    Different,
}

/// <summary>What the page shows after the form was submitted.</summary>
public enum TransferPage
{
    /// <summary>Nothing the app knows.</summary>
    Other,

    /// <summary>ING waits for the approval in its app.</summary>
    Approval,

    /// <summary>ING says thank you.</summary>
    Confirmation,

    /// <summary>
    /// ING's banking page after Next warning that the name doesn't match the IBAN, with a visible button to go on anyway
    /// (never clicked). Nothing was submitted yet.
    /// </summary>
    NameWarning,

    /// <summary>
    /// ING's payee check after Next when the name only nearly matches: it asks which name to use, the one it has for the
    /// IBAN or the one entered, as two radio options (never chosen by the app). Nothing was submitted yet.
    /// </summary>
    NameChoice,
}

/// <summary>A reading of the page after the form was submitted.</summary>
/// <param name="Text">
/// ING's notification, cleaned, for the payment's owner only: the warning on <see cref="TransferPage.NameWarning"/>, and
/// the approval prompt (<c>notification--smartsecure</c>) on the banking summary, whose text changes when the approval
/// ends without success. Null on the apps pages. Never logged, so it isn't part of <see cref="ToString"/>.
/// </param>
public sealed record TransferResult(TransferPage Page, TransferMatch Summary, bool PurposeShown, bool NameMatches, string? Text = null)
{
    public static readonly TransferResult None = new(TransferPage.Other, TransferMatch.Unclear, false, false);

    /// <summary>On <see cref="TransferPage.NameChoice"/>: the two options' texts as ING shows them. Never logged.</summary>
    public IReadOnlyList<string>? Options { get; init; }

    public override string ToString() => $"{Page} {Summary} {PurposeShown} {NameMatches}";
}

/// <summary>
/// ING's pages for a scheduled SEPA transfer, used like a person would: it opens the paying account, its scheduled
/// transfers and a new one, fills in the form, and reads the result. Every element must be unique. It only ever clicks
/// the links and the one button named here, and never types anything but the six values. Nothing it reads is logged.
/// </summary>
internal sealed class IngTransferPage
{
    internal const string FieldPrefix = "view:panel:form:";
    internal const string RecipientField = FieldPrefix + "zahlungsempfaenger:zahlungsempfaenger";
    internal const string IbanField = FieldPrefix + "ibanBic:container:ibanBic:ibanBic";
    internal const string AmountField = FieldPrefix + "betrag:betrag";
    internal const string PurposeField = FieldPrefix + "verwendungszweck:verwendungszweck";
    internal const string DateField = FieldPrefix + "ausfuehrungsdatum:ausfuehrungsdatum";

    /// <summary>ING's checkbox for an instant transfer, ticked by default once a date is filled in.</summary>
    internal const string InstantField = FieldPrefix + "instantpayment:instantpayment";
    internal const string ReferenceField = FieldPrefix + "e2eReferenz:e2eReferenz";
    internal const string NextSelector = "button[name=\"buttons:next\"][type=\"submit\"]";

    internal static readonly string[] Fields = [RecipientField, IbanField, AmountField, PurposeField, DateField, ReferenceField];

    /// <summary>The longest message kept from a page.</summary>
    internal const int MessageLength = 300;

    /// <summary>
    /// The only place that decides whether ING marked a field invalid, and what it said about it (JavaScript, used by
    /// <see cref="PageScript"/>). <c>marked(e)</c>: <c>aria-invalid="true"</c>, or a class whose last part is "error" or
    /// "invalid" (<c>error</c>, <c>has-error</c>, <c>g2p-form__row--error</c>, <c>is-invalid</c>…). <c>fieldError(f)</c> is
    /// null unless the field, or an element between it and its form, is marked. Then it's the visible text tied to the
    /// field (<c>aria-errormessage</c>, <c>aria-describedby</c>), else that of alerts and error or feedback elements in the
    /// marked element, else the marked element's own text without labels and form fields. ING's wording is never used.
    /// </summary>
    internal const string FieldErrorJs = """
        const marked = e => e.getAttribute('aria-invalid') === 'true' || Array.from(e.classList).some(c => /(^|[-_])(error|invalid)$/i.test(c));
        const shown = e => e.getClientRects().length > 0 && e.checkVisibility({ opacityProperty: true, visibilityProperty: true });
        const plain = n => n.nodeType === 3 ? n.data
          : n.nodeType !== 1 || /^(STYLE|SCRIPT|TEMPLATE|INPUT|TEXTAREA|SELECT|OPTION|BUTTON|LABEL)$/.test(n.tagName) || !shown(n) ? ''
          : ' ' + Array.from(n.childNodes).map(plain).join('') + ' ';
        const tidy = s => s.replace(/\s+/g, ' ').trim();
        const errorLike = e => e.getAttribute('role') === 'alert' || Array.from(e.classList).some(c => /(error|invalid|feedback)/i.test(c));
        const fieldError = f => {
          const form = f.form || f.closest('form');
          let mark = null;
          for (let e = f; e && e !== form && e !== document.body; e = e.parentElement) if (marked(e)) { mark = e; break; }
          if (!mark) return null;
          const ids = ((f.getAttribute('aria-errormessage') || '') + ' ' + (f.getAttribute('aria-describedby') || '')).split(/\s+/).filter(Boolean);
          let text = tidy(ids.map(id => document.getElementById(id)).filter(e => e && shown(e)).map(plain).join(' '));
          const box = mark === f ? f.parentElement : mark;
          if (!text && box) {
            const found = Array.from(box.querySelectorAll('*')).filter(e => !e.contains(f) && errorLike(e));
            text = tidy(found.filter(e => !found.some(o => o !== e && o.contains(e))).map(plain).join(' '));
          }
          if (!text && box) text = tidy(plain(box));
          return text;
        };
        """;

    /// <summary>
    /// The transfer form's checkboxes (JavaScript): every checkbox inside the <c>form</c> element that holds the
    /// recipient's field, hidden or not. ING's instant-transfer checkbox (<see cref="InstantField"/>) is the only one there.
    /// </summary>
    internal const string CheckboxesJs = """
        const boxes = () => {
          const f = document.querySelectorAll('[name="view:panel:form:zahlungsempfaenger:zahlungsempfaenger"]');
          const form = f.length === 1 ? (f[0].form || f[0].closest('form')) : null;
          return form ? Array.from(form.querySelectorAll('input[type="checkbox"], [role="checkbox"]')) : [];
        };
        const ticked = e => e.matches('input') ? e.checked : e.getAttribute('aria-checked') === 'true';
        const isInstant = e => e.getAttribute('name') === 'view:panel:form:instantpayment:instantpayment';
        """;

    /// <summary>
    /// Ticks (argument "true") or unticks ING's instant-transfer checkbox, like a click, if it's the form's only
    /// checkbox. Returns how many checkboxes there are ("x" when the only one is another one).
    /// </summary>
    internal const string InstantScript = "(want) => { " + CheckboxesJs + """
          const all = boxes();
          if (all.length === 1 && !isInstant(all[0])) return 'x';
          if (all.length === 1 && ticked(all[0]) !== (want === 'true')) all[0].click();
          return String(all.length);
        }
        """;

    /// <summary>
    /// The main visible text of any page, through open shadow roots: the one <c>main</c> element's, or the body's. It's
    /// only passed to the payment's owner, never logged. The argument isn't used.
    /// </summary>
    internal const string MainTextScript = """
        () => {
          const shown = e => e.getClientRects().length > 0 && e.checkVisibility({ opacityProperty: true, visibilityProperty: true });
          const text = n => n.nodeType === 3 ? n.data
            : n.nodeType !== 1 || /^(STYLE|SCRIPT|TEMPLATE|NOSCRIPT|INPUT|TEXTAREA|SELECT|BUTTON|NAV|HEADER|FOOTER|ING-COLLAPSIBLE-INVOKER)$/.test(n.tagName)
              || n.getAttribute('slot') === 'invoker'
              || (getComputedStyle(n).display !== 'contents' && !shown(n)) ? ''
            : ' ' + (n.shadowRoot ? Array.from(n.shadowRoot.childNodes).map(text).join('') : '') + Array.from(n.childNodes).map(text).join('') + ' ';
          const main = document.querySelectorAll('main');
          return JSON.stringify({ origin: location.origin, text: text(main.length === 1 ? main[0] : document.body || document.documentElement) });
        }
        """;

    /// <summary>
    /// Describes a banking page: its address without the query, the title, and how often the elements the app uses
    /// occur. The argument isn't used.
    /// </summary>
    internal const string PageScript = "() => { " + FieldErrorJs + CheckboxesJs + " const usable = " + PuppeteerBrowserSession.UsableJs + """
          ;
          const all = s => Array.from(document.querySelectorAll(s));
          const names = ['zahlungsempfaenger:zahlungsempfaenger', 'ibanBic:container:ibanBic:ibanBic', 'betrag:betrag',
            'verwendungszweck:verwendungszweck', 'ausfuehrungsdatum:ausfuehrungsdatum', 'e2eReferenz:e2eReferenz'];
          const fields = names.map(n => {
            const found = all('[name="view:panel:form:' + n + '"]');
            return found.length === 1 && usable(found[0], false) ? found[0].value : null;
          });
          const invalid = names.map(n => {
            const found = all('[name="view:panel:form:' + n + '"]');
            return found.length === 1 ? fieldError(found[0]) : null;
          });
          const checks = boxes();
          const next = all('button[name="buttons:next"][type="submit"]');
          const nextAll = all('[name="buttons:next"]');
          const header = all('.g2p-banking-header__account__iban');
          return JSON.stringify({
            origin: location.origin, path: location.pathname, title: document.title, ready: document.readyState !== 'loading',
            overview: all('.g2p-account__row, .quicklinks__postbox').length, container: all('.content-container').length,
            values: fields, invalid, checkboxes: checks.length, ticked: checks.filter(ticked).length, instantBox: checks.length === 1 && isInstant(checks[0]), next: next.length === 1 && nextAll.length === 1 && usable(next[0], false),
            headers: header.length, payingAccount: header.length === 1 && usable(header[0], false) ? header[0].textContent : null,
          });
        }
        """;

    /// <summary>
    /// Clicks the one link with exactly the text in the argument. ING's menu links are hidden until the menu is open, but
    /// can be clicked by the page. Returns how many there were (it only clicks if there's one).
    /// </summary>
    internal const string LinkScript = """
        (text) => {
          const norm = s => (s || '').replace(/\s+/g, ' ').trim();
          const links = Array.from(document.querySelectorAll('a')).filter(a => norm(a.textContent) === text);
          if (links.length === 1) links[0].click();
          return String(links.length);
        }
        """;

    /// <summary>
    /// Reads ING's approval and confirmation pages through their open shadow roots. <c>deep</c> finds every matching
    /// element below a root, through all shadow roots (like Puppeteer's <c>&gt;&gt;&gt;</c>). The argument isn't used.
    /// </summary>
    internal const string ResultScript = """
        () => {
          const deep = (root, sel, out = []) => {
            if (!root) return out;
            if (root.shadowRoot) deep(root.shadowRoot, sel, out);
            for (const e of root.children || []) {
              if (e.matches(sel)) out.push(e);
              deep(e, sel, out);
            }
            return out;
          };
          const visible = e => {
            const r = e.getBoundingClientRect();
            const boxed = r.width > 0 && r.height > 0 && e.checkVisibility({ opacityProperty: true, visibilityProperty: true });
            return boxed || (getComputedStyle(e).display === 'contents' && deep(e, '*').some(c => c.getClientRects().length > 0
              && c.checkVisibility({ opacityProperty: true, visibilityProperty: true })));
          };
          const text = (n, skip) => n.nodeType === 3 ? n.data
            : n.nodeType === 1 && (/^(STYLE|SCRIPT|TEMPLATE)$/.test(n.tagName) || (skip && n.matches(skip))) ? ''
            : (n.shadowRoot ? text(n.shadowRoot, skip) + ' ' : '') + Array.from(n.childNodes).map(c => text(c, skip)).join('');
          const norm = s => s.replace(/\s+/g, ' ').trim();
          const one = (roots, sel) => { const found = roots.flatMap(r => deep(r, sel)); return found.length === 1 ? found : []; };
          const main = one(one([document.documentElement], 'ing-feat-payment'), 'ing-transfer-main');
          const complete = one(main, 'ing-approval-complete');
          const headings = one(complete, 'h2').filter(visible);
          const preview = one(main, 'ing-payment-preview').filter(visible);
          const lists = one(preview, 'dl').filter(visible);
          let summary = null;
          if (lists.length === 1) {
            summary = [];
            for (const dt of deep(lists[0], 'dt')) {
              const dd = dt.nextElementSibling;
              // ING shows the result of the name check inside the recipient's value. It's read below.
              summary.push([norm(text(dt)), dd && dd.matches('dd') && visible(dt) && visible(dd) ? norm(text(dd, 'ing-notification-inline')) : null]);
            }
            if (deep(lists[0], 'dd').length !== summary.length) summary = null;
          }
          const push = deep(document.documentElement, 'ing-push-means');
          return JSON.stringify({
            origin: location.origin, path: location.pathname,
            push: push.length, pushVisible: main.length === 1 && deep(main[0], 'ing-push-means').some(visible),
            complete: complete.length === 1 && visible(complete[0]), completeAny: deep(document.documentElement, 'ing-approval-complete').length,
            image: complete.length === 1 && deep(complete[0], 'ing-approval-success-img').length === 1,
            heading: headings.length === 1 ? norm(text(headings[0])) : null,
            rows: summary,
            notes: preview.flatMap(p => deep(p, 'ing-notification-inline')).map(n => ({ type: n.getAttribute('type'), text: visible(n) ? norm(text(n)) : '' })),
          });
        }
        """;

    /// <summary>
    /// ING's choice of the recipient's name (see <see cref="TransferPage.NameChoice"/>), on either site and through open
    /// shadow roots, by its structure only: no text field or text area, and exactly two visible radio controls
    /// (<c>input[type=radio]</c> or <c>role="radio"</c>, a native one counted once with its custom element). Each option's
    /// text is that of its largest container that holds no other radio. The argument isn't used.
    /// </summary>
    internal const string NameChoiceScript = """
        () => {
          const kids = n => [...(n.shadowRoot ? n.shadowRoot.children : []), ...(n.children || [])];
          const deep = (root, sel, out = []) => { for (const e of kids(root)) { if (e.matches(sel)) out.push(e); deep(e, sel, out); } return out; };
          const up = e => e.parentElement || (e.getRootNode && e.getRootNode().host) || null;
          const shown = e => e.getClientRects().length > 0 && e.checkVisibility({ opacityProperty: true, visibilityProperty: true });
          const text = n => n.nodeType === 3 ? n.data
            : n.nodeType !== 1 || /^(STYLE|SCRIPT|TEMPLATE|NOSCRIPT|INPUT|TEXTAREA|SELECT|BUTTON)$/.test(n.tagName) ? ''
            : ' ' + (n.shadowRoot ? Array.from(n.shadowRoot.childNodes).map(text).join('') : '') + Array.from(n.childNodes).map(text).join('') + ' ';
          const top = document.documentElement;
          const found = deep(top, 'input[type="radio"], [role="radio"]');
          const holds = (e, r) => { for (let x = r; x; x = up(x)) if (x === e) return true; return false; };
          // a custom radio that wraps a native one is one option; a native one may be hidden behind its shown label
          const radios = found.filter(r => !(r.matches('input') && found.some(o => o !== r && o.matches('[role="radio"]') && holds(o, r))))
            .filter(r => shown(r) || (up(r) && shown(up(r))));
          const option = r => {
            let best = r;
            for (let e = up(r); e && e !== top && e !== document.body; e = up(e)) {
              if (radios.some(o => o !== r && holds(e, o))) break;
              best = e;
            }
            return text(best).replace(/\s+/g, ' ').trim();
          };
          return JSON.stringify({
            origin: location.origin,
            textFields: deep(top, 'input[type="text"], input:not([type]), textarea').filter(shown).length,
            choices: radios.length === 2 ? radios.map(option) : [],
            radios: radios.length,
          });
        }
        """;

    /// <summary>
    /// Chooses an option on ING's choice of the name, for its owner: ticks the radio with the index in the argument (found
    /// like <see cref="NameChoiceScript"/>), reads it back and clicks the form's one <c>buttons:next</c> ("Auswahl
    /// übernehmen"). Returns "ok", or what stopped it (it clicks nothing then).
    /// </summary>
    internal const string ChooseNameScript = """
        (index) => {
          const kids = n => [...(n.shadowRoot ? n.shadowRoot.children : []), ...(n.children || [])];
          const deep = (root, sel, out = []) => { for (const e of kids(root)) { if (e.matches(sel)) out.push(e); deep(e, sel, out); } return out; };
          const up = e => e.parentElement || (e.getRootNode && e.getRootNode().host) || null;
          const shown = e => e.getClientRects().length > 0 && e.checkVisibility({ opacityProperty: true, visibilityProperty: true });
          const text = n => n.nodeType === 3 ? n.data
            : n.nodeType !== 1 || /^(STYLE|SCRIPT|TEMPLATE|NOSCRIPT|INPUT|TEXTAREA|SELECT|BUTTON)$/.test(n.tagName) ? ''
            : ' ' + (n.shadowRoot ? Array.from(n.shadowRoot.childNodes).map(text).join('') : '') + Array.from(n.childNodes).map(text).join('') + ' ';
          const top = document.documentElement;
          const found = deep(top, 'input[type="radio"], [role="radio"]');
          const holds = (e, r) => { for (let x = r; x; x = up(x)) if (x === e) return true; return false; };
          // a custom radio that wraps a native one is one option; a native one may be hidden behind its shown label
          const radios = found.filter(r => !(r.matches('input') && found.some(o => o !== r && o.matches('[role="radio"]') && holds(o, r))))
            .filter(r => shown(r) || (up(r) && shown(up(r))));
          if (radios.length !== 2) return 'radios';
          const r = radios[Number(index)];
          if (!r) return 'index';
          const form = r.form || r.closest('form');
          const next = form ? Array.from(form.querySelectorAll('button[name="buttons:next"][type="submit"]')) : [];
          if (next.length !== 1) return 'button';
          r.click();
          const checked = r.matches('input') ? r.checked : r.getAttribute('aria-checked') === 'true';
          if (!checked) return 'unchecked';
          next[0].click();
          return 'ok';
        }
        """;

    private sealed record ChoiceState(string Origin, int TextFields, string[] Choices, int Radios)
    {
        public override string ToString() => nameof(ChoiceState);
    }

    /// <summary>The two options' texts, if the page is ING's choice of the name; spaces made single, IBANs left out, cut short.</summary>
    private async Task<string[]?> NameChoiceAsync(CancellationToken ct)
    {
        var site = IngSites.Origin(_browser.Url) == IngSites.Origin(_sites.Apps) ? _sites.Apps : _sites.Banking;
        if (await ReadAsync<ChoiceState>(NameChoiceScript, site, ct) is not { TextFields: 0, Radios: 2, Choices: [{ Length: > 0 } a, { Length: > 0 } b] } r
            || r.Origin != IngSites.Origin(site)) return null;
        return [Option(a), Option(b)];

        static string Option(string text)
        {
            var s = Regex.Replace(text, @"\b[A-Z]{2}[0-9]{2}(?: ?[A-Z0-9]){11,30}\b", "…", RegexOptions.None, TimeSpan.FromSeconds(1));
            return s.Length <= MessageLength / 2 ? s : string.Concat(s.AsSpan(0, (MessageLength / 2) - 1).TrimEnd(), "…");
        }
    }

    /// <summary>
    /// The name in an option of ING's choice of the name: its text before the last " - " (ING adds what it is after it,
    /// "Hinterlegter Empfängername" or "Ihre Eingabe"). Null when there's no such part, or a shortened text.
    /// </summary>
    internal static string? OptionName(string option)
    {
        var at = option.LastIndexOf(" - ", StringComparison.Ordinal);
        var name = at > 0 ? option[..at].Trim() : "";
        return name.Length == 0 || name.Contains('…', StringComparison.Ordinal) || option[^1] == '…' ? null : name;
    }

    /// <summary>
    /// Chooses option <paramref name="index"/> on ING's choice of the name, if the page still shows exactly
    /// <paramref name="options"/>. False when it doesn't, or the page couldn't be used.
    /// </summary>
    public async Task<bool> ChooseNameAsync(int index, IReadOnlyList<string> options, CancellationToken ct)
    {
        if (index is < 0 or > 1 || await NameChoiceAsync(ct) is not { } shown || !shown.SequenceEqual(options, StringComparer.Ordinal)) return false;
        var result = await StepAsync(_browser.ReadAsync(ChooseNameScript, index.ToString(CultureInfo.InvariantCulture)), ct);
        if (result != "ok") _log.LogWarning("Payment: the name could not be chosen ({Result}).", result is { Length: <= 10 } r ? r : "unreadable");
        return result == "ok";
    }

    /// <summary>
    /// Goes on past ING's name warning, for its owner: clicks its one visible <c>buttons:next</c> ("Trotzdem weiter"), only
    /// while the page is that warning. False when it isn't, or the click didn't happen.
    /// </summary>
    public async Task<bool> ContinueAnywayAsync(PaymentDetails d, DateOnly date, string reference, CancellationToken ct)
    {
        if (await BankingResultAsync(d, date, reference, ct) is not { Page: TransferPage.NameWarning }) return false;
        var clicked = await StepAsync(_browser.ClickOnlyAsync(NextSelector), ct);
        if (!clicked) _log.LogWarning("Payment: the button on the name warning could not be clicked.");
        return clicked;
    }

    private readonly IBrowserSession _browser;
    private readonly IngSites _sites;
    private readonly PaymentOptions _options;
    private readonly ILogger _log;
    private string? _lastProblems;

    public IngTransferPage(IBrowserSession browser, IngSites sites, PaymentOptions options, ILogger log)
    {
        _browser = browser;
        _sites = sites;
        _options = options;
        _log = log;
    }

    /// <summary>A banking page as <see cref="PageScript"/> describes it.</summary>
    private sealed record PageState(
        string Origin, string Path, string Title, bool Ready, int Overview, int Container, string?[] Values, bool Next, int Headers, string? PayingAccount,
        string?[]? Invalid = null, int Checkboxes = 0, int Ticked = 0, bool InstantBox = false)
    {
        /// <summary>What ING said next to each field it marked invalid ("" when it said nothing readable).</summary>
        public string[] Errors() => Invalid?.OfType<string>().ToArray() ?? [];

        public override string ToString() => nameof(PageState);
    }

    private sealed record Note(string? Type, string Text)
    {
        public override string ToString() => nameof(Note);
    }

    private sealed record ResultState(
        string Origin, string Path, int Push, bool PushVisible, bool Complete, int CompleteAny, bool Image, string? Heading, string?[][]? Rows, Note[] Notes)
    {
        public override string ToString() => nameof(ResultState);
    }

    private async Task<T?> ReadAsync<T>(string script, Uri site, CancellationToken ct) where T : class
    {
        string? json;
        try { json = await _browser.ReadAsync(script, "").WaitAsync(_options.StepTimeout, ct); }
        catch (TimeoutException) { return null; }
        if (json == null || IngSites.Origin(_browser.Url) != IngSites.Origin(site)) return null;
        try { return JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
    }

    private async Task<PageState?> PageAsync(CancellationToken ct) =>
        await ReadAsync<PageState>(PageScript, _sites.Banking, ct) is { } p && p.Origin == IngSites.Origin(_sites.Banking) ? p : null;

    /// <summary>Waits for a page. If another one stays, its structure (only numbers) is logged and the app stops.</summary>
    private async Task WaitForAsync(string name, Func<PageState, bool> expected, CancellationToken ct)
    {
        var until = DateTime.UtcNow + _options.PageTimeout;
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var page = await PageAsync(ct);
            if (page is { Ready: true } && expected(page))
            {
                _log.LogInformation("Payment: the page '{Page}' opened after {Ms} ms.", name, waited.ElapsedMilliseconds);
                return;
            }
            if (!_browser.IsConnected) throw new BrowserActionException("The browser is gone.");
            if (DateTime.UtcNow >= until)
            {
                _log.LogWarning("Payment: the page '{Page}' did not open on {Host}; {Structure}", name, _sites.Banking.Host, Structure(page));
                throw new TransferStoppedException(PaymentReason.PageChanged);
            }
            // a page usually opens within a second: look often
            await Task.Delay(_options.PagePollInterval, ct);
        }
    }

    private static string Structure(PageState? p) => p == null
        ? "another site, or not readable"
        : string.Create(CultureInfo.InvariantCulture, $"overview={p.Overview} container={p.Container} fields={p.Values.Count(f => f != null)} next={(p.Next ? 1 : 0)} headers={p.Headers}");

    private static bool IsForm(PageState p) =>
        p.Path == "/app/zahlungsverkehr/ueberweisung_giro" && p.Container > 0 && p.Next && p.Values.Length == Fields.Length && !p.Values.Contains(null);

    /// <summary>Opens the form for a new scheduled transfer from the account with <paramref name="iban"/>, starting at the overview.</summary>
    public async Task OpenFormAsync(string iban, CancellationToken ct)
    {
        await WaitForAsync("overview", p => p.Path is "/app/obligo" or "/app/obligo/obligo" && p.Overview > 0
            && p.Title == "Meine Konten - ING Internetbanking", ct);
        var rows = IngHtml.OverviewAccounts(await StepAsync(_browser.GetHtmlAsync(), ct)).Where(a => a.Iban == iban && a.Href.Length > 0).ToList();
        if (rows.Count != 1) throw new TransferStoppedException(PaymentReason.AccountMismatch, final: true);
        var href = rows[0].Href.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        if (!await StepAsync(_browser.ClickOnlyAsync($"a.g2p-account__row[href=\"{href}\"]"), ct)) throw new TransferStoppedException(PaymentReason.PageChanged);
        await WaitForAsync("account", p => p.Path == "/app/obligo/umsatzanzeige" && p.Title == "Umsatzanzeige - ING Internetbanking", ct);
        await LinkAsync("Terminüberweisungen", ct);
        await WaitForAsync("scheduled transfers", p => p.Path == "/app/zahlungsverkehr/terminueberweisungen"
            && p.Title == "Übersicht Terminüberweisung - ING Internetbanking", ct);
        await LinkAsync("Neue Terminüberweisung", ct);
        await WaitForAsync("form", IsForm, ct);
        // Certainly another account: stop before typing anything. A missing header is only accepted until CheckAsync.
        if (await PageAsync(ct) is { } page && Account(page, iban) == TransferMatch.Different)
            throw new TransferStoppedException(PaymentReason.AccountMismatch, final: true);
    }

    private async Task LinkAsync(string text, CancellationToken ct)
    {
        // null: the page was already leaving. The wait for the next page decides; a link is never clicked twice.
        if (await StepAsync(_browser.ReadAsync(LinkScript, text), ct) is { } count && count != "1")
            throw new TransferStoppedException(PaymentReason.PageChanged);
    }

    /// <summary>A step on the page. One that takes too long may still happen, so the browser can't be used any more.</summary>
    private async Task<T> StepAsync<T>(Task<T> step, CancellationToken ct)
    {
        try { return await step.WaitAsync(_options.StepTimeout, ct); }
        catch (TimeoutException ex) { throw new BrowserActionException("The browser does not answer.", ex); }
    }

    /// <summary>Types the values into the form.</summary>
    public async Task FillAsync(PaymentDetails d, DateOnly date, string reference, CancellationToken ct, bool instant = false)
    {
        (string Field, string Value)[] values =
        [
            (RecipientField, d.Recipient),
            (IbanField, d.Iban),
            (AmountField, d.Amount.Replace('.', ',')),
            (PurposeField, d.Purpose),
            (DateField, date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)),
            (ReferenceField, reference),
        ];
        foreach (var (field, value) in values)
        {
            if (!await StepAsync(_browser.TypeOnlyAsync($"[name=\"{field}\"]", value, whole: true), ct)) throw new TransferStoppedException(PaymentReason.PageChanged);
            ct.ThrowIfCancellationRequested();
        }
        // The page may still react to the last value (with its own requests).
        await Task.Delay(_options.StableFor, ct);
        await InstantAsync(instant, ct);
    }

    /// <summary>
    /// ING shows a ticked checkbox for an instant transfer once the date is filled in. Instant transfers often failed at
    /// ING, so it's unticked unless the payment asks for one, and read back. Without one asked for, it may never appear.
    /// Several checkboxes, another one, or one that can't be set stop the app.
    /// </summary>
    private async Task InstantAsync(bool instant, CancellationToken ct)
    {
        var until = DateTime.UtcNow + _options.CheckboxWait;
        while (true)
        {
            var count = await StepAsync(_browser.ReadAsync(InstantScript, instant ? "true" : "false"), ct);
            if (count is not ("0" or "1"))
            {
                _log.LogWarning("Payment: the form has {Count} checkboxes.", count switch { null => "unreadable", "x" => "another", { Length: > 3 } => "many", _ => count });
                throw new TransferStoppedException(PaymentReason.PageChanged);
            }
            if (count == "1")
            {
                await Task.Delay(_options.StableFor, ct);
                if (await PageAsync(ct) is not { Checkboxes: 1, InstantBox: true } page || page.Ticked != (instant ? 1 : 0))
                {
                    _log.LogWarning("Payment: the instant transfer could not be set.");
                    throw new TransferStoppedException(PaymentReason.PageChanged);
                }
                return;
            }
            if (DateTime.UtcNow >= until)
            {
                if (!instant) return;
                _log.LogWarning("Payment: no checkbox for an instant transfer.");
                throw new TransferStoppedException(PaymentReason.PageChanged);
            }
            await Task.Delay(_options.PollInterval, ct);
        }
    }

    /// <summary>Reads the form back: every value and the paying account must be right, or the app stops.</summary>
    public async Task CheckAsync(PaymentDetails d, DateOnly date, string reference, string payingIban, CancellationToken ct, bool instant = false)
    {
        var page = await PageAsync(ct);
        if (page == null || !IsForm(page)) throw new TransferStoppedException(PaymentReason.PageChanged);
        // ING already refused something (before anything was submitted): the payment fails with its message.
        if (page.Errors() is { Length: > 0 } refused) throw new TransferStoppedException(Refusal(refused, d, date, reference));
        // An instant transfer, or a checkbox nobody knows: never submitted.
        if (instant ? page is not { Checkboxes: 1, InstantBox: true, Ticked: 1 }
                : page.Checkboxes > 1 || page.Ticked > 0 || (page.Checkboxes == 1 && !page.InstantBox))
            throw new TransferStoppedException(PaymentReason.PageChanged);
        switch (Account(page, payingIban))
        {
            case TransferMatch.Different: throw new TransferStoppedException(PaymentReason.AccountMismatch, final: true);
            case TransferMatch.Unclear: throw new TransferStoppedException(PaymentReason.AccountMismatch);
        }
        string V(string field) => page.Values[Array.IndexOf(Fields, field)]!;
        if (V(RecipientField) != d.Recipient || IngHtml.NormalizeIban(V(IbanField)) != d.Iban || Amount(V(AmountField), currency: false) != d.Value
            || V(PurposeField) != d.Purpose || Date(V(DateField)) != date || V(ReferenceField) != reference)
            throw new TransferStoppedException(PaymentReason.ValueMismatch);
    }

    /// <summary>The paying account in the page's header. It is missing on pages that don't show exactly one.</summary>
    private static TransferMatch Account(PageState page, string iban)
    {
        if (IngHtml.NormalizeIban(page.PayingAccount) is not { } shown) return TransferMatch.Unclear;
        return shown == iban ? TransferMatch.Same : TransferMatch.Different;
    }

    /// <summary>
    /// Clicks Next, which asks for the approval in ING's app: that is the submission. The caller has already recorded
    /// that it may have been clicked, and calls this once per payment.
    /// </summary>
    public async Task ClickNextAsync(CancellationToken ct)
    {
        if (!await StepAsync(_browser.ClickOnlyAsync(NextSelector), ct))
            _log.LogWarning("Payment: the button on the form could not be clicked.");
    }

    /// <summary>
    /// Right after the click on Next: whether ING showed the form again with fields marked invalid, which means it refused
    /// it and nothing was submitted. That's certain only because <see cref="CheckAsync"/> found no marked field just
    /// before the click, nobody else had the page, and the same marks are read twice on the loaded form, with the fields
    /// still there. Null as soon as the page is another one, or when the form stays without marks until
    /// <see cref="PaymentOptions.PageTimeout"/>: then the usual reading of the result decides. Never clicks or types.
    /// </summary>
    public async Task<TransferRefusal?> RefusalAsync(PaymentDetails d, DateOnly date, string reference, CancellationToken ct)
    {
        var until = DateTime.UtcNow + _options.PageTimeout;
        var seen = ""; // the marks read before, or none
        while (DateTime.UtcNow < until && _browser.IsConnected)
        {
            var page = await PageAsync(ct);
            if (page == null && IngSites.Origin(_browser.Url) != IngSites.Origin(_sites.Banking)) return null;
            if (page is { Ready: true } && !IsForm(page))
            {
                // another page, such as ING's name warning: the usual reading of the result decides
                return null;
            }
            if (page is { Ready: true } && page.Errors() is { Length: > 0 } errors)
            {
                var key = "\u0001" + string.Join('\u0001', errors);
                if (seen == key)
                {
                    _log.LogInformation("Payment: ING refused {Count} fields of the form.", errors.Length);
                    return Refusal(errors, d, date, reference);
                }
                seen = key;
                await Task.Delay(_options.StableFor, ct);
                continue;
            }
            seen = "";
            await Task.Delay(_options.PollInterval, ct);
        }
        return null;
    }

    /// <summary>The refusal from what ING said next to the fields.</summary>
    private static TransferRefusal Refusal(string[] errors, PaymentDetails d, DateOnly date, string reference)
    {
        var message = Clean(string.Join(" ", errors.Where(e => e.Length > 0).Distinct(StringComparer.Ordinal)), d, reference);
        return new TransferRefusal(message, SuggestedDate(message, date));
    }

    /// <summary>The last date (dd.MM.yyyy) in the text after <paramref name="requested"/>, or null.</summary>
    internal static DateOnly? SuggestedDate(string text, DateOnly requested) =>
        Regex.Matches(text, @"(?<![0-9])[0-9]{2}\.[0-9]{2}\.[0-9]{4}(?![0-9])", RegexOptions.None, TimeSpan.FromSeconds(1))
            .Select(m => Date(m.Value)).OfType<DateOnly>().LastOrDefault(x => x > requested) is var found && found != default ? found : null;

    /// <summary>
    /// Text from a page for the payment's owner: spaces made single, without IBANs or any of the payment's details, cut
    /// to <see cref="MessageLength"/> characters.
    /// </summary>
    internal static string Clean(string text, PaymentDetails d, string reference)
    {
        var s = Regex.Replace(text, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim();
        s = Regex.Replace(s, @"\b[A-Z]{2}[0-9]{2}(?: ?[A-Z0-9]){11,30}\b", "…", RegexOptions.None, TimeSpan.FromSeconds(1));
        foreach (var value in new[] { d.Recipient, d.Purpose, reference, d.Amount, d.Amount.Replace('.', ','), Amount(d.Value) })
            if (value.Trim().Length >= 3) s = s.Replace(value.Trim(), "…", StringComparison.OrdinalIgnoreCase);
        return s.Length <= MessageLength ? s : string.Concat(s.AsSpan(0, MessageLength - 1).TrimEnd(), "…");

        static string Amount(decimal v) => v.ToString("#,##0.00", CultureInfo.GetCultureInfo("de-DE"));
    }

    /// <summary>The main visible text of the page, whichever site it's on, made safe with <see cref="Clean"/>; null if there's none.</summary>
    public async Task<string?> MessageAsync(PaymentDetails d, string reference, CancellationToken ct)
    {
        string? json;
        try { json = await _browser.ReadAsync(MainTextScript, "").WaitAsync(_options.StepTimeout, ct); }
        catch (TimeoutException) { return null; }
        if (json == null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var origin = doc.RootElement.GetProperty("origin").GetString();
            if (origin != IngSites.Origin(_sites.Banking) && origin != IngSites.Origin(_sites.Apps)) return null;
            return Clean(doc.RootElement.GetProperty("text").GetString() ?? "", d, reference) is { Length: > 0 } text ? text : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    /// <summary>Reads the page after the form was submitted, without touching it.</summary>
    public async Task<TransferResult> ResultAsync(PaymentDetails d, DateOnly date, string reference, CancellationToken ct)
    {
        if (await NameChoiceAsync(ct) is { } options) return TransferResult.None with { Page = TransferPage.NameChoice, Options = options };
        if (IngSites.Origin(_browser.Url) == IngSites.Origin(_sites.Banking)) return await BankingResultAsync(d, date, reference, ct);
        var r = await ReadAsync<ResultState>(ResultScript, _sites.Apps, ct);
        if (r == null || r.Origin != IngSites.Origin(_sites.Apps) || r.Path.TrimEnd('/') != "/zahlungsverkehr") return TransferResult.None;
        // ing-payment-approval stays on the confirmation page, so it says nothing.
        var page = r is { PushVisible: true, CompleteAny: 0 } ? TransferPage.Approval
            : r is { Push: 0, Complete: true, Image: true } && r.Heading?.Contains("Vielen Dank", StringComparison.Ordinal) == true ? TransferPage.Confirmation
            : TransferPage.Other;
        if (page == TransferPage.Other) return TransferResult.None;
        var (summary, purpose) = Summary(r.Rows, d, date, reference);
        if (summary != TransferMatch.Same && Problems(r.Rows, d, date, reference) is var problems && problems != _lastProblems)
        {
            _lastProblems = problems;
            _log.LogWarning("Payment: the summary on the {Page} page doesn't match: {Problems}", page, problems);
        }
        var name = r.Notes is [{ Type: "success" } note] && note.Text.Contains("stimmt mit dem", StringComparison.Ordinal)
            && !note.Text.Contains("nicht", StringComparison.OrdinalIgnoreCase) && !note.Text.Contains("nahezu", StringComparison.OrdinalIgnoreCase);
        return new TransferResult(page, summary, purpose, name);
    }

    /// <summary>
    /// Reads ING's banking pages after an ordinary (not instant) transfer was submitted, all on the form's address, by
    /// their structure (never ING's words):
    /// <list type="bullet">
    /// <item>the summary, while ING waits for the approval in its app: no form fields, exactly one Next button, which is
    /// visually hidden (<c>u-visuallyhidden</c>, "Ausführen") and never clicked, no warning and no success. After the
    /// approval, the page submits itself. The name check is the one <c>ing-notification-inline</c> in the recipient's
    /// row: only <c>type="success"</c> confirms it.</item>
    /// <item>its approval prompt, <c>section.notification--smartsecure</c>: its text is returned, because it changes (and
    /// nothing else does) when the approval is declined in the app.</item>
    /// <item>the name warning: no form fields, a visible Next button ("Trotzdem weiter", never clicked) and a
    /// <c>section.notification--warning</c>.</item>
    /// <item>the confirmation: exactly one visible <c>section.notification--success</c> inside <c>.feedbackPanelSUCCESS</c>.</item>
    /// </list>
    /// <c>notification--info</c> (a note about funds) means nothing. The summary's values are compared by its text: it
    /// must contain the recipient, IBAN, amount and date; the confirmation the amount and date. A missing value is
    /// unclear, never different. The argument isn't used.
    /// </summary>
    internal const string BankingResultScript = """
        () => {
          const shown = e => e.getClientRects().length > 0 && e.checkVisibility({ opacityProperty: true, visibilityProperty: true });
          const text = n => n.nodeType === 3 ? n.data
            : n.nodeType !== 1 || /^(STYLE|SCRIPT|TEMPLATE|NOSCRIPT|INPUT|TEXTAREA|SELECT|BUTTON|ING-COLLAPSIBLE-INVOKER)$/.test(n.tagName)
              || n.getAttribute('slot') === 'invoker' || !shown(n) ? ''
            : ' ' + Array.from(n.childNodes).map(text).join('') + ' ';
          const all = s => Array.from(document.querySelectorAll(s));
          const success = all('.feedbackPanelSUCCESS section.notification--success');
          const next = all('[name="buttons:next"]');
          const warning = all('section.notification--warning').filter(shown);
          const prompt = all('section.notification--smartsecure').filter(shown);
          const main = all('main');
          return JSON.stringify({
            origin: location.origin, path: location.pathname, ready: document.readyState === 'complete',
            inputs: all('input:not([type="hidden"]), textarea, select').length,
            next: next.length, nextButton: all('button[name="buttons:next"][type="submit"]').length,
            nextHidden: next.length === 1 && next[0].classList.contains('u-visuallyhidden'),
            nextVisible: next.some(b => !b.classList.contains('u-visuallyhidden') && shown(b)),
            success: success.length, successShown: success.length === 1 && shown(success[0]),
            successAny: all('[class*="SUCCESS"], [class*="--success"]').length,
            names: all('ing-notification-inline').map(n => n.getAttribute('type') || ''),
            warnings: warning.length, warning: warning.map(text).join(' '),
            prompts: prompt.length, prompt: prompt.map(text).join(' '),
            text: text(main.length === 1 ? main[0] : document.body),
          });
        }
        """;

    private sealed record BankingState(
        string Origin, string Path, bool Ready, int Inputs, int Next, int NextButton, bool NextHidden, bool NextVisible, int Success, bool SuccessShown,
        int SuccessAny, string[] Names, int Warnings, string Warning, int Prompts, string Prompt, string Text)
    {
        public override string ToString() => nameof(BankingState);
    }

    private async Task<TransferResult> BankingResultAsync(PaymentDetails d, DateOnly date, string reference, CancellationToken ct)
    {
        var r = await ReadAsync<BankingState>(BankingResultScript, _sites.Banking, ct);
        if (r is not { Ready: true, Path: "/app/zahlungsverkehr/ueberweisung_giro" }) return TransferResult.None;
        string? Cleaned(string text) => Clean(text, d, reference) is { Length: > 0 } c ? c : null;
        if (r is { Inputs: 0, NextVisible: true, Warnings: 1, Success: 0 })
            return TransferResult.None with { Page = TransferPage.NameWarning, Text = Cleaned(r.Warning) ?? Cleaned(r.Text) ?? "" };
        var summaryLike = r is { Inputs: 0, Next: 1, NextButton: 1, NextHidden: true, NextVisible: false, SuccessAny: 0, Warnings: 0 };
        var page = summaryLike ? TransferPage.Approval
            : r is { Success: 1, SuccessShown: true, Next: 0, Warnings: 0 } ? TransferPage.Confirmation
            : TransferPage.Other;
        if (page == TransferPage.Other) return TransferResult.None;
        static string Compact(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));
        var shown = Compact(r.Text);
        bool Has(string value) => value.Length > 0 && shown.Contains(Compact(value), StringComparison.Ordinal);
        var amount = d.Value.ToString("#,##0.00", CultureInfo.GetCultureInfo("de-DE"));
        var needed = page == TransferPage.Approval
            ? new[] { d.Recipient, d.Iban, amount, date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) }
            : [amount, date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)];
        var missing = needed.Count(v => !Has(v));
        if (missing > 0 && $"{page} {missing}" is var problems && problems != _lastProblems)
        {
            _lastProblems = problems;
            _log.LogWarning("Payment: the {Page} page doesn't show {Missing} of its values.", page, missing);
        }
        // the name check, by its type only: exactly one, and a success
        return new TransferResult(page, missing == 0 ? TransferMatch.Same : TransferMatch.Unclear, Has(d.Purpose), r.Names is ["success"],
            page == TransferPage.Approval && r.Prompts == 1 ? Clean(r.Prompt, d, reference) : null);
    }

    /// <summary>
    /// Compares the summary. Every label seen at ING must be there once. "Verwendungszweck" wasn't there in the one
    /// transfer seen (it had none), so it may be missing, but must be right when it's there. Other labels are ignored.
    /// </summary>
    private static (TransferMatch Match, bool PurposeShown) Summary(string?[][]? rows, PaymentDetails d, DateOnly date, string reference)
    {
        if (rows == null || rows.Any(r => r is not [not null, _])) return (TransferMatch.Unclear, false);
        var byLabel = rows.ToLookup(r => r[0]!.TrimEnd(':'), r => r[1], StringComparer.Ordinal);
        TransferMatch Check(string label, Func<string, TransferMatch> compare) =>
            byLabel[label].ToList() is [{ Length: > 0 } value] ? compare(value) : TransferMatch.Unclear;
        static TransferMatch Text(string shown, string wanted) => shown == wanted ? TransferMatch.Same : TransferMatch.Different;
        static TransferMatch Parsed<T>(T? shown, T wanted) where T : struct =>
            shown is not { } s ? TransferMatch.Unclear : s.Equals(wanted) ? TransferMatch.Same : TransferMatch.Different;

        var purposeShown = byLabel.Contains("Verwendungszweck");
        var purpose = !purposeShown ? TransferMatch.Same
            : byLabel["Verwendungszweck"].ToList() is [{ } shownPurpose] ? Text(shownPurpose, d.Purpose)
            : TransferMatch.Unclear;
        return (new[]
        {
            Check("Auftraggeber", _ => TransferMatch.Same),
            Check("Zahlungsempfänger", v => Text(v, d.Recipient)),
            Check("IBAN", v => IngHtml.NormalizeIban(v) is { } iban ? Text(iban, d.Iban) : TransferMatch.Unclear),
            Check("Bank", _ => TransferMatch.Same),
            Check("Betrag", v => Parsed(Amount(v, currency: true), d.Value)),
            Check("Ausführung am", v => Parsed(Date(v), date)),
            Check("Referenz", v => Text(v, reference)),
            purpose,
        }.Max(), purposeShown);
    }

    /// <summary>How the summary's known lines differ, for the log: only lengths and yes or no, never any text from the page.</summary>
    internal static string Problems(string?[][]? rows, PaymentDetails d, DateOnly date, string reference)
    {
        if (rows == null) return "no readable list";
        static string Compact(string s) => string.Concat(s.Where(char.IsLetterOrDigit)).ToUpperInvariant();
        static string YesNo(bool b) => b ? "yes" : "no";
        var known = new (string Name, string Label, string? Wanted, Func<string, bool> Same)[]
        {
            ("payer", "Auftraggeber", null, _ => true),
            ("recipient", "Zahlungsempfänger", d.Recipient, v => v == d.Recipient),
            ("IBAN", "IBAN", d.Iban, v => IngHtml.NormalizeIban(v) == d.Iban),
            ("bank", "Bank", null, _ => true),
            ("amount", "Betrag", d.Amount.Replace('.', ','), v => Amount(v, currency: true) == d.Value),
            ("date", "Ausführung am", date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture), v => Date(v) == date),
            ("reference", "Referenz", reference, v => v == reference),
            ("purpose", "Verwendungszweck", d.Purpose, v => v == d.Purpose),
        };
        var result = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"lines={rows.Length} other={rows.Count(r => !known.Any(k => k.Label == r[0]?.TrimEnd(':')))}"),
        };
        foreach (var (name, label, wanted, same) in known)
        {
            var shown = rows.Where(r => r[0]?.TrimEnd(':') == label).Select(r => r[1]).ToList();
            if (shown is not [{ Length: > 0 } value]) result.Add(string.Create(CultureInfo.InvariantCulture, $"{name}: found={shown.Count} empty={YesNo(shown.Any(string.IsNullOrEmpty))}"));
            else if (!same(value) && wanted != null)
            {
                var (a, b) = (Compact(value), Compact(wanted));
                result.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{name}: length={value.Length} wanted={wanted.Length} sameCompact={YesNo(a == b)} contains={YesNo(b.Length > 0 && a.Contains(b, StringComparison.Ordinal))} twice={YesNo(b.Length > 0 && a == b + b)} starts={YesNo(b.Length > 0 && a.StartsWith(b, StringComparison.Ordinal))}"));
            }
        }
        return string.Join("; ", result);
    }

    /// <summary>A German amount ("1.234,56"), where <paramref name="currency"/> allows euros after it; otherwise null.</summary>
    internal static decimal? Amount(string text, bool currency)
    {
        var m = Regex.Match(text, @"\A(?<n>([0-9]{1,3}(\.[0-9]{3})+|[0-9]+),[0-9]{2})(?<c>\s?(EUR|€))?\z", RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(1));
        return m.Success && (currency || !m.Groups["c"].Success)
            && decimal.TryParse(m.Groups["n"].Value.Replace(".", "", StringComparison.Ordinal).Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v)
                ? v : null;
    }

    private static DateOnly? Date(string text) =>
        DateOnly.TryParseExact(text, "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
}
