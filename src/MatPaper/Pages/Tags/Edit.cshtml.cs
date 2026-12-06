using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using MatPaper.Data;
using MatPaper.Services;

namespace MatPaper.Pages.Tags;

public class EditModel : PageModel
{
    private const string DefaultColor = "#808080";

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
        public string? Color { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        SetBreadcrumb();

        if (IsEdit)
        {
            var tag = await _db.Tags
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == Id && t.UpdateState != UpdateState.Deleted);
            if (tag == null)
            {
                return NotFound();
            }

            Input = new InputModel
            {
                Name = tag.Name,
                Color = string.IsNullOrWhiteSpace(tag.Color) ? DefaultColor : tag.Color
            };
        }
        else
        {
            Input.Color = DefaultColor;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync([FromServices] NameService names)
    {
        SetBreadcrumb();

        var saved = await names.SaveTagAsync(IsEdit ? Id : null, new NameInput { Name = Input.Name ?? string.Empty, Color = Input.Color ?? string.Empty },
            HttpContext.RequestAborted);
        return this.Refused(saved.Refusal) ?? RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostDeleteAsync([FromServices] NameService names)
    {
        if (!IsEdit)
        {
            return RedirectToPage("Index");
        }

        return this.Refused(await names.DeleteTagAsync(Id, HttpContext.RequestAborted)) ?? RedirectToPage("Index");
    }

    private void SetBreadcrumb()
    {
        ViewData["Breadcrumb"] = IsEdit ? "Tags / Edit" : "Tags / New";
    }
}
