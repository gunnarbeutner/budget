using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenBudget.Browser;
using OpenBudget.Models;
using OpenBudget.Services;

namespace OpenBudget.Connectors.Sync;

/// <summary>
/// What one sync should do. Statement and refresh accounts are <see cref="BankLoginAccount.Id"/>s: null = every account with
/// statements switched on, respectively every linked account. A sync limited to some accounts leaves the login's
/// <see cref="BankLogin.LastSyncAt"/> alone (the others were not refreshed). A <paramref name="Background"/> run is silent: it
/// never asks the owner anything and stops where a step would need them (see <see cref="ConnectorContext.Silent"/>).
/// </summary>
public sealed record SyncRequest(
    int LoginId, bool Transactions, bool Statements, IReadOnlyCollection<int>? StatementAccounts = null, IReadOnlyCollection<int>? RefreshAccounts = null,
    bool Background = false);

/// <summary>Where the runner reports progress and asks the user for input.</summary>
public interface ISyncSink
{
    void Report(SyncProgress progress);

    /// <summary>Asks the user; null when nobody answered in time (the step then fails).</summary>
    Task<ChallengeAnswer?> AskAsync(ConnectorChallenge challenge, CancellationToken ct);

    /// <summary>A web login is open: show the remote browser of <paramref name="sessionId"/> to the owner until <see cref="HideWebLogin"/>.</summary>
    void ShowWebLogin(ConnectorChallenge challenge, string sessionId, DateTime expiresAt, WebLoginMode mode = WebLoginMode.Interactive)
    {
    }

    void HideWebLogin()
    {
    }
}

/// <summary>The result of one sync; <see cref="NeedsUser"/>: a background run stopped for the owner (<see cref="Error"/> says why).</summary>
public sealed record SyncOutcome(bool Success, string? Error, IReadOnlyCollection<string> AffectedOwnerIds, bool NeedsUser = false);

/// <summary>
/// Runs one sync of one bank login: login (with challenges), list accounts, refresh linked accounts,
/// fetch statements, log out and persist the session. Uses an unrestricted context (a sync runs in
/// the background, outside any circuit) and therefore re-checks that every account it writes to
/// belongs to the login's owner.
/// </summary>
public sealed class BankSyncRunner
{
    public const string CredentialsPurpose = "bank-login-credentials";
    public const string SessionPurpose = "bank-login-session";

    private readonly SystemDbContextFactory _system;
    private readonly ConnectorRegistry _registry;
    private readonly SecretsProtector _secrets;
    private readonly BankTransactionStore _transactions;
    private readonly BankStatementStore _statements;
    private readonly TimeProvider _clock;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger<BankSyncRunner> _logger;
    private readonly Func<BankHttpClient> _httpFactory;
    private readonly IWebLoginService? _webLogins;
    private readonly OpenBudget.Connectors.Receipts.ReceiptStore _receipts;
    private readonly OpenBudget.Assist.ISyncCategorizer? _categorizer;
    private readonly BankSyncOptions _options;
    private readonly OpenBudget.Payments.InvoiceStore? _invoices;

    /// <summary>The login-wide state a challenge may need: whose browser to open and which cookie jar to fill.</summary>
    private sealed record SyncContext(string OwnerUserId, BankHttpClient Http)
    {
        /// <summary>A background run (nothing is asked, nothing shown).</summary>
        public bool Silent { get; init; }

        /// <summary>The login's long-lived browser profile its web logins run in (see <see cref="BrowserProfileStore"/>).</summary>
        public string? BrowserProfile { get; init; }

        /// <summary>How a web login may run in a background run (null: it is not tried at all).</summary>
        public WebLoginUnattended? Unattended { get; set; }

        public bool CookiesChanged { get; set; }

        /// <summary>The owner was asked for a TAN, an approval or a code during this sync.</summary>
        public bool TanAsked { get; set; }

        public string? UserAgent { get; set; }

        public void ApplyWebLoginResult(WebLoginSpec spec, WebLoginResult result)
        {
            if (result.Success || result.HasCookieSnapshot)
            {
                Http.ReplaceCookies(spec, result.Cookies);
                CookiesChanged = true;
            }
            if (result.UserAgent is { Length: > 0 } userAgent)
            {
                Http.UseUserAgent(userAgent);
                UserAgent = userAgent;
            }
        }

        private readonly List<KeptBrowser> _browsers = [];

        /// <summary>Holds a browser kept after a web login until <see cref="CloseBrowsersAsync"/>.</summary>
        public void Keep(KeptBrowser browser, WebLoginSpec spec)
        {
            browser.SetCookieSink(cookies =>
            {
                Http.ReplaceCookies(spec, cookies.Where(spec.Matches));
                CookiesChanged = true;
            });
            lock (_browsers) _browsers.Add(browser);
        }

        /// <summary>Closes every kept browser: the step that signed in with it is over.</summary>
        public async Task CloseBrowsersAsync()
        {
            List<KeptBrowser> all;
            lock (_browsers)
            {
                all = [.. _browsers];
                _browsers.Clear();
            }
            foreach (var b in all) await b.DisposeAsync();
        }
    }

    /// <summary>Test seam: <paramref name="httpFactory"/> creates the per-sync HTTP client (default: a real one).</summary>
    public BankSyncRunner(
        SystemDbContextFactory system, ConnectorRegistry registry, SecretsProtector secrets,
        BankTransactionStore transactions, BankStatementStore statements, TimeProvider clock, ILoggerFactory loggers,
        Func<BankHttpClient>? httpFactory = null, IWebLoginService? webLogins = null,
        OpenBudget.Connectors.Receipts.ReceiptStore? receipts = null, OpenBudget.Assist.ISyncCategorizer? categorizer = null,
        BankSyncOptions? options = null, OpenBudget.Payments.InvoiceStore? invoices = null)
    {
        _invoices = invoices;
        _options = options ?? new BankSyncOptions();
        _receipts = receipts ?? new OpenBudget.Connectors.Receipts.ReceiptStore();
        _categorizer = categorizer;
        _webLogins = webLogins;
        _httpFactory = httpFactory ?? (() => new BankHttpClient());
        _system = system;
        _registry = registry;
        _secrets = secrets;
        _transactions = transactions;
        _statements = statements;
        _clock = clock;
        _loggers = loggers;
        _logger = loggers.CreateLogger<BankSyncRunner>();
    }

