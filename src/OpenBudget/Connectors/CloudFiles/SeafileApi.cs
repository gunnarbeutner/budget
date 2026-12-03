using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace OpenBudget.Connectors.CloudFiles;

/// <summary>
/// The Seafile server OpenBudget reads PortfolioPerformance files from, with one service account whose token comes
/// from the environment (never committed). Owners share their libraries (or folders) read-only with that account.
/// Without a base URL and token the feature is hidden.
/// </summary>
public sealed class SeafileOptions
{
    public const string BaseUrlSetting = "Seafile:BaseUrl";
    public const string TokenSetting = "Seafile:Token";
    /// <summary><c>Seafile:Accounts:&lt;OpenBudget user name&gt;</c> = the Seafile owner of the libraries the user may link: the account's contact e-mail or its internal id ("…@auth.local").</summary>
    public const string AccountsSection = "Seafile:Accounts";

    /// <summary>Name of the <see cref="IHttpClientFactory"/> client for Seafile.</summary>
    public const string HttpClientName = "seafile";

#pragma warning disable CA1056 // a configuration string, used as a prefix
    public string? BaseUrl { get; init; }
#pragma warning restore CA1056

    public string? Token { get; init; }

    /// <summary>OpenBudget user name (case-insensitive) → Seafile account of the libraries' owner.</summary>
    public IReadOnlyDictionary<string, string> Accounts { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Minimum time between two automatic checks of a user's linked files (page loads in between do nothing).</summary>
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Largest file downloaded (a Portfolio Performance file, a booking document or an invoice).</summary>
    public long MaxDownloadBytes { get; init; } = 256L * 1024 * 1024;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(Token);

    public static SeafileOptions FromConfiguration(IConfiguration configuration) => new()
    {
        BaseUrl = configuration[BaseUrlSetting]?.Trim().TrimEnd('/'),
        Token = configuration[TokenSetting]?.Trim(),
        Accounts = configuration.GetSection(AccountsSection).GetChildren()
            .Where(c => !string.IsNullOrWhiteSpace(c.Value))
            .ToDictionary(c => c.Key.Trim(), c => c.Value!.Trim(), StringComparer.OrdinalIgnoreCase),
    };
}

/// <summary>A library visible to the service account; <see cref="Owner"/> is the account that shared it.</summary>
public sealed record SeafileRepo(string Id, string Name, string? Owner, string? OwnerName, string? OwnerContactEmail = null)
{
    /// <summary>
    /// Whether the library belongs to <paramref name="account"/>: the owner id (for SSO users a virtual
    /// "…@auth.local" id) or the owner's contact e-mail, case-insensitive.
    /// </summary>
    public bool IsOwnedBy(string account) =>
        string.Equals(Owner, account, StringComparison.OrdinalIgnoreCase) || string.Equals(OwnerContactEmail, account, StringComparison.OrdinalIgnoreCase);
}

public sealed record SeafileDirEntry(string Name, bool IsDir, long? Size, DateTime? ModifiedUtc);

/// <summary>A file's details; <see cref="Id"/> is the content object id, which changes exactly when the content does.</summary>
public sealed record SeafileFileDetail(string Name, string? Id, DateTime? ModifiedUtc, long? Size);

/// <summary>The Seafile REST calls OpenBudget makes as its service account (a seam for tests).</summary>
public interface ISeafileApi
{
    bool IsConfigured { get; }

    Task<IReadOnlyList<SeafileRepo>> ListReposAsync(CancellationToken ct);

    /// <summary>The library, or null when it does not exist or is not shared with the service account.</summary>
    Task<SeafileRepo?> GetRepoAsync(string repoId, CancellationToken ct);

    Task<IReadOnlyList<SeafileDirEntry>> ListDirAsync(string repoId, string path, CancellationToken ct);

    Task<SeafileFileDetail> GetFileDetailAsync(string repoId, string path, CancellationToken ct);

    Task<byte[]> DownloadAsync(string repoId, string path, long maxBytes, CancellationToken ct);

