using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenBudget.Connectors.Scalable;

namespace OpenBudget.Connectors.PayPal;

/// <summary>Where the PayPal web site and its activity download live; tests point these at a local fake.</summary>
public sealed class PayPalOptions
{
    public Uri BaseUri { get; init; } = new("https://www.paypal.com/");

    /// <summary>The balance currency that is always listed as an account, even without activity.</summary>
    public string PrimaryCurrency { get; init; } = "EUR";

    /// <summary>The activity download page (sets up the page's CSRF token).</summary>
    public string ReportPage { get; init; } = "reports/dlog";

    /// <summary>The reporting page's configuration and data freshness (JSON POST).</summary>
    public string ReportMetadataPath { get; init; } = "reports/apis/dlog/ql";

    /// <summary>Creates, lists and downloads reports through the web client's reporting interface (JSON POST).</summary>
    public string ReportApiPath { get; init; } = "reports/apis/common/ql";

    /// <summary>How often the report list is asked before giving up, and the wait in between.</summary>
    public int PollAttempts { get; init; } = 100;

    public TimeSpan PollDelay { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>The longest date range of one report; longer spans are split.</summary>
    public int MaxRangeDays { get; init; } = 365;

    /// <summary>How far back the first sync of an account reaches.</summary>
    public int HistoryYears { get; init; } = 3;

    /// <summary>How far back the account listing looks to find the balance currencies.</summary>
    public int ListingDays { get; init; } = 90;

    /// <summary>The activity list; the quick check loads it in the signed-in page and reads it once PayPal's scripts filled in its rows.</summary>
    public string ActivitiesPage { get; init; } = "myaccount/activities";

    /// <summary>How often the loaded activity page is read until its rows are filled in, and the wait in between.</summary>
    public int QuickCheckRenderAttempts { get; init; } = 15;

    public TimeSpan QuickCheckRenderDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The quick check runs when the oldest last refresh of the linked accounts is at most this old.</summary>
    public int QuickCheckMaxAgeDays { get; init; } = 30;

    /// <summary>The quick check starts this many days before that last refresh.</summary>
    public int QuickCheckOverlapDays { get; init; } = 3;

    /// <summary>
    /// How long a payment may wait for its funding row (a bank or card deposit of the same amount). The activity page
    /// does not list funding rows, so while a payment of these days has none, every sync downloads.
    /// </summary>
    public int FundingDays { get; init; } = 7;

    /// <summary>How many days a funding row may lie apart from its payment.</summary>
    public int FundingMatchDays { get; init; } = 2;

    /// <summary>An activity page with at least this many rows may be cut off and counts as unreadable.</summary>
    public int QuickCheckMaxRows { get; init; } = 50;
}

/// <summary>
/// A private PayPal account over PayPal's own web site (PayPal offers no API for personal accounts).
///
/// Sign-in: PayPal's sign-in page in the app's browser, a web login that keeps the browser (PayPal's session only works
/// from it). The app fills the e-mail address and password, on one page or two, and clicks Log in; a second factor (SMS
/// code, app approval, security key) is completed by the user on that page, except an authenticator-app code when the
/// login stores a TOTP secret: then the app picks the authenticator option and enters the code itself. The cookie banner is declined (only
/// necessary cookies). The login counts as done on the signed-in account summary. With stored cookies the summary is
/// tried first, so a session PayPal still accepts needs no sign-in.
///
/// Accounts: one per balance currency (the primary currency always, others when the activity shows them), of type
/// "other". Transactions and balances come from the activity download ("Download activity", balance-affecting
/// payments as CSV) for a date range, requested and fetched through the signed-in page (see <see cref="PayPalOptions"/>
/// for the paths). The balance is the "Balance" column after the newest row of the currency. Mapping: see
/// <see cref="PayPalCsv.Map"/>.
///
/// Quick check: when every linked account was refreshed within <see cref="PayPalOptions.QuickCheckMaxAgeDays"/>, the
/// activity page is loaded in the signed-in page for the days since shortly before that refresh, or since the newest
/// stored booking when that is older (the server sends its rows as placeholders that PayPal's scripts fill in, so the
/// rendered page is read), and its transaction ids are compared with the ids the app already stores
/// (<see cref="SyncHistory"/>). Its days always hold a stored booking, so a page that lists nothing has not loaded and
/// counts as unreadable. With nothing new and nothing pending (neither on the page nor stored), the sync ends without a
/// download and the balances stay as they were. The page does not list funding rows, though: while a payment of the
/// last <see cref="PayPalOptions.FundingDays"/> has no stored funding row, the sync downloads without loading the page.
/// A download covers the days the sync asks for.
/// </summary>
public sealed class PayPalConnector : IBankConnector, ISyncHistoryConsumer
{
    public const string TypeName = "paypal";
    internal const string WebLoginReference = "paypal-web-login";
    internal const string CurrenciesKey = "currencies";

