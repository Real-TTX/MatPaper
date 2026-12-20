using MatPaper.Services.Barcodes;
using NpgsqlTypes;

namespace MatPaper.Data;

public class Document : BaseEntity
{
    public Guid Token { get; set; }
    public string Title { get; set; } = string.Empty;
    public DateTime? DocumentDate { get; set; }
    public long? DocumentTypeId { get; set; }
    public long? CorrespondentId { get; set; }
    public long? ProjectId { get; set; }
    /// <summary>
    /// The location the file is filed in — or, while <see cref="IsStaged"/> is true, the
    /// location it WILL be filed to on confirmation (null = the default location).
    /// </summary>
    public long? StorageLocationId { get; set; }

    /// <summary>
    /// True while the file still sits in the local inbox staging area (not yet filed
    /// into a storage location). <see cref="RelativePath"/> is then relative to the
    /// staging root instead of the location root.
    /// <para>
    /// False plus <see cref="DocumentOrigin.StorageScan"/> means the file was found where it
    /// already lay: MatPaper must never copy, move or delete it unless the user asks for it.
    /// </para>
    /// </summary>
    public bool IsStaged { get; set; }

    /// <summary>The import task that brought the document in, if any. Plain id, no foreign key: the document outlives the task.</summary>
    public long? ImportTaskId { get; set; }

    /// <summary>How the document entered MatPaper (upload, mail, import folder, camera, search).</summary>
    public DocumentOrigin Origin { get; set; }

    /// <summary>
    /// Last-modified time of the file as reported by the storage, for documents that were
    /// found rather than uploaded. Used for sorting and as the date fallback when a found
    /// document is re-filed by template, so an old invoice does not land under this year.
    /// </summary>
    public DateTime? FileModifiedUtc { get; set; }

    public string RelativePath { get; set; } = string.Empty;
    public string OriginalFileName { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public string? ContentHash { get; set; }

    /// <summary>
    /// The number of the paper original (archive serial number, ASN): a sticker with this number is on the
    /// sheet in the folder, and the document is found there by it. Unique in its number range among the documents that are
    /// not deleted. Set together with <see cref="ArchiveNumberPrefix"/>: <see cref="SetArchiveNumber"/>.
    /// </summary>
    public long? ArchiveSerialNumber { get; set; }

    /// <summary>The letters of the number range <see cref="ArchiveSerialNumber"/> counts in (RE: the sticker says RE00017); null without a number.</summary>
    public string? ArchiveNumberPrefix { get; set; }

    /// <summary>Gives the document a number with its range, or takes it away (null).</summary>
    public void SetArchiveNumber(ArchiveNumber? number)
    {
        ArchiveSerialNumber = number?.Number;
        ArchiveNumberPrefix = number?.Prefix;
    }

    /// <summary>The number with its range, or null when the document has none.</summary>
    public ArchiveNumber? GetArchiveNumber()
        => ArchiveSerialNumber is long number ? new ArchiveNumber(ArchiveNumberPrefix ?? string.Empty, number) : null;

    /// <summary>The user who owns this document. Null = ownerless (visible to admins only).</summary>
    public long? OwnerId { get; set; }

    /// <summary>When true, the document lives in the shared/common area visible to every user.</summary>
    public bool IsCommon { get; set; }

    /// <summary>Whether the auto-suggested metadata still needs confirmation in the inbox.</summary>
    public ReviewState ReviewState { get; set; } = ReviewState.Pending;

    /// <summary>Invoice number extracted from a structured e-invoice (XRechnung/ZUGFeRD), if any.</summary>
    public string? InvoiceNumber { get; set; }

    /// <summary>True when the document carries structured invoice data (XRechnung, ZUGFeRD, Factur-X).</summary>
    public bool IsEInvoice { get; set; }

    /// <summary>True when the original invoice XML is stored next to the file (<c>{path}.xml</c>), as for an imported XRechnung.</summary>
    public bool HasEInvoiceXml { get; set; }

    // Invoice facts read from the structured data; null for everything else.
    public decimal? NetAmount { get; set; }
    public decimal? TaxAmount { get; set; }
    public decimal? GrossAmount { get; set; }
    public string? Currency { get; set; }
    public DateTime? DueDate { get; set; }
    public string? SellerVatId { get; set; }
    public string? SellerIban { get; set; }
    public string? BuyerName { get; set; }
    public string? BuyerReference { get; set; }

    public string? OcrText { get; set; }
    public string? ThumbnailPath { get; set; }
    public int PageCount { get; set; }
    public OcrState OcrState { get; set; }
    public UpdateState UpdateState { get; set; }
    public NpgsqlTsVector? SearchVector { get; set; }
    public DocumentType? DocumentType { get; set; }
    public Correspondent? Correspondent { get; set; }
    public Project? Project { get; set; }
    public StorageLocation? StorageLocation { get; set; }
    public User? Owner { get; set; }
    public ICollection<DocumentTag> DocumentTags { get; set; } = new List<DocumentTag>();
    public ICollection<DocumentShare> Shares { get; set; } = new List<DocumentShare>();
}