    public static string EncodeCredentials(SecretsProtector secrets, string username, string secret, IReadOnlyDictionary<string, string>? extra = null) =>
        secrets.Encrypt(JsonSerializer.Serialize(new CredentialsDto(username, secret,
            extra is { Count: > 0 } ? new Dictionary<string, string>(extra, StringComparer.Ordinal) : null)), CredentialsPurpose);

    public static ConnectorCredentials? DecodeCredentials(SecretsProtector secrets, string? payload)
    {
        if (!secrets.TryDecrypt(payload, CredentialsPurpose, out var json)) return null;
        try
        {
            var dto = JsonSerializer.Deserialize<CredentialsDto>(json);
            return dto == null ? null : new ConnectorCredentials(dto.Username, dto.Secret, dto.Extra);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record CredentialsDto(
        string Username, string Secret,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? Extra = null);

    public async Task<SyncOutcome> RunAsync(SyncRequest request, ISyncSink sink, CancellationToken ct)
    {
        var affected = new HashSet<string>(StringComparer.Ordinal);
        await using var db = await _system.CreateDbContextAsync(ct);
        var login = await db.BankLogins.Include(l => l.Accounts).FirstOrDefaultAsync(l => l.Id == request.LoginId, ct);
        if (login == null) return new SyncOutcome(false, "Bank login not found.", affected);

        var errors = new List<string>();
        var attempted = _clock.GetUtcNow().UtcDateTime;
        ConnectorSession? stored = null;
        bool loggedIn = false;
        bool credentialsInvalid = false;
        IBankConnector? connector = null;
        using var http = _httpFactory();
        var context = new SyncContext(login.OwnerUserId, http) { Silent = request.Background, BrowserProfile = BrowserProfileStore.ForLogin(login.Id) };
        string? needsUser = null;
        string? blz = null;
        var capability = SilentCapability.None;

        try
        {
            if (!_secrets.IsConfigured) throw new ConnectorException("The secrets key is not configured.");
            var credentials = DecodeCredentials(_secrets, login.EncryptedCredentials);
            if (credentials == null)
            {
                credentialsInvalid = true;
                throw new ConnectorException("The stored credentials cannot be read (the secrets key changed?). Please re-enter them.");
            }
            var registration = _registry.Find(login.ConnectorType)
                ?? throw new ConnectorException($"The connector '{login.ConnectorType}' is not available.");
            blz = registration.FinTsBlz;
            capability = registration.SilentCapabilityFor(credentials);
            if (request.Background)
            {
                if (capability == SilentCapability.None) throw new SilentAbortException("This bank cannot be synced in the background.");
                context.Unattended = capability == SilentCapability.Full && registration.SilentWebSignIn
                    ? WebLoginUnattended.SignIn
                    : WebLoginUnattended.ResumeOnly;
            }

            if (_secrets.TryDecrypt(login.EncryptedSession, SessionPurpose, out var sessionJson))
            {
                try { stored = JsonSerializer.Deserialize<ConnectorSession>(sessionJson); }
                catch (JsonException) { stored = null; }
            }
            if (stored != null) http.ImportCookies(stored.Cookies);
            if (stored?.UserAgent is { Length: > 0 } userAgent)
            {
                http.UseUserAgent(userAgent);
                context.UserAgent = userAgent;
            }

            connector = registration.Create(new ConnectorContext(http, _clock, _loggers.CreateLogger(registration.ConnectorType))
            {
                Progress = detail => sink.Report(new SyncProgress(SyncStage.Connector, Detail: detail)),
                Silent = request.Background,
#pragma warning disable CA2025 // the connector only calls it during this sync, while the client is alive
                SaveSession = (session, token) => SaveSessionNowAsync(login.Id, session, http, token),
#pragma warning restore CA2025
            });

            sink.Report(new SyncProgress(SyncStage.LoggingIn));
            var loginStep = await DriveAsync(a => connector.LoginAsync(credentials, stored, a, ct), sink, context, ct);
            if (loginStep.Status == StepStatus.NeedsUser) throw new SilentAbortException(loginStep.FailureReason ?? DefaultNeedsUser);
            if (loginStep.Status != StepStatus.Done)
            {
                credentialsInvalid = loginStep.CredentialsRejected;
                throw new ConnectorException(loginStep.FailureReason ?? "Login failed.");
            }
            loggedIn = true;

            if (connector is ISyncHistoryConsumer historyConsumer)
                historyConsumer.UseSyncHistory(await SyncHistoryAsync(db, login, login.ConnectorType, historyConsumer.HistoryOverlapDays, ct));

            sink.Report(new SyncProgress(SyncStage.ListingAccounts));
            var remoteAccounts = await connector.ListAccountsAsync(ct);
            _logger.LogInformation("Bank login {LoginId}: the bank lists {Count} accounts.", login.Id, remoteAccounts.Count);
            var vanished = UpsertAccounts(login, remoteAccounts);
            foreach (var link in vanished)
            {
                // a linked account the bank stopped listing: say so instead of silently skipping it
                _logger.LogWarning("Bank login {LoginId}: the linked account {LinkId} is no longer listed by the bank.", login.Id, link.Id);
                await RecordAccountErrorAsync(db, link, "The bank no longer lists this account.", errors, ct);
            }
            await db.SaveChangesAsync(ct);

            if (request.Transactions)
            {
                bool matchReceipts;
                try { matchReceipts = await FetchAsync(db, login, registration, connector, remoteAccounts, request, sink, context, errors, affected, ct); }
                finally { await context.CloseBrowsersAsync(); }
                if (matchReceipts) await MatchReceiptsAsync(db, login, sink, ct);
                // Before the suggestions: a booking paired as a transfer needs no category.
                try { await TransferPairing.PairAsync(db, login.OwnerUserId, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Bank login {LoginId}: pairing transfers failed.", login.Id);
                }
                // After the rules (applied as the bookings were stored) and the receipts: suggestions for what is left.
                if (_categorizer != null) await _categorizer.CategorizeAsync(login.OwnerUserId, ct);
                try { await AddReceiptPartnersAsync(db, login.OwnerUserId, affected, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // the data is stored; only other users' open pages miss the change
                    _logger.LogError(ex, "Bank login {LoginId}: finding the receipts' other owners failed.", login.Id);
                }
            }
            if (request.Statements && !(request.Background && !registration.Background.Statements))
                await FetchStatementsAsync(db, login, connector, remoteAccounts, request, sink, context, errors, affected, ct);
            if (connector is IWebScheduledSource webScheduled)
                await StoreWebScheduledAsync(db, login, webScheduled, affected, ct);
        }
        catch (SilentAbortException ex)
        {
            _logger.LogInformation(ex, "Background sync of bank login {LoginId} stopped: it needs the owner ({Reason}).", login.Id, ex.Message);
            needsUser = ex.Message;
        }
        catch (ConnectorException ex)
        {
            _logger.LogWarning(ex, "Sync of bank login {LoginId} failed: {Error}", login.Id, ex.Message);
            errors.Add(ex.Message);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation(ex, "Sync of bank login {LoginId} was cancelled.", login.Id);
            errors.Add(CancelledMessage);
        }
        catch (Exception ex)
        {
            // Never echo exception text to the user: it could carry bank responses. Details go to the log (no secrets there either).
            _logger.LogError(ex, "Sync of bank login {LoginId} failed unexpectedly.", login.Id);
            errors.Add("Unexpected error while syncing; see the server log.");
        }
        finally
        {
            await context.CloseBrowsersAsync();
            ConnectorSession? finalSession = null;
            if (needsUser != null)
            {
                // the session from before stays, unless the connector has something to remember (FinTS: the bank wanted a TAN)
                finalSession = (connector as IBackgroundRunInfo)?.SessionAfterStop;
                finalSession?.UserAgent ??= stored?.UserAgent;
            }
            else if (connector != null && loggedIn)
            {
                try { finalSession = await connector.LogoutAsync(CancellationToken.None); }
                catch (Exception ex) { _logger.LogWarning(ex, "Logout of bank login {LoginId} failed.", login.Id); }
            }
            if (needsUser == null)
            {
                finalSession ??= context.CookiesChanged ? stored ?? new ConnectorSession() : null;
                finalSession?.UserAgent = context.UserAgent;
            }
            var info = connector as IBackgroundRunInfo;
            await FinishAsync(db, login, request, finalSession, http, errors, credentialsInvalid, loggedIn, attempted, needsUser,
                info?.ScaCompleted == true, context.TanAsked, capability != SilentCapability.None);
            await LogRunAsync(db, login, request, attempted, errors, needsUser, info?.FinTsCodes, blz);
        }

        // New bookings and orders may pay open invoices.
        if (_invoices != null && request.Transactions && needsUser == null)
        {
            try { await _invoices.MatchOpenAsync(CancellationToken.None); }
            catch (Exception ex) { _logger.LogWarning(ex, "Invoices could not be matched after the sync of bank login {LoginId}.", login.Id); }
        }

        if (needsUser != null)
            return new SyncOutcome(false, needsUser, affected, NeedsUser: true);
        if (errors.Count == 0) _logger.LogInformation("Sync of bank login {LoginId} finished.", login.Id);
        else _logger.LogWarning("Sync of bank login {LoginId} finished with errors: {Errors}", login.Id, string.Join(" ", errors));
        return new SyncOutcome(errors.Count == 0, errors.Count == 0 ? null : string.Join(" ", errors), affected);
    }

    /// <summary>Writes a connector's session to its login right away, in a write of its own (see <see cref="ConnectorContext.SaveSession"/>).</summary>
    private async Task SaveSessionNowAsync(int loginId, ConnectorSession session, BankHttpClient http, CancellationToken ct)
    {
        if (!_secrets.IsConfigured) return;
        session.Cookies = http.ExportCookies().ToList();
        var encrypted = _secrets.Encrypt(JsonSerializer.Serialize(session), SessionPurpose);
        await using var db = await _system.CreateDbContextAsync(ct);
        await db.BankLogins.Where(l => l.Id == loginId).ExecuteUpdateAsync(s => s.SetProperty(l => l.EncryptedSession, encrypted), ct);
    }

    /// <summary>The background-run backoff after <paramref name="failures"/> failed runs in a row: 1 h, 2 h, 4 h ... at most 24 h.</summary>
    public static TimeSpan BackgroundBackoff(int failures) =>
        TimeSpan.FromHours(Math.Min(24, Math.Pow(2, Math.Max(0, failures - 1))));

    /// <summary>Entries kept per login in the sync log.</summary>
    internal const int RunLogSize = 100;

    /// <summary>Logs background runs, and every run that opened a FinTS dialog (its SCA codes are the evidence for the per-bank setting).</summary>
    private async Task LogRunAsync(
        BudgetDbContext db, BankLogin login, SyncRequest request, DateTime started, List<string> errors, string? needsUser, string? finTsCodes, string? blz)
    {
        if (!request.Background && finTsCodes == null) return;
        try
        {
            db.BackgroundSyncRuns.Add(new BackgroundSyncRun
            {
                BankLoginId = login.Id,
                OwnerUserId = login.OwnerUserId,
                Background = request.Background,
                StartedAt = started,
                FinishedAt = _clock.GetUtcNow().UtcDateTime,
                Result = needsUser != null ? SyncRunResult.NeedsUser : errors.Count == 0 ? SyncRunResult.Done : SyncRunResult.Failed,
                Reason = needsUser ?? (errors.Count == 0 ? null : Truncate(string.Join(" ", errors), 500)),
                FinTsCodes = finTsCodes == null ? null : Truncate(finTsCodes, 200),
                Blz = finTsCodes == null ? null : blz,
            });
            await db.SaveChangesAsync(CancellationToken.None);
            var old = await db.BackgroundSyncRuns.Where(r => r.BankLoginId == login.Id)
                .OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id).Skip(RunLogSize).Select(r => r.Id).ToListAsync(CancellationToken.None);
            if (old.Count > 0) await db.BackgroundSyncRuns.Where(r => old.Contains(r.Id)).ExecuteDeleteAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not log the sync of bank login {LoginId}.", login.Id);
        }
    }

    private async Task FinishAsync(
        BudgetDbContext db, BankLogin login, SyncRequest request, ConnectorSession? session, BankHttpClient http,
        List<string> errors, bool credentialsInvalid, bool loggedIn, DateTime attempted, string? needsUser, bool scaCompleted,
        bool tanAsked, bool backgroundCapable)
    {
        try
        {
            if (session != null && _secrets.IsConfigured)
            {
                // after a stop the jar may hold half-done sign-in cookies: the stored ones stay
                if (needsUser == null) session.Cookies = http.ExportCookies().ToList();
                login.EncryptedSession = _secrets.Encrypt(JsonSerializer.Serialize(session), SessionPurpose);
            }
            var now = _clock.GetUtcNow().UtcDateTime;
            if (needsUser != null)
            {
                // the login waits for a manual sync; its schedule and last result stay as they were
                login.NeedsManualSync = Truncate(needsUser, 500);
                login.NeedsManualSince ??= now;
                BackgroundDefaults.Record(login, BackgroundDefaults.SyncResult.StoppedForOwner, backgroundCapable, _options.AutoBackgroundAfter);
                await db.SaveChangesAsync(CancellationToken.None);
                return;
            }
            if (request.Background)
            {
                if (errors.Count == 0)
                {
                    // one account's refresh doesn't put off the others'
                    if (request.RefreshAccounts == null) login.LastBackgroundSyncAt = now;
                    login.BackgroundFailures = 0;
                    login.NextBackgroundAttemptAt = null;
                }
                else
                {
                    login.BackgroundFailures++;
                    login.NextBackgroundAttemptAt = now + BackgroundBackoff(login.BackgroundFailures);
                }
                // a rejected password is never retried in the background
                if (credentialsInvalid) login.BackgroundEnabled = false;
            }
            else if (errors.Count == 0 || scaCompleted)
            {
                // the owner was there: whatever a background run stopped at is done
                login.NeedsManualSync = null;
                login.NeedsManualSince = null;
                login.BackgroundFailures = 0;
                login.NextBackgroundAttemptAt = null;
            }
            if (request.Transactions && request.RefreshAccounts == null) login.LastSyncAt = attempted;
            // A run that only fetched statements leaves a transaction error in place, but not a mere interruption.
            if (request.Transactions || errors.Count > 0 || login.LastError == CancelledMessage)
                login.LastError = errors.Count == 0 ? null : Truncate(string.Join(" ", errors), 1000);
            // A sign-in the bank accepted disproves an earlier rejection (a bank alert misread as "wrong PIN"), so the
            // warning goes and the automatic rule may switch background syncs on again.
            if (credentialsInvalid) login.CredentialsInvalid = true;
            else if (loggedIn) login.CredentialsInvalid = false;
            var result = tanAsked || scaCompleted ? BackgroundDefaults.SyncResult.AskedTan
                : errors.Count == 0 ? BackgroundDefaults.SyncResult.Clean
                : BackgroundDefaults.SyncResult.Failed;
            BackgroundDefaults.Record(login, result, backgroundCapable, _options.AutoBackgroundAfter);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not record the result of the sync of bank login {LoginId}.", login.Id);
        }
    }

    private const string DefaultNeedsUser = "The bank wants something from you; sync it once yourself.";

    internal const string CancelledMessage = "The sync was cancelled.";

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

    private async Task<ConnectorStep<T>> DriveAsync<T>(
        Func<ChallengeAnswer?, Task<ConnectorStep<T>>> call, ISyncSink sink, SyncContext context, CancellationToken ct)
    {
        ChallengeAnswer? answer = null;
        while (true)
        {
            var step = await call(answer);
            if (step.Status != StepStatus.Challenge) return step;
            if (context.Silent)
            {
                // nobody is there to answer: nothing is shown or asked, only a stored session may be reused
                if (step.Challenge!.Kind != ChallengeKind.WebLogin || context.Unattended == null)
                    return ConnectorStep.NeedsUser<T>(ConnectorStep.SilentReason(step.Challenge));
                var (silentAnswer, silentRejected, silentStop) = await RunUnattendedWebLoginAsync(step.Challenge, context, ct);
                if (silentRejected != null) return ConnectorStep.Fail<T>(silentRejected, credentialsRejected: true);
                if (silentStop != null) return ConnectorStep.NeedsUser<T>(silentStop);
                answer = silentAnswer;
                continue;
            }
            if (step.Challenge!.Kind == ChallengeKind.WebLogin)
            {
                var (webAnswer, rejected) = await RunWebLoginAsync(step.Challenge, sink, context, ct);
                if (rejected != null) return ConnectorStep.Fail<T>(rejected, credentialsRejected: true);
                answer = webAnswer;
            }
            else
            {
                context.TanAsked = true;
                answer = await sink.AskAsync(step.Challenge, ct);
            }
            if (answer == null) return ConnectorStep.Fail<T>("No answer was given in time; the request expired.");
        }
    }

    /// <summary>
    /// Lets the owner sign in on the bank's page in an isolated browser that starts with this login's stored cookies
    /// (so "remember this device" cookies can spare the 2FA) and hands every cookie of the connector's domains back
    /// into the login's jar. The browser is destroyed afterwards; the jar (stored encrypted) is the only copy. A spec with
    /// <see cref="WebLoginSpec.KeepBrowser"/> keeps it signed in for the connector (<see cref="ChallengeAnswer.Browser"/>)
    /// until the current refresh or statements step ends (or the sync does), never watchable by anyone.
    /// </summary>
    /// <returns>The answer, or (null, message) when the bank's page rejected the stored credentials.</returns>
    private async Task<(ChallengeAnswer? Answer, string? Rejected)> RunWebLoginAsync(ConnectorChallenge challenge, ISyncSink sink, SyncContext context, CancellationToken ct)
    {
        var spec = challenge.WebLoginSpec!;
        // a spec that reports failures lets the connector carry on without its web part
        (ChallengeAnswer?, string?) Failed(string message) =>
            spec.ReportFailure ? (new ChallengeAnswer(challenge, null) { Failure = message }, null) : throw new ConnectorException(message);
        if (_webLogins is not { IsAvailable: true })
            return Failed(BrowserService.NotConfiguredMessage);
        WebLoginSession session;
        var attached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ChallengeAnswer?> AskForCodeAsync(ConnectorChallenge code, CancellationToken token)
        {
            await attached.Task.WaitAsync(token);
            sink.HideWebLogin();
            context.TanAsked = true;
            return await sink.AskAsync(code, token);
        }
        try
        {
            session = await _webLogins.StartAsync(context.OwnerUserId, spec, context.Http.ExportCookies(), ct, AskForCodeAsync, profile: context.BrowserProfile);
        }
        catch (BrowserActionException ex)
        {
            if (spec.ReportFailure) return Failed(ex.Message);
            throw new ConnectorException(ex.Message, ex);
        }
        await using (session)
        {
            // a stored authenticator secret answers the security check: a hidden wait is the sign-in running, not an app approval
            WebLoginMode Shown(WebLoginMode mode) =>
                mode == WebLoginMode.Waiting && session.AnswersCheckItself ? WebLoginMode.Starting : mode;
            void OnMode(WebLoginMode mode) => sink.ShowWebLogin(challenge, session.Id, session.ExpiresAt, Shown(mode));
            session.ModeChanged += OnMode;
            sink.ShowWebLogin(challenge, session.Id, session.ExpiresAt, Shown(session.Mode));
            attached.TrySetResult();
            try
            {
                WebLoginResult result;
                try { result = await session.Completion.WaitAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Wait for the interrupted login to snapshot its cookies before destroying the browser.
                    await session.CancelAsync();
                    result = await session.Completion;
                    context.ApplyWebLoginResult(spec, result);
                    throw;
                }
                context.ApplyWebLoginResult(spec, result);
                if (!result.Success)
                {
                    if (result.CredentialsRejected) return (null, result.Error ?? "The bank rejected the credentials.");
                    return Failed(result.Error ?? "The web login failed.");
                }
                // a kept browser belongs to the sync from here on; disposing the login leaves it open
                if (session.TakeBrowser() is { } kept)
                {
                    context.Keep(kept, spec);
                    return (new ChallengeAnswer(challenge, null) { Browser = kept, CallbackUrl = result.CapturedUrl }, null);
                }
                return (new ChallengeAnswer(challenge, null) { CallbackUrl = result.CapturedUrl }, null);
            }
            finally
            {
                session.ModeChanged -= OnMode;
                sink.HideWebLogin();
            }
        }
    }

    /// <summary>
    /// A web login in a background run: in a browser nobody sees, reusing the stored session (and, where allowed, the
    /// stored credentials and TOTP secret). Anything the page wants beyond that stops it.
    /// </summary>
    /// <returns>The answer; or the bank's rejection of the credentials; or why it stopped for the owner.</returns>
    private async Task<(ChallengeAnswer? Answer, string? Rejected, string? Stop)> RunUnattendedWebLoginAsync(
        ConnectorChallenge challenge, SyncContext context, CancellationToken ct)
    {
        var spec = challenge.WebLoginSpec!;
        var mode = context.Unattended!.Value;
        const string expired = "The stored session has expired; sync it once yourself.";
        if (mode == WebLoginUnattended.ResumeOnly && spec.ResumeUrl == null) return (null, null, expired);
        if (_webLogins is not { IsAvailable: true }) return (null, null, BrowserService.NotConfiguredMessage);
        WebLoginSession session;
        try
        {
            session = await _webLogins.StartAsync(context.OwnerUserId, spec, context.Http.ExportCookies(), ct, askForCode: null, unattended: mode, profile: context.BrowserProfile);
        }
        catch (BrowserActionException ex)
        {
            return (null, null, ex.Message);
        }
        await using (session)
        {
            var result = await session.Completion.WaitAsync(ct);
            if (result.Success) context.ApplyWebLoginResult(spec, result);
            if (result.CredentialsRejected) return (null, result.Error ?? "The bank rejected the credentials.", null);
            if (!result.Success) return (null, null, result.NeedsUser ? result.Error ?? expired : result.Error ?? "The web login failed.");
            if (session.TakeBrowser() is { } kept)
            {
                context.Keep(kept, spec);
                return (new ChallengeAnswer(challenge, null) { Browser = kept, CallbackUrl = result.CapturedUrl }, null, null);
            }
            return (new ChallengeAnswer(challenge, null) { CallbackUrl = result.CapturedUrl }, null, null);
        }
    }

    /// <summary>Updates the login's accounts; returns the linked, previously open ones the bank no longer lists.</summary>
    private static List<BankLoginAccount> UpsertAccounts(BankLogin login, IReadOnlyList<RemoteAccount> remote)
    {
        var vanished = new List<BankLoginAccount>();
        foreach (var r in remote)
        {
            var row = login.Accounts.FirstOrDefault(a => string.Equals(a.RemoteId, r.RemoteId, StringComparison.Ordinal));
            if (row == null)
            {
                row = new BankLoginAccount { BankLoginId = login.Id, RemoteId = r.RemoteId };
                login.Accounts.Add(row);
            }
            row.Name = r.Name;
            row.Type = r.Type;
            row.Iban = r.Iban;
            row.Currency = r.Currency;
            row.Closed = false;
        }
        foreach (var gone in login.Accounts.Where(a => remote.All(r => !string.Equals(r.RemoteId, a.RemoteId, StringComparison.Ordinal))))
        {
            if (gone.LinkedAccountId != null && !gone.Closed) vanished.Add(gone);
            gone.Closed = true;
            gone.StatementsEnabled = false;
        }
        return vanished;
    }

    /// <summary>Stores the standing orders the connector read from the web banking in this run, for the linked accounts it read them for.</summary>
    private async Task StoreWebScheduledAsync(BudgetDbContext db, BankLogin login, IWebScheduledSource source, HashSet<string> affected, CancellationToken ct)
    {
        if (source.WebScheduled.Count == 0) return;
        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var link in login.Accounts.Where(a => a.LinkedAccountId != null && !a.Closed))
        {
            if (!source.WebScheduled.TryGetValue(link.RemoteId, out var plans)) continue;
            var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == link.LinkedAccountId, ct);
            if (account == null || account.OwnerUserId != login.OwnerUserId) continue;
            await ScheduledPaymentStore.ApplyWebAsync(db, account, plans, now, ct);
            _logger.LogInformation("Bank login {LoginId}: account link {LinkId}: {Count} order(s) from the web banking.", login.Id, link.Id, plans.Count);
            affected.Add(account.OwnerUserId);
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The transaction phase of a sync, by what the connector delivers: bookings of its accounts, an online shop's orders
    /// or a shop's receipts. Returns whether the owner's open receipts are matched afterwards (an order source matches its
    /// charges while storing them).
    /// </summary>
    private async Task<bool> FetchAsync(
        BudgetDbContext db, BankLogin login, ConnectorRegistration registration, IBankConnector connector, IReadOnlyList<RemoteAccount> remote,
        SyncRequest request, ISyncSink sink, SyncContext context, List<string> errors, HashSet<string> affected, CancellationToken ct)
    {
        switch (registration.Kind)
        {
            case SourceKind.Orders:
                var orders = connector as IOrderSource ?? throw new ConnectorException("The connector does not read orders.");
                await FetchOrdersAsync(db, login, orders, registration.Orders!.Store, sink, context, affected, ct);
                return false;
            case SourceKind.Receipts:
                var receipts = connector as IReceiptSource ?? throw new ConnectorException("The connector does not read receipts.");
                await FetchReceiptsAsync(db, login, receipts, registration.ReceiptShop!, sink, context, affected, ct);
                return true;
            default:
                await RefreshAccountsAsync(db, login, connector, registration.Background, remote, request, sink, context, errors, affected, ct);
                return true;
        }
    }

    /// <summary>Matches the owner's open receipts: new bookings or receipts may be the ones the others were waiting for.</summary>
    private async Task MatchReceiptsAsync(BudgetDbContext db, BankLogin login, ISyncSink sink, CancellationToken ct)
    {
        sink.Report(new SyncProgress(SyncStage.MatchingReceipts));
        try
        {
            await _receipts.MatchAsync(db, login.OwnerUserId, ct, s => sink.Report(new SyncProgress(SyncStage.MatchingReceipts, Detail: s)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Bank login {LoginId}: matching receipts failed.", login.Id);
        }
    }

    private async Task RefreshAccountsAsync(
        BudgetDbContext db, BankLogin login, IBankConnector connector, BackgroundCapabilities background, IReadOnlyList<RemoteAccount> remote, SyncRequest request,
        ISyncSink sink, SyncContext context, List<string> errors, HashSet<string> affected, CancellationToken ct)
    {
        var links = login.Accounts
            .Where(a => a.LinkedAccountId != null && !a.Closed && (request.RefreshAccounts == null || request.RefreshAccounts.Contains(a.Id)))
            .Where(a => !request.Background
                || background.Refreshes(connector, remote.First(r => string.Equals(r.RemoteId, a.RemoteId, StringComparison.Ordinal))))
            .ToList();
        _logger.LogInformation("Bank login {LoginId}: refreshing {Count} linked accounts.", login.Id, links.Count);
        foreach (var link in links)
        {
            var remoteAccount = remote.First(r => string.Equals(r.RemoteId, link.RemoteId, StringComparison.Ordinal));
            sink.Report(new SyncProgress(SyncStage.Refreshing, Detail: link.Name));
            try
            {
                var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == link.LinkedAccountId, ct);
                var ownerOk = account != null && account.OwnerUserId == login.OwnerUserId;
                if (account == null || !ownerOk || !string.Equals(account.Provider, login.ConnectorType, StringComparison.Ordinal))
                    throw new ConnectorException("The linked account is no longer available for this login.");

                await AccountDefaults.ApplyRoleAsync(db, account, _registry.Find(login.ConnectorType)?.RoleFor(link.Type) ?? Models.AccountRole.None, ct);
                var since = await ComputeSinceAsync(db, link, account, ct);
                var step = await DriveAsync(a => connector.RefreshAsync(remoteAccount, since, a, ct), sink, context, ct);
                if (step.Status == StepStatus.NeedsUser) throw new SilentAbortException(step.FailureReason ?? DefaultNeedsUser);
                if (step.Status != StepStatus.Done) throw new ConnectorException(step.FailureReason ?? "Refresh failed.");

                var now = _clock.GetUtcNow().UtcDateTime;
                _logger.LogInformation("Bank login {LoginId}: account link {LinkId} returned {Count} transactions.", login.Id, link.Id, step.Value!.Transactions.Count);
                // The first sync of an account brings its history: nothing of it is "new".
                var firstSync = link.LastSuccessAt == null;
                if (link.SyncFloorUtc == null && firstSync)
                    link.SyncFloorUtc = since is { } s ? s.ToDateTime(TimeOnly.MinValue) : null;
                await _transactions.ApplyAsync(db, account.Id, step.Value, since, now, ct, markNew: !firstSync);
                await DepotHistoryStore.RecordAsync(db, account, step.Value, DateOnly.FromDateTime(_clock.GetLocalNow().DateTime), ct);
                await ScheduledPaymentStore.ApplyAsync(db, account, step.Value, now, ct);
                link.ScheduledError = step.Value.ScheduledError is { } scheduledError ? Truncate(scheduledError, 1000) : null;
                if (link.ScheduledError != null)
                    _logger.LogWarning("Bank login {LoginId}: account link {LinkId}: standing orders not read: {Error}", login.Id, link.Id, link.ScheduledError);
                link.LastSuccessAt = now;
                link.LastError = null;
                affected.Add(account.OwnerUserId);
            }
            catch (ConnectorException ex)
            {
                _logger.LogWarning(ex, "Refreshing account link {LinkId} of bank login {LoginId} failed: {Error}", link.Id, login.Id, ex.Message);
                await RecordAccountErrorAsync(db, link, ex.Message, errors, ct);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or SilentAbortException))
            {
                _logger.LogError(ex, "Refreshing account link {LinkId} of bank login {LoginId} failed.", link.Id, login.Id);
                await RecordAccountErrorAsync(db, link, "Unexpected error; see the server log.", errors, ct);
            }
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Adds the users on the other side of the owner's receipt links: owners of bookings the owner's receipts are
    /// linked to (accounts shared for editing), and owners of receipts linked to the owner's bookings. Their open pages
    /// show the change too.
    /// </summary>
    private static async Task AddReceiptPartnersAsync(BudgetDbContext db, string owner, HashSet<string> affected, CancellationToken ct)
    {
        var bookingOwners = await db.ReceiptInvoices.AsNoTracking().Where(r => r.OwnerUserId == owner && r.TransactionId != null)
            .Join(db.Transactions.AsNoTracking(), r => r.TransactionId, t => (long?)t.Id, (r, t) => t.OwnerUserId)
            .Where(o => o != owner).Distinct().ToListAsync(ct);
        var receiptOwners = await db.ReceiptInvoices.AsNoTracking().Where(r => r.OwnerUserId != owner && r.TransactionId != null)
            .Join(db.Transactions.AsNoTracking().Where(t => t.OwnerUserId == owner), r => r.TransactionId, t => (long?)t.Id, (r, t) => r.OwnerUserId)
            .Distinct().ToListAsync(ct);
        affected.UnionWith(bookingOwners);
        affected.UnionWith(receiptOwners);
    }

    /// <summary>An order source: reads charges and new orders, stores them, lists the instruments and matches the charges.</summary>
    private async Task FetchOrdersAsync(
        BudgetDbContext db, BankLogin login, IOrderSource source, IOrderStore store, ISyncSink sink, SyncContext context, HashSet<string> affected, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        var since = await store.SinceAsync(db, login, today, OrderHistoryYears, ct);
        var known = await store.KnownOrdersAsync(db, login.Id, ct);
        var unread = await store.UnreadOrdersAsync(db, login.Id, ct);
        var step = await DriveAsync(a => source.FetchOrdersAsync(since, known, unread, a, ct), sink, context, ct);
        if (step.Status == StepStatus.NeedsUser) throw new SilentAbortException(step.FailureReason ?? DefaultNeedsUser);
        if (step.Status != StepStatus.Done) throw new ConnectorException(step.FailureReason ?? "Reading the orders failed.");
        var result = step.Value!;
        // The read reached the requested day (or the start of the shop's list): the history is complete. Until then the
        // card shows how far back the last read got.
        if (result.CoveredFrom <= since) login.OrderHistoryCompleteAt ??= _clock.GetUtcNow().UtcDateTime;
        login.OrderHistoryReadBackTo = login.OrderHistoryCompleteAt == null ? result.CoveredFrom : null;
        UpsertAccounts(login, result.Instruments);
        await db.SaveChangesAsync(ct);
        sink.Report(new SyncProgress(SyncStage.MatchingOrders));
        await store.ApplyAsync(db, login, result, _clock.GetUtcNow().UtcDateTime, _receipts, ct, s => sink.Report(new SyncProgress(SyncStage.MatchingOrders, Detail: s)));
        _logger.LogInformation("Bank login {LoginId}: {Charges} charges and {Orders} order details stored.", login.Id, result.Charges.Count, result.Orders.Count);
        affected.Add(login.OwnerUserId);
    }

    /// <summary>
    /// A receipt source: reads the receipts not stored yet and stores them under <paramref name="shop"/> with the owner's
    /// other receipts; the sync then matches (and splits) them like those (see <see cref="OpenBudget.Connectors.Receipts.ReceiptStore"/>).
    /// </summary>
    private async Task FetchReceiptsAsync(
        BudgetDbContext db, BankLogin login, IReceiptSource source, string shop, ISyncSink sink, SyncContext context, HashSet<string> affected, CancellationToken ct)
    {
        var stored = db.ReceiptInvoices.AsNoTracking().Where(r => r.OwnerUserId == login.OwnerUserId && r.Shop == shop);
        var known = (await stored.Select(r => r.InvoiceNumber).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        // Every sync walks the source's whole list (a few pages) and reads the details of the receipts not stored yet, so
        // receipts that turn up late or lie further back are found too.
        var since = DateOnly.MinValue;
        var step = await DriveAsync(a => source.FetchReceiptsAsync(since, known, a, ct), sink, context, ct);
        if (step.Status == StepStatus.NeedsUser) throw new SilentAbortException(step.FailureReason ?? DefaultNeedsUser);
        if (step.Status != StepStatus.Done) throw new ConnectorException(step.FailureReason ?? "Reading the receipts failed.");
        var now = _clock.GetUtcNow().UtcDateTime;
        var added = 0;
        foreach (var r in step.Value!)
            if (await OpenBudget.Connectors.Receipts.ReceiptStore.AddAsync(db, login.OwnerUserId, shop, r.Receipt, null, now, ct, r.Store)) added++;
        _logger.LogInformation("Bank login {LoginId}: {Count} new receipts stored.", login.Id, added);
        affected.Add(login.OwnerUserId);
    }

    /// <summary>How far back the first sync of an order source reads.</summary>
    public int OrderHistoryYears { get; init; } = 10;

    /// <summary>The login's linked accounts as a <see cref="SyncHistory"/> (see there).</summary>
    internal static async Task<SyncHistory> SyncHistoryAsync(BudgetDbContext db, BankLogin login, string connectorType, int overlapDays, CancellationToken ct)
    {
        var empty = new SyncHistory(null, new HashSet<string>(StringComparer.Ordinal), 0);
        var links = login.Accounts.Where(a => a.LinkedAccountId != null && !a.Closed).ToList();
        if (links.Count == 0 || links.Any(l => l.LastSuccessAt == null)) return empty;
        var ids = links.Select(l => l.LinkedAccountId!.Value).ToList();
        var accounts = await db.Accounts.Where(a => ids.Contains(a.Id)).Select(a => a.Provider).ToListAsync(ct);
        if (accounts.Count != ids.Count || accounts.Any(p => !string.Equals(p, connectorType, StringComparison.Ordinal))) return empty;
        var last = links.Min(l => l.LastSuccessAt!.Value);
        var from = new DateTimeOffset(DateTime.SpecifyKind(last, DateTimeKind.Utc)).AddDays(-overlapDays - 2).ToUnixTimeSeconds();
        var booked = db.Transactions.Where(t => t.AccountId != null && ids.Contains(t.AccountId.Value) && t.Booked);
        if (await booked.MaxAsync(t => (long?)t.Timestamp, ct) is { } newest && newest < from)
            from = newest - newest % 86400;
        var rows = await booked.Where(t => t.Timestamp >= from)
            .Select(t => new { t.ExternalId, t.Timestamp, Amount = t.SplitOriginalAmount ?? t.Amount, t.Splitted }).ToListAsync(ct);
        var known = rows.Where(r => r.ExternalId != null && r.ExternalId.StartsWith("id:", StringComparison.Ordinal))
            .Select(r => r.ExternalId![3..]).ToHashSet(StringComparer.Ordinal);
        var bookings = rows.Where(r => r.Amount != 0 && r.Splitted != SplitState.Child)
            .Select(r => new StoredBooking(DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(r.Timestamp).UtcDateTime), r.Amount)).ToList();
        var pending = await db.Transactions.CountAsync(t => t.AccountId != null && ids.Contains(t.AccountId.Value) && !t.Booked, ct);
        return new SyncHistory(last, known, pending, bookings);
    }

    private static async Task RecordAccountErrorAsync(BudgetDbContext db, BankLoginAccount link, string message, List<string> errors, CancellationToken ct)
    {
        link.LastError = Truncate(message, 1000);
        errors.Add($"{link.Name}: {message}");
        if (link.LinkedAccountId is { } id)
            await db.Accounts.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Error, link.LastError), ct);
    }

    /// <summary>
    /// First sync after linking: the day of the newest BOOKED transaction (pending rows ignored); null when the
    /// account has none (full history). Later syncs reach back a week, but never before that first boundary.
    /// </summary>
    internal static async Task<DateOnly?> ComputeSinceAsync(BudgetDbContext db, BankLoginAccount link, Account account, CancellationToken ct)
    {
        var newest = await db.Transactions.Where(t => t.AccountId == account.Id && t.Booked).MaxAsync(t => (long?)t.Timestamp, ct);
        DateOnly? newestDay = newest is { } n ? DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(n).UtcDateTime) : null;
        var initial = link.LastSuccessAt == null;
        if (initial) return newestDay;

        var floor = link.SyncFloorUtc is { } f ? DateOnly.FromDateTime(f) : (DateOnly?)null;
        if (floor == null) return newestDay?.AddDays(-7);
        // Bookings that do not add up to the bank's balance miss some: everything since the floor is compared again.
        if (account.CurrentBalance is { } balance && account.Kind != AccountType.Depot)
        {
            var booked = await db.Transactions.Where(t => t.AccountId == account.Id && t.Booked && t.Splitted != SplitState.Parent)
                .SumAsync(t => (long?)t.Amount, ct) ?? 0;
            if (account.InitialBalance + booked != (long)Math.Round(balance * 100m)) return floor;
        }
        var overlap = newestDay?.AddDays(-7);
        return overlap is { } o && o > floor ? o : floor;
    }

    private async Task FetchStatementsAsync(
        BudgetDbContext db, BankLogin login, IBankConnector connector, IReadOnlyList<RemoteAccount> remote, SyncRequest request,
        ISyncSink sink, SyncContext context, List<string> errors, HashSet<string> affected, CancellationToken ct)
    {
        var targets = login.Accounts
            .Where(a => a.StatementsEnabled && !a.Closed && a.LinkedAccountId != null
                        && (request.StatementAccounts == null || request.StatementAccounts.Contains(a.Id)))
            .ToList();
        if (targets.Count == 0) return;

        sink.Report(new SyncProgress(SyncStage.FetchingStatements));
        var now = _clock.GetUtcNow().UtcDateTime;
        var known = await BankStatementStore.KnownIdentifiersAsync(db, login.Id, ct);
        // Markers for connectors that read a long history once per account: which requested accounts already have documents.
        var withDocuments = await db.BankStatements.Where(s => s.BankLoginId == login.Id && s.AccountId != null)
            .Select(s => s.AccountId!.Value).Distinct().ToListAsync(ct);
        foreach (var t in targets.Where(t => t.LinkedAccountId is { } a && withDocuments.Contains(a)))
            known.Add(BankStatementStore.AccountHasDocumentsMarker + t.RemoteId);
        var remoteTargets = targets.Select(t => remote.First(r => string.Equals(r.RemoteId, t.RemoteId, StringComparison.Ordinal))).ToList();
        try
        {
            var stored = 0;
            for (var batch = 0; batch < 200; batch++)
            {
                var step = await DriveAsync(a => connector.FetchStatementsAsync(remoteTargets, known, a, ct), sink, context, ct);
                if (step.Status == StepStatus.NeedsUser) throw new SilentAbortException(step.FailureReason ?? DefaultNeedsUser);
                if (step.Status != StepStatus.Done) throw new ConnectorException(step.FailureReason ?? "Fetching statements failed.");

                foreach (var statement in step.Value!)
                {
                    if (known.Contains(statement.Identifier)) continue;
                    Account? account = null;
                    if (statement.AccountRemoteId != null)
                    {
                        var target = targets.FirstOrDefault(t => string.Equals(t.RemoteId, statement.AccountRemoteId, StringComparison.Ordinal));
                        if (target == null) continue; // an account whose statements are off: not wanted
                        account = await db.Accounts.FirstAsync(a => a.Id == target.LinkedAccountId, ct);
                        if (account.OwnerUserId != login.OwnerUserId) continue;
                        target.LastStatementAt = now;
                        affected.Add(account.OwnerUserId);
                    }
                    await _statements.StoreAsync(db, login, account, statement, ct);
                    known.Add(statement.Identifier);
                    stored++;
                }
                // each batch is kept before the next one is asked for
                await db.SaveChangesAsync(ct);
                if (connector is not IBatchedStatements { MoreStatements: true } batched || step.Value.Count == 0) break;
                sink.Report(new SyncProgress(SyncStage.FetchingDocuments, stored,
                    batched.StatementsTotal is { } total ? stored + total - step.Value.Count : null));
            }
        }
        catch (ConnectorException ex)
        {
            errors.Add($"Statements: {ex.Message}");
        }
        finally
        {
            await context.CloseBrowsersAsync();
            foreach (var t in targets) t.LastStatementsAttemptAt = now;
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }
}
