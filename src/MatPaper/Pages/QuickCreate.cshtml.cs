using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Recognition;

namespace MatPaper.Pages;

/// <summary>
/// Creates a correspondent, tag, document type or project from the "+" of a picker, without leaving
/// the form. A name that already exists (any case) answers with the existing entry, so a double click
/// or a typo-free retry never makes a duplicate.
/// </summary>
public class QuickCreateModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly CurrentUser _currentUser;
    private readonly Microsoft.Extensions.Localization.IStringLocalizer<SharedResource> _l;

    public QuickCreateModel(AppDbContext db, CurrentUser currentUser, Microsoft.Extensions.Localization.IStringLocalizer<SharedResource> l)
    {
        _db = db;
        _currentUser = currentUser;
        _l = l;
    }

    public void OnGet()
    {
    }

    /// <summary>Names a document's text suggests for its correspondent; an entry that exists already comes with its id.</summary>
    public async Task<IActionResult> OnGetSuggestAsync(long documentId)
    {
        var document = await _db.Documents.AsNoTracking()
            .AccessibleTo(_currentUser)
            .Where(d => d.Id == documentId)
            .Select(d => new { d.OcrText, d.RecipientId, d.CorrespondentId, d.Recognition })
            .FirstOrDefaultAsync();

        var known = await LoadKnownAsync();
        return new JsonResult(new { ok = true, items = document is null ? [] : Describe(ProposedName(document.CorrespondentId, document.Recognition), document.OcrText, document.RecipientId, known) });
    }

    /// <summary>The same for a list of documents (the inbox asks once for the whole page).</summary>
    public async Task<IActionResult> OnGetSuggestManyAsync(string ids)
    {
        var wanted = (ids ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => long.TryParse(s, out var id) ? id : 0).Where(id => id > 0).Take(100).ToList();
        var texts = await _db.Documents.AsNoTracking()
            .AccessibleTo(_currentUser)
            .Where(d => wanted.Contains(d.Id))
            .Select(d => new { d.Id, d.OcrText, d.RecipientId, d.CorrespondentId, d.Recognition })
            .ToListAsync();

        var known = await LoadKnownAsync();
        var result = texts.ToDictionary(t => t.Id.ToString(), t => Describe(ProposedName(t.CorrespondentId, t.Recognition), t.OcrText, t.RecipientId, known));
        return new JsonResult(new { ok = true, documents = result });
    }

    /// <summary>The names there are: the correspondents, and the recipients with every spelling of theirs.</summary>
    private sealed record Known(List<(long Id, string Name)> Correspondents, List<(long Id, string Name)> Recipients);

    private async Task<Known> LoadKnownAsync()
    {
        var correspondents = await _db.Correspondents.AsNoTracking()
            .Where(c => c.UpdateState != UpdateState.Deleted)
            .Select(c => new { c.Id, c.Name })
            .ToListAsync();
        var recipients = await _db.Recipients.AsNoTracking()
            .Where(r => r.UpdateState != UpdateState.Deleted)
            .Select(r => new { r.Id, r.Name, r.OtherNames })
            .ToListAsync();

        return new Known(
            correspondents.Select(c => (c.Id, c.Name)).ToList(),
            recipients.SelectMany(r => RecipientProfile.Lines(r.OtherNames).Prepend(r.Name).Select(name => (r.Id, name))).ToList());
    }

    /// <summary>The name MatAi read in the letter, for a correspondent there is not yet.</summary>
    private static string? ProposedName(long? correspondentId, string? recognition)
        => correspondentId is null && RecognitionNotes.Parse(recognition)[RecognitionField.Correspondent] is { Source: RecognitionSource.Ai, Value: { Length: > 0 } name } ? name : null;

    private static List<object> Describe(string? proposed, string? text, long? recipientId, Known known)
    {
        var items = new List<object>();
        var names = CorrespondentSuggester.Suggest(text);
        foreach (var name in proposed is null ? names : names.Where(n => !CorrespondentSuggester.SameName(n, proposed)).Prepend(proposed))
        {
            var correspondent = known.Correspondents.Where(c => CorrespondentSuggester.SameName(c.Name, name)).Cast<(long Id, string Name)?>().FirstOrDefault();

            // The document is for them, not from them. (One company of the archive may still write to another: then it is a correspondent already.)
            var own = known.Recipients.Where(r => CorrespondentSuggester.SameName(r.Name, name)).Select(r => r.Id).ToList();
            if (own.Count > 0 && (correspondent is null || (recipientId is long id && own.Contains(id))))
            {
                continue;
            }

            // the toolkit's picker reads { value } for an entry that exists and { name } for a name it can create
            items.Add(correspondent is { } existing
                ? new { value = existing.Id.ToString(global::System.Globalization.CultureInfo.InvariantCulture), name = existing.Name }
                : new { name });
        }

        return items;
    }

    public async Task<IActionResult> OnPostAsync(string kind, string name)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length == 0 || name.Length > 200)
        {
            return new JsonResult(new { ok = false, error = _l["The name is empty or too long."].Value }) { StatusCode = StatusCodes.Status400BadRequest };
        }

        // Document types are managed by administrators (System); everything else any user may add.
        if (kind == "document-type" && !_currentUser.IsAdmin)
        {
            return new JsonResult(new { ok = false, forbidden = true, error = _l["Only administrators can add this."].Value }) { StatusCode = StatusCodes.Status403Forbidden };
        }

        var now = DateTime.UtcNow;
        var uid = _currentUser.UserId;
        var lower = name.ToLower();
        BaseEntity? entity;
        string display;

        switch (kind)
        {
            case "correspondent":
                entity = await _db.Correspondents.FirstOrDefaultAsync(x => x.UpdateState != UpdateState.Deleted && x.Name.ToLower() == lower)
                    ?? _db.Correspondents.Add(new Correspondent { Name = name, UpdateState = UpdateState.Created }).Entity;
                display = ((Correspondent)entity).Name;
                break;
            case "tag":
                entity = await _db.Tags.FirstOrDefaultAsync(x => x.UpdateState != UpdateState.Deleted && x.Name.ToLower() == lower)
                    ?? _db.Tags.Add(new Tag { Name = name, UpdateState = UpdateState.Created }).Entity;
                display = ((Tag)entity).Name;
                break;
            case "document-type":
                entity = await _db.DocumentTypes.FirstOrDefaultAsync(x => x.UpdateState != UpdateState.Deleted && x.Name.ToLower() == lower)
                    ?? _db.DocumentTypes.Add(new DocumentType { Name = name, UpdateState = UpdateState.Created }).Entity;
                display = ((DocumentType)entity).Name;
                break;
            case "project":
                entity = await _db.Projects.FirstOrDefaultAsync(x => x.UpdateState != UpdateState.Deleted && x.Name.ToLower() == lower)
                    ?? _db.Projects.Add(new Project { Name = name, UpdateState = UpdateState.Created, OwnerId = uid }).Entity;
                display = ((Project)entity).Name;
                break;
            default:
                return new JsonResult(new { ok = false }) { StatusCode = StatusCodes.Status400BadRequest };
        }

        if (_db.Entry(entity).State == EntityState.Added)
        {
            entity.CreateDate = now;
            entity.CreateUserId = uid;
            entity.UpdateDate = now;
            entity.UpdateUserId = uid;
            await _db.SaveChangesAsync();
        }

        // value and name are what the toolkit's picker reads; id stays for the page scripts that know it.
        return new JsonResult(new { ok = true, value = entity.Id.ToString(global::System.Globalization.CultureInfo.InvariantCulture), id = entity.Id, name = display });
    }
}
