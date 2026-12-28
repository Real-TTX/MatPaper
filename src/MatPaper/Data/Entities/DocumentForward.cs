namespace MatPaper.Data;

/// <summary>
/// One document on its way through one forwarding rule (<see cref="ExportTask"/> of type Mail or Webhook). There is at most one row per rule and document, so
/// nothing goes out twice.
/// </summary>
public class DocumentForward : BaseEntity
{
    public long ExportTaskId { get; set; }
    public long DocumentId { get; set; }

    /// <summary>The same for every attempt: a webhook receiver recognises a repeated delivery by it.</summary>
    public Guid DeliveryId { get; set; }
    public DocumentForwardState State { get; set; }
    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public DateTime? SentAt { get; set; }

    /// <summary>Where it went: the addresses, or the host of the webhook.</summary>
    public string? Target { get; set; }
    public string? Error { get; set; }

    public ExportTask? ExportTask { get; set; }
    public Document? Document { get; set; }
}
