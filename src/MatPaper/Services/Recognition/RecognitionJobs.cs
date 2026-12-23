using MatPaper.Data;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services.Recognition;

/// <summary>
/// Recognises the fields of documents again whose text is known: those in the inbox whenever a recipient, a correspondent or a type changed, and – only when a
/// person asks for it – the recipient or the amounts of the documents already in the archive. The work is done in the background (<see cref="DocumentProcessingQueue"/>).
/// </summary>
public sealed class RecognitionJobs(AppDbContext db, DocumentProcessingQueue queue)
{
    /// <summary>In the queue it stands for the documents <see cref="QueueUndecidedAsync"/> finds when its turn comes (there is no document 0).</summary>
    public const long Undecided = 0;

    private const int MaxUndecided = 200;

    /// <summary>Queues every document that waits in an inbox; returns how many. One without a text may still be known by the mail it came with.</summary>
    public async Task<int> QueueOpenAsync(CancellationToken ct)
        => Queue(await Open().Select(d => d.Id).ToListAsync(ct));

    /// <summary>Queues the newest documents in the inbox that still lack a correspondent, a type or a recipient: a document somebody just confirmed may tell.</summary>
    public async Task<int> QueueUndecidedAsync(CancellationToken ct)
    {
        var hasRecipients = await db.Recipients.AnyAsync(r => r.UpdateState != UpdateState.Deleted, ct);
        return Queue(await Open()
            .Where(d => d.CorrespondentId == null || d.DocumentTypeId == null || (hasRecipients && d.RecipientId == null))
            .OrderByDescending(d => d.Id).Take(MaxUndecided)
            .Select(d => d.Id).ToListAsync(ct));
    }

    private IQueryable<Document> Open()
        => db.Documents.AsNoTracking().Where(d => d.UpdateState != UpdateState.Deleted && d.ReviewState == ReviewState.Pending
            && (d.OcrState == OcrState.Done || d.OcrState == OcrState.Failed));

    /// <summary>The documents of the archive that have a text and no recipient, or one that was deleted.</summary>
    public IQueryable<Document> WithoutRecipient()
        => db.Documents.Where(d => d.UpdateState != UpdateState.Deleted && d.ReviewState == ReviewState.Reviewed && d.OcrState == OcrState.Done
            && (d.RecipientId == null || d.Recipient!.UpdateState == UpdateState.Deleted));

    /// <summary>Queues the archive's documents without a recipient; returns how many.</summary>
    public async Task<int> QueueArchiveAsync(CancellationToken ct)
        => Queue(await WithoutRecipient().AsNoTracking().Select(d => d.Id).ToListAsync(ct), ArchiveWork.Recipient);

    /// <summary>The documents of the archive that have a text, and a type with a total or none, but no amount.</summary>
    public async Task<int> CountWithoutAmountAsync(CancellationToken ct)
        => await (await WithTotalAsync(ct)).CountAsync(d => d.GrossAmount == null, ct);

    /// <summary>
    /// Queues the archive's documents whose amounts nobody decided since they are noted (<see cref="Document.Recognition"/>): those without one, and those with
    /// one from before, which may be the net or the tax. Returns how many.
    /// </summary>
    public async Task<int> QueueAmountsAsync(CancellationToken ct)
        => Queue(await (await WithTotalAsync(ct)).AsNoTracking().Select(d => d.Id).ToListAsync(ct), ArchiveWork.Amounts);

    private async Task<IQueryable<Document>> WithTotalAsync(CancellationToken ct)
    {
        var types = (await db.DocumentTypes.AsNoTracking().Where(t => t.UpdateState != UpdateState.Deleted).Select(t => new { t.Id, t.Name }).ToListAsync(ct))
            .Where(t => DocumentAnalysisService.HasTotal(t.Name)).Select(t => t.Id).ToList();
        return db.Documents.Where(d => d.UpdateState != UpdateState.Deleted && d.ReviewState == ReviewState.Reviewed && d.OcrState == OcrState.Done && !d.IsEInvoice
            && (d.DocumentTypeId == null || types.Contains(d.DocumentTypeId.Value))
            && (d.Recognition == null || !EF.Functions.JsonExists(d.Recognition, RecognitionField.Amount)));
    }

    private int Queue(List<long> ids, ArchiveWork archive = ArchiveWork.None)
    {
        foreach (var id in ids)
        {
            queue.EnqueueRecognition(id, archive);
        }

        return ids.Count;
    }
}