    /// <summary>The optional authenticator-app secret among the login's credentials.</summary>
    internal const string TotpKey = "totp";

    /// <summary>PayPal's "authenticator app" option where the security check offers several methods.</summary>
    internal static readonly string[] AuthenticatorChoiceSelectors =
        ["input[type=radio][value*=SOFTWARE_TOKEN i]", "input[type=radio][value*=AUTHENTICATOR i]",
         "label::-p-text(Authenticator)", "label::-p-text(Authentifizierungs)"];

    internal const string EmailSelector = "#email, input[name=login_email]";
    internal const string NextSelector = "#btnNext";
    internal const string PasswordSelector = "#password, input[name=login_password]";
    internal const string LoginSelector = "#btnLogin";

    /// <summary>The cookie banner's decline button (necessary cookies only).</summary>
    internal static readonly string[] DismissSelectors =
        ["#bannerDeclineButton", "button::-p-text(Ablehnen)", "button::-p-text(Decline)", "button::-p-text(Reject)"];

    internal const string CredentialsErrorSelector = "[role=alert], .notification-critical, #notifications, .notifications";
    internal static readonly string[] CredentialsErrorTexts =
        ["info isn't correct", "info is not correct", "Angaben sind nicht korrekt", "Angaben stimmen nicht", "Angaben waren nicht korrekt"];
    internal const string CredentialsRejectedMessage = "PayPal rejected the e-mail address or password.";

    /// <summary>Signed in: on a /myaccount page without a sign-in or verification form.</summary>
    internal const string SignedInCheck =
        "() => { const busy = document.querySelector('input[type=password], input[name=login_email], input[autocomplete=one-time-code], form[name=login]');"
        + " return { ok: location.pathname.startsWith('/myaccount') && !busy, reason: busy ? 'a sign-in form is shown' : '' }; }";

    private readonly ConnectorContext _context;
    private readonly PayPalOptions _options;
    private ConnectorSession _session = new();
    private ConnectorCredentials? _credentials;
    private IBrowserFetcher? _browser;
    private List<PayPalRow> _rows = [];
    private DateOnly? _coveredFrom;
    private ReportingSession? _reporting;
    private SyncHistory? _history;
    private QuickOutcome? _quick;

    public PayPalConnector(ConnectorContext context, PayPalOptions options)
    {
        _context = context;
        _options = options;
    }

    public static ConnectorRegistration CreateRegistration(PayPalOptions options) => new(
        TypeName,
        "PayPal",
        "PayPal personal account (paypal.com): balance per currency and payments from PayPal's activity download. Sign in with your PayPal e-mail address and password: the app fills them in on PayPal's own sign-in page, where you complete a security check (SMS code, app approval) yourself. Optionally store a TOTP secret so the authenticator code is entered automatically and syncs run unattended: in PayPal open Settings › Security › 2-step verification, add an authenticator app and choose \"Can't scan?\" to see the key (an otpauth:// link works too). Trade-off: whoever gets hold of the credentials stored on this server then has both factors of your PayPal account.",
        ctx => new PayPalConnector(ctx, options),
        CredentialRequirement.UsernameAndSecret,
        Statements: false)
    {
        ExtraCredentials = [new CredentialField(TotpKey, "TOTP secret (optional)", Normalize: NormalizeTotp)],
        // with a stored TOTP secret the sign-in needs nobody; without, only a still valid session can be reused
        Silent = SilentCapability.SessionOnly,
        SilentFor = credentials => TotpSecret.TryParse(credentials?.ExtraValue(TotpKey), out _) ? SilentCapability.Full : SilentCapability.SessionOnly,
        SilentWebSignIn = true,
        AccountRoles = _ => Models.AccountRole.PaymentWallet,
    };

