#pragma warning disable S1075 // Seafile paths are '/'-separated, independent of the OS
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OpenBudget.Auth;
using OpenBudget.Connectors;
using OpenBudget.Connectors.CloudFiles;
using OpenBudget.Connectors.Receipts;
using OpenBudget.Payments;
using OpenBudget.Services;

namespace OpenBudget.Cli;

/// <summary>
/// Operator command that plans gathering a folder's invoice PDFs into one invoice folder, run inside the container:
/// <code>
/// docker exec openbudget dotnet OpenBudget.dll invoice-plan --user NAME --out FILE.csv --root LIBRARY:/folder
///     --target /folder/Rechnungen [--skip NAME ...] [--not-invoice WORD ...]
/// docker exec openbudget dotnet OpenBudget.dll invoice-plan --user NAME --verify MISSING.csv   (every link names an existing file)
/// </code>
/// It only reads: for every PDF below the root (except below the target and in folders named by <c>--skip</c>, any depth,
/// case-insensitive) it writes one CSV row with the planned target "TARGET/YYYY/YYYY-MM-DD Vendor InvoiceNo.pdf", whether
/// the file looks like an invoice (linked; an invoice word in its text or name; or in a folder named for invoices; never when
/// its name contains a <c>--not-invoice</c> word such as "Angebot"), which copy survives when the same content is there several times (a linked copy first,
/// then the shallowest), and the bookings it is linked to. Date, vendor and number come from the PDF text, then the linked
/// booking's payee (and a plausible invoice number); without a linked payee, or with an implausible number, the file keeps
/// its name and only moves into its year folder. A duplicate is deleted only when its surviving copy moves.
/// </summary>
public static class InvoicePlanCli
{
    public const string Command = "invoice-plan";

    private static readonly string[] InvoiceWords = ["rechnung", "invoice", "quittung", "receipt", "gutschrift", "rechnungsnummer", "rechnungsdatum"];

    private sealed record Row(string Path, string Fingerprint, InvoiceFacts Facts, IReadOnlyList<long> Bookings, string? Payee);

