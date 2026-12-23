using MatPaper.Data;
using MatPaper.Services.Recognition;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services;

/// <summary>
/// Keeps the <see cref="LearnedIndex"/> in step with the documents a person has taken over from the inbox. One small query tells whether anything changed; then
/// the ids and change times are compared with the last state and only the texts of new or changed documents are read, so the learning follows every
/// confirmation without reading the whole archive again.
/// <para>A lesson is what a person looked at: a document filed past the inbox (<see cref="Document.IsAutoFiled"/>) teaches nothing, and of the others only
/// the values that were confirmed or given – not what the recognition itself guessed and nobody saw.</para>
/// </summary>
public sealed class LearnedSuggestions
{
    /// <summary>The newest documents learned from; enough for every sender the user still hears from.</summary>
    public const int MaxDocuments = 5000;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private Dictionary<long, (DateTime Updated, LearnedEntry Entry)> _entries = new();
    private Stamp? _stamp;
    private DateTime _built;
    private LearnedIndex _index = LearnedIndex.Empty;

    /// <summary>What a change of the lessons, or of the names they mention, shows in: numbers the database counts without reading a document.</summary>
    private sealed record Stamp(int Documents, long Ids, long Values, DateTime? Updated, int Correspondents, long CorrespondentIds, int Recipients, DateTime? RecipientsUpdated);

    private static IQueryable<Document> Lessons(AppDbContext db)
        => db.Documents.AsNoTracking().Where(d => d.UpdateState != UpdateState.Deleted
            && d.ReviewState == ReviewState.Reviewed && !d.IsAutoFiled
            && (d.CorrespondentId != null || d.RecipientId != null)
            && d.OcrText != null && d.OcrText != "");

    /// <summary>
    /// The lessons as they are now. With <paramref name="mayBeOld"/> those of the last minute do: assigning the archive changes one lesson after the other, and
    /// reading all of them again each time would take hours.
    /// </summary>
    public async Task<LearnedIndex> IndexAsync(AppDbContext db, CancellationToken ct, bool mayBeOld = false)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (mayBeOld && _stamp is not null && DateTime.UtcNow - _built < TimeSpan.FromMinutes(1))
            {
                return _index;
            }

            var stamp = await StampAsync(db, ct);
            if (stamp == _stamp)
            {
                _built = DateTime.UtcNow;
                return _index;
            }

