using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Recognition;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.Recipients;

/// <summary>For whom the documents are: a list for everybody. Administrators manage the entries and may have the archive assigned.</summary>
public class IndexModel(AppDbContext db, CurrentUser currentUser, RecognitionJobs jobs, IStringLocalizer<SharedResource> l) : PageModel
{
    private const int PageSize = 20;

    public sealed record LatestDocument(long Id, string Title, DateTime Date);

    public sealed record Row(long Id, string Name, RecipientKind Kind, int Count, LatestDocument? Latest);

    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    [BindProperty(SupportsGet = true)]
    public string Sort { get; set; } = "name_asc";

    [BindProperty(SupportsGet = true)]
    public int PageNumber { get; set; } = 1;

    public bool CanEdit => currentUser.IsAdmin;

    public IReadOnlyList<Row> Rows { get; private set; } = [];
    public int TotalCount { get; private set; }
    public int TotalPages { get; private set; }
    public bool AnyRecipient { get; private set; }

    /// <summary>The documents of the archive without a recipient, as far as an administrator can have them assigned.</summary>
    public int Unassigned { get; private set; }

    public FilterChipBar Filters { get; private set; } = FilterChipBar.Empty;

    public async Task OnGetAsync(CancellationToken ct)
    {
        var all = db.Recipients.AsNoTracking().Where(r => r.UpdateState != UpdateState.Deleted);
        var query = all;
        if (!string.IsNullOrWhiteSpace(Search))
        {
            // the rest of a recipient is shown to administrators only, so nobody else finds one by it
            var (pattern, isAll) = ($"%{Search.Trim()}%", CanEdit);
            query = query.Where(r =>
                EF.Functions.ILike(r.Name, pattern) ||
                (isAll && r.OtherNames != null && EF.Functions.ILike(r.OtherNames, pattern)) ||
                (isAll && r.Address != null && EF.Functions.ILike(r.Address, pattern)) ||
                (isAll && r.Notes != null && EF.Functions.ILike(r.Notes, pattern)));
        }

        TotalCount = await query.CountAsync(ct);
        TotalPages = TotalCount == 0 ? 1 : (int)Math.Ceiling(TotalCount / (double)PageSize);
        PageNumber = Math.Clamp(PageNumber, 1, TotalPages);

        var page = await (Sort == "name_desc" ? query.OrderByDescending(r => r.Name) : query.OrderBy(r => r.Name))
            .Skip((PageNumber - 1) * PageSize)
            .Take(PageSize)
            .Select(r => new { r.Id, r.Name, r.Kind })
            .ToListAsync(ct);

        // A recipient can have half the archive: the database counts, and only the last document of each is read.
        var ids = page.Select(r => r.Id).ToList();
        var documents = db.Documents.AsNoTracking()
            .Where(d => d.UpdateState != UpdateState.Deleted && d.RecipientId != null && ids.Contains(d.RecipientId.Value))
            .AccessibleTo(currentUser)
            .InArchive();
        var stats = await documents
            .GroupBy(d => d.RecipientId!.Value)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var latest = new Dictionary<long, LatestDocument>();
        foreach (var id in stats.Keys)
        {
            latest[id] = await documents.Where(d => d.RecipientId == id)
                .OrderByDescending(d => d.DocumentDate ?? d.CreateDate).ThenByDescending(d => d.Id)
                .Select(d => new LatestDocument(d.Id, d.Title, d.DocumentDate ?? d.CreateDate))
                .FirstAsync(ct);
        }

        Rows = [.. page.Select(r => new Row(r.Id, r.Name, r.Kind, stats.GetValueOrDefault(r.Id), latest.GetValueOrDefault(r.Id)))];
        AnyRecipient = TotalCount > 0 || await all.AnyAsync(ct);
        if (CanEdit && AnyRecipient)
        {
            Unassigned = await jobs.WithoutRecipient().CountAsync(ct);
        }

        var chips = new List<FilterChip>();
        if (!string.IsNullOrWhiteSpace(Search))
        {
            chips.Add(new FilterChip($"{l["Search"]}: {Search}", FilterUrl.Without(Request, "Search")));
        }

        Filters = new FilterChipBar(chips, FilterUrl.ClearAll(Request));
    }

    /// <summary>Recognises the recipient of the documents already in the archive (only the sure ones; in the background).</summary>
    public async Task<IActionResult> OnPostAssignAsync(CancellationToken ct)
    {
        if (!currentUser.IsAdmin)
        {
            return Forbid();
        }

        this.Notify(l["{0} documents are being checked.", await jobs.QueueArchiveAsync(ct)].Value);
        return RedirectToPage("Index");
    }
}
