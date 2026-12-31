using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenBudget.Connectors.FinTs;

/// <summary>
/// A narrow FinTS 3.0 PIN/TAN client for one login: dialogs (init, synchronization, end), TAN handling
/// (choice of method, TAN entry, decoupled app approval), BPD/UPD caching and the business transactions
/// OpenBudget needs. The parameters the bank sent and the customer system id live in the connector session.
/// Nothing sensitive is logged: only segment names and return codes.
/// </summary>
internal sealed partial class FinTsClient
{
    public const string SystemIdKey = "fints.sysid";
    public const string TanMethodKey = "fints.tan";

    /// <summary>The name of the user's TAN device, for methods that demand one; empty when the bank lists none.</summary>
    public const string TanMediumKey = "fints.tanMedium";

    public const string BpdKey = "fints.bpd";
    public const string UpdKey = "fints.upd";
    public const string InventoryKeyPrefix = "fints.inv.";

    /// <summary>When the owner last completed a strong authentication (TAN or app approval), ISO 8601 UTC.</summary>
    public const string LastScaKey = "fints.lastSca";

    /// <summary>"1" when the most recent dialog init needed no TAN (the bank granted an exemption), "0" when it asked for one.</summary>
    public const string SilentOkKey = "fints.silentOk";

    /// <summary>Set when a background run met a TAN request: no further background runs until a manual strong authentication.</summary>
    public const string SilentBlockedKey = "fints.silentBlocked";

    /// <summary>Return codes of a dialog init that tell whether the bank wanted a strong authentication.</summary>
    private static readonly int[] ScaCodes = [3076, 30, 3955, 3956];

    private const string OneStep = "999";

    /// <summary>The job a dialog opens for by default, and the one that lists the TAN devices (exempt from strong authentication).</summary>
    private const string LoginJob = "HKIDN";
    private const string MediaJob = "HKTAB";
    private const string CamtV2 = "urn:iso:std:iso:20022:tech:xsd:camt.052.001.02";
    private const int MaxPages = 50;
    private static readonly int[] BalanceVersions = [5, 6, 7];
    private static readonly int[] Mt940Versions = [5, 6, 7];
    private static readonly int[] Mt940NationalVersions = [5, 6];
    private static readonly int[] CamtVersions = [1];
    private static readonly int[] DepotVersions = [5, 6];
    private static readonly int[] StatementVersions = [3, 4, 5];
    private static readonly int[] PdfStatementVersions = [1, 2];
    private static readonly int[] MediaVersions = [4, 5];

    private static readonly HashSet<int> CredentialCodes = [9930, 9931, 9942, 3938];

    private readonly IFinTsTransport _transport;
    private readonly FinTsBankConfig _config;
    private readonly FinTsOptions _options;
    private readonly ConnectorCredentials _credentials;
    private readonly ConnectorSession _session;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly bool _silent;

    private FinTsBankData _data = FinTsBankData.Empty;
    private string _systemId = "0";
    private string? _tanId;
    private string? _tanMedium;
    private string _dialogId = "0";
    private int _messageNumber;
    private bool _dialogOpen;

    public FinTsClient(
        IFinTsTransport transport, FinTsBankConfig config, FinTsOptions options, ConnectorCredentials credentials,
        ConnectorSession? stored, TimeProvider clock, ILogger logger, bool silent = false)
    {
        _silent = silent;
        _transport = transport;
        _config = config;
        _options = options;
        _credentials = credentials;
        _session = stored ?? new ConnectorSession();
        _clock = clock;
        _logger = logger;
        LoadSession();
    }

    public ConnectorSession Session => _session;

    /// <summary>The session with the latest parameter data and ids, for the app to store.</summary>
    public ConnectorSession ExportSession()
    {
        SaveSession();
        return _session;
    }

    public IReadOnlyList<FinTsAccountInfo> AccountInfos => _data.Accounts;

    /// <summary>The SCA-related return codes of each dialog init of this run (e.g. "3076", "0030"), oldest first.</summary>
    public List<string> InitCodes { get; } = [];

    /// <summary>Whether the owner completed a strong authentication in this run.</summary>
    public bool ScaCompleted { get; private set; }

