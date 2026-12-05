using System.Globalization;
using MatPaper.Configuration;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Barcodes;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Api;

/// <summary>
/// A request the API refuses: the status code, the field it is about and a message (the body is <c>{"errors": {field: message}}</c>). It is an
/// <see cref="ModelContextProtocol.McpException"/>, so an MCP tool hands the message to the assistant instead of a bare "an error occurred".
/// </summary>
public sealed class ApiException(int status, string field, string message) : ModelContextProtocol.McpException(message)
{
    public int Status { get; } = status;
    public string Field { get; } = field;
}

/// <summary>
/// A filter as the API and the MCP server take it: correspondents, types, tags and projects by id <em>or</em> by name (so a consumer can be
/// set up with "the tag Finanzamt" instead of an id it would have to look up), dates as days.
/// </summary>
public sealed record ApiFilter
{
    /// <summary>Full-text search (the words of the document, its title; an archive number).</summary>
    public string? Q { get; init; }
    public IReadOnlyList<string> Correspondent { get; init; } = [];
    public IReadOnlyList<string> Type { get; init; } = [];
    public IReadOnlyList<string> Tag { get; init; } = [];

    /// <summary>any (default): one of the tags; all: every one of them.</summary>
    public string? TagMatch { get; init; }
    public IReadOnlyList<string> Project { get; init; } = [];
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }

    /// <summary>archive (default: confirmed and in the inbox, not ignored), pending, reviewed, ignored, any.</summary>
    public string? Review { get; init; }

    /// <summary>with | without | all.</summary>
    public string? Amount { get; init; }

    /// <summary>mine | shared | common | all.</summary>
    public string? Scope { get; init; }
    public DateTime? ChangedSince { get; init; }

    /// <summary>added | newest | oldest | title | amount | amount_desc.</summary>
    public string? Sort { get; init; }
}

/// <summary>
/// What the API (<c>/api/v1</c>) and the MCP server (<c>/mcp</c>) do with documents, for the person the key belongs to: the same filter as
/// the document list (<see cref="DocumentQuery"/>), the same access rules (<see cref="DocumentAccess"/>), the same sums. Refusals are
/// <see cref="ApiException"/>s.
/// </summary>
public sealed class DocumentApiService
{
    public const int MaxPageSize = 500;

    private readonly AppDbContext _db;
    private readonly CurrentUser _user;
    private readonly BarcodeOptions _barcodes;
    private readonly DocumentFilingService _filing;

    public DocumentApiService(AppDbContext db, CurrentUser user, AppConfig config, DocumentFilingService filing)
    {
        _db = db;
        _user = user;
        _barcodes = config.ResolveBarcodeOptions();
        _filing = filing;
    }

    /// <summary>The key may change documents (a claim the key's authentication sets).</summary>
    public bool CanWrite => ApiKeyAuthentication.CanWrite(_user);

