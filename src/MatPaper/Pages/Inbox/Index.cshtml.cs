using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using MatPaper.Configuration;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Ai;
using MatPaper.Services.Recognition;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.Inbox;

/// <summary>
/// The one inbox ("Eingang"): every document that has not been taken into the archive yet,
/// whatever brought it here. Two kinds of row share the list:
/// <list type="bullet">
/// <item><b>Staged</b> — uploaded, scanned or imported. The file waits in the local staging
/// area and is moved into a storage location when the row is confirmed.</item>
/// <item><b>Found</b> — discovered by a storage search. The file already lies inside a
/// storage location; confirming adopts it where it is, or re-files it by the template.</item>
/// </list>
/// Rows are inline forms; a shared bulk form below the list applies metadata and one action
/// to the selected rows. The page script (inbox.js) sends these forms in the background and takes what is done out of the
/// list, so nothing typed into another row is lost; without it every action answers with the page again.
/// </summary>
public class IndexModel : PageModel
{
    private const int PageSize = 20;

    /// <summary>Upper bound for anything that loops over documents inside one request.</summary>
    private const int BatchLimit = 50;

    private readonly AppDbContext _db;
    private readonly CurrentUser _currentUser;
    private readonly AppConfig _config;
    private readonly DocumentActions _actions;
    private readonly DocumentEdits _edits;
    private readonly FieldReasons _reasons;
    private readonly InboxService _inbox;
    private readonly DocumentAiQueue _ai;
    private readonly IStringLocalizer<SharedResource> _l;

    public IndexModel(
        AppDbContext db,
        CurrentUser currentUser,
        AppConfig config,
        DocumentActions actions,
        DocumentEdits edits,
        FieldReasons reasons,
        InboxService inbox,
        DocumentAiQueue ai,
        IStringLocalizer<SharedResource> l)
    {
        _db = db;
        _currentUser = currentUser;
        _config = config;
        _actions = actions;
        _edits = edits;
        _reasons = reasons;
        _inbox = inbox;
        _ai = ai;
        _l = l;
    }

    /// <summary>The archive number feature is switched on (System, Archive numbers).</summary>
    public bool AsnEnabled => _config.ArchiveNumbersEnabled;

    /// <summary>An archive number as it is written on a label (ASN 00017).</summary>
    public string AsnText(string? prefix, long number) => _config.ResolveBarcodeOptions().AsnReadable(prefix, number);

    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    [BindProperty(SupportsGet = true)]
    public int PageNumber { get; set; } = 1;

    /// <summary>Filter by how the document arrived.</summary>
    [BindProperty(SupportsGet = true)]
    public DocumentOrigin? Origin { get; set; }

    /// <summary>Filter found documents by the storage location they were found in.</summary>
    [BindProperty(SupportsGet = true)]
    public long? LocationId { get; set; }

    /// <summary>Filter found documents by a folder prefix inside the location.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Folder { get; set; }

    /// <summary>Order of the list: added (newest first), oldest, date (document date), title.</summary>
    [BindProperty(SupportsGet = true)]
    public string Sort { get; set; } = "added";

    /// <summary>"open" (waiting) or "ignored" (waved away).</summary>
    [BindProperty(SupportsGet = true)]
    public string State { get; set; } = "open";

    /// <summary>Administrators can work through every owner's inbox.</summary>
    [BindProperty(SupportsGet = true)]
    public bool AllOwners { get; set; }

