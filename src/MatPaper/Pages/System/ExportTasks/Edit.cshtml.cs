using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using MatPaper.Data;
using MatPaper.Services;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.System.ExportTasks;

/// <summary>The editor of an export rule or a backup. Checks, saving and the actions live in <see cref="ExportTaskService"/> (shared with the API).</summary>
public class EditModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly ExportTaskService _tasks;
    private readonly IStringLocalizer<SharedResource> _l;

    public EditModel(AppDbContext db, ExportTaskService tasks, IStringLocalizer<SharedResource> l)
    {
        _db = db;
        _tasks = tasks;
        _l = l;
    }

    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id != 0;

    /// <summary>The "Runs" block: run now and latest runs. Null for a new task.</summary>
    public TaskRunsPanel? Runs { get; private set; }

    private async Task LoadRunsAsync()
    {
        if (IsEdit)
        {
            Runs = new TaskRunsPanel(
                TaskRunKind.Export, Id, $"/System/ExportTasks/Edit?id={Id}&handler=Run", _l["Run now"].Value,
                null, null, await TaskRunsPanel.LoadRunsAsync(_db, TaskRunKind.Export, Id));
        }
    }

    public List<SelectListItem> TypeOptions => new()
    {
        new SelectListItem(_l["Export documents"].Value, ((int)ExportTaskType.Export).ToString()),
        new SelectListItem(_l["Full backup"].Value, ((int)ExportTaskType.Backup).ToString())
    };

    public List<SelectListItem> LocationOptions { get; private set; } = new();
    public List<SelectListItem> UserOptions { get; private set; } = new();
    public List<SelectListItem> ProjectOptions { get; private set; } = new();
    public List<SelectListItem> RecipientOptions { get; private set; } = new();
    public List<SelectListItem> CorrespondentOptions { get; private set; } = new();
    public List<SelectListItem> DocumentTypeOptions { get; private set; } = new();
    public List<SelectListItem> TagOptions { get; private set; } = new();

    [BindProperty]
    public long[] TagIds { get; set; } = Array.Empty<long>();

    private async Task LoadOptionsAsync()
    {
        static List<SelectListItem> Items(IEnumerable<(long Id, string Name)> rows) => rows.Select(r => new SelectListItem(r.Name, r.Id.ToString())).ToList();
        LocationOptions = Items((await _db.StorageLocations.AsNoTracking().Where(x => x.UpdateState != UpdateState.Deleted).OrderBy(x => x.Name).Select(x => new { x.Id, x.Name }).ToListAsync()).Select(x => (x.Id, x.Name)));
        UserOptions = Items((await _db.Users.AsNoTracking().Where(u => u.IsActive).OrderBy(u => u.DisplayName).Select(u => new { u.Id, u.DisplayName, u.Username }).ToListAsync()).Select(u => (u.Id, string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName)));
        ProjectOptions = Items((await _db.Projects.AsNoTracking().Where(x => x.UpdateState != UpdateState.Deleted).OrderBy(x => x.Name).Select(x => new { x.Id, x.Name }).ToListAsync()).Select(x => (x.Id, x.Name)));
        RecipientOptions = Items((await _db.Recipients.AsNoTracking().Where(x => x.UpdateState != UpdateState.Deleted).OrderBy(x => x.Name).Select(x => new { x.Id, x.Name }).ToListAsync()).Select(x => (x.Id, x.Name)));
        CorrespondentOptions = Items((await _db.Correspondents.AsNoTracking().Where(x => x.UpdateState != UpdateState.Deleted).OrderBy(x => x.Name).Select(x => new { x.Id, x.Name }).ToListAsync()).Select(x => (x.Id, x.Name)));
        DocumentTypeOptions = Items((await _db.DocumentTypes.AsNoTracking().Where(x => x.UpdateState != UpdateState.Deleted).OrderBy(x => x.Name).Select(x => new { x.Id, x.Name }).ToListAsync()).Select(x => (x.Id, x.Name)));
        TagOptions = Items((await _db.Tags.AsNoTracking().Where(x => x.UpdateState != UpdateState.Deleted).OrderBy(x => x.Name).Select(x => new { x.Id, x.Name }).ToListAsync()).Select(x => (x.Id, x.Name)));
    }


    /// <summary>The fields of the editor (<see cref="ExportTaskForm"/>, shared with the API).</summary>
    public class InputModel : ExportTaskForm
    {
    }

    public async Task<IActionResult> OnGetAsync()
    {
        SetBreadcrumb();

        if (IsEdit)
        {
            var entity = await _tasks.FindAsync(Id);
            if (entity == null)
            {
                return NotFound();
            }

            Input = new InputModel();
            TagIds = ExportTaskService.Load(entity, Input);
        }

        await LoadOptionsAsync();
        await LoadRunsAsync();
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

            await LoadOptionsAsync();
            await LoadRunsAsync();
            return Page();
        }

        return IsEdit ? RedirectToPage("Details", new { id = Id }) : RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostRunAsync()
    {
        if (!IsEdit)
        {
            return RedirectToPage("Index");
        }

        var entity = await _tasks.FindAsync(Id);
        if (entity == null || await _tasks.RunAsync(Id) == TaskActionOutcome.NotFound)
        {
            return NotFound();
        }

        this.Notify(_l["Export task \"{0}\" queued to run now.", entity.Name].Value);
        return RedirectToPage("Details", new { id = Id });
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

    private void SetBreadcrumb()
    {
        ViewData["Breadcrumb"] = IsEdit
            ? "System / Export tasks / Edit"
            : "System / Export tasks / New";
    }
}
