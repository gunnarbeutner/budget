using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenBudget.Migrations;

/// <inheritdoc />
public partial class _20261202035037_OpenInvoices : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "open_invoices",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Fingerprint = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                AccountId = table.Column<long>(type: "INTEGER", nullable: false),
                OwnerUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                AddedByUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                EncryptedDetails = table.Column<string>(type: "TEXT", nullable: false),
                Cents = table.Column<long>(type: "INTEGER", nullable: false),
                Currency = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                DueDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                State = table.Column<int>(type: "INTEGER", nullable: false),
                PaidBy = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true),
                PaidDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                ClosedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_open_invoices", x => x.Id);
                table.ForeignKey(
                    name: "FK_open_invoices_accounts_AccountId",
                    column: x => x.AccountId,
                    principalTable: "accounts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_open_invoices_AccountId_Fingerprint",
            table: "open_invoices",
            columns: new[] { "AccountId", "Fingerprint" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_open_invoices_Fingerprint",
            table: "open_invoices",
            column: "Fingerprint");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "open_invoices");
    }
}