    public int TotalCount { get; private set; }
    public int TotalPages { get; private set; } = 1;
    public bool IsAdmin => _currentUser.IsAdmin;
    public bool ShowingIgnored => string.Equals(State, "ignored", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<InboxRow> Rows { get; private set; } = Array.Empty<InboxRow>();

    /// <summary>For whom documents can be. Without any the page offers nothing about recipients.</summary>
    public IReadOnlyList<RecipientChoice> Recipients { get; private set; } = Array.Empty<RecipientChoice>();
    public bool HasRecipients => Recipients.Count > 0;
    public List<SelectListItem> RecipientOptions { get; private set; } = new();

    public List<SelectListItem> DocumentTypeOptions { get; private set; } = new();
    public List<SelectListItem> CorrespondentOptions { get; private set; } = new();
    public List<SelectListItem> ProjectOptions { get; private set; } = new();
    public List<SelectListItem> TagItems { get; private set; } = new();
    public IReadOnlyList<LocationOption> StorageLocations { get; private set; } = Array.Empty<LocationOption>();
    public long? DefaultLocationId { get; private set; }
    public bool HasStorage => StorageLocations.Count > 0;

    /// <summary>Upper bound of one action over a selection, for the button that selects everything.</summary>
    public int MostAtOnce => BatchLimit;

    // Expression-only members backing the pickers of the bulk form: a picker derives its field name from the property.
    public long? BulkRecipientId { get; set; }
    public long? BulkDocumentTypeId { get; set; }
    public long? BulkCorrespondentId { get; set; }
    public long? BulkProjectId { get; set; }
    public long[] BulkTagIds { get; set; } = Array.Empty<long>();

    public record InboxRow(
        long Id,
        Guid Token,
        string Title,
        string? ThumbnailPath,
        long? DocumentTypeId,
        long? CorrespondentId,
        long? RecipientId,
        long? ProjectId,
        DateTime? DocumentDate,
        IReadOnlyList<long> TagIds,
        string? Recognition,
        OcrState OcrState,
        DateTime AddedDate,
        long? StorageLocationId,
        bool IsStaged,
        string OriginalFileName,
        DocumentOrigin Origin,
        string RelativePath,
        string? LocationName,
        long FileSize,
        DateTime? FileModifiedUtc,
        string? OwnerName,
        long? ArchiveSerialNumber,
        string? ArchiveNumberPrefix,
        bool IsEInvoice,
        decimal? GrossAmount,
        string? Currency,
        DateTime ChangedDate);

    public record LocationOption(long Id, string Name, bool IsDefault);

    private IReadOnlyDictionary<long, DocumentReasons> _reasonsById = new Dictionary<long, DocumentReasons>();

    /// <summary>Why the fields of a row have the values they have.</summary>
    public DocumentReasons ReasonsOf(long id) => _reasonsById.GetValueOrDefault(id) ?? DocumentReasons.None;

    /// <summary>What the shared row partial needs: the row plus the page it lives on.</summary>
    public record RowContext(IndexModel Page, InboxRow Row)
    {
        // Expression-only members so the row pickers post plain field names
        // (CorrespondentId, …) that the Confirm handler binds directly.
        public long? RecipientId => Row.RecipientId;
        public long? CorrespondentId => Row.CorrespondentId;
        public long? DocumentTypeId => Row.DocumentTypeId;
        public long? ProjectId => Row.ProjectId;
        public long[] TagIds => Row.TagIds.ToArray();

        public DocumentReasons Reasons => Page.ReasonsOf(Row.Id);

        /// <summary>The page of the document; its "Back" leads to this list with its filter.</summary>
        public string EditUrl => $"/Documents/Edit?id={Row.Id}&returnUrl={Uri.EscapeDataString(Page.ListUrl)}";

        /// <summary>What the form of the row shows, for <see cref="SeenValues"/>.</summary>
        public string Seen => new SeenValues
        {
            Title = Row.Title,
            RecipientId = Row.RecipientId,
            CorrespondentId = Row.CorrespondentId,
            DocumentTypeId = Row.DocumentTypeId,
            DocumentDate = Row.DocumentDate,
            ProjectId = Row.ProjectId,
            TagIds = Row.TagIds,
            StorageLocationId = Row.StorageLocationId ?? Page.DefaultLocationId,
        }.ToJson();

        /// <summary>What the presets of the recipient put into this row, for the script that swaps them.</summary>
        public PresetState Presets => new PresetState("RecipientId", "TagIds", "ProjectId", "storageLocationId")
            .With(RecognitionNotes.Parse(Row.Recognition), Row.TagIds, Row.ProjectId, Row.StorageLocationId, Row.IsStaged, Page.DefaultLocationId);
    }

    /// <summary>The fields of a row as a person left them: posted by the form of the row, or with a selection for a row that was changed before.</summary>
    public sealed class RowValues
    {
        public long Id { get; set; }
        public string? Title { get; set; }

        /// <summary>The row has the field (there are recipients).</summary>
        public bool HasRecipient { get; set; }
        public long? RecipientId { get; set; }
        public long? CorrespondentId { get; set; }
        public long? DocumentTypeId { get; set; }
        public DateTime? DocumentDate { get; set; }
        public long? ProjectId { get; set; }
        public long[]? TagIds { get; set; }
        public long? StorageLocationId { get; set; }

        /// <summary><c>refile</c>: a found file goes where the template of its location puts it.</summary>
        public string? Mode { get; set; }

        /// <summary>What the row showed when it was drawn (<see cref="SeenValues"/>).</summary>
        public string? Seen { get; set; }

        public bool Refile => string.Equals(Mode, "refile", StringComparison.OrdinalIgnoreCase);

        /// <summary>What was entered, up to date with the <paramref name="document"/>; <paramref name="unseen"/> gets what was found since the row was drawn.</summary>
        public DocumentValues ToValues(Document document, ISet<string> unseen)
            => SeenValues.Parse(Seen) is { } seen ? seen.Rebase(Entered, document, unseen) : Entered;

        private DocumentValues Entered => new()
        {
            Title = Title,
            RecipientId = HasRecipient ? RecipientId : default(Posted<long?>),
            CorrespondentId = CorrespondentId,
            DocumentTypeId = DocumentTypeId,
            DocumentDate = DocumentDate,
            ProjectId = ProjectId,
            TagIds = TagIds ?? [],
            StorageLocationId = StorageLocationId is null ? default(Posted<long?>) : StorageLocationId,
        };
    }

    public async Task OnGetAsync(CancellationToken ct)
    {
        ViewData["Breadcrumb"] = "Inbox";
        await LoadAsync(ct);
    }

    /// <summary>
    /// How the documents of the list stand, asked for while the page is open: whether the text is still being read or MatAi still thinks about one, and the
    /// version of its card (recognised again meanwhile, it is drawn again).
    /// </summary>
    public async Task<IActionResult> OnGetStatusAsync(long[] ids, CancellationToken ct)
    {
        var wanted = ids ?? Array.Empty<long>();

        var rows = await _db.Documents
            .AsNoTracking()
            .AccessibleTo(_currentUser)
            .Where(d => wanted.Contains(d.Id))
            .Select(d => new { d.Id, d.OcrState, d.UpdateDate })
            .ToListAsync(ct);

        return new JsonResult(rows.Select(r => new
        {
            id = r.Id,
            state = r.OcrState.ToString().ToLowerInvariant(),
            version = VersionOf(r.UpdateDate),
            busy = r.OcrState == OcrState.Pending || _ai.IsWaiting(r.Id),
        }));
    }

    /// <summary>Changes with every change of the document (text: a script cannot hold the number).</summary>
    public static string VersionOf(DateTime changed) => changed.Ticks.ToString(global::System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The card of one document as it is now, for the page script: its text recognition is done, or an action changed it. 404: it is not in the list any more.</summary>
    public async Task<IActionResult> OnGetRowAsync(long id, CancellationToken ct)
    {
        await LoadRowsAsync(InList().Where(d => d.Id == id), ct);
        return Rows.Count == 0
            ? NotFound()
            : new PartialViewResult { ViewName = "_Row", ViewData = new ViewDataDictionary<RowContext>(ViewData, new RowContext(this, Rows[0])) };
    }

    // ----- Single row -------------------------------------------------------

    public async Task<IActionResult> OnPostConfirmAsync(RowValues values, CancellationToken ct)
    {
        var document = await LoadEditableAsync(values.Id, ct);
        if (document is null)
        {
            return await RefusedAsync(ct);
        }

        // Only a waiting document can be taken over. Anything else (already archived,
        // ignored) must not be re-filed and must not have its metadata overwritten.
        if (document.ReviewState != ReviewState.Pending)
        {
            return await AnswerAsync(_l["\"{0}\" is not in the inbox any more.", document.Title].Value, NoticeKind.Info, ct, gone: [document.Id]);
        }

        if (document.OcrState == OcrState.Pending)
        {
            return await AnswerAsync(_l["\"{0}\" is still being processed — try again in a moment.", document.Title].Value, NoticeKind.Warn, ct);
        }

        // Persist the corrections first so nothing is lost if filing fails (e.g. NAS offline).
        var unseen = new HashSet<string>(StringComparer.Ordinal);
        await TakeOverAsync(document, [values.ToValues(document, unseen)], ct);
        await _db.SaveChangesAsync(ct);

        // files it, and starts the text recognition of a found file nobody has read yet
        var result = await _actions.ConfirmAsync(document, document.StorageLocationId ?? values.StorageLocationId, values.Refile, ct, unseen);
        return result.Success
            ? await AnswerAsync(_l["\"{0}\" taken into the archive", document.Title].Value, NoticeKind.Ok, ct, gone: [document.Id])
            : await AnswerAsync(result.Error, NoticeKind.Danger, ct);
    }

    /// <summary>Wave a document away. The file is never touched; the row blocks re-discovery.</summary>
    public async Task<IActionResult> OnPostIgnoreAsync(long id, CancellationToken ct)
    {
        var document = await LoadEditableAsync(id, ct);
        if (document is null)
        {
            return await RefusedAsync(ct);
        }

        return await _actions.IgnoreAsync(document, ct) == IgnoreOutcome.Staged
            ? await AnswerAsync(_l["A document that is still in the staging area cannot be ignored — take it over or delete it."].Value, NoticeKind.Warn, ct)
            : await AnswerAsync(_l["\"{0}\" ignored", document.Title].Value, NoticeKind.Ok, ct, gone: [id]);
    }

    public async Task<IActionResult> OnPostRestoreAsync(long id, CancellationToken ct)
    {
        var document = await LoadEditableAsync(id, ct);
        if (document is null)
        {
            return await RefusedAsync(ct);
        }

        await _actions.UnignoreAsync(document, ct);
        return await AnswerAsync(_l["\"{0}\" is back in the inbox", document.Title].Value, NoticeKind.Ok, ct, gone: [id]);
    }

    /// <summary>Reads a document nobody has read yet, or one whose text recognition failed.</summary>
    public async Task<IActionResult> OnPostAnalyzeAsync(long id, CancellationToken ct)
    {
        var document = await LoadEditableAsync(id, ct);
        if (document is null)
        {
            return await RefusedAsync(ct);
        }

        return document.OcrState is OcrState.Deferred or OcrState.Failed && await _actions.ReadAgainAsync(document, ct)
            ? await AnswerAsync(_l["Text recognition started for {0} document(s).", 1].Value, NoticeKind.Ok, ct, changed: [id])
            : await AnswerAsync(null, NoticeKind.Ok, ct, changed: [id]);
    }

    /// <summary>Delete and put the content on the blocklist: it is skipped when it turns up again.</summary>
    public Task<IActionResult> OnPostBlockAsync(long id, CancellationToken ct) => DeleteAsync(id, block: true, ct);

    public Task<IActionResult> OnPostDeleteAsync(long id, CancellationToken ct) => DeleteAsync(id, block: false, ct);

    private async Task<IActionResult> DeleteAsync(long id, bool block, CancellationToken ct)
    {
        var document = await LoadEditableAsync(id, ct);

        // Deleting is not shared work: it stays with the owner even in the common area.
        if (document is null || !DocumentAccess.IsOwnerOrAdmin(document, _currentUser.UserId, IsAdmin))
        {
            return await RefusedAsync(ct);
        }

        // A staged document never reached a storage location: its file goes too, so the staging area only ever holds what is still waiting for review.
        await _actions.DeleteAsync(document, block, ct);
        return await AnswerAsync(
            block
                ? _l["Deleted and blocked: it is skipped when it turns up again (see the blocklist)."].Value
                : _l["\"{0}\" deleted", document.Title].Value,
            NoticeKind.Ok, ct, gone: [id]);
    }

    // ----- Many rows --------------------------------------------------------

    /// <summary>
    /// One handler for the bulk form so typed-in metadata can never be lost by pressing a
    /// different button. Metadata is additive: a field left empty changes nothing.
    /// <paramref name="edits"/> are the ticked rows that were changed in the list before: they are taken over with the selection.
    /// </summary>
    public async Task<IActionResult> OnPostBulkAsync(
        long[]? selectedIds,
        List<RowValues>? edits,
        string action,
        long? bulkRecipientId,
        long? bulkCorrespondentId,
        long? bulkDocumentTypeId,
        long? bulkProjectId,
        long[]? bulkTagIds,
        string? mode,
        bool allMatching,
        CancellationToken ct)
    {
        var ids = (selectedIds ?? []).Distinct().ToList();
        if (ids.Count > BatchLimit)
        {
            return await AnswerAsync(_l["Select at most {0} documents at once.", BatchLimit].Value, NoticeKind.Warn, ct);
        }

        if (allMatching)
        {
            // "Select all": the ticked rows, then the rest of the list in the order it shows, as many as one request takes. The answer says what still waits.
            ids.AddRange(await Ordered(FilteredQuery().Where(d => !ids.Contains(d.Id))).Select(d => d.Id).Take(BatchLimit - ids.Count).ToListAsync(ct));
        }

        if (ids.Count == 0)
        {
            return await AnswerAsync(_l["Nothing was selected."].Value, NoticeKind.Warn, ct);
        }

        var documents = new List<Document>(ids.Count);
        foreach (var candidate in await _db.Documents
                     .Include(d => d.DocumentTags)
                     .AccessibleTo(_currentUser)
                     .Where(d => ids.Contains(d.Id) && d.UpdateState != UpdateState.Deleted)
                     .ToListAsync(ct))
        {
            if (await DocumentAccess.CanEditAsync(_db, candidate, _currentUser.UserId, IsAdmin, ct))
            {
                documents.Add(candidate);
            }
        }

        if (documents.Count == 0)
        {
            return await RefusedAsync(ct);
        }

        // Whatever the button does, the values come first: those typed into the rows, then the ones set for the whole selection.
        static Posted<long?> Set(long? id) => id is null ? default(Posted<long?>) : id;
        var forAll = new DocumentValues
        {
            RecipientId = Set(bulkRecipientId),
            CorrespondentId = Set(bulkCorrespondentId),
            DocumentTypeId = Set(bulkDocumentTypeId),
            ProjectId = Set(bulkProjectId),
            MoreTagIds = bulkTagIds ?? [],
        };
        var rows = (edits ?? []).GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.Last());
        var unseen = new Dictionary<long, IReadOnlyCollection<string>>();
        foreach (var document in documents.Where(IsOpen))
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            await TakeOverAsync(document, rows.TryGetValue(document.Id, out var row) ? [row.ToValues(document, found), forAll] : [forAll], ct);
            unseen[document.Id] = found;
        }

        await _db.SaveChangesAsync(ct);

        return action switch
        {
            "ignore" => await BulkIgnoreAsync(documents, ct),
            "analyze" => await BulkAnalyzeAsync(documents, ct),
            _ => await BulkConfirmAsync(documents, rows, unseen, string.Equals(mode, "refile", StringComparison.OrdinalIgnoreCase), allMatching, ct),
        };
    }

