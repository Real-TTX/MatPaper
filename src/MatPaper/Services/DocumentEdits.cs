using MatPaper.Data;
using MatPaper.Services.Recognition;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services;

/// <summary>A field of a form: its value, or that the form had no such field (then the document keeps what it has).</summary>
public readonly record struct Posted<T>(bool Has, T Value)
{
    public static implicit operator Posted<T>(T value) => new(true, value);
}

/// <summary>What a person left in the fields of a document: a row of the inbox, the values set for a selection, the document page.</summary>
public sealed record DocumentValues
{
    /// <summary>An empty title changes nothing.</summary>
    public string? Title { get; init; }
    public Posted<long?> RecipientId { get; init; }
    public Posted<long?> CorrespondentId { get; init; }
    public Posted<long?> DocumentTypeId { get; init; }
    public Posted<DateTime?> DocumentDate { get; init; }
    public Posted<long?> ProjectId { get; init; }

    /// <summary>All the tags of the document; null leaves them alone.</summary>
    public IReadOnlyCollection<long>? TagIds { get; init; }

    /// <summary>Tags that come on top of those of the document.</summary>
    public IReadOnlyCollection<long> MoreTagIds { get; init; } = [];

    /// <summary>Where a document of the staging area goes; a filed one is not moved by this.</summary>
    public Posted<long?> StorageLocationId { get; init; }
}

/// <summary>
/// Takes over what a person entered for a document and notes whose value it is (<see cref="RecognitionNotes"/>): a field with another value than before is
/// theirs from now on and the recognition leaves it alone, everything else stays what it was, a suggestion while the document waits. One place for the row
/// of the inbox, the values set for a selection and the document page. The caller has checked the rights and saves.
/// </summary>
public sealed class DocumentEdits(AppDbContext db, CurrentUser user, RecipientPresets presets)
{
    /// <summary>
    /// Changes the tracked <paramref name="document"/> (its DocumentTags loaded) and <paramref name="notes"/>. Another recipient brings its presets first and
    /// takes those of the one before back, as the page did in front of the person; what they left in the other fields is compared with that.
    /// </summary>
    public async Task ApplyAsync(Document document, DocumentValues values, RecognitionNotes notes, CancellationToken ct)
    {
        void Changed(string field) => notes.Decided(field, changed: true, confirm: false);

        if (values.Title?.Trim() is { Length: > 0 } title && title != document.Title)
        {
            document.Title = title;
            Changed(RecognitionField.Title);
        }

        if (values.RecipientId.Has && values.RecipientId.Value != document.RecipientId
            && await IsKnownAsync(db.Recipients.Where(r => r.UpdateState != UpdateState.Deleted), values.RecipientId.Value, ct))
        {
            document.RecipientId = values.RecipientId.Value;
            document.Recipient = null;
            Changed(RecognitionField.Recipient);
            await presets.ApplyAsync(document, document.RecipientId, notes, user.UserId, ct);
        }

        if (values.CorrespondentId.Has && values.CorrespondentId.Value != document.CorrespondentId
            && await IsKnownAsync(db.Correspondents.Where(c => c.UpdateState != UpdateState.Deleted), values.CorrespondentId.Value, ct))
        {
            document.CorrespondentId = values.CorrespondentId.Value;
            document.Correspondent = null;
            Changed(RecognitionField.Correspondent);
        }

        if (values.DocumentTypeId.Has && values.DocumentTypeId.Value != document.DocumentTypeId
            && await IsKnownAsync(db.DocumentTypes.Where(t => t.UpdateState != UpdateState.Deleted), values.DocumentTypeId.Value, ct))
        {
            document.DocumentTypeId = values.DocumentTypeId.Value;
            document.DocumentType = null;
            Changed(RecognitionField.Type);
        }

        if (values.DocumentDate.Has && values.DocumentDate.Value?.Date != document.DocumentDate?.Date)
        {
            document.DocumentDate = values.DocumentDate.Value is DateTime date ? DateTime.SpecifyKind(date.Date, DateTimeKind.Utc) : null;
            Changed(RecognitionField.Date);
        }

        // a project shows the document to everybody it is shared with: only one the person may see
        if (values.ProjectId.Has && values.ProjectId.Value != document.ProjectId
            && await IsKnownAsync(db.Projects.Where(p => p.UpdateState != UpdateState.Deleted).AccessibleTo(user), values.ProjectId.Value, ct))
        {
            document.ProjectId = values.ProjectId.Value;
            document.Project = null;
            Changed(RecognitionField.Project);
        }

        await ApplyTagsAsync(document, values, Changed, ct);

        if (values.StorageLocationId.Has && document.IsStaged)
        {
            await ApplyTargetAsync(document, values.StorageLocationId.Value, Changed, ct);
        }
    }

