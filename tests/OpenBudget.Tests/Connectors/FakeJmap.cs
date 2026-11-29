using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace OpenBudget.Tests.Connectors;

/// <summary>
/// A stand-in for a JMAP mail server (RFC 8620 / 8621) as seen by OpenBudget's service account: a session listing
/// the accounts shared with it, Mailbox/get (Inbox, REWE, Trash), Email/query (inMailbox, inMailboxOtherThan, hasAttachment, after, subject
/// contains, OR/AND), Email/get (with result references) and blob downloads.
/// </summary>
#pragma warning disable CA1034, CA2000 // test fake: nested record types; responses are owned by the caller
public sealed class FakeJmap : HttpMessageHandler
{
    public const string BaseUrl = "https://mail.test";
    public const string Username = "services";
    public const string Password = "test-app-password";

    public sealed record FakeMail(string Id, string Subject, DateTime Received, IReadOnlyList<(string BlobId, string Name, byte[] Content)> Attachments, string Folder = "inbox");

    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, (string Id, List<FakeMail> Mails)> _accounts = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<string> Requests { get; } = new();

    public int AttachmentDownloads => Requests.Count(r => r.StartsWith("GET /jmap/download/", StringComparison.Ordinal));

    public int SessionFetches => Requests.Count(r => r == "GET /jmap/session");

    /// <summary>Overrides the session's apiUrl (a server pointing elsewhere).</summary>
    public string ApiUrl { get; set; } = "/jmap/api";

    /// <summary>Where /.well-known/jmap redirects to.</summary>
    public string WellKnownRedirect { get; set; } = "/jmap/session";

    public void Reset()
    {
        _accounts.Clear();
        Requests.Clear();
        ApiUrl = "/jmap/api";
        WellKnownRedirect = "/jmap/session";
    }

    /// <summary>Shares the Inbox of <paramref name="accountName"/> with the service account.</summary>
    public void Share(string accountName) => _accounts.TryAdd(accountName, ("acc-" + (_accounts.Count + 1), []));

    public void AddMail(string accountName, FakeMail mail)
    {
        Share(accountName);
        lock (_lock) _accounts[accountName].Mails.Add(mail);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Requests.Enqueue($"{request.Method} {uri.AbsolutePath}");
        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{Password}"));
        if (request.Headers.Authorization?.ToString() != expected) return new HttpResponseMessage(HttpStatusCode.Unauthorized);

        if (uri.AbsolutePath == "/.well-known/jmap")
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
            redirect.Headers.Location = new Uri(WellKnownRedirect, UriKind.RelativeOrAbsolute);
            return redirect;
        }

        if (uri.AbsolutePath == "/jmap/session")
        {
            static JsonObject Caps() => new() { ["urn:ietf:params:jmap:core"] = new JsonObject(), ["urn:ietf:params:jmap:mail"] = new JsonObject() };
            var accounts = new JsonObject();
            foreach (var (name, (id, _)) in _accounts) accounts[id] = new JsonObject { ["name"] = name, ["isPersonal"] = false, ["isReadOnly"] = true, ["accountCapabilities"] = Caps() };
            accounts["acc-self"] = new JsonObject { ["name"] = Username + "@example.test", ["isPersonal"] = true, ["accountCapabilities"] = Caps() };
            return Json(new JsonObject
            {
                ["apiUrl"] = ApiUrl,
                ["downloadUrl"] = BaseUrl + "/jmap/download/{accountId}/{blobId}/{name}?accept={type}",
                ["accounts"] = accounts,
            });
        }

