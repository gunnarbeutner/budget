using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenBudget.Connectors.Scalable;

namespace OpenBudget.Connectors.Openbank;

/// <summary>
/// Openbank (Santander) Germany, i.e. the credit cards managed on kunden.openbankpay.com (for instance the
/// Amazon Visa), over the JSON API its web client uses.
///
/// Sign-in: Openbank's own sign-in page (its identity provider on login.openbankpay.com) in the app's remote
/// browser, a web login. The app fills in the stored username and password; the second factor (SMS code or the
/// approval in the Openbank app) happens on that page, which the user is shown when it needs them. Once the
/// customer site is reached, its web client keeps the tokens in cookies (accessToken, refreshToken,
/// sessionExpiresAt) that this connector reads. The refresh token is kept (encrypted) with the login so later
/// syncs trade it for a new access token instead of signing in again, until Openbank ends the session. Nothing
/// runs between syncs.
///
/// Every card in the global position is a credit-card account (id = Openbank's card id). Pending
/// (AUTHORIZED) card payments are reported unbooked; everything else (LIQUIDATED) is booked.
/// </summary>
public sealed class OpenbankConnector : IBankConnector
{
    public const string TypeName = "openbank";
    internal const string WebLoginReference = "openbank-web-login";

    internal const string RefreshPath = "cb-api-auth/authentication/refresh-token";
    internal const string GlobalPositionPath = "cb-api-global-position/v3/global-position";
    internal const string CardsPath = "cb-api-cards/v3/cards/";

    // Openbank's sign-in page is a two-step React form: the e-mail address and "Weiter", then the 4-digit Zugangscode,
    // one digit per box. The "Merken" checkbox is left alone. Buttons stay disabled until the page has seen the input,
    // hence :not([disabled]).
    internal const string UsernameSelector = "[data-testid=login-email-email], input[type=email], input[placeholder*=Mail i]";
    internal const string ContinueSelector = "[data-testid=login-email-links]:not([disabled])";
    internal const string AccessCodeBoxFormat = "[data-testid=password-module-inputs-gap-{0}]";
    internal const int AccessCodeLength = 4;
    internal const string SubmitSelector = "[data-testid=login-gaps-button]:not([disabled])";

    // The page's error box after a wrong e-mail address or access code ("Vergewissere dich, dass die E-Mail-Adresse und der
    // Zugangscode korrekt sind"). The texts make sure an unrelated alert (cookie banner, say) does not count.
    // Its test ids are login-error-title / login-error-table-row-description / login-message...; the text match also runs
    // over the whole login container, so a box without those ids (or a renamed one) still counts.
    internal const string CredentialsErrorSelector =
        "[data-testid=login-error-title], [data-testid=login-message], [data-testid^=login-error], [data-testid^=login-message], "
        + "[role=alert], [data-testid*=error i], [class*=error i], [class*=alert i], form, main, #root";
    internal static readonly string[] CredentialsErrorTexts = ["Zugangscode korrekt", "E-Mail-Adresse und der Zugangscode"];
    internal const string CredentialsRejectedMessage = "Openbank rejected the e-mail address or access code.";

    /// <summary>The page's own sign-in call; its status is logged after submitting.</summary>
    internal const string LoginRequestPath = "cb-api-auth/authentication/login";

