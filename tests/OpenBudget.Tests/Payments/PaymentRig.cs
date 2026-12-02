#pragma warning disable CA2000 // test harness
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OpenBudget.Browser;
using OpenBudget.Connectors;
using OpenBudget.Connectors.Sync;
using OpenBudget.Models;
using OpenBudget.Payments;
using Xunit;

namespace OpenBudget.Tests.Payments;

/// <summary>Records what the screen asks the sidecar for.</summary>
internal sealed class FakeScreenBackend : IRemoteScreenBackend
{
    public string? Shown { get; private set; }

    public string? ValidToken { get; private set; }

    public Task ShowAsync(string? screenId, CancellationToken ct)
    {
        Shown = screenId;
        return Task.CompletedTask;
    }

    public Task SetViewerTokenAsync(string? token, CancellationToken ct)
    {
        ValidToken = token;
        return Task.CompletedTask;
    }
}

/// <summary>Keeps every log line of every category and level, with the exceptions.</summary>
internal sealed class AllLogs : ILoggerProvider
{
    public List<string> Lines { get; } = [];

    public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);

    public void Dispose()
    {
        // nothing to release
    }

    private sealed class Sink(AllLogs owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (owner.Lines) owner.Lines.Add($"{category}: {formatter(state, exception)} {exception}");
        }
    }
}

/// <summary>
/// The real app with the payments API on, a made-up identity provider, the made-up ING and a database of its own. Alice
/// has an ING current account and shares it with Bob, who has none. Nothing real is contacted.
/// </summary>
internal sealed class PaymentRig : IDisposable
{
    public const string Audience = "https://budget.example.test/api/payments";
    public const string Client = "paperwork-client";
    public const string Recipient = "Beispiel Empfaenger GmbH";
    public const string PayeeIban = "DE89370400440532013000";
    public const string Pin = "pin-secret-987";
    public const string Username = "user-secret-123";

    private readonly FakeIdp _idp = new();
    private static readonly string Key = SecretsProtector.GenerateKey();

    public PaymentRig(bool allLogs = false, Action<IServiceCollection>? configure = null, params (string, string)[] settings)
    {
        Host = new AppTestHost(services =>
        {
            _idp.Configure(services);
            services.Replace(ServiceDescriptor.Singleton<IBrowserHost>(Bank));
            services.Replace(ServiceDescriptor.Singleton<IRemoteScreenBackend>(Backend));
            services.Replace(ServiceDescriptor.Singleton(Options));
            services.Replace(ServiceDescriptor.Singleton(new WebLoginOptions
            {
                PollInterval = TimeSpan.FromMilliseconds(5),
                SettleDelay = TimeSpan.Zero,
                DismissWait = TimeSpan.Zero,
            }));
            configure?.Invoke(services);
            if (!allLogs) return;
            services.AddSingleton<ILoggerProvider>(Logs);
            services.Configure<LoggerFilterOptions>(o =>
            {
                o.Rules.Clear();
                o.MinLevel = LogLevel.Trace;
            });
        }, FakeIdp.Settings(extra: Settings(settings)));
    }

    public static (string, string)[] Settings(params (string, string)[] more) =>
    [
        ("PaymentsApi:Enabled", "true"),
        ("PaymentsApi:Oidc:Audiences", Audience),
        ("PaymentsApi:AllowedClientId", Client),
        ("PaymentsApi:PublicUrl", "https://budget.example.test/"),
        ("OPENBUDGET_SECRETS_KEY", Key),
        ("Browser:Remote:LauncherUrl", "http://127.0.0.1:1"),
        ("Browser:Remote:StreamUrl", "http://127.0.0.1:1"),
        ("Browser:Remote:Token", "0123456789abcdef0123456789abcdef"),
        .. more,
        // off unless a test switches it on
        .. more.Any(m => m.Item1 == "OPENBUDGET_BACKGROUND_SYNC") ? Array.Empty<(string, string)>() : [("OPENBUDGET_BACKGROUND_SYNC", "false")],
    ];

    public AppTestHost Host { get; }
    public FakeIdp Idp => _idp;
    public FakeTransferBank Bank { get; } = new();
    public FakeScreenBackend Backend { get; } = new();
    public AllLogs Logs { get; } = new();

    public PaymentOptions Options { get; } = new()
    {
        PageTimeout = TimeSpan.FromMilliseconds(150),
        PollInterval = TimeSpan.FromMilliseconds(5),
        StepTimeout = TimeSpan.FromMilliseconds(500),
        StableFor = TimeSpan.FromMilliseconds(1),
        SettleTime = TimeSpan.FromMilliseconds(150),
        UnknownPageAfter = TimeSpan.FromMilliseconds(100),
        CheckboxWait = TimeSpan.FromMilliseconds(20),
        OpenLimit = TimeSpan.FromMilliseconds(600),
        QueueLimit = TimeSpan.FromSeconds(5),
    };

    public PaymentService Service => Host.Services.GetRequiredService<PaymentService>();
    public PaymentStore Store => Host.Services.GetRequiredService<PaymentStore>();
    public BankSyncCoordinator Syncs => Host.Services.GetRequiredService<BankSyncCoordinator>();

    public string Alice { get; private set; } = "";
    public string Bob { get; private set; } = "";
    public int LoginId { get; private set; }

