#pragma warning disable CA2000 // test harness: lifetimes are owned by CloudFileWorld
using System.Collections.Concurrent;
using System.IO.Compression;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenBudget.Connectors.CloudFiles;
using OpenBudget.Models;
using OpenBudget.PortfolioPerformance.Proto;
using OpenBudget.Services;
using Xunit;

namespace OpenBudget.Tests.Connectors;

/// <summary>
/// Users alice and bob, the Seafile service (one service account) and the cloud-file checks over a fake Seafile.
/// alice is mapped to the Seafile account alice@example.org, bob to bob@example.org.
/// </summary>
internal sealed class CloudFileWorld : IAsyncDisposable
{
    public const string Alice = "u-alice";
    public const string Bob = "u-bob";
    public const string AliceAccount = "alice@example.org";
    public const string BobAccount = "bob@example.org";

    private readonly string _staging = Path.Combine(Path.GetTempPath(), $"ob-cloudfiles-{Guid.NewGuid():N}");

    private CloudFileWorld(TestDb t)
    {
        T = t;
        Clock.Set(new DateTime(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc));
        Http = new FakeClientFactory(Fake);
        Loggers = LoggerFactory.Create(b => b.AddProvider(new CapturingProvider(Logged)).SetMinimumLevel(LogLevel.Trace));
        Service = Build(Options);
        PortfolioFiles = new UploadedPortfolioFileSource(Path.Combine(_staging, "pp"));
        var importer = new PortfolioPerformanceImportService(t.System, t.Notifier, NullLogger<PortfolioPerformanceImportService>.Instance, PortfolioFiles);
        Consumer = new PortfolioPerformanceCloudFileConsumer(importer, new CloudFileStaging(_staging));
        Coordinator = new CloudFileSyncCoordinator(t.System, Service, Service, [Consumer], Options, Clock, t.Notifier, Loggers.CreateLogger<CloudFileSyncCoordinator>());
    }

    public TestDb T { get; }
    public FakeSeafile Fake { get; } = new();
    public TestClock Clock { get; } = new();
    public SeafileOptions Options { get; } = new()
    {
        BaseUrl = FakeSeafile.BaseUrl,
        Token = FakeSeafile.Token,
        Accounts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["alice"] = AliceAccount, ["BOB"] = BobAccount },
    };
    public FakeClientFactory Http { get; }
    public ILoggerFactory Loggers { get; }
    public ConcurrentQueue<string> Logged { get; } = new();
    public CloudFileService Service { get; }
    public UploadedPortfolioFileSource PortfolioFiles { get; }
    public PortfolioPerformanceCloudFileConsumer Consumer { get; }
    public CloudFileSyncCoordinator Coordinator { get; }

    public CloudFileService Build(SeafileOptions options) =>
        new(T.System, new SeafileApi(Http, options), options, Clock, T.Notifier);

    public static async Task<CloudFileWorld> CreateAsync()
    {
        var t = new TestDb();
        t.AddUser(Alice, "alice");
        t.AddUser(Bob, "bob");
        t.AddIdSpace(Alice, 2);
        t.AddIdSpace(Bob, 3);
        await t.Db.SaveChangesAsync();
        return new CloudFileWorld(t);
    }

    /// <summary>alice's library "Finanzen" (repo-a) with Depot.portfolio in /PP, and bob's library (repo-b).</summary>
    public void SeedLibraries(byte[]? aliceFile = null)
    {
        Fake.AddRepo("repo-a", "Finanzen", AliceAccount, "Alice");
        Fake.AddFile("repo-a", "/PP/Depot.portfolio", aliceFile ?? PortfolioFile());
        Fake.AddFile("repo-a", "/PP/Depot.autosave.portfolio", [9]);
        Fake.AddFile("repo-a", "/PP/Notes.txt", [9]);
        Fake.AddRepo("repo-b", "Bobs Dateien", BobAccount, "Bob");
        Fake.AddFile("repo-b", "/Bob.portfolio", [7]);
    }

    public async Task<CloudFileLink> LinkRowAsync(int id)
    {
        await using var db = await T.System.CreateDbContextAsync();
        return await db.CloudFileLinks.AsNoTracking().FirstAsync(f => f.Id == id);
    }

    /// <summary>A PortfolioPerformance file (ZIP with the PPPBV1 protobuf) with one classified security.</summary>
    public static byte[] PortfolioFile(string classification = "Germany")
    {
        var client = new PClient();
        client.Securities.Add(new PSecurity { Uuid = "sec-etf", Name = "Example World ETF", Isin = "XX0000000001" });
        var tax = new PTaxonomy { Id = "tax-regions", Name = "Regions" };
        tax.Classifications.Add(new PTaxonomy.Types.Classification { Id = "root", Name = "Regions" });
        var leaf = new PTaxonomy.Types.Classification { Id = "leaf", ParentId = "root", Name = classification };
        leaf.Assignments.Add(new PTaxonomy.Types.Assignment { InvestmentVehicle = "sec-etf", Weight = 10000 });
        tax.Classifications.Add(leaf);
        client.Taxonomies.Add(tax);

        var payload = client.ToByteArray();
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = archive.CreateEntry("data.portfolio").Open();
            entry.Write("PPPBV1"u8);
            entry.Write(payload);
        }
        return zip.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        Coordinator.Dispose();
        Loggers.Dispose();
        Http.Dispose();
        await T.DisposeAsync();
        try { Directory.Delete(_staging, recursive: true); } catch (DirectoryNotFoundException) { /* never staged */ }
    }

    internal sealed class FakeClientFactory(HttpMessageHandler handler) : IHttpClientFactory, IDisposable
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);

        public void Dispose() => handler.Dispose();
    }

    private sealed class CapturingProvider(ConcurrentQueue<string> sink) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Capture(sink);

        public void Dispose() { }

        private sealed class Capture(ConcurrentQueue<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                sink.Enqueue(formatter(state, exception) + " " + exception);
        }
    }
}