    // The access code boxes are controlled React inputs. Each <input> belongs to a cell component (props: position,
    // value, onChange, ...) and all cells to the code component (props: cellsAmount, positions, value, onChange): its
    // `value` is what the page submits. The check finds it through the React fiber of the first box and compares it with
    // the stored code in the page; only counts come back, never digits.
    private const string AccessCodeFiberHelpers = """
        const boxes = Array.from(document.querySelectorAll('[data-testid^="password-module-inputs-gap-"]'))
          .sort((a, b) => +a.dataset.testid.split('-').pop() - +b.dataset.testid.split('-').pop());
        const keyOf = (el, prefix) => Object.keys(el).find(k => k.startsWith(prefix));
        const current = f => { let top = f; for (let i = 0; top.return && i < 500; i++) top = top.return;
          return top.stateNode && top.stateNode.current && top.stateNode.current !== top && f.alternate ? f.alternate : f; };
        const codeState = () => {
          const k = boxes.length ? keyOf(boxes[0], '__reactFiber$') : null;
          let f = k ? boxes[0][k] : null;
          for (let i = 0; f && i < 15; i++, f = f.return) {
            if (f.memoizedProps && typeof f.memoizedProps === 'object' && 'cellsAmount' in f.memoizedProps) return current(f).memoizedProps;
          }
          return null;
        };
        const asText = v => Array.isArray(v) ? v.map(x => x == null ? '' : String(x)).join('') : v == null ? '' : String(v);
        const digits = s => (s.match(/[0-9]/g) || []).length;
        const check = expected => {
          if (boxes.length !== expected.length) return { ok: false, reason: `the form has ${boxes.length} access code boxes, expected ${expected.length}` };
          const notDigit = boxes.filter(b => !/^[0-9]$/.test(b.value)).length;
          const q = codeState();
          if (!q) return { ok: false, reason: 'the access code state was not found' + (notDigit ? `, ${notDigit} boxes without a digit` : '') };
          const s = asText(q.value);
          if (s.length !== expected.length) return { ok: false, reason: `access code state has ${s.length} characters (${digits(s)} of ${expected.length} digits)` };
          if (s !== expected) return { ok: false, reason: `access code state has ${digits(s)} of ${expected.length} digits but differs from the stored code` };
          if (notDigit) return { ok: false, reason: `${notDigit} of ${expected.length} access code boxes hold no digit` };
          const positions = Array.isArray(q.positions) ? q.positions.length : 0;
          if (q.cellsAmount !== undefined && +q.cellsAmount !== expected.length) return { ok: false, reason: `the form asks for ${q.cellsAmount} digits (${positions} positions)` };
          return { ok: true, reason: '' };
        };
        """;

    /// <summary>In-page check before the access code is submitted (see <see cref="WebLoginVerify"/>).</summary>
    internal const string AccessCodeCheck = "(expected) => {\n" + AccessCodeFiberHelpers + "\nreturn check(expected); }";

    /// <summary>
    /// Enters the code through the page's own handlers: each box's current React props (<c>__reactProps$</c>, which React
    /// keeps up to date on the element) get <c>onChange({ target: { value: digit } })</c> as the browser event would, box by
    /// box, waiting for a render in between so each call sees the state the previous digit produced.
    /// </summary>
    internal const string AccessCodeRepair = "async (expected) => {\n" + AccessCodeFiberHelpers + """

        const tick = () => new Promise(r => setTimeout(r, 50));
        if (boxes.length !== expected.length) return check(expected);
        for (let i = 0; i < boxes.length; i++) {
          const el = boxes[i];
          const k = keyOf(el, '__reactProps$');
          const props = k ? el[k] : null;
          if (!props || typeof props.onChange !== 'function') return { ok: false, reason: `access code box ${i + 1} has no change handler` };
          const target = { value: expected[i] };
          props.onChange({ target, currentTarget: target, type: 'change', preventDefault() {}, stopPropagation() {}, persist() {} });
          await tick();
        }
        return check(expected);
        }
        """;