    /// <summary>A waiting document that is not being processed right now: the processing would write over what is changed meanwhile.</summary>
    private static bool IsOpen(Document document) => document.ReviewState == ReviewState.Pending && document.OcrState != OcrState.Pending;

    private async Task<IActionResult> BulkConfirmAsync(
        List<Document> documents, IReadOnlyDictionary<long, RowValues> rows, IReadOnlyDictionary<long, IReadOnlyCollection<string>> unseen, bool refile, bool allMatching, CancellationToken ct)
    {
        var filed = new List<long>();
        string? firstError = null;
        foreach (var document in documents.Where(IsOpen))
        {
            var row = rows.GetValueOrDefault(document.Id);
            var result = await _actions.ConfirmAsync(document, document.StorageLocationId ?? row?.StorageLocationId, refile || row is { Refile: true }, ct, unseen.GetValueOrDefault(document.Id), isOneOfMany: true);
            if (result.Success)
            {
                filed.Add(document.Id);
            }
            else
            {
                firstError ??= result.Error;
            }
        }

        if (filed.Count > 0) { _actions.RecogniseUndecided(); }

        var parts = new List<string> { _l["{0} filed", filed.Count].Value };
        if (documents.Count(d => d.ReviewState == ReviewState.Pending && d.OcrState == OcrState.Pending) is var processing and > 0)
        {
            parts.Add(_l["{0} still processing", processing].Value);
        }

        if (allMatching && await FilteredQuery().CountAsync(ct) is var waiting and > 0)
        {
            parts.Add(_l["{0} still in the inbox", waiting].Value);
        }

        var message = string.Join(", ", parts) + (firstError is null ? string.Empty : ". " + firstError);
        return await AnswerAsync(message, firstError is null ? NoticeKind.Ok : NoticeKind.Warn, ct,
            gone: filed, changed: documents.Select(d => d.Id).Except(filed));
    }

