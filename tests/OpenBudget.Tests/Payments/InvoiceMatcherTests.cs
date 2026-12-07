using OpenBudget.Payments;
using Xunit;

namespace OpenBudget.Tests.Payments;

public class InvoiceMatcherTests
{
    private static readonly string[] TelekomInvoice =
    [
        "Telekom Deutschland GmbH",
        "Rechnungsdatum 03.11.2026",
        "Rechnungsnummer: 4711 0815 12",
        "Kundennummer 123456789",
        "Summe netto 33,61 €",
        "Rechnungsbetrag 39,99 €",
        "Bitte nicht überweisen, wir buchen von DE89 3704 0044 0532 0130 00 ab.",
    ];

    [Fact]
    public void Parse_ReadsTotalsDateNumberAndIban()
    {
        var facts = InvoiceText.Parse(TelekomInvoice);

        Assert.Equal(new DateOnly(2026, 11, 3), facts.InvoiceDate);
        Assert.Contains(3999L, facts.TotalCents);
        Assert.DoesNotContain(3361L, facts.TotalCents);
        Assert.Contains(3361L, facts.AllCents);
        Assert.Equal("4711", facts.InvoiceNumber);
        Assert.Equal(["DE89370400440532013000"], facts.Ibans);
    }

    [Theory]
    [InlineData("Gesamtbetrag EUR 1.234,56", 123456)]
    [InlineData("Total 1,234.56 USD", 123456)]
    [InlineData("zu zahlen: 7,50", 750)]
    public void Amounts_ReadGermanAndEnglishLayouts(string line, long cents) =>
        Assert.Contains(cents, InvoiceText.Amounts(line));

    [Theory]
    [InlineData("Datum: 3. Mai 2025", 2025, 5, 3)]
    [InlineData("Invoice date 2024-02-29", 2024, 2, 29)]
    [InlineData("vom 01.12.24", 2024, 12, 1)]
    public void DatesIn_ReadsCommonFormats(string text, int y, int m, int d) =>
        Assert.Equal(new DateOnly(y, m, d), Assert.Single(InvoiceText.DatesIn(text)));

    [Fact]
    public void DatesIn_SkipsImpossibleDates() => Assert.Empty(InvoiceText.DatesIn("31.02.2024 and 12.13.2024"));

    [Fact]
    public void IsValidIban_ChecksTheChecksum()
    {
        Assert.True(InvoiceText.IsValidIban("DE89370400440532013000"));
        Assert.False(InvoiceText.IsValidIban("DE89370400440532013001"));
    }

    private static InvoiceBooking Booking(long id, int day, long cents, string name, string? purpose = null, string? iban = null) =>
        new(id, new DateOnly(2026, 11, day), cents, name, purpose, iban);

    private static InvoiceCandidate Invoice(string key, params string[] lines) => new(key, InvoiceText.Parse(lines), null);

    [Fact]
    public void Match_IsConfidentWithAmountDateAndPayee()
    {
        var result = InvoiceMatcher.Match([Invoice("a", TelekomInvoice)],
            [Booking(1, 10, 3999, "Telekom Deutschland GmbH", iban: "DE89 3704 0044 0532 0130 00"), Booking(2, 10, 3999, "Some Shop")]);

        var match = Assert.Single(result);
        Assert.Equal(InvoiceMatchKind.Confident, match.Kind);
        Assert.Equal(1, match.Hits[0].Booking.Id);
        Assert.Contains("name", match.Hits[0].Evidence, StringComparer.Ordinal);
        Assert.Contains("iban", match.Hits[0].Evidence, StringComparer.Ordinal);
    }

    [Fact]
    public void Match_WithOnlyAmountAndDate_IsAmbiguous()
    {
        var result = InvoiceMatcher.Match([Invoice("a", "Rechnungsdatum 03.11.2026", "Gesamt 120,00")], [Booking(1, 5, 12000, "Somebody")]);

        Assert.Equal(InvoiceMatchKind.Ambiguous, result[0].Kind);
        Assert.Equal("only amount and date fit", result[0].Reason);
    }

    [Fact]
    public void Match_OutsideTheDateWindow_IsUnmatched()
    {
        var result = InvoiceMatcher.Match([Invoice("a", TelekomInvoice)], [new InvoiceBooking(1, new DateOnly(2027, 2, 1), 3999, "Telekom", null, null)]);

        Assert.Equal(InvoiceMatchKind.Unmatched, result[0].Kind);
    }

    [Fact]
    public void Match_TwoInvoicesForOneBooking_AreAmbiguous()
    {
        var result = InvoiceMatcher.Match([Invoice("a", TelekomInvoice), Invoice("b", TelekomInvoice)], [Booking(1, 10, 3999, "Telekom Deutschland GmbH")]);

        Assert.All(result, r => Assert.Equal(InvoiceMatchKind.Ambiguous, r.Kind));
    }

    [Fact]
    public void Match_ReferenceInPurpose_CountsAsEvidence()
    {
        var result = InvoiceMatcher.Match([Invoice("a", "Rechnung RE-2026-00042", "Datum 02.11.2026", "Endbetrag 250,00")],
            [Booking(1, 20, 25000, "Handwerker Müller", "RE-2026-00042 vielen Dank")]);

        Assert.Equal(InvoiceMatchKind.Confident, result[0].Kind);
        Assert.Contains("reference", result[0].Hits[0].Evidence, StringComparer.Ordinal);
    }

    [Fact]
    public void FileName_UsesDateVendorAndNumber()
    {
        Assert.Equal("2026-11-28 Telekom 4711-0815.pdf", InvoiceMatcher.FileName(new DateOnly(2026, 11, 28), InvoiceMatcher.VendorName("Telekom Deutschland GmbH"), "4711/0815"));
        Assert.Equal("2026-11-28 Rechnung.pdf", InvoiceMatcher.FileName(new DateOnly(2026, 11, 28), InvoiceMatcher.VendorName(null), null));
    }

    [Fact]
    public void Match_InstalmentOfALargerStatement_IsAmbiguous()
    {
        var result = InvoiceMatcher.Match([Invoice("a", "Stadtwerke Beispiel", "Datum 02.11.2026", "Gesamtbetrag 1.200,00", "Abschlag zu zahlen 100,00")],
            [Booking(1, 15, 10000, "Stadtwerke Beispiel")]);

        Assert.Equal(InvoiceMatchKind.Ambiguous, result[0].Kind);
        Assert.Equal("part of a larger statement", result[0].Reason);
    }

    [Fact]
    public void Match_WithoutTotalsButWithIban_IsConfident()
    {
        var result = InvoiceMatcher.Match([Invoice("a", "Beispiel Verlag", "Datum 02.11.2026", "Preis 50,00", "IBAN DE89 3704 0044 0532 0130 00")],
            [Booking(1, 15, 5000, "Beispiel Verlag", iban: "DE89370400440532013000")]);

        Assert.Equal(InvoiceMatchKind.Confident, result[0].Kind);
    }

    [Theory]
    [InlineData("Microsoft-G106967854", "Microsoft")]
    [InlineData("VISA MSFT * E0200WT4XN", "MSFT")]
    [InlineData("Hetzner Online GmbH", "Hetzner")]
    public void VendorName_KeepsIdentifyingWords(string payee, string vendor) => Assert.Equal(vendor, InvoiceMatcher.VendorName(payee));
}
