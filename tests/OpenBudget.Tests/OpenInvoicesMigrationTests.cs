#pragma warning disable EF1002 // test-only SQL built from constants of this file
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenBudget.Services;
using Xunit;

namespace OpenBudget.Tests;

/// <summary>The migration that adds <c>open_invoices</c>: on a database with payments, up and down again.</summary>
public sealed class OpenInvoicesMigrationTests
{
    private const string Before = "20261201151526_Payments";
    private const string Migration = "20261202035037_OpenInvoices";

    [Fact]
    public async Task It_adds_the_table_with_one_invoice_per_account_and_pdf_and_goes_with_its_account()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<BudgetDbContext>().UseSqlite(connection)
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning)).Options;
        await using var db = new BudgetDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Before);
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON");
        await db.Database.ExecuteSqlRawAsync("INSERT INTO accounts (Id, name, OwnerUserId) VALUES (1, 'Giro', 'u1'), (2, 'Other', 'u1')");

        await migrator.MigrateAsync(Migration);
        const string Insert = """
            INSERT INTO open_invoices (Fingerprint, AccountId, OwnerUserId, AddedByUserId, EncryptedDetails, Cents, Currency, State, CreatedAt, UpdatedAt)
            VALUES ('{0}', {1}, 'u1', 'u1', 'x', 100, 'EUR', 0, '2026-12-02', '2026-12-02')
            """;
        await db.Database.ExecuteSqlRawAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, Insert, "f1", 1));
        await db.Database.ExecuteSqlRawAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, Insert, "f1", 2));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, Insert, "f1", 1)));
        // raw SQL: the model has columns of later migrations
        Assert.Equal(2L, await db.Database.SqlQueryRaw<long>("SELECT COUNT(*) AS Value FROM open_invoices").SingleAsync());

        await db.Database.ExecuteSqlRawAsync("DELETE FROM accounts WHERE Id = 1");
        Assert.Equal(2L, await db.Database.SqlQueryRaw<long>("SELECT AccountId AS Value FROM open_invoices").SingleAsync());

        await migrator.MigrateAsync(Before);
        Assert.Equal(0L, await db.Database.SqlQueryRaw<long>("SELECT COUNT(*) AS Value FROM sqlite_master WHERE name = 'open_invoices'").SingleAsync());
        await migrator.MigrateAsync();
        Assert.Equal(0, await db.OpenInvoices.CountAsync());
    }
}
