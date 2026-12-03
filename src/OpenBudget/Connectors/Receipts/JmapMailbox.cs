using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenBudget.Connectors.Receipts;

/// <summary>
/// The mail server (Stalwart, JMAP: RFC 8620 / 8621) OpenBudget reads receipt mails from with one service account.
/// Each user's Inbox is shared read-only with that account by the admin, so it shows as an extra account in the
/// service account's JMAP session; <c>Mail:Accounts:&lt;user name&gt;</c> names it. Credentials come from the
/// environment (never committed); without URL, user name and password the mailbox is hidden.
/// </summary>
public sealed class JmapOptions
{
    public const string UrlSetting = "Mail:Jmap:Url";
    public const string UsernameSetting = "Mail:Jmap:Username";
    public const string PasswordSetting = "Mail:Jmap:Password";
    /// <summary><c>Mail:Accounts:&lt;OpenBudget user name&gt;</c> = the account name in the JMAP session (e.g. gunnar@beutner.name).</summary>
    public const string AccountsSection = "Mail:Accounts";

    public const string HttpClientName = "jmap";

    /// <summary>
    /// The server's https base URL (the session is then read from <c>/jmap/session</c>) or the session URL itself.
    /// Credentials are only ever sent to this host.
    /// </summary>
#pragma warning disable CA1056 // a configuration string (base or session URL)
    public string? Url { get; init; }
#pragma warning restore CA1056

    public string? Username { get; init; }

    public string? Password { get; init; }

