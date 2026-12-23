using System.Security.Cryptography;
using System.Text;
using MatPaper.Configuration;
using MatPaper.Data;
using MatPaper.Services.Barcodes;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services;

/// <summary>A file discovered in a storage location (forward-slash relative path).</summary>
public sealed record StorageEntry(string RelativePath, long Size, DateTime ModifiedUtc);

/// <summary>
/// A document file materialised on local disk for processing (OCR, thumbnails,
/// e-invoice parsing). Temporary copies (pulled from an SMB share) are deleted on dispose.
/// </summary>
public sealed class LocalCopy : IDisposable
{
    internal LocalCopy(string filePath, bool isTemporary)
    {
        FilePath = filePath;
        IsTemporary = isTemporary;
    }

    public string FilePath { get; }
    public bool IsTemporary { get; }

    public void Dispose()
    {
        if (!IsTemporary)
        {
            return;
        }

        try { File.Delete(FilePath); } catch { /* best effort */ }
    }
}

/// <summary>
/// Owns every physical document file operation. Two areas exist:
/// <list type="bullet">
/// <item><b>Staging</b> (<c>{data}/inbox</c>): where new documents wait while they are in
/// the review inbox. Files are named by token, no template applied.</item>
/// <item><b>Storage locations</b>: local folders or SMB shares. Files are placed using the
/// location's human-readable path template when a document is confirmed/filed.</item>
/// </list>
/// All relative paths use forward slashes and are guaranteed not to escape their root.
/// </summary>
public sealed class DocumentStorageService
{
    // Characters that are unsafe in a path segment on any of our target
    // platforms (build/runtime is Linux, development is Windows). Path
    // separators are handled separately so template separators survive.
    private static readonly char[] InvalidSegmentChars =
    {
        '<', '>', ':', '"', '|', '?', '*'
    };

    private readonly IServiceScopeFactory _scopes;
    private readonly SecretProtector _secrets;
    private readonly OAuthService _oauth;
    private readonly IHttpClientFactory _httpClients;
    private readonly AppConfig _config;

