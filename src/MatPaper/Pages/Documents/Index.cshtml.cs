using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using MatPaper.Configuration;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Barcodes;
using MatPaper.Services.Recognition;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.Documents;

public class IndexModel : PageModel
{
    private const int GalleryPageSize = 24;
    private const int ListPageSize = 50;
    private const string ViewCookie = "mp_documents_view";

    private readonly AppDbContext _db;
    private readonly CurrentUser _currentUser;
    private readonly IStringLocalizer<SharedResource> _l;
    private readonly Fmt _fmt;
    private readonly BarcodeOptions _barcodes;
    private readonly DocumentExporter _exporter;

    public IndexModel(AppDbContext db, CurrentUser currentUser, IStringLocalizer<SharedResource> l, Fmt fmt, AppConfig config, DocumentExporter exporter)
    {
        _exporter = exporter;
        _db = db;
        _currentUser = currentUser;
        _l = l;
        _fmt = fmt;
        _barcodes = config.ResolveBarcodeOptions();
    }

    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    /// <summary>Who the documents are for; 0 = nobody.</summary>
    [BindProperty(SupportsGet = true)]
    public long[] RecipientIds { get; set; } = Array.Empty<long>();

    [BindProperty(SupportsGet = true)]
    public long[] CorrespondentIds { get; set; } = Array.Empty<long>();

    [BindProperty(SupportsGet = true)]
    public long[] DocumentTypeIds { get; set; } = Array.Empty<long>();

    [BindProperty(SupportsGet = true)]
    public long[] TagIds { get; set; } = Array.Empty<long>();

    [BindProperty(SupportsGet = true)]
    public long[] ProjectIds { get; set; } = Array.Empty<long>();

    [BindProperty(SupportsGet = true)]
    public long[] StorageLocationIds { get; set; } = Array.Empty<long>();

    [BindProperty(SupportsGet = true)]
    public DateTime? DateFrom { get; set; }

    [BindProperty(SupportsGet = true)]
    public DateTime? DateTo { get; set; }

    [BindProperty(SupportsGet = true)]
    public string Sort { get; set; } = "added";

    /// <summary>Ownership scope: all | mine | shared | common.</summary>
    [BindProperty(SupportsGet = true)]
    public string Scope { get; set; } = "all";

    /// <summary>Review state: all | pending | reviewed | ignored | deleted.</summary>
    [BindProperty(SupportsGet = true)]
    public string Review { get; set; } = "all";

    /// <summary>Archive number: all | with | without.</summary>
    [BindProperty(SupportsGet = true)]
    public string Asn { get; set; } = "all";

    /// <summary>Only the numbers of this number range (its letters); empty: all of them. Offered as soon as there are several ranges.</summary>
    [BindProperty(SupportsGet = true)]
    public string? AsnRange { get; set; }

    public IReadOnlyList<ArchiveNumberRange> AsnRanges => _barcodes.Ranges;

    /// <summary>Only the documents whose archive number lies in this range (a binder holds the numbers 100 to 199).</summary>
    [BindProperty(SupportsGet = true)]
    public long? AsnFrom { get; set; }

    [BindProperty(SupportsGet = true)]
    public long? AsnTo { get; set; }

    /// <summary>Amount: all | with | without.</summary>
    [BindProperty(SupportsGet = true)]
    public string Amount { get; set; } = "all";

    [BindProperty(SupportsGet = true)]
    public int PageNumber { get; set; } = 1;

    /// <summary>"gallery" or "list". Set with the switch above the list; the choice is kept in a cookie.</summary>
    [BindProperty(SupportsGet = true)]
    public string? View { get; set; }

    public bool ListView => View == "list";

    private int PageSize => ListView ? ListPageSize : GalleryPageSize;

    public IReadOnlyList<Document> Rows { get; private set; } = Array.Empty<Document>();
    public int TotalCount { get; private set; }
    public int TotalPages { get; private set; }

    public IReadOnlyList<Recipient> Recipients { get; private set; } = Array.Empty<Recipient>();

    /// <summary>Without any recipient the list says nothing about them.</summary>
    public bool HasRecipients => Recipients.Count > 0;

    public IReadOnlyList<Correspondent> Correspondents { get; private set; } = Array.Empty<Correspondent>();
    public IReadOnlyList<DocumentType> DocumentTypes { get; private set; } = Array.Empty<DocumentType>();
    public IReadOnlyList<Tag> Tags { get; private set; } = Array.Empty<Tag>();
    public IReadOnlyList<Project> Projects { get; private set; } = Array.Empty<Project>();
    public IReadOnlyList<StorageLocation> StorageLocations { get; private set; } = Array.Empty<StorageLocation>();

    public FilterChipBar Filters { get; private set; } = FilterChipBar.Empty;

