using System.Collections.Concurrent;
using System.Threading.Channels;

namespace MatPaper.Services;

/// <summary>What somebody asked to have recognised again in the documents of the archive. Every other field of theirs stays as it is.</summary>
[Flags]
public enum ArchiveWork
{
    None = 0,
    Recipient = 1,
    Amounts = 2,
}

/// <summary>
/// In-process, unbounded work queue of document ids awaiting OCR / thumbnail
/// processing. Registered as a singleton; producers call <see cref="Enqueue"/>
/// and the background service consumes <see cref="Reader"/>.
/// </summary>
public sealed class DocumentProcessingQueue
{
    private readonly Channel<long> _channel =
        Channel.CreateUnbounded<long>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

    private readonly Channel<long> _recognition =
        Channel.CreateUnbounded<long>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

    private readonly ConcurrentDictionary<long, ArchiveWork> _archive = new();

    private long _running;

    /// <summary>
    /// Documents whose text is known and whose fields are recognised again (a recipient was added, a rule changed): no file is read and nothing a person
    /// decided is touched. Worked on whenever no new document waits. <paramref name="archive"/>: what somebody asked for in the documents of the archive;
    /// without it one that was taken over while it waited here is left alone.
    /// </summary>
    public void EnqueueRecognition(long documentId, ArchiveWork archive = ArchiveWork.None)
    {
        if (archive != ArchiveWork.None) { _archive.AddOrUpdate(documentId, archive, (_, before) => before | archive); }
        _recognition.Writer.TryWrite(documentId);
    }

    /// <summary>What the document was queued for as one of the archive; asked once, when its turn comes.</summary>
    public ArchiveWork TakeArchive(long documentId) => _archive.TryRemove(documentId, out var work) ? work : ArchiveWork.None;

    public ChannelReader<long> RecognitionReader => _recognition.Reader;

    public void Enqueue(long documentId) => _channel.Writer.TryWrite(documentId);

    public ChannelReader<long> Reader => _channel.Reader;

    /// <summary>The document being processed right now (one at a time), else null: the API tells "running" from "queued".</summary>
    public long? Running => Interlocked.Read(ref _running) is var id and > 0 ? id : null;

    /// <summary>Marks the document the background service works on (0: none).</summary>
    public void SetRunning(long documentId) => Interlocked.Exchange(ref _running, documentId);
}
