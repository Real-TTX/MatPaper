using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using MatPaper.Data;
using MatPaper.Services;

namespace MatPaper.Pages.System.DocumentTypes;

public class EditModel : PageModel
{
    private readonly AppDbContext _db;

    public EditModel(AppDbContext db)
    {
        _db = db;
    }

    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id != 0;

    public class InputModel
    {
        public string Name { get; set; } = string.Empty;
        public string? MatchPattern { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        SetBreadcrumb();

        if (IsEdit)
        {
            var entity = await _db.DocumentTypes
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == Id && t.UpdateState != UpdateState.Deleted);
            if (entity == null)
            {
                return NotFound();
            }

            Input = new InputModel { Name = entity.Name, MatchPattern = entity.MatchPattern };
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync([FromServices] NameService names)
    {
        SetBreadcrumb();

        var saved = await names.SaveDocumentTypeAsync(IsEdit ? Id : null,
            new NameInput { Name = Input.Name ?? string.Empty, MatchPattern = Input.MatchPattern ?? string.Empty }, HttpContext.RequestAborted);
        return this.Refused(saved.Refusal) ?? RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostDeleteAsync([FromServices] NameService names)
    {
        if (!IsEdit)
        {
            return RedirectToPage("Index");
        }

        return this.Refused(await names.DeleteDocumentTypeAsync(Id, HttpContext.RequestAborted)) ?? RedirectToPage("Index");
    }

    private void SetBreadcrumb()
    {
        ViewData["Breadcrumb"] = IsEdit ? "System / Document types / Edit" : "System / Document types / New";
    }
}
