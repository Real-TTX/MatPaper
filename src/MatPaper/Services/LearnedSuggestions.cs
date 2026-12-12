using MatPaper.Data;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services;

/// <summary>
/// Keeps the <see cref="LearnedIndex"/> in step with the documents the user has taken over from the inbox (reviewed, with a
/// correspondent and a text): every call compares their ids and change times with the last state and reads only the texts of
/// documents that are new or changed, so the learning follows every confirmation without reading the whole archive again.
/// </summary>
public sealed class LearnedSuggestions
{
    /// <summary>The newest documents learned from; enough for every sender the user still hears from.</summary>
    public const int MaxDocuments = 5000;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private Dictionary<long, (DateTime Updated, LearnedEntry Entry)> _entries = new();
    private LearnedIndex _index = LearnedIndex.Empty;

    public async Task<LearnedIndex> IndexAsync(AppDbContext db, CancellationToken ct)
    {
        var current = await db.Documents.AsNoTracking()
            .Where(d => d.UpdateState != UpdateState.Deleted
                        && d.ReviewState == ReviewState.Reviewed
                        && d.CorrespondentId != null
                        && d.OcrText != null && d.OcrText != "")
            .OrderByDescending(d => d.Id)
            .Take(MaxDocuments)
            .Select(d => new { d.Id, d.UpdateDate, d.CorrespondentId, d.DocumentTypeId, d.OwnerId, d.IsCommon, d.Title })
            .ToListAsync(ct);

        await _lock.WaitAsync(ct);
        try
        {
            var unchanged = current.Count == _entries.Count && current.All(d =>
                _entries.TryGetValue(d.Id, out var e) && e.Updated == d.UpdateDate
                && e.Entry.CorrespondentId == d.CorrespondentId && e.Entry.DocumentTypeId == d.DocumentTypeId
                && e.Entry.OwnerId == d.OwnerId && e.Entry.IsCommon == d.IsCommon);
            if (unchanged)
            {
                return _index;
            }

            // the text only of documents that are new or whose text may have changed since
            var reread = current.Where(d => !_entries.TryGetValue(d.Id, out var e) || e.Updated != d.UpdateDate).Select(d => d.Id).ToList();
            var prints = new Dictionary<long, DocumentFingerprint>();
            foreach (var chunk in reread.Chunk(500))
            {
                var texts = await db.Documents.AsNoTracking()
                    .Where(d => chunk.Contains(d.Id))
                    .Select(d => new { d.Id, Text = d.OcrText!.Substring(0, DocumentFingerprint.TextLength), d.SellerVatId, d.SellerIban })
                    .ToListAsync(ct);
                foreach (var t in texts)
                {
                    prints[t.Id] = DocumentFingerprint.From(t.Text, t.SellerVatId, t.SellerIban);
                }
            }

            var next = new Dictionary<long, (DateTime, LearnedEntry)>(current.Count);
            foreach (var d in current)
            {
                var print = prints.TryGetValue(d.Id, out var p) ? p
                    : _entries.TryGetValue(d.Id, out var e) ? e.Entry.Print
                    : null;
                if (print is null) { continue; }
                next[d.Id] = (d.UpdateDate, new LearnedEntry(d.Id, d.CorrespondentId!.Value, d.DocumentTypeId, d.OwnerId, d.IsCommon, d.Title, print));
            }

            _entries = next;
            _index = new LearnedIndex(next.Values.Select(v => v.Item2));
            return _index;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// What the earlier documents suggest for <paramref name="document"/>: learned only from documents its owner may see as theirs
    /// (their own and the common ones; an ownerless document, which only administrators see, from all), never from itself.
    /// </summary>
    public async Task<LearnedMatch?> MatchAsync(AppDbContext db, Document document, CancellationToken ct)
        => Match(await IndexAsync(db, ct), document.Id, document.OwnerId,
            DocumentFingerprint.From(document.OcrText, document.SellerVatId, document.SellerIban));

    public static LearnedMatch? Match(LearnedIndex index, long documentId, long? ownerId, DocumentFingerprint print)
        => index.Match(print, ownerId is long owner ? e => e.OwnerId == owner || e.IsCommon : null, documentId);
}
