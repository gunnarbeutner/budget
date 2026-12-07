#pragma warning disable EF1002, EF1003 // test-only SQL built from constants of this file
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenBudget.Services;
using Xunit;

namespace OpenBudget.Tests;

/// <summary>The migration that adds <c>transaction_documents</c> and the invoice's booking: on a database with invoices, up and down again.</summary>
public sealed class InvoiceLinksMigrationTests
{
    private const string Before = "20261202035037_OpenInvoices";
    private const string Migration = "20261202044252_InvoiceLinks";

    [Fact]
    public async Task It_adds_one_link_per_booking_that_goes_with_its_booking_or_account_and_keeps_the_invoices()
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
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO open_invoices (Fingerprint, AccountId, OwnerUserId, AddedByUserId, EncryptedDetails, Cents, Currency, State, CreatedAt, UpdatedAt)
            VALUES ('f1', 1, 'u1', 'u1', 'x', 100, 'EUR', 1, '2026-12-02', '2026-12-02')
            """);

        await migrator.MigrateAsync(Migration);
        Assert.Null((await db.OpenInvoices.SingleAsync()).TransactionId);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO transactions (Id, OwnerUserId, local_account_key, amount, timestamp) VALUES (10, 'u1', 1, -100, 0), (11, 'u1', 2, -100, 0), (12, 'u1', 2, -100, 0), (13, 'u1', NULL, -100, 0)
            """);
        const string Insert = "INSERT INTO transaction_documents (TransactionId, AccountId, OwnerUserId, Fingerprint, EncryptedFile, CreatedAt) VALUES ({0}, {1}, 'u1', 'f{0}', 'x', '2026-12-02')";
        foreach (var (tx, account) in new[] { (10, 1), (11, 2), (12, 2), (13, 1) })
            await db.Database.ExecuteSqlRawAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, Insert, tx, account));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, Insert, 10, 1)));
        Assert.Equal(4, await db.TransactionDocuments.CountAsync());

        await db.Database.ExecuteSqlRawAsync("DELETE FROM transactions WHERE Id = 11");
        Assert.Equal(new long[] { 10, 12, 13 }, await db.TransactionDocuments.OrderBy(d => d.TransactionId).Select(d => d.TransactionId).ToListAsync());
        // the account goes: its link goes too (its bookings are deleted first, as they don't cascade)
        await db.Database.ExecuteSqlRawAsync("DELETE FROM transactions WHERE Id = 10");
        await db.Database.ExecuteSqlRawAsync("DELETE FROM accounts WHERE Id = 1");
        Assert.Equal(12L, (await db.TransactionDocuments.SingleAsync()).TransactionId);

        await migrator.MigrateAsync(Before);
        Assert.Equal(0L, await db.Database.SqlQueryRaw<long>("SELECT COUNT(*) AS Value FROM sqlite_master WHERE name = 'transaction_documents'").SingleAsync());
        await migrator.MigrateAsync();
        Assert.Equal(0, await db.TransactionDocuments.CountAsync());
    }

    [Fact]
    public async Task The_next_migration_allows_several_documents_per_booking_but_each_once_and_keeps_the_links()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<BudgetDbContext>().UseSqlite(connection)
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning)).Options;
        await using var db = new BudgetDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Migration);
        await db.Database.ExecuteSqlRawAsync("INSERT INTO accounts (Id, name, OwnerUserId) VALUES (1, 'Giro', 'u1')");
        await db.Database.ExecuteSqlRawAsync("INSERT INTO transactions (Id, OwnerUserId, local_account_key, amount, timestamp) VALUES (10, 'u1', 1, -100, 0), (11, 'u1', 1, -100, 0)");
        const string Insert = "INSERT INTO transaction_documents (TransactionId, AccountId, OwnerUserId, Fingerprint, EncryptedFile, CreatedAt) VALUES ({0}, 1, 'u1', '{1}', 'x', '2026-12-03')";
        static string Row(int tx, string fingerprint) => string.Format(System.Globalization.CultureInfo.InvariantCulture, Insert, tx, fingerprint);
        await db.Database.ExecuteSqlRawAsync(Row(10, "f1"));

        await migrator.MigrateAsync("20261203045911_BookingDocuments");
        Assert.Equal("f1", (await db.TransactionDocuments.SingleAsync()).Fingerprint);
        await db.Database.ExecuteSqlRawAsync(Row(10, "f2"));
        await db.Database.ExecuteSqlRawAsync(Row(11, "f1"));
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync(Row(10, "f1")));
        Assert.Equal(3, await db.TransactionDocuments.CountAsync());
    }
}