        if (uri.AbsolutePath.StartsWith("/jmap/download/", StringComparison.Ordinal))
        {
            var parts = uri.AbsolutePath["/jmap/download/".Length..].Split('/');
            var account = _accounts.Values.FirstOrDefault(a => a.Id == Uri.UnescapeDataString(parts[0]));
            var blob = account.Mails?.SelectMany(m => m.Attachments).FirstOrDefault(a => a.BlobId == Uri.UnescapeDataString(parts[1]));
            return blob is { Content: { } content }
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (uri.AbsolutePath != "/jmap/api" || request.Method != HttpMethod.Post) return new HttpResponseMessage(HttpStatusCode.NotFound);
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
        var results = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var responses = new JsonArray();
        foreach (var call in body["methodCalls"]!.AsArray())
        {
            var name = call![0]!.GetValue<string>();
            var args = call[1]!.AsObject();
            var id = call[2]!.GetValue<string>();
            var accountId = args["accountId"]!.GetValue<string>();
            var account = _accounts.Values.FirstOrDefault(a => a.Id == accountId);
            if (account.Mails == null)
            {
                responses.Add(new JsonArray("error", new JsonObject { ["type"] = "accountNotFound" }, id));
                continue;
            }
            List<FakeMail> mails;
            lock (_lock) mails = account.Mails.ToList();
            JsonObject result = name switch
            {
                "Mailbox/query" => new JsonObject { ["ids"] = new JsonArray("inbox-" + accountId) },
                // Folders like Stalwart's: Inbox and Trash have roles, a rule-filled "REWE" folder has none.
                "Mailbox/get" => new JsonObject
                {
                    ["list"] = new JsonArray(
                    new JsonObject { ["id"] = "inbox-" + accountId, ["role"] = "inbox" },
                    new JsonObject { ["id"] = "rewe-" + accountId, ["role"] = null },
                    new JsonObject { ["id"] = "trash-" + accountId, ["role"] = "trash" })
                },
                "Email/query" => Query(mails, accountId, args),
                "Email/get" => Get(mails, args, results),
                _ => throw new InvalidOperationException(name),
            };
            results[id] = result;
            responses.Add(new JsonArray(name, result, id));
        }
        return Json(new JsonObject { ["methodResponses"] = responses });
    }

    private static JsonObject Query(List<FakeMail> mails, string accountId, JsonObject args)
    {
        var matching = mails.Where(m => Matches(m, accountId, args["filter"])).OrderByDescending(m => m.Received).ToList();
        var position = args["position"]?.GetValue<int>() ?? 0;
        var limit = args["limit"]?.GetValue<int>() ?? 100;
        return new JsonObject { ["ids"] = new JsonArray(matching.Skip(position).Take(limit).Select(m => (JsonNode)m.Id).ToArray()) };
    }

    private static bool Matches(FakeMail m, string accountId, JsonNode? filter)
    {
        if (filter is not JsonObject f) return true;
        if (f["operator"]?.GetValue<string>() is { } op)
        {
            var parts = f["conditions"]!.AsArray().Select(c => Matches(m, accountId, c)).ToList();
            return op == "OR" ? parts.Any(x => x) : parts.All(x => x);
        }
        var folder = m.Folder + "-" + accountId;
        if (f["inMailbox"]?.GetValue<string>() is { } mailbox && mailbox != folder) return false;
        if (f["inMailboxOtherThan"] is JsonArray others && others.Any(o => o!.GetValue<string>() == folder)) return false;
        if (f["hasAttachment"]?.GetValue<bool>() == true && m.Attachments.Count == 0) return false;
        if (f["after"]?.GetValue<string>() is { } after && m.Received <= DateTime.Parse(after, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal)) return false;
        if (f["subject"]?.GetValue<string>() is { } subject && !m.Subject.Contains(subject, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static JsonObject Get(List<FakeMail> mails, JsonObject args, Dictionary<string, JsonObject> results)
    {
        IEnumerable<string> ids = args["ids"] is JsonArray direct
            ? direct.Select(i => i!.GetValue<string>())
            : results[args["#ids"]!["resultOf"]!.GetValue<string>()]["ids"]!.AsArray().Select(i => i!.GetValue<string>());
        var list = new JsonArray();
        foreach (var id in ids)
            if (mails.FirstOrDefault(m => m.Id == id) is { } m)
                list.Add(new JsonObject
                {
                    ["id"] = m.Id,
                    ["subject"] = m.Subject,
                    ["receivedAt"] = m.Received.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
                    ["attachments"] = new JsonArray(m.Attachments.Select(a => (JsonNode)new JsonObject
                    {
                        ["blobId"] = a.BlobId,
                        ["name"] = a.Name,
                        ["type"] = "application/pdf",
                        ["size"] = a.Content.Length,
                    }).ToArray()),
                });
        return new JsonObject { ["list"] = list, ["notFound"] = new JsonArray() };
    }

    private static HttpResponseMessage Json(JsonNode node) =>
        new(HttpStatusCode.OK) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };
}
