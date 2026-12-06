using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using MatPaper.Data;
using MatPaper.Services;

namespace MatPaper.Pages.Correspondents;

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
        public string? Email { get; set; }
        public string? Phone { get; set; }
        public string? Address { get; set; }
        public string? Notes { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        SetBreadcrumb();

        if (IsEdit)
        {
            var correspondent = await _db.Correspondents
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == Id && c.UpdateState != UpdateState.Deleted);
            if (correspondent == null)
            {
                return NotFound();
            }

            Input = new InputModel
            {
                Name = correspondent.Name,
                MatchPattern = correspondent.MatchPattern,
                Email = correspondent.Email,
                Phone = correspondent.Phone,
                Address = correspondent.Address,
                Notes = correspondent.Notes
            };
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync([FromServices] NameService names)
    {
        SetBreadcrumb();

        // the page sends every field: an empty one removes it
        var saved = await names.SaveCorrespondentAsync(IsEdit ? Id : null, new NameInput
        {
            Name = Input.Name ?? string.Empty,
            MatchPattern = Input.MatchPattern ?? string.Empty,
            Email = Input.Email ?? string.Empty,
            Phone = Input.Phone ?? string.Empty,
            Address = Input.Address ?? string.Empty,
            Notes = Input.Notes ?? string.Empty,
        }, HttpContext.RequestAborted);

        return this.Refused(saved.Refusal) ?? RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostDeleteAsync([FromServices] NameService names)
    {
        if (!IsEdit)
        {
            return RedirectToPage("Index");
        }

        return this.Refused(await names.DeleteCorrespondentAsync(Id, HttpContext.RequestAborted)) ?? RedirectToPage("Index");
    }

    private void SetBreadcrumb()
    {
        ViewData["Breadcrumb"] = IsEdit ? "Correspondents / Edit" : "Correspondents / New";
    }
}
