using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using MatPaper.Data;
using MatPaper.Services;

namespace MatPaper.Pages.Projects;

public class EditModel : PageModel
{
    private const string DefaultColor = "#808080";

    private readonly AppDbContext _db;
    private readonly CurrentUser _currentUser;

    public EditModel(AppDbContext db, CurrentUser currentUser)
    {
        _db = db;
        _currentUser = currentUser;
    }

    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id != 0;

    // Ownership / sharing view state.
    public bool CanManage { get; private set; } = true;
    public bool IsCommon { get; private set; }
    public string? OwnerName { get; private set; }
    public List<UserShareView> UserShares { get; private set; } = new();
    public List<SelectListItem> ShareUserOptions { get; private set; } = new();

    /// <summary>Bound only for the "share with user" picker.</summary>
    public long? ShareUserId { get; set; }

    public record UserShareView(long ShareId, long UserId, string UserName, bool CanEdit);

    public class InputModel
    {
        public string Name { get; set; } = string.Empty;
        public string? Color { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        SetBreadcrumb();

        if (IsEdit)
        {
            var project = await _db.Projects
                .AsNoTracking()
                .Include(p => p.Owner)
                .Include(p => p.Shares).ThenInclude(s => s.User)
                .AccessibleTo(_currentUser)
                .FirstOrDefaultAsync(p => p.Id == Id && p.UpdateState != UpdateState.Deleted);
            if (project == null)
            {
                return NotFound();
            }

            Input = new InputModel
            {
                Name = project.Name,
                Color = string.IsNullOrWhiteSpace(project.Color) ? DefaultColor : project.Color
            };

            BuildAccessView(project);
        }
        else
        {
            Input.Color = DefaultColor;
        }

        return Page();
    }

    private void BuildAccessView(Project project)
    {
        CanManage = DocumentAccess.IsProjectOwnerOrAdmin(project, _currentUser.UserId, _currentUser.IsAdmin);
        IsCommon = project.IsCommon;
        OwnerName = project.Owner?.DisplayName ?? project.Owner?.Username;

        UserShares = project.Shares
            .Where(s => s.UpdateState != UpdateState.Deleted)
            .Select(s => new UserShareView(
                s.Id,
                s.UserId,
                s.User != null ? (s.User.DisplayName ?? s.User.Username) : $"#{s.UserId}",
                s.CanEdit))
            .OrderBy(s => s.UserName)
            .ToList();

        if (CanManage)
        {
            var alreadyShared = UserShares.Select(s => s.UserId).ToHashSet();
            ShareUserOptions = _db.Users
                .AsNoTracking()
                .Where(u => u.IsActive && u.Id != project.OwnerId)
                .OrderBy(u => u.DisplayName)
                .Select(u => new { u.Id, u.DisplayName, u.Username })
                .AsEnumerable()
                .Where(u => !alreadyShared.Contains(u.Id))
                .Select(u => new SelectListItem(u.DisplayName ?? u.Username, u.Id.ToString()))
                .ToList();
        }
    }

    public async Task<IActionResult> OnPostAsync([FromServices] NameService names)
    {
        SetBreadcrumb();

        var saved = await names.SaveProjectAsync(IsEdit ? Id : null, new NameInput { Name = Input.Name ?? string.Empty, Color = Input.Color ?? string.Empty },
            isCommon: null, HttpContext.RequestAborted);

        // a wrong or taken name: the page again, with its sharing
        var project = saved.Refusal is { Problem: NameProblem.Invalid or NameProblem.Taken } && IsEdit
            ? await _db.Projects.AsNoTracking().Include(p => p.Owner).Include(p => p.Shares).ThenInclude(s => s.User)
                .FirstOrDefaultAsync(p => p.Id == Id, HttpContext.RequestAborted)
            : null;
        return this.Refused(saved.Refusal, project is null ? null : () => BuildAccessView(project)) ?? RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostDeleteAsync([FromServices] NameService names)
    {
        if (!IsEdit)
        {
            return RedirectToPage("Index");
        }

        return this.Refused(await names.DeleteProjectAsync(Id, HttpContext.RequestAborted)) ?? RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostShareUserAsync(long shareUserId, bool canEdit)
    {
        var project = await LoadManageableAsync();
        if (project == null)
        {
            return NotFound();
        }

        if (!DocumentAccess.IsProjectOwnerOrAdmin(project, _currentUser.UserId, _currentUser.IsAdmin))
        {
            return Forbid();
        }

        var targetExists = await _db.Users.AnyAsync(u => u.Id == shareUserId && u.IsActive);
        if (!targetExists || shareUserId == project.OwnerId)
        {
            return RedirectToPage("Edit", new { id = Id });
        }

        var now = DateTime.UtcNow;
        var existing = await _db.ProjectShares
            .FirstOrDefaultAsync(s => s.ProjectId == Id && s.UserId == shareUserId);

        if (existing == null)
        {
            _db.ProjectShares.Add(new ProjectShare
            {
                ProjectId = Id,
                UserId = shareUserId,
                CanEdit = canEdit,
                UpdateState = UpdateState.Created,
                CreateDate = now,
                UpdateDate = now,
                CreateUserId = _currentUser.UserId,
                UpdateUserId = _currentUser.UserId
            });
        }
        else
        {
            existing.CanEdit = canEdit;
            existing.UpdateState = UpdateState.Updated;
            existing.UpdateDate = now;
            existing.UpdateUserId = _currentUser.UserId;
        }

        await _db.SaveChangesAsync();
        return RedirectToPage("Edit", new { id = Id });
    }

    public async Task<IActionResult> OnPostRevokeUserShareAsync(long shareId)
    {
        var project = await LoadManageableAsync();
        if (project == null)
        {
            return NotFound();
        }

        if (!DocumentAccess.IsProjectOwnerOrAdmin(project, _currentUser.UserId, _currentUser.IsAdmin))
        {
            return Forbid();
        }

        var share = await _db.ProjectShares
            .FirstOrDefaultAsync(s => s.Id == shareId && s.ProjectId == Id);
        if (share != null)
        {
            share.UpdateState = UpdateState.Deleted;
            share.UpdateDate = DateTime.UtcNow;
            share.UpdateUserId = _currentUser.UserId;
            await _db.SaveChangesAsync();
        }

        return RedirectToPage("Edit", new { id = Id });
    }

    public async Task<IActionResult> OnPostSetCommonAsync(bool isCommon, [FromServices] NameService names)
        => this.Refused(await names.SetProjectCommonAsync(Id, isCommon, HttpContext.RequestAborted)) ?? RedirectToPage("Edit", new { id = Id });

    private async Task<Project?> LoadManageableAsync()
    {
        if (!IsEdit)
        {
            return null;
        }

        return await _db.Projects
            .AccessibleTo(_currentUser)
            .FirstOrDefaultAsync(p => p.Id == Id && p.UpdateState != UpdateState.Deleted);
    }

    private void SetBreadcrumb()
    {
        ViewData["Breadcrumb"] = IsEdit ? "Projects / Edit" : "Projects / New";
    }
}
