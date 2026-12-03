using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenBudget.Migrations;

/// <inheritdoc />
public partial class _20261203045911_BookingDocuments : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_transaction_documents_TransactionId",
            table: "transaction_documents");

        migrationBuilder.CreateIndex(
            name: "IX_transaction_documents_TransactionId_Fingerprint",
            table: "transaction_documents",
            columns: new[] { "TransactionId", "Fingerprint" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_transaction_documents_TransactionId_Fingerprint",
            table: "transaction_documents");

        migrationBuilder.CreateIndex(
            name: "IX_transaction_documents_TransactionId",
            table: "transaction_documents",
            column: "TransactionId",
            unique: true);
    }
}
