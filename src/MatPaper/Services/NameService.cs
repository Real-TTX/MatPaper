using MatPaper.Data;
using MatPaper.Services.Recognition;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Services;

/// <summary>Why <see cref="NameService"/> refused: a wrong value (400), a name in use (409), not allowed (403), not there (404).</summary>
public enum NameProblem
{
    Invalid,
    Taken,
    Forbidden,
    NotFound,
}

/// <summary>A refusal of <see cref="NameService"/>: the field (<c>name</c>) and a message for a person.</summary>
public sealed record NameRefusal(NameProblem Problem, string Field, string Message);

/// <summary>The saved entry, or why it was not saved.</summary>
public sealed record NameOutcome<T>(T? Entry, NameRefusal? Refusal)
    where T : class
{
    public static implicit operator NameOutcome<T>(NameRefusal refusal) => new(null, refusal);

    public static NameOutcome<T> Ok(T entry) => new(entry, null);
}

/// <summary>
/// What may change in a correspondent, a tag, a document type or a project. A field left null stays as it is (a new entry gets the default); an empty text
/// removes an optional one (an empty colour is the grey of a new tag).
/// </summary>
public sealed record NameInput
{
    public string? Name { get; init; }
    public string? MatchPattern { get; init; }
    public string? Email { get; init; }
    public string? Phone { get; init; }
    public string? Address { get; init; }
    public string? Notes { get; init; }
    public string? Color { get; init; }
}

/// <summary>
/// The names documents are filed by – correspondents, tags, document types, projects – made, changed and deleted with the rules of their pages, for the pages
/// and the API alike: a name is required and unique (projects: per owner); correspondents and tags are anybody's, document types are the administrators'
/// (System), a project is its owner's (and the administrators'). Deleting is the soft delete of the pages; a rename keeps the documents (they point at the id).
/// The documents in the inbox are recognised again with another correspondent or type.
/// </summary>
public sealed class NameService(AppDbContext db, CurrentUser user, RecognitionJobs jobs, IStringLocalizer<SharedResource> l)
{
    public const string DefaultColor = "#808080";

    private const int MaxName = 200;

    public async Task<NameOutcome<Correspondent>> SaveCorrespondentAsync(long? id, NameInput input, CancellationToken ct)
    {
        Correspondent? entry = null;
        if (id is long existing)
        {
            entry = await db.Correspondents.FirstOrDefaultAsync(c => c.Id == existing && c.UpdateState != UpdateState.Deleted, ct);
            if (entry is null)
            {
                return NotFound();
            }
        }

        var name = Name(input.Name, entry?.Name, out var refusal);
        if (refusal is not null)
        {
            return refusal;
        }

        var lower = name.ToLower();
        if (await db.Correspondents.AnyAsync(c => c.Id != (id ?? 0) && c.UpdateState != UpdateState.Deleted && c.Name.ToLower() == lower, ct))
        {
            return new NameRefusal(NameProblem.Taken, "name", l["A correspondent with that name already exists."].Value);
        }

        entry ??= db.Correspondents.Add(new Correspondent()).Entity;
        entry.Name = name;
        entry.MatchPattern = Optional(input.MatchPattern, entry.MatchPattern);
        entry.Email = Optional(input.Email, entry.Email);
        entry.Phone = Optional(input.Phone, entry.Phone);
        entry.Address = Optional(input.Address, entry.Address);
        entry.Notes = Optional(input.Notes, entry.Notes);
        entry.UpdateState = Stamp(entry);
        await db.SaveChangesAsync(ct);
        await jobs.QueueOpenAsync(ct);
        return NameOutcome<Correspondent>.Ok(entry);
    }

    public async Task<NameOutcome<Tag>> SaveTagAsync(long? id, NameInput input, CancellationToken ct)
    {
        Tag? entry = null;
        if (id is long existing)
        {
            entry = await db.Tags.FirstOrDefaultAsync(t => t.Id == existing && t.UpdateState != UpdateState.Deleted, ct);
            if (entry is null)
            {
                return NotFound();
            }
        }

        var name = Name(input.Name, entry?.Name, out var refusal);
        if (refusal is not null)
        {
            return refusal;
        }

        var lower = name.ToLower();
        if (await db.Tags.AnyAsync(t => t.Id != (id ?? 0) && t.UpdateState != UpdateState.Deleted && t.Name.ToLower() == lower, ct))
        {
            return new NameRefusal(NameProblem.Taken, "name", l["A tag with that name already exists."].Value);
        }

        entry ??= db.Tags.Add(new Tag()).Entity;
        entry.Name = name;
        entry.Color = Colour(input.Color, entry.Color);
        entry.UpdateState = Stamp(entry);
        await db.SaveChangesAsync(ct);
        return NameOutcome<Tag>.Ok(entry);
    }

