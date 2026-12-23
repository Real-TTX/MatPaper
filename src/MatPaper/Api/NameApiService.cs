using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Recognition;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Api;

/// <summary>
/// The names documents are filed by, through the API (<c>/correspondents</c>, <c>/recipients</c>, <c>/tags</c>, <c>/document-types</c>, <c>/projects</c>): every
/// field and how many documents of the archive the person sees carry each, and – with a key that may write – made, changed and deleted by
/// <see cref="NameService"/> and <see cref="RecipientService"/>, so the rules are those of the pages (recipients and document types: administrators; a project:
/// its owner or an administrator; correspondents and tags: anybody).
/// </summary>
public sealed class NameApiService(AppDbContext db, CurrentUser user, NameService names, RecipientService recipients)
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

    /// <summary>The recipients; an administrator also gets what they are recognised by, their notes and presets, as only they open the page of a recipient.</summary>
    public async Task<List<RecipientItem>> RecipientsAsync(long? only, CancellationToken ct)
    {
        var counts = await CountAsync(Archive().Where(d => d.RecipientId != null).Select(d => d.RecipientId!.Value), ct);
        var rows = await db.Recipients.AsNoTracking()
            .Where(r => r.UpdateState != UpdateState.Deleted && (only == null || r.Id == only))
            .OrderBy(r => r.Name)
            .ToListAsync(ct);
        if (!user.IsAdmin)
        {
            return rows.Select(r => Item(r, counts)).ToList();
        }

        var tags = await db.Tags.AsNoTracking().Where(t => t.UpdateState != UpdateState.Deleted).OrderBy(t => t.Name)
            .Select(t => new TagRef(t.Id, t.Name, t.Color)).ToListAsync(ct);
        var projects = await db.Projects.AsNoTracking().Where(p => p.UpdateState != UpdateState.Deleted)
            .Select(p => new NamedRef(p.Id, p.Name)).ToDictionaryAsync(p => p.Id, ct);
        var locations = await db.StorageLocations.AsNoTracking().Where(s => s.UpdateState != UpdateState.Deleted)
            .Select(s => new NamedRef(s.Id, s.Name)).ToDictionaryAsync(s => s.Id, ct);
        return rows.Select(r =>
        {
            var preset = ImportGroupDefaults.ParseTagIds(r.TagIds);
            return Item(r, counts) with
            {
                OtherNames = RecipientProfile.Lines(r.OtherNames),
                Address = r.Address,
                VatIds = RecipientProfile.Lines(r.VatIds),
                TaxNumbers = RecipientProfile.Lines(r.TaxNumbers),
                Ibans = RecipientProfile.Lines(r.Ibans),
                CustomerNumbers = RecipientProfile.Lines(r.CustomerNumbers),
                Emails = RecipientProfile.Lines(r.Emails),
                Notes = r.Notes,
                Tags = tags.Where(t => preset.Contains(t.Id)).ToList(),
                Project = r.ProjectId is long project ? projects.GetValueOrDefault(project) : null,
                StorageLocation = r.StorageLocationId is long location ? locations.GetValueOrDefault(location) : null,
            };
        }).ToList();
    }

    private static RecipientItem Item(Recipient r, Dictionary<long, int> counts)
        => new() { Id = r.Id, Name = r.Name, Kind = r.Kind.ToString().ToLowerInvariant(), DocumentCount = counts.GetValueOrDefault(r.Id) };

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

    public async Task<RecipientItem> SaveRecipientAsync(long? id, RecipientChange change, CancellationToken ct)
    {
        RequireWrite();
        RecipientKind? kind = change.Kind?.Trim().ToLowerInvariant() switch
        {
            null or "" => null,
            "company" => RecipientKind.Company,
            "person" => RecipientKind.Person,
            _ => throw new ApiException(400, "kind", "kind is company or person."),
        };
        if (user.IsAdmin)
        {
            await CheckPresetsAsync(change, ct);
        }

        var saved = Accept(await recipients.SaveAsync(id, new RecipientInput
        {
            Name = change.Name,
            Kind = kind,
            OtherNames = Lines(change.OtherNames),
            Address = change.Address,
            VatIds = Lines(change.VatIds),
            TaxNumbers = Lines(change.TaxNumbers),
            Ibans = Lines(change.Ibans),
            CustomerNumbers = Lines(change.CustomerNumbers),
            Emails = Lines(change.Emails),
            Notes = change.Notes,
            TagIds = change.TagIds,
            ProjectId = change.ProjectId,
            StorageLocationId = change.StorageLocationId,
        }, ct));
        return (await RecipientsAsync(saved.Id, ct))[0];
    }

    /// <summary>A preset the body named must exist: the page only offers what is there, a program can send a typo.</summary>
    private async Task CheckPresetsAsync(RecipientChange change, CancellationToken ct)
    {
        foreach (var id in change.TagIds ?? [])
        {
            Exists("tagIds", id, await db.Tags.AnyAsync(t => t.Id == id && t.UpdateState != UpdateState.Deleted, ct));
        }

        if (change.ProjectId is long project and not 0)
        {
            Exists("projectId", project, await db.Projects.AnyAsync(p => p.Id == project && p.UpdateState != UpdateState.Deleted, ct));
        }

        if (change.StorageLocationId is long location and not 0)
        {
            Exists("storageLocationId", location, await db.StorageLocations.AnyAsync(s => s.Id == location && s.UpdateState != UpdateState.Deleted, ct));
        }

        static void Exists(string field, long id, bool exists)
        {
            if (!exists)
            {
                throw new ApiException(400, field, $"There is no such entry (id {id}).");
            }
        }
    }

    private static string? Lines(IReadOnlyList<string>? entries) => entries is null ? null : string.Join('\n', entries);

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

    public async Task DeleteRecipientAsync(long id, CancellationToken ct) => Refuse(await DeleteAsync(() => recipients.DeleteAsync(id, ct)));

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
