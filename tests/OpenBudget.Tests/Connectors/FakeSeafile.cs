using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;

namespace OpenBudget.Tests.Connectors;

/// <summary>
/// A stand-in for a Seafile server's Web API v2 (<c>/api2/repos/…</c>) as seen by OpenBudget's service account:
/// libraries shared with it (each with an owner), folders and files with a content id that changes on every update.
/// </summary>
#pragma warning disable CA1034, CA2000 // test fake: nested types; responses are owned by the caller
public sealed class FakeSeafile : HttpMessageHandler
{
    public const string BaseUrl = "https://seafile.test";
    public const string Token = "test-seafile-token";

    public sealed class Library
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string Owner { get; init; }
        public string? OwnerName { get; init; }
        public string? OwnerContactEmail { get; init; }
        public HashSet<string> Folders { get; } = new(StringComparer.Ordinal) { "/" };
        public Dictionary<string, (byte[] Content, int Version)> Files { get; } = new(StringComparer.Ordinal);
    }

    private readonly ConcurrentDictionary<string, Library> _repos = new(StringComparer.Ordinal);

    public ConcurrentQueue<string> Requests { get; } = new();

    public int Downloads => Requests.Count(r => r.StartsWith("GET /seafhttp/", StringComparison.Ordinal));

    public void Reset()
    {
        _repos.Clear();
        Requests.Clear();
    }

    public Library AddRepo(string id, string name, string owner, string? ownerName = null, string? contactEmail = null) =>
        _repos[id] = new Library { Id = id, Name = name, Owner = owner, OwnerName = ownerName, OwnerContactEmail = contactEmail };

    public void AddFile(string repoId, string path, byte[] content)
    {
        var repo = _repos[repoId];
        var folder = path[..path.LastIndexOf('/')];
        for (var f = folder; f.Length > 0; f = f[..f.LastIndexOf('/')]) repo.Folders.Add(f);
        repo.Files[path] = (content, repo.Files.TryGetValue(path, out var old) ? old.Version + 1 : 1);
    }

    public void RemoveFile(string repoId, string path) => _repos[repoId].Files.Remove(path);

    public void RemoveRepo(string repoId) => _repos.TryRemove(repoId, out _);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Requests.Enqueue($"{request.Method} {uri.AbsolutePath}{uri.Query}");
        if (!uri.AbsoluteUri.StartsWith(BaseUrl + "/", StringComparison.Ordinal)) return Status(HttpStatusCode.BadGateway);

        if (uri.AbsolutePath.StartsWith("/seafhttp/upload/", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            return UploadAsync(uri.AbsolutePath["/seafhttp/upload/".Length..], (MultipartFormDataContent)request.Content!);

        if (uri.AbsolutePath.StartsWith("/seafhttp/", StringComparison.Ordinal))
        {
            var parts = uri.AbsolutePath["/seafhttp/".Length..].Split('/', 2);
            var p = "/" + Uri.UnescapeDataString(parts[1]);
            return _repos.TryGetValue(parts[0], out var r) && r.Files.TryGetValue(p, out var f)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(f.Content) })
                : Status(HttpStatusCode.NotFound);
        }

        if (request.Headers.Authorization is not { Scheme: "Token", Parameter: Token }) return Status(HttpStatusCode.Unauthorized);
        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments is not ["api2", "repos", ..]) return Status(HttpStatusCode.NotFound);
        if (segments.Length == 2)
            return Json(_repos.Values.Select(r => new { type = "srepo", id = r.Id, name = r.Name, owner = r.Owner, owner_name = r.OwnerName, owner_contact_email = r.OwnerContactEmail, permission = "r" }));

        if (!_repos.TryGetValue(segments[2], out var repo)) return Status(HttpStatusCode.NotFound);
        var path = HttpUtility.ParseQueryString(uri.Query)["p"] ?? "/";
        switch (segments.Length > 3 ? string.Join('/', segments[3..]) : "")
        {
            case "":
                // Like Seafile 14 for a library shared with the requesting account: the detail names no real
                // owner ("share") and has no owner_contact_email; only the list (/api2/repos/) does.
                return Json(new { type = "repo", id = repo.Id, name = repo.Name, owner = "share", permission = "r" });
            case "dir" when request.Method == HttpMethod.Post:
                var parentDir = path[..Math.Max(1, path.LastIndexOf('/'))];
                if (!repo.Folders.Contains(parentDir)) return Status(HttpStatusCode.NotFound);
                repo.Folders.Add(path);
                return Json("success");
            case "upload-link":
                return Json($"{BaseUrl}/seafhttp/upload/{repo.Id}");
            case "dir":
                if (!repo.Folders.Contains(path)) return Status(HttpStatusCode.NotFound);
                var prefix = path == "/" ? "/" : path + "/";
                bool Child(string p) => p.StartsWith(prefix, StringComparison.Ordinal) && p.Length > prefix.Length && !p[prefix.Length..].Contains('/', StringComparison.Ordinal);
                return Json(repo.Folders.Where(Child).Select(f => (object)new { type = "dir", name = f[prefix.Length..], id = "d", mtime = 1_700_000_000 })
                    .Concat(repo.Files.Where(f => Child(f.Key)).Select(f => (object)new { type = "file", name = f.Key[prefix.Length..], id = ContentId(repo, f.Key, f.Value.Version), size = f.Value.Content.Length, mtime = Mtime(f.Value.Version) })));
            case "file/detail":
                if (repo.Folders.Contains(path)) return Json(new { type = "dir", name = path, id = "d" });
                return repo.Files.TryGetValue(path, out var file)
                    ? Json(new { type = "file", name = path[(path.LastIndexOf('/') + 1)..], id = ContentId(repo, path, file.Version), size = file.Content.Length, mtime = Mtime(file.Version) })
                    : Status(HttpStatusCode.NotFound);
            case "file":
                return repo.Files.ContainsKey(path)
                    ? Json($"{BaseUrl}/seafhttp/{repo.Id}/{Uri.EscapeDataString(path.TrimStart('/'))}")
                    : Status(HttpStatusCode.NotFound);
            default:
                return Status(HttpStatusCode.NotFound);
        }
    }

    /// <summary>Like Seafile with replace=0: a taken name gets " (1)" appended instead of overwriting.</summary>
    private async Task<HttpResponseMessage> UploadAsync(string repoId, MultipartFormDataContent form)
    {
        if (!_repos.TryGetValue(repoId, out var repo)) return new HttpResponseMessage(HttpStatusCode.NotFound);
        string? dir = null, name = null;
        byte[]? content = null;
        foreach (var part in form)
            switch (part.Headers.ContentDisposition?.Name?.Trim('"'))
            {
                case "parent_dir": dir = await part.ReadAsStringAsync(); break;
                case "file": name = part.Headers.ContentDisposition!.FileName?.Trim('"'); content = await part.ReadAsByteArrayAsync(); break;
            }
        if (dir == null || name == null || content == null || !repo.Folders.Contains(dir)) return new HttpResponseMessage(HttpStatusCode.BadRequest);
        var path = (dir == "/" ? "" : dir) + "/" + name;
        if (repo.Files.ContainsKey(path)) path = path[..^4] + " (1).pdf";
        repo.Files[path] = (content, 1);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
    }

    private static string ContentId(Library repo, string path, int version) => $"{repo.Id}:{path}:v{version}";

    private static long Mtime(int version) => 1_700_000_000 + version * 60;

    private static Task<HttpResponseMessage> Json(object value) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") });

    private static Task<HttpResponseMessage> Status(HttpStatusCode code) =>
        Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent("{}") });
}