    /// <summary>A usable secret is stored as entered (trimmed); <see cref="TotpSecret.Parse"/> reads it at sign-in.</summary>
    private static string NormalizeTotp(string value)
    {
        var trimmed = value.Trim();
        TotpSecret.Parse(trimmed);
        return trimmed;
    }

    public string ConnectorType => TypeName;

    private ILogger Log => _context.Logger;

    private DateOnly Today => DateOnly.FromDateTime(_context.Clock.GetUtcNow().UtcDateTime);

    // ---- login ----

    internal WebLoginSpec WebLogin(ConnectorCredentials? credentials) => new(
        new Uri(_options.BaseUri, "signin"), [_options.BaseUri.Host], successUrlPrefix: new Uri(_options.BaseUri, "myaccount/"))
    {
        Autofill = credentials == null ? null : new WebLoginAutofill(credentials.Username, credentials.Secret,
        [
            new WebLoginStep([
                new WebLoginField(EmailSelector, WebLoginCredential.Username),
                new WebLoginField(PasswordSelector, WebLoginCredential.Secret) { Optional = true },
            ], NextSelector + ", " + LoginSelector),
            new WebLoginStep(PasswordSelector, WebLoginCredential.Secret, LoginSelector) { SkipWhenEntered = true },
        ]),
        SuccessCheck = SignedInCheck,
        CodePrompt = new WebLoginCodePrompt("/authflow/",
            "input[autocomplete=one-time-code], input[inputmode=numeric][maxlength='1'], input[type=tel][maxlength='1']",
            "button[type=submit], input[type=submit]", "Enter the six-digit security code from PayPal or your authenticator app.")
        {
            Totp = TotpSecret.TryParse(credentials?.ExtraValue(TotpKey), out var totp) ? totp : null,
            ChooseAuthenticator = AuthenticatorChoiceSelectors,
        },
        WaitingScript = "() => location.pathname.startsWith('/authflow/') ? { ok: false, reason: 'Complete the security check on the PayPal page.' } : { ok: true, reason: '' }",
        Dismiss = DismissSelectors,
        CredentialsError = new WebLoginError(CredentialsErrorSelector, CredentialsErrorTexts, CredentialsRejectedMessage),
        ObservedRequests = ["/signin", "geo.ddc.paypal.com", "ct.ddc.paypal.com"],
        KeepBrowser = true,
        ResumeUrl = new Uri(_options.BaseUri, "myaccount/summary"),
    };

    private ConnectorChallenge AskSignIn() =>
        ConnectorChallenge.WebLogin("Sign in on the PayPal page.", WebLogin(_credentials), WebLoginReference);

    public Task<ConnectorStep<ConnectorSession?>> LoginAsync(
        ConnectorCredentials credentials, ConnectorSession? storedSession, ChallengeAnswer? answer, CancellationToken ct)
    {
        _credentials = credentials;
        if (answer == null)
        {
            _session = storedSession ?? new ConnectorSession();
            return Task.FromResult(ConnectorStep.Ask<ConnectorSession?>(AskSignIn()));
        }
        if (answer.Challenge.Reference != WebLoginReference || answer.Browser is not { IsOpen: true } browser)
            return Task.FromResult(ConnectorStep.Fail<ConnectorSession?>("The PayPal sign-in did not complete; please sync again."));
        _browser = browser;
        _reporting = null;
        Log.LogInformation("Signed in to PayPal through the web login.");
        return Task.FromResult(ConnectorStep.Done<ConnectorSession?>(_session));
    }