    /// <summary>Creates the folder and the missing folders above it (nothing when it exists).</summary>
    Task CreateDirAsync(string repoId, string path, CancellationToken ct);

    /// <summary>Uploads a new file into <paramref name="dir"/>; Seafile never overwrites an existing file here (it would pick another name).</summary>
    Task UploadAsync(string repoId, string dir, string name, byte[] content, CancellationToken ct);
}

/// <summary>Seafile Web API v2 (<c>/api2/…</c>) with <c>Authorization: Token &lt;t&gt;</c>. The token is never logged.</summary>
public sealed class SeafileApi : ISeafileApi
{
    private readonly IHttpClientFactory _http;
    private readonly SeafileOptions _options;

    public SeafileApi(IHttpClientFactory http, SeafileOptions options)
    {
        _http = http;
        _options = options;
    }

    public bool IsConfigured => _options.IsConfigured;

    public async Task<IReadOnlyList<SeafileRepo>> ListReposAsync(CancellationToken ct)
    {
        using var doc = await GetJsonAsync("/api2/repos/", ct);
        return doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement.EnumerateArray().Select(ToRepo).OfType<SeafileRepo>().ToList()
            : [];
    }

    /// <summary>
    /// The library from the service account's library list. The detail endpoint (/api2/repos/{id}/) is not used:
    /// for a library shared with the requesting account Seafile 14 reports its owner as "share" there, without the
    /// owner id or contact e-mail that the ownership check needs.
    /// </summary>
    public async Task<SeafileRepo?> GetRepoAsync(string repoId, CancellationToken ct) =>
        (await ListReposAsync(ct)).FirstOrDefault(r => string.Equals(r.Id, repoId, StringComparison.Ordinal));

    public async Task<IReadOnlyList<SeafileDirEntry>> ListDirAsync(string repoId, string path, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"/api2/repos/{Uri.EscapeDataString(repoId)}/dir/?p={Uri.EscapeDataString(path)}", ct);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        return doc.RootElement.EnumerateArray()
            .Where(e => Str(e, "name") != null)
            .Select(e => new SeafileDirEntry(Str(e, "name")!, Str(e, "type") == "dir", Long(e, "size"), Unix(e, "mtime")))
            .ToList();
    }