    /// <summary>The filter of <paramref name="input"/> with names turned into ids; an unknown name is a 400.</summary>
    public async Task<DocumentFilter> ResolveAsync(ApiFilter input, CancellationToken ct)
    {
        var review = (input.Review ?? "archive").Trim().ToLowerInvariant();
        if (review is not ("archive" or "pending" or "reviewed" or "ignored" or "any" or "all"))
        {
            throw new ApiException(400, "review", "review is archive, pending, reviewed, ignored or any.");
        }

        var amount = (input.Amount ?? "all").Trim().ToLowerInvariant();
        if (amount is not ("all" or "with" or "without"))
        {
            throw new ApiException(400, "amount", "amount is with, without or all.");
        }

        var scope = (input.Scope ?? "all").Trim().ToLowerInvariant();
        if (scope is not ("all" or "mine" or "shared" or "common"))
        {
            throw new ApiException(400, "scope", "scope is all, mine, shared or common.");
        }

        var sort = (input.Sort ?? "added").Trim().ToLowerInvariant();
        if (sort is not ("added" or "newest" or "oldest" or "title" or "amount" or "amount_desc" or "asn" or "asn_desc"))
        {
            throw new ApiException(400, "sort", "sort is added, newest, oldest, title, amount, amount_desc, asn or asn_desc.");
        }

        var tagMatch = (input.TagMatch ?? "any").Trim().ToLowerInvariant();
        if (tagMatch is not ("any" or "all"))
        {
            throw new ApiException(400, "tagMatch", "tagMatch is any or all.");
        }

        var correspondents = await IdsAsync("correspondent", input.Correspondent,
            _db.Correspondents.Where(c => c.UpdateState != UpdateState.Deleted).Select(c => new NamedRef(c.Id, c.Name)), ct);
        var types = await IdsAsync("type", input.Type,
            _db.DocumentTypes.Where(t => t.UpdateState != UpdateState.Deleted).Select(t => new NamedRef(t.Id, t.Name)), ct);
        var tags = await IdsAsync("tag", input.Tag,
            _db.Tags.Where(t => t.UpdateState != UpdateState.Deleted).Select(t => new NamedRef(t.Id, t.Name)), ct);
        var projects = await IdsAsync("project", input.Project,
            _db.Projects.Where(p => p.UpdateState != UpdateState.Deleted).AccessibleTo(_user).Select(p => new NamedRef(p.Id, p.Name)), ct);

        return new DocumentFilter
        {
            Search = string.IsNullOrWhiteSpace(input.Q) ? null : input.Q.Trim(),
            CorrespondentIds = correspondents,
            DocumentTypeIds = types,
            TagIds = tagMatch == "any" ? tags : [],
            AllTagIds = tagMatch == "all" ? tags : [],
            ProjectIds = projects,
            DateFrom = input.From?.ToDateTime(TimeOnly.MinValue),
            DateTo = input.To?.ToDateTime(TimeOnly.MinValue),
            Review = review is "archive" ? "all" : review is "all" ? "any" : review,
            Amount = amount,
            Scope = scope,
            ChangedSince = input.ChangedSince?.ToUniversalTime(),
            Sort = sort,
        };
    }

    /// <summary>One page of the documents of <paramref name="filter"/>.</summary>
    public async Task<DocumentPage> SearchAsync(DocumentFilter filter, int page, int pageSize, CancellationToken ct)
    {
        pageSize = Math.Clamp(pageSize <= 0 ? 50 : pageSize, 1, MaxPageSize);
        page = Math.Max(1, page);

        var query = Filtered(filter);
        var total = await query.CountAsync(ct);
        var rows = await Project(DocumentQuery.Sort(query, filter, _barcodes).Skip((page - 1) * pageSize).Take(pageSize)).ToListAsync(ct);
        return new DocumentPage(rows.Select(ToItem).ToList(), total, page, pageSize);
    }

    /// <summary>The sums of the documents of <paramref name="filter"/>.</summary>
    public async Task<TotalsAnswer> TotalsAsync(DocumentFilter filter, CancellationToken ct)
    {
        var totals = await DocumentQuery.TotalsAsync(Filtered(filter), ct);
        return new TotalsAnswer(totals.Count, totals.WithAmount, totals.WithoutAmount,
            totals.Currencies.Select(c => new CurrencyTotalAnswer(c.Currency, c.Count, c.Gross, c.NetComplete ? c.Net : null, c.NetComplete ? c.Tax : null)).ToList());
    }

    /// <summary>The documents of <paramref name="filter"/> that the person may see, unsorted (for the export).</summary>
    public IQueryable<Document> Filtered(DocumentFilter filter)
        => DocumentQuery.Where(_db.Documents.AsNoTracking().AccessibleTo(_user), filter, _user.UserId, _barcodes);

    /// <summary>The sort of <paramref name="filter"/> on <paramref name="query"/>.</summary>
    public IQueryable<Document> Sorted(IQueryable<Document> query, DocumentFilter filter) => DocumentQuery.Sort(query, filter, _barcodes);

    /// <summary>One document the person may see (not one in the bin), or a 404.</summary>
    public async Task<DocumentItem> GetAsync(long id, CancellationToken ct)
    {
        var row = await Project(_db.Documents.AsNoTracking().AccessibleTo(_user).Where(d => d.Id == id && d.UpdateState != UpdateState.Deleted))
            .FirstOrDefaultAsync(ct);
        return row is null ? throw NotFound() : ToItem(row);
    }

