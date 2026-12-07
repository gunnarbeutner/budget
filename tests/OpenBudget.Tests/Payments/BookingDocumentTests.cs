using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenBudget.Connectors.CloudFiles;
using OpenBudget.Models;
using OpenBudget.Payments;
using OpenBudget.Services;
using OpenBudget.Tests.Connectors;
using Xunit;

namespace OpenBudget.Tests.Payments;

#pragma warning disable CA1001 // disposed in DisposeAsync

/// <summary>
/// Documents in Seafile linked to bookings by hand: several per booking, one document on several bookings, each once;
/// removed and moved; only by who may edit the booking and only from the user's own libraries. All data is made up.
/// </summary>
public sealed class BookingDocumentTests : IAsyncLifetime
{
    private const string AliceLibrary = "lib-alice";
    private const string BobLibrary = "lib-bob";
    private readonly FakeSeafile _seafile = new();
    private PaymentRig _rig = null!;
    private long _nextId = 930000;

    private PaymentRig Rig() => new(
        configure: s => s.AddHttpClient(SeafileOptions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _seafile),
        settings: Settings);

    private static readonly (string, string)[] Settings =
    [
        (SeafileOptions.BaseUrlSetting, FakeSeafile.BaseUrl),
        (SeafileOptions.TokenSetting, FakeSeafile.Token),
        ($"{SeafileOptions.AccountsSection}:alice", "alice@example.org"),
        ($"{SeafileOptions.AccountsSection}:bob", "bob@example.org"),
    ];

    public async Task InitializeAsync()
    {
        _seafile.AddRepo(AliceLibrary, "Belege", "alice@example.org");
        _seafile.AddRepo(BobLibrary, "Bob", "bob@example.org");
        _seafile.AddFile(AliceLibrary, "/Rechnungen/2026/strom.pdf", Encoding.UTF8.GetBytes("strom"));
        _seafile.AddFile(AliceLibrary, "/Rechnungen/2026/vertrag.pdf", Encoding.UTF8.GetBytes("vertrag"));
        _seafile.AddFile(AliceLibrary, "/Kopie/strom-kopie.pdf", Encoding.UTF8.GetBytes("strom"));
        _seafile.AddFile(AliceLibrary, "/Depot.portfolio", Encoding.UTF8.GetBytes("pp"));
        _seafile.AddFile(BobLibrary, "/bob.pdf", Encoding.UTF8.GetBytes("bob"));
        await UseAsync(ProjectRole.Editor);
    }

    private async Task UseAsync(ProjectRole bobOnWp)
    {
        _rig?.Dispose();
        _rig = Rig();
        await _rig.SeedAsync(bobOnWp);
    }

    public Task DisposeAsync()
    {
        _rig.Dispose();
        _seafile.Dispose();
        return Task.CompletedTask;
    }