    public static async Task<int> RunAsync(string[] args)
    {
        string? user = null, output = null, root = null, target = null, verify = null;
        var skip = new List<string>();
        var notInvoice = new List<string>();
        var queue = new Queue<string>(args);
        while (queue.Count > 0)
        {
            var arg = queue.Dequeue();
            if (queue.Count == 0) return Usage();
            var value = queue.Dequeue();
            switch (arg)
            {
                case "--user": user = value; break;
                case "--out": output = value; break;
                case "--root": root = value; break;
                case "--target": target = value; break;
                case "--skip": skip.Add(value); break;
                case "--verify": verify = value; break;
                case "--not-invoice": notInvoice.Add(value); break;
                default: return Usage();
            }
        }
        if (user == null || (verify == null && (output == null || root == null || target == null || root.IndexOf(':', StringComparison.Ordinal) <= 0))) return Usage();

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddLogging();
        builder.Services.AddOpenBudgetDatabase(OpenBudgetPaths.DatabasePath(builder.Environment.ContentRootPath));
        builder.Services.AddOpenBudgetIdentityCore();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ChangeNotificationService>();
        builder.Services.AddSingleton(sp => new SecretsProtector(sp.GetRequiredService<IConfiguration>()[SecretsProtector.KeyVariable]));
        builder.Services.AddHttpClient(SeafileOptions.HttpClientName, c => c.Timeout = TimeSpan.FromMinutes(2));
        builder.Services.AddSingleton(sp => SeafileOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
        builder.Services.AddSingleton<ISeafileApi, SeafileApi>();
        builder.Services.AddSingleton<CloudFileService>();
        builder.Services.AddSingleton<InvoiceLinks>();
        using var host = builder.Build();

        if (verify != null) return await VerifyAsync(host.Services, user, verify, CancellationToken.None);
        var rootSpec = root!;
        var library = rootSpec[..rootSpec.IndexOf(':', StringComparison.Ordinal)];
        var rootPath = CloudFileService.NormalizePath(rootSpec[(rootSpec.IndexOf(':', StringComparison.Ordinal) + 1)..]);
        var targetPath = CloudFileService.NormalizePath(target!);
        var rows = await ReadAsync(host.Services, user, library, rootPath, targetPath, skip, CancellationToken.None);
        await File.WriteAllTextAsync(output!, Plan(rows.Select(r => (r.Path, r.Fingerprint, r.Facts, r.Bookings, r.Payee)).ToList(), targetPath, notInvoice));
        Console.WriteLine($"{rows.Count} PDFs planned; see {output}");
        return 0;
    }

    /// <summary>
    /// Checks that every booking document of the user names an existing file: writes the missing ones (link id, booking,
    /// place) to <paramref name="output"/> and prints the counts. Exit code 1 when one is missing.
    /// </summary>
    private static async Task<int> VerifyAsync(IServiceProvider services, string user, string output, CancellationToken ct)
    {
        var files = services.GetRequiredService<CloudFileService>();
        var links = services.GetRequiredService<InvoiceLinks>();
        var normalized = user.ToUpperInvariant();
        await using var db = await services.GetRequiredService<SystemDbContextFactory>().CreateDbContextAsync(ct);
        var userId = await db.Users.Where(u => u.NormalizedUserName == normalized).Select(u => u.Id).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("Unknown user.");
        var docs = await db.TransactionDocuments.AsNoTracking().Where(d => d.OwnerUserId == userId).ToListAsync(ct);
        var folders = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var missing = new StringBuilder();
        var bad = 0;
        foreach (var d in docs)
        {
            var file = links.Decrypt(d.Fingerprint, d.EncryptedFile);
            var exists = false;
            if (file != null)
            {
                var dir = CloudFileService.NormalizePath(Path.GetDirectoryName(file.Path)?.Replace('\\', '/'));
                var key = file.LibraryId + ":" + dir;
                if (!folders.TryGetValue(key, out var names))
                    folders[key] = names = (await files.ListFolderAsync(userId, file.LibraryId, dir, ct)).Where(e => !e.IsDir).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
                exists = names.Contains(Path.GetFileName(file.Path));
            }
            if (exists) continue;
            bad++;
            missing.AppendLine(CultureInfo.InvariantCulture, $"{d.Id};{d.TransactionId};{(file == null ? "(undecryptable)" : file.LibraryId + ":" + file.Path)}");
        }
        await File.WriteAllTextAsync(output, missing.ToString(), ct);
        Console.WriteLine($"links: {docs.Count}, missing files: {bad}");
        return bad == 0 ? 0 : 1;
    }

    private static int Usage()
    {
        Console.Error.WriteLine($"Usage: {Command} --user NAME --out FILE.csv --root LIBRARY:/folder --target /folder/Rechnungen [--skip NAME ...] [--not-invoice WORD ...]");
        Console.Error.WriteLine($"       {Command} --user NAME --verify MISSING.csv");
        return 2;
    }

    private static async Task<List<Row>> ReadAsync(IServiceProvider services, string user, string library, string root, string target, List<string> skip, CancellationToken ct)
    {
        var files = services.GetRequiredService<CloudFileService>();
        var links = services.GetRequiredService<InvoiceLinks>();
        var normalized = user.ToUpperInvariant();
        await using var db = await services.GetRequiredService<SystemDbContextFactory>().CreateDbContextAsync(ct);
        var userId = await db.Users.Where(u => u.NormalizedUserName == normalized).Select(u => u.Id).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("Unknown user.");
        if (!await files.FolderExistsAsync(userId, library, root, ct)) throw new InvalidOperationException("The root folder does not exist.");
        // the user's links in this library by place, with the payee of the linked booking
        var byPlace = new Dictionary<string, List<long>>(StringComparer.Ordinal);
        foreach (var d in await db.TransactionDocuments.AsNoTracking().Where(d => d.OwnerUserId == userId).ToListAsync(ct))
            if (links.Decrypt(d.Fingerprint, d.EncryptedFile) is { } f && f.LibraryId == library)
            {
                if (!byPlace.TryGetValue(f.Path, out var list)) byPlace[f.Path] = list = [];
                list.Add(d.TransactionId);
            }
        var linkedIds = byPlace.Values.SelectMany(v => v).Distinct().ToList();
        var payees = await db.Transactions.AsNoTracking().Where(t => linkedIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, ct);

        var rows = new List<Row>();
        var pending = new Queue<string>([root]);
        while (pending.Count > 0)
        {
            var dir = pending.Dequeue();
            foreach (var e in await files.ListFolderAsync(userId, library, dir, ct))
            {
                var path = dir == "/" ? "/" + e.Name : dir + "/" + e.Name;
                if (e.IsDir)
                {
                    if (path != target && !skip.Any(s => string.Equals(s, e.Name, StringComparison.OrdinalIgnoreCase))) pending.Enqueue(path);
                    continue;
                }
                if (!CloudFileService.IsPdfFile(e.Name)) continue;
                var content = await files.ReadFileAsync(userId, library, path, ct);
                var fingerprint = Convert.ToHexStringLower(SHA256.HashData(content));
                List<string> lines;
                try { lines = ReceiptPdf.Lines(content); }
                catch (InvalidDataException) { lines = []; }
                var bookings = byPlace.GetValueOrDefault(path) ?? [];
                rows.Add(new Row(path, fingerprint, InvoiceText.Parse(lines), bookings, bookings.Count > 0 ? payees.GetValueOrDefault(bookings[0]) : null));
            }
        }
        return rows;
    }

    /// <summary>The CSV: one row per PDF with its planned action and target.</summary>
    internal static string Plan(IReadOnlyList<(string Path, string Fingerprint, InvoiceFacts Facts, IReadOnlyList<long> Bookings, string? Payee)> rows, string target, IReadOnlyList<string>? notInvoice = null)
    {
        var survivors = rows.GroupBy(r => r.Fingerprint, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Bookings.Count > 0).ThenBy(r => r.Path.Count(c => c == '/')).ThenBy(r => r.Path, StringComparer.Ordinal).First().Path, StringComparer.Ordinal);
        var invoiceLike = rows.ToDictionary(r => r.Path, r => InvoiceReason(r.Path, r.Facts, r.Bookings, notInvoice), StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var csv = new StringBuilder("action;source;target;duplicate_of;linked_bookings;invoice_like;date_from;invoice_date;vendor;invoice_number\n");
        foreach (var r in rows.OrderBy(r => r.Path, StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(r.Path);
            var survivor = survivors[r.Fingerprint];
            var (date, from) = r.Facts.InvoiceDate is { } d ? (d, "text")
                : InvoiceText.DatesIn(name).Cast<DateOnly?>().FirstOrDefault() is { } n ? (n, "name") : ((DateOnly?)null, "");
            var year = date?.Year ?? YearOf(r.Path);
            // a new name only from a linked booking's payee and a plausible number; otherwise the file keeps its name
            var vendor = r.Payee is { } p ? InvoiceMatcher.VendorName(p) : null;
            var number = IsPlausibleNumber(r.Facts.InvoiceNumber) ? r.Facts.InvoiceNumber : null;
            var file = date is { } day && vendor != null && (r.Facts.InvoiceNumber == null || number != null)
                ? InvoiceMatcher.FileName(day, vendor, number) : Path.GetFileName(r.Path);
            var folder = year is { } y ? target + "/" + y.ToString(CultureInfo.InvariantCulture) : target;
            var action =
                survivor != r.Path ? (invoiceLike[survivor].Length > 0 ? "delete-duplicate" : "keep-duplicate")
                : invoiceLike[r.Path].Length == 0 ? "skip-not-invoice" : "move";
            var planned = "";
            if (action == "move")
            {
                planned = folder + "/" + file;
                var copy = 2;
                while (!taken.Add(planned)) planned = folder + "/" + Path.GetFileNameWithoutExtension(file) + $" ({copy++}).pdf";
            }
            csv.AppendLine(string.Join(';', new[]
            {
                action, r.Path, planned, survivor != r.Path ? survivor : "", string.Join(' ', r.Bookings),
                invoiceLike[r.Path], from, r.Facts.InvoiceDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "", vendor ?? "", number ?? "",
            }.Select(Cell)));
        }
        return csv.ToString();
    }

    /// <summary>Why a file looks like an invoice ("linked", an invoice word, "folder"), or "" when it does not.</summary>
    private static string InvoiceReason(string path, InvoiceFacts facts, IReadOnlyList<long> bookings, IReadOnlyList<string>? notInvoice)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var words = InvoiceMatcher.Fold(facts.Text + " " + name).Split(Separators, StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var folders = InvoiceMatcher.Fold(Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "");
        return bookings.Count > 0 ? "linked"
            : (notInvoice ?? []).Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase)) ? ""
            : InvoiceWords.FirstOrDefault(words.Contains) ?? (folders.Contains("rechnung", StringComparison.Ordinal) ? "folder" : "");
    }

