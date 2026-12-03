using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using NUnit.Framework;
using OpenBudget.Services;
using OpenBudget.Tests.Connectors;

namespace OpenBudget.E2E.Tests;

/// <summary>
/// Documents of a booking against the fake Seafile: attach one from the owner's library by browsing and by search, see
/// it in the details and as the row's paperclip, move it to another booking of the same payee, link it there too, and
/// remove the links. The bookings are the editing world's "Example Grocer" ones (see <see cref="EditingSeed"/>).
/// </summary>
[TestFixture]
public sealed class BookingDocumentTests : EndToEndTestBase
{
    private static string Url => $"/projects/{E2ESeed.ProjectId}/browse?year=2026&month=3&sel=uncategorized";

    private FakeSeafile Seafile => Factory.Seafile;

    [SetUp]
    public async Task SeedEditingWorld() =>
        await EditingSeed.SeedAsync(Factory.Services.GetRequiredService<SystemDbContextFactory>());

    private ILocator Row(string text) => Page.GetByTestId("tx-row").Filter(new() { HasText = text });

    private ILocator Details => Page.GetByTestId("tx-details");

    [Test]
    public async Task Attach_move_link_too_and_remove_a_document()
    {
        Seafile.AddRepo("repo-docs", "Belege", KestrelWebApplicationFactory.SeafileAccount, "E2E");
        Seafile.AddFile("repo-docs", "/Rechnungen/2026/grocer-march.pdf", Encoding.UTF8.GetBytes("march"));
        Seafile.AddFile("repo-docs", "/Rechnungen/2026/grocer-april.pdf", Encoding.UTF8.GetBytes("april"));
        Seafile.AddFile("repo-docs", "/Depot.portfolio", [1]);
        Seafile.AddFile("repo-docs", "/Rechnungen/2026/scan.jpg", [1]);

        await GoToAsync(Url);
        await Row("−25,00").ClickAsync();
        await Expect(Details).ToBeVisibleAsync();
        await Expect(Details.GetByTestId("tx-details-documents")).ToHaveCountAsync(0);

        // browse to the file: only documents are offered
        await Details.GetByTestId("tx-details-attach").ClickAsync();
        var picker = Page.GetByTestId("seafile-picker");
        await picker.Locator("[data-picker-item='Belege']").ClickAsync();
        await Expect(picker.Locator("[data-picker-item='Depot.portfolio']")).ToHaveCountAsync(0);
        await picker.Locator("[data-picker-item='Rechnungen']").ClickAsync();
        await picker.Locator("[data-picker-item='2026']").ClickAsync();
        // PDFs by default; other documents on request
        await Expect(picker.Locator("[data-picker-item='scan.jpg']")).ToHaveCountAsync(0);
        await Page.GetByTestId("seafile-picker-kind").SelectOptionAsync("1");
        await Expect(picker.Locator("[data-picker-item='scan.jpg']")).ToHaveCountAsync(1);
        await Page.GetByTestId("seafile-picker-kind").SelectOptionAsync("0");
        await Expect(picker.Locator("[data-picker-item='scan.jpg']")).ToHaveCountAsync(0);
        await picker.Locator("[data-picker-item='grocer-march.pdf']").ClickAsync();
        await Page.GetByTestId("seafile-picker-link").ClickAsync();
        await Expect(picker).ToHaveCountAsync(0);

        var documents = Details.GetByTestId("tx-details-document");
        await Expect(documents).ToHaveCountAsync(1);
        await Expect(documents.GetByTestId("tx-details-document-link")).ToHaveAttributeAsync("href",
            FakeSeafile.BaseUrl + "/lib/repo-docs/file/Rechnungen/2026/grocer-march.pdf");
        await Expect(Row("−25,00").GetByTestId("tx-invoice")).ToBeVisibleAsync();

        // search for the second one from the top
        await Details.GetByTestId("tx-details-attach").ClickAsync();
        await Page.GetByTestId("seafile-picker-search").FillAsync("april");
        await Page.GetByTestId("seafile-picker-search-go").ClickAsync();
        await picker.Locator("[data-picker-item='grocer-april.pdf']").ClickAsync();
        await Page.GetByTestId("seafile-picker-link").ClickAsync();
        await Expect(documents).ToHaveCountAsync(2);
        await Expect(Row("−25,00").GetByTestId("tx-invoice")).ToContainTextAsync("2");

        // the April invoice belongs to another booking of the same payee
        var april = Details.Locator("[data-document='grocer-april.pdf']");
        await april.GetByTestId("tx-document-move").ClickAsync();
        await april.GetByTestId("tx-document-target").Filter(new() { HasText = "30,00" }).ClickAsync();
        await Expect(documents).ToHaveCountAsync(1);
        await Expect(Row("−30,00").GetByTestId("tx-invoice")).ToBeVisibleAsync();

        // the March one too, without leaving this booking
        var march = Details.Locator("[data-document='grocer-march.pdf']");
        await march.GetByTestId("tx-document-also").ClickAsync();
        await march.GetByTestId("tx-document-target").Filter(new() { HasText = "12,50" }).ClickAsync();
        await Expect(Row("−12,50").GetByTestId("tx-invoice")).ToBeVisibleAsync();
        await Expect(documents).ToHaveCountAsync(1);

        await march.GetByTestId("tx-document-unlink").ClickAsync();
        await Expect(Details.GetByTestId("tx-details-documents")).ToHaveCountAsync(0);
        await Expect(Row("−25,00").GetByTestId("tx-invoice")).ToHaveCountAsync(0);
        await Expect(Row("−12,50").GetByTestId("tx-invoice")).ToBeVisibleAsync();
        await Expect(Details.GetByTestId("tx-details-attach")).ToBeVisibleAsync();
    }
}
