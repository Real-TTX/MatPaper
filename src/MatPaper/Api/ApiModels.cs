namespace MatPaper.Api;

/// <summary>An id and a name (a recipient, a correspondent, a type, a tag, a project).</summary>
public sealed record NamedRef(long Id, string Name);

/// <summary>A tag with its colour.</summary>
public sealed record TagRef(long Id, string Name, string? Color);

/// <summary>A document in a list: everything but its text.</summary>
public sealed record DocumentItem
{
    public long Id { get; init; }
    public string Title { get; init; } = string.Empty;

    /// <summary>The date of the document (of the invoice), else null.</summary>
    public DateOnly? Date { get; init; }

    /// <summary>When it came into MatPaper (UTC).</summary>
    public DateTime Added { get; init; }

    /// <summary>When it was last changed (UTC): a consumer that keeps a copy compares this.</summary>
    public DateTime Modified { get; init; }

    public NamedRef? Correspondent { get; init; }

    /// <summary>For whom the document is: one of the companies or persons of this archive (<c>/recipients</c>).</summary>
    public NamedRef? Recipient { get; init; }
    public NamedRef? DocumentType { get; init; }
    public NamedRef? Project { get; init; }
    public IReadOnlyList<TagRef> Tags { get; init; } = [];

    /// <summary>pending (in the inbox), reviewed (confirmed) or ignored.</summary>
    public string Review { get; init; } = "pending";

    /// <summary>The number of the paper original, counted in its number range (<see cref="ArchiveNumberPrefix"/>).</summary>
    public long? ArchiveSerialNumber { get; init; }

    /// <summary>The letters of the number range (<c>RE</c>); null without a number.</summary>
    public string? ArchiveNumberPrefix { get; init; }

    /// <summary>The number as its label says it (<c>RE 00017</c>); null without a number.</summary>
    public string? ArchiveNumberText { get; init; }
    public string FileName { get; init; } = string.Empty;
    public string ContentType { get; init; } = "application/octet-stream";
    public long FileSize { get; init; }
    public int PageCount { get; init; }

    /// <summary>The SHA-256 of the file: the same file gives the same value.</summary>
    public string? ContentHash { get; init; }

    public InvoiceFacts? Invoice { get; init; }

    /// <summary>The text recognition: <c>done</c>, <c>queued</c> (waiting for its turn), <c>running</c> (right now), <c>deferred</c> (a found file nobody started), <c>failed</c>.</summary>
    public string Processing { get; init; } = "done";

    /// <summary>The storage location it is filed in (for a staged document of the inbox: the one it is meant for), else null.</summary>
    public NamedRef? StorageLocation { get; init; }

    /// <summary>Whose it is (the display name), null when nobody's.</summary>
    public NamedRef? Owner { get; init; }

    /// <summary>It lies in the common area: everybody sees and edits it.</summary>
    public bool IsCommon { get; init; }

    /// <summary>Its file still waits in the staging area of the inbox (an upload, a scan, an import): it can be confirmed or deleted, not ignored.</summary>
    public bool IsStaged { get; init; }

    /// <summary>The person of the key may change it (owner, common area, shared to edit, edit right on its project, administrator).</summary>
    public bool CanEdit { get; init; }

    /// <summary>The person of the key is its owner or an administrator: deleting, blocking, restoring and share links are theirs.</summary>
    public bool IsOwner { get; init; }

    /// <summary>It is in the bin (only the list with <c>review=deleted</c> shows such documents).</summary>
    public bool Deleted { get; init; }
}

/// <summary>
/// The money of a document: from the data of an e-invoice (<see cref="FromEInvoice"/>), read from the text or typed by a person. Credit
/// notes are negative.
/// </summary>
public sealed record InvoiceFacts
{
    public string? Number { get; init; }
    public decimal? Net { get; init; }
    public decimal? Tax { get; init; }
    public decimal? Gross { get; init; }
    public string? Currency { get; init; }
    public DateOnly? DueDate { get; init; }

    /// <summary>The amounts are the supplier's own, from structured data (XRechnung, ZUGFeRD, Factur-X).</summary>
    public bool FromEInvoice { get; init; }

