using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenBudget.Migrations;

/// <summary>
/// Microsoft (Entra ID) sign-in was replaced by a generic OpenID Connect provider: links of the old provider grant
/// nothing any more and are removed. No schema change (TenantId now holds the issuer, ObjectId the subject).
/// </summary>
public partial class _20261129002000_RemoveMicrosoftLogins : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DELETE FROM external_logins WHERE Provider = 'microsoft';");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
