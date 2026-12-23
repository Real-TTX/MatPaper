using MatPaper.Data;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services.Recognition;

/// <summary>
/// What a document gets from its recipient: tags, project and storage location. Presets only fill what is empty; another recipient takes back what the presets
/// of the one before put there, and never what a person or the import rule chose. Used by the recognition, the inbox (single and bulk) and the API.
/// </summary>
public sealed class RecipientPresets(AppDbContext db)
{
    /// <summary>
    /// Gives the tracked <paramref name="document"/> (its DocumentTags loaded) the presets of <paramref name="recipientId"/> and takes back those of any other
    /// recipient. Changes the document and <paramref name="notes"/>; the caller saves both. <paramref name="tagsOnly"/>: a document of the archive keeps its
    /// project and its place. <paramref name="isGuess"/>: nobody is sure of the recipient yet, so the document goes into no project that shows it to somebody new.
    /// </summary>
    public async Task ApplyAsync(
        Document document, long? recipientId, RecognitionNotes notes, long? actingUserId, CancellationToken ct, bool tagsOnly = false, bool isGuess = false)
    {
        TakeBack(document, recipientId, notes);
        if (isGuess && document.ProjectId is long current && notes[RecognitionField.Project] is { Source: RecognitionSource.Preset, Confirmed: false }
            && !await db.Projects.ThatKeepToThemselves(document).AnyAsync(p => p.Id == current, ct))
        {
            document.ProjectId = null;
            notes.Remove(RecognitionField.Project);
        }

        if (recipientId is not long id
            || await db.Recipients.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.UpdateState != UpdateState.Deleted, ct) is not { } recipient)
        {
            return;
        }

        var note = new RecognitionNote { Source = RecognitionSource.Preset, RecipientId = id };

        var wanted = ImportGroupDefaults.ParseTagIds(recipient.TagIds);
        if (wanted.Count > 0)
        {
            var now = DateTime.UtcNow;
            var known = await db.Tags.Where(t => wanted.Contains(t.Id) && t.UpdateState != UpdateState.Deleted).Select(t => t.Id).ToListAsync(ct);
            foreach (var tagId in known.Where(t => document.DocumentTags.All(link => link.TagId != t) && !notes.IsTagRefused(t, isOnDocument: false)))
            {
                document.DocumentTags.Add(new DocumentTag { DocumentId = document.Id, TagId = tagId, CreateDate = now, UpdateDate = now, CreateUserId = actingUserId, UpdateUserId = actingUserId });
                notes.Set(RecognitionField.Tag(tagId), note);
            }
        }

        if (tagsOnly)
        {
            return;
        }

        // A project shows the document to everybody it is shared with: only one the owner of the document may see.
        if (recipient.ProjectId is long projectId && document.ProjectId is null && notes.MaySet(RecognitionField.Project, isEmpty: true)
            && await ProjectIsOpenToAsync(projectId, document.OwnerId, ct)
            && (!isGuess || await db.Projects.ThatKeepToThemselves(document).AnyAsync(p => p.Id == projectId, ct)))
        {
            document.ProjectId = projectId;
            notes.Set(RecognitionField.Project, note);
        }

        // Only a document that still waits has a location to go to; a filed one is moved by nobody but a person (or its import rule).
        if (recipient.StorageLocationId is long locationId && document is { IsStaged: true, StorageLocationId: null } && notes.MaySet(RecognitionField.Location, isEmpty: true)
            && await db.StorageLocations.AnyAsync(l => l.Id == locationId && l.UpdateState != UpdateState.Deleted, ct))
        {
            document.StorageLocationId = locationId;
            notes.Set(RecognitionField.Location, note);
        }
    }

    private static bool IsPresetOfAnother(RecognitionNote? note, long? recipientId)
        => note is { Source: RecognitionSource.Preset, Confirmed: false } && note.RecipientId != recipientId;

    private void TakeBack(Document document, long? recipientId, RecognitionNotes notes)
    {
        foreach (var link in document.DocumentTags.Where(t => IsPresetOfAnother(notes[RecognitionField.Tag(t.TagId)], recipientId)).ToList())
        {
            document.DocumentTags.Remove(link);
            if (link.Id != 0) { db.DocumentTags.Remove(link); } // one that was only just put on is not in the database yet
            notes.Remove(RecognitionField.Tag(link.TagId));
        }

        if (IsPresetOfAnother(notes[RecognitionField.Project], recipientId))
        {
            document.ProjectId = null;
            notes.Remove(RecognitionField.Project);
        }

        if (IsPresetOfAnother(notes[RecognitionField.Location], recipientId) && document.IsStaged)
        {
            document.StorageLocationId = null;
            notes.Remove(RecognitionField.Location);
        }
    }

    private Task<bool> ProjectIsOpenToAsync(long projectId, long? ownerId, CancellationToken ct)
        => db.Projects.AnyAsync(p => p.Id == projectId && p.UpdateState != UpdateState.Deleted
            && (ownerId == null || p.IsCommon || p.OwnerId == ownerId || p.Shares.Any(s => s.UserId == ownerId && s.UpdateState != UpdateState.Deleted)), ct);
}