    public async Task<SeafileFileDetail> GetFileDetailAsync(string repoId, string path, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"/api2/repos/{Uri.EscapeDataString(repoId)}/file/detail/?p={Uri.EscapeDataString(path)}", ct);
        var e = doc.RootElement;
        if (Str(e, "type") == "dir") throw new CloudException("The linked item is a folder, not a file.");
        return new SeafileFileDetail(Str(e, "name") ?? Path.GetFileName(path), Str(e, "id"), Unix(e, "mtime"), Long(e, "size"));
    }

    public async Task<byte[]> DownloadAsync(string repoId, string path, long maxBytes, CancellationToken ct)
    {
        // The file endpoint answers with a one-time download link (a JSON string).
        using var doc = await GetJsonAsync($"/api2/repos/{Uri.EscapeDataString(repoId)}/file/?p={Uri.EscapeDataString(path)}&reuse=1", ct);
        if (doc.RootElement.ValueKind != JsonValueKind.String || !Uri.TryCreate(doc.RootElement.GetString(), UriKind.Absolute, out var url))
            throw new CloudException("Seafile did not return a download link.");
        using var response = await SendAsync(url, ct);
        await EnsureSuccessAsync(response);
        if (response.Content.Headers.ContentLength > maxBytes) throw new CloudException("The file is too large to read.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes) throw new CloudException("The file is too large to read.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
        }
        return buffer.ToArray();
    }

    public async Task CreateDirAsync(string repoId, string path, CancellationToken ct)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var depth = 1; depth <= parts.Length; depth++)
        {
            var current = "/" + string.Join('/', parts[..depth]);
            try
            {
                if ((await ListDirAsync(repoId, current, ct)) is not null) continue;
            }
            catch (SeafileNotFoundException)
            {
                // missing: created below
            }
            using var content = new FormUrlEncodedContent([new("operation", "mkdir")]);
            using var response = await SendAsync(HttpMethod.Post, new Uri($"{_options.BaseUrl}/api2/repos/{Uri.EscapeDataString(repoId)}/dir/?p={Uri.EscapeDataString(current)}"), content, ct);
            await EnsureSuccessAsync(response);
        }
    }

    public async Task UploadAsync(string repoId, string dir, string name, byte[] content, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"/api2/repos/{Uri.EscapeDataString(repoId)}/upload-link/?p={Uri.EscapeDataString(dir)}", ct);
        if (doc.RootElement.ValueKind != JsonValueKind.String || !Uri.TryCreate(doc.RootElement.GetString(), UriKind.Absolute, out var url))
            throw new CloudException("Seafile did not return an upload link.");
        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent(content);
        using var parentDir = new StringContent(dir);
        using var replace = new StringContent("0");
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", name);
        form.Add(parentDir, "parent_dir");
        form.Add(replace, "replace");
        using var response = await SendAsync(HttpMethod.Post, new Uri(url + (url.Query.Length > 0 ? "&" : "?") + "ret-json=1"), form, ct);
        await EnsureSuccessAsync(response);
    }

    private async Task<JsonDocument> GetJsonAsync(string relative, CancellationToken ct)
    {
        if (!IsConfigured) throw new InvalidOperationException("Seafile is not configured.");
        using var response = await SendAsync(new Uri(_options.BaseUrl + relative), ct);
        await EnsureSuccessAsync(response);
        try
        {
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        }
        catch (JsonException ex)
        {
            throw new CloudException("Seafile answered unexpectedly.", ex);
        }
    }

    private Task<HttpResponseMessage> SendAsync(Uri url, CancellationToken ct) => SendAsync(HttpMethod.Get, url, null, ct);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri url, HttpContent? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        // Only the Seafile server gets the token (download links may point at its file server).
        if (url.AbsoluteUri.StartsWith(_options.BaseUrl + "/", StringComparison.OrdinalIgnoreCase))
            request.Headers.Authorization = new AuthenticationHeaderValue("Token", _options.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            return await _http.CreateClient(SeafileOptions.HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new CloudException("Seafile could not be reached.", ex);
        }
    }

    private static Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return Task.CompletedTask;
        throw response.StatusCode switch
        {
            HttpStatusCode.NotFound => new SeafileNotFoundException(),
            HttpStatusCode.Unauthorized => new CloudException("Seafile refused OpenBudget's service account token (Seafile:Token)."),
            HttpStatusCode.Forbidden => new CloudException("The file or folder is not shared with OpenBudget's Seafile account."),
            HttpStatusCode.TooManyRequests => new CloudException("Seafile is throttling requests; try again later."),
            _ => new CloudException($"Seafile answered with HTTP {(int)response.StatusCode}."),
        };
    }

    private static SeafileRepo? ToRepo(JsonElement e) =>
        Str(e, "id") is { } id && Str(e, "name") is { } name
            ? new SeafileRepo(id, name, Str(e, "owner") ?? Str(e, "owner_email"), Str(e, "owner_name") ?? Str(e, "owner_nickname"), Str(e, "owner_contact_email"))
            : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : null;

    private static DateTime? Unix(JsonElement e, string name) =>
        Long(e, name) is { } s ? DateTimeOffset.FromUnixTimeSeconds(s).UtcDateTime : null;
}

/// <summary>Seafile answered 404: the library, folder or file does not exist (or is not shared with the service account).</summary>
public sealed class SeafileNotFoundException : CloudException
{
    public SeafileNotFoundException() : base("The file or folder no longer exists or is no longer shared with OpenBudget.") { }

    public SeafileNotFoundException(string message) : base(message) { }

    public SeafileNotFoundException(string message, Exception? innerException) : base(message, innerException) { }
}