    private async Task<IActionResult> BulkIgnoreAsync(List<Document> documents, CancellationToken ct)
    {
        var ignored = new List<long>();
        foreach (var document in documents)
        {
            // Ignoring a staged upload would strand its file in the staging area forever.
            if (await _actions.IgnoreAsync(document, ct) == IgnoreOutcome.Ignored)
            {
                ignored.Add(document.Id);
            }
        }

        var skipped = documents.Count - ignored.Count;
        return await AnswerAsync(
            skipped == 0 ? _l["{0} ignored", ignored.Count].Value : _l["{0} ignored, {1} skipped (still in the staging area).", ignored.Count, skipped].Value,
            skipped == 0 ? NoticeKind.Ok : NoticeKind.Warn, ct,
            gone: ignored, changed: documents.Select(d => d.Id).Except(ignored));
    }

    /// <summary>Reads what has no text yet, and recognises the fields nobody decided again in what has one.</summary>
    private async Task<IActionResult> BulkAnalyzeAsync(List<Document> documents, CancellationToken ct)
    {
        int started = 0, analyzed = 0;
        foreach (var document in documents.Where(IsOpen))
        {
            if (document.OcrState == OcrState.Done)
            {
                await _actions.ReanalyzeAsync(document, overwrite: false, ct);
                analyzed++;
            }
            else if (await _actions.ReadAgainAsync(document, ct))
            {
                started++;
            }
        }

        var parts = new List<string>();
        if (started > 0) { parts.Add(_l["Text recognition started for {0} document(s).", started].Value); }
        if (analyzed > 0) { parts.Add(_l["{0} document(s) analyzed again.", analyzed].Value); }
        return await AnswerAsync(
            parts.Count > 0 ? string.Join(" ", parts) : _l["{0} still processing", documents.Count].Value,
            NoticeKind.Ok, ct, changed: documents.Select(d => d.Id));
    }

