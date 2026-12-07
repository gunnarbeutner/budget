#pragma warning disable S1075 // Seafile paths are '/'-separated, independent of the OS
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenBudget.Auth;
using OpenBudget.Connectors;
using OpenBudget.Connectors.CloudFiles;
using OpenBudget.Connectors.Receipts;
using OpenBudget.Models;
using OpenBudget.Payments;
using OpenBudget.Services;

namespace OpenBudget.Cli;

/// <summary>
/// Operator command that links invoice PDFs to a user's outgoing bookings, run inside the container:
/// <code>
/// docker exec openbudget dotnet OpenBudget.dll invoice-backfill --user NAME --out DIR
///     --scan PROJECTS=LIBRARY:/folder ...            (PDFs in Seafile, matched with the bookings of those projects)
///     [--mail YEARS --upload PROJECT=LIBRARY:/folder ...]   (invoice PDFs from mails of the last YEARS years)
///     [--upload-existing PROJECT=LIBRARY:/folder/{yyyy}]    (only when that year's folder exists)
///     [--exclude FILE] [--accept FILE] [--keep-mail-cache] [--apply]
/// docker exec openbudget dotnet OpenBudget.dll invoice-backfill --user NAME --out DIR --relink FILE [--apply]
/// </code>
/// It reads the PDFs' text (<see cref="InvoiceText"/>) and matches them with outgoing bookings of the given projects that
/// have no document yet (<see cref="InvoiceMatcher"/>); copies with the same content count once. Mails are only read:
/// their invoice PDFs that match a booking without a document (and without a shop receipt) are stored as
/// "YYYY/YYYY-MM-DD Vendor InvoiceNo.pdf" under the upload folder of the booking's project. Without <c>--apply</c> it only
/// writes the report (report.json with the details, summary.txt with counts only); with it the confident matches are
/// linked through <see cref="BookingDocuments"/> (and mail invoices uploaded first). Existing files are never changed.
/// <c>--exclude</c> names documents (report keys, one per line) that stay for review even when they match confidently.
/// </summary>
public static class InvoiceBackfillCli
{
    public const string Command = "invoice-backfill";

    private static readonly string[] MailTerms = ["Rechnung", "Invoice", "Beleg", "Quittung", "Receipt", "Zahlungsbestätigung", "Gutschrift"];
    private const int MaxMails = 5000;
    private const long MaxPdfBytes = 20L * 1024 * 1024;

