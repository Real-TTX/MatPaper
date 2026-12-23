using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using MatPaper.Data;
using MatPaper.Services;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.System.ImportTasks;

/// <summary>The wizard of an import rule. Checks, saving and the actions live in <see cref="ImportTaskService"/> (shared with the API).</summary>
public class EditModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly ImportTaskService _tasks;
    private readonly IStringLocalizer<SharedResource> _l;
    private readonly Fmt _fmt;

    public EditModel(
        AppDbContext db,
        ImportTaskService tasks,
        IStringLocalizer<SharedResource> l,
        Fmt fmt)
    {
        _db = db;
        _tasks = tasks;
        _l = l;
        _fmt = fmt;
    }

    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    /// <summary>
    /// Wizard step the user is on. Travels with every post so a validation error or a
    /// connection test returns to the same step instead of jumping back to the start.
    /// </summary>
    [BindProperty]
    public int ActiveStep { get; set; } = 0;

    [BindProperty]
    public InputModel Input { get; set; } = new();

    [BindProperty]
    public long[] TagIds { get; set; } = Array.Empty<long>();

    public bool IsEdit => Id != 0;

    /// <summary>True when the task has a remembered position (see ImportSyncState).</summary>
    public bool HasSyncState { get; private set; }

    public static int[] PreviewWindows => ImportTaskService.PreviewWindows;

    // Option lists.
    public List<SelectListItem> StorageLocationOptions { get; private set; } = new();
    public List<SelectListItem> RecipientOptions { get; private set; } = new();
    public List<SelectListItem> CorrespondentOptions { get; private set; } = new();
    public List<SelectListItem> DocumentTypeOptions { get; private set; } = new();
    public List<SelectListItem> ProjectOptions { get; private set; } = new();
    public List<SelectListItem> MailConnectionOptions { get; private set; } = new();
    public List<SelectListItem> SmbConnectionOptions { get; private set; } = new();
    public List<SelectListItem> UserOptions { get; private set; } = new();
    public List<SelectListItem> GroupOptions { get; private set; } = new();

    /// <summary>Group id → source type of its rules (the first one's), for groups that already have a rule other than this one.</summary>
    public Dictionary<long, int> GroupTypes { get; private set; } = new();

    /// <summary>Groups that fix the source (connection and folder) for their rules: group id → source type.</summary>
    public Dictionary<long, int> GroupSources { get; private set; } = new();

    /// <summary>A new rule opened from a group starts in that group.</summary>
    [BindProperty(SupportsGet = true, Name = "group")]
    public long? PresetGroup { get; set; }
    public List<TagOption> TagOptions { get; private set; } = new();

    public record TagOption(long Id, string Name, bool Selected);

    /// <summary>The fields of the wizard (<see cref="ImportTaskForm"/>, shared with the API).</summary>
    public class InputModel : ImportTaskForm
    {
    }

    public async Task<IActionResult> OnGetAsync()
    {
        SetBreadcrumb();

        if (!IsEdit && PresetGroup is long preset)
        {
            Input.GroupId = preset;
        }

        if (IsEdit)
        {
            var entity = await _tasks.FindAsync(Id);
            if (entity == null)
            {
                return NotFound();
            }

            LoadFromEntity(entity);
        }

        await BuildOptionListsAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        SetBreadcrumb();

        var result = await _tasks.SaveAsync(Id, Input, TagIds);
        if (result.NotFound)
        {
            return NotFound();
        }

        if (result.Entity is null)
        {
            foreach (var (field, message) in result.Errors)
            {
                ModelState.AddModelError("Input." + field, message);
            }

            await BuildOptionListsAsync();
            return Page();
        }

        return RedirectToPage("Details", new { id = result.Entity.Id });
    }

    /// <summary>Forgets where the task stopped; the next run starts over (within the chosen period).</summary>
    public async Task<IActionResult> OnPostResetSyncAsync()
    {
        if (!IsEdit)
        {
            return RedirectToPage("Index");
        }

        switch (await _tasks.ResetAsync(Id))
        {
            case TaskActionOutcome.NotFound:
                return NotFound();
            case TaskActionOutcome.Busy:
                this.Notify(_l["The rule is running right now. Start over when it has finished."].Value, NoticeKind.Warn);
                break;
            default:
                this.Notify(_l["Started over: the position is forgotten and deleted documents of this rule can be imported again."].Value);
                break;
        }

        return RedirectToPage("Details", new { id = Id });
    }

    public async Task<IActionResult> OnPostRunAsync()
    {
        SetBreadcrumb();

        if (!IsEdit)
        {
            ModelState.AddModelError(string.Empty, _l["Save the task before running it."]);
            await BuildOptionListsAsync();
            return Page();
        }

        if (await _tasks.RunAsync(Id) == TaskActionOutcome.NotFound)
        {
            return NotFound();
        }

        this.Notify(_l["Task queued"].Value);
        return RedirectToPage("Details", new { id = Id });
    }

    /// <summary>
    /// Lists what the chosen source offers (mail folders, SMB shares/folders, local
    /// subfolders) so the wizard can show a picker instead of a blank text box.
    /// Returns JSON; reads only, never changes the source.
    /// </summary>
    public async Task<IActionResult> OnPostBrowseAsync(string scope, string? path, CancellationToken ct)
    {
        try
        {
            var entries = await _tasks.BrowseAsync(Id, Input, scope, path, ct);
            return new JsonResult(new
            {
                ok = true,
                entries = entries.Select(e => new { path = e.Path, name = e.Name, count = e.ItemCount, hasChildren = e.HasChildren })
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new JsonResult(new { ok = false, error = ex.Message });
        }
    }

    /// <summary>Shows which items the import would pick up right now (read-only dry run).</summary>
    public async Task<IActionResult> OnPostPreviewAsync(CancellationToken ct)
    {
        var result = await _tasks.PreviewAsync(Id, Input, ct);
        return new JsonResult(new
        {
            ok = result.Ok,
            error = result.Error,
            total = result.TotalMatches,
            scanned = result.Scanned,
            items = result.Items.Select(i => new
            {
                title = i.Title,
                detail = i.Detail,
                date = i.Date.HasValue ? _fmt.DateTime(i.Date) : null,
                extra = i.Extra
            })
        });
    }

    public async Task<IActionResult> OnPostTestAsync(CancellationToken ct)
    {
        SetBreadcrumb();

        var (ok, message) = await _tasks.TestAsync(Id, Input, ct);
        if (ok is bool tested)
        {
            this.NotifyNow(tested, message);
        }
        else
        {
            this.NotifyNow(message, NoticeKind.Info);
        }

        await BuildOptionListsAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (!IsEdit)
        {
            return RedirectToPage("Index");
        }

        if (!await _tasks.DeleteAsync(Id))
        {
            return NotFound();
        }

        return RedirectToPage("Index");
    }

    private void LoadFromEntity(ImportTask entity)
    {
        HasSyncState = !string.IsNullOrWhiteSpace(entity.SyncState);
        Input = new InputModel();
        TagIds = ImportTaskService.Load(entity, Input);
    }

    private async Task BuildOptionListsAsync()
    {
        var storageLocations = await _db.StorageLocations
            .AsNoTracking()
            .Where(s => s.UpdateState != UpdateState.Deleted)
            .OrderBy(s => s.Name)
            .Select(s => new { s.Id, s.Name })
            .ToListAsync();

        var recipients = await _db.Recipients
            .AsNoTracking()
            .Where(r => r.UpdateState != UpdateState.Deleted)
            .OrderBy(r => r.Name)
            .Select(r => new { r.Id, r.Name })
            .ToListAsync();

        var correspondents = await _db.Correspondents
            .AsNoTracking()
            .Where(c => c.UpdateState != UpdateState.Deleted)
            .OrderBy(c => c.Name)
            .Select(c => new { c.Id, c.Name })
            .ToListAsync();

        var documentTypes = await _db.DocumentTypes
            .AsNoTracking()
            .Where(t => t.UpdateState != UpdateState.Deleted)
            .OrderBy(t => t.Name)
            .Select(t => new { t.Id, t.Name })
            .ToListAsync();

        var projects = await _db.Projects
            .AsNoTracking()
            .Where(p => p.UpdateState != UpdateState.Deleted)
            .OrderBy(p => p.Name)
            .Select(p => new { p.Id, p.Name })
            .ToListAsync();

        var tags = await _db.Tags
            .AsNoTracking()
            .Where(t => t.UpdateState != UpdateState.Deleted)
            .OrderBy(t => t.Name)
            .Select(t => new { t.Id, t.Name })
            .ToListAsync();

        var users = await _db.Users
            .AsNoTracking()
            .Where(u => u.IsActive)
            .OrderBy(u => u.DisplayName ?? u.Username)
            .Select(u => new { u.Id, Name = u.DisplayName ?? u.Username })
            .ToListAsync();

        StorageLocationOptions = BuildOptions(
            storageLocations.Select(s => (s.Id, s.Name)), Input.StorageLocationId, "— default —");
        RecipientOptions = BuildOptions(
            recipients.Select(r => (r.Id, r.Name)), Input.RecipientId, "— None —");
        CorrespondentOptions = BuildOptions(
            correspondents.Select(c => (c.Id, c.Name)), Input.CorrespondentId, "— None —");
        DocumentTypeOptions = BuildOptions(
            documentTypes.Select(t => (t.Id, t.Name)), Input.DocumentTypeId, "— None —");
        ProjectOptions = BuildOptions(
            projects.Select(p => (p.Id, p.Name)), Input.ProjectId, "— None —");

        var connections = await _db.Connections
            .AsNoTracking()
            .Where(c => c.UpdateState != UpdateState.Deleted)
            .OrderBy(c => c.Name)
            .Select(c => new { c.Id, c.Name, c.Kind })
            .ToListAsync();
        MailConnectionOptions = BuildOptions(
            connections.Where(c => c.Kind == ConnectionKind.Imap || c.Kind == ConnectionKind.Pop3)
                .Select(c => (c.Id, Name: $"{c.Name} ({c.Kind})")),
            Input.MailConnectionId, "— Enter manually —");
        SmbConnectionOptions = BuildOptions(
            connections.Where(c => c.Kind == ConnectionKind.Smb).Select(c => (c.Id, c.Name)),
            Input.SmbConnectionId, "— Enter manually —");
        GroupTypes = (await _db.ImportTasks.AsNoTracking()
                .Where(t => t.GroupId != null && t.Id != Id && t.UpdateState != UpdateState.Deleted)
                .OrderBy(t => t.Priority).ThenBy(t => t.Id)
                .Select(t => new { GroupId = t.GroupId!.Value, t.Type }).ToListAsync())
            .GroupBy(t => t.GroupId).ToDictionary(g => g.Key, g => (int)g.First().Type);
        GroupSources = (await _db.ImportGroups.AsNoTracking()
                .Where(g => g.UpdateState != UpdateState.Deleted && g.SourceType != null)
                .Select(g => new { g.Id, Type = (int)g.SourceType!.Value }).ToListAsync())
            .ToDictionary(g => g.Id, g => g.Type);
        foreach (var fixedGroup in GroupSources) { GroupTypes[fixedGroup.Key] = fixedGroup.Value; }
        GroupOptions = BuildOptions(
            (await _db.ImportGroups.AsNoTracking().Where(g => g.UpdateState != UpdateState.Deleted).OrderBy(g => g.Name)
                .Select(g => new { g.Id, g.Name }).ToListAsync()).Select(g => (g.Id, g.Name)),
            Input.GroupId, "— None (own schedule) —");
        UserOptions = BuildOptions(
            users.Select(u => (u.Id, u.Name)), Input.OwnerUserId, "— Task creator —");

        var selected = new HashSet<long>(TagIds);
        TagOptions = tags
            .Select(t => new TagOption(t.Id, t.Name, selected.Contains(t.Id)))
            .ToList();
    }

    private List<SelectListItem> BuildOptions(
        IEnumerable<(long Id, string Name)> source, long? selectedId, string emptyLabel)
    {
        var items = new List<SelectListItem>
        {
            new() { Value = string.Empty, Text = _l[emptyLabel].Value, Selected = selectedId is null }
        };

        items.AddRange(source.Select(s => new SelectListItem
        {
            Value = s.Id.ToString(),
            Text = s.Name,
            Selected = selectedId == s.Id
        }));

        return items;
    }

    private void SetBreadcrumb()
    {
        ViewData["Breadcrumb"] = IsEdit
            ? "System / Import tasks / Edit"
            : "System / Import tasks / New";
    }
}
