using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenBudget.Connectors;
using OpenBudget.Models;
using OpenBudget.Services;
using Xunit;

namespace OpenBudget.Tests;

/// <summary>
/// The MCP API's documents (/api/mcp/v1/documents): listing and reading the bank's documents with a personal API token,
/// following the same visibility as the Documents view and the statement download.
/// </summary>
public sealed class McpApiDocumentsTests : IDisposable
{
    private readonly string _statements = Path.Combine(Path.GetTempPath(), $"ob-mcp-docs-{Guid.NewGuid():N}");
    private readonly AppTestHost _host;

    public McpApiDocumentsTests() => _host = new AppTestHost(
        ("McpApi:Enabled", "true"),
        (SecretsProtector.KeyVariable, SecretsProtector.GenerateKey()),
        (BankConnectorsRegistration.StatementsDirVariable, _statements));

    public void Dispose()
    {
        _host.Dispose();
        try { Directory.Delete(_statements, recursive: true); } catch { /* best-effort */ }
    }

    private async Task<string> UserIdAsync(string name)
    {
        await using var db = await _host.System.CreateDbContextAsync();
        return await db.Users.Where(u => u.UserName == name).Select(u => u.Id).SingleAsync();
    }

    private async Task<HttpClient> ClientAsync(string userName)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ActingUser>().Set(await UserIdAsync(userName));
        var created = await scope.ServiceProvider.GetRequiredService<ApiTokenService>().CreateAsync("Claude", null);
        var client = _host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        return client;
    }

    private async Task<int> AddLoginAsync(string owner, string name, long linkedAccountId)
    {
        await using var db = await _host.System.CreateDbContextAsync();
        var login = new BankLogin { OwnerUserId = owner, ConnectorType = "scalable", DisplayName = name };
        db.BankLogins.Add(login);
        await db.SaveChangesAsync();
        db.BankLoginAccounts.Add(new BankLoginAccount { BankLoginId = login.Id, RemoteId = "depot", Name = "Depot", LinkedAccountId = linkedAccountId });
        await db.SaveChangesAsync();
        return login.Id;
    }

    private async Task<long> AddDocumentAsync(int? loginId, long? accountId, string owner, string name, DateTime date, string content = "%PDF-1.4\n%%EOF\n")
    {
        var relative = Path.Combine("x", $"{Guid.NewGuid():N}.pdf");
        var full = Path.Combine(_statements, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var bytes = Encoding.ASCII.GetBytes(content);
        await File.WriteAllBytesAsync(full, bytes);
        await using var db = await _host.System.CreateDbContextAsync();
        var row = new BankStatement
        {
            BankLoginId = loginId,
            OwnerUserId = owner,
            AccountId = accountId,
            Identifier = $"{name}-{Guid.NewGuid():N}",
            Name = name,
            FilePath = relative.Replace('\\', '/'),
            Date = date,
            SizeBytes = bytes.Length,
        };
        db.BankStatements.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task<(HttpStatusCode Status, JsonElement Json)> GetJsonAsync(HttpClient client, string path)
    {
        var (status, body) = await AppTestHost.GetAsync(client, path);
        Assert.True(status != HttpStatusCode.InternalServerError, $"{path}: {string.Join("\n", _host.LoggedProblems)}");
        return (status, string.IsNullOrEmpty(body) ? default : JsonElement.Parse(body));
    }

    private static List<string> Names(JsonElement json) =>
        json.GetProperty("documents").EnumerateArray().Select(d => d.GetProperty("name").GetString()!).ToList();

    private static DateTime Day(int month, int day) => new(2026, month, day, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Documents_are_listed_newest_first_with_account_source_and_size()
    {
        await _host.SeedWorldAsync(ProjectRole.Viewer);
        var alice = await UserIdAsync("alice");
        var login = await AddLoginAsync(alice, "Scalable Capital", AccessWorld.AccountWp);
        await AddDocumentAsync(login, AccessWorld.AccountWp, alice, "Kontoauszug November", Day(12, 1));
        var newest = await AddDocumentAsync(login, AccessWorld.AccountWp, alice, "Wertpapierabrechnung Kauf", Day(12, 15));
        await AddDocumentAsync(login, null, alice, "Steuerbescheinigung 2025", Day(3, 1));
        await AddDocumentAsync(null, AccessWorld.AccountPrivate, alice, "Private statement", Day(11, 1));

        using var client = await ClientAsync("alice");
        var (status, json) = await GetJsonAsync(client, "/api/mcp/v1/documents");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["Wertpapierabrechnung Kauf", "Kontoauszug November", "Private statement", "Steuerbescheinigung 2025"], Names(json));
        Assert.Equal(4, json.GetProperty("totalCount").GetInt32());

        var first = json.GetProperty("documents")[0];
        Assert.Equal(newest, first.GetProperty("id").GetInt64());
        Assert.Equal("2026-12-15", first.GetProperty("date").GetString());
        Assert.Equal(AccessWorld.AccountWp, first.GetProperty("account").GetProperty("id").GetInt64());
        Assert.Equal("Giro Shared", first.GetProperty("account").GetProperty("name").GetString());
        Assert.Equal("Scalable Capital", first.GetProperty("source").GetString());
        Assert.Equal(15, first.GetProperty("sizeBytes").GetInt64());
        var tax = json.GetProperty("documents")[3];
        Assert.Equal(JsonValueKind.Null, tax.GetProperty("account").ValueKind);
        Assert.Equal("Scalable Capital", tax.GetProperty("source").GetString());

        // An account: its documents plus the account-less documents of the logins linked to it.
        (_, json) = await GetJsonAsync(client, $"/api/mcp/v1/documents?accountId={AccessWorld.AccountWp}");
        Assert.Equal(["Wertpapierabrechnung Kauf", "Kontoauszug November", "Steuerbescheinigung 2025"], Names(json));

        // Text, dates (inclusive) and limit.
        (_, json) = await GetJsonAsync(client, "/api/mcp/v1/documents?query=wertpapier");
        Assert.Equal(["Wertpapierabrechnung Kauf"], Names(json));
        (_, json) = await GetJsonAsync(client, "/api/mcp/v1/documents?from=2026-11-01&to=2026-12-01");
        Assert.Equal(["Kontoauszug November", "Private statement"], Names(json));
        (_, json) = await GetJsonAsync(client, "/api/mcp/v1/documents?limit=1");
        Assert.Equal(["Wertpapierabrechnung Kauf"], Names(json));
        Assert.Equal(4, json.GetProperty("totalCount").GetInt32());

        foreach (var bad in new[] { "from=Dec", "accountId=x", "limit=0", "from=2026-12-02&to=2026-12-01" })
            Assert.Equal(HttpStatusCode.BadRequest, (await GetJsonAsync(client, "/api/mcp/v1/documents?" + bad)).Status);
    }

    [Fact]
    public async Task Each_token_lists_and_reads_only_the_documents_its_user_sees()
    {
        await _host.SeedWorldAsync(ProjectRole.Viewer);
        var alice = await UserIdAsync("alice");
        var login = await AddLoginAsync(alice, "Scalable Capital", AccessWorld.AccountWp);
        var shared = await AddDocumentAsync(login, AccessWorld.AccountWp, alice, "Shared statement", Day(12, 1), "%PDF-1.4 shared\n%%EOF\n");
        var priv = await AddDocumentAsync(login, AccessWorld.AccountPrivate, alice, "Private statement", Day(12, 2));
        var loose = await AddDocumentAsync(login, null, alice, "Tax certificate", Day(12, 3));

        using var alicesClient = await ClientAsync("alice");
        using (var file = await alicesClient.GetAsync(new Uri($"/api/mcp/v1/documents/{shared}/file", UriKind.Relative)))
        {
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            Assert.Equal("application/pdf", file.Content.Headers.ContentType?.MediaType);
            Assert.Equal("%PDF-1.4 shared\n%%EOF\n", await file.Content.ReadAsStringAsync());
        }

        // Bob views the shared project: he sees its account's document, not alice's private or account-less ones,
        // not even through the account filter that brings in the login's documents for alice.
        using var bob = await ClientAsync("bob");
        var (_, json) = await GetJsonAsync(bob, "/api/mcp/v1/documents");
        Assert.Equal(["Shared statement"], Names(json));
        (_, json) = await GetJsonAsync(bob, $"/api/mcp/v1/documents?accountId={AccessWorld.AccountWp}");
        Assert.Equal(["Shared statement"], Names(json));
        (_, json) = await GetJsonAsync(bob, $"/api/mcp/v1/documents?accountId={AccessWorld.AccountPrivate}");
        Assert.Empty(Names(json));

        using (var ok = await bob.GetAsync(new Uri($"/api/mcp/v1/documents/{shared}/file", UriKind.Relative)))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        foreach (var id in new[] { priv, loose, 999999L })
        {
            var (status, error) = await GetJsonAsync(bob, $"/api/mcp/v1/documents/{id}/file");
            Assert.Equal(HttpStatusCode.NotFound, status);
            Assert.Equal("not_found", error.GetProperty("error").GetString());
        }

        // The login cookie alone doesn't open the documents.
        using var cookie = await _host.LoggedInClientAsync("alice");
        using var refused = await cookie.GetAsync(new Uri($"/api/mcp/v1/documents/{shared}/file", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }
}
