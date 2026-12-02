using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenBudget.Connectors;
using OpenBudget.Connectors.CloudFiles;
using OpenBudget.Services;

namespace OpenBudget.Payments;

/// <summary>A link from a booking to the PDF of the invoice it paid, in Seafile.</summary>
public sealed record InvoiceLink(string FileName, string Href);

/// <summary>
/// Reads the invoice PDFs of bookings (<see cref="OpenBudget.Models.TransactionDocument"/>) and makes their Seafile links.
/// Without <c>Seafile:BaseUrl</c> there are none.
/// </summary>
public sealed class InvoiceLinks
{
    internal const string Purpose = "invoice-file:";

    private readonly SecretsProtector _secrets;
    private readonly string? _baseUrl;

    public InvoiceLinks(SecretsProtector secrets, SeafileOptions seafile)
    {
        ArgumentNullException.ThrowIfNull(seafile);
        _secrets = secrets;
        _baseUrl = string.IsNullOrWhiteSpace(seafile.BaseUrl) ? null : seafile.BaseUrl.Trim().TrimEnd('/');
    }

    public string Encrypt(string fingerprint, InvoiceFile file) => _secrets.Encrypt(JsonSerializer.Serialize(file), Purpose + fingerprint);

    /// <summary>The links of these bookings that <paramref name="db"/> sees (its read filter decides).</summary>
    public async Task<Dictionary<long, InvoiceLink>> ForAsync(BudgetDbContext db, IReadOnlyCollection<long> transactionIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(transactionIds);
        var links = new Dictionary<long, InvoiceLink>();
        if (_baseUrl == null || transactionIds.Count == 0) return links;
        var ids = transactionIds.Distinct().ToList();
        var rows = await db.TransactionDocuments.AsNoTracking().Where(d => ids.Contains(d.TransactionId))
            .Select(d => new { d.TransactionId, d.Fingerprint, d.EncryptedFile }).ToListAsync(ct);
        foreach (var row in rows)
        {
            if (!_secrets.TryDecrypt(row.EncryptedFile, Purpose + row.Fingerprint, out var json)) continue;
            InvoiceFile? file;
            try { file = JsonSerializer.Deserialize<InvoiceFile>(json); }
            catch (JsonException) { continue; }
            if (file is { LibraryId.Length: > 0, Path.Length: > 0 }) links[row.TransactionId] = new InvoiceLink(FileName(file.Path), Href(_baseUrl, file));
        }
        return links;
    }

    /// <summary><c>{base}/lib/{library}/file{path}</c>, with the library and each path segment URL-encoded.</summary>
    public static string Href(string server, InvoiceFile file)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(file);
        var path = string.Concat(file.Path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(s => "/" + Uri.EscapeDataString(s)));
        return $"{server.TrimEnd('/')}/lib/{Uri.EscapeDataString(file.LibraryId)}/file{path}";
    }

    public static string FileName(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? path;
}
