using OpenBudget.Services;
using Xunit;

namespace OpenBudget.Tests.Services;

public class AccountStatementTests
{
    private static readonly string[] Accounts = ["Example-Girokonto", "Example Depot (alt)"];

    [Theory]
    [InlineData("Kontoauszug: Girokonto 1234567890 / DE00 0000 0000 0000 0000 00")]
    [InlineData("Monatlicher Kontoauszug")]
    [InlineData("Girokonto_1234567890_Kontoauszug_20170901.pdf")]
    [InlineData("Depotauszug")]
    [InlineData("Statement 2026-06-30")]
    [InlineData("Example-Girokonto")]
    [InlineData("Example Depot")]
    public void Statements_are_recognised(string name) => Assert.True(TransactionQueryService.IsAccountStatement(name, Accounts));

    [Theory]
    [InlineData("Information: Info über das Auslandseinsatzentgelt Ihrer Karten")]
    [InlineData("Persönliche Nachricht: Wero Nutzungsbedingungen")]
    [InlineData("Abrechnung Kauf: Direkt-Depot 1234567890 ISIN IE00B945VV12")]
    [InlineData("Jahressteuerbescheinigung")]
    [InlineData("Zinsänderung")]
    [InlineData("Hauptbeleg")]
    public void Other_postbox_documents_are_not(string name) => Assert.False(TransactionQueryService.IsAccountStatement(name, Accounts));
}
