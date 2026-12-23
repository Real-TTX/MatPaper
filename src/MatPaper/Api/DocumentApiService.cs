using System.Globalization;
using System.Text.Json;
using MatPaper.Configuration;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Barcodes;
using MatPaper.Services.Recognition;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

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
/// A filter as the API and the MCP server take it: correspondents, recipients, types, tags and projects by id <em>or</em> by name (so a consumer can be
/// set up with "the tag Finanzamt" instead of an id it would have to look up), dates as days.
/// </summary>
public sealed record ApiFilter
{
    /// <summary>Full-text search (the words of the document, its title; an archive number).</summary>
    public string? Q { get; init; }
    public IReadOnlyList<string> Correspondent { get; init; } = [];
    public IReadOnlyList<string> Recipient { get; init; } = [];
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

    /// <summary>
    /// <c>web</c>: the lists as the browser shows them – the inbox (<c>review=pending</c>) and the ignored documents as the inbox page scopes them (own and
    /// common ones; an administrator adds every owner's with <see cref="AllOwners"/>). Without it (or <c>api</c>): every document the person may see.
    /// </summary>
    public string? View { get; init; }

    /// <summary>With <c>view=web</c>: an administrator's inbox and ignored documents of every owner (ignored for everybody else, as in the browser).</summary>
    public bool AllOwners { get; init; }
}

/// <summary>
/// What the API (<c>/api/v1</c>) and the MCP server (<c>/mcp</c>) do with documents, for the person the key belongs to: the same filter as
/// the document list (<see cref="DocumentQuery"/>), the same access rules (<see cref="DocumentAccess"/>), the same sums. Refusals are
/// <see cref="ApiException"/>s.
/// </summary>
public sealed partial class DocumentApiService
{
    public const int MaxPageSize = 500;

    private readonly AppDbContext _db;
    private readonly CurrentUser _user;
    private readonly AppConfig _config;
    private readonly BarcodeOptions _barcodes;
    private readonly DocumentFilingService _filing;
    private readonly DocumentStorageService _storage;
    private readonly DocumentActions _actions;
    private readonly DocumentProcessingQueue _queue;
    private readonly ShareLinkService _shareLinks;
    private readonly ArchiveNumberService _numbers;
    private readonly DocumentIngestService _ingest;
    private readonly MatPlatformSettings _platform;
    private readonly IHttpContextAccessor _http;
    private readonly IStringLocalizer<SharedResource> _l;
    private readonly LearnedSuggestions _learned;
    private readonly RecipientPresets _presets;

    public DocumentApiService(
        AppDbContext db, CurrentUser user, AppConfig config, DocumentFilingService filing, DocumentStorageService storage, DocumentActions actions,
        DocumentProcessingQueue queue, ShareLinkService shareLinks, ArchiveNumberService numbers, DocumentIngestService ingest, MatPlatformSettings platform,
        IHttpContextAccessor http, IStringLocalizer<SharedResource> l, LearnedSuggestions learned, RecipientPresets presets)
    {
        _presets = presets;
        _learned = learned;
        _db = db;
        _storage = storage;
        _user = user;
        _config = config;
        _barcodes = config.ResolveBarcodeOptions();
        _filing = filing;
        _actions = actions;
        _queue = queue;
        _shareLinks = shareLinks;
        _numbers = numbers;
        _ingest = ingest;
        _platform = platform;
        _http = http;
        _l = l;
    }

    /// <summary>The key may change documents (a claim the key's authentication sets).</summary>
    public bool CanWrite => ApiKeyAuthentication.CanWrite(_user);

    /// <summary>A 403 unless the key may write.</summary>
    public void RequireWrite()
    {
        if (!CanWrite)
        {
            throw new ApiException(403, string.Empty, "This key may only read. Make a key that may write.");
        }
    }