    /// <summary>The stored cookies (a remembered device spares the second factor next time).</summary>
    public Task<ConnectorSession?> LogoutAsync(CancellationToken ct) => Task.FromResult<ConnectorSession?>(_session);

    // ---- quick check ----

    // The stored rows reach back far enough to hold the quick check's days and every payment that may still wait for its
    // funding row, together with that row.
    public int HistoryOverlapDays => Math.Max(_options.QuickCheckOverlapDays, _options.FundingDays + _options.FundingMatchDays);

    public void UseSyncHistory(SyncHistory history) => _history = history;

    internal enum QuickOutcome
    {
        NothingNew,
        Changed,
        Unreadable,
    }

    /// <summary>Whether the listed activity holds anything the app does not have yet (see the class remarks).</summary>
    internal static QuickOutcome Decide(PayPalActivityList? page, SyncHistory history, int maxRows)
    {
        if (page == null || page.Ids.Count == 0 || page.Ids.Count >= maxRows) return QuickOutcome.Unreadable;
        if (page.PendingIds.Count > 0 || history.PendingCount > 0) return QuickOutcome.Changed;
        return page.Ids.All(history.KnownTransactionIds.Contains) ? QuickOutcome.NothingNew : QuickOutcome.Changed;
    }

    /// <summary>
    /// The newest outgoing booking since <paramref name="since"/> without a funding row: an incoming booking of the same
    /// amount at most <paramref name="matchDays"/> days apart. Null when every one has its funding row.
    /// </summary>
    internal static StoredBooking? UnfundedPayment(IReadOnlyList<StoredBooking> bookings, DateOnly since, int matchDays)
    {
        var incoming = bookings.Where(b => b.Amount > 0).ToList();
        var used = new bool[incoming.Count];
        StoredBooking? unfunded = null;
        foreach (var payment in bookings.Where(b => b.Amount < 0 && b.Date >= since).OrderBy(b => b.Date))
        {
            var match = Enumerable.Range(0, incoming.Count).FirstOrDefault(i => !used[i] && incoming[i].Amount == -payment.Amount
                && Math.Abs(incoming[i].Date.DayNumber - payment.Date.DayNumber) <= matchDays, -1);
            if (match >= 0) used[match] = true;
            else unfunded = payment;
        }
        return unfunded;
    }

    private async Task<QuickOutcome?> QuickCheckAsync(IBrowserFetcher browser, CancellationToken ct)
    {
        if (_history is not { LastSuccessUtc: { } last } history) return null;
        var lastDay = DateOnly.FromDateTime(last);
        if (lastDay < Today.AddDays(-_options.QuickCheckMaxAgeDays)) return null;
        var from = lastDay.AddDays(-_options.QuickCheckOverlapDays);
        if (UnfundedPayment(history.RecentBookings, Today.AddDays(-_options.FundingDays), _options.FundingMatchDays) is { } payment)
        {
            Log.LogInformation("PayPal quick check: the payment of {Amount} cents on {Date} has no funding row yet; downloading.",
                -payment.Amount, payment.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            return QuickOutcome.Changed;
        }
        if (history.RecentBookings.Count > 0 && history.RecentBookings.Max(b => b.Date) is var newest && newest < from) from = newest;
        var url = Url(FormattableString.Invariant(
            $"{_options.ActivitiesPage}?free_text_search=&start_date={from:yyyy-MM-dd}&end_date={Today:yyyy-MM-dd}&type=&status=&currency=&filter_id=&issuance_product_name=&asset_names=&asset_symbols="));
        _context.Progress?.Invoke("Checking PayPal activity");
        PayPalActivityList? page = null;
        BrowserPage? rendered = null;
        try
        {
            await browser.NavigateAsync(url, ct);
            // The days hold a stored booking, so a list without rows is still loading.
            for (var attempt = 0; attempt < _options.QuickCheckRenderAttempts && page is not { Ids.Count: > 0 }; attempt++)
            {
                if (attempt > 0) await Task.Delay(_options.QuickCheckRenderDelay, _context.Clock, ct);
                rendered = await browser.PageAsync(ct);
                // Anywhere but the activity list (a sign-in page, say) nothing is listed, which would read as nothing new.
                if (!rendered.Url.AbsolutePath.StartsWith(url.AbsolutePath, StringComparison.OrdinalIgnoreCase)) break;
                page = PayPalActivityPage.Parse(rendered.Html);
            }
        }
        catch (ConnectorException ex)
        {
            Log.LogWarning(ex, "PayPal activity page could not be read.");
        }
        var outcome = Decide(page, history, _options.QuickCheckMaxRows);
        if (page is not { Ids.Count: > 0 })
            Log.LogWarning("PayPal activity page: {Length} bytes at {Path}, not readable.", rendered?.Html.Length ?? 0, rendered?.Url.AbsolutePath ?? "-");
        Log.LogInformation("PayPal quick check since {From}: {Rows} listed, {New} not stored, {Pending} pending on the page, {StoredPending} stored pending; {Outcome}.",
            from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), page?.Ids.Count ?? 0,
            page?.Ids.Count(id => !history.KnownTransactionIds.Contains(id)) ?? 0, page?.PendingIds.Count ?? 0, history.PendingCount, outcome);
        return outcome;
    }

