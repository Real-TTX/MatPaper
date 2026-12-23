using MatPaper.Data;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services.Recognition;

/// <summary>
/// Recognises the fields of documents again whose text is known: those in the inbox whenever a recipient, a correspondent or a type changed, and – only when a
/// person asks for it – the recipient of the documents already in the archive. The work is done in the background (<see cref="DocumentProcessingQueue"/>).
/// </summary>
public sealed class RecognitionJobs(AppDbContext db, DocumentProcessingQueue queue)
{
    /// <summary>Queues every document that waits in an inbox; returns how many.</summary>
    public async Task<int> QueueOpenAsync(CancellationToken ct)
        => Queue(await db.Documents.AsNoTracking()
            .Where(d => d.UpdateState != UpdateState.Deleted && d.ReviewState == ReviewState.Pending && d.OcrState == OcrState.Done)
            .Select(d => d.Id).ToListAsync(ct));

    /// <summary>The documents of the archive that have a text and no recipient.</summary>
    public IQueryable<Document> WithoutRecipient()
        => db.Documents.Where(d => d.UpdateState != UpdateState.Deleted && d.ReviewState == ReviewState.Reviewed && d.RecipientId == null && d.OcrState == OcrState.Done);

    /// <summary>Queues the archive's documents without a recipient; returns how many.</summary>
    public async Task<int> QueueArchiveAsync(CancellationToken ct)
        => Queue(await WithoutRecipient().AsNoTracking().Select(d => d.Id).ToListAsync(ct));

    private int Queue(List<long> ids)
    {
        foreach (var id in ids)
        {
            queue.EnqueueRecognition(id);
        }

        return ids.Count;
    }
}