    /// <summary>The original invoice XML can be fetched (<c>GET /api/v1/documents/{id}/xml</c>).</summary>
    public bool HasXml { get; init; }

    public string? SellerVatId { get; init; }
    public string? SellerIban { get; init; }
    public string? BuyerName { get; init; }
    public string? BuyerReference { get; init; }
}

/// <summary>A page of documents.</summary>
public sealed record DocumentPage(IReadOnlyList<DocumentItem> Items, int Total, int Page, int PageSize);

/// <summary>The sums of a filter, one row per currency.</summary>
public sealed record TotalsAnswer(int Count, int WithAmount, int WithoutAmount, IReadOnlyList<CurrencyTotalAnswer> Currencies);

/// <summary>
/// The sums of one currency. <see cref="Net"/> and <see cref="Tax"/> are null unless every document with a gross amount also has them
/// (else net + tax would not be the gross).
/// </summary>
public sealed record CurrencyTotalAnswer(string? Currency, int Count, decimal Gross, decimal? Net, decimal? Tax);

/// <summary>
/// A change of a document through the API: only what is sent changes (a missing field stays as it is). Amounts of an e-invoice come from its
/// data and cannot be changed. Tags, correspondent and type are named by id or by name and must exist – unless <see cref="CreateNames"/> makes the
/// missing ones (a recipient is never made here). A change of title, date, correspondent, recipient, type or archive number moves a filed file where the
/// template of its location puts it, as a change in the browser does.
/// </summary>
public sealed record DocumentChange
{
    /// <summary>The title (not empty).</summary>
    public string? Title { get; init; }

    /// <summary>The document's date as <c>yyyy-MM-dd</c>; <c>null</c> or <c>""</c> removes it (the day it was added counts then); missing: unchanged.</summary>
    public System.Text.Json.JsonElement Date { get; init; }

    /// <summary>The correspondent by name or id; <c>null</c> or <c>""</c> removes it; missing: unchanged.</summary>
    public System.Text.Json.JsonElement Correspondent { get; init; }

    /// <summary>
    /// For whom the document is, by name or id (one that exists); <c>null</c> or <c>""</c> removes it; missing: unchanged. While the document is in the inbox
    /// it gets the presets of the recipient where it has nothing yet, and loses those of the recipient before.
    /// </summary>
    public System.Text.Json.JsonElement Recipient { get; init; }

    /// <summary>The document type by name or id; <c>null</c> or <c>""</c> removes it; missing: unchanged.</summary>
    public System.Text.Json.JsonElement Type { get; init; }

    /// <summary>The project by name or id (one the person may see; never made); <c>null</c> or <c>""</c> removes it; missing: unchanged.</summary>
    public System.Text.Json.JsonElement Project { get; init; }

    /// <summary>The number of the paper original; <c>null</c> removes it; a number another document has in the same number range is a 409.</summary>
    public System.Text.Json.JsonElement ArchiveSerialNumber { get; init; }

    /// <summary>
    /// The number range of the number, by its letters (<c>RE</c>). Without it a document that has a number stays in its range, a new number is in the default
    /// one. Sent alone it moves the number the document has into that range.
    /// </summary>
    public string? ArchiveNumberPrefix { get; init; }

    /// <summary>
    /// <c>reviewed</c> takes the document out of the inbox and files it (the inbox's "Confirm"); <c>pending</c> puts a confirmed or an ignored one back into the
    /// inbox; <c>ignored</c> waves a document of the inbox away (not one whose file still waits in the staging area).
    /// </summary>
    public string? Review { get; init; }

    /// <summary>
    /// With <c>review: reviewed</c>: the storage location (id) the document is filed into, as the inbox's "Confirm" does (else its target, else the default
    /// location). Without it, only for a document whose file still waits in the staging area: the location it is meant for (<c>null</c> removes it).
    /// </summary>
    public System.Text.Json.JsonElement StorageLocation { get; init; }

    /// <summary>With <c>review: reviewed</c>, for a file found in a storage location: <c>keep</c> (default: it stays where it lies) or <c>refile</c> (it moves where the template of its location puts it).</summary>
    public string? FilingMode { get; init; }

    /// <summary>Correspondents, types (administrators only) and tags that do not exist yet are made (else an unknown name is a 400).</summary>
    public bool CreateNames { get; init; }