    internal static string AccessCodeBox(int i) => AccessCodeBoxFormat.Replace("{0}", i.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    internal const string SmsCodeSelector = "input[data-testid=otp--variant--input]";
    internal const string SmsSubmitSelector = "#otp--variant--action-button";
    internal const int SmsCodeLength = 4;

    /// <summary>
    /// Makes sure the SMS field holds the code (in capitals, as Openbank sends it): when typing did not reach the page's state, calls the field's React
    /// <c>onChange</c> as the browser event would, then waits for the send button to be enabled.
    /// </summary>
    internal const string SmsCodeFill = """
        async (entered) => {
          const code = entered.toUpperCase();
          const field = document.querySelector('input[data-testid=otp--variant--input]');
          const button = document.querySelector('#otp--variant--action-button');
          if (!field) return { ok: false, reason: 'no SMS code field' };
          const tick = () => new Promise(r => setTimeout(r, 50));
          const ready = () => field.value === code && !(button && (button.disabled || button.getAttribute('aria-disabled') === 'true'));
          if (ready()) return { ok: true, reason: '' };
          const key = Object.keys(field).find(k => k.startsWith('__reactProps$'));
          const props = key ? field[key] : null;
          if (!props || typeof props.onChange !== 'function') return { ok: false, reason: `the field holds ${field.value.length} characters and has no change handler` };
          const target = { value: code, name: field.name, id: field.id };
          props.onChange({ target, currentTarget: target, type: 'change', preventDefault() {}, stopPropagation() {}, persist() {} });
          for (let i = 0; i < 20 && !ready(); i++) await tick();
          return ready() ? { ok: true, reason: '' }
            : { ok: false, reason: `the field holds ${field.value.length} characters, button ${button ? (button.disabled ? 'disabled' : 'enabled') : 'missing'}` };
        }
        """;
    internal const string AccessTokenCookie = "accessToken";
    internal const string RefreshTokenCookie = "refreshToken";
    internal const string SessionExpiresCookie = "sessionExpiresAt";

    private const string RefreshTokenKey = "refreshToken";
    private const string SessionExpiresKey = "sessionExpiresAt";
    private const int MaxPages = 50;

    private readonly ConnectorContext _context;
    private readonly OpenbankOptions _options;
    private readonly OpenbankApi _api;
    private readonly Dictionary<string, JsonElement> _cardDetails = new(StringComparer.Ordinal);
    private ConnectorSession _session = new();

    public OpenbankConnector(ConnectorContext context, OpenbankOptions options)
    {
        _context = context;
        _options = options;
        _api = new OpenbankApi(context.Http, context.Logger, options);
    }

    public static ConnectorRegistration CreateRegistration(OpenbankOptions options) => new(
        TypeName,
        "Openbank",
        "Openbank credit cards (kunden.openbankpay.com, e.g. Amazon Visa): balance, booked and pending card transactions. Sign in with your e-mail address and your 4-digit Openbank access code (Zugangscode): the app fills them in on Openbank's own sign-in page, where you confirm with the SMS code or in the Openbank app.",
        ctx => new OpenbankConnector(ctx, options),
        CredentialRequirement.UsernameAndSecret,
        Statements: false)
    {
        // Openbank asks for an SMS code only now and then; a background run signs in with the stored e-mail and access
        // code and stops for the owner only when the code page does come up.
        Silent = SilentCapability.Full,
        SilentWebSignIn = true,
    };

    public string ConnectorType => TypeName;

    private ILogger Log => _context.Logger;

    // ---- login ----

    /// <summary>The card programme's area of the customer site (e.g. https://kunden.openbankpay.com/amazon/).</summary>
    private Uri PortalBase => new(_options.SiteBase, _options.Portal.Trim('/') + "/");

    private Uri LoginPage => new(PortalBase, "login");

    /// <summary>
    /// Starts at the portal's login page (which hands over to Openbank's identity provider) and counts as done once the
    /// browser is back on a portal page other than the login and the web client has stored its access token.
    /// </summary>
    internal WebLoginSpec WebLogin(ConnectorCredentials credentials) => new(
        LoginPage,
        [_options.SiteBase.Host, _options.LoginHost],
        successUrlPrefix: PortalBase,
        successWhen: (url, cookies) =>
            !url.AbsolutePath.StartsWith(LoginPage.AbsolutePath, StringComparison.OrdinalIgnoreCase)
            && cookies.Any(c => c.Name == AccessTokenCookie && c.Value.Length > 0 && IsSiteCookie(c)))
    {
        Autofill = new WebLoginAutofill(credentials.Username, credentials.Secret,
        [
            new WebLoginStep(UsernameSelector, WebLoginCredential.Username, ContinueSelector),
            new WebLoginStep([new WebLoginField(AccessCodeBoxFormat, WebLoginCredential.Secret, AccessCodeLength)], SubmitSelector)
            {
                Verify = new WebLoginVerify(AccessCodeCheck, AccessCodeRepair),
            },
        ]),
        ObservedRequests = [LoginRequestPath],
        CredentialsError = new WebLoginError(CredentialsErrorSelector, CredentialsErrorTexts, CredentialsRejectedMessage),
        // The SMS step stays on the login page: the app asks for the code and enters it there.
        CodePrompt = new WebLoginCodePrompt(LoginPage.AbsolutePath, SmsCodeSelector, SmsSubmitSelector,
            "Enter the code Openbank sent you by SMS (letters and digits).", SmsCodeLength, Numeric: false)
        {
            FillScript = SmsCodeFill,
        },
    };

    private bool IsSiteCookie(CookieState c) =>
        string.Equals(c.Domain.TrimStart('.'), _options.SiteBase.Host, StringComparison.OrdinalIgnoreCase);

    public async Task<ConnectorStep<ConnectorSession?>> LoginAsync(
        ConnectorCredentials credentials, ConnectorSession? storedSession, ChallengeAnswer? answer, CancellationToken ct)
    {
        if (answer == null)
        {
            _session = storedSession ?? new ConnectorSession();
            if (await TryRefreshAsync(ct))
            {
                Log.LogInformation("Reusing the stored Openbank session.");
                return ConnectorStep.Done<ConnectorSession?>(_session);
            }
            // Stale token cookies of the customer site would let the web login count as done before the user signs in.
            _context.Http.RemoveCookies(IsSiteCookie);
            return ConnectorStep.Ask<ConnectorSession?>(ConnectorChallenge.WebLogin(
                "Sign in on the Openbank page.", WebLogin(credentials), WebLoginReference));
        }

        if (answer.Challenge.Reference != WebLoginReference)
            return ConnectorStep.Fail<ConnectorSession?>("The Openbank sign-in was interrupted; please sync again.");

        // Back from the web login: the browser's cookies are in the jar now. This is not a check of the credentials,
        // so a failure here is never reported as a rejected username or password.
        var cookies = _context.Http.ExportCookies().Where(IsSiteCookie).ToList();
        if (!TakeTokens(Cookie(cookies, AccessTokenCookie), Cookie(cookies, RefreshTokenCookie), Cookie(cookies, SessionExpiresCookie)))
            return ConnectorStep.Fail<ConnectorSession?>("The Openbank sign-in did not complete: the customer site holds no access token.");
        Log.LogInformation("Signed in to Openbank through the web login.");
        return ConnectorStep.Done<ConnectorSession?>(_session);
    }

    /// <summary>A cookie's value as the web client meant it (it URL-encodes values), or null.</summary>
    private static string? Cookie(List<CookieState> cookies, string name)
    {
        var value = cookies.LastOrDefault(c => c.Name == name)?.Value;
        return string.IsNullOrEmpty(value) ? null : Uri.UnescapeDataString(value);
    }

    /// <summary>Trades the stored refresh token for a new access token; false when there is none or Openbank refuses it.</summary>
    private async Task<bool> TryRefreshAsync(CancellationToken ct)
    {
        if (!_session.Values.TryGetValue(RefreshTokenKey, out var refreshToken) || string.IsNullOrEmpty(refreshToken)) return false;
        var response = await _api.SendAsync(HttpMethod.Post, RefreshPath, new JsonObject { ["refreshToken"] = refreshToken }, ct, authorized: false);
        if (response.Ok && TakeTokens(response.Body.Str("accessToken"), response.Body.Str("refreshToken"), response.Body.Str("sessionExpiresAt")))
            return true;
        Log.LogInformation("The stored Openbank session is no longer accepted (HTTP {Status}); signing in again.", (int)response.Status);
        _session.Values.Remove(RefreshTokenKey);
        _session.Values.Remove(SessionExpiresKey);
        _api.AccessToken = null;
        return false;
    }

    /// <summary>Takes the tokens; false without an access token. Tokens are never logged.</summary>
    private bool TakeTokens(string? access, string? refresh, string? expires)
    {
        if (string.IsNullOrEmpty(access)) return false;
        _api.AccessToken = access;
        if (!string.IsNullOrEmpty(refresh)) _session.Values[RefreshTokenKey] = refresh;
        if (!string.IsNullOrEmpty(expires))
        {
            _session.Values[SessionExpiresKey] = expires;
            Log.LogInformation("Openbank session valid until {ExpiresAt}.", expires);
        }
        return true;
    }

    /// <summary>Runs a data call; when the access token has run out mid-sync, refreshes once and retries.</summary>
    private async Task<JsonElement> GetAsync(string path, CancellationToken ct)
    {
        try
        {
            return await _api.GetAsync(path, ct);
        }
        catch (OpenbankUnauthorizedException expired)
        {
            if (!await TryRefreshAsync(ct))
                throw new ConnectorException("The Openbank session has ended; the next sync signs in again.", expired);
            try
            {
                return await _api.GetAsync(path, ct);
            }
            catch (OpenbankUnauthorizedException ex)
            {
                throw new ConnectorException("Openbank no longer accepts the session; the next sync signs in again.", ex);
            }
        }
    }

    public Task<ConnectorSession?> LogoutAsync(CancellationToken ct) =>
        Task.FromResult<ConnectorSession?>(_session.Values.ContainsKey(RefreshTokenKey) ? _session : null);

    // ---- accounts ----

    public async Task<IReadOnlyList<RemoteAccount>> ListAccountsAsync(CancellationToken ct)
    {
        var position = await GetAsync(GlobalPositionPath, ct);
        var accounts = new List<RemoteAccount>();
        var cards = position.Path("resource", "cardsInfo", "cards").Items().ToList();
        Log.LogInformation("Openbank global position lists {Count} cards.", cards.Count);
        if (cards.Count == 0)
        {
            // Never an empty success: that would silently close every linked account. Only the field names are logged.
            var resource = position.Path("resource") ?? position;
            var keys = resource.ValueKind == JsonValueKind.Object ? string.Join(", ", resource.EnumerateObject().Select(p => p.Name)) : resource.ValueKind.ToString();
            Log.LogWarning("Openbank global position has no cards under resource.cardsInfo.cards (resource fields: {Fields}).", keys);
            throw new ConnectorException("Openbank listed no cards for this login.");
        }
        foreach (var card in cards)
        {
            if (card.Str("id") is not { Length: > 0 } id)
            {
                Log.LogWarning("Skipping an Openbank card without an id.");
                continue;
            }
            var detail = await CardDetailAsync(id, ct);
            var last4 = detail.Str("last4DigitsPan") ?? card.Str("last4DigitsPan");
            var alias = card.Str("alias") ?? detail.Str("alias");
            var product = card.Str("productTypeName") ?? detail.Str("productTypeName") ?? "Openbank card";
            var name = !string.IsNullOrWhiteSpace(alias) ? alias.Trim() : last4 != null ? $"{product} ••{last4}" : product;
            var currency = card.Str("currencyCode") ?? detail.Str("currencyCode") ?? "EUR";
            var iban = detail.Str("virtualIban")?.Replace(" ", "", StringComparison.Ordinal);
            accounts.Add(new RemoteAccount(id, name, RemoteAccountType.CreditCard, string.IsNullOrEmpty(iban) ? null : iban, currency));
        }
        return accounts;
    }

    private async Task<JsonElement> CardDetailAsync(string cardId, CancellationToken ct)
    {
        if (_cardDetails.TryGetValue(cardId, out var cached)) return cached;
        var detail = (await GetAsync(CardsPath + Uri.EscapeDataString(cardId) + "?filter=BASIC", ct)).Path("resource") ?? default;
        _cardDetails[cardId] = detail;
        return detail;
    }

    // ---- balance and transactions ----

    public async Task<ConnectorStep<AccountRefresh>> RefreshAsync(RemoteAccount account, DateOnly? since, ChallengeAnswer? answer, CancellationToken ct)
    {
        var detail = await CardDetailAsync(account.RemoteId, ct);
        // The amount owed on the card (Openbank reports it positive) is a negative balance.
        var balance = detail.ValueKind == JsonValueKind.Object ? -detail.Dec("creditDetails", "currentBalance") : null;
        var transactions = await FetchTransactionsAsync(account, since, ct);
        Log.LogInformation("Openbank card {Card}: {Count} transactions fetched (since {Since}).", account.Name, transactions.Count, since?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "the start");
        return ConnectorStep.Done(new AccountRefresh(balance, transactions, []));
    }

    /// <summary>
    /// Reads the card's transactions newest first, one page of <see cref="OpenbankOptions.PageSize"/> at a time.
    /// While a page comes back full and still reaches <paramref name="since"/>, the next page is asked for with the
    /// cursor the previous response carries (see <see cref="NextCursor"/>); only a response without a cursor is
    /// followed up with an offset. Paging stops at a page without new ids. If Openbank refuses a follow-up request,
    /// what was read so far is kept.
    /// </summary>
    private async Task<List<RemoteTransaction>> FetchTransactionsAsync(RemoteAccount account, DateOnly? since, CancellationToken ct)
    {
        var result = new List<RemoteTransaction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var basePath = CardsPath + Uri.EscapeDataString(account.RemoteId) + "/transactions?limit=" + _options.PageSize.ToString(CultureInfo.InvariantCulture) + "&epp=true";
        string? cursor = null;
        var read = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            JsonElement body;
            var path = page == 0 ? basePath
                : cursor != null ? basePath + "&cursor=" + Uri.EscapeDataString(cursor)
                : basePath + "&offset=" + read.ToString(CultureInfo.InvariantCulture);
            try
            {
                body = await GetAsync(path, ct);
            }
            catch (ConnectorException ex) when (page > 0)
            {
                Log.LogWarning(ex, "Openbank refused a further page of card transactions; keeping the {Count} read so far.", result.Count);
                break;
            }

            var elements = body.Path("elements").Items().ToList();
            read += elements.Count;
            cursor = NextCursor(body);
            var fresh = 0;
            DateOnly? oldest = null;
            foreach (var e in elements)
            {
                var id = e.Str("id");
                if (id != null && !seen.Add(id)) continue;
                fresh++;
                if (Map(e, account.Currency) is not { } tx) continue;
                oldest = oldest is { } o && o < tx.BookingDate ? o : tx.BookingDate;
                if (since is { } s && tx.BookingDate < s) continue;
                result.Add(tx);
            }
            var full = elements.Count >= _options.PageSize;
            if (!full || fresh == 0 || (since is { } limit && oldest is { } old && old < limit)) break;
        }
        return result;
    }