    /// <summary>The archive number feature is switched on (System, Archive numbers): only then the list shows anything of it.</summary>
    public bool AsnEnabled => _barcodes.Enabled;

    /// <summary>The archive number of a document as it is written on its label (ASN 00017), or null when it has none (or the feature is off).</summary>
    public string? AsnText(Document document)
        => AsnEnabled && document.ArchiveSerialNumber is long number ? _barcodes.AsnReadable(document.ArchiveNumberPrefix, number) : null;

    /// <summary>Whether the signed-in user may publish a link to the document (its owner, or an administrator).</summary>
    public bool CanShare(Document document) => DocumentAccess.IsOwnerOrAdmin(document, _currentUser.UserId, _currentUser.IsAdmin);

    /// <summary>True while the list shows the bin instead of the archive.</summary>
    public bool ShowingDeleted => string.Equals(Review, "deleted", StringComparison.OrdinalIgnoreCase);

    /// <summary>The sums of everything the filter finds (one row per currency).</summary>
    public DocumentTotals Totals { get; private set; } = DocumentTotals.Empty;

    /// <summary>The documents of the archive without an amount, where an administrator who looks at them can have the amounts read.</summary>
    public int AmountsToRead { get; private set; }

    /// <summary>The address of the export of the current filter.</summary>
    public string ExportUrl(string format)
        => Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(FilterUrl.Without(Request, "handler", "format"), new Dictionary<string, string?> { ["handler"] = "Export", ["format"] = format });

    /// <summary>The filter the page shows, as the shared record.</summary>
    private DocumentFilter Filter => new()
    {
        Search = Search,
        RecipientIds = RecipientIds,
        CorrespondentIds = CorrespondentIds,
        DocumentTypeIds = DocumentTypeIds,
        TagIds = TagIds,
        ProjectIds = ProjectIds,
        StorageLocationIds = StorageLocationIds,
        DateFrom = DateFrom,
        DateTo = DateTo,
        Scope = Scope,
        Review = Review,
        Asn = Asn,
        AsnRange = AsnRange,
        AsnFrom = AsnFrom,
        AsnTo = AsnTo,
        Amount = Amount,
        Sort = Sort,
    };

    /// <summary>
    /// Undoes a soft delete. The file was left in its storage location, so the document is
    /// simply visible again; a staged document whose file was removed cannot come back.
    /// </summary>
    public async Task<IActionResult> OnPostRestoreAsync(long id, [FromServices] DocumentActions actions, CancellationToken ct)
    {
        var document = await _db.Documents
            .FirstOrDefaultAsync(d => d.Id == id && d.UpdateState == UpdateState.Deleted, ct);

        if (document is null || !DocumentAccess.IsOwnerOrAdmin(document, _currentUser.UserId, _currentUser.IsAdmin))
        {
            this.Notify(_l["You are not allowed to change this document."].Value, NoticeKind.Warn);
            return RedirectToPage(new { Review });
        }

        // the number of its paper may have been given to another document while this one was in the bin
        var restored = await actions.RestoreAsync(document, ct);
        if (!restored.Restored)
        {
            this.Notify(_l["\"{0}\" cannot be restored: its file was deleted with it.", document.Title].Value, NoticeKind.Warn);
            return RedirectToPage(new { Review });
        }

        this.Notify(_l["\"{0}\" restored.", document.Title].Value
            + (restored.NumberLost is { } lost ? " " + _l["Its archive number {0} belongs to another document now: it is back without a number.", _barcodes.AsnShort(lost.Prefix, lost.Number)].Value : string.Empty));
        return RedirectToPage(new { Review });
    }

    /// <summary>Reads the amounts of the documents already in the archive again (only the sure ones; in the background).</summary>
    public async Task<IActionResult> OnPostReadAmountsAsync([FromServices] RecognitionJobs jobs, CancellationToken ct)
    {
        if (!_currentUser.IsAdmin)
        {
            return Forbid();
        }

        this.Notify(_l["{0} documents are being checked.", await jobs.QueueAmountsAsync(ct)].Value);
        return RedirectToPage(new { Amount = "without" });
    }

    /// <summary>
    /// The documents of the current filter as a ZIP: the files (with the XML of e-invoices) and a table of them (<c>format=zip</c>), or the
    /// table alone (<c>format=csv</c>). Everything the filter finds, not just the page on screen.
    /// </summary>
    public async Task<IActionResult> OnGetExportAsync(string? format, CancellationToken ct)
    {
        var filtered = DocumentQuery.Where(_db.Documents.AsNoTracking().AccessibleTo(_currentUser), Filter, _currentUser.UserId, _barcodes);
        var sorted = DocumentQuery.Sort(filtered, Filter with { Sort = Sort == "added" ? "oldest" : Sort }, _barcodes);
        var csvOnly = string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase);

