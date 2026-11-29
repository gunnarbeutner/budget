using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenBudget.Migrations;

/// <summary>
/// OneDrive and Microsoft 365 mail were replaced by Seafile (one service account) and JMAP. The stored Microsoft
/// connections (encrypted refresh tokens, mail access) are dropped; OneDrive file links cannot be mapped to Seafile
/// and are deleted (files must be linked again once); the mailbox read state is reset so the first JMAP read takes
/// the whole Inbox (receipts already stored are kept and not duplicated: they are deduplicated by invoice number).
/// </summary>
public partial class _20261129002432_SeafileAndJmap : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DELETE FROM cloud_file_links;");
        migrationBuilder.Sql("UPDATE receipt_settings SET MailCheckedAt = NULL, MailAttemptAt = NULL, MailLastError = NULL, MailUnreadable = 0;");

        migrationBuilder.DropForeignKey(
            name: "FK_cloud_file_links_cloud_connections_ConnectionId",
            table: "cloud_file_links");

        migrationBuilder.DropTable(
            name: "cloud_connections");

        migrationBuilder.DropIndex(
            name: "IX_cloud_file_links_ConnectionId_DriveId_ItemId",
            table: "cloud_file_links");

        migrationBuilder.DropIndex(
            name: "IX_cloud_file_links_OwnerUserId",
            table: "cloud_file_links");

        migrationBuilder.DropColumn(
            name: "ConnectionId",
            table: "cloud_file_links");

        migrationBuilder.DropColumn(
            name: "DriveId",
            table: "cloud_file_links");

        migrationBuilder.DropColumn(
            name: "ItemId",
            table: "cloud_file_links");

        migrationBuilder.AddColumn<string>(
            name: "Path",
            table: "cloud_file_links",
            type: "TEXT",
            maxLength: 1000,
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<string>(
            name: "RepoId",
            table: "cloud_file_links",
            type: "TEXT",
            maxLength: 64,
            nullable: false,
            defaultValue: "");

        migrationBuilder.CreateIndex(
            name: "IX_cloud_file_links_OwnerUserId_RepoId_Path",
            table: "cloud_file_links",
            columns: new[] { "OwnerUserId", "RepoId", "Path" },
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "FK_cloud_file_links_AspNetUsers_OwnerUserId",
            table: "cloud_file_links",
            column: "OwnerUserId",
            principalTable: "AspNetUsers",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_cloud_file_links_AspNetUsers_OwnerUserId",
            table: "cloud_file_links");

        migrationBuilder.DropIndex(
            name: "IX_cloud_file_links_OwnerUserId_RepoId_Path",
            table: "cloud_file_links");

        migrationBuilder.DropColumn(
            name: "Path",
            table: "cloud_file_links");

        migrationBuilder.DropColumn(
            name: "RepoId",
            table: "cloud_file_links");

        migrationBuilder.AddColumn<int>(
            name: "ConnectionId",
            table: "cloud_file_links",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<string>(
            name: "DriveId",
            table: "cloud_file_links",
            type: "TEXT",
            maxLength: 200,
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<string>(
            name: "ItemId",
            table: "cloud_file_links",
            type: "TEXT",
            maxLength: 200,
            nullable: false,
            defaultValue: "");

        migrationBuilder.CreateTable(
            name: "cloud_connections",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                AccountName = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                ConnectedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                EncryptedRefreshToken = table.Column<string>(type: "TEXT", nullable: true),
                LastError = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                MailAccess = table.Column<bool>(type: "INTEGER", nullable: false),
                NeedsReconnect = table.Column<bool>(type: "INTEGER", nullable: false),
                OwnerUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                Provider = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cloud_connections", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_cloud_file_links_ConnectionId_DriveId_ItemId",
            table: "cloud_file_links",
            columns: new[] { "ConnectionId", "DriveId", "ItemId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_cloud_file_links_OwnerUserId",
            table: "cloud_file_links",
            column: "OwnerUserId");

        migrationBuilder.CreateIndex(
            name: "IX_cloud_connections_OwnerUserId_Provider",
            table: "cloud_connections",
            columns: new[] { "OwnerUserId", "Provider" },
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "FK_cloud_file_links_cloud_connections_ConnectionId",
            table: "cloud_file_links",
            column: "ConnectionId",
            principalTable: "cloud_connections",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);
    }
}
