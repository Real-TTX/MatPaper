using MatPaper.Data;
using MatPaper.Services.Barcodes;
using MatPaper.Services.Recognition;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services;

/// <summary>What became of <see cref="DocumentActions.IgnoreAsync"/>.</summary>
public enum IgnoreOutcome
{
    Ignored,

    /// <summary>The file still waits in the staging area: ignoring it would strand it there. Take it over or delete it.</summary>
    Staged,

    /// <summary>Only a document in the inbox can be waved away.</summary>
    NotWaiting,
}

/// <summary>What became of <see cref="DocumentActions.RestoreAsync"/>; <see cref="NumberLost"/> is the archive number another document holds now.</summary>
public sealed record RestoreResult(bool Restored, ArchiveNumber? NumberLost)
{
    /// <summary>A staged document whose file went with it cannot come back.</summary>
    public static readonly RestoreResult FileGone = new(false, null);
}

/// <summary>
/// What the inbox, the document page, the document list (bin) and the API do with one document, in one place: confirm it into a location, wave it away and
/// back, start its text recognition, analyse it again, delete it (and block its content), restore it from the bin. The caller has checked the rights
/// (<see cref="DocumentAccess"/>: <see cref="DocumentAccess.CanEditAsync"/> for the work on it, <see cref="DocumentAccess.IsOwnerOrAdmin"/> for deleting and
/// restoring) and passes the tracked document; every method saves.
/// </summary>
public sealed class DocumentActions(
    AppDbContext db,
    CurrentUser user,
    DocumentStorageService storage,
    DocumentFilingService filing,
    DocumentProcessingQueue queue,
    DocumentAnalysisService analysis,
    ArchiveNumberService numbers)
{
    /// <summary>
    /// The inbox's "Confirm": files the document (out of the staging area into <paramref name="storageLocationId"/>, else its target or the default; a found
    /// file stays where it is unless <paramref name="refile"/> moves it where the template of its location puts it), marks it reviewed and – for a found file
    /// nobody has read yet – starts its text recognition now. What was recognised counts as confirmed from then on (<see cref="DocumentEdits.Confirm"/>).
    /// The document must wait in the inbox and not be in the middle of its processing.
    /// </summary>
    public async Task<FilingResult> ConfirmAsync(Document document, long? storageLocationId, bool refile, CancellationToken ct)
    {
        var mode = document.IsStaged ? FilingMode.FromStaging : refile ? FilingMode.RefileByTemplate : FilingMode.KeepInPlace;
        var before = (document.Recognition, document.IsAutoFiled);
        var notes = RecognitionNotes.Of(document);
        DocumentEdits.Confirm(document, notes);
        notes.SaveTo(document);

        var result = await filing.FileAsync(document, storageLocationId, mode, user.UserId, ct);
        if (!result.Success)
        {
            // It still waits in the inbox, with its suggestions as they were.
            (document.Recognition, document.IsAutoFiled) = before;
            return result;
        }

        if (document.OcrState == OcrState.Deferred)
        {
            // A found file has never been looked at. Confirming one is a deliberate, single-document act, so this is the moment to read it.
            document.OcrState = OcrState.Pending;
            await db.SaveChangesAsync(ct);
            queue.Enqueue(document.Id);
        }

        return result;
    }

    /// <summary>Waves a document of the inbox away. The file is never touched; the row keeps a storage search from offering it again.</summary>
    public async Task<IgnoreOutcome> IgnoreAsync(Document document, CancellationToken ct)
    {
        if (document.IsStaged)
        {
            return IgnoreOutcome.Staged;
        }

        if (document.ReviewState != ReviewState.Pending)
        {
            return document.ReviewState == ReviewState.Ignored ? IgnoreOutcome.Ignored : IgnoreOutcome.NotWaiting;
        }

        document.ReviewState = ReviewState.Ignored;
        Touch(document);
        await db.SaveChangesAsync(ct);
        return IgnoreOutcome.Ignored;
    }

    /// <summary>Puts an ignored document back into the inbox; false when it is not ignored.</summary>
    public async Task<bool> UnignoreAsync(Document document, CancellationToken ct)
    {
        if (document.ReviewState != ReviewState.Ignored)
        {
            return false;
        }

        document.ReviewState = ReviewState.Pending;
        Touch(document);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Starts the text recognition of a found file that was never read (<see cref="OcrState.Deferred"/>); false for any other.</summary>
    public async Task<bool> StartRecognitionAsync(Document document, CancellationToken ct)
    {
        if (document.OcrState != OcrState.Deferred)
        {
            return false;
        }

        document.OcrState = OcrState.Pending;
        document.UpdateDate = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        queue.Enqueue(document.Id);
        return true;
    }

    /// <summary>
    /// Reads the text of the file again, from the first page on (a scan was read badly, or not at all); the fields nobody decided are recognised from it
    /// afterwards. False while the document is being processed anyway.
    /// </summary>
    public async Task<bool> ReadAgainAsync(Document document, CancellationToken ct)
    {
        if (document.OcrState == OcrState.Pending)
        {
            return false;
        }

        document.OcrState = OcrState.Pending;
        document.UpdateDate = DateTime.UtcNow;
        document.UpdateUserId = user.UserId;
        await db.SaveChangesAsync(ct);
        queue.Enqueue(document.Id);
        return true;
    }

    /// <summary>
    /// "Reanalyze" of the document page: type, correspondent (made from the seller of an e-invoice when none matches), date and invoice number from the
    /// e-invoice data or the text – only the empty fields unless <paramref name="overwrite"/>. A change moves a filed file where the template puts it.
    /// </summary>
    public async Task<AnalysisResult> ReanalyzeAsync(Document document, bool overwrite, CancellationToken ct)
    {
        var result = await analysis.AnalyzeAsync(document, new AnalysisOptions { Overwrite = overwrite, CreateMissingCorrespondents = true }, user.UserId, ct);
        if (result.AnythingChanged)
        {
            Touch(document);
            await filing.RefileAndSaveAsync(document, ct);
        }

        return result;
    }

    /// <summary>
    /// Deletes a document into the bin; with <paramref name="block"/> its content goes on the blocklist first, so an import or a storage search skips it when
    /// it turns up again. A filed file stays in its storage location; a staged one never reached a location, so its file in the staging area goes as well.
    /// </summary>
    public async Task DeleteAsync(Document document, bool block, CancellationToken ct)
    {
        if (block)
        {
            await BlocklistService.BlockAsync(db, document, user.UserId, ct);
        }

        if (document.IsStaged)
        {
            storage.TryDeleteStaged(document.RelativePath);
            document.IsStaged = false;
            document.RelativePath = string.Empty;
        }

        document.UpdateState = UpdateState.Deleted;
        document.UpdateDate = DateTime.UtcNow;
        document.UpdateUserId = user.UserId;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Takes a document out of the bin. Its file was left in its storage location, so it is simply there again – unless it was a staged one whose file went
    /// with it. The archive number of its paper may have been given to another document meanwhile: then it comes back without one.
    /// </summary>
    public async Task<RestoreResult> RestoreAsync(Document document, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(document.RelativePath))
        {
            return RestoreResult.FileGone;
        }

        ArchiveNumber? numberLost = null;
        if (document.ArchiveSerialNumber is long held)
        {
            // its number range may have been deleted while it lay in the bin
            var number = new ArchiveNumber(numbers.EnsureRange(document.ArchiveNumberPrefix), held);
            var taken = await db.Documents.AsNoTracking().Holding(number).AnyAsync(d => d.Id != document.Id, ct);
            numberLost = taken ? number : null;
            document.SetArchiveNumber(taken ? null : number);
        }

        Touch(document);
        await db.SaveChangesAsync(ct);
        return new RestoreResult(true, numberLost);
    }

    private void Touch(Document document)
    {
        document.UpdateState = UpdateState.Updated;
        document.UpdateDate = DateTime.UtcNow;
        document.UpdateUserId = user.UserId;
    }
}
