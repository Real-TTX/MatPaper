using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using MatPaper.Data;
using MatPaper.Services;

namespace MatPaper.Pages.System.ImportGroups;

/// <summary>
/// An import group: a target and a schedule shared by several rules, and the order they run in
/// (top rule first). Rules are added from the rule's own editor or taken in from the single rules here.
/// Checks, saving and the actions live in <see cref="ImportGroupService"/> (shared with the API).
/// </summary>
public class EditModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly ImportGroupService _groups;
    private readonly IStringLocalizer<SharedResource> _l;

    public EditModel(AppDbContext db, ImportGroupService groups, IStringLocalizer<SharedResource> l)
    {
        _db = db;
        _groups = groups;
        _l = l;
    }

    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    [BindProperty]
    public long[] TagIds { get; set; } = Array.Empty<long>();

    public bool IsEdit => Id != 0;

    /// <summary>The fields of the group (<see cref="ImportGroupForm"/>, shared with the API).</summary>
    public class InputModel : ImportGroupForm
    {
    }

    public record Member(long Id, string Name, ImportTaskType Type, bool IsEnabled, TaskRunState? LastState, DateTime? LastStartedAt);

    public List<Member> Members { get; private set; } = new();
    public List<(long Id, string Name)> SingleRules { get; private set; } = new();
    public List<SelectListItem> StorageLocationOptions { get; private set; } = new();
    public List<SelectListItem> MailConnectionOptions { get; private set; } = new();
    public List<SelectListItem> SmbConnectionOptions { get; private set; } = new();

    public List<SelectListItem> SourceTypeOptions => new()
    {
        new SelectListItem(_l["— each rule has its own —"].Value, string.Empty),
        new SelectListItem(_l["Watch folder"].Value, ((int)ImportTaskType.Filesystem).ToString()),
        new SelectListItem(_l["Network share (SMB)"].Value, ((int)ImportTaskType.Smb).ToString()),
        new SelectListItem(_l["IMAP mailbox"].Value, ((int)ImportTaskType.Imap).ToString()),
        new SelectListItem(_l["POP3 mailbox"].Value, ((int)ImportTaskType.Pop3).ToString())
    };
    public List<SelectListItem> UserOptions { get; private set; } = new();
    public List<SelectListItem> RecipientOptions { get; private set; } = new();
    public List<SelectListItem> ProjectOptions { get; private set; } = new();
    public List<SelectListItem> TagOptions { get; private set; } = new();

    public async Task<IActionResult> OnGetAsync()
    {
        SetBreadcrumb();
        if (IsEdit)
        {
            var group = await _groups.FindAsync(Id);
            if (group is null)
            {
                return NotFound();
            }

            Input = new InputModel();
            TagIds = ImportGroupService.Load(group, Input);
        }

        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        SetBreadcrumb();

        var result = await _groups.SaveAsync(Id, Input, TagIds);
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

            await LoadAsync();
            return Page();
        }

        this.Notify(_l["Saved"].Value);
        return RedirectToPage("Details", new { id = result.Entity.Id });
    }

    // ---- the source: browse (folders, shares, mailbox folders) and test, on what is typed in the form

    public async Task<IActionResult> OnPostBrowseAsync(string scope, string? path, CancellationToken ct)
    {
        try
        {
            var entries = await _groups.BrowseAsync(Input, scope, path, ct);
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

    public async Task<IActionResult> OnPostTestAsync(CancellationToken ct)
    {
        SetBreadcrumb();
        var result = await _groups.TestAsync(Input, ct);
        this.NotifyNow(result.Ok, result.Message);
        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (await _groups.DeleteAsync(Id))
        {
            this.Notify(_l["Group deleted. Its rules stay as single rules."].Value);
        }

        return RedirectToPage("/System/ImportTasks/Index");
    }

    public async Task<IActionResult> OnPostRunAsync()
    {
        switch (await _groups.RunAsync(Id))
        {
            case TaskActionOutcome.NotFound:
                return NotFound();
            case TaskActionOutcome.Busy:
                this.Notify(_l["This group is already running."].Value, NoticeKind.Warn);
                break;
            default:
                this.Notify(_l["Group queued"].Value);
                break;
        }

        return RedirectToPage("Details", new { id = Id });
    }

    public async Task<IActionResult> OnPostResetSyncAsync()
    {
        if (await _groups.ResetAsync(Id) == TaskActionOutcome.Busy)
        {
            this.Notify(_l["The group is running right now. Start over when it has finished."].Value, NoticeKind.Warn);
            return RedirectToPage("Details", new { id = Id });
        }

        this.Notify(_l["Started over: the position is forgotten and deleted documents of this rule can be imported again."].Value);
        return RedirectToPage("Details", new { id = Id });
    }

    /// <summary>Moves a rule one place up or down; the order is renumbered so it stays gap-free.</summary>
    public async Task<IActionResult> OnPostMoveAsync(long ruleId, int delta)
    {
        await _groups.MoveAsync(Id, ruleId, delta);
        return RedirectToPage("Edit", new { id = Id });
    }

    public async Task<IActionResult> OnPostAddAsync(long ruleId)
    {
        await _groups.AddRuleAsync(Id, ruleId);
        return RedirectToPage("Edit", new { id = Id });
    }

    public async Task<IActionResult> OnPostRemoveAsync(long ruleId)
    {
        await _groups.RemoveRuleAsync(Id, ruleId);
        return RedirectToPage("Edit", new { id = Id });
    }

    private void SetBreadcrumb()
        => ViewData["Breadcrumb"] = IsEdit ? _l["System / Import tasks / Group"].Value : _l["System / Import tasks / New group"].Value;

    private async Task LoadAsync()
    {
        StorageLocationOptions = (await _db.StorageLocations.AsNoTracking()
                .Where(s => s.UpdateState != UpdateState.Deleted).OrderBy(s => s.Name).Select(s => new { s.Id, s.Name }).ToListAsync())
            .Select(s => new SelectListItem(s.Name, s.Id.ToString())).ToList();
        var connections = await _db.Connections.AsNoTracking()
            .Where(c => c.UpdateState != UpdateState.Deleted).OrderBy(c => c.Name).Select(c => new { c.Id, c.Name, c.Kind }).ToListAsync();
        MailConnectionOptions = connections.Where(c => c.Kind is ConnectionKind.Imap or ConnectionKind.Pop3)
            .Select(c => new SelectListItem($"{c.Name} ({c.Kind})", c.Id.ToString())).ToList();
        SmbConnectionOptions = connections.Where(c => c.Kind == ConnectionKind.Smb)
            .Select(c => new SelectListItem(c.Name, c.Id.ToString())).ToList();
        UserOptions = (await _db.Users.AsNoTracking()
                .Where(u => u.IsActive).OrderBy(u => u.DisplayName).Select(u => new { u.Id, u.DisplayName, u.Username }).ToListAsync())
            .Select(u => new SelectListItem(string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName, u.Id.ToString())).ToList();
        RecipientOptions = (await _db.Recipients.AsNoTracking()
                .Where(r => r.UpdateState != UpdateState.Deleted).OrderBy(r => r.Name).Select(r => new { r.Id, r.Name }).ToListAsync())
            .Select(r => new SelectListItem(r.Name, r.Id.ToString())).ToList();
        ProjectOptions = (await _db.Projects.AsNoTracking()
                .Where(p => p.UpdateState != UpdateState.Deleted).OrderBy(p => p.Name).Select(p => new { p.Id, p.Name }).ToListAsync())
            .Select(p => new SelectListItem(p.Name, p.Id.ToString())).ToList();
        TagOptions = (await _db.Tags.AsNoTracking()
                .Where(t => t.UpdateState != UpdateState.Deleted).OrderBy(t => t.Name).Select(t => new { t.Id, t.Name }).ToListAsync())
            .Select(t => new SelectListItem(t.Name, t.Id.ToString())).ToList();

        if (!IsEdit)
        {
            return;
        }

        var rules = await _db.ImportTasks.AsNoTracking()
            .Where(t => t.GroupId == Id && t.UpdateState != UpdateState.Deleted)
            .OrderBy(t => t.Priority).ThenBy(t => t.Id)
            .Select(t => new { t.Id, t.Name, t.Type, t.IsEnabled })
            .ToListAsync();
        var ids = rules.Select(r => r.Id).ToList();
        var latest = (await _db.TaskRuns.AsNoTracking()
                .Where(r => r.Kind == TaskRunKind.Import && ids.Contains(r.TaskId))
                .Select(r => new { r.TaskId, r.State, r.StartedAt }).ToListAsync())
            .GroupBy(r => r.TaskId).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.StartedAt).First());
        Members = rules.Select(r =>
        {
            latest.TryGetValue(r.Id, out var run);
            return new Member(r.Id, r.Name, r.Type, r.IsEnabled, run?.State, run?.StartedAt);
        }).ToList();

        SingleRules = (await _db.ImportTasks.AsNoTracking()
                .Where(t => t.GroupId == null && t.UpdateState != UpdateState.Deleted).OrderBy(t => t.Name)
                .Select(t => new { t.Id, t.Name }).ToListAsync())
            .Select(t => (t.Id, t.Name)).ToList();
    }
}