    // ----- Loading ----------------------------------------------------------

    /// <summary>The documents of this list before any filter: what waits, or what was ignored.</summary>
    private IQueryable<Document> InList()
        => ShowingIgnored
            ? _db.Documents.AsNoTracking().IgnoredOf(_currentUser.UserId, IsAdmin, AllOwners)
            : _db.Documents.AsNoTracking().InInboxOf(_currentUser.UserId, IsAdmin, AllOwners);

    private IQueryable<Document> FilteredQuery()
    {
        var query = InList();

        if (!string.IsNullOrWhiteSpace(Search))
        {
            var pattern = $"%{Search.Trim()}%";
            // a number (RE 00017, re17: in its number range; just 17: in every one) finds the paper as well
            var options = _config.ResolveBarcodeOptions();
            var asn = options.Enabled ? options.ParseAsnLoosely(Search) : null;
            var (prefix, number) = (asn?.Prefix, asn?.Number);
            query = query.Where(d =>
                EF.Functions.ILike(d.Title, pattern) ||
                EF.Functions.ILike(d.OriginalFileName, pattern) ||
                (d.Correspondent != null && EF.Functions.ILike(d.Correspondent.Name, pattern)) ||
                (d.Recipient != null && EF.Functions.ILike(d.Recipient.Name, pattern)) ||
                (number != null && d.ArchiveSerialNumber == number && (prefix == null || d.ArchiveNumberPrefix == prefix)));
        }

        if (Origin is DocumentOrigin origin)
        {
            query = query.Where(d => d.Origin == origin);
        }

        if (LocationId is long locationId)
        {
            query = query.Where(d => !d.IsStaged && d.StorageLocationId == locationId);
        }

        if (!string.IsNullOrWhiteSpace(Folder))
        {
            var prefix = Folder.Trim().Trim('/');
            if (prefix.Length > 0)
            {
                var like = prefix.Replace("%", "\\%").Replace("_", "\\_") + "/%";
                query = query.Where(d => !d.IsStaged && EF.Functions.Like(d.RelativePath, like));
            }
        }

        return query;
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var query = FilteredQuery();

        TotalCount = await query.CountAsync(ct);
        TotalPages = TotalCount == 0 ? 1 : (int)Math.Ceiling(TotalCount / (double)PageSize);
        PageNumber = Math.Clamp(PageNumber, 1, TotalPages);

        await LoadRowsAsync(Ordered(query).Skip((PageNumber - 1) * PageSize).Take(PageSize), ct);
    }