    public async Task SeedAsync(ProjectRole? bobOnWp = ProjectRole.Editor)
    {
        await Host.SeedWorldAsync(bobOnWp);
        await using var db = await Host.System.CreateDbContextAsync();
        Alice = await db.Users.Where(u => u.UserName == "alice").Select(u => u.Id).SingleAsync();
        Bob = await db.Users.Where(u => u.UserName == "bob").Select(u => u.Id).SingleAsync();
        db.ExternalLogins.Add(new ExternalLogin { OwnerUserId = Alice, TenantId = FakeIdp.Issuer, ObjectId = FakeIdp.AliceSub });
        db.ExternalLogins.Add(new ExternalLogin { OwnerUserId = Bob, TenantId = FakeIdp.Issuer, ObjectId = FakeIdp.BobSub });
        var account = await db.Accounts.SingleAsync(a => a.Id == AccessWorld.AccountWp); // shared with bob
        account.Provider = "ing";
        account.Type = (long)AccountType.Giro;
        account.Iban = FakeTransferBank.PayingIban;
        var login = new BankLogin
        {
            OwnerUserId = Alice,
            ConnectorType = "ing",
            DisplayName = "ING",
            EncryptedCredentials = BankSyncRunner.EncodeCredentials(Host.Services.GetRequiredService<SecretsProtector>(), Username, Pin),
        };
        login.Accounts.Add(new BankLoginAccount
        {
            RemoteId = FakeTransferBank.PayingIban,
            Name = "Girokonto",
            Type = RemoteAccountType.Giro,
            Iban = FakeTransferBank.PayingIban,
            Currency = "EUR",
            LinkedAccountId = account.Id,
        });
        db.BankLogins.Add(login);
        await db.SaveChangesAsync();
        LoginId = login.Id;
    }

    public int BobLoginId { get; private set; }

    /// <summary>
    /// Gives Bob an ING sign-in of his own that also sees <paramref name="iban"/> (by default the shared account's) as a
    /// current account, without being linked to it: like Lisa's sign-in and the joint account.
    /// </summary>
    public async Task AddBobsLoginAsync(string iban = FakeTransferBank.PayingIban, RemoteAccountType type = RemoteAccountType.Giro, long? linked = null)
    {
        await using var db = await Host.System.CreateDbContextAsync();
        var login = new BankLogin
        {
            OwnerUserId = Bob,
            ConnectorType = "ing",
            DisplayName = "ING Bob",
            EncryptedCredentials = BankSyncRunner.EncodeCredentials(Host.Services.GetRequiredService<SecretsProtector>(), "bob-user", "bob-pin"),
        };
        login.Accounts.Add(new BankLoginAccount { RemoteId = iban, Name = "Gemeinschaftskonto", Type = type, Iban = iban, Currency = "EUR", LinkedAccountId = linked });
        db.BankLogins.Add(login);
        await db.SaveChangesAsync();
        BobLoginId = login.Id;
    }

    public static string AccountId => AccessWorld.AccountWp.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public string Token(string sub = FakeIdp.AliceSub, string aud = Audience, string? scope = "openid payments.create", string? azp = Client) =>
        _idp.AccessToken(sub, aud: aud, scope: scope, azp: azp);

    public static Dictionary<string, object?> Request(string amount = "20.00", string purpose = "Rechnung 1", bool allowDuplicate = false) => new(StringComparer.Ordinal)
    {
        ["accountId"] = AccountId,
        ["recipient"] = Recipient,
        ["iban"] = PayeeIban,
        ["amount"] = amount,
        ["currency"] = "EUR",
        ["purpose"] = purpose,
        ["executionDate"] = DateTime.UtcNow.AddDays(14).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        ["allowDuplicate"] = allowDuplicate,
    };

    public async Task<(HttpStatusCode Status, JsonElement Json)> SendAsync(HttpMethod method, string path, object? body = null, string? token = null)
    {
        using var client = Host.CreateClient();
        using var request = new HttpRequestMessage(method, "/api/payments/v1" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? Token());
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode != HttpStatusCode.InternalServerError, string.Join("\n", Host.LoggedProblems));
        return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    public Task<(HttpStatusCode Status, JsonElement Json)> PutAsync(Guid id, object body, string? token = null) =>
        SendAsync(HttpMethod.Put, "/payments/" + id.ToString("D"), body, token);

    public Task<(HttpStatusCode Status, JsonElement Json)> GetAsync(Guid id, string? token = null) =>
        SendAsync(HttpMethod.Get, "/payments/" + id.ToString("D"), null, token);

    /// <summary>Creates a payment and waits until it isn't running any more.</summary>
    public async Task<Payment> PayAsync(string purpose = "Rechnung 1", string amount = "20.00")
    {
        var id = Guid.NewGuid();
        var (status, json) = await PutAsync(id, Request(amount, purpose));
        Assert.True(status == HttpStatusCode.Accepted, json.ToString());
        return await DoneAsync(id);
    }

    public async Task<Payment> DoneAsync(Guid id, string? owner = null)
    {
        await Service.WhenDoneAsync(id).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, Bank.OpenBrowsers);
        return (await Store.GetAsync(owner ?? Alice, id))!;
    }

    /// <summary>Bob pays from the shared account and waits until it isn't running any more.</summary>
    public async Task<Payment> BobPaysAsync(string purpose = "Rechnung 1", string amount = "20.00")
    {
        var id = Guid.NewGuid();
        var (status, json) = await PutAsync(id, Request(amount, purpose), Token(FakeIdp.BobSub));
        Assert.True(status == HttpStatusCode.Accepted, json.ToString());
        return await DoneAsync(id, Bob);
    }

    /// <summary>Waits for a condition of the stored payment.</summary>
    public async Task<Payment> WaitAsync(Guid id, Func<Payment, bool> when)
    {
        for (var i = 0; i < 1500; i++)
        {
            if (await Store.GetAsync(Alice, id) is { } p && when(p)) return p;
            await Task.Delay(5);
        }
        throw new TimeoutException($"still {(await Store.GetAsync(Alice, id))?.State}");
    }

    public void Dispose()
    {
        Host.Dispose();
        _idp.Dispose();
        Logs.Dispose();
    }
}
