using System.Text;
using MatPaper.Data;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services.Recognition;

/// <summary>
/// The work of the background service on one document, once its text is read: puts the text into the document and has its fields recognised, or recognises them
/// again from the text it has. The row is locked while that happens, so what a person saved a moment before is seen and what they save a moment later comes
/// after it: nothing anybody typed while a file was being read is lost.
/// </summary>
public sealed class DocumentRecognitionService(
    AppDbContext db,
    DocumentAnalysisService analysis,
    DocumentFilingService filing,
    LearnedSuggestions learned,
    ILogger<DocumentRecognitionService> logger)
{
    /// <summary>What the full-text search of PostgreSQL still takes for one document.</summary>
    private const int MaxText = 400_000;

    /// <summary>
    /// Takes over what was read from the file and recognises the fields nobody decided. <paramref name="localFile"/> is the copy of the file the text came from.
    /// </summary>
    public async Task ApplyReadingAsync(long documentId, TextExtractionResult reading, string? thumbnailPath, string? localFile, CancellationToken ct)
    {
        Document? document = null;
        await InTransactionAsync(documentId, mayBeOld: false, async row =>
        {
            document = row;
            var hadText = !string.IsNullOrWhiteSpace(row.OcrText);
            TakeText(row, reading);
            row.PageCount = reading.PageCount > 0 ? reading.PageCount : row.PageCount;
            row.ThumbnailPath = thumbnailPath ?? row.ThumbnailPath;

            // A document somebody has filed and whose text was only read again keeps its fields; a found file that was confirmed unread is recognised now.
            var isSettled = row.ReviewState == ReviewState.Reviewed && !row.IsAutoFiled && hadText;
            await analysis.AnalyzeAsync(row, new AnalysisOptions { LocalFile = localFile, RecipientOnly = isSettled }, actingUserId: null, ct);
            row.UpdateDate = DateTime.UtcNow;
            return true;
        }, ct);

        if (document is null)
        {
            return;
        }

        // What was found may change the path the template gives a filed document.
        if (!await FileWithRecipientAsync(document, ct))
        {
            await filing.RefileAndSaveAsync(document, ct);
        }
    }

    /// <summary>
    /// Recognises a document again from its text, without its file: everything nobody decided while it waits in an inbox, of one in the archive only
    /// what somebody asked for (<paramref name="archive"/>). True when something changed.
    /// </summary>
    public async Task<bool> RecogniseAsync(long documentId, CancellationToken ct, ArchiveWork archive = ArchiveWork.Recipient)
    {
        Document? document = null;
        var isInArchive = await db.Documents.AnyAsync(d => d.Id == documentId && d.ReviewState == ReviewState.Reviewed, ct);
        await InTransactionAsync(documentId, isInArchive, async row =>
        {
            if (row.OcrState is not (OcrState.Done or OcrState.Failed) || row.ReviewState == ReviewState.Ignored)
            {
                return false;
            }

            isInArchive = row.ReviewState == ReviewState.Reviewed;
            if (isInArchive && archive == ArchiveWork.None)
            {
                return false; // taken over while it waited for its turn
            }

            var isChanged = false;
            if (!isInArchive || archive.HasFlag(ArchiveWork.Recipient))
            {
                isChanged = (await analysis.AnalyzeAsync(row, new AnalysisOptions { StoredOnly = true, RecipientOnly = isInArchive }, actingUserId: null, ct)).AnythingChanged;
            }

            if (isInArchive && archive.HasFlag(ArchiveWork.Amounts))
            {
                isChanged |= await analysis.ReadAmountsAsync(row, ct);
            }

            if (isChanged)
            {
                document = row;
                row.UpdateDate = DateTime.UtcNow;
            }

            return true;
        }, ct);

        if (document is not null && isInArchive)
        {
            await filing.WriteMetadataFileAsync(document, ct); // the file itself stays where it is, whatever the template says now
        }

        return document is not null;
    }

    private async Task InTransactionAsync(long documentId, bool mayBeOld, Func<Document, Task<bool>> work, CancellationToken ct)
    {
        await learned.IndexAsync(db, ct, mayBeOld); // may take a moment after many changes: not while the row is locked

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Document" WHERE "Id" = {documentId} FOR UPDATE""", ct);
        db.ChangeTracker.Clear();
        var document = await db.Documents
            .Include(d => d.StorageLocation).ThenInclude(l => l!.Connection)
            .Include(d => d.DocumentTags)
            .FirstOrDefaultAsync(d => d.Id == documentId && d.UpdateState != UpdateState.Deleted, ct);
        if (document is not null && await work(document))
        {
            await db.SaveChangesAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// A text that could not be read does not replace one that is there. Failed is what the reading said, even when the old text is kept: somebody asked for a
    /// new one.
    /// </summary>
    private void TakeText(Document document, TextExtractionResult reading)
    {
        var text = Storable(reading.Text);
        if (!string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(document.OcrText))
        {
            document.OcrText = DocumentAnalysisService.WithSummaryOf(document, text);
            document.AddressBlock = string.IsNullOrWhiteSpace(reading.AddressBlock) ? null : Storable(reading.AddressBlock);
        }

        document.OcrState = reading.Error is not null && string.IsNullOrWhiteSpace(text) ? OcrState.Failed : OcrState.Done;
        if (reading.Error is not null)
        {
            logger.LogWarning("The text of document {DocumentId} could not be read, or only in part: {Error}", document.Id, reading.Error);
        }
    }

    /// <summary>The text without what PostgreSQL refuses (NUL and half a surrogate pair, which a damaged PDF can bring), and not longer than its search takes.</summary>
    internal static string Storable(string text)
    {
        var result = new StringBuilder(Math.Min(text.Length, MaxText));
        foreach (var rune in text.EnumerateRunes())
        {
            // half a pair is enumerated as the replacement character
            if (rune.Value is 0 or 0xFFFD) { continue; }
            if (result.Length + rune.Utf16SequenceLength > MaxText) { break; }
            result.Append(rune.ToString());
        }

        return result.ToString();
    }

    /// <summary>
    /// A document filed past the inbox by a rule that names no location goes to the one of its recipient, once it is known for whom it is. False when there is
    /// nothing to move.
    /// </summary>
    private async Task<bool> FileWithRecipientAsync(Document document, CancellationToken ct)
    {
        var notes = RecognitionNotes.Of(document);
        if (document is not { IsAutoFiled: true, IsStaged: false, RecipientId: long recipientId } || notes[RecognitionField.Location] is not null
            || await db.Recipients.Where(r => r.Id == recipientId && r.UpdateState != UpdateState.Deleted).Select(r => r.StorageLocationId).FirstOrDefaultAsync(ct) is not long locationId
            || locationId == document.StorageLocationId
            || !await db.StorageLocations.AnyAsync(l => l.Id == locationId && l.UpdateState != UpdateState.Deleted, ct))
        {
            return false;
        }

        notes.Set(RecognitionField.Location, new RecognitionNote { Source = RecognitionSource.Preset, RecipientId = recipientId });
        var before = document.Recognition;
        notes.SaveTo(document);
        var result = await filing.FileAsync(document, locationId, FilingMode.RefileByTemplate, document.UpdateUserId, ct);
        if (!result.Success)
        {
            logger.LogWarning("Document {DocumentId} stays where it is, its recipient's location could not be used: {Error}", document.Id, result.Error);
            document.Recognition = before;
        }

        return result.Success;
    }
}