    private IOrderedQueryable<Document> Ordered(IQueryable<Document> query) => Sort switch
    {
        "oldest" => query.OrderBy(d => d.CreateDate),
        "title" => query.OrderBy(d => d.Title).ThenByDescending(d => d.CreateDate),
        "date" => query.OrderByDescending(d => d.DocumentDate).ThenByDescending(d => d.CreateDate),
        _ => query.OrderByDescending(d => d.CreateDate)
    };

    /// <summary>The rows of <paramref name="documents"/> with all that is needed to draw them: the lists of the pickers and the reasons.</summary>
    private async Task LoadRowsAsync(IQueryable<Document> documents, CancellationToken ct)
    {
        Rows = await documents
            .Select(d => new InboxRow(
                d.Id,
                d.Token,
                d.Title,
                d.ThumbnailPath,
                d.DocumentTypeId,
                d.CorrespondentId,
                d.RecipientId,
                d.ProjectId,
                d.DocumentDate,
                d.DocumentTags.Select(t => t.TagId).ToList(),
                d.Recognition,
                d.OcrState,
                d.CreateDate,
                d.StorageLocationId,
                d.IsStaged,
                d.OriginalFileName,
                d.Origin,
                d.RelativePath,
                d.StorageLocation != null ? d.StorageLocation.Name : null,
                d.FileSize,
                d.FileModifiedUtc,
                d.Owner != null ? d.Owner.DisplayName : null,
                d.ArchiveSerialNumber,
                d.ArchiveNumberPrefix,
                d.IsEInvoice,
                d.GrossAmount,
                d.Currency,
                d.UpdateDate))
            .ToListAsync(ct);

        await LoadOptionsAsync(ct);
        _reasonsById = await _reasons.OfAsync(Rows.ToDictionary(r => r.Id, r => RecognitionNotes.Parse(r.Recognition)), ct);
    }