    /// <summary>The filter of <paramref name="input"/> with names turned into ids; an unknown name is a 400.</summary>
    public async Task<DocumentFilter> ResolveAsync(ApiFilter input, CancellationToken ct)
    {
        var review = (input.Review ?? "archive").Trim().ToLowerInvariant();
        if (review is not ("archive" or "pending" or "reviewed" or "ignored" or "deleted" or "any" or "all"))
        {
            throw new ApiException(400, "review", "review is archive, pending, reviewed, ignored, deleted or any.");
        }

        var view = (input.View ?? "api").Trim().ToLowerInvariant();
        if (view is not ("api" or "web"))
        {
            throw new ApiException(400, "view", L("view is web or api."));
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
        var recipients = await IdsAsync("recipient", input.Recipient,
            _db.Recipients.Where(r => r.UpdateState != UpdateState.Deleted).Select(r => new NamedRef(r.Id, r.Name)), ct);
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
            RecipientIds = recipients,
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
            InboxScope = view == "web" && review is "pending" or "ignored",
            AllOwners = view == "web" && input.AllOwners && _user.IsAdmin,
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
        return new DocumentPage(await ItemsAsync(rows, ct), total, page, pageSize);
    }

    /// <summary>The sums of the documents of <paramref name="filter"/>.</summary>
    public async Task<TotalsAnswer> TotalsAsync(DocumentFilter filter, CancellationToken ct)
    {
        var totals = await DocumentQuery.TotalsAsync(Filtered(filter), ct);
        return new TotalsAnswer(totals.Count, totals.WithAmount, totals.WithoutAmount,
            totals.Currencies.Select(c => new CurrencyTotalAnswer(c.Currency, c.Count, c.Gross, c.NetComplete ? c.Net : null, c.NetComplete ? c.Tax : null)).ToList());
    }

    /// <summary>
    /// The documents of <paramref name="filter"/> that the person may see, unsorted (for the export). With <see cref="DocumentFilter.InboxScope"/> the inbox and
    /// the ignored documents are those of the inbox page (own and common ones, an administrator's of every owner with <see cref="DocumentFilter.AllOwners"/>).
    /// </summary>
    public IQueryable<Document> Filtered(DocumentFilter filter)
    {
        var documents = _db.Documents.AsNoTracking();
        var seen = !filter.InboxScope ? documents.AccessibleTo(_user)
            : filter.Review == "ignored" ? documents.IgnoredOf(_user.UserId, _user.IsAdmin, filter.AllOwners)
            : documents.InInboxOf(_user.UserId, _user.IsAdmin, filter.AllOwners);
        return DocumentQuery.Where(seen, filter, _user.UserId, _barcodes);
    }

    /// <summary>The sort of <paramref name="filter"/> on <paramref name="query"/>.</summary>
    public IQueryable<Document> Sorted(IQueryable<Document> query, DocumentFilter filter) => DocumentQuery.Sort(query, filter, _barcodes);

    /// <summary>One document the person may see (not one in the bin), or a 404.</summary>
    public async Task<DocumentItem> GetAsync(long id, CancellationToken ct)
    {
        var row = await Project(_db.Documents.AsNoTracking().AccessibleTo(_user).Where(d => d.Id == id && d.UpdateState != UpdateState.Deleted))
            .FirstOrDefaultAsync(ct);
        return row is null ? throw NotFound() : (await ItemsAsync([row], ct))[0];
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

    /// <summary>
    /// The tracked document (with its tags) for a change: a key that may write (403), a document the person sees (404) and may edit (403) – the rule of the
    /// inbox and the document page.
    /// </summary>
    private async Task<Document> EditableAsync(long id, CancellationToken ct)
    {
        RequireWrite();
        var document = await _db.Documents
            .Include(d => d.DocumentTags)
            .AccessibleTo(_user)
            .FirstOrDefaultAsync(d => d.Id == id && d.UpdateState != UpdateState.Deleted, ct)
            ?? throw NotFound();

        if (!await DocumentAccess.CanEditAsync(_db, document, _user.UserId, _user.IsAdmin, ct))
        {
            throw new ApiException(403, string.Empty, "You may read this document but not change it.");
        }

        return document;
    }

    /// <summary>
    /// Changes a document (a key that may write, a person who may edit it). What the request changes is the person's from then on: the recognition leaves it
    /// alone (<see cref="RecognitionNotes"/>).
    /// </summary>
    public async Task<DocumentItem> ChangeAsync(long id, DocumentChange change, CancellationToken ct)
    {
        var document = await EditableAsync(id, ct);

        var touchesAmounts = change.ClearAmounts || change.Gross is not null || change.Net is not null || change.Tax is not null
            || change.Currency is not null || change.DueDate is not null || change.InvoiceNumber is not null;
        if (touchesAmounts && document.IsEInvoice)
        {
            throw new ApiException(409, "gross", "The amounts of an e-invoice come from its data and cannot be changed.");
        }

        // what the review asks for is checked before anything changes
        var review = change.Review?.Trim().ToLowerInvariant();
        if (review is not (null or "" or "reviewed" or "pending" or "ignored"))
        {
            throw new ApiException(400, "review", L("review is \"reviewed\", \"pending\" or \"ignored\"."));
        }

        var refile = change.FilingMode?.Trim().ToLowerInvariant() switch
        {
            null or "" => false,
            "keep" when review == "reviewed" => false,
            "refile" when review == "reviewed" => true,
            "keep" or "refile" => throw new ApiException(400, "filingMode", L("filingMode only goes with review: reviewed.")),
            _ => throw new ApiException(400, "filingMode", L("filingMode is keep or refile.")),
        };

        var location = await LocationAsync(change.StorageLocation, ct);
        if (location.Given && review != "reviewed" && !document.IsStaged)
        {
            throw new ApiException(400, "storageLocation",
                L("A storage location is taken when the document is confirmed (review: reviewed) or while its file waits in the staging area."));
        }

        var notes = RecognitionNotes.Of(document);
        var amounts = (document.GrossAmount, document.NetAmount, document.TaxAmount, document.Currency);
        var (dueDate, invoiceNumber) = (document.DueDate, document.InvoiceNumber);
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

        notes.Decided(RecognitionField.Amount,
            change.ClearAmounts || amounts != (document.GrossAmount, document.NetAmount, document.TaxAmount, document.Currency), confirm: false);
        notes.Decided(RecognitionField.DueDate, change.ClearAmounts || dueDate != document.DueDate, confirm: false);
        notes.Decided(RecognitionField.Number, invoiceNumber != document.InvoiceNumber, confirm: false);

        // With another recipient, what the same request says about tags, project and location is said for it: the presets leave that alone.
        var recipientId = change.Recipient.ValueKind == JsonValueKind.Undefined ? document.RecipientId : await RecipientIdAsync("recipient", change.Recipient, ct);
        var recipientChanged = recipientId != document.RecipientId;

        var now = DateTime.UtcNow;
        if (change.AddTags is { Count: > 0 } || change.RemoveTags is { Count: > 0 })
        {
            var all = await _db.Tags.Where(t => t.UpdateState != UpdateState.Deleted).Select(t => new NamedRef(t.Id, t.Name)).ToListAsync(ct);
            if (change.CreateNames)
            {
                foreach (var name in (change.AddTags ?? []).Select(t => t.Trim()).Where(t => t.Length > 0 && Find(t, all) is null).Distinct(StringComparer.CurrentCultureIgnoreCase))
                {
                    all.Add(new NamedRef(await MakeTagAsync(name, ct), name));
                }
            }

            var add = Match("addTags", change.AddTags ?? [], all);
            var remove = Match("removeTags", change.RemoveTags ?? [], all);

            foreach (var link in document.DocumentTags.Where(dt => remove.Contains(dt.TagId)).ToList())
            {
                document.DocumentTags.Remove(link);
                _db.DocumentTags.Remove(link);
                notes.Set(RecognitionField.Tag(link.TagId), RecognitionNote.ByUser);
            }

            var have = document.DocumentTags.Select(dt => dt.TagId).ToHashSet();
            foreach (var tagId in recipientChanged ? add.Union(remove) : add.Except(have))
            {
                notes.Set(RecognitionField.Tag(tagId), RecognitionNote.ByUser);
            }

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

        var moveFile = await ApplyFilingAsync(document, change, notes, recipientChanged, ct);

        // a staged file only remembers where it is meant to go (the document page does the same)
        if (location.Given)
        {
            notes.Decided(RecognitionField.Location, recipientChanged || location.Id != document.StorageLocationId, confirm: false);
            if (review != "reviewed")
            {
                document.StorageLocationId = location.Id;
            }
        }

        if (recipientChanged)
        {
            notes.Decided(RecognitionField.Recipient, changed: true, confirm: false);
            document.RecipientId = recipientId;
            moveFile = true;
            if (document.ReviewState == ReviewState.Pending)
            {
                await _presets.ApplyAsync(document, recipientId, notes, _user.UserId, ct);
            }
        }

        notes.SaveTo(document);
        if (TouchesFiling(change) || review == "reviewed")
        {
            document.IsAutoFiled = false; // a person looked at it: it is a lesson from now on
        }

        document.UpdateState = UpdateState.Updated;
        document.UpdateDate = now;
        document.UpdateUserId = _user.UserId;
        try
        {
            if (moveFile)
            {
                // saves, moves a filed file where the template now puts it (back again when the save fails) and writes its metadata file
                await _filing.RefileAndSaveAsync(document, ct);
            }
            else
            {
                await _db.SaveChangesAsync(ct);
                await _filing.WriteMetadataFileAsync(document, ct);
            }
        }
        catch (DbUpdateException ex) when (DocumentIngestService.IsNumberTaken(ex))
        {
            throw new ApiException(409, "archiveSerialNumber", "Another document has this archive number.");
        }

        await ApplyReviewAsync(document, review, location.Given ? location.Id : null, refile, change.Recipient.ValueKind != JsonValueKind.Undefined, ct);
        return await GetAsync(id, ct);
    }

    /// <summary>The change says what the document is, not only what a program keeps on it (amounts, tags).</summary>
    private static bool TouchesFiling(DocumentChange change)
        => change.Title is not null || change.Date.ValueKind != JsonValueKind.Undefined || change.Correspondent.ValueKind != JsonValueKind.Undefined
            || change.Recipient.ValueKind != JsonValueKind.Undefined || change.Type.ValueKind != JsonValueKind.Undefined || change.Project.ValueKind != JsonValueKind.Undefined;

    /// <summary>
    /// Title, date, correspondent, type, project and archive number of a change (what is sent); true when one of them changed what the path of a filed
    /// file is made of. Names that do not exist are made when the change asks for it (document types only by an administrator, as in the browser).
    /// </summary>
    private async Task<bool> ApplyFilingAsync(Document document, DocumentChange change, RecognitionNotes notes, bool recipientChanged, CancellationToken ct)
    {
        var refile = false;
        if (change.Title is not null)
        {
            var title = change.Title.Trim();
            if (title.Length == 0)
            {
                throw new ApiException(400, "title", "A title is required.");
            }

            refile |= title != document.Title;
            notes.Decided(RecognitionField.Title, title != document.Title, confirm: false);
            document.Title = title;
        }

        if (change.Date.ValueKind != JsonValueKind.Undefined)
        {
            DateTime? date = null;
            if (Text(change.Date, "date") is { } text)
            {
                date = DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                    ? DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc)
                    : throw new ApiException(400, "date", "A date is yyyy-MM-dd, for example 2025-03-14.");
            }

            refile |= date != document.DocumentDate;
            notes.Decided(RecognitionField.Date, date != document.DocumentDate, confirm: false);
            document.DocumentDate = date;
        }

        if (change.Correspondent.ValueKind != JsonValueKind.Undefined)
        {
            var id = await CorrespondentIdAsync("correspondent", change.Correspondent, change.CreateNames, ct);
            refile |= id != document.CorrespondentId;
            notes.Decided(RecognitionField.Correspondent, id != document.CorrespondentId, confirm: false);
            document.CorrespondentId = id;
        }

        if (change.Type.ValueKind != JsonValueKind.Undefined)
        {
            var id = await TypeIdAsync("type", change.Type, change.CreateNames, ct);
            refile |= id != document.DocumentTypeId;
            notes.Decided(RecognitionField.Type, id != document.DocumentTypeId, confirm: false);
            document.DocumentTypeId = id;
        }

        if (change.Project.ValueKind != JsonValueKind.Undefined)
        {
            var id = await ProjectIdAsync("project", change.Project, ct);
            notes.Decided(RecognitionField.Project, recipientChanged || id != document.ProjectId, confirm: false);
            document.ProjectId = id;
        }

        var range = RangePrefix("archiveNumberPrefix", change.ArchiveNumberPrefix);
        if (change.ArchiveSerialNumber.ValueKind != JsonValueKind.Undefined || range is not null)
        {
            long? wanted = change.ArchiveSerialNumber.ValueKind switch
            {
                JsonValueKind.Undefined => document.ArchiveSerialNumber,
                JsonValueKind.Null => null,
                JsonValueKind.Number when change.ArchiveSerialNumber.TryGetInt64(out var value) && value > 0 => value,
                _ => throw new ApiException(400, "archiveSerialNumber", "The archive number is a whole number from 1."),
            };

            // without letters a number stays in the range of the document, as an older client means it
            ArchiveNumber? number = wanted is long given ? new ArchiveNumber(range ?? document.ArchiveNumberPrefix ?? _barcodes.DefaultRange.Prefix, given) : null;
            if (number is { } taken && number != document.GetArchiveNumber()
                && await _db.Documents.Holding(taken).AnyAsync(d => d.Id != document.Id, ct))
            {
                throw new ApiException(409, "archiveSerialNumber", "Another document has this archive number.");
            }

            refile |= number != document.GetArchiveNumber();
            document.SetArchiveNumber(number);
        }

        return refile;
    }

    /// <summary>
    /// <c>reviewed</c>: the inbox's "Confirm" (filed into <paramref name="storageLocationId"/> or its target, a found file kept or moved by the template; a
    /// found file nobody read yet gets its text recognition now); <c>pending</c>: back into the inbox, also an ignored one (the file stays where it is);
    /// <c>ignored</c>: waved away, as in the inbox. Confirming confirms what was recognised, the recipient only when the request names it
    /// (<paramref name="namesRecipient"/>): a client that does not know recipients has shown nobody whom the document was given to.
    /// </summary>
    private async Task ApplyReviewAsync(Document document, string? review, long? storageLocationId, bool refile, bool namesRecipient, CancellationToken ct)
    {
        switch (review)
        {
            case null or "":
                return;
            case "reviewed" when document.ReviewState == ReviewState.Reviewed:
                return;
            case "reviewed":
                if (document.ReviewState != ReviewState.Pending)
                {
                    throw new ApiException(409, "review", L("Only a document in the inbox can be confirmed: put an ignored one back first (review: pending)."));
                }

                if (document.OcrState == OcrState.Pending)
                {
                    throw new ApiException(409, "review", "The document is still being processed – confirm it again in a moment.");
                }

                var notes = RecognitionNotes.Of(document);
                foreach (var field in notes.All.Keys.Where(f => namesRecipient || f != RecognitionField.Recipient).ToList())
                {
                    notes.Decided(field, changed: false, confirm: true);
                }

                notes.SaveTo(document);
                var result = await _actions.ConfirmAsync(document, storageLocationId, refile, ct);
                if (!result.Success)
                {
                    throw new ApiException(409, "review", result.Error ?? "The document could not be filed.");
                }

                return;
            case "pending" when document.ReviewState == ReviewState.Ignored:
                await _actions.UnignoreAsync(document, ct);
                return;
            case "pending":
                if (document.ReviewState != ReviewState.Pending)
                {
                    document.ReviewState = ReviewState.Pending;
                    document.UpdateDate = DateTime.UtcNow;
                    document.UpdateUserId = _user.UserId;
                    await _db.SaveChangesAsync(ct);
                    await _filing.WriteMetadataFileAsync(document, ct);
                }

                return;
            default:
                switch (await _actions.IgnoreAsync(document, ct))
                {
                    case IgnoreOutcome.Staged:
                        throw new ApiException(409, "review", L("A document that is still in the staging area cannot be ignored — take it over or delete it."));
                    case IgnoreOutcome.NotWaiting:
                        throw new ApiException(409, "review", L("Only a document in the inbox can be ignored."));
                }

                return;
        }
    }

    /// <summary>
    /// Deletes a document as the browser does: its owner or an administrator, a key that may write; a filed file stays in its location. With
    /// <paramref name="block"/> its content goes on the blocklist first (the browser's "Delete and block").
    /// </summary>
    public async Task DeleteAsync(long id, bool block, CancellationToken ct)
    {
        RequireWrite();
        var document = await _db.Documents.AccessibleTo(_user)
            .FirstOrDefaultAsync(d => d.Id == id && d.UpdateState != UpdateState.Deleted, ct) ?? throw NotFound();
        if (!DocumentAccess.IsOwnerOrAdmin(document, _user.UserId, _user.IsAdmin))
        {
            throw new ApiException(403, string.Empty, "Only the owner of a document (or an administrator) may delete it.");
        }

        await _actions.DeleteAsync(document, block, ct);
    }

    /// <summary>The file of the picture of the first page, null while there is none.</summary>
    public async Task<string?> ThumbnailPathAsync(long id, CancellationToken ct)
    {
        var thumbnail = await _db.Documents.AsNoTracking().AccessibleTo(_user)
            .Where(d => d.Id == id && d.UpdateState != UpdateState.Deleted)
            .Select(d => new { d.ThumbnailPath })
            .FirstOrDefaultAsync(ct) ?? throw NotFound();
        if (thumbnail.ThumbnailPath is null)
        {
            return null;
        }

        var path = Path.Combine(Environment.GetEnvironmentVariable("MATPAPER_DATA") ?? "/data", "thumbnails", thumbnail.ThumbnailPath);
        return File.Exists(path) ? path : null;
    }

    /// <summary>A storage location of a change: whether one was sent, and its id (null removes it); an unknown or deleted one is a 400.</summary>
    private async Task<(bool Given, long? Id)> LocationAsync(JsonElement value, CancellationToken ct)
    {
        if (value.ValueKind == JsonValueKind.Undefined)
        {
            return (false, null);
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            return (true, null);
        }

        long? id = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) => number,
            _ => null,
        };
        if (id is null || !await _db.StorageLocations.AnyAsync(s => s.Id == id && s.UpdateState != UpdateState.Deleted, ct))
        {
            throw new ApiException(400, "storageLocation", L("There is no such storage location."));
        }

        return (true, id);
    }

