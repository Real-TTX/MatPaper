namespace MatPaper.Data;

/// <summary>
/// A note that a person may have lost sight of a document at <see cref="Date"/>: written by <see cref="AppDbContext"/> when a change could take a document out
/// of what somebody sees – the common area switched off, another project (or none), a share of the document or of its project revoked, its project out of the
/// common area or deleted, a document removed for good. One row per person who could see it just before (administrators see everything and get none).
/// <c>GET /api/v1/documents/removed</c> reads them: a document of a note that the person no longer sees is gone from their view. A note does not say that the
/// person lost it – only that they might have; whether they still see it is decided when they ask.
/// </summary>
public class DocumentTombstone
{
    public long Id { get; set; }

    public long DocumentId { get; set; }

    /// <summary>The person who could see the document before the change.</summary>
    public long UserId { get; set; }

    /// <summary>When the change was saved (UTC).</summary>
    public DateTime Date { get; set; }
}
