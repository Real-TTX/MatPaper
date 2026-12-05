namespace MatPaper.Api;

/// <summary>An id and a name (a correspondent, a type, a tag, a project).</summary>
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
    public NamedRef? DocumentType { get; init; }
    public NamedRef? Project { get; init; }
    public IReadOnlyList<TagRef> Tags { get; init; } = [];

    /// <summary>pending (in the inbox), reviewed (confirmed) or ignored.</summary>
    public string Review { get; init; } = "pending";

    public long? ArchiveSerialNumber { get; init; }
    public string FileName { get; init; } = string.Empty;
    public string ContentType { get; init; } = "application/octet-stream";
    public long FileSize { get; init; }
    public int PageCount { get; init; }

    /// <summary>The SHA-256 of the file: the same file gives the same value.</summary>
    public string? ContentHash { get; init; }

    public InvoiceFacts? Invoice { get; init; }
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
/// missing ones. A change of title, date, correspondent, type or archive number moves a filed file where the template of its location puts it, as a
/// change in the browser does.
/// </summary>
public sealed record DocumentChange
{
    /// <summary>The title (not empty).</summary>
    public string? Title { get; init; }

    /// <summary>The document's date as <c>yyyy-MM-dd</c>; <c>null</c> or <c>""</c> removes it (the day it was added counts then); missing: unchanged.</summary>
    public System.Text.Json.JsonElement Date { get; init; }

    /// <summary>The correspondent by name or id; <c>null</c> or <c>""</c> removes it; missing: unchanged.</summary>
    public System.Text.Json.JsonElement Correspondent { get; init; }

    /// <summary>The document type by name or id; <c>null</c> or <c>""</c> removes it; missing: unchanged.</summary>
    public System.Text.Json.JsonElement Type { get; init; }

    /// <summary>The project by name or id (one the person may see; never made); <c>null</c> or <c>""</c> removes it; missing: unchanged.</summary>
    public System.Text.Json.JsonElement Project { get; init; }

    /// <summary>The number of the paper original; <c>null</c> removes it; a number another document has is a 409.</summary>
    public System.Text.Json.JsonElement ArchiveSerialNumber { get; init; }

    /// <summary><c>reviewed</c> takes the document out of the inbox and files it (the "Confirm" of the browser); <c>pending</c> puts it back.</summary>
    public string? Review { get; init; }

    /// <summary>Correspondents, types and tags that do not exist yet are made (else an unknown name is a 400).</summary>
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
/// Who the key belongs to, and what this MatPaper can do through the API (<see cref="Features"/>: <c>filing</c> – PATCH of title, date, correspondent,
/// type, project, archive number and review; <c>delete</c> – DELETE of a document; <c>thumbnail</c> – the picture of the first page), so a program
/// knows before it asks.
/// </summary>
public sealed record MeAnswer(long Id, string Username, string DisplayName, string Role, bool CanWrite, string KeyName, IReadOnlyList<string> Features)
{
    /// <summary>What every MatPaper of this version can do through the API.</summary>
    public static readonly IReadOnlyList<string> AllFeatures = ["filing", "delete", "thumbnail"];
}

/// <summary>The answer to an upload: one entry per document that came of the file (a ZIP or a stack with separator sheets gives several).</summary>
public sealed record UploadAnswer(IReadOnlyList<UploadedDocument> Documents, IReadOnlyList<string> Failed);

/// <summary>created, duplicate (the same file is already there: its id), blocked or nostorage.</summary>
public sealed record UploadedDocument(string Name, string Status, long? Id);
