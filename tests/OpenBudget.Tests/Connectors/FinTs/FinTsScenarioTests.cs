#pragma warning disable CA2000 // test harness: lifetimes are owned by the test
using System.Globalization;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenBudget.Connectors;
using OpenBudget.Connectors.FinTs;
using Xunit;

namespace OpenBudget.Tests.Connectors.FinTs;

/// <summary>The client against a bank that follows the protocol rules: synthetic scenarios beyond the recordings.</summary>
public sealed class FinTsScenarioTests
{
    private const string Pin = "SECRETPIN1";

    private sealed class Rig : IDisposable
    {
        private readonly FinTsBankConfig _config;
        private readonly FinTsOptions _options;
        private readonly TimeProvider _clock;
        private readonly CapturingLogger _logger = new();

        public Rig(Action<SyntheticBank>? setup = null, FinTsOptions? options = null, bool updInventory = false, TimeProvider? clock = null, string? probe = null, string? fallbackBic = null)
        {
            Bank = new SyntheticBank { Pin = Pin };
            setup?.Invoke(Bank);
            Server = new MockFinTsServer(Bank.Respond);
            _options = options ?? FinTsHarness.Options;
            _config = new FinTsBankConfig("test", "Test Bank", "test", SyntheticBank.Blz, new Uri("https://bank.invalid/fints"));
            if (updInventory) _config = _config with { UpdInventory = true };
            if (probe != null) _config = _config with { ProbeSecurityFunction = probe };
            if (fallbackBic != null) _config = _config with { FallbackBic = fallbackBic };
            _clock = clock ?? TimeProvider.System;
        }

        public SyntheticBank Bank { get; }

        public MockFinTsServer Server { get; }

        public IReadOnlyList<string> Logs => _logger.Lines;

        public ConnectorCredentials Credentials { get; set; } = new("testuser", Pin);

        public IBankConnector NewConnector() =>
            FinTsConnector.Registration(_config, _options).Create(new ConnectorContext(new BankHttpClient(Server), _clock, _logger));

        /// <summary>The session a previous login would have left: bank parameters, system id and TAN method.</summary>
        public ConnectorSession Seed(string tanMethod)
        {
            var session = new ConnectorSession();
            session.Values[FinTsClient.SystemIdKey] = SyntheticBank.AssignedSystemId;
            session.Values[FinTsClient.TanMethodKey] = tanMethod;
            session.Values[FinTsClient.BpdKey] = Bank.BpdText;
            session.Values[FinTsClient.UpdKey] = Bank.UpdText;
            return session;
        }

        public async Task<(IBankConnector Connector, ConnectorStep<ConnectorSession?> Step, List<ConnectorChallenge> Challenges)> LoginAsync(
            ConnectorSession? session, Func<ConnectorChallenge, string?>? answerer = null)
        {
            var connector = NewConnector();
            var (step, challenges) = await FinTsHarness.DriveAsync(a => connector.LoginAsync(Credentials, session, a, default), answerer);
            return (connector, step, challenges);
        }

        public void Dispose() => Server.Dispose();
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }

    private static string SegmentNames(MockRequest r) => string.Join(' ', r.Segments.Select(s => s.Name + "v" + s.Version));

    // ---------------------------------------------------------------- login

    [Fact]
    public async Task First_login_discovers_the_method_synchronizes_the_system_id_and_reuses_both_next_time()
    {
        using var rig = new Rig();
        var (connector, step, challenges) = await rig.LoginAsync(null);

        Assert.Empty(challenges);
        Assert.Equal(StepStatus.Done, step.Status);
        Assert.Equal(1, rig.Bank.SyncCount);
        Assert.Equal(["999", "940", "940", "940"], rig.Server.Requests.Select(r => r.SecurityFunction), StringComparer.Ordinal);
        Assert.Equal("HKIDNv2 HKVVBv3", SegmentNames(rig.Server.Requests[0]));
        Assert.Contains("HKSYNv3", SegmentNames(rig.Server.Requests[1]), StringComparison.Ordinal);
        Assert.Equal("HKEND", rig.Server.Requests[2].Segments[0].Name);
        var session = (await connector.LogoutAsync(default))!;
        Assert.Equal(SyntheticBank.AssignedSystemId, session.Values[FinTsClient.SystemIdKey]);
        Assert.Equal("940", session.Values[FinTsClient.TanMethodKey]);
        Assert.Equal(SyntheticBank.AssignedSystemId, rig.Server.Requests[3].SystemId);

        // Next login: no discovery, no synchronization, cached parameter versions are announced.
        var before = rig.Server.Requests.Count;
        var (again, step2, _) = await rig.LoginAsync(session);
        Assert.Equal(StepStatus.Done, step2.Status);
        var first = rig.Server.Requests[before];
        Assert.Equal("940", first.SecurityFunction);
        Assert.Equal("HKIDNv2 HKVVBv3 HKTANv7", SegmentNames(first));
        Assert.Equal("7", first.Segments[1].Element(0)); // BPD version
        Assert.Equal("5", first.Segments[1].Element(1)); // UPD version
        Assert.Equal(1, rig.Bank.SyncCount);
        await again.LogoutAsync(default);
    }

    // ---------------------------------------------------------------- TAN devices

    [Fact]
    public void Sparkasse_push_tan_is_decoupled_and_demands_a_device_name()
    {
        var bpd = FinTsWire.Parse("HITANS:142:7:3+1+1+1+N:N:0:923:2:pushTAN-cas:Decoupled::pushTAN 2.0:::Aufforderung:2048:J:2:N:0:0:N:N:00:2:N:5:180:1:1:J:J'");
        var method = Assert.Single(FinTsBankData.Create(bpd, []).Methods);
        Assert.Equal(("923", "pushTAN 2.0", true, true, 180), (method.Id, method.Name, method.Decoupled, method.MediumRequired, method.MaxPolls));
    }