    /// <summary>The text of a value (null for JSON null or an empty string); a number becomes its digits.</summary>
    private static string? Text(JsonElement value, string field) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString() is { } text && text.Trim().Length > 0 ? text.Trim() : null,
        JsonValueKind.Number => value.GetRawText(),
        _ => throw new ApiException(400, field, $"{field} is a name, an id or null."),
    };

    /// <summary>A correspondent by name or id (null: none); an unknown name is made when <paramref name="create"/> asks for it (anybody may, as in the browser).</summary>
    private Task<long?> CorrespondentIdAsync(string field, JsonElement value, bool create, CancellationToken ct)
        => NameIdAsync<Correspondent>(field, value, _db.Correspondents.Where(c => c.UpdateState != UpdateState.Deleted).Select(c => new NamedRef(c.Id, c.Name)),
            create ? name => new Correspondent { Name = name, UpdateState = UpdateState.Created } : null, null, ct);

    /// <summary>A recipient by name or id; it is never made on the way (administrators make them under <c>/recipients</c>).</summary>
    private Task<long?> RecipientIdAsync(string field, JsonElement value, CancellationToken ct)
        => NameIdAsync<Recipient>(field, value, _db.Recipients.Where(r => r.UpdateState != UpdateState.Deleted).Select(r => new NamedRef(r.Id, r.Name)), null, null, ct);

    /// <summary>A document type by name or id; only an administrator makes an unknown one (System → Document types), anybody else gets a 403.</summary>
    private Task<long?> TypeIdAsync(string field, JsonElement value, bool create, CancellationToken ct)
        => NameIdAsync<DocumentType>(field, value, _db.DocumentTypes.Where(t => t.UpdateState != UpdateState.Deleted).Select(t => new NamedRef(t.Id, t.Name)),
            create && _user.IsAdmin ? name => new DocumentType { Name = name, UpdateState = UpdateState.Created } : null,
            create ? L("Document types are managed by administrators.") : null, ct);

    /// <summary>A project by name or id, one the person may see; a project is never made here (it decides who sees the document).</summary>
    private Task<long?> ProjectIdAsync(string field, JsonElement value, CancellationToken ct)
        => NameIdAsync<Project>(field, value, _db.Projects.Where(p => p.UpdateState != UpdateState.Deleted).AccessibleTo(_user).Select(p => new NamedRef(p.Id, p.Name)),
            null, null, ct);

    private async Task<long> MakeTagAsync(string name, CancellationToken ct)
        => (await NameIdAsync<Tag>("addTags", JsonSerializer.SerializeToElement(name), _db.Tags.Where(t => t.UpdateState != UpdateState.Deleted).Select(t => new NamedRef(t.Id, t.Name)),
            n => new Tag { Name = n, UpdateState = UpdateState.Created }, null, ct))!.Value;

    /// <summary>
    /// The id of a name or id (null: removed). An unknown name is made by <paramref name="make"/> when it is given; else it is a 403 with
    /// <paramref name="notAllowed"/> when making it is not the person's to do, else a 400.
    /// </summary>
    private async Task<long?> NameIdAsync<T>(string field, JsonElement value, IQueryable<NamedRef> known, Func<string, T>? make, string? notAllowed, CancellationToken ct)
        where T : BaseEntity
    {
        if (Text(value, field) is not { } text)
        {
            return null;
        }

        var all = await known.ToListAsync(ct);
        if (Find(text, all) is long id and > 0)
        {
            return id;
        }

        if (make is null || value.ValueKind == JsonValueKind.Number)
        {
            throw notAllowed is not null && value.ValueKind != JsonValueKind.Number
                ? new ApiException(403, field, notAllowed)
                : new ApiException(400, field, $"There is no {field} \"{text}\".");
        }

        var now = DateTime.UtcNow;
        var entity = make(text);
        entity.CreateDate = entity.UpdateDate = now;
        entity.CreateUserId = entity.UpdateUserId = _user.UserId;
        _db.Add(entity);
        await _db.SaveChangesAsync(ct);
        return entity.Id;
    }

    public Task<List<NamedRef>> CorrespondentsAsync(CancellationToken ct)
        => _db.Correspondents.AsNoTracking().Where(c => c.UpdateState != UpdateState.Deleted).OrderBy(c => c.Name).Select(c => new NamedRef(c.Id, c.Name)).ToListAsync(ct);

    public Task<List<NamedRef>> RecipientsAsync(CancellationToken ct)
        => _db.Recipients.AsNoTracking().Where(r => r.UpdateState != UpdateState.Deleted).OrderBy(r => r.Name).Select(r => new NamedRef(r.Id, r.Name)).ToListAsync(ct);

    public Task<List<NamedRef>> DocumentTypesAsync(CancellationToken ct)
        => _db.DocumentTypes.AsNoTracking().Where(t => t.UpdateState != UpdateState.Deleted).OrderBy(t => t.Name).Select(t => new NamedRef(t.Id, t.Name)).ToListAsync(ct);

    public Task<List<TagRef>> TagsAsync(CancellationToken ct)
        => _db.Tags.AsNoTracking().Where(t => t.UpdateState != UpdateState.Deleted).OrderBy(t => t.Name).Select(t => new TagRef(t.Id, t.Name, t.Color)).ToListAsync(ct);

    public Task<List<NamedRef>> ProjectsAsync(CancellationToken ct)
        => _db.Projects.AsNoTracking().Where(p => p.UpdateState != UpdateState.Deleted).AccessibleTo(_user).OrderBy(p => p.Name).Select(p => new NamedRef(p.Id, p.Name)).ToListAsync(ct);

    private static ApiException NotFound() => new(404, "id", "There is no such document (or you may not see it).");

    /// <summary>A text of the API in the language of the request (the German ones are in the resources).</summary>
    private string L(string text) => _l[text].Value;

    private string L(string text, params object[] values) => _l[text, values].Value;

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
        NamedRef? Correspondent, NamedRef? Recipient, NamedRef? DocumentType, NamedRef? Project, List<TagRef> Tags,
        ReviewState ReviewState, long? ArchiveSerialNumber, string? ArchiveNumberPrefix, string OriginalFileName, long FileSize, int PageCount, string? ContentHash,
        string? InvoiceNumber, decimal? NetAmount, decimal? TaxAmount, decimal? GrossAmount, string? Currency, DateTime? DueDate,
        bool IsEInvoice, bool HasEInvoiceXml, string? SellerVatId, string? SellerIban, string? BuyerName, string? BuyerReference,
        OcrState OcrState, NamedRef? StorageLocation, long? OwnerId, NamedRef? Owner, bool IsCommon, bool IsStaged, UpdateState UpdateState);

    private static IQueryable<Row> Project(IQueryable<Document> query)
        => query.Select(d => new Row(
            d.Id, d.Title, d.DocumentDate, d.CreateDate, d.UpdateDate,
            d.Correspondent != null ? new NamedRef(d.Correspondent.Id, d.Correspondent.Name) : null,
            d.Recipient != null ? new NamedRef(d.Recipient.Id, d.Recipient.Name) : null,
            d.DocumentType != null ? new NamedRef(d.DocumentType.Id, d.DocumentType.Name) : null,
            d.Project != null ? new NamedRef(d.Project.Id, d.Project.Name) : null,
            d.DocumentTags.Where(t => t.Tag != null).OrderBy(t => t.Tag!.Name).Select(t => new TagRef(t.Tag!.Id, t.Tag.Name, t.Tag.Color)).ToList(),
            d.ReviewState, d.ArchiveSerialNumber, d.ArchiveNumberPrefix, d.OriginalFileName, d.FileSize, d.PageCount, d.ContentHash,
            d.InvoiceNumber, d.NetAmount, d.TaxAmount, d.GrossAmount, d.Currency, d.DueDate,
            d.IsEInvoice, d.HasEInvoiceXml, d.SellerVatId, d.SellerIban, d.BuyerName, d.BuyerReference,
            d.OcrState,
            d.StorageLocation != null ? new NamedRef(d.StorageLocation.Id, d.StorageLocation.Name) : null,
            d.OwnerId,
            d.Owner != null ? new NamedRef(d.Owner.Id, d.Owner.DisplayName != "" ? d.Owner.DisplayName : d.Owner.Username) : null,
            d.IsCommon, d.IsStaged, d.UpdateState));

    /// <summary>The items of <paramref name="rows"/>, with what the person of the key may do with each (one more query for the whole list).</summary>
    private async Task<List<DocumentItem>> ItemsAsync(IReadOnlyList<Row> rows, CancellationToken ct)
    {
        var ids = rows.Select(r => r.Id).ToList();
        var editable = ids.Count == 0 ? [] : (await _db.Documents.AsNoTracking()
            .Where(d => ids.Contains(d.Id))
            .EditableBy(_user.UserId, _user.IsAdmin)
            .Select(d => d.Id)
            .ToListAsync(ct)).ToHashSet();
        var running = _queue.Running;
        return rows.Select(r => ToItem(r, editable.Contains(r.Id), running)).ToList();
    }

    /// <summary>A stored day (midnight UTC, as the pages and the analysis write it) as the day it is.</summary>
    private static DateOnly? Day(DateTime? value) => value is DateTime v ? DateOnly.FromDateTime(v) : null;

    private DocumentItem ToItem(Row r, bool canEdit, long? running) => new()
    {
        Id = r.Id,
        Title = r.Title,
        Date = Day(r.DocumentDate),
        Added = DateTime.SpecifyKind(r.CreateDate, DateTimeKind.Utc),
        Modified = DateTime.SpecifyKind(r.UpdateDate > r.CreateDate ? r.UpdateDate : r.CreateDate, DateTimeKind.Utc),
        Correspondent = r.Correspondent,
        Recipient = r.Recipient,
        DocumentType = r.DocumentType,
        Project = r.Project,
        Tags = r.Tags,
        Review = r.ReviewState.ToString().ToLowerInvariant(),
        ArchiveSerialNumber = r.ArchiveSerialNumber,
        ArchiveNumberPrefix = r.ArchiveNumberPrefix,
        ArchiveNumberText = r.ArchiveSerialNumber is long number ? _barcodes.AsnReadable(r.ArchiveNumberPrefix, number) : null,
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
        Processing = r.OcrState switch
        {
            OcrState.Done => "done",
            OcrState.Failed => "failed",
            OcrState.Deferred => "deferred",
            _ => running == r.Id ? "running" : "queued",
        },
        StorageLocation = r.StorageLocation,
        Owner = r.Owner,
        IsCommon = r.IsCommon,
        IsStaged = r.IsStaged,
        CanEdit = canEdit,
        IsOwner = _user.IsAdmin || (_user.UserId is long uid && r.OwnerId == uid),
        Deleted = r.UpdateState == UpdateState.Deleted,
    };
}
