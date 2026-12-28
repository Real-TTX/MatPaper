using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Barcodes;
using MatPaper.Services.Recognition;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.Documents;

public class EditModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly DocumentStorageService _storage;
    private readonly CurrentUser _currentUser;
    private readonly ShareLinkService _shareLinks;
    private readonly DocumentActions _actions;
    private readonly DocumentFilingService _filing;
    private readonly DocumentEdits _edits;
    private readonly FieldReasons _reasons;
    private readonly ArchiveNumberService _numbers;
    private readonly MatPaper.Configuration.AppConfig _config;
    private readonly IStringLocalizer<SharedResource> _l;

    public EditModel(
        AppDbContext db,
        DocumentStorageService storage,
        CurrentUser currentUser,
        ShareLinkService shareLinks,
        DocumentActions actions,
        DocumentFilingService filing,
        DocumentEdits edits,
        FieldReasons reasons,
        ArchiveNumberService numbers,
        MatPaper.Configuration.AppConfig config,
        IStringLocalizer<SharedResource> l)
    {
        _db = db;
        _storage = storage;
        _currentUser = currentUser;
        _shareLinks = shareLinks;
        _actions = actions;
        _filing = filing;
        _edits = edits;
        _reasons = reasons;
        _numbers = numbers;
        _config = config;
        _l = l;
    }

    /// <summary>Where "Back" and post-save redirects go (local URLs only); e.g. /Inbox.</summary>
    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public string BackUrl => !string.IsNullOrEmpty(ReturnUrl) && Url.IsLocalUrl(ReturnUrl) ? ReturnUrl : "/Documents";

    /// <summary>True while the file still sits in the inbox staging area (not filed yet).</summary>
    public bool IsStaged { get; private set; }

    public DocumentOrigin Origin { get; private set; }

    public List<ShareLink> ShareLinks { get; private set; } = new();
    public string ShareBaseUrl { get; private set; } = string.Empty;
    public string? InvoiceNumber { get; private set; }
    public Document? EInvoice { get; private set; }

    // Ownership / sharing / review state for the current viewer.
    public bool IsOwner { get; private set; }
    public bool CanEdit { get; private set; }
    public ReviewState ReviewState { get; private set; }
    public bool IsCommon { get; private set; }
    public string? OwnerName { get; private set; }
    public List<UserShareView> UserShares { get; private set; } = new();
    public List<SelectListItem> ShareUserOptions { get; private set; } = new();

    /// <summary>Bound only for the "share with user" picker on the edit page.</summary>
    public long? ShareUserId { get; set; }

    public record UserShareView(long ShareId, long UserId, string UserName, bool CanEdit);

    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    [BindProperty]
    public long[] SelectedTagIds { get; set; } = Array.Empty<long>();

    /// <summary>What the form showed when it was drawn (<see cref="SeenValues"/>).</summary>
    [BindProperty]
    public string? Seen { get; set; }

    // Read-only facts for the preview panel.
    public Guid Token { get; private set; }
    public string? ThumbnailPath { get; private set; }
    public OcrState OcrState { get; private set; }
    public int PageCount { get; private set; }
    public long FileSize { get; private set; }
    public string OriginalFileName { get; private set; } = string.Empty;
    public DateTime AddedDate { get; private set; }

    // Advanced / raw facts.
    public string? OcrText { get; private set; }
    public string? ContentHash { get; private set; }
    public string? RelativePath { get; private set; }
    public string? StorageLocationName { get; private set; }

    // Option lists.
    /// <summary>Who a document can be for, with their presets; without any the page says nothing about recipients.</summary>
    public List<RecipientChoice> Recipients { get; private set; } = new();
    public bool HasRecipients => Recipients.Count > 0;
    public IEnumerable<SelectListItem> RecipientOptions
        => Recipients.Select(r => new SelectListItem(r.Name, r.Id.ToString())).Concat(_deletedRecipient is null ? [] : [_deletedRecipient]);

    /// <summary>The recipient of the document when it was deleted since: the page still says whose it is.</summary>
    private SelectListItem? _deletedRecipient;

    public List<SelectListItem> DocumentTypeOptions { get; private set; } = new();
    public List<SelectListItem> CorrespondentOptions { get; private set; } = new();
    public List<SelectListItem> ProjectOptions { get; private set; } = new();
    public List<SelectListItem> StorageLocationOptions { get; private set; } = new();
    public List<TagOption> TagOptions { get; private set; } = new();
    public List<SelectListItem> TagItems { get; private set; } = new();

    /// <summary>The colour of every tag and every project by id: the picker shows it as a dot before the name.</summary>
    public Dictionary<string, string?> TagColours => TagOptions.ToDictionary(t => t.Id.ToString(), t => t.Color);
    public Dictionary<string, string?> ProjectColours { get; private set; } = new();

    /// <summary>The document as it is saved: the reasons are about its values, not about what was typed since.</summary>
    public Document Saved { get; private set; } = new();

    /// <summary>Why its fields have the values the recognition gave them.</summary>
    public DocumentReasons Reasons { get; private set; } = DocumentReasons.None;

    /// <summary>What the presets of its recipient put into the fields.</summary>
    public PresetState Presets { get; private set; } = new("Input.RecipientId", "SelectedTagIds", "Input.ProjectId", "Input.StorageLocationId");

    /// <summary>The archive number feature is switched on (System, Archive numbers): only then the page has anything of it.</summary>
    public bool AsnEnabled => _config.ArchiveNumbersEnabled;

    /// <summary>The number ranges with the number the "Next free number" button puts into the field, the default range first.</summary>
    public IReadOnlyList<ArchiveNumberRangeUse> NumberRanges { get; private set; } = [];

    /// <summary>The range is a field of its own as soon as there is more than one to choose from.</summary>
    public bool HasSeveralRanges => NumberRanges.Count > 1;

    /// <summary>The range the field shows (the one of the document, else the default).</summary>
    public ArchiveNumberRangeUse? ChosenRange => NumberRanges.FirstOrDefault(r => r.Range.Prefix == Input.ArchiveNumberPrefix) ?? NumberRanges.FirstOrDefault();

    /// <summary>The number as it is written on a label (ASN 00017), or null when the document has none.</summary>
    public string? ArchiveNumberText { get; private set; }

    /// <summary>A copy with the number printed on it can be made: the document is a PDF.</summary>
    public bool CanStamp { get; private set; }

    /// <summary>A label can be looked for on the document: it is a PDF or an image.</summary>
    public bool CanReadNumber { get; private set; }

    public class InputModel
    {
        public string Title { get; set; } = string.Empty;
        public DateTime? DocumentDate { get; set; }

        /// <summary>The number of the paper original (the sticker on it); empty = none.</summary>
        public long? ArchiveSerialNumber { get; set; }

        /// <summary>The letters of the number range the number counts in.</summary>
        public string? ArchiveNumberPrefix { get; set; }

        /// <summary>The form has a field for the recipient (there are recipients); without it the document keeps the one it has.</summary>
        public bool HasRecipient { get; set; }
        public long? RecipientId { get; set; }
        public long? DocumentTypeId { get; set; }
        public long? CorrespondentId { get; set; }
        public long? ProjectId { get; set; }
        public long? StorageLocationId { get; set; }

        // The amounts of an invoice or a quote, as typed (German or English notation); an e-invoice keeps the ones of its data.
        public string? GrossAmount { get; set; }
        public string? NetAmount { get; set; }
        public string? TaxAmount { get; set; }
        public string? Currency { get; set; }
        public DateTime? DueDate { get; set; }
        public string? InvoiceNumber { get; set; }
    }

    public record TagOption(long Id, string Name, string? Color, bool Selected);

    public async Task<IActionResult> OnGetAsync()
    {
        ViewData["Breadcrumb"] = "Documents / Edit";

        if (Id == 0)
        {
            return NotFound();
        }

        var document = await LoadForPageAsync();
        if (document == null)
        {
            return NotFound();
        }

        Input = new InputModel
        {
            Title = document.Title,
            DocumentDate = document.DocumentDate,
            ArchiveSerialNumber = document.ArchiveSerialNumber,
            ArchiveNumberPrefix = document.ArchiveNumberPrefix,
            RecipientId = document.RecipientId,
            DocumentTypeId = document.DocumentTypeId,
            CorrespondentId = document.CorrespondentId,
            ProjectId = document.ProjectId,
            StorageLocationId = document.StorageLocationId,
            GrossAmount = Money.ToInput(document.GrossAmount),
            NetAmount = Money.ToInput(document.NetAmount),
            TaxAmount = Money.ToInput(document.TaxAmount),
            Currency = document.Currency,
            DueDate = document.DueDate,
            InvoiceNumber = document.InvoiceNumber
        };

        SelectedTagIds = document.DocumentTags.Select(dt => dt.TagId).ToArray();

        // Staged documents preselect the default location as their filing target.
        if (document.IsStaged && Input.StorageLocationId is null)
        {
            Input.StorageLocationId = await _edits.DefaultLocationIdAsync(HttpContext.RequestAborted);
        }

        Seen = SeenValues.Of(document, Input.StorageLocationId).ToJson();
        await RenderAsync(document);
        return Page();
    }

    /// <summary>The document with everything the page shows of it, only to be read.</summary>
    private Task<Document?> LoadForPageAsync()
        => _db.Documents
            .AsNoTracking()
            .Include(d => d.DocumentTags)
            .Include(d => d.Owner)
            .Include(d => d.StorageLocation)
            .Include(d => d.Shares).ThenInclude(s => s.User)
            .AsSplitQuery()
            .AccessibleTo(_currentUser)
            .FirstOrDefaultAsync(d => d.Id == Id && d.UpdateState != UpdateState.Deleted);

    /// <summary>Fills everything the view needs (preview facts, option lists, reasons, access/sharing state) for a document as it is saved.</summary>
    private async Task RenderAsync(Document document)
    {
        var notes = RecognitionNotes.Of(document);
        Saved = document;
        Reasons = await _reasons.OfAsync(notes, HttpContext.RequestAborted);
        Presets = Presets.With(notes, document.DocumentTags.Select(t => t.TagId).ToList(), document.ProjectId, document.StorageLocationId, document.IsStaged,
            document.IsStaged ? await _edits.DefaultLocationIdAsync(HttpContext.RequestAborted) : null);
        IsStaged = document.IsStaged;
        Origin = document.Origin;
        FillPreview(document);
        await BuildOptionListsAsync(SelectedTagIds);
        await BuildAccessViewAsync(document, HttpContext.RequestAborted);
        Forwards = await _db.DocumentForwards.AsNoTracking()
            .Where(f => f.DocumentId == Id && f.State == DocumentForwardState.Sent)
            .OrderByDescending(f => f.SentAt)
            .Select(f => new ForwardView(f.SentAt, f.ExportTask!.Name))
            .ToListAsync(HttpContext.RequestAborted);
        ShareLinks = await _shareLinks.ListForDocumentAsync(Id, HttpContext.RequestAborted);
        ShareBaseUrl = $"{Request.Scheme}://{Request.Host}";

        if (AsnEnabled)
        {
            ArchiveNumberText = document.ArchiveSerialNumber is long number ? _config.ResolveBarcodeOptions().AsnReadable(document.ArchiveNumberPrefix, number) : null;
            CanStamp = string.Equals(Path.GetExtension(document.OriginalFileName), ".pdf", StringComparison.OrdinalIgnoreCase);
            CanReadNumber = BarcodeReader.Supports(Path.GetExtension(document.OriginalFileName));
            NumberRanges = await _numbers.ListAsync(HttpContext.RequestAborted);
        }
    }

    public sealed record ForwardView(DateTime? SentAt, string Rule);

    /// <summary>When a rule forwarded the document (by mail, to a webhook).</summary>
    public IReadOnlyList<ForwardView> Forwards { get; private set; } = [];

    /// <summary>Populates the ownership / sharing / review view-model for the current viewer.</summary>
    private async Task BuildAccessViewAsync(Document document, CancellationToken ct)
    {
        IsOwner = DocumentAccess.IsOwnerOrAdmin(document, _currentUser.UserId, _currentUser.IsAdmin);
        CanEdit = await DocumentAccess.CanEditAsync(_db, document, _currentUser.UserId, _currentUser.IsAdmin, ct);
        ReviewState = document.ReviewState;
        IsCommon = document.IsCommon;
        OwnerName = document.Owner?.DisplayName ?? document.Owner?.Username;

        UserShares = document.Shares
            .Where(s => s.UpdateState != UpdateState.Deleted)
            .Select(s => new UserShareView(
                s.Id,
                s.UserId,
                s.User != null ? (s.User.DisplayName ?? s.User.Username) : $"#{s.UserId}",
                s.CanEdit))
            .OrderBy(s => s.UserName)
            .ToList();

        if (IsOwner)
        {
            var alreadyShared = UserShares.Select(s => s.UserId).ToHashSet();
            var users = await _db.Users
                .AsNoTracking()
                .Where(u => u.IsActive && u.Id != document.OwnerId)
                .OrderBy(u => u.DisplayName)
                .Select(u => new { u.Id, u.DisplayName, u.Username })
                .ToListAsync(ct);

            ShareUserOptions = users
                .Where(u => !alreadyShared.Contains(u.Id))
                .Select(u => new SelectListItem(u.DisplayName ?? u.Username, u.Id.ToString()))
                .ToList();
        }
    }

    public async Task<IActionResult> OnPostCreateShareAsync(int expiryDays)
    {
        var document = await LoadAccessibleAsync(HttpContext.RequestAborted);
        if (document == null)
        {
            return NotFound();
        }

        if (!DocumentAccess.IsOwnerOrAdmin(document, _currentUser.UserId, _currentUser.IsAdmin))
        {
            return Forbid();
        }

        DateTime? expiresAt = expiryDays > 0 ? DateTime.UtcNow.AddDays(expiryDays) : null;
        await _shareLinks.CreateAsync(Id, expiresAt, HttpContext.RequestAborted);

        return RedirectToPage("Edit", new { id = Id });
    }

    public async Task<IActionResult> OnPostRevokeShareAsync(long shareLinkId)
    {
        var document = await LoadAccessibleAsync(HttpContext.RequestAborted);
        if (document == null)
        {
            return NotFound();
        }

        if (!DocumentAccess.IsOwnerOrAdmin(document, _currentUser.UserId, _currentUser.IsAdmin))
        {
            return Forbid();
        }

        // Only revoke a link that actually belongs to this document.
        var belongs = await _db.ShareLinks.AnyAsync(l => l.Id == shareLinkId && l.DocumentId == Id, HttpContext.RequestAborted);
        if (belongs)
        {
            await _shareLinks.RevokeAsync(shareLinkId, HttpContext.RequestAborted);
        }

        return RedirectToPage("Edit", new { id = Id });
    }

    public async Task<IActionResult> OnPostShareUserAsync(long shareUserId, bool canEdit)
    {
        var document = await LoadAccessibleAsync(HttpContext.RequestAborted);
        if (document == null)
        {
            return NotFound();
        }

        if (!DocumentAccess.IsOwnerOrAdmin(document, _currentUser.UserId, _currentUser.IsAdmin))
        {
            return Forbid();
        }

        // Cannot share with the owner or a non-existent/inactive user.
        var targetExists = await _db.Users.AnyAsync(u => u.Id == shareUserId && u.IsActive, HttpContext.RequestAborted);
        if (!targetExists || shareUserId == document.OwnerId)
        {
            return RedirectToPage("Edit", new { id = Id });
        }

        var now = DateTime.UtcNow;
        var existing = await _db.DocumentShares
            .FirstOrDefaultAsync(s => s.DocumentId == Id && s.UserId == shareUserId, HttpContext.RequestAborted);

        if (existing == null)
        {
            _db.DocumentShares.Add(new DocumentShare
            {
                DocumentId = Id,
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

        await _db.SaveChangesAsync(HttpContext.RequestAborted);
        return RedirectToPage("Edit", new { id = Id });
    }

    public async Task<IActionResult> OnPostRevokeUserShareAsync(long shareId)
    {
        var document = await LoadAccessibleAsync(HttpContext.RequestAborted);
        if (document == null)
        {
            return NotFound();
        }

        if (!DocumentAccess.IsOwnerOrAdmin(document, _currentUser.UserId, _currentUser.IsAdmin))
        {
            return Forbid();
        }

        var share = await _db.DocumentShares
            .FirstOrDefaultAsync(s => s.Id == shareId && s.DocumentId == Id, HttpContext.RequestAborted);
        if (share != null)
        {
            share.UpdateState = UpdateState.Deleted;
            share.UpdateDate = DateTime.UtcNow;
            share.UpdateUserId = _currentUser.UserId;
            await _db.SaveChangesAsync(HttpContext.RequestAborted);
        }

        return RedirectToPage("Edit", new { id = Id });
    }

    public async Task<IActionResult> OnPostSetCommonAsync(bool isCommon)
    {
        var document = await LoadAccessibleAsync(HttpContext.RequestAborted);
        if (document == null)
        {
            return NotFound();
        }

        if (!DocumentAccess.IsOwnerOrAdmin(document, _currentUser.UserId, _currentUser.IsAdmin))
        {
            return Forbid();
        }

        document.IsCommon = isCommon;
        document.UpdateState = UpdateState.Updated;
        document.UpdateDate = DateTime.UtcNow;
        document.UpdateUserId = _currentUser.UserId;
        await _db.SaveChangesAsync(HttpContext.RequestAborted);

        return RedirectToPage("Edit", new { id = Id });
    }

    /// <summary>Loads the document (tracked) only if the current user may access it.</summary>
    private async Task<Document?> LoadAccessibleAsync(CancellationToken ct)
    {
        if (Id == 0)
        {
            return null;
        }

        return await _db.Documents
            .AccessibleTo(_currentUser)
            .FirstOrDefaultAsync(d => d.Id == Id && d.UpdateState != UpdateState.Deleted, ct);
    }

    /// <summary>Save metadata. Staged documents stay in the inbox; filed ones are re-filed per template.</summary>
    public Task<IActionResult> OnPostAsync() => SaveAsync(confirm: false);

    /// <summary>Save metadata, then file the document into the selected location and mark it reviewed.</summary>
    public Task<IActionResult> OnPostSaveConfirmAsync() => SaveAsync(confirm: true);

    /// <summary>
    /// The typed amounts, completed (two of gross, net and VAT give the third), or null with an error in the model state. The currency
    /// defaults to the euro once there is an amount.
    /// </summary>
    private (decimal? Gross, decimal? Net, decimal? Tax, string? Currency)? ReadAmounts()
    {
        decimal? Read(string? text, string field)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            if (Money.TryParse(text, out var value))
            {
                return value;
            }

            ModelState.AddModelError(field, _l["This is not an amount (for example 1.234,56)."]);
            return null;
        }

        var gross = Read(Input.GrossAmount, "Input.GrossAmount");
        var net = Read(Input.NetAmount, "Input.NetAmount");
        var tax = Read(Input.TaxAmount, "Input.TaxAmount");
        if (!ModelState.IsValid)
        {
            return null;
        }

        string? currency = null;
        if (!string.IsNullOrWhiteSpace(Input.Currency))
        {
            currency = Money.NormalizeCurrency(Input.Currency);
            if (currency is null)
            {
                ModelState.AddModelError("Input.Currency", _l["A currency is three letters, for example EUR."]);
                return null;
            }
        }

        if (Money.Complete(gross, net, tax) is not { } complete)
        {
            ModelState.AddModelError("Input.GrossAmount", _l["Net and VAT do not add up to the gross amount."]);
            return null;
        }

        return (complete.Gross, complete.Net, complete.Tax, complete.Gross is null ? null : currency ?? "EUR");
    }

    private async Task<IActionResult> SaveAsync(bool confirm)
    {
        ViewData["Breadcrumb"] = "Documents / Edit";

        if (Id == 0)
        {
            return NotFound();
        }

        var document = await _db.Documents
            .Include(d => d.DocumentTags)
            .Include(d => d.Owner)
            .Include(d => d.StorageLocation)
            .Include(d => d.Shares).ThenInclude(s => s.User)
            .AsSplitQuery()
            .AccessibleTo(_currentUser)
            .FirstOrDefaultAsync(d => d.Id == Id);

        if (document == null || document.UpdateState == UpdateState.Deleted)
        {
            return NotFound();
        }

        if (!await DocumentAccess.CanEditAsync(_db, document, _currentUser.UserId, _currentUser.IsAdmin, HttpContext.RequestAborted))
        {
            return Forbid();
        }

        // What was found since the page was drawn stays where the person left the field alone.
        var unseen = new HashSet<string>(StringComparer.Ordinal);
        var seen = SeenValues.Parse(Seen);
        var entered = new DocumentValues
        {
            Title = Input.Title,
            RecipientId = Input.HasRecipient ? Input.RecipientId : default(Posted<long?>),
            CorrespondentId = Input.CorrespondentId,
            DocumentTypeId = Input.DocumentTypeId,
            DocumentDate = Input.DocumentDate,
            ProjectId = Input.ProjectId,
            TagIds = SelectedTagIds ?? [],
            StorageLocationId = Input.StorageLocationId
        };
        entered = seen?.Rebase(entered, document, unseen) ?? entered;
        Input.StorageLocationId = entered.StorageLocationId.Value;

        var title = entered.Title?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(title))
        {
            ModelState.AddModelError("Input.Title", _l["Title is required."]);
        }

        // Filed documents always need a location; staged ones only remember a target
        // (filing falls back to the default location when none is chosen).
        if (!document.IsStaged && Input.StorageLocationId is null)
        {
            ModelState.AddModelError("Input.StorageLocationId", _l["A storage location is required."]);
        }

        // The archive number is the number of one document: a positive number nobody else has. (Switched off, the
        // page has no such field and the number the document has stays as it is.)
        var archiveNumber = AsnEnabled ? TypedNumber(document) : document.GetArchiveNumber();
        if (archiveNumber is { } wantedNumber && wantedNumber != document.GetArchiveNumber())
        {
            await ValidateArchiveNumberAsync(wantedNumber, document.Id);
        }

        // The amounts: typed for a document without structured data; an e-invoice keeps the ones of its data (the page shows them read-only).
        var amounts = document.IsEInvoice ? null : ReadAmounts();

        if (!ModelState.IsValid)
        {
            await RenderAsync(document);
            return Page();
        }

        // The NEW location must be active; the OLD one is loaded even if it was
        // soft-deleted, because the file physically still lives under its root and
        // must be moved from there.
        StorageLocation? newLoc = null;
        if (Input.StorageLocationId is long newLocId)
        {
            newLoc = await _db.StorageLocations
                .Include(s => s.Connection)
                .FirstOrDefaultAsync(s => s.Id == newLocId && s.UpdateState != UpdateState.Deleted);
            if (newLoc == null)
            {
                ModelState.AddModelError("Input.StorageLocationId", _l["Please select a valid storage location."]);
                await RenderAsync(document);
                return Page();
            }
        }

        // The values: what the person changed is theirs from now on, the rest stays what it was.
        var oldLocationId = document.StorageLocationId;
        var notes = RecognitionNotes.Of(document);
        await _edits.ApplyAsync(document, entered, notes, HttpContext.RequestAborted);

        if (!document.IsStaged && Input.StorageLocationId != oldLocationId)
        {
            document.StorageLocationId = Input.StorageLocationId;
            notes.Decided(RecognitionField.Location, changed: true, confirm: false);
        }

        if (amounts is { } typed)
        {
            ApplyAmounts(document, typed, seen, notes, unseen);
        }

        if (document.ReviewState == ReviewState.Reviewed)
        {
            // Whoever saves a document of the archive has seen it. (One in the inbox is confirmed by taking it over.)
            DocumentEdits.Confirm(document, notes, unseen);
        }

        notes.SaveTo(document);
        document.SetArchiveNumber(archiveNumber);
        document.UpdateState = UpdateState.Updated;
        document.UpdateDate = DateTime.UtcNow;
        document.UpdateUserId = _currentUser.UserId;

        // Nothing is saved yet: show the page again with what was typed, beside the document as it still is.
        async Task<IActionResult> BackToFormAsync()
        {
            _db.ChangeTracker.Clear();
            if (await LoadForPageAsync() is not { } saved)
            {
                return NotFound();
            }

            await RenderAsync(saved);
            return Page();
        }

        // Move / relocate the physical file of a FILED document to match the new
        // metadata. Staged files stay in the inbox area until confirmed. A missing or
        // locked source file must not surface as a 500 — fail the save cleanly.
        StorageLocation? movedFromLoc = null;
        string? movedFromPath = null;
        if (!document.IsStaged && newLoc != null && !string.IsNullOrEmpty(document.RelativePath))
        {
            var oldLoc = oldLocationId is long oldId
                ? await _db.StorageLocations.Include(s => s.Connection).FirstOrDefaultAsync(s => s.Id == oldId)
                : null;

            // A file MatPaper found where it lay keeps its path: only an explicit change of
            // storage location moves it, and even then its folders are left alone.
            var keepFolders = document.Origin == DocumentOrigin.StorageScan;
            var locationChanged = oldLoc != null && oldLoc.Id != newLoc.Id;

            if (oldLoc != null && (locationChanged || !keepFolders))
            {
                var ct = HttpContext.RequestAborted;
                var effectiveDate = document.DocumentDate ?? document.FileModifiedUtc ?? document.CreateDate;
                var desiredRelativePath = _storage.BuildRelativePath(
                    newLoc, title, effectiveDate,
                    await _db.Correspondents.Where(c => c.Id == document.CorrespondentId).Select(c => c.Name).FirstOrDefaultAsync(ct),
                    await _db.DocumentTypes.Where(t => t.Id == document.DocumentTypeId).Select(t => t.Name).FirstOrDefaultAsync(ct),
                    document.OriginalFileName, document.Token, archiveNumber,
                    await _db.Recipients.Where(r => r.Id == document.RecipientId).Select(r => r.Name).FirstOrDefaultAsync(ct));

                try
                {
                    var pathBefore = document.RelativePath;
                    document.RelativePath = locationChanged
                        ? await _storage.RelocateAsync(oldLoc, document.RelativePath, newLoc, desiredRelativePath, HttpContext.RequestAborted, cleanupEmptyDirectories: !keepFolders)
                        : await _storage.MoveAsync(oldLoc, document.RelativePath, desiredRelativePath, HttpContext.RequestAborted, cleanupEmptyDirectories: !keepFolders);
                    if (document.RelativePath != pathBefore)
                    {
                        movedFromLoc = oldLoc;
                        movedFromPath = pathBefore;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ModelState.AddModelError(string.Empty, _l["The document file could not be moved: {0} No changes were saved.", ex.Message]);
                    return await BackToFormAsync();
                }
            }
        }

        // The file already moved when the save fails: put it back so file and database keep agreeing.
        async Task PutFileBackAsync()
        {
            if (movedFromLoc != null && movedFromPath != null && newLoc != null)
            {
                try
                {
                    document.RelativePath = await _storage.RelocateAsync(newLoc, document.RelativePath, movedFromLoc, movedFromPath, CancellationToken.None, cleanupEmptyDirectories: false);
                }
                catch
                {
                    // nothing more to do here; the original error is what gets reported
                }
            }
        }

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (DocumentIngestService.IsNumberTaken(ex))
        {
            // somebody took the number between the check above and the save
            await PutFileBackAsync();
            ModelState.AddModelError("Input.ArchiveSerialNumber", _l["This archive number is used by another document."]);
            return await BackToFormAsync();
        }
        catch
        {
            await PutFileBackAsync();
            throw;
        }

        await _filing.WriteMetadataFileAsync(document, HttpContext.RequestAborted);

        if (confirm)
        {
            // Filing moves the staged file out from under the still-running OCR worker.
            if (document.OcrState == OcrState.Pending)
            {
                this.Notify(_l["The document is still being processed — try confirming again in a moment."].Value, NoticeKind.Warn);
                return RedirectToPage("Edit", new { id = Id, returnUrl = ReturnUrl });
            }

            // The physical move, if any, already happened above.
            var result = await _actions.ConfirmAsync(document, Input.StorageLocationId, refile: false, HttpContext.RequestAborted, unseen);
            if (!result.Success)
            {
                this.Notify(result.Error, NoticeKind.Danger);
                return RedirectToPage("Edit", new { id = Id, returnUrl = ReturnUrl });
            }

            this.Notify(_l["\"{0}\" taken into the archive", document.Title].Value);
            return LocalRedirect(!string.IsNullOrEmpty(ReturnUrl) && Url.IsLocalUrl(ReturnUrl) ? ReturnUrl : "/Inbox");
        }

        this.Notify(_l["Saved."].Value);
        return LocalRedirect(BackUrl);
    }

    /// <summary>
    /// The amounts, the due date and the invoice number as typed; each is the person's when it is another one than before. One they left as it was drawn keeps
    /// what was found meanwhile.
    /// </summary>
    private void ApplyAmounts(
        Document document, (decimal? Gross, decimal? Net, decimal? Tax, string? Currency) typed, SeenValues? seen, RecognitionNotes notes, HashSet<string> unseen)
    {
        bool IsEntered<T>(string field, T value, T? shown, T now)
        {
            var isLeft = seen is not null && EqualityComparer<T>.Default.Equals(value, shown) && !EqualityComparer<T>.Default.Equals(value, now);
            if (isLeft) { unseen.Add(field); }
            return !isLeft && !EqualityComparer<T>.Default.Equals(value, now);
        }

        var amounts = (typed.Gross, typed.Net, typed.Tax, typed.Currency);
        if (IsEntered(RecognitionField.Amount, amounts, (seen?.GrossAmount, seen?.NetAmount, seen?.TaxAmount, seen?.Currency),
            (document.GrossAmount, document.NetAmount, document.TaxAmount, document.Currency)))
        {
            (document.GrossAmount, document.NetAmount, document.TaxAmount, document.Currency) = amounts;
            notes.Decided(RecognitionField.Amount, changed: true, confirm: false);
        }

        DateTime? due = Input.DueDate is DateTime date ? DateTime.SpecifyKind(date.Date, DateTimeKind.Utc) : null;
        if (IsEntered(RecognitionField.DueDate, due, seen?.DueDate, document.DueDate))
        {
            document.DueDate = due;
            notes.Decided(RecognitionField.DueDate, changed: true, confirm: false);
        }

        var number = string.IsNullOrWhiteSpace(Input.InvoiceNumber) ? null : Input.InvoiceNumber.Trim();
        if (IsEntered(RecognitionField.Number, number, seen?.InvoiceNumber, document.InvoiceNumber))
        {
            document.InvoiceNumber = number;
            notes.Decided(RecognitionField.Number, changed: true, confirm: false);
        }
    }

    /// <summary>
    /// Looks for a label on the first sheet of the document and puts its number into the field - as a suggestion: the
    /// page is shown again with the values as they were typed, nothing is saved.
    /// </summary>
    public async Task<IActionResult> OnPostReadNumberAsync()
    {
        ViewData["Breadcrumb"] = "Documents / Edit";
        if (Id == 0 || !AsnEnabled)
        {
            return NotFound();
        }

        var document = await _db.Documents
            .Include(d => d.DocumentTags)
            .Include(d => d.Owner)
            .Include(d => d.StorageLocation).ThenInclude(s => s!.Connection)
            .Include(d => d.Shares).ThenInclude(s => s.User)
            .AsSplitQuery()
            .AccessibleTo(_currentUser)
            .FirstOrDefaultAsync(d => d.Id == Id && d.UpdateState != UpdateState.Deleted);
        if (document is null)
        {
            return NotFound();
        }

        if (!await DocumentAccess.CanEditAsync(_db, document, _currentUser.UserId, _currentUser.IsAdmin, HttpContext.RequestAborted))
        {
            return Forbid();
        }

        var extension = Path.GetExtension(document.OriginalFileName);
        if (!BarcodeReader.Supports(extension))
        {
            this.NotifyNow(_l["Only a PDF or an image can be searched for a label."].Value, NoticeKind.Warn);
            await RenderAsync(document);
            return Page();
        }

        byte[] bytes;
        try
        {
            await using var stream = await _storage.OpenDocumentReadAsync(document, HttpContext.RequestAborted);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, HttpContext.RequestAborted);
            bytes = copy.ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.NotifyNow(_l["The document file could not be read."].Value, NoticeKind.Danger);
            await RenderAsync(document);
            return Page();
        }

        // only the label matters here: no need to look for separator sheets
        var options = _config.ResolveBarcodeOptions() with { Enabled = true, SplitAtSeparators = false };
        var scan = await Task.Run(() => BarcodeReader.Scan(bytes, extension, options, HttpContext.RequestAborted), HttpContext.RequestAborted);
        var found = scan?.AsnOn(new[] { 1 });

        // the field shows what was found, not what was in it
        ModelState.Remove("Input.ArchiveSerialNumber");
        ModelState.Remove("Input.ArchiveNumberPrefix");
        if (found is { } number)
        {
            Input.ArchiveSerialNumber = number.Number;
            Input.ArchiveNumberPrefix = number.Prefix;
            this.NotifyNow(_l["Found {0} on the first page. Save to take it over.", options.AsnReadable(number.Prefix, number.Number)].Value, NoticeKind.Info);
            if (number != document.GetArchiveNumber())
            {
                await ValidateArchiveNumberAsync(number, document.Id);
            }
        }
        else
        {
            this.NotifyNow(_l["No archive number found on the first page."].Value, NoticeKind.Warn);
        }

        await RenderAsync(document);
        return Page();
    }

    /// <summary>The number in the field with the range beside it (without that field: the range of the document, else the default one).</summary>
    private ArchiveNumber? TypedNumber(Document document)
    {
        var ranges = _config.ResolveBarcodeOptions();
        return Input.ArchiveSerialNumber is long number
            ? new ArchiveNumber(ranges.FindRange(Input.ArchiveNumberPrefix)?.Prefix ?? document.ArchiveNumberPrefix ?? ranges.DefaultRange.Prefix, number)
            : null;
    }

    /// <summary>
    /// Checks a number typed into the field: a positive number that no other document has in its range. When another one
    /// has it, the message names it if the user may see it.
    /// </summary>
    private async Task ValidateArchiveNumberAsync(ArchiveNumber number, long documentId)
    {
        const string field = "Input.ArchiveSerialNumber";
        if (number.Number is < 1 or > ArchiveNumberRange.MaxNumber)
        {
            ModelState.AddModelError(field, _l["Enter a whole number greater than zero."]);
            return;
        }

        var holder = await _db.Documents.AsNoTracking()
            .Holding(number)
            .Where(d => d.Id != documentId)
            .Select(d => new { d.Id, d.Title })
            .FirstOrDefaultAsync(HttpContext.RequestAborted);
        if (holder is null)
        {
            return;
        }

        var visible = await _db.Documents.AsNoTracking().AccessibleTo(_currentUser).AnyAsync(d => d.Id == holder.Id, HttpContext.RequestAborted);
        ModelState.AddModelError(field, visible
            ? _l["This archive number is used by \"{0}\".", holder.Title]
            : _l["This archive number is used by another document."]);
    }

    /// <summary>Recognises the fields again: the empty ones and those nobody decided, with <paramref name="overwrite"/> all of them.</summary>
    public async Task<IActionResult> OnPostReanalyzeAsync(bool overwrite)
    {
        var document = await LoadEditableAsync();
        if (document is null)
        {
            return NotFound();
        }

        var result = await _actions.ReanalyzeAsync(document, overwrite, HttpContext.RequestAborted);
        if (result.FileUnreadable)
        {
            this.Notify(_l["The document file could not be read."].Value, NoticeKind.Danger);
        }
        else if (result.AnythingChanged)
        {
            this.Notify(result.UsedInvoiceData
                ? _l["Re-analyzed from the structured e-invoice (XRechnung/ZUGFeRD)."].Value
                : _l["Re-analyzed from the document text."].Value);
        }
        else
        {
            this.Notify(_l["Analysis found nothing to change."].Value, NoticeKind.Info);
        }

        return RedirectToPage("Edit", new { id = Id, returnUrl = ReturnUrl });
    }

    /// <summary>Reads the text of the file again; the fields nobody decided are recognised from it afterwards.</summary>
    public async Task<IActionResult> OnPostReadAgainAsync()
    {
        var document = await LoadEditableAsync();
        if (document is null)
        {
            return NotFound();
        }

        if (await _actions.ReadAgainAsync(document, HttpContext.RequestAborted))
        {
            this.Notify(_l["The text is read again."].Value);
        }

        return RedirectToPage("Edit", new { id = Id, returnUrl = ReturnUrl });
    }

    /// <summary>Starts text recognition for a found document that was never analysed.</summary>
    public async Task<IActionResult> OnPostAnalyzeAsync()
    {
        var document = await LoadEditableAsync();
        if (document is null)
        {
            return NotFound();
        }

        if (await _actions.StartRecognitionAsync(document, HttpContext.RequestAborted))
        {
            this.Notify(_l["Text recognition started for {0} document(s).", 1].Value);
        }

        return RedirectToPage("Edit", new { id = Id, returnUrl = ReturnUrl });
    }

    /// <summary>Puts an ignored document back into the inbox.</summary>
    public async Task<IActionResult> OnPostRestoreAsync()
    {
        var document = await LoadEditableAsync();
        if (document is null)
        {
            return NotFound();
        }

        await _actions.UnignoreAsync(document, HttpContext.RequestAborted);
        return RedirectToPage("Edit", new { id = Id, returnUrl = ReturnUrl });
    }

    /// <summary>The tracked document, but only when the current user may change it.</summary>
    private async Task<Document?> LoadEditableAsync()
    {
        if (Id == 0)
        {
            return null;
        }

        var document = await _db.Documents
            .Include(d => d.StorageLocation)
            .AccessibleTo(_currentUser)
            .FirstOrDefaultAsync(d => d.Id == Id && d.UpdateState != UpdateState.Deleted);

        if (document is null)
        {
            return null;
        }

        return await DocumentAccess.CanEditAsync(_db, document, _currentUser.UserId, _currentUser.IsAdmin, HttpContext.RequestAborted)
            ? document
            : null;
    }

    public Task<IActionResult> OnPostBlockAsync() => DeleteAsync(block: true);

    public Task<IActionResult> OnPostDeleteAsync() => DeleteAsync(block: false);

    private async Task<IActionResult> DeleteAsync(bool block)
    {
        if (Id == 0)
        {
            return NotFound();
        }

        var document = await _db.Documents
            .AccessibleTo(_currentUser)
            .FirstOrDefaultAsync(d => d.Id == Id);
        if (document == null)
        {
            return NotFound();
        }

        // Deleting a document is an owner-only action.
        if (!DocumentAccess.IsOwnerOrAdmin(document, _currentUser.UserId, _currentUser.IsAdmin))
        {
            return Forbid();
        }

        // Filed documents keep their file in the storage location (soft delete); a staged
        // one never reached a location, so its inbox file is removed as well.
        await _actions.DeleteAsync(document, block, HttpContext.RequestAborted);
        if (block)
        {
            this.Notify(_l["Deleted and blocked: it is skipped when it turns up again (see the blocklist)."].Value);
        }

        return LocalRedirect(BackUrl);
    }

    private void FillPreview(Document document)
    {
        Token = document.Token;
        ThumbnailPath = document.ThumbnailPath;
        OcrState = document.OcrState;
        PageCount = document.PageCount;
        FileSize = document.FileSize;
        OriginalFileName = document.OriginalFileName;
        AddedDate = document.CreateDate;
        InvoiceNumber = document.InvoiceNumber;
        EInvoice = document.IsEInvoice ? document : null;
        OcrText = document.OcrText;
        ContentHash = document.ContentHash;
        RelativePath = document.RelativePath;
        StorageLocationName = document.StorageLocation?.Name;
    }

    private async Task BuildOptionListsAsync(IEnumerable<long> selectedTagIds)
    {
        var selected = new HashSet<long>(selectedTagIds);

        var documentTypes = await _db.DocumentTypes
            .AsNoTracking()
            .Where(t => t.UpdateState != UpdateState.Deleted)
            .OrderBy(t => t.Name)
            .Select(t => new { t.Id, t.Name })
            .ToListAsync();

        Recipients = await RecipientChoice.AllAsync(_db, HttpContext.RequestAborted);
        if (Input.RecipientId is long recipientId && Recipients.All(r => r.Id != recipientId)
            && await _db.Recipients.AsNoTracking().Where(r => r.Id == recipientId).Select(r => r.Name).FirstOrDefaultAsync() is { } deleted)
        {
            _deletedRecipient = new SelectListItem($"{deleted} ({_l["Deleted"].Value.ToLowerInvariant()})", recipientId.ToString());
        }

        var correspondents = await _db.Correspondents
            .AsNoTracking()
            .Where(c => c.UpdateState != UpdateState.Deleted)
            .OrderBy(c => c.Name)
            .Select(c => new { c.Id, c.Name })
            .ToListAsync();

        var projects = await _db.Projects
            .AsNoTracking()
            .Where(p => p.UpdateState != UpdateState.Deleted)
            .AccessibleTo(_currentUser)
            .OrderBy(p => p.Name)
            .Select(p => new { p.Id, p.Name, p.Color })
            .ToListAsync();

        var storageLocations = await _db.StorageLocations
            .AsNoTracking()
            .Where(s => s.UpdateState != UpdateState.Deleted)
            .OrderBy(s => s.Name)
            .Select(s => new { s.Id, s.Name })
            .ToListAsync();

        var tags = await _db.Tags
            .AsNoTracking()
            .Where(t => t.UpdateState != UpdateState.Deleted)
            .OrderBy(t => t.Name)
            .Select(t => new { t.Id, t.Name, t.Color })
            .ToListAsync();

        DocumentTypeOptions = BuildOptions(
            documentTypes.Select(t => (t.Id, t.Name)), Input.DocumentTypeId, "— None —");
        CorrespondentOptions = BuildOptions(
            correspondents.Select(c => (c.Id, c.Name)), Input.CorrespondentId, "— None —");
        ProjectOptions = BuildOptions(
            projects.Select(p => (p.Id, p.Name)), Input.ProjectId, "— None —");
        ProjectColours = projects.ToDictionary(p => p.Id.ToString(), p => (string?)p.Color);
        StorageLocationOptions = BuildOptions(
            storageLocations.Select(s => (s.Id, s.Name)), Input.StorageLocationId, "— Select —");

        TagOptions = tags
            .Select(t => new TagOption(t.Id, t.Name, t.Color, selected.Contains(t.Id)))
            .ToList();

        TagItems = tags
            .Select(t => new SelectListItem(t.Name, t.Id.ToString()))
            .ToList();
    }

    private static List<SelectListItem> BuildOptions(
        IEnumerable<(long Id, string Name)> source, long? selectedId, string emptyLabel)
    {
        var items = new List<SelectListItem>
        {
            new() { Value = string.Empty, Text = emptyLabel, Selected = selectedId is null }
        };

        items.AddRange(source.Select(s => new SelectListItem
        {
            Value = s.Id.ToString(),
            Text = s.Name,
            Selected = selectedId == s.Id
        }));

        return items;
    }
}