    /// <summary>Gross amount; send it with <see cref="Net"/> or <see cref="Tax"/> and the third is worked out. <c>clearAmounts</c> removes them.</summary>
    public decimal? Gross { get; init; }
    public decimal? Net { get; init; }
    public decimal? Tax { get; init; }

    /// <summary>Three letters (EUR); the euro when amounts are sent without one.</summary>
    public string? Currency { get; init; }

    public DateOnly? DueDate { get; init; }
    public string? InvoiceNumber { get; init; }

    /// <summary>Removes gross, net, tax, currency and due date.</summary>
    public bool ClearAmounts { get; init; }

    public IReadOnlyList<string>? AddTags { get; init; }
    public IReadOnlyList<string>? RemoveTags { get; init; }
}


/// <summary>
/// Who the key belongs to, and what this MatPaper can do through the API (<see cref="Features"/>), so a program knows before it asks:
/// <list type="bullet">
/// <item><c>filing</c> – PATCH of title, date, correspondent, type, project, archive number and review;</item>
/// <item><c>delete</c> – DELETE of a document; <c>thumbnail</c> – the picture of the first page;</item>
/// <item><c>web-view</c> – <c>view=web</c> of the lists (what the browser shows) and <c>GET /documents/removed</c>;</item>
/// <item><c>inbox</c> – review <c>ignored</c>, storage location and filing mode on confirming, <c>/storage-locations</c>, analyze, process, suggestions;</item>
/// <item><c>block</c> – <c>DELETE /documents/{id}?block=true</c> and the blocklist; <c>trash</c> – the bin (<c>review=deleted</c>, restore);</item>
/// <item><c>names</c> – correspondents, tags, document types and projects with all their fields, made, changed and deleted;</item>
/// <item><c>share</c> – the public links of a document; <c>upload-filing</c> – title, storage location, common area and createNames of an upload;</item>
/// <item><c>number-ranges</c> – archive numbers count in number ranges: <c>archiveNumbers.ranges</c>, <c>archiveNumberPrefix</c> of a document and a change;</item>
/// <item><c>recipients</c> – for whom a document is: <c>recipient</c> of a document, a change, an upload, the filter and the tasks, and <c>/recipients</c>;</item>
/// <item><c>reasons</c> – the suggestions say what each field was recognised by (<see cref="SuggestionsAnswer.Reasons"/>).</item>
/// </list>
/// </summary>
public sealed record MeAnswer(
    long Id, string Username, string DisplayName, string Role, bool IsAdmin, bool CanWrite, string KeyName, IReadOnlyList<string> Features,
    ArchiveNumbersInfo ArchiveNumbers)
{
    /// <summary>What every MatPaper of this version can do through the API.</summary>
    public static readonly IReadOnlyList<string> AllFeatures =
        ["filing", "delete", "thumbnail", "inbox", "block", "trash", "names", "share", "upload-filing", "web-view", "mail", "number-ranges", "recipients", "reasons", "forwarding"];
}

/// <summary>
/// The archive numbers of the paper originals (System → Archive numbers): whether they are on, and how a number is written on a label – <see cref="Prefix"/>,
/// a space and the number with leading zeros up to <see cref="Digits"/> (<see cref="Format"/> shows it with zeros: <c>ASN 00000</c>). These are the ones of the
/// default number range; <see cref="Ranges"/> has every range, the default one first.
/// </summary>
public sealed record ArchiveNumbersInfo(bool Enabled, string Format, string Prefix, int Digits, IReadOnlyList<NumberRangeInfo> Ranges);

/// <summary>A number range: the letters of its labels (they name it), what it is for (may be empty), its digits and how a label looks (<c>RE 00000</c>).</summary>
public sealed record NumberRangeInfo(string Prefix, string Name, int Digits, string Format);

/// <summary>The next free archive number of a number range and how it is written on a label (<c>ASN 00118</c>).</summary>
public sealed record NextArchiveNumber(long Number, string Text, string Prefix);

/// <summary>The answer to an upload: one entry per document that came of the file (a ZIP or a stack with separator sheets gives several).</summary>
public sealed record UploadAnswer(IReadOnlyList<UploadedDocument> Documents, IReadOnlyList<string> Failed);

