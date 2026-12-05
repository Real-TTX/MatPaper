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
/// data and cannot be changed. Tags are named by id or by name and must exist.
/// </summary>
public sealed record DocumentChange
{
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

/// <summary>Who the key belongs to.</summary>
public sealed record MeAnswer(long Id, string Username, string DisplayName, string Role, bool CanWrite, string KeyName);

/// <summary>The answer to an upload: one entry per document that came of the file (a ZIP or a stack with separator sheets gives several).</summary>
public sealed record UploadAnswer(IReadOnlyList<UploadedDocument> Documents, IReadOnlyList<string> Failed);

/// <summary>created, duplicate (the same file is already there: its id), blocked or nostorage.</summary>
public sealed record UploadedDocument(string Name, string Status, long? Id);
