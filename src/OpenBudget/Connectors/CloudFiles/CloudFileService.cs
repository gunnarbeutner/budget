using Microsoft.EntityFrameworkCore;
using OpenBudget.Models;
using OpenBudget.Services;

namespace OpenBudget.Connectors.CloudFiles;

public sealed record CloudFileLinkView(
    int Id, string DisplayPath, DateTime? LastCheckedAt, DateTime? LastImportedAt,
    DateTime? RemoteModifiedAt, string? LastError);

/// <summary>Whether the signed-in user can use Seafile: the server has Seafile, and the user is mapped to a Seafile account.</summary>
public sealed record CloudFilesStatus(bool ServerConfigured, string? Account)
{
    public bool Available => ServerConfigured && Account != null;
}

/// <summary>A folder to list in the picker: the libraries (<see cref="Root"/>) or a folder in a library.</summary>
public sealed record CloudFolder(string? RepoId, string Path = "/")
{
    public static readonly CloudFolder Root = new(RepoId: null);
}

/// <summary>An entry of the picker: a library or folder (to open) or a file (to pick).</summary>
public sealed record CloudItem(string RepoId, string Path, string Name, bool IsFolder, long? Size, DateTime? LastModifiedUtc, string? SharedBy);

/// <summary>A file chosen in the picker: its library and path there, and "Library/folder/file" to show.</summary>
public sealed record SeafilePick(string RepoId, string Path, string DisplayPath);

/// <summary>A choice of file types the picker offers, by label and file-name filter.</summary>
public sealed record SeafileFileKind(string Label, Func<string, bool> IsWanted);

/// <summary>
/// Files on Seafile, read server-side with OpenBudget's one service account, which users share their libraries with
/// read-only: browsing and searching those libraries, reading files (booking documents and invoices), and the linked
/// Portfolio Performance files that are imported whenever they change (<see cref="ICloudFileReader"/>). A user only sees and
/// reads libraries owned by their mapped Seafile account (<see cref="SeafileOptions.Accounts"/>), never another user's;
/// every entry point takes the acting user id and only reads or writes that user's links.
/// </summary>
public sealed class CloudFileService : ICloudFileReader
{
    public const string PortfolioExtension = ".portfolio";

