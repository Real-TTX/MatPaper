using System.Threading.Channels;

namespace MatPaper.Services;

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

    private long _running;

    public void Enqueue(long documentId) => _channel.Writer.TryWrite(documentId);

    public ChannelReader<long> Reader => _channel.Reader;

    /// <summary>The document being processed right now (one at a time), else null: the API tells "running" from "queued".</summary>
    public long? Running => Interlocked.Read(ref _running) is var id and > 0 ? id : null;

    /// <summary>Marks the document the background service works on (0: none).</summary>
    public void SetRunning(long documentId) => Interlocked.Exchange(ref _running, documentId);
}
