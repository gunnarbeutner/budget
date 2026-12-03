using OpenBudget.Cli;
using OpenBudget.Payments;
using Xunit;

namespace OpenBudget.Tests.Payments;

public class InvoicePlanTests
{
    private static InvoiceFacts Facts(params string[] lines) => InvoiceText.Parse(lines);

    [Fact]
    public void Plan_names_targets_and_keeps_the_linked_copy_of_duplicates()
    {
        var invoice = Facts("Rechnung Nr. R-2024-7", "Rechnungsdatum 05.03.2024", "Gesamt 100,00");
        var csv = InvoicePlanCli.Plan(
        [
            ("/H/Rechnungen alt/a.pdf", "x", invoice, [], null),
            ("/H/Käufer/Rechnungen/deep/a.pdf", "x", invoice, [42], "Maler Muster GmbH"),
            ("/H/Fotos/Plan.pdf", "y", Facts("Grundriss"), [], null),
        ], "/H/Rechnungen").Split('\n');

        Assert.Contains("move;/H/Käufer/Rechnungen/deep/a.pdf;/H/Rechnungen/2024/2024-03-05 Maler Muster R-2024-7.pdf;;42;linked;text;2024-03-05;Maler Muster;R-2024-7", csv);
        Assert.Contains(csv, l => l.StartsWith("delete-duplicate;/H/Rechnungen alt/a.pdf;;/H/Käufer/Rechnungen/deep/a.pdf;", StringComparison.Ordinal));
        Assert.Contains(csv, l => l.StartsWith("skip-not-invoice;/H/Fotos/Plan.pdf;", StringComparison.Ordinal));
    }

    [Fact]
    public void Plan_without_a_readable_date_keeps_the_name_in_the_year_folder()
    {
        var csv = InvoicePlanCli.Plan([("/H/Belege 2021/Scan Rechnung.pdf", "z", Facts(), [], null)], "/H/Rechnungen");

        Assert.Contains("move;/H/Belege 2021/Scan Rechnung.pdf;/H/Rechnungen/2021/Scan Rechnung.pdf;", csv, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/H/Belege 2021/x.pdf", 2021)]
    [InlineData("/H/Wasserschaden 2019/Sub/x.pdf", 2019)]
    [InlineData("/H/x.pdf", null)]
    [InlineData("/H/Belege 2021/2008-8147-Maler.pdf", 2008)]
    public void YearOf_reads_the_deepest_year_folder(string path, int? year) => Assert.Equal(year, InvoicePlanCli.YearOf(path));

    [Fact]
    public void Plan_tells_invoices_by_whole_words_folders_and_operator_words()
    {
        var csv = InvoicePlanCli.Plan(
        [
            ("/H/Belegungsplan August.pdf", "a", Facts("Belegungsplan"), [], null),
            ("/H/Abrechnung Info.pdf", "b", Facts("Ihre Abrechnung"), [], null),
            ("/H/Investitionen/Rechnungen/Scan.pdf", "c", Facts(), [], null),
            ("/H/Angebot Maler.pdf", "d", Facts("Rechnung folgt"), [], null),
        ], "/H/Rechnungen", ["Angebot"]);

        Assert.Contains("skip-not-invoice;/H/Belegungsplan August.pdf;", csv, StringComparison.Ordinal);
        Assert.Contains("skip-not-invoice;/H/Abrechnung Info.pdf;", csv, StringComparison.Ordinal);
        Assert.Contains("move;/H/Investitionen/Rechnungen/Scan.pdf;", csv, StringComparison.Ordinal);
        Assert.Contains("skip-not-invoice;/H/Angebot Maler.pdf;", csv, StringComparison.Ordinal);
    }
}