/// <summary>created, duplicate (the same file is already there: its id), blocked or nostorage.</summary>
public sealed record UploadedDocument(string Name, string Status, long? Id);

/// <summary>
/// The ids that left the view of a list since a moment (<c>GET /documents/removed</c>), and the moment of the answer: send it as the next
/// <c>since</c> (and <c>changedSince</c>), so no change falls between two calls.
/// </summary>
public sealed record RemovedAnswer(IReadOnlyList<long> Ids, DateTime Until);

/// <summary>A storage location a document can be filed into: <c>kind</c> is <c>local</c>, <c>smb</c> or <c>cloud</c>.</summary>
public sealed record StorageLocationItem(long Id, string Name, bool IsDefault, string Kind);

/// <summary>"Reanalyze": <see cref="Overwrite"/> also replaces type, correspondent, date and invoice number that are set already (else only empty ones are filled).</summary>
public sealed record AnalyzeInput(bool Overwrite);

/// <summary>
/// What the text of a document suggests: names for a correspondent that does not exist yet, the existing correspondent it names, and the archive number
/// (with the letters of its number range) on a label on its first page (read from the file; null when there is none, archive numbers are off, or the person may not edit the document).
/// <see cref="Recipient"/> is for whom the document is as far as it is known, <see cref="Reasons"/> what its fields were recognised by.
/// </summary>
public sealed record SuggestionsAnswer(
    IReadOnlyList<string> Correspondents, NamedRef? ExistingCorrespondent, long? ArchiveSerialNumber, string? ArchiveNumberPrefix,
    NamedRef? Recipient, IReadOnlyList<ReasonItem> Reasons);

/// <summary>Why a field of a document has its value.</summary>
public sealed record ReasonItem
{
    /// <summary>recipient, correspondent, type, date, title, amount, number, due, project, location or tag:12 (the tag with that id).</summary>
    public required string Field { get; init; }

    /// <summary>
    /// <c>user</c> (a person), <c>import</c> (the import rule or the metadata file), <c>einvoice</c>, <c>marks</c> (what was entered for a recipient, the
    /// keywords of a correspondent), <c>text</c>, <c>learned</c>, <c>ai</c> or <c>preset</c> (of the recipient).
    /// </summary>
    public required string Source { get; init; }

    /// <summary>What it was recognised by: vat, tax, iban, customer, mail, address, name, sender, buyer, seller, rule, keyword, label, position, file, similar, habit, ai.</summary>
    public string? Kind { get; init; }

    /// <summary>The piece of the document it was recognised by ("DE123456789").</summary>
    public string? Value { get; init; }

    /// <summary>A guess worth a second look.</summary>
    public bool Unsure { get; init; }

    /// <summary>A person saw it and left it as it is.</summary>
    public bool Confirmed { get; init; }

    /// <summary>Learned: how many confirmed documents speak for it, how alike the most alike one is (0 to 100) and which kinds of identifiers both have.</summary>
    public int? Count { get; init; }
    public int? Percent { get; init; }
    public IReadOnlyList<string>? Identifiers { get; init; }

    /// <summary>Learned: the most alike document; null when the person may not see it.</summary>
    public NamedRef? SimilarDocument { get; init; }

    /// <summary>Preset: the recipient it belongs to.</summary>
    public NamedRef? Recipient { get; init; }
}

/// <summary>An entry of the blocklist: content (its SHA-256) that an import or a storage search skips, for its owner (null: for everybody).</summary>
public sealed record BlockedItem(long Id, string Name, string? OriginalFileName, string ContentHash, NamedRef? Owner, DateTime Created);

/// <summary>A public link of a document: anybody with <see cref="Url"/> sees and downloads it without signing in, until <see cref="Expires"/> (null: never).</summary>
public sealed record ShareLinkItem(long Id, string Url, DateTime? Expires, DateTime Created);

/// <summary>A new public link: <see cref="Expires"/> in the future (UTC), or null for a link that never expires.</summary>
public sealed record ShareLinkInput(DateTime? Expires);

/// <summary>A correspondent with everything the page has; <see cref="DocumentCount"/> counts the documents of the archive the person sees.</summary>
public sealed record CorrespondentItem(long Id, string Name, string? MatchPattern, string? Email, string? Phone, string? Address, string? Notes, int DocumentCount);

