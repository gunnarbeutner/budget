using System.IO.Compression;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using OpenBudget.PortfolioPerformance.Proto;
using OpenBudget.Services;
using OpenBudget.Tests.Connectors;

namespace OpenBudget.E2E.Tests;

/// <summary>
/// The Seafile settings against the fake Seafile: the Seafile card on the connections page (account and shared
/// libraries), and the linked files of the Portfolio Performance page, where the owner's shared library is offered
/// (another account's is not), a ".portfolio" file is picked and imported, a failure shows on the link, and the link
/// is removed.
/// </summary>
[TestFixture]
public sealed class SeafileSettingsTests : EndToEndTestBase
{
    private FakeSeafile Seafile => Factory.Seafile;

    private static byte[] PortfolioFile()
    {
        var client = new PClient();
        client.Securities.Add(new PSecurity { Uuid = "sec-etf", Name = "Example World ETF", Isin = "XX0000000001" });
        var tax = new PTaxonomy { Id = "tax-regions", Name = "Regions" };
        tax.Classifications.Add(new PTaxonomy.Types.Classification { Id = "root", Name = "Regions" });
        var leaf = new PTaxonomy.Types.Classification { Id = "leaf", ParentId = "root", Name = "Europe" };
        leaf.Assignments.Add(new PTaxonomy.Types.Assignment { InvestmentVehicle = "sec-etf", Weight = 10000 });
        tax.Classifications.Add(leaf);
        client.Taxonomies.Add(tax);
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = archive.CreateEntry("data.portfolio").Open();
            entry.Write("PPPBV1"u8);
            entry.Write(client.ToByteArray());
        }
        return zip.ToArray();
    }

    [Test]
    public async Task The_connections_page_shows_the_seafile_account_and_its_shared_libraries()
    {
        Seafile.AddRepo("repo-e2e-a", "Finance", KestrelWebApplicationFactory.SeafileAccount, "E2E");
        Seafile.AddRepo("repo-e2e-b", "Belege", KestrelWebApplicationFactory.SeafileAccount, "E2E");
        Seafile.AddRepo("repo-other", "Someone else", "other@example.org");

        await GoToAsync("/connections");
        var card = Page.GetByTestId("seafile-card");
        await Expect(card.GetByTestId("seafile-account")).ToContainTextAsync(KestrelWebApplicationFactory.SeafileAccount);
        await Expect(card.Locator("[data-seafile-library]")).ToHaveCountAsync(2);
        await Expect(card.Locator("[data-seafile-library='Belege']")).ToBeVisibleAsync();
        await Expect(card.Locator("[data-seafile-library='Someone else']")).ToHaveCountAsync(0);
    }

    [Test]
    public async Task Pick_a_file_import_it_see_errors_and_unlink()
    {
        Seafile.AddRepo("repo-e2e", "Finance", KestrelWebApplicationFactory.SeafileAccount, "E2E");
        Seafile.AddFile("repo-e2e", "/PP/Depot.portfolio", PortfolioFile());
        Seafile.AddFile("repo-e2e", "/Notes.docx", [1]);
        Seafile.AddRepo("repo-other", "Someone else", "other@example.org");

        await GoToAsync("/portfolio-performance");
        var section = Page.GetByTestId("cloudfiles-section");
        await Expect(section).ToBeVisibleAsync();
        await Expect(section.GetByTestId("cloudfiles-no-files")).ToBeVisibleAsync();

        // Pick the file: only the owner's libraries, folders and .portfolio files are offered.
        await section.GetByTestId("cloudfiles-pick").ClickAsync();
        var picker = Page.GetByTestId("seafile-picker");
        await Expect(picker.Locator("[data-picker-item='Finance']")).ToBeVisibleAsync();
        await Expect(picker.Locator("[data-picker-item='Someone else']")).ToHaveCountAsync(0);
        await picker.Locator("[data-picker-item='Finance']").ClickAsync();
        await Expect(picker.Locator("[data-picker-item='Notes.docx']")).ToHaveCountAsync(0);
        await picker.Locator("[data-picker-item='PP']").ClickAsync();
        await picker.Locator("[data-picker-item='Depot.portfolio']").ClickAsync();
        await Page.GetByTestId("seafile-picker-link").ClickAsync();

        var row = section.Locator("[data-cloud-file='Finance/PP/Depot.portfolio']");
        await Expect(row).ToBeVisibleAsync();
        await Expect(row.GetByTestId("cloudfiles-file-imported")).Not.ToHaveTextAsync("never");
        await Expect(row.GetByTestId("cloudfiles-file-error")).ToHaveCountAsync(0);
        var system = Factory.Services.GetRequiredService<SystemDbContextFactory>();
        await using (var db = await system.CreateDbContextAsync())
            Assert.That(await db.SecurityTaxonomies.CountAsync(t => t.OwnerUserId == E2ESeed.OwnerUserId), Is.EqualTo(1));

        // The file disappears on Seafile: the next check shows the error on the link.
        Seafile.RemoveFile("repo-e2e", "/PP/Depot.portfolio");
        await row.Locator("[data-action=check]").ClickAsync();
        await Expect(row.GetByTestId("cloudfiles-file-error")).ToContainTextAsync("no longer exists");

        await row.Locator("[data-action=unlink]").ClickAsync();
        await Expect(row).ToHaveCountAsync(0);
        await Expect(section.GetByTestId("cloudfiles-no-files")).ToBeVisibleAsync();
    }
}