    /// <summary>
    /// The cursor of the next page from a transactions response, or null when it has none. Where Openbank puts it
    /// is not pinned down, so the usual shapes are accepted: <c>cursor</c>/<c>nextCursor</c> at the top or under
    /// <c>metadata</c>, <c>pagination</c> or <c>paging</c> (there also <c>next</c>), and a <c>links.next</c> or
    /// <c>_links.next.href</c> link, of which the <c>cursor</c> query parameter is taken.
    /// </summary>
    internal static string? NextCursor(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in new[] { "nextCursor", "cursor" })
            if (NonEmpty(body.Str(name)) is { } top) return top;
        foreach (var parent in new[] { "metadata", "pagination", "paging" })
            foreach (var name in new[] { "nextCursor", "cursor", "next" })
                if (NonEmpty(body.Str(parent, name)) is { } nested) return FromLink(nested);
        var link = body.Str("links", "next") ?? body.Str("links", "next", "href") ?? body.Str("_links", "next", "href");
        return NonEmpty(link) is { } l ? FromLink(l) : null;

        static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

        // A link carries the cursor as a query parameter; a link without one gives no cursor.
        static string? FromLink(string value)
        {
            var q = value.IndexOf('?', StringComparison.Ordinal);
            if (q < 0) return value.Contains('/', StringComparison.Ordinal) ? null : value;
            foreach (var part in value[(q + 1)..].Split('&'))
                if (part.StartsWith("cursor=", StringComparison.Ordinal))
                    return NonEmpty(Uri.UnescapeDataString(part["cursor=".Length..]));
            return null;
        }
    }

    /// <summary>One card transaction; null for denied authorizations and entries without amount or date.</summary>
    internal static RemoteTransaction? Map(JsonElement e, string accountCurrency)
    {
        var denial = e.Str("denialCode");
        if (!string.IsNullOrEmpty(denial) && denial != "0") return null;
        var amountNode = e.Path("amounts").Items().FirstOrDefault();
        var amount = amountNode.ValueKind == JsonValueKind.Object ? amountNode.Dec("totalAmount") : null;
        amount ??= e.Dec("detailedAmount", "totalAmount");
        if (amount is not { } value) return null;
        if (!DateOnly.TryParseExact(e.Str("date") ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return null;
        DateOnly? valueDate = DateOnly.TryParseExact(e.Str("settlementDate") ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var settled)
            ? settled : null;
        var status = e.Str("transactionStatusCode")?.ToUpperInvariant();
        var booked = status is not ("AUTHORIZED" or "PENDING");
        var description = e.Str("description")?.Trim();
        var merchant = e.Str("merchantDetails", "name")?.Trim();
        var name = !string.IsNullOrEmpty(merchant) ? merchant : description;
        var purposeParts = new List<string>();
        if (!string.IsNullOrEmpty(description) && !string.Equals(description, name, StringComparison.Ordinal)) purposeParts.Add(description);
        if (e.Path("detailedAmount") is { } d && d.Str("originalCurrency") is { Length: > 0 } origCur
            && !string.Equals(origCur, accountCurrency, StringComparison.OrdinalIgnoreCase) && d.Dec("originalAmountExchange") is { } orig)
        {
            var rate = d.Dec("exchangeRate") is { } r ? $" (rate {r.ToString(CultureInfo.InvariantCulture)})" : "";
            purposeParts.Add($"{orig.ToString("0.00", CultureInfo.InvariantCulture)} {origCur}{rate}");
        }
        var currency = amountNode.ValueKind == JsonValueKind.Object ? amountNode.Str("currency") : null;
        return new RemoteTransaction(
            value,
            currency ?? e.Str("currencyCode") ?? accountCurrency,
            date,
            valueDate,
            name,
            purposeParts.Count > 0 ? string.Join(" · ", purposeParts) : null,
            booked,
            BankTransactionId: e.Str("id"));
    }

    // ---- statements ----

    /// <summary>Statements are not offered: the endpoint of Openbank's statement downloads is not known yet.</summary>
    public Task<ConnectorStep<IReadOnlyList<RemoteStatement>>> FetchStatementsAsync(
        IReadOnlyList<RemoteAccount> accounts, IReadOnlySet<string> knownIdentifiers, ChallengeAnswer? answer, CancellationToken ct) =>
        Task.FromResult(ConnectorStep.Done<IReadOnlyList<RemoteStatement>>([]));
}