        var count = await filtered.CountAsync(ct);
        if (count == 0)
        {
            this.Notify(_l["No documents match your criteria."].Value, NoticeKind.Warn);
            return Redirect(FilterUrl.Without(Request, "handler", "format"));
        }

        if (!csvOnly && count > DocumentExporter.MaxDocuments)
        {
            this.Notify(_l["At most {0} documents fit in one export; narrow the filter (for example to one year).", DocumentExporter.MaxDocuments].Value, NoticeKind.Warn);
            return Redirect(FilterUrl.Without(Request, "handler", "format"));
        }

        var name = "MatPaper-" + _fmt.ToLocal(DateTime.UtcNow).ToString("yyyy-MM-dd-HHmm", global::System.Globalization.CultureInfo.InvariantCulture);
        if (csvOnly)
        {
            var table = await _exporter.WriteCsvAsync(sorted, ct);
            return File(table, "text/csv; charset=utf-8", name + ".csv");
        }

        var zip = await _exporter.WriteZipAsync(sorted, ct);
        return File(zip, "application/zip", name + ".zip");
    }

    public async Task OnGetAsync([FromServices] RecognitionJobs jobs)
    {
        ViewData["Breadcrumb"] = "Documents";
        if (_currentUser.IsAdmin && Amount == "without" && !ShowingDeleted)
        {
            AmountsToRead = await jobs.CountWithoutAmountAsync(HttpContext.RequestAborted);
        }

        ResolveView();
        await LoadFilterOptionsAsync();

        var filter = Filter;
        var filtered = DocumentQuery.Where(_db.Documents.AsNoTracking().AccessibleTo(_currentUser), filter, _currentUser.UserId, _barcodes);

        // the sums of the whole filter, not just of this page (the bin has none: it is not money anyone owes)
        Totals = ShowingDeleted ? DocumentTotals.Empty : await DocumentQuery.TotalsAsync(filtered, HttpContext.RequestAborted);

        var query = DocumentQuery.Sort(filtered, filter, _barcodes)
            .Include(d => d.Recipient)
            .Include(d => d.Correspondent)
            .Include(d => d.DocumentType)
            .Include(d => d.Project)
            .Include(d => d.DocumentTags).ThenInclude(dt => dt.Tag);

        TotalCount = ShowingDeleted ? await query.CountAsync() : Totals.Count;
        TotalPages = TotalCount == 0 ? 1 : (int)Math.Ceiling(TotalCount / (double)PageSize);

        if (PageNumber < 1)
        {
            PageNumber = 1;
        }
        if (PageNumber > TotalPages)
        {
            PageNumber = TotalPages;
        }

        Rows = await query
            .Skip((PageNumber - 1) * PageSize)
            .Take(PageSize)
            .ToListAsync();

        BuildActiveFilters();
    }

    /// <summary>A view picked with the switch is used and remembered; without one the remembered view applies.</summary>
    private void ResolveView()
    {
        if (View is "gallery" or "list")
        {
            Response.Cookies.Append(ViewCookie, View, new CookieOptions
            {
                Expires = DateTimeOffset.UtcNow.AddYears(1),
                IsEssential = true,
                HttpOnly = true,
                SameSite = SameSiteMode.Lax
            });
            return;
        }

        View = Request.Cookies[ViewCookie] == "list" ? "list" : "gallery";
    }

    private void BuildActiveFilters()
    {
        var req = Request;
        var chips = new List<FilterChip>();

        if (!string.IsNullOrWhiteSpace(Search))
        {
            chips.Add(new FilterChip($"{_l["Search"]}: {Search}", FilterUrl.Without(req, "Search")));
        }

        var scopeLabel = Scope switch
        {
            "mine" => _l["Mine"].Value,
            "shared" => _l["Shared with me"].Value,
            "common" => _l["Common area"].Value,
            _ => null
        };
        if (scopeLabel != null)
        {
            chips.Add(new FilterChip($"{_l["Scope"]}: {scopeLabel}", FilterUrl.Without(req, "Scope")));
        }

        if (AsnEnabled && Asn is "with" or "without")
        {
            chips.Add(new FilterChip($"{_l["Archive number"]}: {(Asn == "with" ? _l["With a number"].Value : _l["Without a number"].Value)}", FilterUrl.Without(req, "Asn")));
        }

        if (AsnEnabled && _barcodes.FindRange(AsnRange) is { } range)
        {
            chips.Add(new FilterChip($"{_l["Number range"]}: {range.Label}", FilterUrl.Without(req, "AsnRange")));
        }

        if (AsnEnabled && AsnFrom is long fromNumber)
        {
            chips.Add(new FilterChip($"{_l["Archive number from"]}: {fromNumber}", FilterUrl.Without(req, "AsnFrom")));
        }
        if (AsnEnabled && AsnTo is long toNumber)
        {
            chips.Add(new FilterChip($"{_l["Archive number to"]}: {toNumber}", FilterUrl.Without(req, "AsnTo")));
        }

        if (Amount is "with" or "without")
        {
            chips.Add(new FilterChip($"{_l["Amount"]}: {(Amount == "with" ? _l["With an amount"].Value : _l["Without an amount"].Value)}", FilterUrl.Without(req, "Amount")));
        }

        var reviewLabel = Review switch
        {
            "pending" => _l["Needs review"].Value,
            "reviewed" => _l["Reviewed"].Value,
            "ignored" => _l["Ignored"].Value,
            "deleted" => _l["Deleted"].Value,
            _ => null
        };
        if (reviewLabel != null)
        {
            chips.Add(new FilterChip($"{_l["Review"]}: {reviewLabel}", FilterUrl.Without(req, "Review")));
        }

        foreach (var id in RecipientIds)
        {
            var name = id == 0 ? _l["None"].Value : Recipients.FirstOrDefault(r => r.Id == id)?.Name ?? id.ToString();
            chips.Add(new FilterChip($"{_l["Recipient"]}: {name}", FilterUrl.WithoutValue(req, "RecipientIds", id.ToString())));
        }
        foreach (var id in CorrespondentIds)
        {
            var name = id == 0 ? _l["None"].Value : Correspondents.FirstOrDefault(c => c.Id == id)?.Name ?? id.ToString();
            chips.Add(new FilterChip($"{_l["Correspondent"]}: {name}", FilterUrl.WithoutValue(req, "CorrespondentIds", id.ToString())));
        }
        foreach (var id in DocumentTypeIds)
        {
            var name = id == 0 ? _l["None"].Value : DocumentTypes.FirstOrDefault(t => t.Id == id)?.Name ?? id.ToString();
            chips.Add(new FilterChip($"{_l["Type"]}: {name}", FilterUrl.WithoutValue(req, "DocumentTypeIds", id.ToString())));
        }
        foreach (var id in TagIds)
        {
            var name = id == 0 ? _l["None"].Value : Tags.FirstOrDefault(t => t.Id == id)?.Name ?? id.ToString();
            chips.Add(new FilterChip($"{_l["Tag"]}: {name}", FilterUrl.WithoutValue(req, "TagIds", id.ToString())));
        }
        foreach (var id in ProjectIds)
        {
            var name = id == 0 ? _l["None"].Value : Projects.FirstOrDefault(p => p.Id == id)?.Name ?? id.ToString();
            chips.Add(new FilterChip($"{_l["Project"]}: {name}", FilterUrl.WithoutValue(req, "ProjectIds", id.ToString())));
        }
        foreach (var id in StorageLocationIds)
        {
            var name = StorageLocations.FirstOrDefault(s => s.Id == id)?.Name ?? id.ToString();
            chips.Add(new FilterChip($"{_l["Location"]}: {name}", FilterUrl.WithoutValue(req, "StorageLocationIds", id.ToString())));
        }

        if (DateFrom.HasValue)
        {
            chips.Add(new FilterChip($"{_l["From"]}: {_fmt.Date(DateFrom)}", FilterUrl.Without(req, "DateFrom")));
        }
        if (DateTo.HasValue)
        {
            chips.Add(new FilterChip($"{_l["To"]}: {_fmt.Date(DateTo)}", FilterUrl.Without(req, "DateTo")));
        }

        Filters = new FilterChipBar(chips, FilterUrl.ClearAll(req));
    }

    private async Task LoadFilterOptionsAsync()
    {
        Recipients = await _db.Recipients.AsNoTracking()
            .Where(r => r.UpdateState != UpdateState.Deleted)
            .OrderBy(r => r.Name)
            .ToListAsync();

        Correspondents = await _db.Correspondents.AsNoTracking()
            .Where(c => c.UpdateState != UpdateState.Deleted)
            .OrderBy(c => c.Name)
            .ToListAsync();

        DocumentTypes = await _db.DocumentTypes.AsNoTracking()
            .Where(t => t.UpdateState != UpdateState.Deleted)
            .OrderBy(t => t.Name)
            .ToListAsync();

        Tags = await _db.Tags.AsNoTracking()
            .Where(t => t.UpdateState != UpdateState.Deleted)
            .OrderBy(t => t.Name)
            .ToListAsync();

        Projects = await _db.Projects.AsNoTracking()
            .Where(p => p.UpdateState != UpdateState.Deleted)
            .AccessibleTo(_currentUser)
            .OrderBy(p => p.Name)
            .ToListAsync();

        StorageLocations = await _db.StorageLocations.AsNoTracking()
            .Where(s => s.UpdateState != UpdateState.Deleted)
            .OrderBy(s => s.Name)
            .ToListAsync();
    }
}