    // ---- accounts ----

    public async Task<IReadOnlyList<RemoteAccount>> ListAccountsAsync(CancellationToken ct)
    {
        var browser = _browser is { IsOpen: true } b ? b : throw new ConnectorException("The PayPal session has ended; please sync again.");
        _quick = await QuickCheckAsync(browser, ct);
        // After a quick check the refresh downloads the days the sync asks for, and its rows name any new currency for
        // the next listing; without one, the listing downloads a longer span to find the currencies.
        if (_quick == null) await EnsureRowsAsync(browser, Today.AddDays(-_options.ListingDays), ct);
        var currencies = RememberCurrencies();
        Log.LogInformation("PayPal: balance currencies {Currencies}.", string.Join(", ", currencies));
        return currencies.Select(c => new RemoteAccount("paypal-" + c, "PayPal " + c, RemoteAccountType.Other, null, c)).ToList();
    }

    /// <summary>The primary currency, the ones listed before and those of the downloaded rows; stored in the session.</summary>
    private SortedSet<string> RememberCurrencies()
    {
        var currencies = new SortedSet<string>(StringComparer.Ordinal) { _options.PrimaryCurrency };
        if (_session.Values.TryGetValue(CurrenciesKey, out var known))
            currencies.UnionWith(known.Split(',', StringSplitOptions.RemoveEmptyEntries));
        // A foreign currency only counts when something in it remains after its conversions cancel out.
        foreach (var c in PayPalCsv.Currencies(_rows))
        {
            if (PayPalCsv.Map(_rows, c, null).Count > 0 || PayPalCsv.LatestBalance(_rows, c) is { } bal && bal != 0) currencies.Add(c);
        }
        _session.Values[CurrenciesKey] = string.Join(',', currencies);
        return currencies;
    }

    // ---- balance and transactions ----

    public async Task<ConnectorStep<AccountRefresh>> RefreshAsync(RemoteAccount account, DateOnly? since, ChallengeAnswer? answer, CancellationToken ct)
    {
        if (answer?.Browser is { IsOpen: true } fresh)
        {
            _browser = fresh;
            _reporting = null;
        }
        if (_browser is not { IsOpen: true } browser)
        {
            if (answer != null) return ConnectorStep.Fail<AccountRefresh>("The PayPal sign-in did not complete; please sync again.");
            Log.LogInformation("PayPal: the browser session has ended; asking for a sign-in.");
            return ConnectorStep.Ask<AccountRefresh>(AskSignIn());
        }
        if (_quick == QuickOutcome.NothingNew)
        {
            Log.LogInformation("PayPal {Currency}: nothing new since the last sync; no download, the balance stays as it was.", account.Currency);
            return ConnectorStep.Done(new AccountRefresh(null, [], []));
        }
        var from = since ?? Today.AddYears(-_options.HistoryYears);
        await EnsureRowsAsync(browser, from, ct);
        RememberCurrencies();
        var transactions = PayPalCsv.Map(_rows, account.Currency, from);
        var balance = PayPalCsv.LatestBalance(_rows, account.Currency);
        Log.LogInformation("PayPal {Currency}: {Count} transactions since {Since}; balance {Known}.",
            account.Currency, transactions.Count, from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), balance == null ? "unknown" : "read");
        return ConnectorStep.Done(new AccountRefresh(balance, transactions, []));
    }