public sealed class CloudFileTests
{
    private const string Alice = CloudFileWorld.Alice;
    private const string Bob = CloudFileWorld.Bob;

    // ---- Uploads ----

    [Fact]
    public async Task Upload_creates_only_the_subfolder_below_an_existing_root()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        w.SeedLibraries();

        Assert.True(await w.Service.UploadNewFileAsync(Alice, "repo-a", "/PP", "2026", "a.pdf", [1, 2]));

        Assert.Equal([("a.pdf", true)], (await w.Service.ListAsync(Alice, new CloudFolder("repo-a", "/PP/2026"), CloudFileService.IsPdfFile)).Select(i => (i.Name, i.Path == "/PP/2026/a.pdf")));
    }

    [Fact]
    public async Task Upload_to_a_missing_root_creates_nothing()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        w.SeedLibraries();

        // a root named with the library's own name in front ("/Finanzen/PP") does not exist inside the library
        await Assert.ThrowsAsync<CloudException>(() => w.Service.UploadNewFileAsync(Alice, "repo-a", "/Finanzen/PP", "2026", "a.pdf", [1]));

        Assert.False(await w.Service.FolderExistsAsync(Alice, "repo-a", "/Finanzen"));
        Assert.DoesNotContain(w.Fake.Requests, r => r.StartsWith("POST", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upload_never_replaces_an_existing_file()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        w.SeedLibraries();
        w.Fake.AddFile("repo-a", "/PP/2026/a.pdf", [9]);

        Assert.False(await w.Service.UploadNewFileAsync(Alice, "repo-a", "/PP", "2026", "a.pdf", [1]));

        Assert.Equal([9], await w.Service.ReadFileAsync(Alice, "repo-a", "/PP/2026/a.pdf"));
    }

    // ---- Picker ----

    [Fact]
    public async Task Picker_lists_only_the_users_libraries_and_folders_and_portfolio_files()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        w.SeedLibraries();

        var root = await w.Service.ListAsync(Alice, CloudFolder.Root, CloudFileService.IsPortfolioFile);
        var library = Assert.Single(root);
        Assert.Equal(("repo-a", "/", "Finanzen", true, "Alice"), (library.RepoId, library.Path, library.Name, library.IsFolder, library.SharedBy));

        var top = await w.Service.ListAsync(Alice, new CloudFolder(library.RepoId, library.Path), CloudFileService.IsPortfolioFile);
        Assert.Equal([("PP", true)], top.Select(i => (i.Name, i.IsFolder)));
        var pp = await w.Service.ListAsync(Alice, new CloudFolder("repo-a", top[0].Path), CloudFileService.IsPortfolioFile);
        Assert.Equal([("Depot.portfolio", "/PP/Depot.portfolio")], pp.Select(i => (i.Name, i.Path)));

        Assert.Equal(["Bobs Dateien"], (await w.Service.ListAsync(Bob, CloudFolder.Root, CloudFileService.IsPortfolioFile)).Select(i => i.Name), StringComparer.Ordinal);
        Assert.Contains(w.Fake.Requests, r => r.StartsWith("GET /api2/repos/repo-a/dir/?p=%2FPP", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_libraries_are_those_of_the_users_account_whatever_they_hold()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        w.SeedLibraries();
        w.Fake.AddRepo("repo-docs", "Belege", CloudFileWorld.AliceAccount, "Alice");

        Assert.Equal(["Belege", "Finanzen"], (await w.Service.ListLibrariesAsync(Alice)).Select(i => i.Name), StringComparer.Ordinal);
        Assert.Equal(["Bobs Dateien"], (await w.Service.ListLibrariesAsync(Bob)).Select(i => i.Name), StringComparer.Ordinal);
        await Assert.ThrowsAsync<CloudException>(() => w.Service.ListLibrariesAsync("u-carol"));
    }

    [Fact]
    public async Task Sso_owners_are_matched_by_their_contact_email()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        w.Fake.AddRepo("repo-sso", "Depot", "0a1b2c3d@auth.local", "Alice", contactEmail: "Alice@Example.org");
        w.Fake.AddFile("repo-sso", "/Depot.portfolio", [1]);
        w.Fake.AddRepo("repo-x", "Other", "ffff@auth.local", "X", contactEmail: "x@example.org");

        Assert.Equal(["Depot"], (await w.Service.ListAsync(Alice, CloudFolder.Root, CloudFileService.IsPortfolioFile)).Select(i => i.Name), StringComparer.Ordinal);
        var linkId = await w.Service.LinkFileAsync(Alice, "repo-sso", "/Depot.portfolio", "");
        Assert.Equal([1], (await w.Service.ReadAsync(Alice, linkId, null, default)).Content);
        await Assert.ThrowsAsync<CloudException>(() => w.Service.ListAsync(Alice, new CloudFolder("repo-x"), CloudFileService.IsPortfolioFile));
    }

    [Fact]
    public async Task A_user_cannot_browse_link_or_read_another_users_library()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        w.SeedLibraries();

        await Assert.ThrowsAsync<CloudException>(() => w.Service.ListAsync(Alice, new CloudFolder("repo-b"), CloudFileService.IsPortfolioFile));
        await Assert.ThrowsAsync<CloudException>(() => w.Service.LinkFileAsync(Alice, "repo-b", "/Bob.portfolio", "x"));
        await Assert.ThrowsAsync<ArgumentException>(() => w.Service.ListAsync(Alice, new CloudFolder("repo-a", "/PP/../.."), CloudFileService.IsPortfolioFile));

        // A link whose library later belongs to someone else (or is unshared) is not read.
        var linkId = await w.Service.LinkFileAsync(Alice, "repo-a", "/PP/Depot.portfolio", "Depot");
        w.Fake.RemoveRepo("repo-a");
        w.Fake.AddRepo("repo-a", "Finanzen", CloudFileWorld.BobAccount);
        await Assert.ThrowsAsync<CloudException>(() => w.Service.ReadAsync(Alice, linkId, null, default));
    }

    [Fact]
    public async Task Users_without_a_mapped_seafile_account_see_nothing()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        w.SeedLibraries();
        w.T.AddUser("u-carol", "carol");
        await w.T.Db.SaveChangesAsync();

        Assert.Equal(new CloudFilesStatus(true, null), await w.Service.GetStatusAsync("u-carol"));
        Assert.Equal(new CloudFilesStatus(true, CloudFileWorld.AliceAccount), await w.Service.GetStatusAsync(Alice));
        Assert.Equal(CloudFileWorld.BobAccount, (await w.Service.GetStatusAsync(Bob)).Account); // user names are case-insensitive
        await Assert.ThrowsAsync<CloudException>(() => w.Service.ListAsync("u-carol", CloudFolder.Root, CloudFileService.IsPortfolioFile));
    }

    // ---- Reading and change detection ----

    [Fact]
    public async Task Linked_file_is_imported_for_its_owner_and_unchanged_versions_are_not_downloaded()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        w.SeedLibraries(CloudFileWorld.PortfolioFile("Germany"));
        var linkId = await w.Service.LinkFileAsync(Alice, "repo-a", "/PP/Depot.portfolio", "Finanzen/PP/Depot.portfolio");

        await w.Coordinator.CheckNowAsync(Alice);
        Assert.Equal(1, w.Fake.Downloads);
        var link = await w.LinkRowAsync(linkId);
        Assert.Null(link.LastError);
        Assert.NotNull(link.LastImportedAt);
        Assert.Equal("repo-a:/PP/Depot.portfolio:v1", link.LastCTag);
        Assert.Equal(("repo-a", "/PP/Depot.portfolio"), (link.RepoId, link.Path));
        Assert.Equal("Germany", (await w.T.Db.SecurityTaxonomies.AsNoTracking().SingleAsync(t => t.OwnerUserId == Alice)).ClassificationName);
        await using (var stored = await w.PortfolioFiles.OpenLatestAsync(Alice))
            Assert.NotNull(stored);

        // Unchanged: checked, not downloaded.
        await w.Coordinator.CheckNowAsync(Alice);
        Assert.Equal(1, w.Fake.Downloads);

        // A new version is downloaded and imported.
        w.Fake.AddFile("repo-a", "/PP/Depot.portfolio", CloudFileWorld.PortfolioFile("France"));
        await w.Coordinator.CheckNowAsync(Alice);
        Assert.Equal(2, w.Fake.Downloads);
        Assert.Equal("France", (await w.T.Db.SecurityTaxonomies.AsNoTracking().SingleAsync(t => t.OwnerUserId == Alice)).ClassificationName);
    }

    [Fact]
    public async Task Reader_returns_bytes_and_tags_and_skips_a_known_content_tag()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        w.SeedLibraries([1, 2, 3]);
        var linkId = await w.Service.LinkFileAsync(Alice, "repo-a", "/PP/Depot.portfolio", "");

        var first = await w.Service.ReadAsync(Alice, linkId, null, default);
        Assert.Equal([1, 2, 3], first.Content);
        Assert.Equal("Depot.portfolio", first.Metadata.Name);
        Assert.NotNull(first.Metadata.ContentTag);
        Assert.NotNull(first.Metadata.LastModifiedUtc);
        Assert.Equal(3, first.Metadata.Size);

        var again = await w.Service.ReadAsync(Alice, linkId, first.Metadata.ContentTag, default);
        Assert.False(again.Changed);
        Assert.Equal(1, w.Fake.Downloads);
        Assert.Equal("Depot.portfolio", (await w.Service.GetLinkedFilesAsync(Alice)).Single().DisplayPath);
        // Every API call carried the service account's token; the token is never logged.
        Assert.All(w.Logged, l => Assert.DoesNotContain(FakeSeafile.Token, l, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Errors_are_recorded_on_the_link_and_a_failed_version_is_retried()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        w.SeedLibraries("not a zip"u8.ToArray());
        var linkId = await w.Service.LinkFileAsync(Alice, "repo-a", "/PP/Depot.portfolio", "Depot.portfolio");

        await w.Coordinator.CheckNowAsync(Alice);
        Assert.Equal(PortfolioPerformanceUpload.NotAPortfolioFile, (await w.LinkRowAsync(linkId)).LastError);

        await w.Coordinator.CheckNowAsync(Alice);
        Assert.Equal(2, w.Fake.Downloads);

        w.Fake.RemoveFile("repo-a", "/PP/Depot.portfolio");
        await w.Coordinator.CheckNowAsync(Alice);
        Assert.Contains("no longer exists", (await w.LinkRowAsync(linkId)).LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wrong_token_is_reported()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        w.SeedLibraries();
        var wrong = w.Build(new SeafileOptions { BaseUrl = FakeSeafile.BaseUrl, Token = "wrong", Accounts = w.Options.Accounts });
        var e = await Assert.ThrowsAsync<CloudException>(() => wrong.ListAsync(Alice, CloudFolder.Root, CloudFileService.IsPortfolioFile));
        Assert.Contains("Seafile:Token", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Page_load_checks_run_at_most_once_per_interval()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        w.SeedLibraries();
        await w.Service.LinkFileAsync(Alice, "repo-a", "/PP/Depot.portfolio", "Depot.portfolio");

        Assert.True(w.Coordinator.StartDue(Alice));
        await w.Coordinator.WhenIdleAsync(Alice);
        Assert.False(w.Coordinator.StartDue(Alice));
        Assert.True(w.Coordinator.StartDue(Bob)); // per user; Bob has nothing linked
        await w.Coordinator.WhenIdleAsync(Bob);

        var requests = w.Fake.Requests.Count;
        w.Clock.Offset += w.Options.CheckInterval;
        Assert.True(w.Coordinator.StartDue(Alice));
        await w.Coordinator.WhenIdleAsync(Alice);
        Assert.True(w.Fake.Requests.Count > requests);
        Assert.Equal(1, w.Fake.Downloads);
    }

    // ---- Access scoping ----

    [Fact]
    public async Task Users_reach_only_their_own_links()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        w.SeedLibraries([1]);
        var linkId = await w.Service.LinkFileAsync(Alice, "repo-a", "/PP/Depot.portfolio", "x");
        Assert.Equal(linkId, await w.Service.LinkFileAsync(Alice, "repo-a", "PP/Depot.portfolio", "y")); // same file: same link

        Assert.Empty(await w.Service.GetLinkedFilesAsync(Bob));
        Assert.False(await w.Service.UnlinkFileAsync(Bob, linkId));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => w.Service.ReadAsync(Bob, linkId, null, default));

        await using var bobDb = await w.T.ForUser(Bob).Factory.CreateDbContextAsync();
        Assert.Empty(await bobDb.CloudFileLinks.ToListAsync());
        bobDb.CloudFileLinks.Add(new CloudFileLink { OwnerUserId = Alice, RepoId = "repo-a", Path = "/x" });
        await Assert.ThrowsAsync<AccessDeniedException>(() => bobDb.SaveChangesAsync());

        Assert.True(await w.Service.UnlinkFileAsync(Alice, linkId));
        Assert.Empty(await w.Service.GetLinkedFilesAsync(Alice));
    }

    [Fact]
    public async Task Feature_is_disabled_without_base_url_or_token()
    {
        await using var w = await CloudFileWorld.CreateAsync();
        Assert.False(w.Build(new SeafileOptions()).IsEnabled);
        Assert.False(w.Build(new SeafileOptions { BaseUrl = FakeSeafile.BaseUrl }).IsEnabled);
        Assert.True(w.Service.IsEnabled);
        Assert.Equal(new CloudFilesStatus(false, null), await w.Build(new SeafileOptions()).GetStatusAsync(Alice));
    }

    [Theory]
    [InlineData("Depot.portfolio", true)]
    [InlineData("Depot.PORTFOLIO", true)]
    [InlineData("Depot.autosave.portfolio", false)]
    [InlineData("Depot.backup.portfolio", false)]
    [InlineData("Depot.backup-after-open.portfolio", false)]
    [InlineData("Depot.backup-on-save.portfolio", false)]
    [InlineData("Depot backup.portfolio", true)]
    [InlineData("Notes.docx", false)]
    public void The_picker_offers_portfolio_files_but_not_the_copies_Portfolio_Performance_writes(string name, bool offered) =>
        Assert.Equal(offered, CloudFileService.IsPortfolioFile(name));
}