    /// <summary>OpenBudget user name (case-insensitive) → JMAP account name.</summary>
    public IReadOnlyDictionary<string, string> Accounts { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long a fetched session (accounts, API and download URLs) is reused.</summary>
    public TimeSpan SessionLifetime { get; init; } = TimeSpan.FromMinutes(10);

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrEmpty(Password)
        && Uri.TryCreate(Url?.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;

    public Uri SessionUrl
    {
        get
        {
            var url = new Uri(Url!.Trim());
            return url.AbsolutePath is "" or "/" ? new Uri(url, "/jmap/session") : url;
        }
    }

    /// <summary>Whether <paramref name="url"/> is https on the configured host and port (the only place credentials go).</summary>
    public bool IsTrusted(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps && Uri.Compare(url, SessionUrl, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    public static JmapOptions FromConfiguration(IConfiguration configuration) => new()
    {
        Url = configuration[UrlSetting]?.Trim(),
        Username = configuration[UsernameSetting]?.Trim(),
        Password = configuration[PasswordSetting],
        Accounts = configuration.GetSection(AccountsSection).GetChildren()
            .Where(c => !string.IsNullOrWhiteSpace(c.Value))
            .ToDictionary(c => c.Key.Trim(), c => c.Value!.Trim(), StringComparer.OrdinalIgnoreCase),
    };
}

/// <summary>A failure reading a mailbox; <see cref="Exception.Message"/> is safe to show the user.</summary>
public class MailSourceException : Exception
{
    public MailSourceException() { }

    public MailSourceException(string message) : base(message) { }

    public MailSourceException(string message, Exception? innerException) : base(message, innerException) { }
}

public sealed record MailMessage(string Id, string? Subject);

/// <summary>A mail found by <see cref="IMailbox.SearchAsync"/>: subject, sender address and when it arrived.</summary>
public sealed record MailSummary(string Id, string? Subject, string? From, DateTime? ReceivedAt);

public sealed record MailAttachment(string BlobId, string? Name, string? Type, long? Size);

/// <summary>The mailbox reads receipts need (a seam for tests).</summary>
public interface IMailbox
{
    bool IsConfigured { get; }

    /// <summary>The account id of the account named <paramref name="accountName"/> in the session, or null when it is not shared with the service account.</summary>
    Task<string?> FindAccountAsync(string accountName, CancellationToken ct);

    /// <summary>
    /// Inbox mails with attachments received since <paramref name="since"/> (all when null) whose subject contains one
    /// of <paramref name="subjects"/>, newest first, at most <paramref name="max"/>.
    /// </summary>
    Task<IReadOnlyList<MailMessage>> QueryAsync(string accountId, DateTime? since, IReadOnlyList<string> subjects, int max, CancellationToken ct);

    /// <summary>
    /// Mails with attachments outside Trash and Junk received since <paramref name="since"/> that contain one of
    /// <paramref name="terms"/> anywhere (subject, body, attachment names), newest first, at most <paramref name="max"/>.
    /// </summary>
    Task<IReadOnlyList<MailSummary>> SearchAsync(string accountId, DateTime since, IReadOnlyList<string> terms, int max, CancellationToken ct);

    Task<IReadOnlyList<MailAttachment>> AttachmentsAsync(string accountId, string messageId, CancellationToken ct);

    Task<byte[]> DownloadAsync(string accountId, MailAttachment attachment, long maxBytes, CancellationToken ct);
}

/// <summary>JMAP over HTTPS with basic authentication of the service account. Credentials and mail contents are never logged.</summary>
public sealed class JmapMailbox : IMailbox, IDisposable
{
    private const int PageSize = 50;
    private static readonly string[] Capabilities = ["urn:ietf:params:jmap:core", "urn:ietf:params:jmap:mail"];

    private readonly IHttpClientFactory _http;
    private readonly JmapOptions _options;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private Session? _session;

    private sealed record Session(Uri ApiUrl, string DownloadUrl, IReadOnlyDictionary<string, string> AccountsByName, DateTime FetchedAt);

    public JmapMailbox(IHttpClientFactory http, JmapOptions options, TimeProvider clock)
    {
        _http = http;
        _options = options;
        _clock = clock;
    }

    public bool IsConfigured => _options.IsConfigured;

    public void Dispose() => _sessionGate.Dispose();

    public async Task<string?> FindAccountAsync(string accountName, CancellationToken ct)
    {
        var session = await GetSessionAsync(ct);
        return session.AccountsByName.TryGetValue(accountName, out var id) ? id : null;
    }

    public async Task<IReadOnlyList<MailMessage>> QueryAsync(string accountId, DateTime? since, IReadOnlyList<string> subjects, int max, CancellationToken ct)
    {
        // All folders the member shares with the service account except Trash and Junk: mail rules may file
        // receipts elsewhere (e.g. a "REWE" folder).
        var excluded = await TrashAndJunkAsync(accountId, ct);
        var conditions = new JsonArray { new JsonObject { ["hasAttachment"] = true } };
        if (excluded.Count > 0)
            conditions.Add(new JsonObject { ["inMailboxOtherThan"] = new JsonArray(excluded.Select(id => (JsonNode)id).ToArray()) });
        if (since is { } from) conditions.Add(new JsonObject { ["after"] = from.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) });
        if (subjects.Count > 0)
            conditions.Add(new JsonObject { ["operator"] = "OR", ["conditions"] = new JsonArray(subjects.Select(s => (JsonNode)new JsonObject { ["subject"] = s }).ToArray()) });

        var messages = new List<MailMessage>();
        var position = 0;
        while (messages.Count < max)
        {
            var responses = await CallAsync(
            [
                ["Email/query", new JsonObject
                {
                    ["accountId"] = accountId,
                    ["filter"] = new JsonObject { ["operator"] = "AND", ["conditions"] = conditions.DeepClone() },
                    ["sort"] = new JsonArray(new JsonObject { ["property"] = "receivedAt", ["isAscending"] = false }),
                    ["position"] = position,
                    ["limit"] = PageSize,
                }, "q"],
                ["Email/get", new JsonObject
                {
                    ["accountId"] = accountId,
                    ["#ids"] = new JsonObject { ["resultOf"] = "q", ["name"] = "Email/query", ["path"] = "/ids" },
                    ["properties"] = new JsonArray("id", "subject", "receivedAt"),
                }, "g"],
            ], ct);
            var ids = Result(responses, "q", "Email/query")["ids"]?.AsArray() ?? [];
            foreach (var m in Result(responses, "g", "Email/get")["list"]?.AsArray() ?? [])
                if (m?["id"]?.GetValue<string>() is { } id)
                    messages.Add(new MailMessage(id, m["subject"]?.GetValue<string>()));
            if (ids.Count < PageSize) break;
            position += PageSize;
        }
        return messages.Take(max).ToList();
    }

    public async Task<IReadOnlyList<MailSummary>> SearchAsync(string accountId, DateTime since, IReadOnlyList<string> terms, int max, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(terms);
        var excluded = await TrashAndJunkAsync(accountId, ct);
        var conditions = new JsonArray
        {
            new JsonObject { ["hasAttachment"] = true },
            new JsonObject { ["after"] = since.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) },
        };
        if (excluded.Count > 0)
            conditions.Add(new JsonObject { ["inMailboxOtherThan"] = new JsonArray(excluded.Select(id => (JsonNode)id).ToArray()) });
        if (terms.Count > 0)
            conditions.Add(new JsonObject { ["operator"] = "OR", ["conditions"] = new JsonArray(terms.Select(t => (JsonNode)new JsonObject { ["text"] = t }).ToArray()) });
        var messages = new List<MailSummary>();
        var position = 0;
        while (messages.Count < max)
        {
            var responses = await CallAsync(
            [
                ["Email/query", new JsonObject
                {
                    ["accountId"] = accountId,
                    ["filter"] = new JsonObject { ["operator"] = "AND", ["conditions"] = conditions.DeepClone() },
                    ["sort"] = new JsonArray(new JsonObject { ["property"] = "receivedAt", ["isAscending"] = false }),
                    ["position"] = position,
                    ["limit"] = PageSize,
                }, "q"],
                ["Email/get", new JsonObject
                {
                    ["accountId"] = accountId,
                    ["#ids"] = new JsonObject { ["resultOf"] = "q", ["name"] = "Email/query", ["path"] = "/ids" },
                    ["properties"] = new JsonArray("id", "subject", "from", "receivedAt"),
                }, "g"],
            ], ct);
            var ids = Result(responses, "q", "Email/query")["ids"]?.AsArray() ?? [];
            foreach (var m in Result(responses, "g", "Email/get")["list"]?.AsArray() ?? [])
                if (m?["id"]?.GetValue<string>() is { } id)
                    messages.Add(new MailSummary(id, m["subject"]?.GetValue<string>(),
                        m["from"]?.AsArray().FirstOrDefault()?["email"]?.GetValue<string>(),
                        DateTime.TryParse(m["receivedAt"]?.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null));
            if (ids.Count < PageSize) break;
            position += PageSize;
        }
        return messages.Take(max).ToList();
    }

    public async Task<IReadOnlyList<MailAttachment>> AttachmentsAsync(string accountId, string messageId, CancellationToken ct)
    {
        var responses = await CallAsync(
        [
            ["Email/get", new JsonObject
            {
                ["accountId"] = accountId,
                ["ids"] = new JsonArray(messageId),
                ["properties"] = new JsonArray("id", "attachments"),
                ["bodyProperties"] = new JsonArray("blobId", "name", "type", "size"),
            }, "a"],
        ], ct);
        var list = new List<MailAttachment>();
        foreach (var m in Result(responses, "a", "Email/get")["list"]?.AsArray() ?? [])
            foreach (var a in m?["attachments"]?.AsArray() ?? [])
                if (a?["blobId"]?.GetValue<string>() is { } blob)
                    list.Add(new MailAttachment(blob, a["name"]?.GetValue<string>(), a["type"]?.GetValue<string>(),
                        a["size"] is JsonValue v && v.TryGetValue<long>(out var size) ? size : null));
        return list;
    }

    public async Task<byte[]> DownloadAsync(string accountId, MailAttachment attachment, long maxBytes, CancellationToken ct)
    {
        var session = await GetSessionAsync(ct);
        var url = session.DownloadUrl
            .Replace("{accountId}", Uri.EscapeDataString(accountId), StringComparison.Ordinal)
            .Replace("{blobId}", Uri.EscapeDataString(attachment.BlobId), StringComparison.Ordinal)
            .Replace("{name}", Uri.EscapeDataString(attachment.Name ?? "attachment"), StringComparison.Ordinal)
            .Replace("{type}", Uri.EscapeDataString(attachment.Type ?? "application/octet-stream"), StringComparison.Ordinal);
        using var request = Authorized(HttpMethod.Get, Trusted(new Uri(session.ApiUrl, url)));
        using var response = await SendAsync(request, ct);
        if (response.Content.Headers.ContentLength > maxBytes) throw new MailSourceException("The attachment is too large.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes) throw new MailSourceException("The attachment is too large.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
        }
        return buffer.ToArray();
    }

    private async Task<IReadOnlyList<string>> TrashAndJunkAsync(string accountId, CancellationToken ct)
    {
        var responses = await CallAsync(
        [
            ["Mailbox/get", new JsonObject { ["accountId"] = accountId, ["properties"] = new JsonArray("role") }, "m"],
        ], ct);
        return (Result(responses, "m", "Mailbox/get")["list"]?.AsArray() ?? [])
            .Where(m => m?["role"]?.GetValue<string>() is "trash" or "junk")
            .Select(m => m!["id"]!.GetValue<string>()).ToList();
    }

    private async Task<Session> GetSessionAsync(CancellationToken ct)
    {
        if (!IsConfigured) throw new InvalidOperationException("JMAP is not configured.");
        var now = _clock.GetUtcNow().UtcDateTime;
        if (_session is { } cached && now - cached.FetchedAt < _options.SessionLifetime) return cached;
        await _sessionGate.WaitAsync(ct);
        try
        {
            if (_session is { } again && now - again.FetchedAt < _options.SessionLifetime) return again;
            var root = await GetSessionDocumentAsync(ct);
            var api = root["apiUrl"]?.GetValue<string>() ?? throw new MailSourceException("The mail server's JMAP session has no API URL.");
            var download = root["downloadUrl"]?.GetValue<string>() ?? throw new MailSourceException("The mail server's JMAP session has no download URL.");
            var accounts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // Only accounts shared with the service account (not its own) that offer mail; a name listed twice is ambiguous and left out.
            var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, account) in root["accounts"]?.AsObject() ?? [])
            {
                if (account?["name"]?.GetValue<string>() is not { } name) continue;
                if (account["isPersonal"] is not JsonValue personal || !personal.TryGetValue<bool>(out var isPersonal) || isPersonal) continue;
                if (account["accountCapabilities"] is not JsonObject caps || !caps.ContainsKey("urn:ietf:params:jmap:mail")) continue;
                if (!accounts.TryAdd(name, id)) ambiguous.Add(name);
            }
            foreach (var name in ambiguous) accounts.Remove(name);
            var apiUrl = Trusted(new Uri(_options.SessionUrl, api));
            Trusted(new Uri(apiUrl, download.Replace("{", "", StringComparison.Ordinal).Replace("}", "", StringComparison.Ordinal)));
            return _session = new Session(apiUrl, download, accounts, now);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <summary>The session object; redirects are followed by hand, and only on the configured host.</summary>
    private async Task<JsonObject> GetSessionDocumentAsync(CancellationToken ct)
    {
        var url = _options.SessionUrl;
        var hops = 0;
        while (true)
        {
            using var request = Authorized(HttpMethod.Get, Trusted(url));
            using var response = await SendAsync(request, ct, allowRedirect: hops < 3);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } next)
            {
                url = new Uri(url, next);
                hops++;
                continue;
            }
            return await ParseAsync(response, ct);
        }
    }

    private Uri Trusted(Uri url) =>
        _options.IsTrusted(url) ? url : throw new MailSourceException("The mail server pointed OpenBudget at another host; refused.");

    /// <summary>One JMAP request; returns the method responses by call id.</summary>
    private async Task<Dictionary<string, (string Name, JsonObject Args)>> CallAsync(JsonArray[] calls, CancellationToken ct)
    {
        var session = await GetSessionAsync(ct);
        var body = new JsonObject { ["using"] = new JsonArray(Capabilities.Select(c => (JsonNode)c).ToArray()), ["methodCalls"] = new JsonArray(calls) };
        using var request = Authorized(HttpMethod.Post, session.ApiUrl);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await SendAsync(request, ct);
        var root = await ParseAsync(response, ct);
        var result = new Dictionary<string, (string, JsonObject)>(StringComparer.Ordinal);
        foreach (var r in root["methodResponses"]?.AsArray() ?? [])
            if (r is JsonArray { Count: 3 } a && a[0]?.GetValue<string>() is { } name && a[1] is JsonObject args && a[2]?.GetValue<string>() is { } id)
                result[id] = (name, args);
        return result;
    }

    private static JsonObject Result(Dictionary<string, (string Name, JsonObject Args)> responses, string callId, string method)
    {
        if (!responses.TryGetValue(callId, out var r)) throw new MailSourceException("The mail server answered unexpectedly.");
        if (r.Name == "error")
            throw new MailSourceException(r.Args["type"]?.GetValue<string>() switch
            {
                "accountNotFound" or "forbidden" => "The mailbox is not shared with OpenBudget's mail account.",
                var type => $"The mail server refused {method} ({type}).",
            });
        return r.Args;
    }

    private HttpRequestMessage Authorized(HttpMethod method, Uri url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.Username}:{_options.Password}")));
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct, bool allowRedirect = false)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.CreateClient(JmapOptions.HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new MailSourceException("The mail server could not be reached.", ex);
        }
        if (response.IsSuccessStatusCode || (allowRedirect && (int)response.StatusCode is >= 300 and < 400 && response.Headers.Location != null)) return response;
        var status = response.StatusCode;
        response.Dispose();
        if (status == HttpStatusCode.Unauthorized) _session = null;
        throw new MailSourceException(status switch
        {
            HttpStatusCode.Unauthorized => "The mail server refused OpenBudget's mail account (Mail:Jmap:Username / Password).",
            HttpStatusCode.Forbidden => "The mailbox is not shared with OpenBudget's mail account.",
            HttpStatusCode.NotFound => "The mail or attachment no longer exists.",
            HttpStatusCode.TooManyRequests => "The mail server is throttling requests; the mailbox is read again later.",
            _ => $"The mail server answered with HTTP {(int)status}.",
        });
    }

    private static async Task<JsonObject> ParseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject
                ?? throw new MailSourceException("The mail server answered unexpectedly.");
        }
        catch (JsonException ex)
        {
            throw new MailSourceException("The mail server answered unexpectedly.", ex);
        }
    }
}