    public Task<ConnectorStep<IReadOnlyList<RemoteStatement>>> FetchStatementsAsync(
        IReadOnlyList<RemoteAccount> accounts, IReadOnlySet<string> knownIdentifiers, ChallengeAnswer? answer, CancellationToken ct) =>
        Task.FromResult(ConnectorStep.Done<IReadOnlyList<RemoteStatement>>([]));

    // ---- activity download ----

    /// <summary>Makes sure the downloaded rows reach back to <paramref name="from"/>; only the missing span is fetched.</summary>
    private async Task EnsureRowsAsync(IBrowserFetcher browser, DateOnly from, CancellationToken ct)
    {
        var to = _coveredFrom?.AddDays(-1) ?? Today;
        if (from > to) return;
        var requests = new List<RequestedReport>();
        for (var end = to; end >= from;)
        {
            var start = end.AddDays(-(_options.MaxRangeDays - 1));
            if (start < from) start = from;
            if (await PrepareReportAsync(browser, start, end, ct) is { } request) requests.Add(request);
            end = start.AddDays(-1);
        }
        var rows = new List<PayPalRow>();
        foreach (var request in requests) rows.AddRange(await DownloadAsync(browser, request, ct));
        // Rows keep their file order within a report; newer reports are listed first, so the indexes are renumbered by date.
        _rows = [.. _rows.Concat(rows).OrderBy(r => r.Date).ThenBy(r => r.Time ?? TimeOnly.MinValue).Select((r, i) => r with { Index = i })];
        _coveredFrom = from;
    }

    private Uri Url(string path) => new(_options.BaseUri, path);

    private sealed record ReportingSession(Dictionary<string, string> Headers, TimeZoneInfo TimeZone, DateTime UpdatedUntilUtc, string Template);

    private sealed record ActivityReport(ReportState State, string[] Files);

    private sealed record RequestedReport(DateOnly From, DateOnly To, ReportingSession Session, DateTime Start, DateTime End, ActivityReport? Existing);

