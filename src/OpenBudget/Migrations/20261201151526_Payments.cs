using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenBudget.Migrations;

/// <inheritdoc />
public partial class _20261201151526_Payments : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "scheduled_transfers_read_at",
            table: "accounts",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "standing_orders_read_at",
            table: "accounts",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "payments",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                OwnerUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                AccountId = table.Column<long>(type: "INTEGER", nullable: false),
                BankLoginId = table.Column<int>(type: "INTEGER", nullable: false),
                EncryptedDetails = table.Column<string>(type: "TEXT", nullable: true),
                DetailsHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                DuplicateKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                Reference = table.Column<string>(type: "TEXT", maxLength: 35, nullable: false),
                ExecutionDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                State = table.Column<int>(type: "INTEGER", nullable: false),
                MayBeSubmitted = table.Column<bool>(type: "INTEGER", nullable: false),
                Approval = table.Column<int>(type: "INTEGER", nullable: false),
                NameCheck = table.Column<int>(type: "INTEGER", nullable: true),
                Reason = table.Column<int>(type: "INTEGER", nullable: true),
                TransferType = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                Deleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_payments", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_payments_DuplicateKey",
            table: "payments",
            column: "DuplicateKey",
            unique: true,
            filter: "State <= 7");

        migrationBuilder.CreateIndex(
            name: "IX_payments_OwnerUserId",
            table: "payments",
            column: "OwnerUserId");

        migrationBuilder.CreateIndex(
            name: "IX_payments_Reference",
            table: "payments",
            column: "Reference",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "payments");

        migrationBuilder.DropColumn(
            name: "scheduled_transfers_read_at",
            table: "accounts");

        migrationBuilder.DropColumn(
            name: "standing_orders_read_at",
            table: "accounts");
    }
}
