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
/// back, read its text (again), analyse it again, delete it (and block its content), restore it from the bin. The caller has checked the rights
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
    ArchiveNumberService numbers,
    Ai.DocumentAiQueue ai)
{
    /// <summary>
    /// The inbox's "Confirm": files the document (out of the staging area into <paramref name="storageLocationId"/>, else its target or the default; a found
    /// file stays where it is unless <paramref name="refile"/> moves it where the template of its location puts it), marks it reviewed and – for a found file
    /// nobody has read yet – starts its text recognition now. What the caller changed carries the note of the person already
    /// (<see cref="RecognitionNotes.Decided"/>); everything else that was recognised counts as confirmed from here on and is learned from, but for
    /// <paramref name="unseen"/>, the fields the person was not shown. The document must wait in the inbox and not be in the middle of its processing.
    /// </summary>
    public async Task<FilingResult> ConfirmAsync(Document document, long? storageLocationId, bool refile, CancellationToken ct, IReadOnlyCollection<string>? unseen = null)
    {
        var mode = document.IsStaged ? FilingMode.FromStaging : refile ? FilingMode.RefileByTemplate : FilingMode.KeepInPlace;
        var before = (document.Recognition, document.IsAutoFiled);
        var notes = RecognitionNotes.Of(document);
        notes.ConfirmAll(unseen);
        notes.SaveTo(document);
        document.IsAutoFiled = false;

        var result = await filing.FileAsync(document, storageLocationId, mode, user.UserId, ct);
        if (!result.Success)
        {
            // It still waits, with its suggestions as they were.
            (document.Recognition, document.IsAutoFiled) = before;
            return result;
        }

        if (document.OcrState == OcrState.Deferred)
        {
            // A found file has never been looked at. Confirming one is a deliberate, single-document act, so this is the moment to read it.
            await ReadAgainAsync(document, ct);
        }

        // what was decided here may tell what the documents that still wait are
        queue.EnqueueRecognition(RecognitionJobs.Undecided);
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

    /// <summary>
    /// Starts the text recognition of a document that has no text yet: a found file nobody read (<see cref="OcrState.Deferred"/>) or one that could not be read
    /// (<see cref="OcrState.Failed"/>); false for any other.
    /// </summary>
    public Task<bool> StartRecognitionAsync(Document document, CancellationToken ct)
        => document.OcrState is OcrState.Deferred or OcrState.Failed ? ReadAgainAsync(document, ct) : Task.FromResult(false);

    /// <summary>
    /// Reads the text of the file again, from the first page on (a scan was read badly, or not at all). Afterwards the fields nobody decided are recognised from
    /// it; of a document a person has filed only the recipient. A text that is there stays when the file yields none. False while the document is being
    /// processed anyway.
    /// </summary>
    public async Task<bool> ReadAgainAsync(Document document, CancellationToken ct)
    {
        if (document.OcrState == OcrState.Pending)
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
    /// "Reanalyze" of the document page: every field from the e-invoice data (its correspondent is made when none matches), the text and the documents like
    /// it – only the empty ones and those the recognition filled itself, unless <paramref name="overwrite"/>. A change moves a filed file where the template puts
    /// it. An e-invoice whose file cannot be read is left alone (<see cref="AnalysisResult.FileUnreadable"/>).
    /// </summary>
    public async Task<AnalysisResult> ReanalyzeAsync(Document document, bool overwrite, CancellationToken ct)
    {
        var result = await analysis.AnalyzeAsync(document, new AnalysisOptions { Overwrite = overwrite }, user.UserId, ct);
        if (result.AnythingChanged)
        {
            Touch(document);
            await filing.RefileAndSaveAsync(document, ct);
        }
        else if (!result.FileUnreadable)
        {
            await db.SaveChangesAsync(ct); // the same values, with a note that says why
        }

        ai.Offer(document.Id, again: true);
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