    private BookingDocuments Documents => _rig.Host.Services.GetRequiredService<BookingDocuments>();

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private async Task<long> BookAsync(long account, string name = "Stadtwerke", long cents = -4200, int daysAgo = 1)
    {
        var id = _nextId++;
        await using var db = await _rig.Host.System.CreateDbContextAsync();
        db.Transactions.Add(new Transaction
        {
            Id = id,
            OwnerUserId = _rig.Alice,
            AccountId = account,
            Amount = cents,
            Currency = "EUR",
            Name = name,
            Timestamp = DateTimeOffset.UtcNow.AddDays(-daysAgo).ToUnixTimeSeconds(),
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>The bookings' documents as <paramref name="userId"/> sees them: file names by booking.</summary>
    private async Task<Dictionary<long, string[]>> ShownAsync(string userId, params long[] bookings)
    {
        using var scope = _rig.Host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ActingUser>().Set(userId);
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<BudgetDbContext>>().CreateDbContextAsync();
        var links = await _rig.Host.Services.GetRequiredService<InvoiceLinks>().ForAsync(db, bookings, default);
        return links.ToDictionary(l => l.Key, l => l.Value.Select(d => d.FileName).ToArray());
    }

    private async Task<string[]> NamesAsync(long booking) => (await ShownAsync(_rig.Alice, booking)).GetValueOrDefault(booking) ?? [];

    private async Task<long> DocumentIdAsync(long booking, string name)
    {
        using var scope = _rig.Host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ActingUser>().Set(_rig.Alice);
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<BudgetDbContext>>().CreateDbContextAsync();
        return (await _rig.Host.Services.GetRequiredService<InvoiceLinks>().ForAsync(db, [booking], default))[booking].Single(d => d.FileName == name).Id;
    }

    [Fact]
    public async Task A_document_links_to_several_bookings_and_a_booking_has_several_documents_each_once()
    {
        var january = await BookAsync(AccessWorld.AccountWp);
        var february = await BookAsync(AccessWorld.AccountWp);
        Assert.Equal(2, await Documents.LinkAsync(_rig.Alice, [january, february], AliceLibrary, "/Rechnungen/2026/vertrag.pdf"));
        Assert.Equal(1, await Documents.LinkAsync(_rig.Alice, [january], AliceLibrary, "Rechnungen/2026/strom.pdf"));
        Assert.Equal(["strom.pdf", "vertrag.pdf"], await NamesAsync(january));
        Assert.Equal(["vertrag.pdf"], await NamesAsync(february));

        // the same file again, or the same content elsewhere, is there already
        Assert.Equal(0, await Documents.LinkAsync(_rig.Alice, [january, february], AliceLibrary, "/Rechnungen/2026/vertrag.pdf"));
        Assert.Equal(0, await Documents.LinkAsync(_rig.Alice, [january], AliceLibrary, "/Kopie/strom-kopie.pdf"));

        await using var db = await _rig.Host.System.CreateDbContextAsync();
        var stored = await db.TransactionDocuments.Where(d => d.TransactionId == february).SingleAsync();
        Assert.Equal((AccessWorld.AccountWp, _rig.Alice, Sha("vertrag")), (stored.AccountId, stored.OwnerUserId, stored.Fingerprint));
        Assert.DoesNotContain("Rechnungen", stored.EncryptedFile, StringComparison.Ordinal);
        Assert.Equal(["vertrag.pdf"], (await ShownAsync(_rig.Bob, february))[february]); // an editor of the project sees it
    }

    [Fact]
    public async Task Only_files_of_the_users_own_libraries_can_be_linked()
    {
        var booking = await BookAsync(AccessWorld.AccountWp);
        await Assert.ThrowsAsync<CloudException>(() => Documents.LinkAsync(_rig.Alice, [booking], BobLibrary, "/bob.pdf"));
        await Assert.ThrowsAnyAsync<CloudException>(() => Documents.LinkAsync(_rig.Alice, [booking], AliceLibrary, "/fehlt.pdf"));
        await Assert.ThrowsAsync<ArgumentException>(() => Documents.LinkAsync(_rig.Alice, [booking], AliceLibrary, "/../x.pdf"));
        // an editor of the shared account links from his own library
        Assert.Equal(1, await Documents.LinkAsync(_rig.Bob, [booking], BobLibrary, "/bob.pdf"));
        Assert.Equal(["bob.pdf"], await NamesAsync(booking));
    }

    [Fact]
    public async Task Only_who_may_edit_the_booking_changes_its_documents()
    {
        var shared = await BookAsync(AccessWorld.AccountWp);
        var privat = await BookAsync(AccessWorld.AccountPrivate);
        // Bob may not edit Alice's private account: only the shared booking gets it
        await Assert.ThrowsAsync<AccessDeniedException>(() => Documents.LinkAsync(_rig.Bob, [privat], BobLibrary, "/bob.pdf"));
        Assert.Equal(1, await Documents.LinkAsync(_rig.Bob, [shared, privat], BobLibrary, "/bob.pdf"));
        Assert.Empty(await NamesAsync(privat));

        await Documents.LinkAsync(_rig.Alice, [privat], AliceLibrary, "/Rechnungen/2026/strom.pdf");
        var doc = await DocumentIdAsync(privat, "strom.pdf");
        await Assert.ThrowsAsync<AccessDeniedException>(() => Documents.UnlinkAsync(_rig.Bob, doc));
        await Assert.ThrowsAsync<AccessDeniedException>(() => Documents.MoveAsync(_rig.Bob, doc, shared));
        // moving there needs both: Alice may, Bob may not move into her private account
        var bobs = await DocumentIdAsync(shared, "bob.pdf");
        await Assert.ThrowsAsync<AccessDeniedException>(() => Documents.MoveAsync(_rig.Bob, bobs, privat));
        Assert.Equal(["strom.pdf"], await NamesAsync(privat));
    }

    [Fact]
    public async Task A_viewer_sees_the_documents_but_changes_nothing()
    {
        await UseAsync(ProjectRole.Viewer);
        var booking = await BookAsync(AccessWorld.AccountWp);
        await Documents.LinkAsync(_rig.Alice, [booking], AliceLibrary, "/Rechnungen/2026/strom.pdf");
        Assert.Equal(["strom.pdf"], (await ShownAsync(_rig.Bob, booking))[booking]);
        await Assert.ThrowsAsync<AccessDeniedException>(() => Documents.LinkAsync(_rig.Bob, [booking], BobLibrary, "/bob.pdf"));
        var doc = await DocumentIdAsync(booking, "strom.pdf");
        await Assert.ThrowsAsync<AccessDeniedException>(() => Documents.UnlinkAsync(_rig.Bob, doc));
        Assert.Empty(await Documents.FindTargetsAsync(_rig.Bob, booking, null));
    }

    [Fact]
    public async Task A_link_is_removed_moved_or_added_to_another_booking()
    {
        var wrong = await BookAsync(AccessWorld.AccountWp, daysAgo: 3);
        var right = await BookAsync(AccessWorld.AccountWp, daysAgo: 2);
        var next = await BookAsync(AccessWorld.AccountPrivate, daysAgo: 1);
        await Documents.LinkAsync(_rig.Alice, [wrong], AliceLibrary, "/Rechnungen/2026/vertrag.pdf");
        await Documents.LinkAsync(_rig.Alice, [wrong], AliceLibrary, "/Rechnungen/2026/strom.pdf");

        Assert.True(await Documents.MoveAsync(_rig.Alice, await DocumentIdAsync(wrong, "vertrag.pdf"), right));
        Assert.Equal(["strom.pdf"], await NamesAsync(wrong));
        Assert.Equal(["vertrag.pdf"], await NamesAsync(right));
        Assert.True(await Documents.LinkAlsoAsync(_rig.Alice, await DocumentIdAsync(right, "vertrag.pdf"), next));
        Assert.Equal(["vertrag.pdf"], await NamesAsync(next));
        await using (var db = await _rig.Host.System.CreateDbContextAsync())
            Assert.Equal((AccessWorld.AccountPrivate, _rig.Alice), await db.TransactionDocuments.Where(d => d.TransactionId == next).Select(d => ValueTuple.Create(d.AccountId, d.OwnerUserId)).SingleAsync());

        // moved to a booking that has it already: it is there once
        Assert.True(await Documents.MoveAsync(_rig.Alice, await DocumentIdAsync(right, "vertrag.pdf"), next));
        Assert.Empty(await NamesAsync(right));
        Assert.Equal(["vertrag.pdf"], await NamesAsync(next));

        var strom = await DocumentIdAsync(wrong, "strom.pdf");
        Assert.True(await Documents.UnlinkAsync(_rig.Alice, strom));
        Assert.False(await Documents.UnlinkAsync(_rig.Alice, strom));
        Assert.Empty(await NamesAsync(wrong));
    }

    [Fact]
    public async Task Bookings_to_move_to_are_those_of_the_same_payee_or_found_by_text_or_amount()
    {
        var from = await BookAsync(AccessWorld.AccountWp, "Stadtwerke", daysAgo: 5);
        var same = await BookAsync(AccessWorld.AccountPrivate, "Stadtwerke", -1999, daysAgo: 1);
        var other = await BookAsync(AccessWorld.AccountWp, "Versicherung AG", -12345, daysAgo: 2);
        Assert.Equal([same], (await Documents.FindTargetsAsync(_rig.Alice, from, null)).Select(t => t.Id));
        Assert.Equal([other], (await Documents.FindTargetsAsync(_rig.Alice, from, "versicherung")).Select(t => t.Id));
        Assert.Equal([other], (await Documents.FindTargetsAsync(_rig.Alice, from, "123,45")).Select(t => t.Id));
        Assert.Equal([same], (await Documents.FindTargetsAsync(_rig.Alice, from, "19,99")).Select(t => t.Id));
        // Bob may edit the shared account only
        Assert.DoesNotContain(same, (await Documents.FindTargetsAsync(_rig.Bob, other, "Stadtwerke")).Select(t => t.Id));
        Assert.Contains(from, (await Documents.FindTargetsAsync(_rig.Bob, other, "Stadtwerke")).Select(t => t.Id));
    }

    [Fact]
    public async Task The_picker_lists_and_finds_documents_only()
    {
        var files = _rig.Host.Services.GetRequiredService<CloudFileService>();
        Assert.True(await Documents.CanPickAsync(_rig.Alice));
        Assert.Equal(["Belege"], (await files.ListAsync(_rig.Alice, CloudFolder.Root, CloudFileService.IsDocumentFile)).Select(i => i.Name), StringComparer.Ordinal);
        Assert.Equal(["Kopie", "Rechnungen"], (await files.ListAsync(_rig.Alice, new CloudFolder(AliceLibrary), CloudFileService.IsDocumentFile)).Select(i => i.Name), StringComparer.Ordinal);
        Assert.Equal(["/Kopie/strom-kopie.pdf", "/Rechnungen/2026/strom.pdf"],
            (await files.SearchAsync(_rig.Alice, CloudFolder.Root, "STROM", CloudFileService.IsDocumentFile)).Select(i => i.Path).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        Assert.Equal(["/Rechnungen/2026/strom.pdf"],
            (await files.SearchAsync(_rig.Alice, new CloudFolder(AliceLibrary, "/Rechnungen"), "strom", CloudFileService.IsDocumentFile)).Select(i => i.Path), StringComparer.Ordinal);
        Assert.Empty(await files.SearchAsync(_rig.Alice, CloudFolder.Root, "Depot", CloudFileService.IsDocumentFile));
        Assert.Empty(await files.SearchAsync(_rig.Alice, CloudFolder.Root, "bob", CloudFileService.IsDocumentFile));
    }

    [Fact]
    public async Task Without_seafile_it_is_off()
    {
        using var rig = new PaymentRig(settings: (SeafileOptions.BaseUrlSetting, FakeSeafile.BaseUrl));
        await rig.SeedAsync();
        var documents = rig.Host.Services.GetRequiredService<BookingDocuments>();
        Assert.False(documents.IsEnabled);
        Assert.False(await documents.CanPickAsync(rig.Alice));
        await Assert.ThrowsAsync<InvalidOperationException>(() => documents.LinkAsync(rig.Alice, [1], AliceLibrary, "/x.pdf"));
    }
}