    public async Task<NameOutcome<DocumentType>> SaveDocumentTypeAsync(long? id, NameInput input, CancellationToken ct)
    {
        if (!user.IsAdmin)
        {
            return Forbidden(l["Document types are managed by administrators."].Value);
        }

        DocumentType? entry = null;
        if (id is long existing)
        {
            entry = await db.DocumentTypes.FirstOrDefaultAsync(t => t.Id == existing && t.UpdateState != UpdateState.Deleted, ct);
            if (entry is null)
            {
                return NotFound();
            }
        }

        var name = Name(input.Name, entry?.Name, out var refusal);
        if (refusal is not null)
        {
            return refusal;
        }

        var lower = name.ToLower();
        if (await db.DocumentTypes.AnyAsync(t => t.Id != (id ?? 0) && t.UpdateState != UpdateState.Deleted && t.Name.ToLower() == lower, ct))
        {
            return new NameRefusal(NameProblem.Taken, "name", l["That name is already in use."].Value);
        }

        entry ??= db.DocumentTypes.Add(new DocumentType()).Entity;
        entry.Name = name;
        entry.MatchPattern = Optional(input.MatchPattern, entry.MatchPattern);
        entry.UpdateState = Stamp(entry);
        await db.SaveChangesAsync(ct);
        await jobs.QueueOpenAsync(ct);
        return NameOutcome<DocumentType>.Ok(entry);
    }

    /// <summary>
    /// Makes a project of the signed-in person or changes one: only a project the person sees (else 404), and only its owner or an administrator changes it
    /// (403). <paramref name="isCommon"/> moves it into the common area or out of it (null: as it is).
    /// </summary>
    public async Task<NameOutcome<Project>> SaveProjectAsync(long? id, NameInput input, bool? isCommon, CancellationToken ct)
    {
        Project? entry = null;
        var ownerScope = user.UserId;
        if (id is long existing)
        {
            entry = await db.Projects.AccessibleTo(user).FirstOrDefaultAsync(p => p.Id == existing && p.UpdateState != UpdateState.Deleted, ct);
            if (entry is null)
            {
                return NotFound();
            }

            if (!DocumentAccess.IsProjectOwnerOrAdmin(entry, user.UserId, user.IsAdmin))
            {
                return Forbidden();
            }

            ownerScope = entry.OwnerId;
        }

        var name = Name(input.Name, entry?.Name, out var refusal);
        if (refusal is not null)
        {
            return refusal;
        }

        // unique per owner: different people may reuse the same project name
        var lower = name.ToLower();
        if (await db.Projects.AnyAsync(p => p.Id != (id ?? 0) && p.UpdateState != UpdateState.Deleted && p.OwnerId == ownerScope && p.Name.ToLower() == lower, ct))
        {
            return new NameRefusal(NameProblem.Taken, "name", l["You already have a project with that name."].Value);
        }

        entry ??= db.Projects.Add(new Project { OwnerId = user.UserId }).Entity;
        entry.Name = name;
        entry.Color = Colour(input.Color, entry.Color);
        if (isCommon is bool common)
        {
            entry.IsCommon = common;
        }

        entry.UpdateState = Stamp(entry);
        await db.SaveChangesAsync(ct);
        return NameOutcome<Project>.Ok(entry);
    }

    /// <summary>Puts a project into the common area or takes it out (its owner or an administrator).</summary>
    public async Task<NameRefusal?> SetProjectCommonAsync(long id, bool isCommon, CancellationToken ct)
    {
        var project = await db.Projects.AccessibleTo(user).FirstOrDefaultAsync(p => p.Id == id && p.UpdateState != UpdateState.Deleted, ct);
        if (project is null)
        {
            return NotFound();
        }

        if (!DocumentAccess.IsProjectOwnerOrAdmin(project, user.UserId, user.IsAdmin))
        {
            return Forbidden();
        }

        project.IsCommon = isCommon;
        project.UpdateState = Stamp(project);
        await db.SaveChangesAsync(ct);
        return null;
    }

    public async Task<NameRefusal?> DeleteCorrespondentAsync(long id, CancellationToken ct)
        => await SoftDeleteAsync(await db.Correspondents.FirstOrDefaultAsync(c => c.Id == id && c.UpdateState != UpdateState.Deleted, ct), c => c.UpdateState = UpdateState.Deleted, ct);

