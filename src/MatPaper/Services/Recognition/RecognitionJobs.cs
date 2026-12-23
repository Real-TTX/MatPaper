using MatPaper.Data;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services.Recognition;

/// <summary>
/// Recognises the fields of documents again whose text is known: those in the inbox whenever a recipient, a correspondent or a type changed, and – only when a
/// person asks for it – the recipient of the documents already in the archive. The work is done in the background (<see cref="DocumentProcessingQueue"/>).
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
        => Queue(await WithoutRecipient().AsNoTracking().Select(d => d.Id).ToListAsync(ct), isArchive: true);

    private int Queue(List<long> ids, bool isArchive = false)
    {
        foreach (var id in ids)
        {
            queue.EnqueueRecognition(id, isArchive);
        }

        return ids.Count;
    }
}
