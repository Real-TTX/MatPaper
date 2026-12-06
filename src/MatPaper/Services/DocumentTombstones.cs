using MatPaper.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MatPaper.Services;

/// <summary>
/// Writes the <see cref="DocumentTombstone"/>s of a save, before it happens (the database still shows who sees what): for every change that can take a document
/// out of somebody's sight, one note per person who sees it now. <see cref="AppDbContext"/> calls it on every save; a save without such a change costs a look at
/// the change tracker and nothing else. Deleting into the bin needs no note: the bin keeps the document, and <c>GET /api/v1/documents/removed</c> finds it there.
/// </summary>
public static class DocumentTombstones
{
    /// <summary>Adds the notes of the pending changes of <paramref name="db"/> to it, so the same save writes them.</summary>
    public static async Task NoteAsync(AppDbContext db, CancellationToken ct)
    {
        var tracker = db.ChangeTracker;
        if (!tracker.Entries().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
        {
            return;
        }

        // documents everybody who sees them may lose, and those only one person may lose (a revoked share)
        var everyone = new HashSet<long>();
        var projects = new HashSet<long>();
        var perUser = new List<(long UserId, long? DocumentId, long? ProjectId)>();

        foreach (var entry in tracker.Entries())
        {
            switch (entry.Entity)
            {
                case Document document when entry.State == EntityState.Deleted:
                    everyone.Add(document.Id);
                    break;
                case Document document when entry.State == EntityState.Modified:
                    if (TurnedOff(entry, nameof(Document.IsCommon))
                        || (Changed(entry, nameof(Document.ProjectId)) && entry.Property(nameof(Document.ProjectId)).OriginalValue is not null)
                        || Changed(entry, nameof(Document.OwnerId)))
                    {
                        everyone.Add(document.Id);
                    }

                    break;
                case DocumentShare share when Revoked(entry):
                    perUser.Add((share.UserId, share.DocumentId, null));
                    break;
                case ProjectShare share when Revoked(entry):
                    perUser.Add((share.UserId, null, share.ProjectId));
                    break;
                case Project project when entry.State == EntityState.Deleted
                    || (entry.State == EntityState.Modified && (TurnedOff(entry, nameof(Project.IsCommon)) || Revoked(entry) || Changed(entry, nameof(Project.OwnerId)))):
                    projects.Add(project.Id);
                    break;
            }
        }

        if (everyone.Count == 0 && projects.Count == 0 && perUser.Count == 0)
        {
            return;
        }

        if (projects.Count > 0)
        {
            everyone.UnionWith(await DocumentsOfAsync(db, projects, ct).ConfigureAwait(false));
        }

        var now = DateTime.UtcNow;
        var notes = new HashSet<(long DocumentId, long UserId)>();
        if (everyone.Count > 0)
        {
            // administrators see everything, always: only the others can lose a document
            var users = await db.Users.AsNoTracking()
                .Where(u => u.IsActive && (u.Role == null || u.Role.Name != ExternalSignInService.AdminRole))
                .Select(u => u.Id)
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var userId in users)
            {
                foreach (var documentId in await SeenAsync(db, userId, everyone, ct).ConfigureAwait(false))
                {
                    notes.Add((documentId, userId));
                }
            }
        }

        foreach (var (userId, documentId, projectId) in perUser)
        {
            List<long> documents = documentId is long one ? [one] : await DocumentsOfAsync(db, [projectId!.Value], ct).ConfigureAwait(false);
            foreach (var seen in await SeenAsync(db, userId, documents, ct).ConfigureAwait(false))
            {
                notes.Add((seen, userId));
            }
        }

        foreach (var (documentId, userId) in notes)
        {
            db.DocumentTombstones.Add(new DocumentTombstone { DocumentId = documentId, UserId = userId, Date = now });
        }
    }

    private static Task<List<long>> DocumentsOfAsync(AppDbContext db, IReadOnlyCollection<long> projectIds, CancellationToken ct)
        => db.Documents.AsNoTracking()
            .Where(d => d.ProjectId != null && projectIds.Contains(d.ProjectId.Value))
            .Select(d => d.Id)
            .ToListAsync(ct);

    /// <summary>Which of <paramref name="documentIds"/> the user sees as the database stands (deleted ones too: the bin is part of what they see).</summary>
    private static Task<List<long>> SeenAsync(AppDbContext db, long userId, IReadOnlyCollection<long> documentIds, CancellationToken ct)
        => db.Documents.AsNoTracking()
            .AccessibleTo(userId, isAdmin: false)
            .Where(d => documentIds.Contains(d.Id))
            .Select(d => d.Id)
            .ToListAsync(ct);

    private static bool Changed(EntityEntry entry, string property)
    {
        var value = entry.Property(property);
        return value.IsModified && !Equals(value.OriginalValue, value.CurrentValue);
    }

    private static bool TurnedOff(EntityEntry entry, string property)
        => Changed(entry, property) && entry.Property(property).OriginalValue is true;

    /// <summary>Removed for good, or soft-deleted by this save (<see cref="UpdateState.Deleted"/>).</summary>
    private static bool Revoked(EntityEntry entry)
        => entry.State == EntityState.Deleted
           || (entry.State == EntityState.Modified
               && entry.Property("UpdateState") is { IsModified: true } state
               && state.CurrentValue is UpdateState.Deleted
               && state.OriginalValue is not UpdateState.Deleted);
}
