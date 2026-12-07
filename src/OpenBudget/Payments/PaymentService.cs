#pragma warning disable S6667 // exceptions aren't logged: their messages may contain addresses or page texts
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenBudget.Browser;
using OpenBudget.Connectors;
using OpenBudget.Connectors.Ing;
using OpenBudget.Connectors.Sync;
using OpenBudget.Models;
using OpenBudget.Services;

namespace OpenBudget.Payments;

public sealed class PaymentOptions
{
    /// <summary>How long to wait for each expected page.</summary>
    public TimeSpan PageTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How often the app looks whether ING's next page has opened.</summary>
    public TimeSpan PagePollInterval { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>The longest one step in the browser may take.</summary>
    public TimeSpan StepTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long the form may react to the typed values before they are read back.</summary>
    public TimeSpan StableFor { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long the approval or confirmation page may be incomplete (still loading) before that counts.</summary>
    public TimeSpan SettleTime { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>After this long on an unknown page after submitting, the owner is asked to look.</summary>
    public TimeSpan UnknownPageAfter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long to wait for ING's instant-transfer checkbox after the values were typed. It may never appear.</summary>
    public TimeSpan CheckboxWait { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>How long the browser stays open for the approval or the owner.</summary>
    public TimeSpan OpenLimit { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>How long a payment waits for a sync or another payment that uses the sign-in.</summary>
    public TimeSpan QueueLimit { get; set; } = TimeSpan.FromMinutes(10);

    public TimeSpan CleanUpInterval { get; set; } = TimeSpan.FromMinutes(1);

    public IngSites Sites { get; set; } = IngSites.Default;
}

/// <summary>
/// An account that can pay. <see cref="Ready"/>: its ING sign-in is saved and wasn't rejected. <see cref="Shared"/>: it
/// belongs to someone else and the user edits a project it's in; the user's own sign-in (<see cref="LoginId"/>) sees the
/// same IBAN without being linked to it, so it only pays from it and never syncs it.
/// </summary>
public sealed record PaymentAccount(long Id, string Name, string Iban, int LoginId, bool Ready, bool Shared = false, string? Project = null)
{
    public override string ToString() => nameof(PaymentAccount);
}

/// <summary>
/// Runs payments on ING's website in the background, at most one per ING sign-in, and never during a sync that uses it.
/// Each one signs in, fills in and checks the form, submits it once, and then only reads the page. See
/// <see cref="PaymentStore"/> for the rules that make sure that a payment is never submitted twice. Its logs contain no
/// payment details, page texts, addresses or exception messages.
/// </summary>
public sealed class PaymentService : IHostedService, IDisposable
{
    private readonly PaymentStore _store;
    private readonly InvoiceStore _invoices;
    private readonly SystemDbContextFactory _system;
    private readonly SecretsProtector _secrets;
    private readonly BankSyncCoordinator _syncs;
    private readonly BackgroundSyncService _background;
    private readonly IWebLoginService _logins;
    private readonly PaymentScreens _screens;
    private readonly ChangeNotificationService _notifier;
    private readonly PaymentOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<PaymentService> _log;
    private readonly ConcurrentDictionary<Guid, Job> _jobs = new();
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _cleaning;

    public PaymentService(
        PaymentStore store, SystemDbContextFactory system, SecretsProtector secrets, BankSyncCoordinator syncs, BackgroundSyncService background, IWebLoginService logins,
        PaymentScreens screens, ChangeNotificationService notifier, PaymentOptions options, TimeProvider clock, ILogger<PaymentService> log, InvoiceStore invoices)
    {
        _store = store;
        _invoices = invoices;
        _system = system;
        _secrets = secrets;
        _syncs = syncs;
        _background = background;
        _logins = logins;
        _screens = screens;
        _notifier = notifier;
        _options = options;
        _clock = clock;
        _log = log;
    }

    /// <summary>A running payment.</summary>
    private sealed class Job(Payment payment, CancellationToken shutdown) : IDisposable
    {
        private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);

        public Payment Payment { get; } = payment;

        public Guid Id => Payment.Id;

        public CancellationToken Token => _cts.Token;

        /// <summary>Guards <see cref="Screen"/> and <see cref="CanShow"/>.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public PaymentScreen? Screen { get; set; }

        /// <summary>The app has stopped using the page and only reads it: its owner may take it over.</summary>
        public bool CanShow { get; set; }

        public volatile bool TookOver;

        /// <summary>The transfer's page, once the app uses it.</summary>
        public volatile IngTransferPage? Page;

        /// <summary>The owner chose an option on ING's choice of the name, which the app picks on the page.</summary>
        public volatile bool ChoseName;

        /// <summary>The details with the name the owner chose there, when it differs from the requested one.</summary>
        public volatile PaymentDetails? Chosen;

        public IBrowserSession? Browser { get; set; }

        public Task Task { get; set; } = Task.CompletedTask;

        public void Cancel()
        {
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { /* already ended */ }
        }

        // the gate stays usable: the owner's page may still be waiting for it
        public void Dispose() => _cts.Dispose();
    }

    // ---- starting and stopping ----

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _store.EndAfterRestartAsync(cancellationToken);
        _cleaning ??= Task.Run(() => CleanUpAsync(_shutdown.Token), CancellationToken.None);
    }

    /// <summary>Hides ended payments: at the start and about once a minute.</summary>
    private async Task CleanUpAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                try
                {
                    await _store.CleanUpAsync(ct);
                    await _invoices.CleanUpAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogError("Payments could not be cleaned up ({Kind}).", ex.GetType().Name);
                }
                await Task.Delay(_options.CleanUpInterval, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try { await _shutdown.CancelAsync(); }
        catch (ObjectDisposedException) { return; }
        try { await Task.WhenAll(_jobs.Values.Select(j => j.Task).Append(_cleaning ?? Task.CompletedTask)).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { /* the next start ends them */ }
    }

    public void Dispose() => _shutdown.Dispose();

    /// <summary>Completes when the payment isn't running (any more).</summary>
    internal Task WhenDoneAsync(Guid id) => _jobs.TryGetValue(id, out var job) ? job.Task : Task.CompletedTask;

    // ---- accounts ----

    /// <summary>
    /// The open ING current accounts the user can pay from: their own, with their own sign-in linked to them, and
    /// accounts of others in a project the user edits (Editor), whose IBAN one of the user's own ING sign-ins sees as a
    /// current account without being linked to it. Viewers never get those.
    /// </summary>
    public async Task<List<PaymentAccount>> AccountsAsync(string userId, CancellationToken ct)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        var remote = await db.BankLoginAccounts.AsNoTracking()
            .Where(a => a.BankLogin.OwnerUserId == userId && a.BankLogin.ConnectorType == IngConnector.TypeName
                && !a.Closed && a.Type == RemoteAccountType.Giro && a.Iban != null)
            .Select(l => new { l.LinkedAccountId, RemoteName = l.Name, l.Iban, l.Currency, l.BankLoginId, l.BankLogin.EncryptedCredentials, l.BankLogin.CredentialsInvalid })
            .ToListAsync(ct);
        remote = remote.Where(r => r.Currency is null or "" or "EUR" && PaymentValidation.ValidIban(Iban.Normalize(r.Iban))).ToList();
        if (remote.Count == 0) return [];

        var found = new List<(long Id, string? Name, string RemoteName, string Iban, int LoginId, string? Credentials, bool Invalid, bool Shared)>();
        var linked = remote.Where(r => r.LinkedAccountId != null).Select(r => r.LinkedAccountId!.Value).ToList();
        var own = await db.Accounts.AsNoTracking()
            .Where(a => linked.Contains(a.Id) && a.OwnerUserId == userId && !a.Closed && a.Provider == IngConnector.TypeName)
            .ToDictionaryAsync(a => a.Id, a => a.Name, ct);
        foreach (var r in remote)
            if (r.LinkedAccountId is { } id && own.TryGetValue(id, out var name))
                found.Add((id, name, r.RemoteName, Iban.Normalize(r.Iban), r.BankLoginId, r.EncryptedCredentials, r.CredentialsInvalid, false));

        var scope = await AccessScopeProvider.ComputeAsync(db, userId, ct);
        var unlinked = remote.Where(r => r.LinkedAccountId == null).ToList();
        if (unlinked.Count > 0 && scope.EditableSharedAccountIds.Length > 0)
        {
            var editable = scope.EditableSharedAccountIds;
            var shared = await db.Accounts.AsNoTracking()
                .Where(a => editable.Contains(a.Id) && a.OwnerUserId != userId && !a.Closed && a.Provider == IngConnector.TypeName)
                .Select(a => new { a.Id, a.Name, a.Iban })
                .ToListAsync(ct);
            var ids = shared.Select(a => a.Id).ToList();
            // the IBANs the account's own sign-in sees, and the account's own
            var ibans = (await db.BankLoginAccounts.AsNoTracking()
                    .Where(l => l.LinkedAccountId != null && ids.Contains(l.LinkedAccountId.Value) && !l.Closed && l.Iban != null)
                    .Select(l => new { Id = l.LinkedAccountId!.Value, l.Iban }).ToListAsync(ct))
                .Select(l => (l.Id, Iban: Iban.Normalize(l.Iban)))
                .Concat(shared.Where(a => a.Iban != null).Select(a => (a.Id, Iban: Iban.Normalize(a.Iban))))
                .Where(x => x.Iban.Length > 0)
                .ToList();
            foreach (var r in unlinked)
            {
                var iban = Iban.Normalize(r.Iban);
                foreach (var id in ibans.Where(x => x.Iban == iban).Select(x => x.Id).Distinct())
                    found.Add((id, shared.First(a => a.Id == id).Name, r.RemoteName, iban, r.BankLoginId, r.EncryptedCredentials, r.CredentialsInvalid, true));
            }
        }
        if (found.Count == 0) return [];

        var projects = await AccountProjects.NamesAsync(db, scope, found.Select(f => f.Id).Distinct().ToList(), ct);
        return found
            .Select(r => new PaymentAccount(r.Id, string.IsNullOrWhiteSpace(r.Name) ? r.RemoteName : r.Name, r.Iban, r.LoginId,
                !r.Invalid && BankSyncRunner.DecodeCredentials(_secrets, r.Credentials) is { Username.Length: > 0, Secret.Length: > 0 },
                r.Shared, projects.GetValueOrDefault(r.Id)))
            .OrderByDescending(a => a.Ready).ThenBy(a => a.Shared).ThenBy(a => a.LoginId).DistinctBy(a => a.Id).OrderBy(a => a.Id)
            .ToList();
    }

    public bool BrowserAvailable => _logins.IsAvailable;

    // ---- what the owner does ----

    /// <summary>Starts a payment that was just created. Nothing else ever starts one.</summary>
    internal void Start(Payment payment)
    {
#pragma warning disable CA2000 // disposed when its run ends
        var job = new Job(payment, _shutdown.Token);
#pragma warning restore CA2000
        if (!_jobs.TryAdd(payment.Id, job)) throw new InvalidOperationException("The payment was already started.");
        job.Task = Task.Run(() => RunAsync(job), CancellationToken.None);
    }

    /// <summary>Cancels the user's payment; false when it's too late.</summary>
    public async Task<bool> CancelAsync(string userId, Guid id)
    {
        if (!await _store.CancelAsync(userId, id)) return false;
        if (_jobs.TryGetValue(id, out var job)) job.Cancel();
        return true;
    }

    /// <summary>The id of the screen that shows the payment's browser now (see <see cref="PaymentScreens"/>), only for its owner.</summary>
    public string? ScreenOf(string userId, Guid id) =>
        _jobs.TryGetValue(id, out var job) && job.Payment.OwnerUserId == userId ? job.Screen?.Id : null;

    /// <summary>
    /// Gives the owner control of the page. It's saved first that they could submit the transfer. False when that
    /// isn't possible: the app may still use the page, or the browser is gone.
    /// </summary>
    public async Task<bool> TakeOverAsync(string userId, Guid id)
    {
        if (!_jobs.TryGetValue(id, out var job) || job.Payment.OwnerUserId != userId) return false;
        try { await job.Gate.WaitAsync(job.Token); }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return false; }
        try
        {
            if (job.Screen != null) return job.CanShow;
            if (!job.CanShow || job.Browser is not { IsConnected: true, ScreenId: { } screenId } || !await _store.TakeOverAsync(userId, id)) return false;
            job.TookOver = true;
            job.Screen = _screens.Open(userId, screenId);
        }
        finally { job.Gate.Release(); }
        Publish(job);
        return true;
    }

    /// <summary>
    /// The owner chose option <paramref name="option"/> (0 or 1) on ING's choice of the name: the app picks it on the page
    /// and goes on as before. False when the payment doesn't wait for that choice, or the page has changed.
    /// </summary>
    public async Task<bool> ChooseNameAsync(string userId, Guid id, int option)
    {
        if (option is < 0 or > 1 || !_jobs.TryGetValue(id, out var job) || job.Payment.OwnerUserId != userId || job.TookOver
            || job.Page is not { } page || await _store.GetAsync(userId, id, CancellationToken.None) is not { } payment || _store.NameOptions(payment) is not { } options
            || _store.Details(payment) is not { } details) return false;
        var chosen = IngTransferPage.OptionName(options[option]) is { } name && name != details.Recipient ? details with { Recipient = name } : null;
        if (!await _store.NameChosenAsync(userId, id, chosen)) return false;
        job.Chosen = chosen;
        job.ChoseName = true;
        Publish(job);
        try
        {
            if (await page.ChooseNameAsync(option, options, job.Token)) return true;
        }
        catch (Exception ex) when (ex is BrowserActionException or OperationCanceledException)
        {
            _log.LogWarning("Payment {Id}: the name could not be chosen ({Kind}).", id, ex.GetType().Name);
        }
        await _store.NeedUserAsync(id, PaymentReason.PageChanged);
        Publish(job);
        return false;
    }

    /// <summary>
    /// The owner goes on past ING's warning that the name doesn't match: the app clicks "Trotzdem weiter" and goes on as
    /// before (the approval in ING's app follows). False when the payment doesn't wait for that, or the page changed.
    /// </summary>
    public async Task<bool> ContinueAnywayAsync(string userId, Guid id)
    {
        if (!_jobs.TryGetValue(id, out var job) || job.Payment.OwnerUserId != userId || job.TookOver || job.Page is not { } page
            || await _store.GetAsync(userId, id, CancellationToken.None) is not { } payment || _store.Details(payment) is not { } details
            || !await _store.NameChosenAsync(userId, id, check: PaymentNameCheck.NoMatch)) return false;
        job.ChoseName = true;
        Publish(job);
        try
        {
            if (await page.ContinueAnywayAsync(details, payment.ExecutionDate, payment.Reference, job.Token)) return true;
        }
        catch (Exception ex) when (ex is BrowserActionException or OperationCanceledException)
        {
            _log.LogWarning("Payment {Id}: could not go on past the name warning ({Kind}).", id, ex.GetType().Name);
        }
        await _store.NeedUserAsync(id, PaymentReason.PageChanged);
        Publish(job);
        return false;
    }

    private void Publish(Job job) => _notifier.Publish(new DataChange(DataArea.Payments, UserId: job.Payment.OwnerUserId));

    // ---- running a payment ----

    private async Task RunAsync(Job job)
    {
        var end = PaymentReason.Connection;
        IDisposable? login = null;
        try
        {
            login = await ReserveAsync(job);
            if (login != null) end = await PayAsync(job);
        }
        catch (OperationCanceledException)
        {
            if (_shutdown.IsCancellationRequested) end = PaymentReason.Restarted;
        }
        catch (TransferStoppedException ex)
        {
            end = ex.Reason;
        }
        catch (Exception ex)
        {
            // only the type: messages may contain addresses or page texts
            _log.LogWarning("Payment {Id}: stopped ({Kind}).", job.Id, ex.GetType().Name);
        }
        finally
        {
            await EndAsync(job.Id, end);
            login?.Dispose();
            _jobs.TryRemove(job.Id, out _);
            Publish(job);
            job.Dispose();
            // only now: the browser is closed and the sign-in is free
            _ = RefreshAccountAsync(job.Payment);
        }
    }

    /// <summary>
    /// If the payment may have been submitted, lets the regular background sync refresh the account that paid (over FinTS,
    /// without asking for anything). It runs
    /// separately and never changes the payment. If it can't run now, the next regular sync does it.
    /// </summary>
    private async Task RefreshAccountAsync(Payment payment)
    {
        try
        {
            if (_shutdown.IsCancellationRequested
                || await _store.GetAsync(payment.OwnerUserId, payment.Id, CancellationToken.None) is not { State: PaymentState.Accepted or PaymentState.Unknown }) return;
            // The sign-in that syncs the account, which isn't the one that paid for an account shared through a project.
            if (await SyncingLoginAsync(payment) is { } syncing)
                await _background.StartAfterPaymentAsync(syncing.OwnerUserId, syncing.LoginId, payment.AccountId, _shutdown.Token);
        }
        catch (Exception ex)
        {
            _log.LogInformation("Payment {Id}: its account was not refreshed ({Kind}).", payment.Id, ex.GetType().Name);
        }
    }

    /// <summary>The sign-in linked to the payment's account (the paying one if it is), with its owner; null if there's none.</summary>
    internal async Task<(string OwnerUserId, int LoginId)?> SyncingLoginAsync(Payment payment)
    {
        await using var db = await _system.CreateDbContextAsync(CancellationToken.None);
        var links = await db.BankLoginAccounts.AsNoTracking()
            .Where(l => l.LinkedAccountId == payment.AccountId && !l.Closed)
            .Select(l => new { l.BankLoginId, l.BankLogin.OwnerUserId })
            .ToListAsync(CancellationToken.None);
        var link = links.Find(l => l.BankLoginId == payment.BankLoginId) ?? links.OrderBy(l => l.BankLoginId).FirstOrDefault();
        return link == null ? null : (link.OwnerUserId, link.BankLoginId);
    }

    /// <summary>Ends the payment, unless it already ended. If the database fails for longer, the next start does it.</summary>
    private async Task EndAsync(Guid id, PaymentReason reason)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                if (await _store.EndAsync(id, reason)) _log.LogInformation("Payment {Id}: ended ({Reason}).", id, reason);
                return;
            }
            catch (Exception ex)
            {
                _log.LogError("Payment {Id}: its end could not be saved ({Kind}).", id, ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(attempt), CancellationToken.None);
            }
        }
    }

    /// <summary>Waits until no sync or other payment uses the sign-in; null when that takes too long.</summary>
    private async Task<IDisposable?> ReserveAsync(Job job)
    {
        var until = DateTime.UtcNow + _options.QueueLimit;
        while (true)
        {
            job.Token.ThrowIfCancellationRequested();
            var login = _syncs.TryReserve(job.Payment.BankLoginId);
            if (login != null) return login;
            if (DateTime.UtcNow >= until) return null;
            await Task.Delay(_options.PollInterval, job.Token);
        }
    }

    /// <summary>Goes on to the next step, or stops when the payment was cancelled.</summary>
    private static async Task NextAsync(Task<bool> step, Job job)
    {
        if (!await step) throw new OperationCanceledException(job.Token);
        job.Token.ThrowIfCancellationRequested();
    }

    /// <summary>Signs in, pays and closes the browser. Returns why it ends, for a payment without a result.</summary>
    private async Task<PaymentReason> PayAsync(Job job)
    {
        var details = _store.Details(job.Payment) ?? throw new InvalidOperationException("The payment cannot be read.");
        // checked again: the account may have been closed or unlinked while the payment waited
        var account = (await AccountsAsync(job.Payment.OwnerUserId, job.Token)).Find(a => a.Id == job.Payment.AccountId);
        if (account is not { Ready: true } || account.LoginId != job.Payment.BankLoginId) return PaymentReason.SignIn;
        if (PaymentValidation.Today(_clock.GetUtcNow()) >= job.Payment.ExecutionDate) return PaymentReason.ValueMismatch;

        using var http = new BankHttpClient();
        var signIn = await LoadSignInAsync(account.LoginId, http, job.Token);
        if (signIn == null) return PaymentReason.SignIn;
        await NextAsync(_store.StepAsync(job.Id, PaymentState.Queued, PaymentState.SigningIn), job);
        try
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            job.Browser = await SignInAsync(job, signIn);
            if (job.Browser == null) return PaymentReason.SignIn;
            _log.LogInformation("Payment {Id}: signed in after {Ms} ms.", job.Id, started.ElapsedMilliseconds);
            return await TransferAsync(job, details, account.Iban);
        }
        finally
        {
            await CloseScreenAsync(job);
            if (job.Browser is { } browser)
            {
                try
                {
                    signIn.Keep(await browser.GetCookiesAsync().WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None), browser.UserAgent);
                }
                catch (Exception ex) { _log.LogInformation("Payment {Id}: no cookies ({Kind}).", job.Id, ex.GetType().Name); }
                try { await browser.DisposeAsync(); }
                catch (Exception ex) { _log.LogWarning("Payment {Id}: closing the browser failed ({Kind}).", job.Id, ex.GetType().Name); }
            }
            await SaveSignInAsync(signIn);
        }
    }

    // ---- signing in ----

    /// <summary>The saved ING sign-in, with the cookies and the chosen device that syncs use too.</summary>
    private sealed class SignIn(int loginId, ConnectorSession session, BankHttpClient http, WebLoginSpec spec)
    {
        public int LoginId => loginId;
        public ConnectorSession Session => session;
        public BankHttpClient Http => http;
        public WebLoginSpec Spec => spec;
        public bool Changed { get; set; }

        public void Keep(IReadOnlyList<CookieState> cookies, string? userAgent)
        {
            http.ReplaceCookies(spec, cookies.Where(spec.Matches));
            if (userAgent is { Length: > 0 }) session.UserAgent = userAgent;
            Changed = true;
        }
    }

    private async Task<SignIn?> LoadSignInAsync(int loginId, BankHttpClient http, CancellationToken ct)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        var login = await db.BankLogins.AsNoTracking().FirstOrDefaultAsync(l => l.Id == loginId, ct);
        if (login == null || BankSyncRunner.DecodeCredentials(_secrets, login.EncryptedCredentials) is not { } credentials) return null;
        var session = new ConnectorSession();
        if (_secrets.TryDecrypt(login.EncryptedSession, BankSyncRunner.SessionPurpose, out var json))
        {
            try { session = JsonSerializer.Deserialize<ConnectorSession>(json) ?? session; }
            catch (JsonException) { /* signs in without it */ }
        }
        http.ImportCookies(session.Cookies);
        var client = new IngWebClient(_options.Sites.Banking, _clock, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
        {
            PreferredDevice = session.Values.GetValueOrDefault(IngConnector.DeviceKey),
        };
        return new SignIn(loginId, session, http, client.WebLogin(credentials, quiet: true));
    }

    private async Task SaveSignInAsync(SignIn signIn)
    {
        if (!signIn.Changed) return;
        try
        {
            signIn.Session.Cookies = signIn.Http.ExportCookies().ToList();
            var encrypted = _secrets.Encrypt(JsonSerializer.Serialize(signIn.Session), BankSyncRunner.SessionPurpose);
            await using var db = await _system.CreateDbContextAsync(CancellationToken.None);
            await db.BankLogins.Where(l => l.Id == signIn.LoginId).ExecuteUpdateAsync(s => s.SetProperty(l => l.EncryptedSession, encrypted), CancellationToken.None);
        }
        catch (Exception ex) { _log.LogWarning("Payment: the ING session could not be saved ({Kind}).", ex.GetType().Name); }
    }

    /// <summary>
    /// Signs in to ING; null when that fails. When ING needs something that the app can't do, the owner sees the sign-in
    /// page and the payment waits for them. They can't use the page any more once the app goes on. The form isn't filled
    /// in at that point, so nothing could be submitted by accident. If they leave the sign-in for a transfer page or open
    /// another tab, they could pay by hand, so the app stops for good and the result is unknown.
    /// </summary>
    private async Task<IBrowserSession?> SignInAsync(Job job, SignIn signIn)
    {
        var left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shown = false;
        var approval = false;
        await using var login = await _logins.StartAsync(job.Payment.OwnerUserId, signIn.Spec, signIn.Http.ExportCookies(), job.Token,
            profile: BrowserProfileStore.ForLogin(signIn.LoginId));
        login.ObservePages(url =>
        {
            if (Volatile.Read(ref shown) && CouldPay(url)) left.TrySetResult();
        });
        async Task StopIfLeftAsync()
        {
            if (!left.Task.IsCompleted) return;
            await CloseScreenAsync(job);
            await _store.EndAsync(job.Id, PaymentReason.UserTookOver, mayBeSubmitted: true);
            throw new OperationCanceledException();
        }
        while (!login.Completion.IsCompleted)
        {
            var interactive = login.Mode == WebLoginMode.Interactive;
            if (interactive && job.Screen == null && login.ScreenId is { } screenId)
            {
                await NextAsync(_store.NeedUserAsync(job.Id, PaymentReason.SignIn), job);
                Volatile.Write(ref shown, true);
                await job.Gate.WaitAsync(job.Token);
                try { job.Screen = _screens.Open(job.Payment.OwnerUserId, screenId); }
                finally { job.Gate.Release(); }
                Publish(job);
            }
            else if (!interactive && job.Screen != null)
            {
                await CloseScreenAsync(job);
                await NextAsync(_store.StepAsync(job.Id, PaymentState.NeedsUser, PaymentState.SigningIn), job);
            }
            // "approve the sign-in" only while ING actually waits for its app, never for a saved session that still works
            if (login.AwaitsApproval != approval) approval = await _store.SignInApprovalAsync(job.Id, login.AwaitsApproval) ? login.AwaitsApproval : approval;
            await Task.WhenAny(login.Completion, left.Task, Task.Delay(_options.PollInterval, job.Token));
            job.Token.ThrowIfCancellationRequested();
            await StopIfLeftAsync();
        }
        if (approval) await _store.SignInApprovalAsync(job.Id, false);
        var wasShown = job.Screen != null;
        await CloseScreenAsync(job);
        var result = await login.Completion;
        if (result.CredentialsRejected) await RejectedAsync(signIn.LoginId);
        if (!result.Success)
        {
            if (result.HasCookieSnapshot) signIn.Keep(result.Cookies, result.UserAgent);
            await StopIfLeftAsync();
            return null;
        }
        if (login.TakeBrowser()?.Detach() is not { } browser) return null;
        job.Browser = browser;
        // Also remembers the device the owner chose. The browser answers after everything that happened before.
        var device = await browser.CheckAsync(IngWebClient.ChosenDevice, "").WaitAsync(_options.StepTimeout, job.Token);
        if (device is { Ok: true, Reason.Length: > 0 }) signIn.Session.Values[IngConnector.DeviceKey] = device.Reason;
        await StopIfLeftAsync();
        if (wasShown) await NextAsync(_store.StepAsync(job.Id, PaymentState.NeedsUser, PaymentState.SigningIn), job);
        return browser;
    }

    /// <summary>Whether somebody could pay on this page (null: another tab): a transfer page, or a site that isn't ING's.</summary>
    private bool CouldPay(Uri? url)
    {
        if (url == null) return true;
        if (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp) return false;
        return url.AbsoluteUri.Contains("zahlungsverkehr", StringComparison.OrdinalIgnoreCase)
            || url.AbsoluteUri.Contains("ueberweisung", StringComparison.OrdinalIgnoreCase)
            || (url.Host != _options.Sites.Banking.Host && !url.Host.EndsWith(".ing.de", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>ING rejected the saved sign-in: it isn't tried again (also by syncs) until the owner enters it again.</summary>
    private async Task RejectedAsync(int loginId)
    {
        await using var db = await _system.CreateDbContextAsync(CancellationToken.None);
        await db.BankLogins.Where(l => l.Id == loginId).ExecuteUpdateAsync(s => s.SetProperty(l => l.CredentialsInvalid, true), CancellationToken.None);
    }

    /// <summary>Ends the owner's control of the page, if they had it.</summary>
    private async Task CloseScreenAsync(Job job)
    {
        await job.Gate.WaitAsync(CancellationToken.None);
        try
        {
            job.CanShow = false;
            if (job.Screen is not { } screen) return;
            await _screens.CloseAsync(screen);
            job.Screen = null;
        }
        finally { job.Gate.Release(); }
        Publish(job);
    }

    // ---- the transfer ----

    private async Task<PaymentReason> TransferAsync(Job job, PaymentDetails details, string payingIban)
    {
        var (date, reference) = (job.Payment.ExecutionDate, job.Payment.Reference);
        var page = new IngTransferPage(job.Browser!, _options.Sites, _options, _log);
        job.Page = page;
        var formChecked = false;
        PaymentReason? stopped = null;
        try
        {
            await NextAsync(_store.StepAsync(job.Id, PaymentState.SigningIn, PaymentState.Filling), job);
            var step = System.Diagnostics.Stopwatch.StartNew();
            await page.OpenFormAsync(payingIban, job.Token);
            var opened = step.ElapsedMilliseconds;
            await page.FillAsync(details, date, reference, job.Token, job.Payment.Instant);
            var filled = step.ElapsedMilliseconds;
            await NextAsync(_store.StepAsync(job.Id, PaymentState.Filling, PaymentState.Checking), job);
            await page.CheckAsync(details, date, reference, payingIban, job.Token, job.Payment.Instant);
            _log.LogInformation("Payment {Id}: form opened after {Opened} ms, filled in {Filled} ms, checked in {Checked} ms.",
                job.Id, opened, filled - opened, step.ElapsedMilliseconds - filled);

            // From here on, it may have been submitted. This is the only place that clicks, and it can be reached only
            // once per payment, because this update succeeds only once.
            await NextAsync(_store.SubmitAsync(job.Id), job);
            // Saving takes a moment, so check again that nothing changed.
            await page.CheckAsync(details, date, reference, payingIban, job.Token, job.Payment.Instant);
            formChecked = true;
            _log.LogInformation("Payment {Id}: submitting.", job.Id);
            try { await page.ClickNextAsync(job.Token); }
            catch (BrowserActionException) when (job.Browser is { IsConnected: true })
            {
                // It may have clicked: only the page can tell. It never clicks again.
                _log.LogWarning("Payment {Id}: not known whether the button was clicked.", job.Id);
            }
            // ING showed the form again with fields marked invalid: it refused it, so nothing was submitted (see
            // RefusalAsync). Only the app had the page so far, which the store checks too. Its message is never logged.
            if (await page.RefusalAsync(details, date, reference, job.Token) is { } refusal
                && await _store.RefusedAsync(job.Id, refusal.Message, refusal.SuggestedDate, refusal.Reason))
            {
                _log.LogInformation("Payment {Id}: refused by the bank ({Reason}).", job.Id, refusal.Reason);
                return refusal.Reason;
            }
        }
        catch (TransferStoppedException ex)
        {
            _log.LogInformation("Payment {Id}: stopped ({Reason}).", job.Id, ex.Reason);
            // before the click: ING already marked a field invalid
            if (ex.Refusal is { } refused)
            {
                await _store.RefusedAsync(job.Id, refused.Message, refused.SuggestedDate);
                return PaymentReason.Refused;
            }
            if (ex.Final) return ex.Reason;
            stopped = ex.Reason;
        }
        if (stopped is { } reason) await NextAsync(_store.NeedUserAsync(job.Id, reason), job);
        return await WatchAsync(job, page, details, formChecked, stopped);
    }

    /// <summary>
    /// Reads the page until there's a result, or for <see cref="PaymentOptions.OpenLimit"/>. It never clicks or types, so
    /// the owner can take the page over. <paramref name="formChecked"/>: the app checked the form that was submitted, so
    /// the purpose is right even if the summary doesn't show it. Returns why it ended, for a payment without a result.
    /// </summary>
    private async Task<PaymentReason> WatchAsync(Job job, IngTransferPage page, PaymentDetails requested, bool formChecked, PaymentReason? stopped)
    {
        await job.Gate.WaitAsync(job.Token);
        job.CanShow = true;
        job.Gate.Release();
        Publish(job);

        var until = DateTime.UtcNow + _options.OpenLimit;
        DateTime? knownSince = null, otherSince = null;
        var last = TransferPage.Other;
        var differed = 0;
        var asked = stopped != null;
        var seen = false;
        var chosen = false;
        var choseAt = DateTime.MaxValue;
        var reason = stopped ?? PaymentReason.Connection;
        (PaymentApproval, PaymentNameCheck?, PaymentReason?)? saved = null;
        string? message = null;
        string? prompt = null, declined = null; // the banking summary's approval prompt: first, and a changed one
        while (DateTime.UtcNow < until)
        {
            if (job.Browser is not { IsConnected: true }) return PaymentReason.Connection;
            // the recipient's name the owner chose on ING's choice of the name, if they chose another one
            var details = job.Chosen ?? requested;
            var r = await page.ResultAsync(details, job.Payment.ExecutionDate, job.Payment.Reference, job.Token);
            var now = DateTime.UtcNow;
            if (r.Page != last)
            {
                if (!seen) until = now + _options.OpenLimit; // the owner may have submitted it only now
                seen = true;
                last = r.Page;
                knownSince = now;
                otherSince = null;
                // a different summary stays different, even if the page changes; but one odd reading isn't enough
                if (differed < 2) differed = 0;
            }
            if (job.ChoseName && !chosen)
            {
                // the owner chose a name: what follows may need them again
                (chosen, choseAt, asked, reason, saved) = (true, now, false, PaymentReason.Connection, null);
            }
            if (r.Page != TransferPage.Other && differed < 2) differed = r.Summary == TransferMatch.Different ? differed + 1 : 0;
            var settled = now - knownSince >= _options.SettleTime;
            var matches = differed == 0 && r.Summary == TransferMatch.Same && (r.PurposeShown || details.Purpose.Length == 0 || formChecked);

            if (r.Page == TransferPage.Confirmation)
            {
                if (matches)
                {
                    if (await _store.AcceptAsync(job.Id))
                    {
                        _log.LogInformation("Payment {Id}: accepted.", job.Id);
                        await PaidInvoicesAsync(job.Payment, details);
                    }
                    return PaymentReason.Connection;
                }
                if (differed >= 2 || settled) return PaymentReason.SummaryMismatch;
            }
            else if (r.Page == TransferPage.Approval && r.Text != null && (prompt ??= r.Text) != r.Text)
            {
                // ING's approval prompt on its banking summary changed without a success: the approval ended without
                // one (declined in the app), and the summary never submitted. Read twice; never after the owner took over.
                if (declined == r.Text && !job.TookOver && await _store.DeclinedAsync(job.Id, r.Text))
                {
                    _log.LogInformation("Payment {Id}: declined.", job.Id);
                    return PaymentReason.Rejected;
                }
                declined = r.Text;
                if (saved is { } before) await SaveAsync((PaymentApproval.Wait, before.Item2, null));
            }
            else if (r.Page == TransferPage.Approval)
            {
                var name = r.NameMatches ? PaymentNameCheck.Match : settled ? PaymentNameCheck.Unclear : (PaymentNameCheck?)null;
                var (approval, why) = differed >= 2 || (!matches && settled) ? (PaymentApproval.No, PaymentReason.SummaryMismatch)
                    : matches && r.NameMatches ? (PaymentApproval.Yes, (PaymentReason?)null)
                    : matches && settled ? (PaymentApproval.No, PaymentReason.NameCheck)
                    : (PaymentApproval.Wait, null);
                await SaveAsync((approval, name, why));
            }
            else if (r.Page is TransferPage.NameWarning or TransferPage.NameChoice && job.ChoseName) // (is A or B) && chose
            {
                // the owner's answer is on its way, and the page moves on by itself; if it stays, the owner is needed
                if (!asked && now - choseAt >= _options.UnknownPageAfter)
                {
                    asked = true;
                    reason = PaymentReason.PageChanged;
                    _log.LogWarning("Payment {Id}: ING's name check stayed after the answer.", job.Id);
                    await NextAsync(_store.NeedUserAsync(job.Id, PaymentReason.PageChanged), job);
                }
            }
            else if (r.Page == TransferPage.NameChoice)
            {
                // ING asks which name to use (the one it has for the IBAN, or the one entered): only its owner chooses, on
                // the page. Nothing was submitted yet. Read twice; never after the owner took over.
                if (saved is { } before) await SaveAsync((PaymentApproval.Wait, before.Item2, null));
                if (!job.TookOver && last == r.Page && now - knownSince >= _options.StableFor && r.Options is { Count: 2 } options
                    && string.Join('\n', options) is var choice && choice != message)
                {
                    if (await _store.MessageAsync(job.Id, choice)) message = choice;
                    if (!asked || reason != PaymentReason.NameCheck)
                    {
                        asked = true;
                        reason = PaymentReason.NameCheck;
                        _log.LogInformation("Payment {Id}: ING asks which name to use.", job.Id);
                        await NextAsync(_store.NeedUserAsync(job.Id, PaymentReason.NameCheck, PaymentNameCheck.Near), job);
                        saved = null;
                    }
                }
            }
            else if (r.Page == TransferPage.NameWarning)
            {
                // ING warns that the name doesn't match the IBAN: nothing was submitted. Only its owner can go on anyway
                // (or cancel). Read twice; never after the owner took over.
                if (saved is { } before) await SaveAsync((PaymentApproval.Wait, before.Item2, null));
                if (!job.TookOver && last == r.Page && now - knownSince >= _options.StableFor && r.Text is { Length: > 0 } warning && warning != message)
                {
                    if (await _store.MessageAsync(job.Id, warning)) message = warning;
                    if (!asked || reason != PaymentReason.NameCheck)
                    {
                        asked = true;
                        reason = PaymentReason.NameCheck;
                        _log.LogInformation("Payment {Id}: ING warned that the name doesn't match.", job.Id);
                        await NextAsync(_store.NeedUserAsync(job.Id, PaymentReason.NameCheck, PaymentNameCheck.NoMatch), job);
                        saved = null;
                    }
                }
            }
            else
            {
                // Unknown, or still loading: don't approve anything meanwhile.
                if (saved is { } before) await SaveAsync((PaymentApproval.Wait, before.Item2, null));
                otherSince ??= now;
                // after a takeover the owner moves through ING's pages, so an unknown one needs nobody
                if (!asked && !job.TookOver && now - otherSince >= _options.UnknownPageAfter)
                {
                    asked = true;
                    reason = PaymentReason.PageChanged;
                    _log.LogWarning("Payment {Id}: unknown page after submitting ({Host}).", job.Id, HostName(job.Browser.Url));
                    await NextAsync(_store.NeedUserAsync(job.Id, PaymentReason.PageChanged), job);
                    saved = null;
                }
                // what the page says (an error, or that the approval was declined), for the owner only, never logged
                if (asked && !job.TookOver && await page.MessageAsync(details, job.Payment.Reference, job.Token) is { } text && text != message
                    && await _store.MessageAsync(job.Id, text)) message = text;
            }
            await Task.Delay(_options.PollInterval, job.Token);
        }
        // ING's name check was never answered: nothing was submitted
        if (last is TransferPage.NameWarning or TransferPage.NameChoice && !job.TookOver && !job.ChoseName && reason == PaymentReason.NameCheck
            && await _store.RefusedAsync(job.Id, message ?? "", null, PaymentReason.NameCheck)) return PaymentReason.NameCheck;
        return job.TookOver ? PaymentReason.UserTookOver : saved is { Item3: { } shown } ? shown : reason;

        async Task SaveAsync((PaymentApproval Approval, PaymentNameCheck? Name, PaymentReason? Reason) next)
        {
            next.Reason ??= job.TookOver ? PaymentReason.UserTookOver : asked && next.Approval != PaymentApproval.Yes ? reason : null;
            if (saved == next) return;
            if (await _store.ApprovalAsync(job.Id, next.Approval, next.Name, next.Reason)) saved = next;
        }
    }

    /// <summary>The open invoices with the same IBAN, amount and purpose that the payer sees are paid now. Never stops the payment.</summary>
    private async Task PaidInvoicesAsync(Payment payment, PaymentDetails details)
    {
        try { await _invoices.PaidByPaymentAsync(payment.OwnerUserId, details, payment.ExecutionDate, CancellationToken.None); }
        catch (Exception ex) { _log.LogWarning("Payment {Id}: invoices not updated ({Kind}).", payment.Id, ex.GetType().Name); }
    }

    /// <summary>One of ING's two hosts, or "other": never anything else from an address.</summary>
    private string HostName(Uri url) =>
        url.Host == _options.Sites.Apps.Host ? _options.Sites.Apps.Host : url.Host == _options.Sites.Banking.Host ? _options.Sites.Banking.Host : "other";
}
