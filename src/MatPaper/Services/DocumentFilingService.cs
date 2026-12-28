using MatPaper.Data;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services;

/// <summary>What confirming a document should do with its file.</summary>
public enum FilingMode
{
    /// <summary>Move the file out of the local staging area into the storage location.</summary>
    FromStaging = 0,

    /// <summary>Leave the file exactly where it is. Used for files a storage search found.</summary>
    KeepInPlace = 1,

    /// <summary>Move the already-stored file to the path the location template produces.</summary>
    RefileByTemplate = 2
}

/// <summary>Outcome of filing a document. <see cref="Error"/> is a user-facing message.</summary>
public sealed record FilingResult(bool Success, string? Error)
{
    public static FilingResult Ok() => new(true, null);

    public static FilingResult Fail(string error) => new(false, error);
}

/// <summary>
/// Confirms a reviewed document: moves the file out of the inbox staging area (or re-files
/// an already stored one) into its storage location using the location's path template,
/// and marks the document as reviewed. Also hosts the tag-sync helper shared by the inbox
/// and the edit page so both apply metadata the same way.
/// </summary>
public sealed class DocumentFilingService(
    AppDbContext db,
    DocumentStorageService storage,
    DocumentSidecarService sidecars,
    Microsoft.Extensions.Localization.IStringLocalizer<SharedResource> l,
    ILogger<DocumentFilingService> logger)
{
    /// <summary>
    /// Confirms the (tracked) <paramref name="document"/> and marks it reviewed.
    /// <list type="bullet">
    /// <item><see cref="FilingMode.FromStaging"/> moves the file out of the staging area into
    /// <paramref name="storageLocationId"/> (falling back to the document target, then the default).</item>
    /// <item><see cref="FilingMode.KeepInPlace"/> touches no file at all — the document is adopted
    /// exactly where it lies.</item>
    /// <item><see cref="FilingMode.RefileByTemplate"/> moves the stored file to the path the
    /// location template produces.</item>
    /// </list>
    /// A staged document is always filed from staging, whatever the mode says. Saves on success.
    /// </summary>
    public async Task<FilingResult> FileAsync(
        Document document,
        long? storageLocationId,
        FilingMode mode,
        long? actingUserId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);

        // Adopting a found file must not consult a storage location at all: resolving one
        // would fall back to the default location and move the file off the user's own tree.
        if (!document.IsStaged && mode == FilingMode.KeepInPlace)
        {
            MarkReviewed(document, actingUserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return FilingResult.Ok();
        }

        var target = await ResolveTargetAsync(storageLocationId ?? document.StorageLocationId, ct).ConfigureAwait(false);
        if (target is null)
        {
            return FilingResult.Fail(l["No storage location is configured. Create one under System → Storage locations first."].Value);
        }

        string? correspondentName = null;
        if (document.CorrespondentId is long correspondentId)
        {
            correspondentName = await db.Correspondents.AsNoTracking()
                .Where(c => c.Id == correspondentId)
                .Select(c => c.Name)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        var recipientName = await RecipientNameAsync(document.RecipientId, ct).ConfigureAwait(false);

        string? documentTypeName = null;
        if (document.DocumentTypeId is long documentTypeId)
        {
            documentTypeName = await db.DocumentTypes.AsNoTracking()
                .Where(t => t.Id == documentTypeId)
                .Select(t => t.Name)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        }

        // A file found on a NAS carries its own age: without the file date a 2019 invoice
        // would be filed under this year's {Year} folder.
        var effectiveDate = document.DocumentDate ?? document.FileModifiedUtc ?? document.CreateDate;

        var desired = storage.BuildRelativePath(
            target,
            document.Title,
            effectiveDate,
            correspondentName,
            documentTypeName,
            document.OriginalFileName,
            document.Token,
            document.GetArchiveNumber(),
            recipientName);

        // Files MatPaper never placed itself live in folders the user created. Moving one on
        // request is fine; tidying up the folders around it is not.
        var keepFolders = document.Origin == DocumentOrigin.StorageScan;

        try
        {
            if (document.IsStaged)
            {
                document.RelativePath = await storage
                    .FileFromStagingAsync(document.RelativePath, target, desired, ct)
                    .ConfigureAwait(false);
                document.IsStaged = false;
            }
            else if (!string.IsNullOrEmpty(document.RelativePath))
            {
                var current = document.StorageLocationId is long currentId
                    ? await db.StorageLocations.Include(s => s.Connection).FirstOrDefaultAsync(s => s.Id == currentId, ct).ConfigureAwait(false)
                    : null;

                if (current is null)
                {
                    // No source location on record — nothing to move, just record the target.
                }
                else if (current.Id == target.Id)
                {
                    document.RelativePath = await storage
                        .MoveAsync(target, document.RelativePath, desired, ct, cleanupEmptyDirectories: !keepFolders)
                        .ConfigureAwait(false);
                }
                else
                {
                    document.RelativePath = await storage
                        .RelocateAsync(current, document.RelativePath, target, desired, ct, cleanupEmptyDirectories: !keepFolders)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Filing document {DocumentId} into storage location {LocationId} failed.", document.Id, target.Id);
            return FilingResult.Fail(l["The file could not be stored in \"{0}\": {1}", target.Name, ex.Message].Value);
        }

        document.StorageLocationId = target.Id;
        MarkReviewed(document, actingUserId);

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await sidecars.WriteAsync(document, ct).ConfigureAwait(false);
        return FilingResult.Ok();
    }

    /// <summary>
    /// Keeps a filed document's file where its metadata says it belongs: after something changed
    /// type, correspondent, date or title (text analysis, a re-analysis), the file moves to the path
    /// the location's template now produces, and everything pending on the document is saved. If the
    /// move succeeded but the save fails, the file is moved back so file and database never disagree.
    /// A move that cannot happen (file missing, share offline) is logged and leaves the file where it
    /// is; the metadata is still saved. Staged documents and files found where they lay are only saved.
    /// Returns true when the file was moved.
    /// </summary>
    public async Task<bool> RefileAndSaveAsync(Document document, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);

        StorageLocation? location = null;
        string? oldPath = null;
        var moved = false;

        if (!document.IsStaged
            && document.Origin != DocumentOrigin.StorageScan
            && !string.IsNullOrEmpty(document.RelativePath)
            && document.StorageLocationId is long locationId)
        {
            location = await db.StorageLocations.Include(s => s.Connection)
                .FirstOrDefaultAsync(s => s.Id == locationId, ct).ConfigureAwait(false);
        }

        // Metadata first: a correspondent the analysis just created only has its id after a save,
        // and the path is built from what is stored.
        if (db.ChangeTracker.HasChanges())
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        if (location is not null)
        {
            try
            {
                var correspondentName = document.CorrespondentId is long cid
                    ? await db.Correspondents.AsNoTracking().Where(c => c.Id == cid).Select(c => c.Name).FirstOrDefaultAsync(ct).ConfigureAwait(false)
                    : null;
                var typeName = document.DocumentTypeId is long tid
                    ? await db.DocumentTypes.AsNoTracking().Where(t => t.Id == tid).Select(t => t.Name).FirstOrDefaultAsync(ct).ConfigureAwait(false)
                    : null;

                var desired = storage.BuildRelativePath(
                    location, document.Title,
                    document.DocumentDate ?? document.FileModifiedUtc ?? document.CreateDate,
                    correspondentName, typeName, document.OriginalFileName, document.Token, document.GetArchiveNumber(),
                    await RecipientNameAsync(document.RecipientId, ct).ConfigureAwait(false));

                oldPath = document.RelativePath;
                var newPath = await storage.MoveAsync(location, oldPath, desired, ct, cleanupEmptyDirectories: true).ConfigureAwait(false);
                if (!string.Equals(newPath, oldPath, StringComparison.Ordinal))
                {
                    document.RelativePath = newPath;
                    moved = true;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not move document {DocumentId} to match its metadata; it stays where it is.", document.Id);
            }
        }

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            if (moved && location is not null && oldPath is not null)
            {
                try
                {
                    await storage.MoveAsync(location, document.RelativePath, oldPath, CancellationToken.None, cleanupEmptyDirectories: false).ConfigureAwait(false);
                    document.RelativePath = oldPath;
                }
                catch (Exception undo)
                {
                    logger.LogError(undo, "Saving document {DocumentId} failed after its file was moved, and the move could not be undone.", document.Id);
                }
            }

            throw;
        }

        await sidecars.WriteAsync(document, ct).ConfigureAwait(false);
        return moved;
    }

    /// <summary>Writes the metadata file of a filed document if its location asks for one (best effort).</summary>
    public Task WriteMetadataFileAsync(Document document, CancellationToken ct) => sidecars.WriteAsync(document, ct);

    private static void MarkReviewed(Document document, long? actingUserId)
    {
        var now = DateTime.UtcNow;
        if (document.ReviewState != ReviewState.Reviewed)
        {
            document.FiledAt ??= now;
        }

        document.ReviewState = ReviewState.Reviewed;
        document.UpdateState = UpdateState.Updated;
        document.UpdateDate = now;
        document.UpdateUserId = actingUserId;
    }

    /// <summary>The active location with the given id, else the default (or first) active location, else null.</summary>
    public async Task<StorageLocation?> ResolveTargetAsync(long? preferredId, CancellationToken ct)
    {
        if (preferredId is long id)
        {
            var preferred = await db.StorageLocations
                .Include(s => s.Connection)
                .FirstOrDefaultAsync(s => s.Id == id && s.UpdateState != UpdateState.Deleted, ct)
                .ConfigureAwait(false);
            if (preferred is not null)
            {
                return preferred;
            }
        }

        return await db.StorageLocations
            .Include(s => s.Connection)
            .Where(s => s.UpdateState != UpdateState.Deleted)
            .OrderByDescending(s => s.IsDefault)
            .ThenBy(s => s.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    private async Task<string?> RecipientNameAsync(long? recipientId, CancellationToken ct)
        => recipientId is long id
            ? await db.Recipients.AsNoTracking().Where(r => r.Id == id).Select(r => r.Name).FirstOrDefaultAsync(ct).ConfigureAwait(false)
            : null;

    /// <summary>Replaces the document's tag links with exactly <paramref name="desiredTagIds"/> (DocumentTags must be loaded).</summary>
    public void SyncTags(Document document, IEnumerable<long> desiredTagIds, DateTime now, long? actingUserId)
    {
        var desired = new HashSet<long>(desiredTagIds ?? Array.Empty<long>());
        var current = document.DocumentTags.ToList();

        foreach (var link in current.Where(dt => !desired.Contains(dt.TagId)))
        {
            document.DocumentTags.Remove(link);
            db.DocumentTags.Remove(link);
        }

        var existingIds = current.Select(dt => dt.TagId).ToHashSet();
        foreach (var tagId in desired.Where(id => !existingIds.Contains(id)))
        {
            document.DocumentTags.Add(new DocumentTag
            {
                DocumentId = document.Id,
                TagId = tagId,
                CreateDate = now,
                UpdateDate = now,
                CreateUserId = actingUserId,
                UpdateUserId = actingUserId
            });
        }
    }
}