    public DocumentStorageService(IServiceScopeFactory scopes, SecretProtector secrets, AppConfig config, OAuthService oauth, IHttpClientFactory httpClients)
    {
        _config = config;
        _scopes = scopes;
        _secrets = secrets;
        _oauth = oauth;
        _httpClients = httpClients;

        var dataDir = Environment.GetEnvironmentVariable("MATPAPER_DATA") ?? "/data";
        StagingRoot = config.ResolveInboxPath(dataDir);
        TempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(dataDir, "tmp")));
        ThumbnailRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(dataDir, "thumbnails")));
        Directory.CreateDirectory(StagingRoot);
        Directory.CreateDirectory(TempRoot);
        SweepTemp();
    }

    /// <summary>Drops temp copies left behind by a crashed process (older than an hour).</summary>
    private void SweepTemp()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (var file in Directory.EnumerateFiles(TempRoot))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch (IOException) { /* in use: leave it */ }
                catch (UnauthorizedAccessException) { /* leave it */ }
            }
        }
        catch (DirectoryNotFoundException)
        {
            // nothing to sweep
        }
    }

    /// <summary>
    /// Local folder holding files that are in the review inbox and not filed yet
    /// (configurable: env MATPAPER_INBOX or Storage.InboxPath in config/app.json).
    /// </summary>
    public string StagingRoot { get; }

    /// <summary>Scratch folder for temporary local copies of remote (SMB) files.</summary>
    public string TempRoot { get; }

    /// <summary>Folder holding generated thumbnails.</summary>
    public string ThumbnailRoot { get; }

    /// <summary>
    /// True when a local storage location would cover one of MatPaper's own folders. Searching
    /// such a root would turn staging files, temp copies and thumbnails into inbox entries, and
    /// filing into it could overwrite them. <paramref name="conflict"/> names the folder.
    /// </summary>
    public bool OverlapsInternalData(StorageLocation loc, out string conflict)
    {
        ArgumentNullException.ThrowIfNull(loc);
        conflict = string.Empty;

        if (loc.Kind != StorageKind.Local || string.IsNullOrWhiteSpace(loc.RootPath))
        {
            return false;
        }

        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(loc.RootPath));
        }
        catch
        {
            return false;
        }

        foreach (var internalPath in new[] { StagingRoot, TempRoot, ThumbnailRoot })
        {
            if (Covers(root, internalPath) || Covers(internalPath, root))
            {
                conflict = internalPath;
                return true;
            }
        }

        return false;

        static bool Covers(string outer, string inner)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(outer, inner, comparison)
                || inner.StartsWith(outer + Path.DirectorySeparatorChar, comparison);
        }
    }

    // ----- Path template ----------------------------------------------------

    /// <summary>
    /// Resolves the template tokens for the given metadata into a sanitized,
    /// forward-slash relative path (no leading slash, no traversal).
    /// <paramref name="archiveNumber"/> is the number of the paper original: <c>{Asn}</c> becomes the code as the label
    /// writes it (ASN00017, RE00017) and nothing for a document that has none.
    /// </summary>
    public string BuildRelativePath(
        StorageLocation loc,
        string title,
        DateTime date,
        string? correspondentName,
        string? documentTypeName,
        string originalFileName,
        Guid? documentToken = null,
        ArchiveNumber? archiveNumber = null,
        string? recipientName = null)
    {
        ArgumentNullException.ThrowIfNull(loc);

        var extension = Path.GetExtension(originalFileName ?? string.Empty).ToLowerInvariant();

        // Words for a missing value follow the instance language (System, Settings), not the request.
        var german = !string.Equals(_config.Display?.Culture, "en-US", StringComparison.OrdinalIgnoreCase);
        var (noCorrespondent, noType, noTitle) = german ? ("Unsortiert", "Ohne Typ", "Ohne Titel") : ("Unsorted", "Unfiled", "Untitled");
        var noRecipient = german ? "Ohne Empfänger" : "No recipient";

        var titleValue = string.IsNullOrWhiteSpace(title)
            ? Path.GetFileNameWithoutExtension(originalFileName ?? string.Empty)
            : title;

        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["{Recipient}"] = SanitizeTokenValue(string.IsNullOrWhiteSpace(recipientName) ? noRecipient : recipientName),
            ["{Correspondent}"] = SanitizeTokenValue(string.IsNullOrWhiteSpace(correspondentName) ? noCorrespondent : correspondentName),
            ["{Year}"] = date.ToString("yyyy"),
            ["{Month}"] = date.ToString("MM"),
            ["{DocumentType}"] = SanitizeTokenValue(string.IsNullOrWhiteSpace(documentTypeName) ? noType : documentTypeName),
            ["{Date}"] = date.ToString("yyyy-MM-dd"),
            ["{Title}"] = SanitizeTokenValue(string.IsNullOrWhiteSpace(titleValue) ? noTitle : titleValue),
            // Keep the leading dot; only strip separators/invalid chars.
            ["{Ext}"] = SanitizeTokenValue(extension),
            ["{Asn}"] = archiveNumber is { } number ? SanitizeTokenValue(_config.ResolveBarcodeOptions().AsnText(number.Prefix, number.Number)) : string.Empty
        };

        // The document's own id: {Id} is its first 8 hex digits, {Token} the whole thing.
        if (documentToken is Guid id)
        {
            tokens["{Id}"] = ShortId(id);
            tokens["{Token}"] = id.ToString("N");
        }

        var template = string.IsNullOrWhiteSpace(loc.PathTemplate)
            ? "{Title}{Ext}"
            : loc.PathTemplate;

        foreach (var token in tokens)
        {
            template = template.Replace(token.Key, token.Value, StringComparison.OrdinalIgnoreCase);
        }

        var rawSegments = template.Split('/', '\\');
        var segments = new List<string>(rawSegments.Length);
        foreach (var raw in rawSegments)
        {
            var segment = SanitizeSegment(raw);
            if (segment.Length > 0)
            {
                segments.Add(segment);
            }
        }

        if (segments.Count == 0)
        {
            segments.Add(SanitizeSegment($"{noTitle}{extension}"));
        }

        // The switch of the location: the id goes in front of the extension unless the template already has it.
        if (loc.IdInFileName && documentToken is Guid withId
            && !loc.PathTemplate.Contains("{Id}", StringComparison.OrdinalIgnoreCase)
            && !loc.PathTemplate.Contains("{Token}", StringComparison.OrdinalIgnoreCase))
        {
            var last = segments[^1];
            var ext = Path.GetExtension(last);
            segments[^1] = Path.GetFileNameWithoutExtension(last) + " [" + ShortId(withId) + "]" + ext;
        }

        return string.Join('/', segments);
    }

    /// <summary>The first 8 hex digits of a document token: short enough for a file name, still unique in practice.</summary>
    public static string ShortId(Guid token) => token.ToString("N")[..8];

    private static readonly System.Text.RegularExpressions.Regex IdInName =
        new(@"\[([0-9a-f]{8})\](?=\.[^.\\/]*$|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The short id found in a file name like <c>Name [a1b2c3d4].pdf</c>, or null.</summary>
    public static string? ShortIdFromName(string relativePath)
    {
        var match = IdInName.Match(Path.GetFileName(relativePath));
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    // ----- Staging (review inbox) -------------------------------------------

    /// <summary>Writes a new inbox file as <c>{token}{ext}</c> into the staging root. Returns the relative name.</summary>
    public async Task<string> StageNewAsync(Guid token, string originalFileName, Stream content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);

        var extension = SanitizeTokenValue(Path.GetExtension(originalFileName ?? string.Empty).ToLowerInvariant());
        var relative = token.ToString("N") + extension;
        var absolute = Path.Combine(StagingRoot, relative);

        await using (var file = new FileStream(absolute, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            await content.CopyToAsync(file, ct).ConfigureAwait(false);
        }

        return relative;
    }

    public string GetStagedAbsolutePath(string relativePath)
        => LocalBackend.ResolveWithinRoot(StagingRoot, relativePath);

    public bool StagedExists(string relativePath)
        => File.Exists(GetStagedAbsolutePath(relativePath));

    /// <summary>Removes a staged file (inbox documents that get deleted never reach a storage location). Best effort.</summary>
    public bool TryDeleteStaged(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return false;
        }

        try
        {
            var absolute = GetStagedAbsolutePath(relativePath);
            foreach (var suffix in CompanionSuffixes)
            {
                var companion = GetStagedAbsolutePath(relativePath + suffix);
                if (File.Exists(companion))
                {
                    File.Delete(companion);
                }
            }

            if (File.Exists(absolute))
            {
                File.Delete(absolute);
                return true;
            }
        }
        catch (IOException)
        {
            // best effort
        }
        catch (UnauthorizedAccessException)
        {
            // best effort
        }
        catch (InvalidOperationException)
        {
            // path escaped the root: never touch anything outside the staging area
        }

        return false;
    }

    /// <summary>
    /// Moves a staged file into <paramref name="target"/> at the desired template path
    /// (unique-suffixed on collision) and returns the actual relative path in the location.
    /// </summary>
    public async Task<string> FileFromStagingAsync(
        string stagedRelativePath, StorageLocation target, string desiredRelativePath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);

        var source = GetStagedAbsolutePath(stagedRelativePath);
        if (!File.Exists(source))
        {
            throw new FileNotFoundException("The staged file is missing.", source);
        }

        var backend = await GetBackendAsync(target, ct).ConfigureAwait(false);
        string actual;
        if (backend is LocalBackend local)
        {
            actual = local.MoveIn(source, desiredRelativePath);
        }
        else
        {
            await using (var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            {
                actual = await backend.SaveNewAsync(desiredRelativePath, stream, ct).ConfigureAwait(false);
            }

            File.Delete(source);
        }

        foreach (var suffix in CompanionSuffixes)
        {
            var companion = source + suffix;
            if (!File.Exists(companion))
            {
                continue;
            }

            try
            {
                if (backend is LocalBackend localBackend)
                {
                    localBackend.MoveIn(companion, actual + suffix);
                }
                else
                {
                    await using var stream = new FileStream(companion, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    await backend.SaveNewAsync(actual + suffix, stream, ct).ConfigureAwait(false);
                    stream.Close();
                    File.Delete(companion);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // best effort
            }
        }

        return actual;
    }

    // ----- Companion files ---------------------------------------------------
    //
    // A document can have files that belong to it and live next to it, named after it:
    //   {file}.xml            the original e-invoice an imported XRechnung was rendered from
    //   {file}.matpaper.json  the document's metadata (when the location writes them)
    // Whatever moves, relocates, files or deletes the document takes them along; they are best
    // effort and never make the operation on the main file fail.

    public const string XmlCompanion = ".xml";
    public const string MetadataCompanion = ".matpaper.json";
    private static readonly string[] CompanionSuffixes = { XmlCompanion, MetadataCompanion };

    private async Task MoveCompanionsAsync(IStorageBackend backend, string from, string to, CancellationToken ct)
    {
        foreach (var suffix in CompanionSuffixes)
        {
            try
            {
                if (await backend.ExistsAsync(from + suffix, ct).ConfigureAwait(false))
                {
                    await backend.MoveAsync(from + suffix, to + suffix, cleanupEmptyDirectories: false, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // a companion that cannot follow is not worth failing the move
            }
        }
    }

    /// <summary>Writes (or replaces) <c>{relativePath}{suffix}</c> in a storage location.</summary>
    public async Task WriteCompanionAsync(StorageLocation loc, string relativePath, string suffix, byte[] content, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loc);
        var backend = await GetBackendAsync(loc, ct).ConfigureAwait(false);
        var path = relativePath + suffix;
        if (await backend.ExistsAsync(path, ct).ConfigureAwait(false))
        {
            await backend.DeleteAsync(path, cleanupEmptyDirectories: false, ct).ConfigureAwait(false);
        }

        using var stream = new MemoryStream(content);
        await backend.SaveNewAsync(path, stream, ct).ConfigureAwait(false);
    }

    /// <summary>Reads <c>{relativePath}{suffix}</c> from a storage location; null when there is none.</summary>
    public async Task<byte[]?> ReadCompanionAsync(StorageLocation loc, string relativePath, string suffix, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loc);
        var backend = await GetBackendAsync(loc, ct).ConfigureAwait(false);
        var path = relativePath + suffix;
        if (!await backend.ExistsAsync(path, ct).ConfigureAwait(false))
        {
            return null;
        }

        await using var stream = await backend.OpenReadAsync(path, ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    /// <summary>Writes (or replaces) a companion of a file in the inbox staging area.</summary>
    public async Task StageCompanionAsync(string stagedRelativePath, string suffix, byte[] content, CancellationToken ct = default)
    {
        var absolute = GetStagedAbsolutePath(stagedRelativePath + suffix);
        await File.WriteAllBytesAsync(absolute, content, ct).ConfigureAwait(false);
    }

    /// <summary>Reads a companion of a staged file; null when there is none.</summary>
    public async Task<byte[]?> ReadStagedCompanionAsync(string stagedRelativePath, string suffix, CancellationToken ct = default)
    {
        var absolute = GetStagedAbsolutePath(stagedRelativePath + suffix);
        return File.Exists(absolute) ? await File.ReadAllBytesAsync(absolute, ct).ConfigureAwait(false) : null;
    }

    // ----- Storage location operations --------------------------------------

    /// <summary>Writes new content at the desired path (unique-suffixing on collision). Returns the actual relative path.</summary>
    public async Task<string> SaveNewAsync(StorageLocation loc, string desiredRelativePath, Stream content, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loc);
        ArgumentNullException.ThrowIfNull(content);
        var backend = await GetBackendAsync(loc, ct).ConfigureAwait(false);
        return await backend.SaveNewAsync(desiredRelativePath, content, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Moves a file within one location, unique-suffixing on collision. Folders left empty by
    /// the move are removed unless <paramref name="cleanupEmptyDirectories"/> is false — which
    /// callers use for files that were found in place, so MatPaper never prunes a folder tree
    /// the user built themselves.
    /// </summary>
    public async Task<string> MoveAsync(
        StorageLocation loc,
        string currentRelativePath,
        string desiredRelativePath,
        CancellationToken ct = default,
        bool cleanupEmptyDirectories = true)
    {
        ArgumentNullException.ThrowIfNull(loc);
        if (string.Equals(currentRelativePath, desiredRelativePath, StringComparison.Ordinal))
        {
            return currentRelativePath;
        }

        var backend = await GetBackendAsync(loc, ct).ConfigureAwait(false);
        var actual = await backend.MoveAsync(currentRelativePath, desiredRelativePath, cleanupEmptyDirectories, ct).ConfigureAwait(false);
        if (!string.Equals(actual, currentRelativePath, StringComparison.Ordinal))
        {
            await MoveCompanionsAsync(backend, currentRelativePath, actual, ct).ConfigureAwait(false);
        }

        return actual;
    }

    /// <summary>Moves a file between two locations (any kinds): copy, then delete the source.</summary>
    public async Task<string> RelocateAsync(
        StorageLocation fromLoc, string fromRelativePath,
        StorageLocation toLoc, string desiredRelativePath,
        CancellationToken ct = default,
        bool cleanupEmptyDirectories = true)
    {
        ArgumentNullException.ThrowIfNull(fromLoc);
        ArgumentNullException.ThrowIfNull(toLoc);

        if (fromLoc.Id == toLoc.Id)
        {
            return await MoveAsync(fromLoc, fromRelativePath, desiredRelativePath, ct, cleanupEmptyDirectories).ConfigureAwait(false);
        }

        var from = await GetBackendAsync(fromLoc, ct).ConfigureAwait(false);
        var to = await GetBackendAsync(toLoc, ct).ConfigureAwait(false);

        string actual;
        await using (var source = await from.OpenReadAsync(fromRelativePath, ct).ConfigureAwait(false))
        {
            actual = await to.SaveNewAsync(desiredRelativePath, source, ct).ConfigureAwait(false);
        }

        await from.DeleteAsync(fromRelativePath, cleanupEmptyDirectories, ct).ConfigureAwait(false);

        foreach (var suffix in CompanionSuffixes)
        {
            try
            {
                if (!await from.ExistsAsync(fromRelativePath + suffix, ct).ConfigureAwait(false))
                {
                    continue;
                }

                await using (var companion = await from.OpenReadAsync(fromRelativePath + suffix, ct).ConfigureAwait(false))
                {
                    await to.SaveNewAsync(actual + suffix, companion, ct).ConfigureAwait(false);
                }

                await from.DeleteAsync(fromRelativePath + suffix, cleanupEmptyDirectories: false, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // best effort
            }
        }

        return actual;
    }

    public async Task<bool> ExistsAsync(StorageLocation loc, string relativePath, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loc);
        var backend = await GetBackendAsync(loc, ct).ConfigureAwait(false);
        return await backend.ExistsAsync(relativePath, ct).ConfigureAwait(false);
    }

    /// <summary>Opens a seekable read stream. Throws <see cref="FileNotFoundException"/> when missing.</summary>
    public async Task<Stream> OpenReadAsync(StorageLocation loc, string relativePath, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loc);
        var backend = await GetBackendAsync(loc, ct).ConfigureAwait(false);
        return await backend.OpenReadAsync(relativePath, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(
        StorageLocation loc,
        string relativePath,
        CancellationToken ct = default,
        bool cleanupEmptyDirectories = true)
    {
        ArgumentNullException.ThrowIfNull(loc);
        var backend = await GetBackendAsync(loc, ct).ConfigureAwait(false);
        await backend.DeleteAsync(relativePath, cleanupEmptyDirectories, ct).ConfigureAwait(false);

        foreach (var suffix in CompanionSuffixes)
        {
            try
            {
                if (await backend.ExistsAsync(relativePath + suffix, ct).ConfigureAwait(false))
                {
                    await backend.DeleteAsync(relativePath + suffix, cleanupEmptyDirectories, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // best effort
            }
        }
    }

    /// <summary>Lists every file under the location root. Throws <see cref="DirectoryNotFoundException"/> when the root is missing.</summary>
    public async Task<IReadOnlyList<StorageEntry>> ListFilesAsync(StorageLocation loc, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loc);
        var backend = await GetBackendAsync(loc, ct).ConfigureAwait(false);
        return await backend.ListFilesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Subfolder names of <paramref name="relativeDir"/> within <paramref name="loc"/>, sorted, for
    /// the folder picker. Pass a location without a base path to browse from the connection's root.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListFoldersAsync(StorageLocation loc, string? relativeDir, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loc);

        var dir = (relativeDir ?? string.Empty).Replace('\\', '/').Trim('/');
        if (dir.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(s => s is "." or ".."))
        {
            throw new InvalidOperationException("The folder path must not contain '.' or '..'.");
        }

        var backend = await GetBackendAsync(loc, ct).ConfigureAwait(false);
        var names = await backend.ListFoldersAsync(dir, ct).ConfigureAwait(false);
        return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// SHA-256 for many files of one location in a single batch (remote backends reuse one
    /// connection for the whole run). Unreadable files are omitted from the result.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> ComputeHashesAsync(
        StorageLocation loc, IReadOnlyCollection<string> relativePaths, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loc);

        if (relativePaths is null || relativePaths.Count == 0)
        {
            return new Dictionary<string, string>();
        }

        var backend = await GetBackendAsync(loc, ct).ConfigureAwait(false);
        return await backend.ComputeHashesAsync(relativePaths, ct).ConfigureAwait(false);
    }

    internal static string HashOf(Stream stream)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    /// <summary>Verifies the location is reachable/writable (creates the SMB base folder if missing). Throws with a readable message.</summary>
    public async Task TestAsync(StorageLocation loc, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loc);
        var backend = await GetBackendAsync(loc, ct).ConfigureAwait(false);
        await backend.TestAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Absolute path for local locations; null for remote ones.</summary>
    public string? TryGetLocalPath(StorageLocation loc, string relativePath)
    {
        ArgumentNullException.ThrowIfNull(loc);
        return loc.Kind == StorageKind.Local && !string.IsNullOrWhiteSpace(loc.RootPath)
            ? LocalBackend.ResolveWithinRoot(LocalBackend.RootFullPath(loc), relativePath)
            : null;
    }

    // ----- Document-level helpers -------------------------------------------

    /// <summary>Absolute path when the file is on local disk (staged or local location); null for SMB.</summary>
    public string? TryGetDocumentLocalPath(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (string.IsNullOrEmpty(document.RelativePath))
        {
            return null;
        }

        if (document.IsStaged)
        {
            return GetStagedAbsolutePath(document.RelativePath);
        }

        return document.StorageLocation is { } loc ? TryGetLocalPath(loc, document.RelativePath) : null;
    }

    public async Task<bool> DocumentExistsAsync(Document document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (string.IsNullOrEmpty(document.RelativePath))
        {
            return false;
        }

        if (document.IsStaged)
        {
            return StagedExists(document.RelativePath);
        }

        return document.StorageLocation is { } loc
            && await ExistsAsync(loc, document.RelativePath, ct).ConfigureAwait(false);
    }

    /// <summary>Opens the document's file for reading wherever it lives (requires <c>StorageLocation</c> loaded for filed documents).</summary>
    public async Task<Stream> OpenDocumentReadAsync(Document document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);

        var local = TryGetDocumentLocalPath(document);
        if (local is not null)
        {
            if (!File.Exists(local))
            {
                throw new FileNotFoundException("The document file is missing.", local);
            }

            return new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        }

        if (document.StorageLocation is null)
        {
            throw new FileNotFoundException("The document has no storage location.");
        }

        return await OpenReadAsync(document.StorageLocation, document.RelativePath, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns a local file path for processing: the real path for staged/local files, a
    /// temporary download for SMB files (deleted when the returned handle is disposed).
    /// </summary>
    public async Task<LocalCopy> GetLocalCopyAsync(Document document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);

        var local = TryGetDocumentLocalPath(document);
        if (local is not null)
        {
            if (!File.Exists(local))
            {
                throw new FileNotFoundException("The document file is missing.", local);
            }

            return new LocalCopy(local, isTemporary: false);
        }

        if (document.StorageLocation is null)
        {
            throw new FileNotFoundException("The document has no storage location.");
        }

        var extension = SanitizeTokenValue(Path.GetExtension(document.OriginalFileName ?? string.Empty).ToLowerInvariant());
        var temp = Path.Combine(TempRoot, $"{document.Token:N}-{Guid.NewGuid():N}{extension}");

        try
        {
            await using var source = await OpenReadAsync(document.StorageLocation, document.RelativePath, ct).ConfigureAwait(false);
            await using var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await source.CopyToAsync(target, ct).ConfigureAwait(false);
        }
        catch
        {
            // A half-written copy must not survive: nothing else would ever delete it.
            try { File.Delete(temp); } catch { /* best effort */ }
            throw;
        }

        return new LocalCopy(temp, isTemporary: true);
    }

    // ----- Backends ---------------------------------------------------------

    private async Task<IStorageBackend> GetBackendAsync(StorageLocation loc, CancellationToken ct)
    {
        switch (loc.Kind)
        {
            case StorageKind.Smb:
            {
                var (connection, basePath) = await ResolveSmbConnectionAsync(loc, ct).ConfigureAwait(false);
                return new SmbBackend(connection, basePath);
            }

            case StorageKind.Cloud:
                return await GetCloudBackendAsync(loc, ct).ConfigureAwait(false);

            default:
                return new LocalBackend(LocalBackend.RootFullPath(loc));
        }
    }

    /// <summary>
    /// Builds a cloud backend (Google Drive today, OneDrive later) from the location's
    /// <see cref="Connection"/>: an OAuth access token drives the REST calls, and the location's
    /// <see cref="StorageLocation.BasePath"/> is the folder within the drive that acts as its root.
    /// </summary>
    private async Task<IStorageBackend> GetCloudBackendAsync(StorageLocation loc, CancellationToken ct)
    {
        var connection = loc.Connection;
        if (connection is null && loc.ConnectionId is long connectionId)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            connection = await db.Connections
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == connectionId && c.UpdateState != UpdateState.Deleted, ct)
                .ConfigureAwait(false);
        }

        if (connection is null)
        {
            throw new InvalidOperationException($"Storage location '{loc.Name}' has no cloud connection.");
        }

        switch (connection.Kind)
        {
            case ConnectionKind.GoogleDrive:
            {
                var accessToken = await _oauth.GetAccessTokenAsync(connection, ct).ConfigureAwait(false);
                var endpoint = TaskSettingsJson.Read<GoogleDriveEndpoint>(connection.SettingsJson);
                var http = _httpClients.CreateClient();
                http.Timeout = TimeSpan.FromMinutes(5);
                return new GoogleDriveBackend(http, accessToken, endpoint.RootFolderId, loc.BasePath);
            }

            case ConnectionKind.OneDrive:
            {
                var accessToken = await _oauth.GetAccessTokenAsync(connection, ct).ConfigureAwait(false);
                var endpoint = TaskSettingsJson.Read<OneDriveEndpoint>(connection.SettingsJson);
                var http = _httpClients.CreateClient();
                http.Timeout = TimeSpan.FromMinutes(5);
                return new OneDriveBackend(http, accessToken, endpoint.DriveId, endpoint.RootItemId, loc.BasePath);
            }

            default:
                throw new InvalidOperationException(
                    $"Connection '{connection.Name}' is a {connection.Kind} connection and cannot back a storage location yet.");
        }
    }

    /// <summary>
    /// Builds the SMB connection for a location from its <see cref="Connection"/> (endpoint in
    /// the connection's settings JSON, sign-in in its columns). Returns the connection and the
    /// sub-folder within the share that acts as this location's root.
    /// </summary>
    private async Task<(SmbConnection Connection, string? BasePath)> ResolveSmbConnectionAsync(StorageLocation loc, CancellationToken ct)
    {
        var connection = loc.Connection;
        if (connection is null && loc.ConnectionId is long connectionId)
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            connection = await db.Connections
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == connectionId && c.UpdateState != UpdateState.Deleted, ct)
                .ConfigureAwait(false);
        }

        if (connection is null)
        {
            throw new InvalidOperationException($"Storage location '{loc.Name}' has no SMB connection.");
        }

        var endpoint = TaskSettingsJson.Read<SmbEndpoint>(connection.SettingsJson);
        if (string.IsNullOrWhiteSpace(endpoint.Host) || string.IsNullOrWhiteSpace(endpoint.Share))
        {
            throw new InvalidOperationException($"Connection '{connection.Name}' has no SMB host or share.");
        }

        return (new SmbConnection(
            endpoint.Host.Trim(),
            endpoint.Share.Trim(),
            connection.Domain,
            connection.Username ?? string.Empty,
            _secrets.Unprotect(connection.ProtectedPassword),
            endpoint.Path ?? string.Empty), loc.BasePath);
    }

    // ----- Sanitizing -------------------------------------------------------

    internal static string SanitizeTokenValue(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch == '/' || ch == '\\')
            {
                builder.Append(' ');
                continue;
            }

            if (char.IsControl(ch) || Array.IndexOf(InvalidSegmentChars, ch) >= 0)
            {
                continue;
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    internal static string SanitizeSegment(string segment)
    {
        if (string.IsNullOrEmpty(segment))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(segment.Length);
        var previousWasWhitespace = false;

        foreach (var ch in segment)
        {
            if (ch == '/' || ch == '\\' || char.IsControl(ch) || Array.IndexOf(InvalidSegmentChars, ch) >= 0)
            {
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (previousWasWhitespace)
                {
                    continue;
                }

                builder.Append(' ');
                previousWasWhitespace = true;
                continue;
            }

            builder.Append(ch);
            previousWasWhitespace = false;
        }

        // Trim leading/trailing dots and spaces; guard against reserved names.
        var result = builder.ToString().Trim().Trim('.').Trim();
        return result;
    }
}

/// <summary>Physical file operations for one storage location root.</summary>
internal interface IStorageBackend
{
    Task<string> SaveNewAsync(string desiredRelativePath, Stream content, CancellationToken ct);
    Task<string> MoveAsync(string currentRelativePath, string desiredRelativePath, bool cleanupEmptyDirectories, CancellationToken ct);
    Task<bool> ExistsAsync(string relativePath, CancellationToken ct);
    Task<Stream> OpenReadAsync(string relativePath, CancellationToken ct);
    Task DeleteAsync(string relativePath, bool cleanupEmptyDirectories, CancellationToken ct);
    Task<IReadOnlyList<StorageEntry>> ListFilesAsync(CancellationToken ct);

    /// <summary>Names of the immediate subfolders of <paramref name="relativeDir"/> (one level, for the folder picker).
    /// A folder that does not exist yet yields an empty list.</summary>
    Task<IReadOnlyList<string>> ListFoldersAsync(string relativeDir, CancellationToken ct);

    Task<IReadOnlyDictionary<string, string>> ComputeHashesAsync(IReadOnlyCollection<string> relativePaths, CancellationToken ct);
    Task TestAsync(CancellationToken ct);
}

/// <summary>Local folder backend.</summary>
internal sealed class LocalBackend : IStorageBackend
{
    private readonly string _root;

    public LocalBackend(string rootFullPath)
    {
        _root = rootFullPath;
    }

    public static string RootFullPath(StorageLocation loc)
    {
        if (string.IsNullOrWhiteSpace(loc.RootPath))
        {
            throw new InvalidOperationException($"Storage location '{loc.Name}' has no root path.");
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(loc.RootPath));
    }

    /// <summary>
    /// Safely combines a root with a relative path, rejecting any path that would escape it.
    /// </summary>
    public static string ResolveWithinRoot(string rootFullPath, string relativePath)
    {
        var normalized = (relativePath ?? string.Empty)
            .Replace('\\', '/')
            .TrimStart('/');

        var combined = Path.GetFullPath(Path.Combine(rootFullPath, normalized));

        var rootWithSeparator = rootFullPath + Path.DirectorySeparatorChar;
        if (!combined.Equals(rootFullPath, StringComparison.Ordinal) &&
            !combined.StartsWith(rootWithSeparator, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Resolved path escapes the storage root.");
        }

        return combined;
    }

    public async Task<string> SaveNewAsync(string desiredRelativePath, Stream content, CancellationToken ct)
    {
        var targetAbsolute = ResolveWithinRoot(_root, desiredRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(targetAbsolute)!);

        var uniqueAbsolute = MakeUnique(targetAbsolute);
        await using (var file = new FileStream(uniqueAbsolute, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            await content.CopyToAsync(file, ct).ConfigureAwait(false);
        }

        return ToRelative(_root, uniqueAbsolute);
    }

    /// <summary>Moves a file from anywhere on local disk (e.g. the staging area) into this root.</summary>
    public string MoveIn(string sourceAbsolute, string desiredRelativePath)
    {
        var targetAbsolute = ResolveWithinRoot(_root, desiredRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(targetAbsolute)!);

        var uniqueAbsolute = MakeUnique(targetAbsolute);
        File.Move(sourceAbsolute, uniqueAbsolute);
        return ToRelative(_root, uniqueAbsolute);
    }

    public Task<string> MoveAsync(string currentRelativePath, string desiredRelativePath, bool cleanupEmptyDirectories, CancellationToken ct)
    {
        var sourceAbsolute = ResolveWithinRoot(_root, currentRelativePath);
        var targetAbsolute = ResolveWithinRoot(_root, desiredRelativePath);

        if (string.Equals(sourceAbsolute, targetAbsolute, StringComparison.Ordinal))
        {
            return Task.FromResult(ToRelative(_root, sourceAbsolute));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(targetAbsolute)!);

        var uniqueAbsolute = MakeUnique(targetAbsolute);
        File.Move(sourceAbsolute, uniqueAbsolute);

        if (cleanupEmptyDirectories)
        {
            CleanupEmptyDirectories(_root, Path.GetDirectoryName(sourceAbsolute));
        }

        return Task.FromResult(ToRelative(_root, uniqueAbsolute));
    }

    public Task<bool> ExistsAsync(string relativePath, CancellationToken ct)
        => Task.FromResult(File.Exists(ResolveWithinRoot(_root, relativePath)));

    public Task<Stream> OpenReadAsync(string relativePath, CancellationToken ct)
    {
        var absolute = ResolveWithinRoot(_root, relativePath);
        if (!File.Exists(absolute))
        {
            throw new FileNotFoundException("The document file is missing.", absolute);
        }

        return Task.FromResult<Stream>(new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true));
    }

    public Task DeleteAsync(string relativePath, bool cleanupEmptyDirectories, CancellationToken ct)
    {
        var absolute = ResolveWithinRoot(_root, relativePath);
        if (File.Exists(absolute))
        {
            File.Delete(absolute);
            if (cleanupEmptyDirectories)
            {
                CleanupEmptyDirectories(_root, Path.GetDirectoryName(absolute));
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StorageEntry>> ListFilesAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_root))
        {
            throw new DirectoryNotFoundException($"Folder '{_root}' does not exist.");
        }

        var entries = new List<StorageEntry>();
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(file);
                entries.Add(new StorageEntry(ToRelative(_root, file), info.Length, info.LastWriteTimeUtc));
            }
            catch (IOException)
            {
                // unreadable entry: skip
            }
            catch (UnauthorizedAccessException)
            {
                // unreadable entry: skip
            }
        }

        return Task.FromResult<IReadOnlyList<StorageEntry>>(entries);
    }

    public Task<IReadOnlyList<string>> ListFoldersAsync(string relativeDir, CancellationToken ct)
    {
        var dir = ResolveWithinRoot(_root, relativeDir);
        if (!Directory.Exists(dir))
        {
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        var names = Directory.EnumerateDirectories(dir)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name) && !name.StartsWith('.'))
            .Select(name => name!)
            .ToList();
        return Task.FromResult<IReadOnlyList<string>>(names);
    }

    public Task<IReadOnlyDictionary<string, string>> ComputeHashesAsync(IReadOnlyCollection<string> relativePaths, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(relativePaths.Count, StringComparer.Ordinal);

        foreach (var relativePath in relativePaths)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var stream = new FileStream(ResolveWithinRoot(_root, relativePath), FileMode.Open, FileAccess.Read, FileShare.Read);
                result[relativePath] = DocumentStorageService.HashOf(stream);
            }
            catch (IOException) { /* unreadable: skip */ }
            catch (UnauthorizedAccessException) { /* skip */ }
        }

        return Task.FromResult<IReadOnlyDictionary<string, string>>(result);
    }

    public Task TestAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_root))
        {
            throw new DirectoryNotFoundException($"Folder '{_root}' does not exist inside the container.");
        }

        return Task.CompletedTask;
    }

    private static string ToRelative(string rootFullPath, string absolutePath)
    {
        var relative = Path.GetRelativePath(rootFullPath, absolutePath);
        return relative.Replace('\\', '/');
    }

    private static string MakeUnique(string absolutePath)
    {
        if (!File.Exists(absolutePath))
        {
            return absolutePath;
        }

        var directory = Path.GetDirectoryName(absolutePath)!;
        var name = Path.GetFileNameWithoutExtension(absolutePath);
        var extension = Path.GetExtension(absolutePath);

        for (var counter = 2; ; counter++)
        {
            var candidate = Path.Combine(directory, $"{name} ({counter}){extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static void CleanupEmptyDirectories(string rootFullPath, string? startDirectory)
    {
        var current = startDirectory;

        while (!string.IsNullOrEmpty(current) &&
               !current.Equals(rootFullPath, StringComparison.Ordinal) &&
               current.StartsWith(rootFullPath + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            try
            {
                if (Directory.Exists(current) &&
                    !Directory.EnumerateFileSystemEntries(current).Any())
                {
                    Directory.Delete(current);
                }
                else
                {
                    break;
                }
            }
            catch (IOException)
            {
                break;
            }
            catch (UnauthorizedAccessException)
            {
                break;
            }

            current = Path.GetDirectoryName(current);
        }
    }
}

/// <summary>
/// SMB/CIFS share backend. Each operation opens its own short-lived session (streams
/// returned by <see cref="OpenReadAsync"/> keep theirs open until disposed). The blocking
/// SMBLibrary calls run on the thread pool.
/// </summary>
internal sealed class SmbBackend : IStorageBackend
{
    private readonly SmbConnection _connection;
    private readonly string _base;

    public SmbBackend(SmbConnection connection, string? basePath)
    {
        _connection = connection;
        _base = SmbSession.Norm(basePath);
    }

    public Task<string> SaveNewAsync(string desiredRelativePath, Stream content, CancellationToken ct) => Task.Run(() =>
    {
        using var session = SmbSession.Connect(_connection);
        var target = Full(desiredRelativePath);
        session.EnsureDirectory(DirOf(target));
        target = MakeUnique(session, target);
        session.WriteFile(target, content);
        return ToRelative(target);
    }, ct);

    public Task<string> MoveAsync(string currentRelativePath, string desiredRelativePath, bool cleanupEmptyDirectories, CancellationToken ct) => Task.Run(() =>
    {
        var source = Full(currentRelativePath);
        var target = Full(desiredRelativePath);
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
        {
            return ToRelative(source);
        }

        using var session = SmbSession.Connect(_connection);
        if (!session.FileExists(source))
        {
            throw new FileNotFoundException("The document file is missing on the share.", currentRelativePath);
        }

        session.EnsureDirectory(DirOf(target));
        target = MakeUnique(session, target);
        session.Rename(source, target);
        if (cleanupEmptyDirectories)
        {
            CleanupEmptyDirectories(session, DirOf(source));
        }

        return ToRelative(target);
    }, ct);

    public Task<bool> ExistsAsync(string relativePath, CancellationToken ct) => Task.Run(() =>
    {
        using var session = SmbSession.Connect(_connection);
        return session.FileExists(Full(relativePath));
    }, ct);

    public Task<Stream> OpenReadAsync(string relativePath, CancellationToken ct) => Task.Run<Stream>(() =>
    {
        var session = SmbSession.Connect(_connection);
        try
        {
            return session.OpenRead(Full(relativePath), ownsSession: true);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }, ct);

    public Task DeleteAsync(string relativePath, bool cleanupEmptyDirectories, CancellationToken ct) => Task.Run(() =>
    {
        using var session = SmbSession.Connect(_connection);
        var full = Full(relativePath);
        session.TryDelete(full);
        if (cleanupEmptyDirectories)
        {
            CleanupEmptyDirectories(session, DirOf(full));
        }
    }, ct);

    public Task<IReadOnlyList<StorageEntry>> ListFilesAsync(CancellationToken ct) => Task.Run<IReadOnlyList<StorageEntry>>(() =>
    {
        using var session = SmbSession.Connect(_connection);
        return session.ListEntries(_base, null, recursive: true)
            .Select(e => new StorageEntry(ToRelative(e.Path), e.Size, e.ModifiedUtc))
            .ToList();
    }, ct);

    public Task<IReadOnlyList<string>> ListFoldersAsync(string relativeDir, CancellationToken ct) => Task.Run<IReadOnlyList<string>>(() =>
    {
        using var session = SmbSession.Connect(_connection);
        try
        {
            return session.ListDirectories(Full(relativeDir));
        }
        catch (DirectoryNotFoundException)
        {
            return Array.Empty<string>();
        }
    }, ct);

    /// <summary>One session for the whole batch — a scan must not re-handshake per file.</summary>
    public Task<IReadOnlyDictionary<string, string>> ComputeHashesAsync(IReadOnlyCollection<string> relativePaths, CancellationToken ct)
        => Task.Run<IReadOnlyDictionary<string, string>>(() =>
    {
        var result = new Dictionary<string, string>(relativePaths.Count, StringComparer.Ordinal);

        using var session = SmbSession.Connect(_connection);
        foreach (var relativePath in relativePaths)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var stream = session.OpenRead(Full(relativePath), ownsSession: false);
                result[relativePath] = DocumentStorageService.HashOf(stream);
            }
            catch (IOException) { /* unreadable: skip */ }
        }

        return result;
    }, ct);

    public Task TestAsync(CancellationToken ct) => Task.Run(() =>
    {
        using var session = SmbSession.Connect(_connection);
        if (!string.IsNullOrEmpty(_base) && !session.DirectoryExists(_base))
        {
            session.EnsureDirectory(_base);
            if (!session.DirectoryExists(_base))
            {
                throw new IOException($"Folder '{_base}' does not exist on the share and could not be created.");
            }
        }
    }, ct);

    /// <summary>Share-relative backslash path under the base folder; rejects traversal.</summary>
    private string Full(string relativePath)
    {
        var normalized = (relativePath ?? string.Empty).Replace('\\', '/').Trim('/');
        foreach (var segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "." || segment == "..")
            {
                throw new InvalidOperationException("Resolved path escapes the storage root.");
            }
        }

        normalized = normalized.Replace('/', '\\');
        if (string.IsNullOrEmpty(_base))
        {
            return normalized;
        }

        return normalized.Length == 0 ? _base : _base + "\\" + normalized;
    }

    private string ToRelative(string fullPath)
    {
        var relative = fullPath;
        if (!string.IsNullOrEmpty(_base) && relative.StartsWith(_base + "\\", StringComparison.OrdinalIgnoreCase))
        {
            relative = relative[(_base.Length + 1)..];
        }

        return relative.Replace('\\', '/');
    }

    private static string DirOf(string fullPath)
        => fullPath.Contains('\\') ? fullPath[..fullPath.LastIndexOf('\\')] : string.Empty;

    private static string MakeUnique(SmbSession session, string fullPath)
    {
        if (!session.FileExists(fullPath))
        {
            return fullPath;
        }

        var directory = DirOf(fullPath);
        var fileName = fullPath.Contains('\\') ? fullPath[(fullPath.LastIndexOf('\\') + 1)..] : fullPath;
        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);

        for (var counter = 2; ; counter++)
        {
            var candidateName = $"{name} ({counter}){extension}";
            var candidate = string.IsNullOrEmpty(directory) ? candidateName : directory + "\\" + candidateName;
            if (!session.FileExists(candidate))
            {
                return candidate;
            }
        }
    }

    private void CleanupEmptyDirectories(SmbSession session, string directory)
    {
        var current = directory;
        while (!string.IsNullOrEmpty(current)
               && current.Length > _base.Length
               && current.StartsWith(_base, StringComparison.OrdinalIgnoreCase))
        {
            if (!session.TryRemoveEmptyDirectory(current))
            {
                break;
            }

            current = DirOf(current);
        }
    }
}
