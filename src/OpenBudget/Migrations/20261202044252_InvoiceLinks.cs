using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenBudget.Migrations;

/// <inheritdoc />
public partial class _20261202044252_InvoiceLinks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "TransactionId",
            table: "open_invoices",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "transaction_documents",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                TransactionId = table.Column<long>(type: "INTEGER", nullable: false),
                AccountId = table.Column<long>(type: "INTEGER", nullable: false),
                OwnerUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                Fingerprint = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                EncryptedFile = table.Column<string>(type: "TEXT", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_transaction_documents", x => x.Id);
                table.ForeignKey(
                    name: "FK_transaction_documents_accounts_AccountId",
                    column: x => x.AccountId,
                    principalTable: "accounts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_transaction_documents_transactions_TransactionId",
                    column: x => x.TransactionId,
                    principalTable: "transactions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_transaction_documents_AccountId",
            table: "transaction_documents",
            column: "AccountId");

        migrationBuilder.CreateIndex(
            name: "IX_transaction_documents_TransactionId",
            table: "transaction_documents",
            column: "TransactionId",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "transaction_documents");

        migrationBuilder.DropColumn(
            name: "TransactionId",
            table: "open_invoices");
    }
}