    private async Task LoadOptionsAsync(CancellationToken ct)
    {
        Recipients = await RecipientChoice.AllAsync(_db, ct);
        RecipientOptions = Recipients.Select(r => new SelectListItem(r.Name, r.Id.ToString())).ToList();

        DocumentTypeOptions = await _db.DocumentTypes.AsNoTracking()
            .Where(t => t.UpdateState != UpdateState.Deleted)
            .OrderBy(t => t.Name)
            .Select(t => new SelectListItem(t.Name, t.Id.ToString()))
            .ToListAsync(ct);

        CorrespondentOptions = await _db.Correspondents.AsNoTracking()
            .Where(c => c.UpdateState != UpdateState.Deleted)
            .OrderBy(c => c.Name)
            .Select(c => new SelectListItem(c.Name, c.Id.ToString()))
            .ToListAsync(ct);

        ProjectOptions = await _db.Projects.AsNoTracking()
            .Where(p => p.UpdateState != UpdateState.Deleted)
            .AccessibleTo(_currentUser)
            .OrderBy(p => p.Name)
            .Select(p => new SelectListItem(p.Name, p.Id.ToString()))
            .ToListAsync(ct);

        TagItems = await _db.Tags.AsNoTracking()
            .Where(t => t.UpdateState != UpdateState.Deleted)
            .OrderBy(t => t.Name)
            .Select(t => new SelectListItem(t.Name, t.Id.ToString()))
            .ToListAsync(ct);

        StorageLocations = await _db.StorageLocations.AsNoTracking()
            .Where(s => s.UpdateState != UpdateState.Deleted)
            .OrderByDescending(s => s.IsDefault)
            .ThenBy(s => s.Name)
            .Select(s => new LocationOption(s.Id, s.Name, s.IsDefault))
            .ToListAsync(ct);

        DefaultLocationId = await _edits.DefaultLocationIdAsync(ct);
    }