    private async Task<ReportingSession> ReportingAsync(IBrowserFetcher browser, CancellationToken ct)
    {
        if (_reporting != null) return _reporting;
        await browser.NavigateAsync(Url(_options.ReportPage), ct);
        // The site's JavaScript consumes and removes #server-data. Read the original response, rather than the rendered DOM.
        var page = await browser.GetAsync(Url(_options.ReportPage), "text/html", ct);
        try
        {
            var source = Regex.Match(page.Text, """<script\b[^>]*\bid=["']server-data["'][^>]*>(?<json>.*?)</script\s*>""",
                RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(1));
            using var model = JsonDocument.Parse(source.Success ? source.Groups["json"].Value : "{}");
            var token = model.RootElement.Str("_csrf");
            var zone = model.RootElement.Str("locality", "timezone");
            if (!page.IsSuccess || string.IsNullOrEmpty(token) || string.IsNullOrEmpty(zone))
                throw new JsonException("Missing reporting bootstrap fields.");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Accept"] = "application/json, text/plain, */*",
                ["Content-Type"] = "application/json",
                ["X-CSRF-Token"] = token,
                ["X-Requested-With"] = "XMLHttpRequest",
            };
            var response = await browser.SendAsync(new BrowserFetchRequest("POST", Url(_options.ReportMetadataPath))
            {
                Headers = headers,
                Body = JsonSerializer.Serialize(new { apiType = "activityDownload", isAdmin = false }),
            }, ct);
            if (!response.IsSuccess)
            {
                LogShape("reporting metadata", response);
                throw new ConnectorException("PayPal did not provide the activity download settings.");
            }
            using var metadata = JsonDocument.Parse(response.Text);
            var settings = metadata.RootElement.Path().Items().FirstOrDefault();
            var updated = settings.Str("data", "dlogRefreshInfo", "last_updated");
            if (!DateTime.TryParseExact(updated, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var pacific))
                throw new JsonException("Missing reporting freshness timestamp.");
            // PayPal's client interprets last_updated in Los Angeles, while request dates are UTC and CSV dates are account-local.
            var until = TimeZoneInfo.ConvertTimeToUtc(pacific, TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"));
            _reporting = new ReportingSession(headers, TimeZoneInfo.FindSystemTimeZoneById(zone), until,
                settings.Str("userGroup") == "Personal" ? "DLOGCONSUMERTEMPLATE" : "DLOGTEMPLATE");
            return _reporting;
        }
        catch (Exception ex) when (ex is JsonException or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            LogShape("activity page", page);
            throw new ConnectorException("PayPal's activity page did not provide a valid reporting session.", ex);
        }
    }

    private Task<BrowserFetchResponse> ReportRequestAsync(IBrowserFetcher browser, ReportingSession session, object body, CancellationToken ct) =>
        browser.SendAsync(new BrowserFetchRequest("POST", Url(_options.ReportApiPath)) { Headers = session.Headers, Body = JsonSerializer.Serialize(body) }, ct);

    /// <summary>Queue every missing date range before waiting, so PayPal can prepare the exports together.</summary>
    private async Task<RequestedReport?> PrepareReportAsync(IBrowserFetcher browser, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var session = await ReportingAsync(browser, ct);
        var start = TimeZoneInfo.ConvertTimeToUtc(from.ToDateTime(TimeOnly.MinValue), session.TimeZone);
        var end = TimeZoneInfo.ConvertTimeToUtc(to.ToDateTime(new TimeOnly(23, 59, 59)), session.TimeZone);
        if (end > session.UpdatedUntilUtc) end = session.UpdatedUntilUtc;
        if (start > end) return null;
        var localStart = TimeZoneInfo.ConvertTimeFromUtc(start, session.TimeZone);
        var localEnd = TimeZoneInfo.ConvertTimeFromUtc(end, session.TimeZone);
        var listBody = new { apiType = "reports", reportType = "DLOG", isAdmin = false };
        var list = await ReportRequestAsync(browser, session, listBody, ct);
        var report = FindReport(list, localStart, localEnd);
        if (report == null)
        {
            var created = await ReportRequestAsync(browser, session, new
            {
                apiType = "reportCreate",
                reportType = "DLOG",
                isAdmin = (bool?)null,
                formdata = new
                {
                    start_date = start.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture),
                    end_date = end.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture),
                    name = session.Template,
                    file_format = "CSV",
                    delivery_channel = "WEB",
                    filters = "BALANCE_IMPACTING",
                },
            }, ct);
            if (!ReportCreated(created))
            {
                LogShape("report request", created);
                throw new ConnectorException("PayPal did not accept the request for the activity download.");
            }
        }
        return new RequestedReport(from, to, session, localStart, localEnd, report);
    }

    private async Task<List<PayPalRow>> DownloadAsync(IBrowserFetcher browser, RequestedReport request, CancellationToken ct)
    {
        var (from, to, session, localStart, localEnd, existing) = request;
        var report = existing;
        var listBody = new { apiType = "reports", reportType = "DLOG", isAdmin = false };
        if (report?.State is not (ReportState.Ready or ReportState.Failed))
            _context.Progress?.Invoke($"Waiting for PayPal to prepare the activity export ({from:yyyy-MM-dd} to {to:yyyy-MM-dd})");
        for (var attempt = 0; attempt < _options.PollAttempts; attempt++)
        {
            if (report?.State is not (ReportState.Ready or ReportState.Failed))
            {
                if (attempt > 0) await Task.Delay(_options.PollDelay, _context.Clock, ct);
                var list = await ReportRequestAsync(browser, session, listBody, ct);
                report = FindReport(list, localStart, localEnd);
                if (attempt == 0 && !list.IsSuccess) LogShape("report list", list);
            }
            if (report?.State == ReportState.Failed) throw new ConnectorException("PayPal could not create the activity download.");
            if (report?.State == ReportState.Ready)
            {
                if (report.Files.Length == 0) throw new ConnectorException("PayPal's activity download did not provide a file.");
                _context.Progress?.Invoke($"Downloading PayPal activity ({from:yyyy-MM-dd} to {to:yyyy-MM-dd})");
                var rows = new List<PayPalRow>();
                // One file per request keeps large, split reports as CSV rather than asking the site to bundle them into a ZIP.
                foreach (var file in report.Files)
                {
                    var csv = await ReportRequestAsync(browser, session, new { apiType = "download", reportType = "DLOG", reportNames = new[] { file } }, ct);
                    if (!csv.IsSuccess || !PayPalCsv.LooksLikeCsv(csv.Text))
                    {
                        LogShape("report download", csv);
                        throw new ConnectorException("PayPal's activity download did not answer a CSV file.");
                    }
                    rows.AddRange(Parsed(csv.Text, from, to));
                }
                return rows;
            }
        }
        throw new ConnectorException("PayPal's activity download was not ready in time; the next sync tries again.");
    }

    private List<PayPalRow> Parsed(string csv, DateOnly from, DateOnly to)
    {
        var rows = PayPalCsv.Parse(csv).Where(r => r.Date >= from && r.Date <= to).ToList();
        Log.LogInformation("PayPal activity download {From}..{To}: {Count} rows.",
            from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), rows.Count);
        return rows;
    }

    /// <summary>Status, content type and the top-level JSON field names of an unexpected answer; never values.</summary>
    private void LogShape(string what, BrowserFetchResponse response)
    {
        string fields = "-";
        try
        {
            using var doc = JsonDocument.Parse(response.Text);
            fields = doc.RootElement.ValueKind == JsonValueKind.Object
                ? string.Join(", ", doc.RootElement.EnumerateObject().Select(p => p.Name))
                : doc.RootElement.ValueKind.ToString();
        }
        catch (JsonException)
        {
            fields = "not JSON";
        }
        Log.LogWarning("PayPal {What}: HTTP {Status}, {Type}, {Length} bytes, fields: {Fields}.",
            what, response.Status, response.ContentType ?? "-", response.Body.Length, fields);
    }

    internal enum ReportState
    {
        Waiting,
        Ready,
        Failed,
    }

    private static bool ReportCreated(BrowserFetchResponse response)
    {
        if (!response.IsSuccess) return false;
        try
        {
            using var doc = JsonDocument.Parse(response.Text);
            return doc.RootElement.Path().Items().Any(item => item.Str("document_id") is { Length: > 0 });
        }
        catch (JsonException) { return false; }
    }

    private static ActivityReport? FindReport(BrowserFetchResponse response, DateTime start, DateTime end)
    {
        if (!response.IsSuccess) return null;
        try
        {
            using var doc = JsonDocument.Parse(response.Text);
            foreach (var item in doc.RootElement.Path().Items().SelectMany(scope => scope.Path("reportDetails").Items()))
            {
                if (item.Str("documentFileFormat") != "CSV" || item.Str("documentMetadata", "filters") != "BALANCE_IMPACTING"
                    || !ReportDate(item.Str("documentStartDate"), start) || !ReportDate(item.Str("documentEndDate"), end)) continue;
                var status = item.Str("status") ?? "";
                var state = status == "AVAILABLE" ? ReportState.Ready
                    : status == "FAILED" || status.EndsWith("_FAILED", StringComparison.Ordinal) ? ReportState.Failed : ReportState.Waiting;
                var files = item.Path("downloadUrls").Items().Select(file => file.Str()).Where(file => !string.IsNullOrEmpty(file)).Select(file => file!).ToArray();
                return new ActivityReport(state, files);
            }
        }
        catch (JsonException) { /* an unexpected list can still be transient while the report is being prepared */ }
        return null;
    }

    private static bool ReportDate(string? value, DateTime expected) =>
        DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) && parsed == expected;
}
