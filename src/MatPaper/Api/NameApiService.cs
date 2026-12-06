using MatPaper.Data;
using MatPaper.Services;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Api;

/// <summary>
/// The names documents are filed by, through the API (<c>/correspondents</c>, <c>/tags</c>, <c>/document-types</c>, <c>/projects</c>): every field and how
/// many documents of the archive the person sees carry each, and – with a key that may write – made, changed and deleted by <see cref="NameService"/>, so the
/// rules are those of the pages (document types: administrators; a project: its owner or an administrator; correspondents and tags: anybody).
/// </summary>
public sealed class NameApiService(AppDbContext db, CurrentUser user, NameService names)
{
    public async Task<List<CorrespondentItem>> CorrespondentsAsync(long? only, CancellationToken ct)
    {
        var counts = await CountAsync(Archive().Where(d => d.CorrespondentId != null).Select(d => d.CorrespondentId!.Value), ct);
        return (await db.Correspondents.AsNoTracking()
                .Where(c => c.UpdateState != UpdateState.Deleted && (only == null || c.Id == only))
                .OrderBy(c => c.Name)
                .ToListAsync(ct))
            .Select(c => new CorrespondentItem(c.Id, c.Name, c.MatchPattern, c.Email, c.Phone, c.Address, c.Notes, counts.GetValueOrDefault(c.Id)))
            .ToList();
    }

    public async Task<List<TagItem>> TagsAsync(long? only, CancellationToken ct)
    {
        var counts = await CountAsync(Archive().SelectMany(d => d.DocumentTags).Select(dt => dt.TagId), ct);
        return (await db.Tags.AsNoTracking()
                .Where(t => t.UpdateState != UpdateState.Deleted && (only == null || t.Id == only))
                .OrderBy(t => t.Name)
                .ToListAsync(ct))
            .Select(t => new TagItem(t.Id, t.Name, t.Color, counts.GetValueOrDefault(t.Id)))
            .ToList();
    }

    public async Task<List<DocumentTypeItem>> DocumentTypesAsync(long? only, CancellationToken ct)
    {
        var counts = await CountAsync(Archive().Where(d => d.DocumentTypeId != null).Select(d => d.DocumentTypeId!.Value), ct);
        return (await db.DocumentTypes.AsNoTracking()
                .Where(t => t.UpdateState != UpdateState.Deleted && (only == null || t.Id == only))
                .OrderBy(t => t.Name)
                .ToListAsync(ct))
            .Select(t => new DocumentTypeItem(t.Id, t.Name, t.MatchPattern, counts.GetValueOrDefault(t.Id)))
            .ToList();
    }

    /// <summary>The projects the person sees (own, common, shared with them), as the projects page lists them.</summary>
    public async Task<List<ProjectItem>> ProjectsAsync(long? only, CancellationToken ct)
    {
        var counts = await CountAsync(Archive().Where(d => d.ProjectId != null).Select(d => d.ProjectId!.Value), ct);
        return (await db.Projects.AsNoTracking()
                .Include(p => p.Owner)
                .Where(p => p.UpdateState != UpdateState.Deleted && (only == null || p.Id == only))
                .AccessibleTo(user)
                .OrderBy(p => p.Name)
                .ToListAsync(ct))
            .Select(p => new ProjectItem(p.Id, p.Name, p.Color, p.IsCommon,
                p.Owner is null ? null : new NamedRef(p.Owner.Id, p.Owner.DisplayName.Length > 0 ? p.Owner.DisplayName : p.Owner.Username),
                DocumentAccess.IsProjectOwnerOrAdmin(p, user.UserId, user.IsAdmin), counts.GetValueOrDefault(p.Id)))
            .ToList();
    }

    public async Task<CorrespondentItem> SaveCorrespondentAsync(long? id, CorrespondentChange change, CancellationToken ct)
    {
        RequireWrite();
        var saved = Accept(await names.SaveCorrespondentAsync(id, new NameInput
        {
            Name = change.Name, MatchPattern = change.MatchPattern, Email = change.Email, Phone = change.Phone, Address = change.Address, Notes = change.Notes,
        }, ct));
        return (await CorrespondentsAsync(saved.Id, ct))[0];
    }

    public async Task<TagItem> SaveTagAsync(long? id, TagChange change, CancellationToken ct)
    {
        RequireWrite();
        var saved = Accept(await names.SaveTagAsync(id, new NameInput { Name = change.Name, Color = change.Color }, ct));
        return (await TagsAsync(saved.Id, ct))[0];
    }

    public async Task<DocumentTypeItem> SaveDocumentTypeAsync(long? id, DocumentTypeChange change, CancellationToken ct)
    {
        RequireWrite();
        var saved = Accept(await names.SaveDocumentTypeAsync(id, new NameInput { Name = change.Name, MatchPattern = change.MatchPattern }, ct));
        return (await DocumentTypesAsync(saved.Id, ct))[0];
    }

    public async Task<ProjectItem> SaveProjectAsync(long? id, ProjectChange change, CancellationToken ct)
    {
        RequireWrite();
        var saved = Accept(await names.SaveProjectAsync(id, new NameInput { Name = change.Name, Color = change.Color }, change.IsCommon, ct));
        return (await ProjectsAsync(saved.Id, ct))[0];
    }

    public async Task DeleteCorrespondentAsync(long id, CancellationToken ct) => Refuse(await DeleteAsync(() => names.DeleteCorrespondentAsync(id, ct)));

    public async Task DeleteTagAsync(long id, CancellationToken ct) => Refuse(await DeleteAsync(() => names.DeleteTagAsync(id, ct)));

    public async Task DeleteDocumentTypeAsync(long id, CancellationToken ct) => Refuse(await DeleteAsync(() => names.DeleteDocumentTypeAsync(id, ct)));

    public async Task DeleteProjectAsync(long id, CancellationToken ct) => Refuse(await DeleteAsync(() => names.DeleteProjectAsync(id, ct)));

    private Task<NameRefusal?> DeleteAsync(Func<Task<NameRefusal?>> delete)
    {
        RequireWrite();
        return delete();
    }

    /// <summary>The documents of the archive the person sees (as the lists of the pages count them).</summary>
    private IQueryable<Document> Archive()
        => db.Documents.AsNoTracking().AccessibleTo(user).Where(d => d.UpdateState != UpdateState.Deleted).InArchive();

    private static async Task<Dictionary<long, int>> CountAsync(IQueryable<long> ids, CancellationToken ct)
        => await ids.GroupBy(id => id).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);

    private void RequireWrite()
    {
        if (!ApiKeyAuthentication.CanWrite(user))
        {
            throw new ApiException(403, string.Empty, "This key may only read. Make a key that may write.");
        }
    }

    private static T Accept<T>(NameOutcome<T> outcome)
        where T : class
    {
        Refuse(outcome.Refusal);
        return outcome.Entry!;
    }

    /// <summary>A refusal of <see cref="NameService"/> as the API's answer: 400, 409, 403 or 404 with its field.</summary>
    private static void Refuse(NameRefusal? refusal)
    {
        if (refusal is not null)
        {
            throw new ApiException(refusal.Problem switch
            {
                NameProblem.Taken => 409,
                NameProblem.Forbidden => 403,
                NameProblem.NotFound => 404,
                _ => 400,
            }, refusal.Field, refusal.Message);
        }
    }
}
