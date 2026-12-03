using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenBudget.Connectors;
using OpenBudget.Connectors.CloudFiles;
using OpenBudget.Services;

namespace OpenBudget.Payments;

/// <summary>A document of a booking in Seafile (<see cref="OpenBudget.Models.TransactionDocument"/>), such as the PDF of the invoice it paid.</summary>
public sealed record InvoiceLink(long Id, string FileName, string Href);

/// <summary>
/// Reads the documents of bookings (<see cref="OpenBudget.Models.TransactionDocument"/>) and makes their Seafile links.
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

    /// <summary>Whether links can be shown (<c>Seafile:BaseUrl</c> is set).</summary>
    public bool IsEnabled => _baseUrl != null;

    public string Encrypt(string fingerprint, InvoiceFile file) => _secrets.Encrypt(JsonSerializer.Serialize(file), Purpose + fingerprint);

    /// <summary>The file a stored document points to, or null when it cannot be read.</summary>
    public InvoiceFile? Decrypt(string fingerprint, string encryptedFile)
    {
        if (!_secrets.TryDecrypt(encryptedFile, Purpose + fingerprint, out var json)) return null;
        try { return JsonSerializer.Deserialize<InvoiceFile>(json) is { LibraryId.Length: > 0, Path.Length: > 0 } file ? file : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>The documents of these bookings that <paramref name="db"/> sees (its read filter decides), by file name.</summary>
    public async Task<Dictionary<long, IReadOnlyList<InvoiceLink>>> ForAsync(BudgetDbContext db, IReadOnlyCollection<long> transactionIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(transactionIds);
        var links = new Dictionary<long, IReadOnlyList<InvoiceLink>>();
        if (_baseUrl == null || transactionIds.Count == 0) return links;
        var ids = transactionIds.Distinct().ToList();
        var rows = new List<(long Id, long TransactionId, string Fingerprint, string EncryptedFile)>();
        foreach (var chunk in ids.Chunk(500))
            rows.AddRange((await db.TransactionDocuments.AsNoTracking().Where(d => chunk.Contains(d.TransactionId))
                .Select(d => new { d.Id, d.TransactionId, d.Fingerprint, d.EncryptedFile }).ToListAsync(ct))
                .Select(d => (d.Id, d.TransactionId, d.Fingerprint, d.EncryptedFile)));
        foreach (var group in rows.GroupBy(r => r.TransactionId))
        {
            var list = group.Select(r => (r.Id, File: Decrypt(r.Fingerprint, r.EncryptedFile))).Where(r => r.File != null)
                .Select(r => new InvoiceLink(r.Id, FileName(r.File!.Path), Href(_baseUrl, r.File)))
                .OrderBy(l => l.FileName, StringComparer.CurrentCultureIgnoreCase).ThenBy(l => l.Id).ToList();
            if (list.Count > 0) links[group.Key] = list;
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
