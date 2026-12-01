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

    public PaymentReason Reason { get; }

    /// <summary>Something is certainly wrong (another account pays), so the owner isn't asked to go on with this page.</summary>
    public bool Final { get; }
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
}

/// <summary>A reading of the page after the form was submitted. Holds no text from it.</summary>
public sealed record TransferResult(TransferPage Page, TransferMatch Summary, bool PurposeShown, bool NameMatches)
{
    public static readonly TransferResult None = new(TransferPage.Other, TransferMatch.Unclear, false, false);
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
    internal const string ReferenceField = FieldPrefix + "e2eReferenz:e2eReferenz";
    internal const string NextSelector = "button[name=\"buttons:next\"][type=\"submit\"]";

    internal static readonly string[] Fields = [RecipientField, IbanField, AmountField, PurposeField, DateField, ReferenceField];

    /// <summary>
    /// Describes a banking page: its address without the query, the title, and how often the elements the app uses
    /// occur. The argument isn't used.
    /// </summary>
    internal const string PageScript = "() => { const usable = " + PuppeteerBrowserSession.UsableJs + """
          ;
          const all = s => Array.from(document.querySelectorAll(s));
          const names = ['zahlungsempfaenger:zahlungsempfaenger', 'ibanBic:container:ibanBic:ibanBic', 'betrag:betrag',
            'verwendungszweck:verwendungszweck', 'ausfuehrungsdatum:ausfuehrungsdatum', 'e2eReferenz:e2eReferenz'];
          const fields = names.map(n => {
            const found = all('[name="view:panel:form:' + n + '"]');
            return found.length === 1 && usable(found[0], false) ? found[0].value : null;
          });
          const next = all('button[name="buttons:next"][type="submit"]');
          const nextAll = all('[name="buttons:next"]');
          const header = all('.g2p-banking-header__account__iban');
          return JSON.stringify({
            origin: location.origin, path: location.pathname, title: document.title, ready: document.readyState !== 'loading',
            overview: all('.g2p-account__row, .quicklinks__postbox').length, container: all('.content-container').length,
            values: fields, next: next.length === 1 && nextAll.length === 1 && usable(next[0], false),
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
        string Origin, string Path, string Title, bool Ready, int Overview, int Container, string?[] Values, bool Next, int Headers, string? PayingAccount)
    {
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
        while (true)
        {
            var page = await PageAsync(ct);
            if (page is { Ready: true } && expected(page)) return;
            if (!_browser.IsConnected) throw new BrowserActionException("The browser is gone.");
            if (DateTime.UtcNow >= until)
            {
                _log.LogWarning("Payment: the page '{Page}' did not open on {Host}; {Structure}", name, _sites.Banking.Host, Structure(page));
                throw new TransferStoppedException(PaymentReason.PageChanged);
            }
            await Task.Delay(_options.PollInterval, ct);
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
    public async Task FillAsync(PaymentDetails d, DateOnly date, string reference, CancellationToken ct)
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
            if (!await StepAsync(_browser.TypeOnlyAsync($"[name=\"{field}\"]", value), ct)) throw new TransferStoppedException(PaymentReason.PageChanged);
            ct.ThrowIfCancellationRequested();
        }
        // The page may still react to the last value (with its own requests).
        await Task.Delay(_options.StableFor, ct);
    }

    /// <summary>Reads the form back: every value and the paying account must be right, or the app stops.</summary>
    public async Task CheckAsync(PaymentDetails d, DateOnly date, string reference, string payingIban, CancellationToken ct)
    {
        var page = await PageAsync(ct);
        if (page == null || !IsForm(page)) throw new TransferStoppedException(PaymentReason.PageChanged);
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

    /// <summary>Reads the page after the form was submitted, without touching it.</summary>
    public async Task<TransferResult> ResultAsync(PaymentDetails d, DateOnly date, string reference, CancellationToken ct)
    {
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