    /// <summary>The recognised text of a document.</summary>
    public async Task<string> GetTextAsync(long id, CancellationToken ct)
    {
        var found = await _db.Documents.AsNoTracking().AccessibleTo(_user)
            .Where(d => d.Id == id && d.UpdateState != UpdateState.Deleted)
            .Select(d => new { d.OcrText })
            .FirstOrDefaultAsync(ct);
        return found is null ? throw NotFound() : found.OcrText ?? string.Empty;
    }

    /// <summary>A document with its storage location, to read its file; a 404 when the person may not see it.</summary>
    public async Task<Document> FindForFileAsync(long id, CancellationToken ct)
        => await _db.Documents.AsNoTracking()
               .Include(d => d.StorageLocation).ThenInclude(s => s!.Connection)
               .AccessibleTo(_user)
               .FirstOrDefaultAsync(d => d.Id == id && d.UpdateState != UpdateState.Deleted, ct)
           ?? throw NotFound();

    /// <summary>Changes amounts, invoice number, due date and tags of a document (a key that may write, a person who may edit it).</summary>
    public async Task<DocumentItem> ChangeAsync(long id, DocumentChange change, CancellationToken ct)
    {
        if (!CanWrite)
        {
            throw new ApiException(403, string.Empty, "This key may only read. Make a key that may write.");
        }

        var document = await _db.Documents
            .Include(d => d.DocumentTags)
            .AccessibleTo(_user)
            .FirstOrDefaultAsync(d => d.Id == id && d.UpdateState != UpdateState.Deleted, ct)
            ?? throw NotFound();

        if (!await DocumentAccess.CanEditAsync(_db, document, _user.UserId, _user.IsAdmin, ct))
        {
            throw new ApiException(403, string.Empty, "You may read this document but not change it.");
        }

        var touchesAmounts = change.ClearAmounts || change.Gross is not null || change.Net is not null || change.Tax is not null
            || change.Currency is not null || change.DueDate is not null || change.InvoiceNumber is not null;
        if (touchesAmounts && document.IsEInvoice)
        {
            throw new ApiException(409, "gross", "The amounts of an e-invoice come from its data and cannot be changed.");
        }

        if (change.ClearAmounts)
        {
            document.GrossAmount = document.NetAmount = document.TaxAmount = null;
            document.Currency = null;
            document.DueDate = null;
        }

        if (change.Gross is not null || change.Net is not null || change.Tax is not null)
        {
            var complete = Money.Complete(Round(change.Gross), Round(change.Net), Round(change.Tax))
                ?? throw new ApiException(400, "gross", "net + tax is not the gross amount.");
            document.GrossAmount = complete.Gross;
            document.NetAmount = complete.Net;
            document.TaxAmount = complete.Tax;
            document.Currency ??= "EUR";
        }

        if (change.Currency is not null)
        {
            document.Currency = Money.NormalizeCurrency(change.Currency)
                ?? throw new ApiException(400, "currency", "A currency is three letters, for example EUR.");
        }

        if (change.DueDate is DateOnly due)
        {
            document.DueDate = DateTime.SpecifyKind(due.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
        }

        if (change.InvoiceNumber is not null)
        {
            document.InvoiceNumber = string.IsNullOrWhiteSpace(change.InvoiceNumber) ? null : change.InvoiceNumber.Trim();
        }

        var now = DateTime.UtcNow;
        if (change.AddTags is { Count: > 0 } || change.RemoveTags is { Count: > 0 })
        {
            var all = await _db.Tags.Where(t => t.UpdateState != UpdateState.Deleted).Select(t => new NamedRef(t.Id, t.Name)).ToListAsync(ct);
            var add = Match("addTags", change.AddTags ?? [], all);
            var remove = Match("removeTags", change.RemoveTags ?? [], all);

            foreach (var link in document.DocumentTags.Where(dt => remove.Contains(dt.TagId)).ToList())
            {
                document.DocumentTags.Remove(link);
                _db.DocumentTags.Remove(link);
            }

            var have = document.DocumentTags.Select(dt => dt.TagId).ToHashSet();
            foreach (var tagId in add.Where(t => !have.Contains(t) && !remove.Contains(t)))
            {
                document.DocumentTags.Add(new DocumentTag
                {
                    DocumentId = document.Id,
                    TagId = tagId,
                    CreateDate = now,
                    UpdateDate = now,
                    CreateUserId = _user.UserId,
                    UpdateUserId = _user.UserId,
                });
            }
        }

        document.UpdateState = UpdateState.Updated;
        document.UpdateDate = now;
        document.UpdateUserId = _user.UserId;
        await _db.SaveChangesAsync(ct);
        await _filing.WriteMetadataFileAsync(document, ct);

        return await GetAsync(id, ct);
    }

    public Task<List<NamedRef>> CorrespondentsAsync(CancellationToken ct)
        => _db.Correspondents.AsNoTracking().Where(c => c.UpdateState != UpdateState.Deleted).OrderBy(c => c.Name).Select(c => new NamedRef(c.Id, c.Name)).ToListAsync(ct);

    public Task<List<NamedRef>> DocumentTypesAsync(CancellationToken ct)
        => _db.DocumentTypes.AsNoTracking().Where(t => t.UpdateState != UpdateState.Deleted).OrderBy(t => t.Name).Select(t => new NamedRef(t.Id, t.Name)).ToListAsync(ct);

    public Task<List<TagRef>> TagsAsync(CancellationToken ct)
        => _db.Tags.AsNoTracking().Where(t => t.UpdateState != UpdateState.Deleted).OrderBy(t => t.Name).Select(t => new TagRef(t.Id, t.Name, t.Color)).ToListAsync(ct);

    public Task<List<NamedRef>> ProjectsAsync(CancellationToken ct)
        => _db.Projects.AsNoTracking().Where(p => p.UpdateState != UpdateState.Deleted).AccessibleTo(_user).OrderBy(p => p.Name).Select(p => new NamedRef(p.Id, p.Name)).ToListAsync(ct);

    private static ApiException NotFound() => new(404, "id", "There is no such document (or you may not see it).");

    private static decimal? Round(decimal? value) => value is decimal v ? Math.Round(v, 2, MidpointRounding.AwayFromZero) : null;

    /// <summary>
    /// Ids of values that are names or ids; 0 or "none" is "without a value". A value is looked up as a name first, then as an id: a tag "2026" is the tag of
    /// that name, not the one with the id 2026. Several in one value are separated by commas, unless the whole value is a name ("Müller, Hans"). An unknown
    /// value is a 400.
    /// </summary>
    private static async Task<IReadOnlyCollection<long>> IdsAsync(string field, IReadOnlyList<string> values, IQueryable<NamedRef> known, CancellationToken ct)
    {
        var wanted = values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).ToList();
        if (wanted.Count == 0)
        {
            return [];
        }

        var all = await known.ToListAsync(ct);
        var ids = new List<long>();
        foreach (var value in wanted)
        {
            if (Find(value, all) is long whole)
            {
                ids.Add(whole);
                continue;
            }

            var parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2)
            {
                throw new ApiException(400, field, $"There is no {field} \"{value}\".");
            }

            foreach (var part in parts)
            {
                ids.Add(Find(part, all) ?? throw new ApiException(400, field, $"There is no {field} \"{part}\"."));
            }
        }