    /// <summary>
    /// Copies Portfolio Performance writes next to a file ("X.autosave.portfolio", "X.backup.portfolio",
    /// "X.backup-after-open.portfolio" and other "X.backup-….portfolio" variants); the picker leaves them out.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex PortfolioCopy = new(
        @"\.(autosave|backup(-[a-z0-9-]+)?)\.portfolio$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant
            | System.Text.RegularExpressions.RegexOptions.ExplicitCapture,
        TimeSpan.FromSeconds(1));

    /// <summary>Whether <paramref name="name"/> is a Portfolio Performance file worth linking (not one of its automatic copies).</summary>
    public static bool IsPortfolioFile(string name) =>
        name.EndsWith(PortfolioExtension, StringComparison.OrdinalIgnoreCase) && !PortfolioCopy.IsMatch(name);

    private readonly SystemDbContextFactory _system;
    private readonly ISeafileApi _api;
    private readonly SeafileOptions _options;
    private readonly TimeProvider _clock;
    private readonly ChangeNotificationService _notifier;

    public CloudFileService(SystemDbContextFactory system, ISeafileApi api, SeafileOptions options, TimeProvider clock, ChangeNotificationService notifier)
    {
        _system = system;
        _api = api;
        _options = options;
        _clock = clock;
        _notifier = notifier;
    }

    /// <summary>Whether Seafile is configured on the server; otherwise the feature is hidden.</summary>
    public bool IsEnabled => _api.IsConfigured;

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    /// <summary>The Seafile account the user's libraries belong to, or null when the user is not mapped.</summary>
    public async Task<string?> AccountForAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        var name = await db.Users.Where(u => u.Id == userId).Select(u => u.UserName).FirstOrDefaultAsync(ct);
        return name != null && _options.Accounts.TryGetValue(name, out var account) ? account : null;
    }

    public async Task<CloudFilesStatus> GetStatusAsync(string userId, CancellationToken ct = default) =>
        new(IsEnabled, IsEnabled ? await AccountForAsync(userId, ct) : null);

    private async Task<string> RequireAccountAsync(string userId, CancellationToken ct)
    {
        if (!IsEnabled) throw new InvalidOperationException("Seafile is not configured.");
        return await AccountForAsync(userId, ct)
            ?? throw new CloudException("No Seafile account is set up for you on this server; ask the administrator.");
    }

    /// <summary>Throws unless the library exists, is shared with the service account and belongs to the user's account.</summary>
    private async Task<SeafileRepo> RequireRepoAsync(string userId, string repoId, CancellationToken ct)
    {
        var account = await RequireAccountAsync(userId, ct);
        var repo = await _api.GetRepoAsync(repoId, ct);
        if (repo == null || !repo.IsOwnedBy(account))
            throw new CloudException("The library no longer exists or is no longer shared with OpenBudget.");
        return repo;
    }

    // ---- Picker ----

    /// <summary>The extensions of documents that can be attached to a booking: PDFs, images, office files, e-invoices and mails.</summary>
    public static readonly IReadOnlySet<string> DocumentExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".heic", ".tif", ".tiff",
        ".doc", ".docx", ".odt", ".xls", ".xlsx", ".ods", ".txt", ".csv", ".xml", ".eml", ".msg",
    };

    /// <summary>Whether <paramref name="name"/> is a document that can be attached to a booking (<see cref="DocumentExtensions"/>).</summary>
    public static bool IsDocumentFile(string name) => DocumentExtensions.Contains(Path.GetExtension(name));

    /// <summary>Whether <paramref name="name"/> is a PDF, the documents the picker offers first.</summary>
    public static bool IsPdfFile(string name) => string.Equals(Path.GetExtension(name), ".pdf", StringComparison.OrdinalIgnoreCase);

    /// <summary>The most folders one search walks through, and the most files it returns.</summary>
    public const int SearchFolderLimit = 500;
    public const int SearchResultLimit = 50;

    /// <summary>The libraries of the user's Seafile account that are shared with OpenBudget, by name.</summary>
    public async Task<IReadOnlyList<CloudItem>> ListLibrariesAsync(string userId, CancellationToken ct = default)
    {
        var account = await RequireAccountAsync(userId, ct);
        return (await _api.ListReposAsync(ct))
            .Where(r => r.IsOwnedBy(account))
            .GroupBy(r => r.Id, StringComparer.Ordinal).Select(g => g.First())
            .Select(r => new CloudItem(r.Id, "/", r.Name, true, null, null, r.OwnerName))
            .OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>The libraries of the user's account, or the folders and the files <paramref name="isWanted"/> keeps in a folder, folders first.</summary>
    public async Task<IReadOnlyList<CloudItem>> ListAsync(string userId, CloudFolder folder, Func<string, bool> isWanted, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(isWanted);
        if (folder.RepoId == null) return await ListLibrariesAsync(userId, ct);

        await RequireRepoAsync(userId, folder.RepoId, ct);
        var path = NormalizePath(folder.Path);
        return (await _api.ListDirAsync(folder.RepoId, path, ct))
            .Where(e => e.IsDir || isWanted(e.Name))
            .Select(e => new CloudItem(folder.RepoId, Combine(path, e.Name), e.Name, e.IsDir, e.Size, e.ModifiedUtc, null))
            .OrderByDescending(i => i.IsFolder).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The files <paramref name="isWanted"/> keeps whose name contains every word of <paramref name="query"/>
    /// (case-insensitive), in <paramref name="within"/> and its subfolders, or in all of the user's libraries for
    /// <see cref="CloudFolder.Root"/>; newest first. It walks at most <see cref="SearchFolderLimit"/> folders and returns
    /// at most <see cref="SearchResultLimit"/> files.
    /// </summary>
    public async Task<IReadOnlyList<CloudItem>> SearchAsync(string userId, CloudFolder within, string query, Func<string, bool> isWanted, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(within);
        ArgumentNullException.ThrowIfNull(isWanted);
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return [];
        var pending = new Queue<(string RepoId, string Path)>();
        if (within.RepoId == null)
            foreach (var library in await ListAsync(userId, CloudFolder.Root, isWanted, ct)) pending.Enqueue((library.RepoId, "/"));
        else
        {
            await RequireRepoAsync(userId, within.RepoId, ct);
            pending.Enqueue((within.RepoId, NormalizePath(within.Path)));
        }
        var found = new List<CloudItem>();
        for (var walked = 0; pending.Count > 0 && walked < SearchFolderLimit; walked++)
        {
            var (repoId, path) = pending.Dequeue();
            foreach (var e in await _api.ListDirAsync(repoId, path, ct))
            {
                if (e.IsDir) pending.Enqueue((repoId, Combine(path, e.Name)));
                else if (isWanted(e.Name) && words.All(w => e.Name.Contains(w, StringComparison.CurrentCultureIgnoreCase)))
                    found.Add(new CloudItem(repoId, Combine(path, e.Name), e.Name, false, e.Size, e.ModifiedUtc, null));
            }
        }
        return found.OrderByDescending(i => i.LastModifiedUtc).ThenBy(i => i.Path, StringComparer.CurrentCultureIgnoreCase).Take(SearchResultLimit).ToList();
    }

    /// <summary>The content of a file in one of the user's libraries (up to <see cref="SeafileOptions.MaxDownloadBytes"/>).</summary>
    public async Task<byte[]> ReadFileAsync(string userId, string repoId, string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoId)) throw new ArgumentException("A file is required.", nameof(repoId));
        var normalized = NormalizePath(path);
        if (normalized == "/") throw new ArgumentException("A file is required.", nameof(path));
        await RequireRepoAsync(userId, repoId, ct);
        var detail = await _api.GetFileDetailAsync(repoId, normalized, ct);
        if (detail.Size > _options.MaxDownloadBytes) throw new CloudException("The file is too large to read.");
        return await _api.DownloadAsync(repoId, normalized, _options.MaxDownloadBytes, ct);
    }

    /// <summary>The folders and files directly in a folder of one of the user's libraries; empty when the folder does not exist.</summary>
    public async Task<IReadOnlyList<SeafileDirEntry>> ListFolderAsync(string userId, string repoId, string path, CancellationToken ct = default)
    {
        await RequireRepoAsync(userId, repoId, ct);
        try
        {
            return await _api.ListDirAsync(repoId, NormalizePath(path), ct);
        }
        catch (SeafileNotFoundException)
        {
            return [];
        }
    }

    /// <summary>Whether the folder exists in one of the user's libraries.</summary>
    public async Task<bool> FolderExistsAsync(string userId, string repoId, string path, CancellationToken ct = default)
    {
        await RequireRepoAsync(userId, repoId, ct);
        try
        {
            await _api.ListDirAsync(repoId, NormalizePath(path), ct);
            return true;
        }
        catch (SeafileNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Stores a new file in <paramref name="subfolder"/> (one folder name, created when missing) of the existing folder
    /// <paramref name="root"/> in one of the user's libraries; throws <see cref="CloudException"/> when the root does not
    /// exist, so a mistyped root never turns into new folders. Returns false and stores nothing when a file of that name
    /// exists there: existing files are never replaced.
    /// </summary>
    public async Task<bool> UploadNewFileAsync(string userId, string repoId, string root, string subfolder, string name, byte[] content, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!IsPlainName(name)) throw new ArgumentException("Invalid file name.", nameof(name));
        if (!IsPlainName(subfolder)) throw new ArgumentException("Invalid folder name.", nameof(subfolder));
        if (!await FolderExistsAsync(userId, repoId, root, ct)) throw new CloudException("The folder to upload to does not exist.");
        var dir = Combine(NormalizePath(root), subfolder);
        await _api.CreateDirAsync(repoId, dir, ct);
        if ((await _api.ListDirAsync(repoId, dir, ct)).Any(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))) return false;
        await _api.UploadAsync(repoId, dir, name, content, ct);
        return true;
    }

    private static bool IsPlainName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") && !name.Contains('/', StringComparison.Ordinal) && !name.Contains('\\', StringComparison.Ordinal);

    public static string NormalizePath(string? path)
    {
        var p = "/" + (path ?? "").Replace('\\', '/').Trim('/');
        if (p.Split('/').Any(s => s is "." or "..")) throw new ArgumentException("Invalid path.", nameof(path));
        return p;
    }

    private static string Combine(string folder, string name) => folder == "/" ? "/" + name : folder + "/" + name;

    // ---- Linked Portfolio Performance files ----

    public async Task<List<CloudFileLinkView>> GetLinkedFilesAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        var links = await db.CloudFileLinks.AsNoTracking().Where(f => f.OwnerUserId == userId).OrderBy(f => f.DisplayPath).ToListAsync(ct);
        return links.Select(f => new CloudFileLinkView(f.Id, f.DisplayPath, f.LastCheckedAt, f.LastImportedAt, f.RemoteModifiedAt, f.LastError)).ToList();
    }

    /// <summary>
    /// Links a Portfolio Performance file in one of the user's libraries for server-side reading. Linking the same file again updates its
    /// display path and reads it anew.
    /// </summary>
    public async Task<int> LinkFileAsync(string userId, string repoId, string path, string displayPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoId) || string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A file is required.", nameof(path));
        var normalized = NormalizePath(path);
        if (normalized == "/") throw new ArgumentException("A file is required.", nameof(path));
        await RequireRepoAsync(userId, repoId, ct);
        var detail = await _api.GetFileDetailAsync(repoId, normalized, ct);

        await using var db = await _system.CreateDbContextAsync(ct);
        var link = await db.CloudFileLinks.FirstOrDefaultAsync(f => f.OwnerUserId == userId && f.RepoId == repoId && f.Path == normalized, ct);
        if (link == null)
        {
            link = new CloudFileLink { OwnerUserId = userId, RepoId = repoId, Path = normalized, CreatedAt = Now };
            db.CloudFileLinks.Add(link);
        }
        link.DisplayPath = Truncate(string.IsNullOrWhiteSpace(displayPath) ? detail.Name : displayPath.Trim(), 1000)!;
        link.LastCTag = null;
        link.LastETag = null;
        link.LastError = null;
        link.LastCheckedAt = null;
        await db.SaveChangesAsync(ct);
        Changed(userId);
        return link.Id;
    }

    public async Task<bool> UnlinkFileAsync(string userId, int linkId, CancellationToken ct = default)
    {
        await using var db = await _system.CreateDbContextAsync(ct);
        var link = await db.CloudFileLinks.FirstOrDefaultAsync(f => f.Id == linkId && f.OwnerUserId == userId, ct);
        if (link == null) return false;
        db.CloudFileLinks.Remove(link);
        await db.SaveChangesAsync(ct);
        Changed(userId);
        return true;
    }

    // ---- ICloudFileReader ----

    public async Task<CloudFileMetadata> GetMetadataAsync(string userId, int linkId, CancellationToken ct)
    {
        var link = await FindLinkAsync(userId, linkId, ct);
        await RequireRepoAsync(userId, link.RepoId, ct);
        return ToMetadata(await _api.GetFileDetailAsync(link.RepoId, link.Path, ct));
    }

    public async Task<CloudFileContent> ReadAsync(string userId, int linkId, string? knownContentTag, CancellationToken ct)
    {
        var link = await FindLinkAsync(userId, linkId, ct);
        await RequireRepoAsync(userId, link.RepoId, ct);
        var metadata = ToMetadata(await _api.GetFileDetailAsync(link.RepoId, link.Path, ct));
        if (knownContentTag != null && metadata.ContentTag == knownContentTag)
            return new CloudFileContent(metadata, null);
        if (metadata.Size > _options.MaxDownloadBytes)
            throw new CloudException("The file is too large to read.");
        return new CloudFileContent(metadata, await _api.DownloadAsync(link.RepoId, link.Path, _options.MaxDownloadBytes, ct));
    }

    private static CloudFileMetadata ToMetadata(SeafileFileDetail d) =>
        new(d.Name, d.ModifiedUtc is { } m ? m.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) : null, d.Id, d.ModifiedUtc, d.Size);

    private async Task<CloudFileLink> FindLinkAsync(string userId, int linkId, CancellationToken ct)
    {
        if (!IsEnabled) throw new InvalidOperationException("Seafile is not configured.");
        await using var db = await _system.CreateDbContextAsync(ct);
        return await db.CloudFileLinks.AsNoTracking().FirstOrDefaultAsync(f => f.Id == linkId && f.OwnerUserId == userId, ct)
            ?? throw new KeyNotFoundException("Unknown linked file.");
    }

    private void Changed(string userId) => _notifier.Publish(new DataChange(DataArea.CloudFiles, UserId: userId));

    private static string? Truncate(string? value, int max) => value == null || value.Length <= max ? value : value[..max];
}