    private sealed record Place(string LibraryId, string Path)
    {
        /// <summary>"LIBRARY:/path".</summary>
        public static Place FromText(string text)
        {
            var colon = text.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0) throw new FormatException("Expected LIBRARY:/path.");
            return new Place(text[..colon], CloudFileService.NormalizePath(text[(colon + 1)..]));
        }
    }

    private sealed record RunOptions(string User, string Out, bool Apply, int MailYears,
        HashSet<string> Excluded, Dictionary<string, long> Accepted, bool KeepMailCache, List<(string From, string To)> Relink, List<(HashSet<int> Projects, Place Root)> Scans, Dictionary<int, Place> Uploads, Dictionary<int, Place> UploadsIfExisting);

    /// <summary>An indexed PDF: where it is (or which mail), its content, facts and the projects whose bookings it may belong to.</summary>
    private sealed class Doc
    {
        public required string Key { get; init; }
        public required string Source { get; init; }
        public required string Fingerprint { get; init; }
        public required InvoiceFacts Text { get; init; }
        public required DateOnly? Fallback { get; init; }
        public required HashSet<int> Projects { get; init; }
        public Place? File { get; init; }
        /// <summary>For a mail attachment: where its content is kept until it is uploaded.</summary>
        public string? CachedContent { get; init; }
        public InvoiceMatch? Match { get; set; }
        public string? Outcome { get; set; }
    }

    public static async Task<int> RunAsync(string[] args)
    {
        if (Parse(args) is not { } options)
        {
            await Console.Error.WriteLineAsync($"Usage: {Command} --user NAME --out DIR --scan P[,P]=LIBRARY:/folder ... [--mail YEARS --upload P=LIBRARY:/folder ... --upload-existing P=LIBRARY:/folder/{{yyyy}} ...] [--exclude FILE] [--apply]");
            return 2;
        }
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
        builder.Services.AddSingleton<BookingDocuments>();
        builder.Services.AddHttpClient(JmapOptions.HttpClientName, c => c.Timeout = TimeSpan.FromMinutes(2))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddSingleton(sp => JmapOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
        builder.Services.AddSingleton<IMailbox, JmapMailbox>();
        using var host = builder.Build();
        return await RunAsync(options, host.Services, CancellationToken.None);
    }

    private static RunOptions? Parse(string[] args)
    {
        string? user = null, outDir = null;
        var apply = false;
        var years = 0;
        var scans = new List<(HashSet<int>, Place)>();
        var uploads = new Dictionary<int, Place>();
        var existing = new Dictionary<int, Place>();
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        var accepted = new Dictionary<string, long>(StringComparer.Ordinal);
        var keepMailCache = false;
        var relink = new List<(string, string)>();
        var queue = new Queue<string>(args);
        while (queue.Count > 0)
        {
            string Next() => queue.Count > 0 ? queue.Dequeue() : throw new FormatException();
            try
            {
                switch (Next())
                {
                    case "--user": user = Next(); break;
                    case "--out": outDir = Next(); break;
                    case "--apply": apply = true; break;
                    case "--relink":
                        foreach (var line in File.ReadAllLines(Next()).Where(l => l.Contains('\t', StringComparison.Ordinal)))
                            relink.Add((line.Split('\t')[0].Trim(), line.Split('\t')[1].Trim()));
                        break;
                    case "--accept":
                        foreach (var line in File.ReadAllLines(Next()).Where(l => l.Contains('\t', StringComparison.Ordinal)))
                            accepted[line.Split('\t')[0].Trim()] = long.Parse(line.Split('\t')[1].Trim(), CultureInfo.InvariantCulture);
                        break;
                    case "--keep-mail-cache": keepMailCache = true; break;
                    case "--exclude":
                        excluded.UnionWith(File.ReadAllLines(Next()).Select(l => l.Trim()).Where(l => l.Length > 0));
                        break;
                    case "--mail": years = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--scan":
                        var (ps, place) = Spec(Next());
                        scans.Add((ps, place));
                        break;
                    case "--upload":
                        var (up, upPlace) = Spec(Next());
                        uploads[up.Single()] = upPlace;
                        break;
                    case "--upload-existing":
                        var (ex, exPlace) = Spec(Next());
                        existing[ex.Single()] = exPlace;
                        break;
                    default: return null;
                }
            }
            catch (Exception e) when (e is FormatException or InvalidOperationException)
            {
                return null;
            }
        }
        return user == null || outDir == null || scans.Count == 0 && years == 0 && relink.Count == 0 ? null
            : new RunOptions(user, outDir, apply, years, excluded, accepted, keepMailCache, relink, scans, uploads, existing);
    }

    /// <summary>"1,2=LIBRARY:/folder" → projects and place.</summary>
    private static (HashSet<int>, Place) Spec(string text)
    {
        var eq = text.IndexOf('=', StringComparison.Ordinal);
        var colon = text.IndexOf(':', eq + 1, StringComparison.Ordinal);
        if (eq <= 0 || colon <= eq) throw new FormatException();
        var projects = text[..eq].Split(',').Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToHashSet();
        return (projects, new Place(text[(eq + 1)..colon], CloudFileService.NormalizePath(text[(colon + 1)..])));
    }

    private static async Task<int> RunAsync(RunOptions o, IServiceProvider services, CancellationToken ct)
    {
        var system = services.GetRequiredService<SystemDbContextFactory>();
        var files = services.GetRequiredService<CloudFileService>();
        var documents = services.GetRequiredService<BookingDocuments>();
        Directory.CreateDirectory(o.Out);
        await using var log = new StreamWriter(Path.Combine(o.Out, "run.log"), append: true) { AutoFlush = true };
        void Log(string line)
        {
            log.WriteLine(line);
            Console.WriteLine(line);
        }

        string userId;
        var normalizedUser = o.User.ToUpperInvariant();
        await using (var db = await system.CreateDbContextAsync(ct))
            userId = await db.Users.Where(u => u.NormalizedUserName == normalizedUser).Select(u => u.Id).FirstOrDefaultAsync(ct)
                ?? throw new InvalidOperationException("Unknown user.");
        if (!await documents.CanPickAsync(userId, ct)) throw new InvalidOperationException("Seafile is not set up for the user.");
        Log($"{DateTime.UtcNow:O} {(o.Apply ? "apply" : "dry run")}");
        foreach (var (_, root) in o.Scans.Concat(o.Uploads.Select(u => (new HashSet<int>(), u.Value))))
            if (!await files.FolderExistsAsync(userId, root.LibraryId, root.Path, ct))
                throw new InvalidOperationException($"The folder {root.Path} does not exist in library {root.LibraryId}; paths are inside the library, without its name.");
        if (o.Relink.Count > 0)
        {
            await RelinkAsync(o, userId, services, Log, ct);
            return 0;
        }

        var allProjects = o.Scans.SelectMany(s => s.Projects).Concat(o.Uploads.Keys).Concat(o.UploadsIfExisting.Keys).ToHashSet();
        var bookings = await BookingsAsync(system, userId, allProjects, ct);
        Log($"bookings: {bookings.Count} outgoing without a document in projects {string.Join(',', allProjects.Order())}");

        // ---- Seafile ----
        var docs = new List<Doc>();
        var byFingerprint = new Dictionary<string, Doc>(StringComparer.Ordinal);
        var duplicates = 0;
        var scanRoots = o.Scans.Concat(o.Uploads.Select(u => (new HashSet<int> { u.Key }, u.Value))).ToList();
        foreach (var (projects, root) in scanRoots)
        {
            var paths = new List<string>();
            var pending = new Queue<string>([root.Path]);
            while (pending.Count > 0)
            {
                var dir = pending.Dequeue();
                foreach (var e in await files.ListFolderAsync(userId, root.LibraryId, dir, ct))
                {
                    var path = dir == "/" ? "/" + e.Name : dir + "/" + e.Name;
                    if (e.IsDir) pending.Enqueue(path);
                    else if (CloudFileService.IsPdfFile(e.Name)) paths.Add(path);
                }
            }
            // shallower copies first: they are the ones linked when the same content is in several places
            foreach (var path in paths.OrderBy(p => p.Count(c => c == '/')).ThenBy(p => p, StringComparer.Ordinal))
            {
                byte[] content;
                try { content = await files.ReadFileAsync(userId, root.LibraryId, path, ct); }
                catch (CloudException e)
                {
                    Log($"unreadable {root.LibraryId}:{path}: {e.Message}");
                    continue;
                }
                var fingerprint = Convert.ToHexStringLower(SHA256.HashData(content));
                if (byFingerprint.ContainsKey(fingerprint)) { duplicates++; continue; }
                var name = Path.GetFileNameWithoutExtension(path);
                var doc = new Doc
                {
                    Key = root.LibraryId + ":" + path,
                    Source = root.LibraryId + ":" + root.Path,
                    Fingerprint = fingerprint,
                    Text = Facts(content, [name, Path.GetDirectoryName(path)?.Replace('\\', '/') ?? ""]),
                    Fallback = InvoiceText.DatesIn(name).Cast<DateOnly?>().FirstOrDefault(),
                    Projects = projects,
                    File = new Place(root.LibraryId, path),
                };
                byFingerprint[fingerprint] = doc;
                docs.Add(doc);
            }
        }
        Log($"seafile: {docs.Count} PDFs indexed, {duplicates} duplicate copies skipped");
        var linked = await LinkedFingerprintsAsync(system, userId, ct);
        var seafileDocs = docs.Where(d => !linked.Contains(d.Fingerprint)).ToList();
        foreach (var d in docs.Where(d => linked.Contains(d.Fingerprint))) d.Outcome = "already linked";
        MatchAll(seafileDocs, bookings);

        // ---- Mail ----
        var mailDocs = new List<Doc>();
        if (o.MailYears > 0)
        {
            var claimed = seafileDocs.Where(d => d.Match?.Kind == InvoiceMatchKind.Confident).Select(d => d.Match!.Hits[0].Booking.Id).ToHashSet();
            var receipts = await ReceiptBookingsAsync(system, userId, ct);
            var since = DateTime.UtcNow.AddYears(-o.MailYears);
            var open = bookings.Where(b => !claimed.Contains(b.Booking.Id) && !receipts.Contains(b.Booking.Id) && b.Booking.Date >= DateOnly.FromDateTime(since)).ToList();
            var mailbox = services.GetRequiredService<IMailbox>();
            var jmap = services.GetRequiredService<JmapOptions>();
            if (!jmap.Accounts.TryGetValue(o.User, out var accountName) || await mailbox.FindAccountAsync(accountName, ct) is not { } accountId)
                throw new InvalidOperationException("No mailbox is shared for the user.");
            var mails = await mailbox.SearchAsync(accountId, since, MailTerms, MaxMails, ct);
            Log($"mail: {mails.Count} mails with attachments mention an invoice word; {open.Count} bookings since {since:yyyy-MM-dd} still without a document");
            var pdfs = 0;
            // mail attachments wait here (not in memory) until the matching is done; removed at the end
            var cache = Path.Combine(o.Out, "mail-cache");
            Directory.CreateDirectory(cache);
            foreach (var mail in mails)
                foreach (var a in await mailbox.AttachmentsAsync(accountId, mail.Id, ct))
                {
                    if (!(a.Type == "application/pdf" || (a.Name ?? "").EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) || a.Size > MaxPdfBytes) continue;
                    byte[] content;
                    try { content = await mailbox.DownloadAsync(accountId, a, MaxPdfBytes, ct); }
                    catch (MailSourceException) { continue; }
                    pdfs++;
                    var fingerprint = Convert.ToHexStringLower(SHA256.HashData(content));
                    if (byFingerprint.ContainsKey(fingerprint)) continue;
                    var cached = Path.Combine(cache, fingerprint + ".pdf");
                    await File.WriteAllBytesAsync(cached, content, ct);
                    var sender = (mail.From ?? "").Split('@').LastOrDefault() ?? "";
                    var doc = new Doc
                    {
                        Key = "mail:" + mail.Id + ":" + a.BlobId,
                        Source = "mail",
                        Fingerprint = fingerprint,
                        Text = Facts(content, [mail.Subject ?? "", sender.Replace('.', ' '), Path.GetFileNameWithoutExtension(a.Name ?? "")]),
                        Fallback = mail.ReceivedAt is { } at ? DateOnly.FromDateTime(at) : null,
                        Projects = allProjects,
                        CachedContent = cached,
                    };
                    byFingerprint[fingerprint] = doc;
                    mailDocs.Add(doc);
                }
            Log($"mail: {pdfs} PDFs read, {mailDocs.Count} new (not in Seafile already)");
            MatchAll(mailDocs, open);
        }

        // the operator's checked pairs (document key → booking) count as confident, whatever the matcher found
        var all = seafileDocs.Concat(mailDocs).ToList();
        var byId = bookings.ToDictionary(b => b.Booking.Id);
        foreach (var d in all.Where(d => o.Accepted.ContainsKey(d.Key)))
        {
            if (!byId.TryGetValue(o.Accepted[d.Key], out var booking))
            {
                Log($"accept {d.Key}: booking {o.Accepted[d.Key]} is not an open outgoing booking of these projects");
                continue;
            }
            var invoice = d.Match?.Invoice ?? new InvoiceCandidate(d.Key, d.Text, d.Fallback);
            d.Match = new InvoiceMatch(invoice, InvoiceMatchKind.Confident, [new InvoiceHit(booking.Booking, 0, ["operator"])], "accepted by the operator");
        }

        // a booking claimed confidently by two documents is for review, as are the documents the operator excluded
        foreach (var d in all.Where(d => d.Match?.Kind == InvoiceMatchKind.Confident && o.Excluded.Contains(d.Key)))
            d.Match = d.Match! with { Kind = InvoiceMatchKind.Ambiguous, Reason = "excluded by the operator" };
        foreach (var g in all.Where(d => d.Match?.Kind == InvoiceMatchKind.Confident).GroupBy(d => d.Match!.Hits[0].Booking.Id).Where(g => g.Count() > 1))
            foreach (var d in g) d.Match = d.Match! with { Kind = InvoiceMatchKind.Ambiguous, Reason = "another invoice fits the booking as well" };

        if (o.Apply) await ApplyAsync(o, userId, all, bookings, files, documents, Log, ct);
        await WriteReportsAsync(o, docs.Concat(mailDocs).ToList(), bookings, ct);
        if (!o.KeepMailCache && Directory.Exists(Path.Combine(o.Out, "mail-cache"))) Directory.Delete(Path.Combine(o.Out, "mail-cache"), recursive: true);
        Log("done");
        return 0;
    }

    /// <summary>
    /// Points the user's booking documents at a file's new place after it was moved in Seafile: each link to "LIBRARY:/old"
    /// is removed and the same bookings get "LIBRARY:/new" (only with --apply; otherwise it lists what it would change).
    /// </summary>
    private static async Task RelinkAsync(RunOptions o, string userId, IServiceProvider services, Action<string> log, CancellationToken ct)
    {
        var links = services.GetRequiredService<InvoiceLinks>();
        var documents = services.GetRequiredService<BookingDocuments>();
        await using var db = await services.GetRequiredService<SystemDbContextFactory>().CreateDbContextAsync(ct);
        var rows = await db.TransactionDocuments.AsNoTracking().Where(d => d.OwnerUserId == userId)
            .Select(d => new { d.Id, d.TransactionId, d.Fingerprint, d.EncryptedFile }).ToListAsync(ct);
        foreach (var (from, to) in o.Relink)
        {
            var source = Place.FromText(from);
            var target = Place.FromText(to);
            var hits = rows.Where(r => links.Decrypt(r.Fingerprint, r.EncryptedFile) is { } f
                && f.LibraryId == source.LibraryId && f.Path == source.Path).ToList();
            log($"relink {from} -> {to}: {hits.Count} link(s){(o.Apply ? "" : " (dry run)")}");
            if (!o.Apply) continue;
            foreach (var hit in hits)
            {
                await documents.UnlinkAsync(userId, hit.Id, ct);
                await documents.LinkAsync(userId, [hit.TransactionId], target.LibraryId, target.Path, ct);
            }
        }
    }

    private static InvoiceFacts Facts(byte[] pdf, IEnumerable<string> extraLines)
    {
        List<string> lines;
        try { lines = ReceiptPdf.Lines(pdf); }
        catch (InvalidDataException) { lines = []; }
        var facts = InvoiceText.Parse(lines);
        // names of the file and folder (and mail subject) help with the payee, amounts and dates of scans
        var extra = InvoiceText.Parse(extraLines.ToList());
        return facts with
        {
            AllCents = facts.AllCents.Concat(extra.AllCents).Distinct().ToList(),
            Text = facts.Text + "\n" + extra.Text,
        };
    }

    private sealed record ProjectBooking(InvoiceBooking Booking, int Project, long AccountId);

    /// <summary>The user's outgoing bookings (not split parents, not transfers between own accounts) without a document, with their project.</summary>
    private static async Task<List<ProjectBooking>> BookingsAsync(SystemDbContextFactory system, string userId, HashSet<int> projects, CancellationToken ct)
    {
        await using var db = await system.CreateDbContextAsync(ct);
        var resolver = await BookingProjects.LoadAsync(db, userId, ct);
        var byAccount = await db.ProjectAccountAssignments.AsNoTracking().Where(a => a.Project.OwnerUserId == userId)
            .Select(a => a.AccountId).Distinct().ToDictionaryAsync(a => a, a => resolver.ProjectsOf(a), ct);
        var accounts = byAccount.Where(kv => kv.Value.Any(projects.Contains)).Select(kv => kv.Key).ToList();
        var withDocument = db.TransactionDocuments.Select(d => d.TransactionId);
        var rows = await db.Transactions.AsNoTracking()
            .Where(t => t.OwnerUserId == userId && t.AccountId != null && accounts.Contains(t.AccountId.Value) && t.Amount < 0 && t.Booked
                && t.Splitted != SplitState.Parent && t.TransferPeerId == null && !withDocument.Contains(t.Id))
            .Select(t => new { t.Id, t.Timestamp, t.Amount, t.Name, t.Purpose, t.CounterpartyIban, AccountId = t.AccountId!.Value, t.CategoryId })
            .ToListAsync(ct);
        var result = new List<ProjectBooking>();
        foreach (var t in rows)
        {
            if (resolver.Resolve(t.AccountId, t.CategoryId) is not { } project || !projects.Contains(project)) continue;
            result.Add(new ProjectBooking(new InvoiceBooking(t.Id, DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(t.Timestamp).UtcDateTime),
                -t.Amount, t.Name, t.Purpose, t.CounterpartyIban), project, t.AccountId));
        }
        return result;
    }

    private static async Task<HashSet<string>> LinkedFingerprintsAsync(SystemDbContextFactory system, string userId, CancellationToken ct)
    {
        await using var db = await system.CreateDbContextAsync(ct);
        return (await db.TransactionDocuments.AsNoTracking().Where(d => d.OwnerUserId == userId).Select(d => d.Fingerprint).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
    }

    private static async Task<HashSet<long>> ReceiptBookingsAsync(SystemDbContextFactory system, string userId, CancellationToken ct)
    {
        await using var db = await system.CreateDbContextAsync(ct);
        return (await db.ReceiptInvoices.AsNoTracking().Where(r => r.OwnerUserId == userId && r.TransactionId != null)
            .Select(r => r.TransactionId!.Value).ToListAsync(ct)).ToHashSet();
    }

    /// <summary>Matches each group of documents with the same projects against those projects' bookings.</summary>
    private static void MatchAll(List<Doc> docs, List<ProjectBooking> bookings)
    {
        foreach (var group in docs.GroupBy(d => string.Join(',', d.Projects.Order()), StringComparer.Ordinal))
        {
            var projects = group.First().Projects;
            var list = group.ToList();
            var matches = InvoiceMatcher.Match(
                list.Select(d => new InvoiceCandidate(d.Key, d.Text, d.Fallback)).ToList(),
                bookings.Where(b => projects.Contains(b.Project)).Select(b => b.Booking).ToList());
            for (var i = 0; i < list.Count; i++) list[i].Match = matches[i];
        }
    }

    private static async Task ApplyAsync(RunOptions o, string userId, List<Doc> docs, List<ProjectBooking> bookings, CloudFileService files,
        BookingDocuments documents, Action<string> log, CancellationToken ct)
    {
        var projectOf = bookings.ToDictionary(b => b.Booking.Id, b => b.Project);
        foreach (var d in docs.Where(d => d.Match?.Kind == InvoiceMatchKind.Confident))
        {
            var booking = d.Match!.Hits[0].Booking;
            try
            {
                var file = d.File;
                if (file == null)
                {
                    var date = d.Text.InvoiceDate ?? d.Fallback ?? booking.Date;
                    var folder = await UploadFolderAsync(o, userId, files, projectOf[booking.Id], date, ct);
                    if (folder == null) { d.Outcome = "no upload folder for the project"; continue; }
                    var stored = await UploadAsync(userId, files, folder, date, InvoiceMatcher.VendorName(booking.Name), d.Text.InvoiceNumber, await File.ReadAllBytesAsync(d.CachedContent!, ct), ct);
                    if (stored == null) { d.Outcome = "upload failed: no free name"; continue; }
                    file = stored;
                    log($"uploaded {d.Key}");
                }
                var n = await documents.LinkAsync(userId, [booking.Id], file.LibraryId, file.Path, ct);
                d.Outcome = n > 0 ? "linked" : "booking had it already";
                if (d.File == null) d.Outcome += " (uploaded " + file.Path + ")";
            }
            catch (Exception e) when (e is CloudException or AccessDeniedException or HttpRequestException)
            {
                d.Outcome = "failed: " + e.Message;
                log($"failed {d.Key}: {e.Message}");
            }
        }
    }

    /// <summary>The folder a mail invoice of the project's booking goes to: "UPLOAD/YYYY", or the existing year folder of --upload-existing.</summary>
    private static async Task<Place?> UploadFolderAsync(RunOptions o, string userId, CloudFileService files, int project, DateOnly date, CancellationToken ct)
    {
        var year = date.Year.ToString(CultureInfo.InvariantCulture);
        if (o.Uploads.TryGetValue(project, out var root))
            return new Place(root.LibraryId, CloudFileService.NormalizePath(root.Path + "/" + year));
        // an existing year folder: its parent is the root, the year folder the subfolder
        if (!o.UploadsIfExisting.TryGetValue(project, out var template)) return null;
        var path = CloudFileService.NormalizePath(template.Path.Replace("{yyyy}", year, StringComparison.Ordinal));
        var parent = CloudFileService.NormalizePath(Path.GetDirectoryName(path)?.Replace('\\', '/'));
        var exists = (await files.ListFolderAsync(userId, template.LibraryId, parent, ct)).Any(e => e.IsDir && e.Name == Path.GetFileName(path));
        return exists ? new Place(template.LibraryId, path) : null;
    }

    /// <summary>Uploads under the invoice's name, with " (2)", " (3)" … when that name is taken; null when no name was free.</summary>
    private static async Task<Place?> UploadAsync(string userId, CloudFileService files, Place folder, DateOnly date, string vendor, string? number, byte[] content, CancellationToken ct)
    {
        var name = InvoiceMatcher.FileName(date, vendor, number);
        for (var i = 1; i <= 9; i++)
        {
            var candidate = i == 1 ? name : Path.GetFileNameWithoutExtension(name) + $" ({i}).pdf";
            var parent = CloudFileService.NormalizePath(Path.GetDirectoryName(folder.Path)?.Replace('\\', '/'));
            if (await files.UploadNewFileAsync(userId, folder.LibraryId, parent, Path.GetFileName(folder.Path), candidate, content, ct))
                return new Place(folder.LibraryId, folder.Path + "/" + candidate);
        }
        return null;
    }

    private static readonly JsonSerializerOptions ReportJson = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static async Task WriteReportsAsync(RunOptions o, List<Doc> docs, List<ProjectBooking> bookings, CancellationToken ct)
    {
        static string Euro(long cents) => (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);
        var rows = docs.Select(d => new
        {
            d.Key,
            d.Source,
            d.Fingerprint,
            Kind = d.Match?.Kind.ToString() ?? "Skipped",
            Reason = d.Match?.Reason ?? d.Outcome,
            d.Outcome,
            InvoiceDate = d.Text.InvoiceDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            d.Text.InvoiceNumber,
            Totals = d.Text.TotalCents.Take(8).Select(Euro),
            Hits = (d.Match?.Hits ?? []).Select(h => new
            {
                h.Booking.Id,
                Date = h.Booking.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Amount = Euro(h.Booking.Cents),
                h.Booking.Name,
                h.Score,
                h.Evidence,
            }),
        }).ToList();
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + (o.Apply ? "-apply" : "-dry");
        await File.WriteAllTextAsync(Path.Combine(o.Out, $"report-{stamp}.json"),
            JsonSerializer.Serialize(rows, ReportJson), ct);

        // the review list: ambiguous ones with their candidates, readable
        var review = new StringBuilder();
        foreach (var r in rows.Where(r => r.Kind == "Ambiguous").OrderBy(r => r.Source, StringComparer.Ordinal).ThenBy(r => r.Key, StringComparer.Ordinal))
        {
            review.AppendLine(CultureInfo.InvariantCulture, $"{r.Key}\t{r.Reason}\tdate {r.InvoiceDate}\tno {r.InvoiceNumber}");
            foreach (var h in r.Hits) review.AppendLine(CultureInfo.InvariantCulture, $"    booking {h.Id}  {h.Date}  {h.Amount}  {h.Name}  score {h.Score} [{string.Join(',', h.Evidence)}]");
        }
        await File.WriteAllTextAsync(Path.Combine(o.Out, $"review-{stamp}.txt"), review.ToString(), ct);

        // counts only, nothing personal
        var summary = new StringBuilder();
        summary.AppendLine(CultureInfo.InvariantCulture, $"{stamp}: {bookings.Count} bookings without a document considered");
        var labels = o.Scans.Select(s => s.Root).Concat(o.Uploads.Values).Select(p => p.LibraryId + ":" + p.Path).Distinct(StringComparer.Ordinal).ToList();
        foreach (var g in rows.GroupBy(r => r.Source, StringComparer.Ordinal))
        {
            var label = g.Key == "mail" ? "mail" : $"root {labels.IndexOf(g.Key) + 1} (scan argument order)";
            summary.AppendLine(CultureInfo.InvariantCulture, $"{label}: {g.Count()} documents");
            foreach (var k in g.GroupBy(r => r.Kind + " / " + r.Reason, StringComparer.Ordinal).OrderBy(k => k.Key, StringComparer.Ordinal)) summary.AppendLine(CultureInfo.InvariantCulture, $"    {k.Key}: {k.Count()}");
            foreach (var k in g.Where(r => r.Outcome != null).GroupBy(r => r.Outcome!.Split(" (")[0], StringComparer.Ordinal)) summary.AppendLine(CultureInfo.InvariantCulture, $"    outcome {k.Key}: {k.Count()}");
        }
        await File.WriteAllTextAsync(Path.Combine(o.Out, $"summary-{stamp}.txt"), summary.ToString(), ct);
    }
}