        return ids.Distinct().ToList();
    }

    /// <summary>0 for "none", the id of the entry of that name, else of that id, else null.</summary>
    private static long? Find(string value, IReadOnlyList<NamedRef> all)
    {
        if (string.Equals(value, "none", StringComparison.OrdinalIgnoreCase) || value == "0")
        {
            return 0;
        }

        return all.FirstOrDefault(n => string.Equals(n.Name.Trim(), value, StringComparison.OrdinalIgnoreCase))?.Id
            ?? (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && all.Any(n => n.Id == id) ? id : null);
    }

    private static HashSet<long> Match(string field, IReadOnlyList<string> values, IReadOnlyList<NamedRef> tags)
    {
        var ids = new HashSet<long>();
        foreach (var value in values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()))
        {
            var id = Find(value, tags) is long found and > 0 ? found : (long?)null;
            ids.Add(id ?? throw new ApiException(400, field, $"There is no tag \"{value}\". Tags are made in MatPaper (Tags)."));
        }

        return ids;
    }

    /// <summary>What a list needs of a document, without its text.</summary>
    private sealed record Row(
        long Id, string Title, DateTime? DocumentDate, DateTime CreateDate, DateTime UpdateDate,
        NamedRef? Correspondent, NamedRef? DocumentType, NamedRef? Project, List<TagRef> Tags,
        ReviewState ReviewState, long? ArchiveSerialNumber, string OriginalFileName, long FileSize, int PageCount, string? ContentHash,
        string? InvoiceNumber, decimal? NetAmount, decimal? TaxAmount, decimal? GrossAmount, string? Currency, DateTime? DueDate,
        bool IsEInvoice, bool HasEInvoiceXml, string? SellerVatId, string? SellerIban, string? BuyerName, string? BuyerReference);

    private static IQueryable<Row> Project(IQueryable<Document> query)
        => query.Select(d => new Row(
            d.Id, d.Title, d.DocumentDate, d.CreateDate, d.UpdateDate,
            d.Correspondent != null ? new NamedRef(d.Correspondent.Id, d.Correspondent.Name) : null,
            d.DocumentType != null ? new NamedRef(d.DocumentType.Id, d.DocumentType.Name) : null,
            d.Project != null ? new NamedRef(d.Project.Id, d.Project.Name) : null,
            d.DocumentTags.Where(t => t.Tag != null).OrderBy(t => t.Tag!.Name).Select(t => new TagRef(t.Tag!.Id, t.Tag.Name, t.Tag.Color)).ToList(),
            d.ReviewState, d.ArchiveSerialNumber, d.OriginalFileName, d.FileSize, d.PageCount, d.ContentHash,
            d.InvoiceNumber, d.NetAmount, d.TaxAmount, d.GrossAmount, d.Currency, d.DueDate,
            d.IsEInvoice, d.HasEInvoiceXml, d.SellerVatId, d.SellerIban, d.BuyerName, d.BuyerReference));

    /// <summary>A stored day (midnight UTC, as the pages and the analysis write it) as the day it is.</summary>
    private static DateOnly? Day(DateTime? value) => value is DateTime v ? DateOnly.FromDateTime(v) : null;

    private static DocumentItem ToItem(Row r) => new()
    {
        Id = r.Id,
        Title = r.Title,
        Date = Day(r.DocumentDate),
        Added = DateTime.SpecifyKind(r.CreateDate, DateTimeKind.Utc),
        Modified = DateTime.SpecifyKind(r.UpdateDate > r.CreateDate ? r.UpdateDate : r.CreateDate, DateTimeKind.Utc),
        Correspondent = r.Correspondent,
        DocumentType = r.DocumentType,
        Project = r.Project,
        Tags = r.Tags,
        Review = r.ReviewState.ToString().ToLowerInvariant(),
        ArchiveSerialNumber = r.ArchiveSerialNumber,
        FileName = r.OriginalFileName,
        ContentType = DocumentContentType.FromFileName(r.OriginalFileName),
        FileSize = r.FileSize,
        PageCount = r.PageCount,
        ContentHash = r.ContentHash,
        Invoice = r.GrossAmount is null && r.InvoiceNumber is null && !r.IsEInvoice
            ? null
            : new InvoiceFacts
            {
                Number = r.InvoiceNumber,
                Net = r.NetAmount,
                Tax = r.TaxAmount,
                Gross = r.GrossAmount,
                Currency = r.Currency,
                DueDate = Day(r.DueDate),
                FromEInvoice = r.IsEInvoice,
                HasXml = r.HasEInvoiceXml,
                SellerVatId = r.SellerVatId,
                SellerIban = r.SellerIban,
                BuyerName = r.BuyerName,
                BuyerReference = r.BuyerReference,
            },
    };
}
