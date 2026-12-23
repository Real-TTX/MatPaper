using MatPaper.Data;
using MatPaper.Services.Recognition;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services;

/// <summary>
/// Background worker, one document at a time: reads the text of new documents (text extraction / OCR, thumbnail) and has their fields recognised, and in between,
/// whenever no new document waits, recognises the fields of known documents again (<see cref="RecognitionJobs"/>). On startup it takes up again what was
/// pending, so processing survives restarts. A document that fails never stops the others.
/// </summary>
public sealed class DocumentProcessingService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DocumentProcessingQueue _queue;
    private readonly ILogger<DocumentProcessingService> _logger;

    // the documents to recognise again, each once: saving a recipient three times in a row queues the whole inbox three times
    private readonly Queue<long> _again = new();
    private readonly HashSet<long> _isWaiting = [];

    public DocumentProcessingService(
        IServiceScopeFactory scopeFactory,
        DocumentProcessingQueue queue,
        ILogger<DocumentProcessingService> logger)
    {
        _scopeFactory = scopeFactory;
        _queue = queue;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverPendingAsync(stoppingToken);

        Task? moreDocuments = null;
        Task? moreRecognition = null;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                while (_queue.RecognitionReader.TryRead(out var known))
                {
                    if (_isWaiting.Add(known)) { _again.Enqueue(known); }
                }

                if (_queue.Reader.TryRead(out var documentId))
                {
                    await ReadSafelyAsync(documentId, stoppingToken);
                }
                else if (_again.TryDequeue(out var again))
                {
                    _isWaiting.Remove(again);
                    await RecogniseSafelyAsync(again, stoppingToken);
                }
                else
                {
                    moreDocuments ??= _queue.Reader.WaitToReadAsync(stoppingToken).AsTask();
                    moreRecognition ??= _queue.RecognitionReader.WaitToReadAsync(stoppingToken).AsTask();
                    await Task.WhenAny(moreDocuments, moreRecognition);
                    moreDocuments = moreDocuments.IsCompleted ? null : moreDocuments;
                    moreRecognition = moreRecognition.IsCompleted ? null : moreRecognition;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // MatPaper stops
        }
    }

    private async Task RecoverPendingAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var pendingIds = await db.Documents
                .AsNoTracking()
                .Where(d => d.OcrState == OcrState.Pending && d.UpdateState != UpdateState.Deleted)
                .Select(d => d.Id)
                .ToListAsync(ct);

            foreach (var id in pendingIds)
            {
                _queue.Enqueue(id);
            }

            _queue.EnqueueRecognition(RecognitionJobs.Undecided);
            if (pendingIds.Count > 0)
            {
                _logger.LogInformation("Re-enqueued {Count} pending document(s) after startup", pendingIds.Count);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to recover pending documents on startup");
        }
    }

    // ----- a new document ---------------------------------------------------------------------------------

    private async Task ReadSafelyAsync(long documentId, CancellationToken ct)
    {
        try
        {
            _queue.SetRunning(documentId);
            await ReadAsync(documentId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Processing failed for document {DocumentId}", documentId);
            await TryMarkFailedAsync(documentId, ct);
        }
        finally
        {
            _queue.SetRunning(0);
        }
    }

    private async Task ReadAsync(long documentId, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();

        // Only looked at here: reading takes minutes, and what a person changes meanwhile is theirs (DocumentRecognitionService loads the document again).
        var document = await db.Documents.AsNoTracking()
            .Include(d => d.StorageLocation).ThenInclude(l => l!.Connection)
            .FirstOrDefaultAsync(d => d.Id == documentId && d.UpdateState != UpdateState.Deleted, ct);
        if (document is null || document.OcrState != OcrState.Pending)
        {
            return; // deleted, or queued twice and done
        }

        if (!document.IsStaged && document.StorageLocation is null)
        {
            _logger.LogWarning("Document {DocumentId} has no storage location; marking failed", documentId);
            await TryMarkFailedAsync(documentId, ct);
            return;
        }

        // Staged and local files are processed in place; SMB files are pulled into a temporary copy that is removed when we're done.
        using var local = await sp.GetRequiredService<DocumentStorageService>().GetLocalCopyAsync(document, ct);
        var extension = Path.GetExtension(document.OriginalFileName);

        // A storage search records files without reading them, so the hash is missing. This is the first moment the bytes are on local disk anyway.
        if (string.IsNullOrEmpty(document.ContentHash) && await IsKnownContentAsync(db, document, local.FilePath, ct))
        {
            return;
        }

        var reading = await sp.GetRequiredService<DocumentTextExtractor>().ExtractAsync(local.FilePath, extension, ct);
        var thumbnail = await sp.GetRequiredService<ThumbnailService>().GenerateAsync(document.Token, local.FilePath, extension, ct);
        if (reading.PageCount < 1 && IsImage(extension))
        {
            reading.PageCount = 1;
        }

        await sp.GetRequiredService<DocumentRecognitionService>().ApplyReadingAsync(documentId, reading, thumbnail, local.FilePath, ct);
        sp.GetRequiredService<Ai.DocumentAiQueue>().Offer(documentId);
    }

    /// <summary>
    /// Notes the hash of a found file. True when the same content already exists for this owner (or in the common area) and the document still waits: then it is
    /// waved away without reading it. One the user has already taken into the archive stays there.
    /// </summary>
    private async Task<bool> IsKnownContentAsync(AppDbContext db, Document document, string filePath, CancellationToken ct)
    {
        var hash = await ComputeHashAsync(filePath, ct);
        await db.Documents.Where(d => d.Id == document.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.ContentHash, hash), ct);

        var isKnown = await db.Documents.AnyAsync(d =>
            d.Id != document.Id
            && d.ContentHash == hash
            && d.UpdateState != UpdateState.Deleted
            && d.ReviewState != ReviewState.Ignored
            && (d.OwnerId == document.OwnerId || d.IsCommon), ct);
        if (!isKnown)
        {
            return false;
        }

        var ignored = await db.Documents.Where(d => d.Id == document.Id && d.ReviewState == ReviewState.Pending).ExecuteUpdateAsync(s => s
            .SetProperty(d => d.ReviewState, ReviewState.Ignored)
            .SetProperty(d => d.OcrState, OcrState.Done)
            .SetProperty(d => d.UpdateState, UpdateState.Updated)
            .SetProperty(d => d.UpdateDate, DateTime.UtcNow), ct);
        if (ignored > 0)
        {
            _logger.LogInformation("Document {DocumentId} is a duplicate of an existing document; ignoring it.", document.Id);
        }

        return ignored > 0;
    }

    private static async Task<string> ComputeHashAsync(string filePath, CancellationToken ct)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hash = await sha256.ComputeHashAsync(stream, ct);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>In a scope of its own and without loading the document: what made it fail may be the document itself. A text it had stays.</summary>
    private async Task TryMarkFailedAsync(long documentId, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Documents
                .Where(d => d.Id == documentId && d.OcrState == OcrState.Pending && d.UpdateState != UpdateState.Deleted)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.OcrState, OcrState.Failed).SetProperty(d => d.UpdateDate, DateTime.UtcNow), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to mark document {DocumentId} as failed", documentId);
        }
    }

    private static bool IsImage(string? extension)
        => (extension ?? string.Empty).Trim().ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".tif" or ".tiff" or ".bmp" or ".webp";

    // ----- a known one again ------------------------------------------------------------------------------

    private async Task RecogniseSafelyAsync(long documentId, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            if (documentId == RecognitionJobs.Undecided)
            {
                await scope.ServiceProvider.GetRequiredService<RecognitionJobs>().QueueUndecidedAsync(ct);
                return;
            }

            if (await scope.ServiceProvider.GetRequiredService<DocumentRecognitionService>().RecogniseAsync(documentId, ct, _queue.TakeArchive(documentId)))
            {
                // What did not change was asked about before: after a restart the whole inbox comes by here.
                scope.ServiceProvider.GetRequiredService<Ai.DocumentAiQueue>().Offer(documentId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "The fields of document {DocumentId} could not be recognised again", documentId);
        }
    }
}