    // ----- Helpers ----------------------------------------------------------

    /// <summary>Loads a document the current user may change, else null (<see cref="RefusedAsync"/> says so).</summary>
    private async Task<Document?> LoadEditableAsync(long id, CancellationToken ct)
    {
        var document = await _db.Documents
            .Include(d => d.DocumentTags)
            .FirstOrDefaultAsync(d => d.Id == id && d.UpdateState != UpdateState.Deleted, ct);

        if (document is null
            || !await DocumentAccess.CanEditAsync(_db, document, _currentUser.UserId, IsAdmin, ct))
        {
            return null;
        }

        return document;
    }

    /// <summary>Writes what a person entered into the document and notes that it is theirs; the caller saves.</summary>
    private async Task TakeOverAsync(Document document, IEnumerable<DocumentValues> entered, CancellationToken ct)
    {
        var notes = RecognitionNotes.Of(document);
        foreach (var values in entered)
        {
            await _edits.ApplyAsync(document, values, notes, ct);
        }

        notes.SaveTo(document);
        document.UpdateState = UpdateState.Updated;
        document.UpdateDate = DateTime.UtcNow;
        document.UpdateUserId = _currentUser.UserId;
    }

    private Task<IActionResult> RefusedAsync(CancellationToken ct)
        => AnswerAsync(_l["You are not allowed to change this document."].Value, NoticeKind.Warn, ct);

    /// <summary>
    /// What an action answers. The page script gets the message, the documents that left the list, those whose card has to be drawn again and the new
    /// counts; a browser without it gets the message on the page it comes back to.
    /// </summary>
    private async Task<IActionResult> AnswerAsync(
        string? text, NoticeKind kind, CancellationToken ct, IEnumerable<long>? gone = null, IEnumerable<long>? changed = null)
    {
        if (Request.Headers.XRequestedWith != "fetch")
        {
            this.Notify(text, kind);
            return RedirectBack();
        }

        var total = await FilteredQuery().CountAsync(ct);
        return new JsonResult(new
        {
            text,
            tone = kind switch { NoticeKind.Ok => "success", NoticeKind.Info => "info", NoticeKind.Warn => "warning", _ => "danger" },
            gone = gone ?? [],
            changed = changed ?? [],
            total,
            totalText = _l[total == 1 ? "{0} document" : "{0} documents", total.ToString("N0", global::System.Globalization.CultureInfo.CurrentCulture)].Value,
            waiting = await _inbox.CountPendingAsync(ct),
        });
    }

    /// <summary>The address of this list as it is filtered, sorted and paged.</summary>
    public string ListUrl => Url.Page("/Inbox/Index", ListRoute) ?? "/Inbox";

    private object ListRoute => new
    {
        Search,
        Origin,
        LocationId,
        Folder,
        Sort = string.Equals(Sort, "added", StringComparison.OrdinalIgnoreCase) ? null : Sort,
        State = ShowingIgnored ? "ignored" : null,
        AllOwners = AllOwners ? true : (bool?)null,
        PageNumber = PageNumber > 1 ? PageNumber : (int?)null
    };

    private IActionResult RedirectBack() => RedirectToPage(ListRoute);
}