    /// <summary>
    /// Why a background run must not open a dialog with this stored session, or null when it may: the TAN method and
    /// system id are settled, the bank parameters are cached, no earlier background run met a TAN request, and either
    /// the last init needed no TAN or the last strong authentication lies within <paramref name="window"/>.
    /// </summary>
    public static string? SilentBlocker(ConnectorSession? session, TimeSpan window, DateTime nowUtc)
    {
        var v = session?.Values;
        if (v == null || !v.TryGetValue(TanMethodKey, out var tan) || tan.Length == 0
            || !v.TryGetValue(SystemIdKey, out var sys) || sys.Length == 0 || string.Equals(sys, "0", StringComparison.Ordinal))
            return "The bank connection is not set up completely yet; sync it once yourself.";
        if (!v.TryGetValue(BpdKey, out var bpd) || bpd.Length == 0 || !v.TryGetValue(UpdKey, out var upd) || upd.Length == 0)
            return "The bank's parameters are not cached yet; sync it once yourself.";
        if (v.ContainsKey(SilentBlockedKey))
            return "The bank asked for a TAN in a background sync; sync it once yourself.";
        if (string.Equals(v.GetValueOrDefault(SilentOkKey), "1", StringComparison.Ordinal)) return null;
        if (v.TryGetValue(LastScaKey, out var text)
            && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last)
            && nowUtc - last.ToUniversalTime() < window)
            return null;
        return "The last TAN is too long ago; sync it once yourself.";
    }

    private void LoadSession()
    {
        var values = _session.Values;
        if (values.TryGetValue(SystemIdKey, out var sys) && sys.Length > 0) _systemId = sys;
        if (values.TryGetValue(TanMethodKey, out var tan) && tan.Length > 0) _tanId = tan;
        if (values.TryGetValue(TanMediumKey, out var medium)) _tanMedium = medium;
        try
        {
            var bpd = values.TryGetValue(BpdKey, out var b) ? FinTsWire.Parse(b) : [];
            var upd = values.TryGetValue(UpdKey, out var u) ? FinTsWire.Parse(u) : [];
            _data = FinTsBankData.Create(bpd, upd);
        }
        catch (FinTsProtocolException)
        {
            _data = FinTsBankData.Empty;
        }
    }

    private void SaveSession()
    {
        var values = _session.Values;
        values[SystemIdKey] = _systemId;
        if (_tanId != null) values[TanMethodKey] = _tanId;
        if (_tanMedium != null) values[TanMediumKey] = _tanMedium;
        else values.Remove(TanMediumKey);
        values[BpdKey] = FinTsWire.Write(_data.BpdSegments);
        values[UpdKey] = FinTsWire.Write(_data.UpdSegments);
    }

    // ---------------------------------------------------------------- messages

    private string _lastSent = string.Empty;

    /// <summary>
    /// The outgoing message's shape for diagnosis: security function, whether a system id is set, and each segment's name,
    /// version and element count. Never values (PIN, user id, system id, TAN).
    /// </summary>
    private string Describe(List<FinTsSegmentBuilder> segments) =>
        $"HNHBKv3 HNVSKv3 HNVSDv1 HNSHKv4(sf={SecurityFunction}, sysid={(string.Equals(_systemId, "0", StringComparison.Ordinal) ? "unset" : "set")}) "
        + string.Join(' ', segments.Select(s => $"{s.Name}v{s.Version.ToString(CultureInfo.InvariantCulture)}[{s.ElementCount.ToString(CultureInfo.InvariantCulture)}]"))
        + " HNSHAv2 HNHBSv1";

    private string SecurityFunction => _tanId ?? _config.ProbeSecurityFunction ?? OneStep;

    private FinTsTanMethod? Method => _tanId == null ? null : _data.Methods.FirstOrDefault(m => string.Equals(m.Id, _tanId, StringComparison.Ordinal));

    private async Task<FinTsResponse> SendAsync(List<FinTsSegmentBuilder> segments, string? tan, CancellationToken ct)
    {
        _messageNumber++;
        var identity = new FinTsIdentity(_config.Blz, _credentials.Username, _credentials.Secret, _systemId);
        _lastSent = Describe(segments);
        var message = FinTsMessageBuilder.Build(
            identity, _dialogId, _messageNumber, SecurityFunction, RandomNumberGenerator.GetInt32(1_000_000, 10_000_000),
            _clock.GetUtcNow().UtcDateTime, segments, tan);
        _logger.LogDebug("FinTS send: {Segments}", string.Join(' ', segments.Select(s => s.Name + "v" + s.Version.ToString(CultureInfo.InvariantCulture))));

        var answer = await _transport.ExchangeAsync(message, ct);
        var response = FinTsResponse.Parse(answer);
        _logger.LogDebug(
            "FinTS receive: {Segments}; codes {Codes}",
            string.Join(' ', response.Segments.Select(s => s.Name)),
            string.Join(' ', response.Returns.Select(r => r.Code.ToString(CultureInfo.InvariantCulture))));

        if (string.Equals(_dialogId, "0", StringComparison.Ordinal) && response.DialogId.Length > 0 && !string.Equals(response.DialogId, "0", StringComparison.Ordinal))
        {
            _dialogId = response.DialogId;
            _dialogOpen = true;
        }
        Absorb(response);
        return response;
    }

    private void Absorb(FinTsResponse response)
    {
        if (FinTsBankData.ExtractBpd(response.Segments) is { } bpd) _data = _data.WithBpd(bpd);
        if (FinTsBankData.ExtractUpd(response.Segments) is { } upd) _data = _data.WithUpd(upd);
    }

    /// <summary>HKTAN process 4 for <paramref name="job"/>, naming the TAN device (element 11) where the method demands it.</summary>
    private FinTsSegmentBuilder TanFor(string job, FinTsTanMethod method)
    {
        var segment = Tan(method.HktanVersion, "4", jobName: job);
        if (!method.MediumRequired || string.IsNullOrEmpty(_tanMedium) || string.Equals(job, MediaJob, StringComparison.Ordinal)) return segment;
        for (var i = segment.ElementCount; i < 10; i++) segment.Add(string.Empty);
        return segment.Add(_tanMedium);
    }

    private static FinTsSegmentBuilder Tan(int version, string process, string? reference = null, string? jobName = null) =>
        process switch
        {
            "4" => new FinTsSegmentBuilder("HKTAN", version).Add("4").Add(jobName),
            // process 2 (TAN for an earlier order): segment id, account and order hash stay empty; the order reference
            // is element 5 and "further TAN follows" element 6 in HKTAN versions 6 and 7.
            _ => new FinTsSegmentBuilder("HKTAN", version).Add(process).Add(string.Empty).Add(string.Empty).Add(string.Empty).Add(reference).Add("N"),
        };

    // ---------------------------------------------------------------- dialogs

    /// <summary>
    /// Opens a dialog for <paramref name="job"/> (init, plus synchronization when asked) and, where the bank wants it,
    /// takes the TAN step.
    /// </summary>
    private async Task<FinTsResponse> InitAsync(bool synchronize, string job, IChallengeAsker ask, CancellationToken ct)
    {
        _dialogId = "0";
        _messageNumber = 0;
        _dialogOpen = false;

        var updVersion = _config.UpdInventory ? 0 : _data.UpdVersion;
        var segments = new List<FinTsSegmentBuilder>
        {
            new FinTsSegmentBuilder("HKIDN", 2).Add("280", _config.Blz).Add(_credentials.Username).Add(_systemId).Add("1"),
            new FinTsSegmentBuilder("HKVVB", 3)
                .Add(_data.BpdVersion.ToString(CultureInfo.InvariantCulture))
                .Add(updVersion.ToString(CultureInfo.InvariantCulture))
                .Add("1")
                .Add(_options.ProductId)
                .Add(_options.ProductVersion.Length > 5 ? _options.ProductVersion[..5] : _options.ProductVersion),
        };
        if (_tanId != null && !string.Equals(_tanId, OneStep, StringComparison.Ordinal) && Method is { Supported: true } m)
            segments.Add(TanFor(job, m));
        if (synchronize) segments.Add(new FinTsSegmentBuilder("HKSYN", 3).Add("0"));

        var response = await SendAsync(segments, null, ct);
        RecordInit(response);
        return response.HasError ? response : await ResolveTanAsync(response, ask, ct);
    }

    /// <summary>Notes which SCA codes the init answered with and whether it got by without a TAN.</summary>
    private void RecordInit(FinTsResponse response)
    {
        var codes = ScaCodes.Where(response.Has).Select(c => c.ToString("D4", CultureInfo.InvariantCulture)).ToList();
        InitCodes.Add(codes.Count == 0 ? "-" : string.Join(' ', codes));
        if (response.HasError) return;
        _session.Values[SilentOkKey] = response.Has(30) || response.Has(3955) ? "0" : "1";
    }

    /// <summary>
    /// Logs in: discovers the allowed TAN methods when none is chosen yet (asking the user among several),
    /// synchronizes the customer system id on the first login, looks up the user's TAN device where the method demands
    /// its name, and leaves a dialog open for the business transactions.
    /// </summary>
    public async Task LoginAsync(IChallengeAsker ask, CancellationToken ct)
    {
        if (!_options.IsConfigured) throw new FinTsException(FinTsOptions.NotConfiguredMessage);

        var needSync = string.Equals(_systemId, "0", StringComparison.Ordinal);
        if (_silent && (needSync || _tanId == null))
            throw new SilentAbortException("The bank connection is not set up completely yet; sync it once yourself.");
        // A settled login without a device name works without one, so the devices are only looked up while setting up.
        var settingUp = needSync || _tanId == null;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var findMedium = settingUp && _tanMedium == null && Method is { Supported: true, MediumRequired: true };
            // The system id is requested only once the TAN method is settled: a dialog under the one-step placeholder is just a probe.
            var syncing = needSync && _tanId != null;
            var response = await InitAsync(syncing, findMedium ? MediaJob : LoginJob, ask, ct);
            if (response.Returns.FirstOrDefault(r => CredentialCodes.Contains(r.Code)) is { } rejected)
                throw new FinTsException($"The bank rejected the login: {rejected.Text} ({rejected.Code})", credentialsRejected: true);

            var allowed = AllowedMethods(response);
            var wrongMethod = allowed != null && !allowed.Contains(SecurityFunction);
            if (response.HasError && !wrongMethod)
            {
                _logger.LogInformation("FinTS dialog init refused ({Error}); sent {Structure}", response.FirstError(), _lastSent);
                if (!settingUp && !_silent && !string.IsNullOrEmpty(_tanMedium))
                {
                    // The stored device may have been renamed or replaced: look the devices up again, once.
                    await EndAsync(ct);
                    _tanMedium = null;
                    settingUp = true;
                    continue;
                }
                throw new FinTsException($"The bank refused the login: {response.FirstError()}");
            }
            if (wrongMethod)
            {
                await EndAsync(ct);
                if (_silent) throw new SilentAbortException("The bank changed the TAN methods; sync it once yourself.");
                _tanId = await ChooseMethodAsync(allowed!, ask);
                _tanMedium = null;
                settingUp = true;
                continue;
            }

            _tanId ??= allowed != null && allowed.Count == 1 ? allowed[0] : OneStep;
            if (needSync && !syncing)
            {
                await EndAsync(ct);
                continue;
            }
            if (syncing)
            {
                var synced = response.Of("HISYN").FirstOrDefault()?.Element(0);
                if (string.IsNullOrEmpty(synced)) throw new FinTsException("The bank did not assign a customer system id.");
                _systemId = synced;
                needSync = false;
                await EndAsync(ct);
                continue;
            }
            if (findMedium)
            {
                _tanMedium = await ChooseMediumAsync(ask, ct);
                await EndAsync(ct);
                continue;
            }
            SaveSession();
            return;
        }
        throw new FinTsException("Could not agree on a TAN method with the bank.");
    }

    private static List<string>? AllowedMethods(FinTsResponse response) =>
        response.Find(3920) is { } r ? r.Parameters.Where(p => p.Length > 0).ToList() : null;

    private async Task<string> ChooseMethodAsync(List<string> allowed, IChallengeAsker ask)
    {
        var candidates = allowed.Where(id => _data.Methods.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal)) is not { Supported: false }).ToList();
        if (candidates.Count == 0) throw new FinTsException("The bank offers no TAN method this application supports.");
        if (candidates.Count == 1) return candidates[0];

        var options = candidates
            .Select(id => new ChallengeOption(id, _data.Methods.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal))?.Name ?? "TAN method " + id))
            .ToList();
        var answer = await ask.AskAsync(ConnectorChallenge.Choice("Choose a TAN method.", options, "fints-tan-method"));
        if (answer.Value == null || !candidates.Contains(answer.Value, StringComparer.Ordinal))
            throw new FinTsException("Unknown TAN method.");
        return answer.Value;
    }

    /// <summary>The name of the user's TAN device: the only active one, or the user's choice; empty when the bank names none.</summary>
    private async Task<string> ChooseMediumAsync(IChallengeAsker ask, CancellationToken ct)
    {
        if (_data.BestVersion(MediaJob, MediaVersions) is not { } version) return string.Empty;
        // All kinds, all classes: Sparkassen refuse a request for the active devices only.
        var pages = await ExecuteAsync(MediaJob, _ => new FinTsSegmentBuilder(MediaJob, version).Add("0").Add("A"), ask, ct);
        // Version 5 has the security function as an additional component before the name.
        var nameAt = version >= 5 ? 13 : 12;
        var names = pages.SelectMany(p => p.Of("HITAB"))
            .SelectMany(s => s.Elements.Skip(1))
            .Where(medium => medium.Count > nameAt && string.Equals(medium[1], "1", StringComparison.Ordinal) && medium[nameAt].Length > 0)
            .Select(medium => medium[nameAt])
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (names.Count <= 1) return names.FirstOrDefault() ?? string.Empty;

        var options = names.Select(name => new ChallengeOption(name, name)).ToList();
        var answer = await ask.AskAsync(ConnectorChallenge.Choice("Choose the device that approves TAN requests.", options, "fints-tan-medium"));
        if (answer.Value == null || !names.Contains(answer.Value, StringComparer.Ordinal))
            throw new FinTsException("Unknown TAN device.");
        return answer.Value;
    }

    /// <summary>Ends the dialog; failures are ignored (the sync's result must not depend on a goodbye).</summary>
    public async Task EndAsync(CancellationToken ct)
    {
        if (!_dialogOpen) return;
        _dialogOpen = false;
        try
        {
            var response = await SendAsync([new FinTsSegmentBuilder("HKEND", 1).Add(_dialogId)], null, ct);
            _ = response;
        }
        catch (Exception ex) when (ex is ConnectorException or FinTsProtocolException)
        {
            _logger.LogDebug(ex, "FinTS dialog end failed.");
        }
    }

    // ---------------------------------------------------------------- TAN

    private async Task<FinTsResponse> ResolveTanAsync(FinTsResponse response, IChallengeAsker ask, CancellationToken ct)
    {
        for (var round = 0; round < 5; round++)
        {
            if (response.HasError) return response;
            var decoupledCode = response.Has(3955);
            if (!decoupledCode && !response.Has(30))
            {
                if (round > 0) RecordSca();
                return response;
            }
            if (_silent)
            {
                // The bank has already sent its push or TAN; nothing more is sent (no polling, no TAN) and background
                // runs pause until the owner completes a strong authentication in a manual sync.
                _session.Values[SilentBlockedKey] = "1";
                _session.Values[SilentOkKey] = "0";
                _logger.LogInformation("FinTS: the bank asked for a TAN in a background run; ending the dialog.");
                await EndAsync(ct);
                throw new SilentAbortException("The bank asked for a TAN in a background sync; sync it once yourself.");
            }

            var hitan = response.Of("HITAN").FirstOrDefault();
            var reference = hitan?.Element(2) ?? string.Empty;
            var method = Method;
            var version = method is { Supported: true } ? method.HktanVersion : 7;
            var text = CleanChallenge(hitan?.Element(3));

            if (decoupledCode || method?.Decoupled == true)
                response = await PollApprovalAsync(version, reference, text, method, ask, ct);
            else
                response = await EnterTanAsync(version, reference, text, method, ask, ct);
        }
        throw new FinTsException("The bank kept asking for further authorization.");
    }

    private void RecordSca()
    {
        ScaCompleted = true;
        _session.Values[LastScaKey] = _clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        _session.Values.Remove(SilentBlockedKey);
    }

    private async Task<FinTsResponse> PollApprovalAsync(int version, string reference, string bankText, FinTsTanMethod? method, IChallengeAsker ask, CancellationToken ct)
    {
        var message = string.IsNullOrWhiteSpace(bankText)
            ? $"Approve the request in your bank's app ({method?.Name ?? "decoupled TAN"})."
            : $"Approve the request in your bank's app: {bankText}";
        var maxPolls = method is { MaxPolls: > 0 } ? method.MaxPolls : 999;
        for (var poll = 0; poll < maxPolls; poll++)
        {
            var wait = poll == 0 ? method?.WaitFirst : method?.WaitNext;
            await ask.AskAsync(ConnectorChallenge.Approval(message, wait is { TotalSeconds: > 0 } w ? w : null, reference));
            var response = await SendAsync([Tan(version, "S", reference)], null, ct);
            if (response.HasError) return response;
            if (response.Has(3956) || response.Has(3955) || response.Has(30)) continue;
            return response;
        }
        throw new FinTsException("The approval in the bank's app did not arrive in time.");
    }

    private async Task<FinTsResponse> EnterTanAsync(int version, string reference, string bankText, FinTsTanMethod? method, IChallengeAsker ask, CancellationToken ct)
    {
        // The bank's text often only names the order ("Bitte bestätigen Sie …"), so say which TAN is expected.
        var how = method?.Name is { Length: > 0 } name
            ? name.Contains("sms", StringComparison.OrdinalIgnoreCase) ? $"Enter the TAN sent to you by SMS ({name})." : $"Enter the TAN from {name}."
            : "Enter the TAN your bank sent you.";
        var message = string.IsNullOrWhiteSpace(bankText) ? how : $"{how} {bankText.Trim()}";
        var answer = await ask.AskAsync(ConnectorChallenge.Code(message, method?.MaxInputLength, method?.Numeric ?? false, reference));
        if (string.IsNullOrWhiteSpace(answer.Value)) throw new FinTsException("No TAN was entered.");
        return await SendAsync([Tan(version, "2", reference)], answer.Value.Trim(), ct);
    }

    private static string CleanChallenge(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var withBreaks = BreakTag().Replace(text, "\n");
        return AnyTag().Replace(withBreaks, string.Empty).Trim();
    }

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BreakTag();

    [GeneratedRegex(@"<[^>]{0,200}>", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AnyTag();

    // ---------------------------------------------------------------- business transactions

    private async Task<List<FinTsResponse>> ExecuteAsync(string job, Func<string?, FinTsSegmentBuilder> build, IChallengeAsker ask, CancellationToken ct)
    {
        var pages = new List<FinTsResponse>();
        string? touchdown = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var segments = new List<FinTsSegmentBuilder> { build(touchdown) };
            if (Method is { Supported: true } m && _data.NeedsTan(job)) segments.Add(TanFor(job, m));

            var response = await SendAsync(segments, null, ct);
            response = await ResolveTanAsync(response, ask, ct);
            if (response.HasError)
            {
                _logger.LogInformation("FinTS {Job} refused ({Error}); sent {Structure}", job, response.FirstError(), _lastSent);
                throw new FinTsException($"The bank rejected {job}: {response.FirstError()}");
            }
            pages.Add(response);

            var more = response.Returns.FirstOrDefault(r => r.Code == 3040 && (r.ForSegment == null || r.ForSegment == FinTsMessageBuilder.FirstBusinessSegment));
            touchdown = more is { Parameters.Count: > 0 } ? more.Parameters[0] : null;
            if (string.IsNullOrEmpty(touchdown)) return pages;
        }
        throw new FinTsException($"The bank kept sending further pages for {job}.");
    }

    private FinTsAccountInfo InfoFor(RemoteAccount account) =>
        _data.Accounts.FirstOrDefault(a => string.Equals(a.RemoteId, account.RemoteId, StringComparison.Ordinal))
        ?? throw new ConnectorException("The account is no longer listed by the bank.");

    /// <summary>The account as a data element group: national (number, sub-number, country, BLZ) or international (IBAN, BIC, ...).</summary>
    private string?[] AccountDeg(FinTsAccountInfo info, bool international)
    {
        var blz = info.Blz.Length > 0 ? info.Blz : _config.Blz;
        return international
            ? [info.Iban, info.Bic ?? _config.FallbackBic, info.AccountNumber, info.SubNumber, "280", blz]
            : [info.AccountNumber, info.SubNumber, "280", blz];
    }

    public IReadOnlyList<RemoteAccount> ListAccounts() =>
        _data.Accounts.Select(a => new RemoteAccount(a.RemoteId, AccountName(a), a.KindFor(_config.SavingsProductWords), a.Iban, a.Currency)).ToList();

    private static string AccountName(FinTsAccountInfo a)
    {
        var tail = a.RemoteId.Length > 4 ? a.RemoteId[^4..] : a.RemoteId;
        var product = a.Product.Length > 0 ? a.Product : a.Name.Length > 0 ? a.Name : "Account";
        return $"{product} ...{tail}";
    }

    public async Task<AccountRefresh> RefreshAsync(RemoteAccount account, DateOnly? since, IChallengeAsker ask, CancellationToken ct)
    {
        var info = InfoFor(account);
        if (info.KindFor(_config.SavingsProductWords) == RemoteAccountType.Depot) return await RefreshDepotAsync(info, ask, ct);

        var inventoryKey = InventoryKeyPrefix + info.RemoteId;
        if (_config.UpdInventory && info.Inventory != null && since != null
            && _session.Values.TryGetValue(inventoryKey, out var seen) && string.Equals(seen, info.Inventory + "|0", StringComparison.Ordinal))
        {
            _logger.LogDebug("FinTS: nothing has changed according to the UPD inventory marker; skipping the transaction fetch.");
            var unchanged = await FetchScheduledAsync(info, ask, ct);
            return new AccountRefresh(null, [], [], unchanged.Orders, unchanged.Error) { ScheduledKinds = unchanged.Kinds };
        }

        var transactions = await FetchTransactionsAsync(info, since, ask, ct);
        decimal? balance = null;
        if (info.Allows("HKSAL") && _data.BestVersion("HKSAL", string.IsNullOrEmpty(info.Iban) ? BalanceVersions.Where(v => v < 7).ToArray() : BalanceVersions) is { } version)
        {
            var pages = await ExecuteAsync("HKSAL", _ =>
            {
                var s = new FinTsSegmentBuilder("HKSAL", version).Add(AccountDeg(info, version >= 7)).Add("N");
                return s;
            }, ask, ct);
            balance = pages.SelectMany(p => p.Of("HISAL")).Select(FinTsBalance.FromSegment).FirstOrDefault(b => b != null)?.Booked;
        }

        if (info.Inventory != null) _session.Values[inventoryKey] = info.Inventory + (transactions.Any(t => !t.Booked) ? "|1" : "|0");
        var orders = await FetchScheduledAsync(info, ask, ct);
        return new AccountRefresh(balance, transactions, [], orders.Orders, orders.Error) { ScheduledKinds = orders.Kinds };
    }

    // ---------------------------------------------------------------- standing orders (HKCDB) and scheduled transfers (HKCSB)

    private static readonly int[] StandingOrderVersions = [1];
    private static readonly int[] ScheduledTransferVersions = [1];

    /// <summary>
    /// How many repetitions the "supported SEPA data formats" element of HKCDB/HKCSB has: unused ones are sent empty
    /// when later elements (the touchdown point) follow, so those keep their position.
    /// </summary>
    private const int SepaDescriptorRepeats = 99;

    private bool _scheduledSkipLogged;

    /// <summary>
    /// The account's standing orders and future-dated transfers, read only (nothing is ever created or changed).
    /// The two lists are read separately: Kinds says which ones the bank answered (also with an empty list), and Orders
    /// is null when it answered neither. A failure is returned as the error text and never fails the refresh or the
    /// other list. A TAN the bank wants for it goes through the usual TAN flow.
    /// </summary>
    private async Task<(List<RemoteScheduledPayment>? Orders, IReadOnlyList<ScheduledPaymentKind> Kinds, string? Error)> FetchScheduledAsync(FinTsAccountInfo info, IChallengeAsker ask, CancellationToken ct)
    {
        var standing = string.IsNullOrEmpty(info.Iban) || !info.Allows("HKCDB") ? null : _data.BestVersion("HKCDB", StandingOrderVersions);
        var scheduled = string.IsNullOrEmpty(info.Iban) || !info.Allows("HKCSB") ? null : _data.BestVersion("HKCSB", ScheduledTransferVersions);
        if (standing == null && scheduled == null)
        {
            if (!_scheduledSkipLogged)
            {
                _scheduledSkipLogged = true;
                _logger.LogInformation("FinTS: the bank offers no standing order or scheduled transfer list for this account; skipping them.");
            }
            return (null, [], null);
        }

        var descriptor = PainDescriptor();
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        var result = new List<RemoteScheduledPayment>();
        var kinds = new List<ScheduledPaymentKind>();
        string? error = null;
        // false: the bank's answer never came (no TAN, no connection), so the other list is not asked for either
        async Task<bool> ReadAsync(ScheduledPaymentKind kind, Func<Task<List<RemoteScheduledPayment>>> read)
        {
            try
            {
                result.AddRange(await read());
                kinds.Add(kind);
                return true;
            }
            catch (Exception ex) when (ex is FinTsException or FinTsProtocolException or ConnectorException)
            {
                _logger.LogInformation(ex, "FinTS: reading the orders ({Kind}) failed: {Error}", kind, ex.Message);
                error = error == null ? ex.Message : error + " " + ex.Message;
                return ex is not ConnectorException;
            }
        }

        var goOn = true;
        if (standing is { } sv)
        {
            goOn = await ReadAsync(ScheduledPaymentKind.Standing, async () =>
            {
                var pages = await ExecuteAsync("HKCDB", touchdown =>
                {
                    var seg = new FinTsSegmentBuilder("HKCDB", sv).Add(AccountDeg(info, true)).Add(descriptor);
                    if (touchdown == null) return seg;
                    for (var i = 1; i < SepaDescriptorRepeats; i++) seg.Add(string.Empty);
                    return seg.Add(string.Empty).Add(touchdown);
                }, ask, ct);
                return FinTsScheduledOrders.ReadStandingOrders(pages.SelectMany(p => p.Of("HICDB")), today);
            });
        }
        if (goOn && scheduled is { } cv)
        {
            await ReadAsync(ScheduledPaymentKind.Scheduled, async () =>
            {
                var pages = await ExecuteAsync("HKCSB", touchdown =>
                {
                    var seg = new FinTsSegmentBuilder("HKCSB", cv).Add(AccountDeg(info, true)).Add(descriptor);
                    if (touchdown == null) return seg;
                    for (var i = 1; i < SepaDescriptorRepeats; i++) seg.Add(string.Empty);
                    return seg.Add(string.Empty).Add(string.Empty).Add(string.Empty).Add(touchdown);
                }, ask, ct);
                return FinTsScheduledOrders.ReadScheduledTransfers(pages.SelectMany(p => p.Of("HICSB")), today);
            });
        }
        return (kinds.Count == 0 ? null : result, kinds, error);
    }

    /// <summary>
    /// The pain.001 format to ask for: the newest credit transfer format the bank lists among its supported SEPA data
    /// formats (HISPAS); pain.001.001.03 when it lists none.
    /// </summary>
    private string PainDescriptor()
    {
        var listed = _data.BpdSegments
            .Where(s => string.Equals(s.Name, "HISPAS", StringComparison.Ordinal))
            .SelectMany(s => s.Elements.SelectMany(e => e))
            .Where(c => c.Contains("pain.001.", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return listed.Count == 0 ? DefaultPainDescriptor : listed.OrderByDescending(PainVersion).First();

        static (int Version, int Variant) PainVersion(string descriptor)
        {
            // "urn:iso:std:iso:20022:tech:xsd:pain.001.001.09", "sepade.pain.001.003.03.xsd": variant (001 ISO, 002/003 German), version.
            var at = descriptor.IndexOf("pain.001.", StringComparison.Ordinal) + "pain.001.".Length;
            var parts = descriptor[at..].Split('.');
            int Part(int i) => parts.Length > i && int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
            return (Part(1), Part(0));
        }
    }

    private const string DefaultPainDescriptor = "urn:iso:std:iso:20022:tech:xsd:pain.001.001.03";

    private async Task<List<RemoteTransaction>> FetchTransactionsAsync(FinTsAccountInfo info, DateOnly? since, IChallengeAsker ask, CancellationToken ct)
    {
        // camt and the version 7 jobs address the account by IBAN, a mandatory field there; accounts the bank lists
        // without one (savings books, cooperative shares) can only be read with the national account number.
        var hasIban = !string.IsNullOrEmpty(info.Iban);
        if (hasIban && info.Allows("HKCAZ") && _data.BestVersion("HKCAZ", CamtVersions) is { } camtVersion && CamtFormat(camtVersion) is { } format)
        {
            var start = StartDate("HKCAZ", camtVersion, since);
            var pages = await ExecuteAsync("HKCAZ", touchdown =>
            {
                var seg = new FinTsSegmentBuilder("HKCAZ", camtVersion).Add(AccountDeg(info, true)).Add(format).Add("N").Add(start);
                return touchdown == null ? seg : seg.Add(string.Empty).Add(string.Empty).Add(touchdown);
            }, ask, ct);
            return ReadCamt(pages);
        }
        if (info.Allows("HKKAZ") && _data.BestVersion("HKKAZ", hasIban ? Mt940Versions : Mt940NationalVersions) is { } mtVersion)
        {
            var start = StartDate("HKKAZ", mtVersion, since);
            var pages = await ExecuteAsync("HKKAZ", touchdown =>
            {
                var seg = new FinTsSegmentBuilder("HKKAZ", mtVersion).Add(AccountDeg(info, mtVersion >= 7)).Add("N").Add(start);
                return touchdown == null ? seg : seg.Add(string.Empty).Add(string.Empty).Add(touchdown);
            }, ask, ct);
            return ReadMt940(pages, info.Currency);
        }
        throw new ConnectorException("The bank offers no way to read transactions of this account.");
    }

    /// <summary>
    /// The "from" date, always given (as MoneyMoney does) and kept inside the bank's storage window (the first parameter,
    /// in days, of HICAZS/HIKAZS): Baader refuses a missing or too old date with 9210, ING keeps 390 days.
    /// </summary>
    private string StartDate(string job, int version, DateOnly? since)
    {
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        var parameters = _data.ParameterSegment(job, version) is { Elements.Count: > 0 } p ? p.Elements[^1] : [];
        var days = parameters.Count > 0 && int.TryParse(parameters[0], NumberStyles.None, CultureInfo.InvariantCulture, out var d) && d > 0 ? d : DefaultWindowDays;
        var earliest = today.AddDays(-(days - 1));
        var start = since ?? earliest;
        if (start < earliest) start = earliest;
        if (start > today) start = today;
        return FinTsFormats.FormatDate(start);
    }

    private const int DefaultWindowDays = 90;

    private string? CamtFormat(int version)
    {
        var formats = _data.ParameterSegment("HKCAZ", version)?.Deg(3).Skip(3).Where(f => f.Length > 0).ToList() ?? [];
        if (formats.Count == 0) return CamtV2;
        if (formats.Contains(CamtV2, StringComparer.Ordinal)) return CamtV2;
        return formats.FirstOrDefault(f => f.Contains("camt.052", StringComparison.Ordinal));
    }

    private static List<RemoteTransaction> ReadCamt(List<FinTsResponse> pages)
    {
        var result = new List<RemoteTransaction>();
        foreach (var segment in pages.SelectMany(p => p.Of("HICAZ")))
        {
            result.AddRange(UniqueDocuments(segment.Deg(2)).SelectMany(d => CamtParser.Parse(d, bookedDocument: true)));
            result.AddRange(UniqueDocuments(segment.Deg(3)).SelectMany(d => CamtParser.Parse(d, bookedDocument: false)));
        }
        return result;
    }

    private static IEnumerable<string> UniqueDocuments(IReadOnlyList<string> documents) =>
        documents.Where(d => d.Length > 0).Distinct(StringComparer.Ordinal);

    private static List<RemoteTransaction> ReadMt940(List<FinTsResponse> pages, string currency)
    {
        var result = new List<RemoteTransaction>();
        foreach (var segment in pages.SelectMany(p => p.Of("HIKAZ")))
        {
            if (segment.Element(0).Length > 0) result.AddRange(Mt940Parser.Parse(segment.Element(0), currency, booked: true));
            if (segment.Element(1).Length > 0) result.AddRange(Mt940Parser.Parse(segment.Element(1), currency, booked: false));
        }
        return result;
    }

    private async Task<AccountRefresh> RefreshDepotAsync(FinTsAccountInfo info, IChallengeAsker ask, CancellationToken ct)
    {
        var version = _data.BestVersion("HKWPD", DepotVersions) ?? throw new ConnectorException("The bank offers no depot statement.");
        var pages = await ExecuteAsync("HKWPD", touchdown =>
        {
            var seg = new FinTsSegmentBuilder("HKWPD", version).Add(AccountDeg(info, false));
            return touchdown == null ? seg : seg.Add(string.Empty).Add(string.Empty).Add(string.Empty).Add(touchdown);
        }, ask, ct);
        var positions = pages.SelectMany(p => p.Of("HIWPD")).SelectMany(s => Mt535Parser.Parse(s.Element(0))).ToList();
        var total = positions.Sum(p => p.Value ?? 0m);
        return new AccountRefresh(positions.Count == 0 ? null : total, [], positions);
    }

    // ---------------------------------------------------------------- statements (HKEKA)

    public async Task<List<RemoteStatement>> FetchStatementsAsync(
        IReadOnlyList<RemoteAccount> accounts, IReadOnlySet<string> known, IChallengeAsker ask, CancellationToken ct)
    {
        if (_data.BestVersion("HKEKA", StatementVersions) is not { } version
            || _data.ParameterSegment("HKEKA", version)?.Deg(3).Skip(3).Contains("3", StringComparer.Ordinal) != true)
            return await FetchPdfStatementsAsync(accounts, known, ask, ct);

        var result = new List<RemoteStatement>();
        var thisYear = _clock.GetUtcNow().Year;
        var years = known.Count == 0 ? new[] { thisYear, thisYear - 1 } : [thisYear];
        foreach (var account in accounts)
        {
            var info = InfoFor(account);
            if (!info.Allows("HKEKA")) continue;
            foreach (var year in years)
            {
                var pages = await ExecuteAsync("HKEKA", touchdown =>
                {
                    var seg = new FinTsSegmentBuilder("HKEKA", version)
                        .Add(AccountDeg(info, version >= 4))
                        .Add("3")
                        .Add(string.Empty)
                        .Add(year.ToString(CultureInfo.InvariantCulture));
                    return touchdown == null ? seg : seg.Add(string.Empty).Add(touchdown);
                }, ask, ct);
                foreach (var segment in pages.SelectMany(p => p.Of("HIEKA")))
                {
                    if (ReadStatement(segment, account) is { } statement && !known.Contains(statement.Identifier)
                        && result.All(r => !string.Equals(r.Identifier, statement.Identifier, StringComparison.Ordinal)))
                        result.Add(statement);
                }
            }
        }
        return result;
    }

    // ---------------------------------------------------------------- statements as PDF only (HKEKP)

    /// <summary>How many numbers are tried for the first statement of an account (electronic statements may start mid-year).</summary>
    private const int FirstStatementTries = 12;
    private const int MaxStatementsPerYear = 400;

    /// <summary>
    /// Statements over HKEKP. Its version 1 answers with the bare PDF, so each statement is asked for by year and number,
    /// which identify it: from the one after the last known until the bank has none.
    /// </summary>
    private async Task<List<RemoteStatement>> FetchPdfStatementsAsync(
        IReadOnlyList<RemoteAccount> accounts, IReadOnlySet<string> known, IChallengeAsker ask, CancellationToken ct)
    {
        var result = new List<RemoteStatement>();
        if (_data.BestVersion("HKEKP", PdfStatementVersions) is not { } version
            || !string.Equals(_data.ParameterSegment("HKEKP", version)?.Component(3, 0), "J", StringComparison.Ordinal))
            return result; // the bank cannot be asked for a particular statement

        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        FinTsException? refused = null;
        var anyKnown = false;
        foreach (var account in accounts)
        {
            var info = InfoFor(account);
            if (!info.Allows("HKEKP")) continue;
            var prefix = $"ekp:{account.RemoteId}:";
            var started = known.Any(k => k.StartsWith(prefix, StringComparison.Ordinal));
            anyKnown |= started;
            foreach (var year in new[] { today.Year - 1, today.Year })
            {
                var last = LastKnownNumber(known, $"{prefix}{year.ToString(CultureInfo.InvariantCulture)}-");
                for (var number = last + 1; number <= MaxStatementsPerYear; number++)
                {
                    RemoteStatement? statement = null;
                    try
                    {
                        statement = await FetchPdfStatementAsync(info, account, version, year, number, today, ask, ct);
                    }
                    catch (FinTsException ex)
                    {
                        // Banks may refuse a number that does not exist instead of answering "no entries".
                        refused ??= ex;
                    }
                    if (statement != null)
                    {
                        started = true;
                        result.Add(statement);
                    }
                    else if (started || number >= FirstStatementTries)
                    {
                        break;
                    }
                }
            }
        }
        if (result.Count == 0 && !anyKnown && refused != null) throw refused;
        return result;
    }

    private static int LastKnownNumber(IReadOnlySet<string> known, string prefix) =>
        known.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .Select(k => int.TryParse(k.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();

    private async Task<RemoteStatement?> FetchPdfStatementAsync(
        FinTsAccountInfo info, RemoteAccount account, int version, int year, int number, DateOnly today, IChallengeAsker ask, CancellationToken ct)
    {
        var yearText = year.ToString(CultureInfo.InvariantCulture);
        var numberText = number.ToString(CultureInfo.InvariantCulture);
        var pages = await ExecuteAsync("HKEKP", touchdown =>
        {
            var seg = new FinTsSegmentBuilder("HKEKP", version).Add(AccountDeg(info, true)).Add(numberText).Add(yearText);
            return touchdown == null ? seg : seg.Add(string.Empty).Add(touchdown);
        }, ask, ct);
        foreach (var segment in pages.SelectMany(p => p.Of("HIEKP")))
        {
            if (FinTsPdfStatement.Decode(segment.Element(0)) is not { } pdf) continue;
            var date = (segment.Version >= 2 ? FinTsFormats.ParseDate(segment.Element(2)) : null) ?? FinTsPdfStatement.DateOf(pdf, year, today);
            return new RemoteStatement($"ekp:{account.RemoteId}:{yearText}-{numberText}", account.RemoteId, date, $"Statement {date:yyyy-MM-dd}", pdf);
        }
        return null;
    }

    private static RemoteStatement? ReadStatement(FinTsSegment segment, RemoteAccount account)
    {
        if (!string.Equals(segment.Element(0), "3", StringComparison.Ordinal)) return null;
        var range = segment.Deg(1);
        var start = range.Count > 0 ? range[0] : string.Empty;
        var end = range.Count > 1 ? range[1] : string.Empty;
        string content, key;
        DateOnly? date;
        if (segment.Version >= 5)
        {
            content = segment.Element(5);
            date = FinTsFormats.ParseDate(segment.Element(2)) ?? FinTsFormats.ParseDate(end);
            key = segment.Element(4).Length > 0 ? $"{segment.Element(3)}-{segment.Element(4)}" : $"{start}-{end}";
        }
        else
        {
            content = segment.Element(2);
            date = FinTsFormats.ParseDate(end);
            key = $"{start}-{end}";
        }
        if (!content.StartsWith("%PDF", StringComparison.Ordinal) || date == null) return null;
        return new RemoteStatement(
            $"eka:{account.RemoteId}:{key}", account.RemoteId, date.Value,
            $"Statement {date.Value:yyyy-MM-dd}", Encoding.Latin1.GetBytes(content));
    }
}