    /// <summary>An invoice number worth a file name: at least five characters, or letters and digits mixed.</summary>
    internal static bool IsPlausibleNumber(string? number) =>
        number is { Length: > 0 } && (number.Length >= 5 || (number.Any(char.IsLetter) && number.Any(char.IsAsciiDigit)));

    private static readonly char[] Separators = [' ', '\n', '-', '_', '.', ',', ':', ';', '/', '(', ')'];

    /// <summary>A four-digit year (1990…2100) at the start of the file name, else in a folder name of the path, the deepest first.</summary>
    internal static int? YearOf(string path) =>
        new[] { Path.GetFileName(path).Split([' ', '-', '_'], 2)[0] }.Concat(path.Split('/').Reverse().Skip(1))
            .SelectMany(s => s.Split([' ', '-', '_'], StringSplitOptions.RemoveEmptyEntries))
            .Select(w => int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out var y) && y is >= 1990 and <= 2100 ? y : (int?)null)
            .FirstOrDefault(y => y != null);

    /// <summary>A vendor from a file name: its first words that are not dates, numbers or invoice words; null when none.</summary>
    internal static string? VendorFromName(string name)
    {
        var words = name.Split([' ', '-', '_'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Count(char.IsLetter) >= 3 && !w.Any(char.IsAsciiDigit) && !InvoiceWords.Contains(InvoiceMatcher.Fold(w), StringComparer.Ordinal))
            .Take(2).ToList();
        return words.Count == 0 ? null : InvoiceMatcher.Sanitize(string.Join(' ', words));
    }

    private static string Cell(string value) =>
        value.Contains(';', StringComparison.Ordinal) || value.Contains('"', StringComparison.Ordinal) ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
}