    public async Task<NameRefusal?> DeleteTagAsync(long id, CancellationToken ct)
        => await SoftDeleteAsync(await db.Tags.FirstOrDefaultAsync(t => t.Id == id && t.UpdateState != UpdateState.Deleted, ct), t => t.UpdateState = UpdateState.Deleted, ct);

    public async Task<NameRefusal?> DeleteDocumentTypeAsync(long id, CancellationToken ct)
        => !user.IsAdmin
            ? Forbidden(l["Document types are managed by administrators."].Value)
            : await SoftDeleteAsync(await db.DocumentTypes.FirstOrDefaultAsync(t => t.Id == id && t.UpdateState != UpdateState.Deleted, ct), t => t.UpdateState = UpdateState.Deleted, ct);

    public async Task<NameRefusal?> DeleteProjectAsync(long id, CancellationToken ct)
    {
        var project = await db.Projects.AccessibleTo(user).FirstOrDefaultAsync(p => p.Id == id && p.UpdateState != UpdateState.Deleted, ct);
        if (project is not null && !DocumentAccess.IsProjectOwnerOrAdmin(project, user.UserId, user.IsAdmin))
        {
            return Forbidden();
        }

        return await SoftDeleteAsync(project, p => p.UpdateState = UpdateState.Deleted, ct);
    }

    private async Task<NameRefusal?> SoftDeleteAsync<T>(T? entry, Action<T> delete, CancellationToken ct)
        where T : BaseEntity
    {
        if (entry is null)
        {
            return NotFound();
        }

        delete(entry);
        entry.UpdateDate = DateTime.UtcNow;
        entry.UpdateUserId = user.UserId;
        await db.SaveChangesAsync(ct);
        if (entry is Correspondent or DocumentType)
        {
            await jobs.QueueOpenAsync(ct);
        }

        return null;
    }

    /// <summary>The trimmed name: the new one, else the one it has; empty or too long is refused.</summary>
    private string Name(string? wanted, string? current, out NameRefusal? refusal)
    {
        var name = (wanted ?? current ?? string.Empty).Trim();
        refusal = name.Length == 0 ? new NameRefusal(NameProblem.Invalid, "name", l["Name is required."].Value)
            : name.Length > MaxName ? new NameRefusal(NameProblem.Invalid, "name", l["The name is empty or too long."].Value)
            : null;
        return name;
    }

    private static string? Optional(string? wanted, string? current)
        => wanted is null ? current : string.IsNullOrWhiteSpace(wanted) ? null : wanted.Trim();

    private static string Colour(string? wanted, string? current)
        => wanted is null ? current ?? DefaultColor : string.IsNullOrWhiteSpace(wanted) ? DefaultColor : wanted.Trim();

    /// <summary>Sets who and when; the state a saved entry gets (created for a new one).</summary>
    private UpdateState Stamp(BaseEntity entry)
    {
        var now = DateTime.UtcNow;
        entry.UpdateDate = now;
        entry.UpdateUserId = user.UserId;
        if (db.Entry(entry).State == EntityState.Added)
        {
            entry.CreateDate = now;
            entry.CreateUserId = user.UserId;
            return UpdateState.Created;
        }

        return UpdateState.Updated;
    }

    private NameRefusal NotFound() => new(NameProblem.NotFound, "id", l["There is no such entry (or you may not see it)."].Value);

    private NameRefusal Forbidden(string? message = null) => new(NameProblem.Forbidden, string.Empty, message ?? l["Only its owner or an administrator may change this."].Value);
}

/// <summary>A refusal of <see cref="NameService"/> as the answer of an edit page.</summary>
public static class NameRefusalPages
{
    /// <summary>
    /// Null when there is none; else the page again with the message at its field (<c>Input.Name</c> for a wrong or taken name), a 404 or a 403. <paramref name="render"/>
    /// fills what the page shows besides the form before it is shown again.
    /// </summary>
    public static Microsoft.AspNetCore.Mvc.IActionResult? Refused(this Microsoft.AspNetCore.Mvc.RazorPages.PageModel page, NameRefusal? refusal, Action? render = null)
    {
        switch (refusal?.Problem)
        {
            case null:
                return null;
            case NameProblem.NotFound:
                return page.NotFound();
            case NameProblem.Forbidden:
                return page.Forbid();
            default:
                // at its field: "vatIds" is Input.VatIds
                var field = string.IsNullOrEmpty(refusal.Field) ? "Name" : char.ToUpperInvariant(refusal.Field[0]) + refusal.Field[1..];
                page.ModelState.AddModelError("Input." + field, refusal.Message);
                render?.Invoke();
                return page.Page();
        }
    }
}