/// <summary>
/// A recipient: for whom documents are. <see cref="DocumentCount"/> counts the documents of the archive the person sees. What it is recognised by, its notes
/// and its presets are the administrators' (null for everybody else, as in the browser).
/// </summary>
public sealed record RecipientItem
{
    public long Id { get; init; }
    public string Name { get; init; } = string.Empty;

    /// <summary>company or person.</summary>
    public string Kind { get; init; } = "company";
    public int DocumentCount { get; init; }

    /// <summary>Other spellings of the name.</summary>
    public IReadOnlyList<string>? OtherNames { get; init; }

    /// <summary>Street, ZIP and town on lines of their own.</summary>
    public string? Address { get; init; }
    public IReadOnlyList<string>? VatIds { get; init; }
    public IReadOnlyList<string>? TaxNumbers { get; init; }
    public IReadOnlyList<string>? Ibans { get; init; }
    public IReadOnlyList<string>? CustomerNumbers { get; init; }

    /// <summary>Mail addresses, or whole domains as <c>@firma-a.de</c>.</summary>
    public IReadOnlyList<string>? Emails { get; init; }
    public string? Notes { get; init; }

    /// <summary>The presets: what a new document of this recipient gets where it has nothing yet.</summary>
    public IReadOnlyList<TagRef>? Tags { get; init; }
    public NamedRef? Project { get; init; }
    public NamedRef? StorageLocation { get; init; }
}

/// <summary>A tag; <see cref="DocumentCount"/> counts the documents of the archive the person sees.</summary>
public sealed record TagItem(long Id, string Name, string? Color, int DocumentCount);

/// <summary>A document type; <see cref="DocumentCount"/> counts the documents of the archive the person sees.</summary>
public sealed record DocumentTypeItem(long Id, string Name, string? MatchPattern, int DocumentCount);

/// <summary>
/// A project the person sees (own, common, shared); <see cref="CanEdit"/>: the person may rename, delete it and move it into the common area (its owner or
/// an administrator).
/// </summary>
public sealed record ProjectItem(long Id, string Name, string? Color, bool IsCommon, NamedRef? Owner, bool CanEdit, int DocumentCount);

/// <summary>A new or changed correspondent: a field left out (null) stays as it is; <c>""</c> removes an optional one. The name is required for a new one.</summary>
public sealed record CorrespondentChange(string? Name, string? MatchPattern, string? Email, string? Phone, string? Address, string? Notes);

/// <summary>
/// A new or changed recipient (administrators): a field left out (null) stays as it is; a list that is sent replaces the one before, <c>[]</c> and
/// <c>""</c> remove. The name is required for a new one.
/// </summary>
public sealed record RecipientChange
{
    public string? Name { get; init; }

    /// <summary>company (a new one without it) or person.</summary>
    public string? Kind { get; init; }
    public IReadOnlyList<string>? OtherNames { get; init; }
    public string? Address { get; init; }
    public IReadOnlyList<string>? VatIds { get; init; }
    public IReadOnlyList<string>? TaxNumbers { get; init; }
    public IReadOnlyList<string>? Ibans { get; init; }
    public IReadOnlyList<string>? CustomerNumbers { get; init; }
    public IReadOnlyList<string>? Emails { get; init; }
    public string? Notes { get; init; }

    /// <summary>The presets: tags by id.</summary>
    public IReadOnlyList<long>? TagIds { get; init; }

    /// <summary>0 removes it.</summary>
    public long? ProjectId { get; init; }

    /// <summary>0 removes it.</summary>
    public long? StorageLocationId { get; init; }
}

/// <summary>A new or changed tag: a colour as <c>#rrggbb</c> (<c>""</c> or none: grey).</summary>
public sealed record TagChange(string? Name, string? Color);

/// <summary>A new or changed document type (administrators).</summary>
public sealed record DocumentTypeChange(string? Name, string? MatchPattern);

/// <summary>A new or changed project; <see cref="IsCommon"/> moves it into the common area or out of it (null: as it is).</summary>
public sealed record ProjectChange(string? Name, string? Color, bool? IsCommon);
