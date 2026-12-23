using MatPaper.Data;
using MatPaper.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.Recipients;

/// <summary>One recipient: who it is, by what a document tells it, and what its documents get. Checks and saving live in <see cref="RecipientService"/> (shared with the API).</summary>
[Authorize("AdminOnly")]
public class EditModel(AppDbContext db, CurrentUser currentUser, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id != 0;

    /// <summary>The stored name: what is being typed is no heading yet.</summary>
    public string Heading { get; private set; } = string.Empty;

    public IReadOnlyList<SelectListItem> TagOptions { get; private set; } = [];
    public IReadOnlyList<SelectListItem> ProjectOptions { get; private set; } = [];
    public IReadOnlyList<SelectListItem> StorageLocationOptions { get; private set; } = [];

    /// <summary>The fields of the form, named as in <see cref="RecipientInput"/>: a refusal lands at its field.</summary>
    public class InputModel
    {
        public string? Name { get; set; }
        public RecipientKind Kind { get; set; }
        public string? OtherNames { get; set; }
        public string? Address { get; set; }
        public string? VatIds { get; set; }
        public string? TaxNumbers { get; set; }
        public string? Ibans { get; set; }
        public string? CustomerNumbers { get; set; }
        public string? Emails { get; set; }
        public string? Notes { get; set; }
        public long[] TagIds { get; set; } = [];
        public long? ProjectId { get; set; }
        public long? StorageLocationId { get; set; }
    }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (IsEdit)
        {
            var recipient = await db.Recipients.AsNoTracking().FirstOrDefaultAsync(r => r.Id == Id && r.UpdateState != UpdateState.Deleted, ct);
            if (recipient is null)
            {
                return NotFound();
            }

            Input = new InputModel
            {
                Name = recipient.Name,
                Kind = recipient.Kind,
                OtherNames = recipient.OtherNames,
                Address = recipient.Address,
                VatIds = recipient.VatIds,
                TaxNumbers = recipient.TaxNumbers,
                Ibans = recipient.Ibans,
                CustomerNumbers = recipient.CustomerNumbers,
                Emails = recipient.Emails,
                Notes = recipient.Notes,
                TagIds = [.. ImportGroupDefaults.ParseTagIds(recipient.TagIds)],
                ProjectId = recipient.ProjectId,
                StorageLocationId = recipient.StorageLocationId,
            };
        }

        await LoadAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync([FromServices] RecipientService recipients, CancellationToken ct)
    {
        // the page sends every field: an empty one removes it
        var saved = await recipients.SaveAsync(IsEdit ? Id : null, new RecipientInput
        {
            Name = Input.Name ?? string.Empty,
            Kind = Input.Kind,
            OtherNames = Input.OtherNames ?? string.Empty,
            Address = Input.Address ?? string.Empty,
            VatIds = Input.VatIds ?? string.Empty,
            TaxNumbers = Input.TaxNumbers ?? string.Empty,
            Ibans = Input.Ibans ?? string.Empty,
            CustomerNumbers = Input.CustomerNumbers ?? string.Empty,
            Emails = Input.Emails ?? string.Empty,
            Notes = Input.Notes ?? string.Empty,
            TagIds = Input.TagIds,
            ProjectId = Input.ProjectId ?? 0,
            StorageLocationId = Input.StorageLocationId ?? 0,
        }, ct);

        if (saved.Refusal is not null)
        {
            await LoadAsync(ct);
            return this.Refused(saved.Refusal)!;
        }

        this.Notify(l["Saved"].Value);
        return RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostDeleteAsync([FromServices] RecipientService recipients, CancellationToken ct)
        => IsEdit && this.Refused(await recipients.DeleteAsync(Id, ct)) is { } refused ? refused : RedirectToPage("Index");

    private async Task LoadAsync(CancellationToken ct)
    {
        if (IsEdit)
        {
            Heading = await db.Recipients.AsNoTracking().Where(r => r.Id == Id).Select(r => r.Name).FirstOrDefaultAsync(ct) ?? string.Empty;
        }

        TagOptions = await db.Tags.AsNoTracking().Where(t => t.UpdateState != UpdateState.Deleted).OrderBy(t => t.Name)
            .Select(t => new SelectListItem(t.Name, t.Id.ToString())).ToListAsync(ct);
        ProjectOptions = await db.Projects.AsNoTracking().Where(p => p.UpdateState != UpdateState.Deleted).AccessibleTo(currentUser).OrderBy(p => p.Name)
            .Select(p => new SelectListItem(p.Name, p.Id.ToString())).ToListAsync(ct);
        StorageLocationOptions = await db.StorageLocations.AsNoTracking().Where(s => s.UpdateState != UpdateState.Deleted).OrderBy(s => s.Name)
            .Select(s => new SelectListItem(s.Name, s.Id.ToString())).ToListAsync(ct);
    }
}