    [Fact]
    public async Task The_only_active_device_is_named_in_every_TAN_request_and_kept()
    {
        using var rig = new Rig(b => { b.UseMedia("Jo's phone: ü"); b.InitTan = TanMode.Decoupled; b.UseCamt(); b.UseBalance(); }, fallbackBic: "TESTDEFFXXX");
        var (connector, step, challenges) = await rig.LoginAsync(null);

        Assert.Equal(StepStatus.Done, step.Status);
        // Only the real login asks for an approval, not the synchronization or the device list.
        Assert.All(challenges, c => Assert.Equal("ORDER1", c.Reference));
        Assert.Equal(rig.Bank.PollCount, challenges.Count);
        Assert.Equal(1, rig.Bank.SyncCount);
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        var (refresh, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default));
        Assert.Equal(StepStatus.Done, refresh.Status);
        var session = (await connector.LogoutAsync(default))!;
        Assert.Equal("Jo's phone: ü", session.Values[FinTsClient.TanMediumKey]);

        var before = rig.Server.Requests.Count;
        var (again, step2, _) = await rig.LoginAsync(session);
        Assert.Equal(StepStatus.Done, step2.Status);
        Assert.DoesNotContain(rig.Server.Requests.Skip(before), r => r.Segments.Any(s => s.Name == "HKTAB"));
        await again.LogoutAsync(default);
    }

    [Fact]
    public async Task Among_several_devices_the_user_chooses()
    {
        using var rig = new Rig(b => b.UseMedia("Phone", "Tablet"));
        var (connector, step, challenges) = await rig.LoginAsync(null, _ => "Tablet");

        Assert.Equal(StepStatus.Done, step.Status);
        Assert.Equal(["Phone", "Tablet"], Assert.Single(challenges).Options.Select(o => o.Id), StringComparer.Ordinal);
        Assert.Equal("Tablet", (await connector.LogoutAsync(default))!.Values[FinTsClient.TanMediumKey]);
    }

    [Fact]
    public async Task A_replaced_device_is_looked_up_again()
    {
        using var rig = new Rig(b => b.UseMedia("New phone"));
        var session = rig.Seed("940");
        session.Values[FinTsClient.TanMediumKey] = "Old phone";
        var (connector, step, _) = await rig.LoginAsync(session);

        Assert.Equal(StepStatus.Done, step.Status);
        Assert.Equal("New phone", (await connector.LogoutAsync(default))!.Values[FinTsClient.TanMediumKey]);
    }

    [Fact]
    public async Task A_settled_login_without_a_device_name_stays_as_it_is()
    {
        using var rig = new Rig(b => b.BpdText = SyntheticBank.DefaultBpd.Replace(":00:0:N::999", ":00:2:N::999", StringComparison.Ordinal));
        var (connector, step, _) = await rig.LoginAsync(rig.Seed("940"));

        Assert.Equal(StepStatus.Done, step.Status);
        Assert.Equal(["4", "HKIDN"], Assert.Single(rig.Server.Requests).Segments.Single(s => s.Name == "HKTAN").Elements.Select(e => e[0]), StringComparer.Ordinal);
        await connector.LogoutAsync(default);
    }

    /// <summary>An ING-like bank: only HITANS version 1 (method 900, PIN only) and 999 refused with 9010.</summary>
    private static void IngLike(SyntheticBank b)
    {
        b.RejectOneStep = true;
        b.AllowedMethods = ["900"];
        b.BpdText = "HIBPA:3:3:4+9+280:12345678+Test Bank+0+1+220:300+200'"
            + "HIPINS:4:1:4+1+1+0+5:64:6:Alias::HKCAZ:N:HKSAL:N:HKTAN:N'"
            + "HITANS:5:1:4+1+1+0+J:N:0:0:900:2:iTAN:iTAN:6:1:Index:3:1:N:N'"
            + "HISALS:7:5:4+1+1+0'"
            + "HICAZS:9:1:4+1+1+0+390:N:N:urn?:iso?:std?:iso?:20022?:tech?:xsd?:camt.052.001.02'";
    }

    [Fact]
    public async Task Ing_like_bank_is_never_sent_the_one_step_placeholder_nor_HKTAN()
    {
        using var rig = new Rig(IngLike, probe: "900");
        var (connector, step, challenges) = await rig.LoginAsync(null);

        Assert.Empty(challenges);
        Assert.Equal(StepStatus.Done, step.Status);
        Assert.All(rig.Server.Requests, r => Assert.Equal("900", r.SecurityFunction));
        Assert.DoesNotContain(rig.Server.Requests, r => r.Segments.Any(s => s.Name == "HKTAN"));
        Assert.Equal(1, rig.Bank.SyncCount);
        var session = (await connector.LogoutAsync(default))!;
        Assert.Equal("900", session.Values[FinTsClient.TanMethodKey]);
    }

    [Fact]
    public async Task One_step_probe_refused_by_the_bank_logs_the_outgoing_structure_without_secrets()
    {
        using var rig = new Rig(IngLike);
        var (_, step, _) = await rig.LoginAsync(null);

        Assert.NotEqual(StepStatus.Done, step.Status);
        var line = Assert.Single(rig.Logs, l => l.StartsWith("FinTS dialog init refused", StringComparison.Ordinal));
        Assert.Contains("9010", line, StringComparison.Ordinal);
        Assert.Contains("sf=999", line, StringComparison.Ordinal);
        Assert.Contains("HKIDNv2[4] HKVVBv3[5]", line, StringComparison.Ordinal);
        Assert.DoesNotContain(Pin, line, StringComparison.Ordinal);
        Assert.DoesNotContain("testuser", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(5000)]
    public async Task Transactions_are_asked_from_a_date_inside_the_banks_window(int? daysBack)
    {
        // Baader: no date, or one older than HICAZS's storage period, is refused with 9210.
        using var rig = new Rig(b => { b.StatementWindowDays = 390; b.UseCamt(); b.UseBalance(); }, fallbackBic: "TESTDEFFXXX");
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"));
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        DateOnly? since = daysBack is { } d ? DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-d) : null;
        var (step, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, since, a, default), _ => null);
        Assert.Equal(StepStatus.Done, step.Status);
        Assert.NotEmpty(step.Value!.Transactions);
        await connector.LogoutAsync(default);
    }

    [Fact]
    public async Task Camt_names_the_fallback_bic_when_the_upd_has_none()
    {
        // PSD (Atruvia): savings and shares accounts come without a BIC; an empty one is a missing mandatory field (9160).
        using var rig = new Rig(b => { b.RequireBic = true; b.UseCamt(); b.UseBalance(); }, fallbackBic: "TESTDEFFXXX");
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"));
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        var (step, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default), _ => null);
        Assert.Equal(StepStatus.Done, step.Status);
        await connector.LogoutAsync(default);
        Assert.NotNull(FinTsBanks.PsdNuernberg.FallbackBic);
    }

    [Fact]
    public async Task Hktan_process_4_names_the_job_it_belongs_to()
    {
        using var rig = new Rig();
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"));
        var tan = rig.Server.Requests[0].Segments.Single(s => s.Name == "HKTAN");
        Assert.Equal(["4"], tan.Deg(0));
        Assert.Equal("HKIDN", tan.Element(1));
        await connector.LogoutAsync(default);
    }

    [Fact]
    public async Task Wrong_pin_fails_and_marks_the_credentials_as_rejected_without_echoing_them()
    {
        using var rig = new Rig();
        rig.Credentials = new ConnectorCredentials("testuser", "WRONGPIN99");
        var (_, step, _) = await rig.LoginAsync(rig.Seed("940"));
        Assert.Equal(StepStatus.Failed, step.Status);
        Assert.True(step.CredentialsRejected);
        Assert.Contains("9931", step.FailureReason, StringComparison.Ordinal);
        Assert.DoesNotContain("WRONGPIN99", step.FailureReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Product_registration_is_required_and_nothing_is_sent_without_it()
    {
        using var rig = new Rig(options: new FinTsOptions(null, "1.0.0"));
        var (_, step, _) = await rig.LoginAsync(null);
        Assert.Equal(StepStatus.Failed, step.Status);
        Assert.Contains("FinTS product registration not configured", step.FailureReason, StringComparison.Ordinal);
        Assert.Contains("OPENBUDGET_FINTS_PRODUCT_ID", step.FailureReason, StringComparison.Ordinal);
        Assert.Empty(rig.Server.Requests);
    }

    [Fact]
    public void Product_id_comes_from_configuration_only()
    {
        var empty = FinTsOptions.FromConfiguration(new ConfigurationBuilder().Build());
        Assert.False(empty.IsConfigured);
        var set = FinTsOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal) { [FinTsOptions.ProductIdVariable] = " TEST-ID " }).Build());
        Assert.True(set.IsConfigured);
        Assert.Equal("TEST-ID", set.ProductId);
        Assert.NotEmpty(set.ProductVersion);
    }

    [Fact]
    public async Task Product_id_and_version_are_sent_in_hkvvb()
    {
        using var rig = new Rig();
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"));
        var hkvvb = rig.Server.Requests[0].Segments.Single(s => s.Name == "HKVVB");
        Assert.Equal(FinTsHarness.FakeProductId, hkvvb.Element(3));
        Assert.Equal("9.9.9", hkvvb.Element(4));
        await connector.LogoutAsync(default);
    }

    [Fact]
    public async Task Http_failure_is_reported_without_details_of_the_exchange()
    {
        using var rig = new Rig();
        rig.Server.FailWith = HttpStatusCode.ServiceUnavailable;
        var (_, step, _) = await rig.LoginAsync(rig.Seed("940"));
        Assert.Equal(StepStatus.Failed, step.Status);
        Assert.Contains("HTTP 503", step.FailureReason, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- TAN

    [Fact]
    public async Task Several_tan_methods_become_a_choice_challenge()
    {
        using var rig = new Rig(b => b.AllowedMethods = ["930", "931"]);
        var (connector, step, challenges) = await rig.LoginAsync(null, c => c.Kind == ChallengeKind.Choice ? "931" : null);

        Assert.Equal(StepStatus.Done, step.Status);
        var choice = Assert.Single(challenges);
        Assert.Equal(ChallengeKind.Choice, choice.Kind);
        Assert.Equal([("930", "smsTAN"), ("931", "chipTAN")], choice.Options.Select(o => (o.Id, o.Label)));
        var session = (await connector.LogoutAsync(default))!;
        Assert.Equal("931", session.Values[FinTsClient.TanMethodKey]);
    }

    [Fact]
    public async Task An_unknown_choice_answer_fails()
    {
        using var rig = new Rig(b => b.AllowedMethods = ["930", "931"]);
        var (_, step, _) = await rig.LoginAsync(null, _ => "777");
        Assert.Equal(StepStatus.Failed, step.Status);
        Assert.Contains("Unknown TAN method", step.FailureReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Decoupled_login_polls_until_the_user_approves()
    {
        using var rig = new Rig(b => { b.InitTan = TanMode.Decoupled; b.PendingPolls = 2; });
        var (connector, step, challenges) = await rig.LoginAsync(rig.Seed("940"), _ => null);

        Assert.Equal(StepStatus.Done, step.Status);
        Assert.Equal(3, challenges.Count);
        Assert.All(challenges, c => Assert.Equal(ChallengeKind.Approval, c.Kind));
        Assert.All(challenges, c => Assert.True(challenges[0].IsSameQuestion(c)));
        Assert.Equal(3, rig.Bank.PollCount);

        var polls = rig.Server.Requests.Where(r => r.Segments.Any(s => s.Name == "HKTAN" && s.Element(0) == "S")).ToList();
        Assert.Equal(3, polls.Count);
        Assert.All(polls, p =>
        {
            var tan = p.Segments.Single(s => s.Name == "HKTAN");
            Assert.Equal(7, tan.Version);
            Assert.Equal("ORDER1", tan.Element(4));
            Assert.Equal(["HKTAN"], p.Segments.Select(s => s.Name), StringComparer.Ordinal);
        });
        Assert.NotEmpty(connector.ConnectorType);
        Assert.Single(await connector.ListAccountsAsync(default), a => a.Type == RemoteAccountType.Giro);
        await connector.LogoutAsync(default);
    }

    [Fact]
    public async Task Decoupled_approval_that_never_comes_ends_after_the_banks_poll_limit()
    {
        using var rig = new Rig(b =>
        {
            b.InitTan = TanMode.Decoupled;
            b.NeverApprove = true;
            b.BpdText = SyntheticBank.DefaultBpd.Replace(SyntheticBank.MethodV7("940", "Test App", decoupled: true), SyntheticBank.MethodV7("940", "Test App", decoupled: true, maxPolls: 4), StringComparison.Ordinal);
        });
        var (_, step, challenges) = await rig.LoginAsync(rig.Seed("940"), _ => null);

        Assert.Equal(StepStatus.Failed, step.Status);
        Assert.Contains("did not arrive in time", step.FailureReason, StringComparison.Ordinal);
        Assert.Equal(4, challenges.Count);
    }

    [Fact]
    public async Task Decoupled_approval_for_a_job_delivers_the_data_after_the_polls()
    {
        using var rig = new Rig(b => { b.JobTan = TanMode.Decoupled; b.PendingPolls = 1; b.UseCamt(); b.UseBalance(); });
        var (connector, login, _) = await rig.LoginAsync(rig.Seed("940"));
        Assert.Equal(StepStatus.Done, login.Status);
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);

        var (step, challenges) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default), _ => null);
        Assert.Equal(StepStatus.Done, step.Status);
        Assert.Equal(4, challenges.Count); // the bank approves every job (HKCAZ, HKSAL) separately: two polls each
        Assert.Equal(1234.56m, step.Value!.Balance);
        Assert.Equal(2, step.Value.Transactions.Count);

        // HKCAZ went out together with HKTAN process 4 for it (HIPINS says J).
        var request = rig.Server.Requests.First(r => r.Segments.Any(s => s.Name == "HKCAZ"));
        Assert.Equal("HKCAZv1 HKTANv7", SegmentNames(request));
        Assert.Equal("HKCAZ", request.Segments[1].Element(1));
        await connector.LogoutAsync(default);
    }

    [Fact]
    public async Task Tan_entry_becomes_a_code_challenge_and_the_tan_travels_in_the_signature()
    {
        using var rig = new Rig(b =>
        {
            b.AllowedMethods = ["930"];
            b.JobTan = TanMode.Code;
            b.UseCamt();
            b.UseBalance();
        });
        var (connector, login, _) = await rig.LoginAsync(rig.Seed("930"));
        Assert.Equal(StepStatus.Done, login.Status);
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);

        var (step, challenges) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default), _ => rig.Bank.TanCode);
        Assert.Equal(StepStatus.Done, step.Status);
        Assert.Equal(2, challenges.Count); // one TAN per job (HKCAZ, HKSAL)
        var code = challenges[0];
        Assert.Equal(ChallengeKind.Code, code.Kind);
        Assert.Equal("Enter the TAN sent to you by SMS (smsTAN). Bitte die TAN eingeben\nDanke", code.Message);
        Assert.Equal(6, code.Length);
        Assert.True(code.Numeric);

        var withTan = rig.Server.Requests.First(r => r.Tan != null);
        Assert.Equal(rig.Bank.TanCode, withTan.Tan);
        Assert.Equal(Pin, withTan.Pin);
        var hktan = Assert.Single(withTan.Segments);
        Assert.Equal((6, "2", "ORDER1"), (hktan.Version, hktan.Element(0), hktan.Element(4)));
        await connector.LogoutAsync(default);
    }

    [Fact]
    public async Task A_wrong_tan_fails_the_refresh_with_the_banks_reason()
    {
        using var rig = new Rig(b => { b.AllowedMethods = ["930"]; b.JobTan = TanMode.Code; b.UseCamt(); });
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("930"));
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        var (step, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default), _ => "000000");
        Assert.Equal(StepStatus.Failed, step.Status);
        Assert.Contains("9941", step.FailureReason, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- business transactions

    [Fact]
    public async Task Touchdown_paging_over_two_pages_collects_everything()
    {
        using var rig = new Rig(b =>
        {
            b.UseBalance();
            b.Handlers["HKCAZ"] = (s, rb, _) =>
            {
                var second = s.Element(6) == "TD1";
                var doc = SyntheticBank.Camt(second
                    ? ("BOOK", "DBIT", "2.00", "2026-11-04", "Page Two", "Second", "P2")
                    : ("BOOK", "DBIT", "1.00", "2026-11-03", "Page One", "First", "P1"));
                rb.Segment("HICAZ", 1, s.Number, "x", "urn?:iso?:std?:iso?:20022?:tech?:xsd?:camt.052.001.02", SyntheticBank.Bin(doc));
                rb.Codes(s.Number, second ? "0020::Ausgeführt." : "3040::Weitere Informationen liegen vor.:TD1");
            };
        });
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"), _ => null);
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        var (step, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default), _ => null);

        Assert.Equal(StepStatus.Done, step.Status);
        Assert.Equal(["P1", "P2"], step.Value!.Transactions.Select(t => t.BankTransactionId), StringComparer.Ordinal);
        var requests = rig.Server.Requests.Where(r => r.Segments.Any(s => s.Name == "HKCAZ")).ToList();
        Assert.Equal(2, requests.Count);
        var second = requests[1].Segments.Single(s => s.Name == "HKCAZ");
        Assert.Equal("TD1", second.Element(6));
        await connector.LogoutAsync(default);
    }

    [Fact]
    public async Task Mt940_is_used_when_the_bank_has_no_hkcaz()
    {
        using var rig = new Rig(b =>
        {
            b.BpdText = b.BpdText.Replace("HICAZS:9:1:4+1+1+0+390:N:N:urn?:iso?:std?:iso?:20022?:tech?:xsd?:camt.052.001.02'", string.Empty, StringComparison.Ordinal);
            b.UseBalance();
            b.Handlers["HKKAZ"] = (s, rb, _) => rb.Segment(
                "HIKAZ", 7, s.Number,
                SyntheticBank.Bin(":20:X\r\n:25:12345678/1234567\r\n:60F:C261031EUR100,00\r\n:61:2611031103D12,30NMSCNONREF//BANKREF1\r\n:86:177?00Lastschrift?20Coffee beans?32Example Roaster\r\n:62F:C261103EUR87,70\r\n-"),
                SyntheticBank.Bin(":20:Y\r\n:25:12345678/1234567\r\n:28C:0\r\n:60F:C261103EUR87,70\r\n:61:261109D4,00NMSCNONREF\r\n:86:177?00Kartenzahlung?20Reserved?32Example Cafe\r\n:62F:C261109EUR83,70\r\n-"));
        });
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"), _ => null);
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        var (step, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, new DateOnly(2026, 11, 1), a, default), _ => null);

        Assert.Equal(StepStatus.Done, step.Status);
        var txs = step.Value!.Transactions;
        Assert.Equal(2, txs.Count);
        Assert.Equal((-12.30m, true, "Example Roaster", "Coffee beans", "BANKREF1"), (txs[0].Amount, txs[0].Booked, txs[0].Name, txs[0].Purpose, txs[0].BankTransactionId));
        Assert.Equal((-4.00m, false, "Example Cafe"), (txs[1].Amount, txs[1].Booked, txs[1].Name));
        var request = rig.Server.Requests.Last(r => r.Segments.Any(s => s.Name == "HKKAZ")).Segments.Single(s => s.Name == "HKKAZ");
        Assert.Equal(7, request.Version);
        Assert.Equal("20261101", request.Element(2));
        Assert.DoesNotContain(rig.Server.Requests, r => r.Segments.Any(s => s.Name == "HKCAZ"));
        await connector.LogoutAsync(default);
    }

    [Fact]
    public async Task Depot_positions_come_from_hkwpd()
    {
        using var rig = new Rig(b => b.Handlers["HKWPD"] = (s, rb, _) => rb.Segment(
            "HIWPD", 6, s.Number,
            SyntheticBank.Bin(":16R:GENL\r\n:16S:GENL\r\n:16R:FIN\r\n:35B:ISIN XX0000000001/DE/A0EXAM\r\nExample World ETF\r\n:90B::MRKT//ACTU/EUR100,25\r\n:93B::AGGR//UNIT/10,5\r\n:19A::HOLD//EUR1052,63\r\n:16S:FIN\r\n-")));
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"), _ => null);
        var depot = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Depot);
        var (step, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(depot, null, a, default), _ => null);

        Assert.Equal(StepStatus.Done, step.Status);
        var position = Assert.Single(step.Value!.Positions);
        Assert.Equal(("XX0000000001", 10.5m, 100.25m), (position.Isin, position.Quantity, position.Price));
        Assert.Equal(1052.63m, step.Value.Balance);
        Assert.Empty(step.Value.Transactions);
        var request = rig.Server.Requests.Last(r => r.Segments.Any(s => s.Name == "HKWPD")).Segments.Single(s => s.Name == "HKWPD");
        Assert.Equal(6, request.Version);
        Assert.Equal($"{SyntheticBank.DepotAccount}::280:{SyntheticBank.Blz}", string.Join(':', request.Deg(0)));
        await connector.LogoutAsync(default);
    }

    [Fact]
    public async Task Electronic_statements_are_downloaded_once_per_identifier()
    {
        var clock = new TestClock();
        clock.Set(new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc));
        using var rig = new Rig(b => b.Handlers["HKEKA"] = (s, rb, _) =>
        {
            if (s.Element(3) == "2026")
                rb.Segment("HIEKA", 5, s.Number, "3", "20261001:20261031", "20261031", "2026", "10", SyntheticBank.Bin("%PDF-1.4\n(synthetic statement)\n%%EOF\n"));
            else
                rb.Codes(s.Number, "3010::Keine Einträge.");
        }, clock: clock);
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"), _ => null);
        var accounts = (await connector.ListAccountsAsync(default)).Where(a => a.Type == RemoteAccountType.Giro).ToList();

        var (step, _) = await FinTsHarness.DriveAsync(a => connector.FetchStatementsAsync(accounts, new HashSet<string>(StringComparer.Ordinal), a, default), _ => null);
        Assert.Equal(StepStatus.Done, step.Status);
        var statement = Assert.Single(step.Value!);
        Assert.Equal($"eka:{SyntheticBank.Iban}:2026-10", statement.Identifier);
        Assert.Equal(new DateOnly(2026, 10, 31), statement.Date);
        Assert.StartsWith("%PDF", System.Text.Encoding.Latin1.GetString(statement.Content), StringComparison.Ordinal);
        var requests = rig.Server.Requests.SelectMany(r => r.Segments).Where(s => s.Name == "HKEKA").ToList();
        Assert.Equal(["2026", "2025"], requests.Select(r => r.Element(3)), StringComparer.Ordinal);
        Assert.All(requests, r => Assert.Equal("3", r.Element(1)));
        Assert.Equal(5, requests[0].Version);

        var known = new HashSet<string>(StringComparer.Ordinal) { statement.Identifier };
        var (again, _) = await FinTsHarness.DriveAsync(a => connector.FetchStatementsAsync(accounts, known, a, default), _ => null);
        Assert.Empty(again.Value!);
        Assert.Equal(1, rig.Server.Requests.SelectMany(r => r.Segments).Count(s => s.Name == "HKEKA" && s.Element(3) == "2026") - 1);
        await connector.LogoutAsync(default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pdf_only_statements_are_asked_for_by_number_until_there_is_none(bool refuseMissing)
    {
        var clock = new TestClock();
        clock.Set(new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc));
        var available = new HashSet<string>(StringComparer.Ordinal) { "2025-11", "2025-12", "2026-1", "2026-2" };
        using var rig = new Rig(b =>
        {
            b.BpdText = b.BpdText.Replace("HIEKAS:12:5:4+1+1+0+N:N:N:3'", "HIEKAS:12:3:4+1+1+0+J:J:N:1'HIEKPS:13:1:4+1+1+0+J:J:N'", StringComparison.Ordinal);
            b.UpdText = b.UpdText.Replace("+HKEKA:1'", "+HKEKA:1+HKEKP:1'", StringComparison.Ordinal);
            b.Handlers["HKEKP"] = (s, rb, _) =>
            {
                if (available.Contains($"{s.Element(2)}-{s.Element(1)}"))
                    rb.Segment("HIEKP", 1, s.Number, SyntheticBank.Bin(Convert.ToBase64String("%PDF-1.4\n(synthetic)"u8.ToArray())));
                else
                    rb.Codes(s.Number, refuseMissing ? "9010::Auszug nicht vorhanden." : "3010::Keine Einträge.");
            };
        }, clock: clock);
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"), _ => null);
        var accounts = (await connector.ListAccountsAsync(default)).Where(a => a.Type == RemoteAccountType.Giro).ToList();
        var known = new HashSet<string>(StringComparer.Ordinal);

        var (step, _) = await FinTsHarness.DriveAsync(a => connector.FetchStatementsAsync(accounts, known, a, default), _ => null);
        Assert.Equal(StepStatus.Done, step.Status);
        var prefix = $"ekp:{SyntheticBank.Iban}:";
        Assert.Equal(["2025-11", "2025-12", "2026-1", "2026-2"], step.Value!.Select(s => s.Identifier[prefix.Length..]), StringComparer.Ordinal);
        Assert.All(step.Value!, s => Assert.StartsWith("%PDF", System.Text.Encoding.Latin1.GetString(s.Content), StringComparison.Ordinal));

        // Next time only the numbers after the last known ones are asked for.
        known.UnionWith(step.Value!.Select(s => s.Identifier));
        available.Add("2026-3");
        var before = rig.Server.Requests.Count;
        var (again, _) = await FinTsHarness.DriveAsync(a => connector.FetchStatementsAsync(accounts, known, a, default), _ => null);
        Assert.Equal(prefix + "2026-3", Assert.Single(again.Value!).Identifier);
        Assert.Equal(["2025-13", "2026-3", "2026-4"],
            rig.Server.Requests.Skip(before).SelectMany(r => r.Segments).Where(s => s.Name == "HKEKP").Select(s => $"{s.Element(2)}-{s.Element(1)}"), StringComparer.Ordinal);
        await connector.LogoutAsync(default);
    }

    [Theory]
    [InlineData("Kontoauszug 10/2026\nKontostand am 30.09.2026, Auszug Nr. 9\nKontostand am 31.10.2026 um 20:03 Uhr\nab 05.11.2026", "2026-10-31")]
    [InlineData("Buchung 02.10.2026\nBuchung 28.10.2026\ngültig ab 01.01.2027", "2026-10-28")]
    [InlineData("kein Datum", "2026-11-09")]
    public void The_date_of_a_pdf_statement_is_read_from_its_text(string text, string expected) =>
        Assert.Equal(expected, FinTsPdfStatement.DateIn(text, 2026, new DateOnly(2026, 11, 9)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    [Fact]
    public async Task A_bank_without_statements_yields_none()
    {
        using var rig = new Rig(b => b.BpdText = b.BpdText.Replace("HIEKAS:12:5:4+1+1+0+N:N:N:3'", string.Empty, StringComparison.Ordinal));
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"), _ => null);
        var accounts = await connector.ListAccountsAsync(default);
        var (step, _) = await FinTsHarness.DriveAsync(a => connector.FetchStatementsAsync(accounts, new HashSet<string>(StringComparer.Ordinal), a, default), _ => null);
        Assert.Empty(step.Value!);
        Assert.DoesNotContain(rig.Server.Requests, r => r.Segments.Any(s => s.Name == "HKEKA"));
    }

    [Fact]
    public async Task A_rejected_job_fails_the_refresh_with_code_and_text()
    {
        using var rig = new Rig(b => b.Unsupported.Add("HKCAZ"));
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"), _ => null);
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        var (step, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default), _ => null);
        Assert.Equal(StepStatus.Failed, step.Status);
        Assert.Contains("9120", step.FailureReason, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- UPD inventory

    private static string UpdWith(string inventory) =>
        SyntheticBank.DefaultUpd.Replace("HKEKA:1'", "HKEKA:1+{\"umsltzt\"?:\"" + inventory + "\"}'", StringComparison.Ordinal);

    [Fact]
    public async Task Unchanged_upd_inventory_skips_the_transaction_fetch_but_pending_rows_force_one()
    {
        using var rig = new Rig(b =>
        {
            b.UpdText = UpdWith("T1");
            b.UseBalance();
            b.Handlers["HKCAZ"] = (s, rb, _) => rb.Segment(
                "HICAZ", 1, s.Number, "x", "urn?:iso?:std?:iso?:20022?:tech?:xsd?:camt.052.001.02",
                SyntheticBank.Bin(SyntheticBank.Camt(("BOOK", "DBIT", "1.00", "2026-11-03", "Shop", "Buy", "B1"))));
        }, updInventory: true);
        var since = new DateOnly(2026, 11, 1);

        async Task<(ConnectorSession Session, AccountRefresh Refresh)> SyncAsync(ConnectorSession? session)
        {
            var (connector, login, _) = await rig.LoginAsync(session, _ => null);
            Assert.Equal(StepStatus.Done, login.Status);
            var giro = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
            var (step, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(giro, since, a, default), _ => null);
            return ((await connector.LogoutAsync(default))!, step.Value!);
        }

        var (s1, r1) = await SyncAsync(rig.Seed("940"));
        Assert.Single(r1.Transactions);
        Assert.Equal("T1|0", s1.Values[FinTsClient.InventoryKeyPrefix + SyntheticBank.Iban]);
        Assert.Equal("0", rig.Server.Requests[0].Segments.Single(s => s.Name == "HKVVB").Element(1)); // the UPD is asked for every time

        int camtRequests() => rig.Server.Requests.Count(r => r.Segments.Any(s => s.Name == "HKCAZ"));
        Assert.Equal(1, camtRequests());

        var (s2, r2) = await SyncAsync(s1);
        Assert.Equal(1, camtRequests());
        Assert.Empty(r2.Transactions);
        Assert.Null(r2.Balance);

        rig.Bank.UpdText = UpdWith("T2");
        var (s3, r3) = await SyncAsync(s2);
        Assert.Equal(2, camtRequests());
        Assert.Single(r3.Transactions);
        Assert.Equal("T2|0", s3.Values[FinTsClient.InventoryKeyPrefix + SyntheticBank.Iban]);

        // A first sync (no start date: nothing stored yet) never skips, whatever the marker says.
        var (connector, _, _) = await rig.LoginAsync(s3, _ => null);
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        var (full, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default), _ => null);
        Assert.Single(full.Value!.Transactions);
        Assert.Equal(3, camtRequests());

        // Pending rows are replaced on every sync, so a marker seen together with pending ones is not trusted.
        s3.Values[FinTsClient.InventoryKeyPrefix + SyntheticBank.Iban] = "T2|1";
        var (_, r4) = await SyncAsync(s3);
        Assert.Single(r4.Transactions);
        Assert.Equal(4, camtRequests());
    }

    [Fact]
    public async Task Without_the_atruvia_quirk_the_marker_is_ignored()
    {
        using var rig = new Rig(b => { b.UpdText = UpdWith("T1"); b.UseCamt(); b.UseBalance(); });
        var session = rig.Seed("940");
        session.Values[FinTsClient.InventoryKeyPrefix + SyntheticBank.Iban] = "T1|0";
        var (connector, _, _) = await rig.LoginAsync(session, _ => null);
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        var (step, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, new DateOnly(2026, 11, 1), a, default), _ => null);
        Assert.NotEmpty(step.Value!.Transactions);
    }

    // ---------------------------------------------------------------- hygiene

    [Fact]
    public async Task Logs_name_segments_and_codes_but_never_secrets_or_data()
    {
        using var rig = new Rig(b => { b.InitTan = TanMode.Decoupled; b.PendingPolls = 1; b.UseCamt(); b.UseBalance(); });
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"), _ => null);
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default), _ => null);
        await connector.LogoutAsync(default);

        var log = string.Join('\n', rig.Logs);
        Assert.Contains("HKIDN", log, StringComparison.Ordinal);
        Assert.Contains("3955", log, StringComparison.Ordinal);
        foreach (var secret in new[] { Pin, "testuser", SyntheticBank.Iban, SyntheticBank.Account, "Example Shop", SyntheticBank.AssignedSystemId, FinTsHarness.FakeProductId })
            Assert.DoesNotContain(secret, log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_request_goes_to_the_banks_url_as_base64_text()
    {
        using var rig = new Rig();
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"));
        Assert.Equal(new Uri("https://bank.invalid/fints"), rig.Server.LastUrl);
        await connector.LogoutAsync(default);
    }

    // ---------------------------------------------------------------- standing orders and scheduled transfers

    /// <summary>A bank that lists standing orders (HKCDB) and scheduled transfers (HKCSB) for the giro account.</summary>
    private static void WithOrders(SyntheticBank b, bool tan = false)
    {
        var flag = tan ? "J" : "N";
        b.BpdText = SyntheticBank.DefaultBpd.Replace("HKEKA:J'", $"HKEKA:J:HKCDB:{flag}:HKCSB:{flag}'", StringComparison.Ordinal)
            + "HICDBS:13:1:4+1+1+0+N'HICSBS:14:1:4+1+1+0+N:N'"
            + "HISPAS:15:1:4+1+1+0+J:J:N:N:sepade?:xsd?:pain.001.001.02.xsd:urn?:iso?:std?:iso?:20022?:tech?:xsd?:pain.001.001.03'";
        b.UpdText = SyntheticBank.DefaultUpd.Replace("+HKEKA:1'", "+HKEKA:1+HKCDB:1+HKCSB:1'", StringComparison.Ordinal);
        b.UseCamt();
        b.UseBalance();
    }

    private static readonly string NextMonth = DateTime.UtcNow.AddDays(40).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static void ServeOrders(SyntheticBank b)
    {
        // Standing orders over two pages: the second request carries the touchdown point after the padded format list.
        b.Handlers["HKCDB"] = (s, rb, _) =>
        {
            var second = s.Elements.Count > 2;
            var doc = second
                ? FinTsScheduledOrdersTests.Pain("2025-03-15", ("25.00", "Example Gym", "DE00000000000000000044", null, "Mitgliedschaft"))
                : FinTsScheduledOrdersTests.Pain("2024-01-01", ("850.00", "Example Landlord", "DE00000000000000000099", "TESTDEFF001", "Miete"));
            rb.Segment("HICDB", 1, s.Number, $"{SyntheticBank.Iban}", FinTsScheduledOrdersTests.Pain03, FinTsScheduledOrdersTests.Bin(doc),
                second ? "SO-2" : "SO-1", second ? "20250315:M:1:15" : "20240101:M:1:1");
            rb.Codes(s.Number, second ? "0020::Ausgeführt." : "3040::Weitere Daueraufträge vorhanden.:TD-SO");
        };
        b.Handlers["HKCSB"] = (s, rb, _) =>
        {
            rb.Segment("HICSB", 1, s.Number, $"{SyntheticBank.Iban}", FinTsScheduledOrdersTests.Pain03,
                FinTsScheduledOrdersTests.Bin(FinTsScheduledOrdersTests.Pain(NextMonth, ("99.90", "Example Shop", "DE00000000000000000033", null, "Rechnung 12"))), "T-1");
            rb.Codes(s.Number, "0020::Ausgeführt.");
        };
    }

    [Fact]
    public async Task Standing_orders_and_scheduled_transfers_come_with_the_refresh_over_touchdown_pages()
    {
        using var rig = new Rig(b => { WithOrders(b); ServeOrders(b); });
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"));
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        var (step, challenges) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default), _ => null);

        Assert.Equal(StepStatus.Done, step.Status);
        Assert.Empty(challenges);
        var refresh = step.Value!;
        Assert.Null(refresh.ScheduledError);
        Assert.Equal([ScheduledPaymentKind.Standing, ScheduledPaymentKind.Scheduled], refresh.ScheduledKinds);
        Assert.Equal(["SO-1", "SO-2", "T-1"], refresh.Scheduled!.Select(o => o.BankOrderId), StringComparer.Ordinal);
        Assert.Equal([ScheduledPaymentKind.Standing, ScheduledPaymentKind.Standing, ScheduledPaymentKind.Scheduled], refresh.Scheduled!.Select(o => o.Kind));
        Assert.Equal(-99.90m, refresh.Scheduled![2].Amount);
        Assert.Equal(2, refresh.Transactions.Count);

        var cdb = rig.Server.Requests.Where(r => r.Segments.Any(s => s.Name == "HKCDB")).Select(r => r.Segments.Single(s => s.Name == "HKCDB")).ToList();
        Assert.Equal(2, cdb.Count);
        // The newest pain.001 format the bank lists, one per request; the account by IBAN.
        Assert.Equal("urn:iso:std:iso:20022:tech:xsd:pain.001.001.03", cdb[0].Element(1));
        Assert.Equal(SyntheticBank.Iban, cdb[0].Component(0, 0));
        Assert.Equal(2, cdb[0].Elements.Count);
        Assert.Equal("TD-SO", cdb[1].Element(101)); // 99 format repetitions, maximum entries, touchdown point
        await connector.LogoutAsync(default);
    }

    [Fact]
    public async Task A_bank_without_order_lists_is_skipped_and_logged_once()
    {
        using var rig = new Rig(b => { b.UseCamt(); b.UseBalance(); });
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"));
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        for (var i = 0; i < 2; i++)
        {
            var (step, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default), _ => null);
            Assert.Equal(StepStatus.Done, step.Status);
            Assert.Null(step.Value!.Scheduled);
            Assert.Empty(step.Value.ScheduledKinds);
            Assert.Null(step.Value.ScheduledError);
        }
        Assert.DoesNotContain(rig.Server.Requests, r => r.Segments.Any(s => s.Name is "HKCDB" or "HKCSB"));
        Assert.Single(rig.Logs, l => l.Contains("standing order", StringComparison.Ordinal));
        await connector.LogoutAsync(default);
    }

    [Theory]
    [InlineData("HKCSB", ScheduledPaymentKind.Standing, "SO-1,SO-2")]
    [InlineData("HKCDB", ScheduledPaymentKind.Scheduled, "T-1")]
    public async Task A_refused_order_list_is_reported_without_failing_the_refresh_or_the_other_list(string refused, ScheduledPaymentKind read, string orders)
    {
        using var rig = new Rig(b => { WithOrders(b); ServeOrders(b); b.Unsupported.Add(refused); });
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"));
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        var (step, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default), _ => null);

        Assert.Equal(StepStatus.Done, step.Status);
        Assert.Equal(1234.56m, step.Value!.Balance);
        Assert.Equal([read], step.Value.ScheduledKinds);
        Assert.Equal(orders, string.Join(',', step.Value.Scheduled!.Select(o => o.BankOrderId)));
        Assert.Contains("9120", step.Value.ScheduledError, StringComparison.Ordinal);
        await connector.LogoutAsync(default);
    }

    [Fact]
    public async Task When_both_order_lists_are_refused_neither_was_read()
    {
        using var rig = new Rig(b => { WithOrders(b); ServeOrders(b); b.Unsupported.Add("HKCSB"); b.Unsupported.Add("HKCDB"); });
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"));
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        var (step, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default), _ => null);
        Assert.Null(step.Value!.Scheduled);
        Assert.Empty(step.Value.ScheduledKinds);
        Assert.NotNull(step.Value.ScheduledError);
        await connector.LogoutAsync(default);
    }

    [Theory]
    [InlineData("HKCDB", ScheduledPaymentKind.Standing)]
    [InlineData("HKCSB", ScheduledPaymentKind.Scheduled)]
    public async Task Only_the_order_list_the_bank_offers_was_read_also_when_it_is_empty(string offered, ScheduledPaymentKind read)
    {
        var other = offered == "HKCDB" ? "HKCSB" : "HKCDB";
        using var rig = new Rig(b =>
        {
            WithOrders(b);
            b.UpdText = b.UpdText.Replace($"+{other}:1", "", StringComparison.Ordinal);
            b.Handlers[offered] = (s, rb, _) => rb.Codes(s.Number, "3010::Es liegen keine Einträge vor.");
        });
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("940"));
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        var (step, _) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default), _ => null);
        Assert.Empty(step.Value!.Scheduled!);
        Assert.Equal([read], step.Value.ScheduledKinds);
        Assert.Null(step.Value.ScheduledError);
        Assert.DoesNotContain(rig.Server.Requests, r => r.Segments.Any(s => s.Name == other));
        await connector.LogoutAsync(default);
    }

    [Fact]
    public async Task A_tan_for_the_order_list_goes_through_the_usual_tan_flow()
    {
        using var rig = new Rig(b =>
        {
            WithOrders(b, tan: true);
            ServeOrders(b);
            b.AllowedMethods = ["930"];
            b.JobTan = TanMode.Code;
            b.BpdText = b.BpdText.Replace("HKCAZ:J:HKSAL:J", "HKCAZ:N:HKSAL:N", StringComparison.Ordinal);
        });
        var (connector, _, _) = await rig.LoginAsync(rig.Seed("930"));
        var account = (await connector.ListAccountsAsync(default)).Single(a => a.Type == RemoteAccountType.Giro);
        var (step, challenges) = await FinTsHarness.DriveAsync(a => connector.RefreshAsync(account, null, a, default), _ => rig.Bank.TanCode);

        Assert.Equal(StepStatus.Done, step.Status);
        Assert.All(challenges, c => Assert.Equal(ChallengeKind.Code, c.Kind));
        Assert.Equal(3, challenges.Count); // two HKCDB pages and HKCSB
        Assert.Equal(3, step.Value!.Scheduled!.Count);
        await connector.LogoutAsync(default);
    }
}