    /// <summary>
    /// A person has seen the document and leaves it as it is now: what was recognised counts as confirmed (but for <paramref name="unseen"/>, what was
    /// found since the page was drawn), and the recognition may learn from it.
    /// </summary>
    public static void Confirm(Document document, RecognitionNotes notes, IReadOnlyCollection<string> unseen)
    {
        notes.ConfirmAll(unseen);
        document.IsAutoFiled = false;
    }

    private async Task ApplyTagsAsync(Document document, DocumentValues values, Action<string> changed, CancellationToken ct)
    {
        var before = document.DocumentTags.Select(t => t.TagId).ToHashSet();
        var wanted = (values.TagIds ?? before).Union(values.MoreTagIds).ToHashSet();
        var added = wanted.Except(before).ToList();
        if (added.Count > 0)
        {
            added = await db.Tags.Where(t => added.Contains(t.Id) && t.UpdateState != UpdateState.Deleted).Select(t => t.Id).ToListAsync(ct);
        }

        var now = DateTime.UtcNow;
        foreach (var tagId in added)
        {
            document.DocumentTags.Add(new DocumentTag { DocumentId = document.Id, TagId = tagId, CreateDate = now, UpdateDate = now, CreateUserId = user.UserId, UpdateUserId = user.UserId });
            changed(RecognitionField.Tag(tagId));
        }

        foreach (var link in document.DocumentTags.Where(t => !wanted.Contains(t.TagId)).ToList())
        {
            document.DocumentTags.Remove(link);
            if (link.Id != 0) { db.DocumentTags.Remove(link); } // one the presets have only just put on is not in the database yet
            changed(RecognitionField.Tag(link.TagId));
        }
    }

    /// <summary>The form always names a location, the default one for a document without a target: that is no decision of the person.</summary>
    private async Task ApplyTargetAsync(Document document, long? wanted, Action<string> changed, CancellationToken ct)
    {
        if (wanted == document.StorageLocationId
            || (document.StorageLocationId is null && wanted == await DefaultLocationIdAsync(ct))
            || !await IsKnownAsync(db.StorageLocations.Where(s => s.UpdateState != UpdateState.Deleted), wanted, ct))
        {
            return;
        }

        document.StorageLocationId = wanted;
        document.StorageLocation = null;
        changed(RecognitionField.Location);
    }

    /// <summary>Where a document goes when nobody says where.</summary>
    public Task<long?> DefaultLocationIdAsync(CancellationToken ct)
        => db.StorageLocations.Where(s => s.UpdateState != UpdateState.Deleted)
            .OrderByDescending(s => s.IsDefault).ThenBy(s => s.Id)
            .Select(s => (long?)s.Id)
            .FirstOrDefaultAsync(ct);

    /// <summary>The ids come from the inputs of a form: with one that is unknown (deleted meanwhile, forged) the field stays as it is. None is fine.</summary>
    private static async Task<bool> IsKnownAsync<T>(IQueryable<T> live, long? id, CancellationToken ct)
        where T : BaseEntity
        => id is not long value || await live.AnyAsync(e => e.Id == value, ct);
}