            await RebuildAsync(db, ct);
            _stamp = stamp;
            _built = DateTime.UtcNow;
            return _index;
        }
        finally
        {
            _lock.Release();
        }
    }

    private static async Task<Stamp> StampAsync(AppDbContext db, CancellationToken ct)
    {
        var documents = await Lessons(db).GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Ids = g.Sum(d => d.Id), Values = g.Sum(d => (d.CorrespondentId ?? 0) + (d.DocumentTypeId ?? 0) + (d.RecipientId ?? 0)), Updated = g.Max(d => d.UpdateDate) })
            .FirstOrDefaultAsync(ct);
        var correspondents = await db.Correspondents.Where(c => c.UpdateState != UpdateState.Deleted).GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Ids = g.Sum(c => c.Id) }).FirstOrDefaultAsync(ct);
        var recipients = await db.Recipients.Where(r => r.UpdateState != UpdateState.Deleted).GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Updated = g.Max(r => r.UpdateDate) }).FirstOrDefaultAsync(ct);
        return new Stamp(documents?.Count ?? 0, documents?.Ids ?? 0, documents?.Values ?? 0, documents?.Updated,
            correspondents?.Count ?? 0, correspondents?.Ids ?? 0, recipients?.Count ?? 0, recipients?.Updated);
    }

    private async Task RebuildAsync(AppDbContext db, CancellationToken ct)
    {
        var current = await Lessons(db)
            .OrderByDescending(d => d.Id)
            .Take(MaxDocuments)
            .Select(d => new
            {
                d.Id, d.UpdateDate, d.CorrespondentId, d.DocumentTypeId, d.RecipientId, d.ProjectId, d.OwnerId, d.IsCommon, d.Title, d.Recognition,
                TagIds = d.DocumentTags.Select(t => t.TagId).ToList(),
            })
            .AsSplitQuery()
            .ToListAsync(ct);
        var correspondents = (await db.Correspondents.Where(c => c.UpdateState != UpdateState.Deleted).Select(c => c.Id).ToListAsync(ct)).ToHashSet();
        var recipients = (await db.Recipients.AsNoTracking().Where(r => r.UpdateState != UpdateState.Deleted).ToListAsync(ct)).Select(RecipientProfile.From).ToList();
        var recipientIds = recipients.Select(r => r.Id).ToHashSet();

        // the text only of documents that are new or whose text may have changed since
        var reread = current.Where(d => !_entries.TryGetValue(d.Id, out var e) || e.Updated != d.UpdateDate).Select(d => d.Id).ToList();
        var prints = new Dictionary<long, DocumentFingerprint>();
        foreach (var chunk in reread.Chunk(500))
        {
            var texts = await db.Documents.AsNoTracking()
                .Where(d => chunk.Contains(d.Id))
                .Select(d => new { d.Id, Text = d.OcrText!.Substring(0, DocumentFingerprint.TextLength), d.SellerVatId, d.SellerIban, d.AddressBlock })
                .ToListAsync(ct);
            foreach (var t in texts)
            {
                prints[t.Id] = DocumentFingerprint.From(t.Text, t.SellerVatId, t.SellerIban, t.AddressBlock);
            }
        }

        var next = new Dictionary<long, (DateTime, LearnedEntry)>(current.Count);
        foreach (var d in current)
        {
            var print = prints.TryGetValue(d.Id, out var p) ? p
                : _entries.TryGetValue(d.Id, out var e) ? e.Entry.Print
                : null;
            if (print is null) { continue; }

            var notes = RecognitionNotes.Parse(d.Recognition);
            next[d.Id] = (d.UpdateDate, new LearnedEntry(
                d.Id,
                d.CorrespondentId is long c && correspondents.Contains(c) && IsDecided(notes[RecognitionField.Correspondent]) ? c : null,
                IsDecided(notes[RecognitionField.Type]) ? d.DocumentTypeId : null,
                d.OwnerId, d.IsCommon, d.Title, print,
                d.RecipientId is long r && recipientIds.Contains(r) && IsDecided(notes[RecognitionField.Recipient]) ? r : null,
                IsLabel(notes[RecognitionField.Project]) ? d.ProjectId : null,
                d.TagIds.Where(t => IsLabel(notes[RecognitionField.Tag(t)])).ToList()));
        }

        _entries = next;
        _index = new LearnedIndex(next.Values.Select(v => v.Item2).Where(e => e.CorrespondentId is not null || e.RecipientId is not null), ownKeys: OwnKeys(recipients));
    }

    /// <summary>A value to learn from: a person's (one without a note was there before the notes), or one given by what was entered on purpose, not a guess of the recognition.</summary>
    private static bool IsDecided(RecognitionNote? note)
        => note is null || note.Confirmed || (!note.Unsure && note.Source is RecognitionSource.User or RecognitionSource.Import or RecognitionSource.EInvoice or RecognitionSource.Marks);

    /// <summary>A tag or project somebody gave the document, not one its recipient brought along: with another recipient it would be the wrong one.</summary>
    private static bool IsLabel(RecognitionNote? note) => IsDecided(note) && note?.Source != RecognitionSource.Preset;

    /// <summary>
    /// The marks of the recipients as <see cref="DocumentFingerprint.Keys"/>: nobody's sender identifier. Their customer numbers stay one – they are known at one sender only.
    /// </summary>
    private static HashSet<string> OwnKeys(IEnumerable<RecipientProfile> recipients)
        => recipients.SelectMany(r => r.VatIds.Concat(r.TaxNumbers).Select(DocumentFingerprint.KeyOfTaxId)
                .Concat(r.Ibans.Select(DocumentFingerprint.KeyOfIban))
                .Concat(r.Emails.SelectMany(e => DocumentFingerprint.From(e.TrimStart().StartsWith('@') ? "post" + e.Trim() : e).Keys)))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// What the earlier documents suggest for <paramref name="document"/>: learned only from documents its owner may see as theirs
    /// (their own and the common ones; an ownerless document, which only administrators see, from all), never from itself.
    /// </summary>
    public async Task<LearnedMatch?> MatchAsync(AppDbContext db, Document document, CancellationToken ct)
        => Match(await IndexAsync(db, ct), document.Id, document.OwnerId, PrintOf(document));

    public static DocumentFingerprint PrintOf(Document document)
        => DocumentFingerprint.From(document.OcrText, document.SellerVatId, document.SellerIban, document.AddressBlock);

    public static LearnedMatch? Match(LearnedIndex index, long documentId, long? ownerId, DocumentFingerprint print)
        => index.Match(print, VisibleTo(ownerId), documentId);

    /// <summary>The documents the owner of a new one may learn from.</summary>
    public static Func<LearnedEntry, bool>? VisibleTo(long? ownerId)
        => ownerId is long owner ? e => e.OwnerId == owner || e.IsCommon : null;
}
