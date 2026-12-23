using MatPaper.Data;

namespace MatPaper.Services.Recognition;

/// <summary>A recipient as the recognition sees it: every name and mark on its own.</summary>
public sealed record RecipientProfile
{
    public required long Id { get; init; }
    public required string Name { get; init; }
    public RecipientKind Kind { get; init; }

    /// <summary>The name and its other spellings.</summary>
    public IReadOnlyList<string> Names { get; init; } = [];

    /// <summary>The lines of the address.</summary>
    public IReadOnlyList<string> Address { get; init; } = [];
    public IReadOnlyList<string> VatIds { get; init; } = [];
    public IReadOnlyList<string> TaxNumbers { get; init; } = [];
    public IReadOnlyList<string> Ibans { get; init; } = [];
    public IReadOnlyList<string> CustomerNumbers { get; init; } = [];

    /// <summary>Whole addresses, or domains written as <c>@firma-a.de</c>.</summary>
    public IReadOnlyList<string> Emails { get; init; } = [];

    public static RecipientProfile From(Recipient recipient) => new()
    {
        Id = recipient.Id,
        Name = recipient.Name,
        Kind = recipient.Kind,
        Names = new[] { recipient.Name }.Concat(Lines(recipient.OtherNames)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        Address = Lines(recipient.Address),
        VatIds = Lines(recipient.VatIds),
        TaxNumbers = Lines(recipient.TaxNumbers),
        Ibans = Lines(recipient.Ibans),
        CustomerNumbers = Lines(recipient.CustomerNumbers),
        Emails = Lines(recipient.Emails),
    };

    /// <summary>The entries of a list field: one per line (a comma or semicolon between them is understood as well, but not in names and addresses).</summary>
    public static IReadOnlyList<string> Lines(string? value)
        => (value ?? string.Empty).Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>A correspondent or a document type as the recognition sees it.</summary>
public sealed record NamedCandidate(long Id, string Name, string? Pattern = null, string? Email = null, string? Phone = null, string? Address = null);

/// <summary>
/// Everything the recognition knows about one document. The readers are pure: no database, no clock (<see cref="Today"/> is handed in), so they are measured
/// on invented letters (RecognitionBenchmarkTests).
/// </summary>
public sealed record RecognitionInput
{
    /// <summary>The recognised text, without the summary line of an e-invoice.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>The address field of page 1, when the text recognition could tell it; else the readers look for it in <see cref="Text"/>.</summary>
    public string? AddressBlock { get; init; }

    /// <summary>The file name without its extension.</summary>
    public string FileName { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public DocumentSource Source { get; init; } = new();
    public DateTime Today { get; init; }
    public InvoiceData? Invoice { get; init; }
    public IReadOnlyList<RecipientProfile> Recipients { get; init; } = [];
    public IReadOnlyList<NamedCandidate> Correspondents { get; init; } = [];
    public IReadOnlyList<NamedCandidate> Types { get; init; } = [];
}

/// <summary>The recipient a document was recognised to be for. <see cref="IsSender"/>: the recipient wrote it (an outgoing invoice), so the other side is the correspondent.</summary>
public sealed record RecipientReading(long RecipientId, bool IsSender, RecognitionNote Note);

/// <summary>The correspondent: one of the list, or only a name to offer (nothing is created on its own except from an e-invoice).</summary>
public sealed record CorrespondentReading(long? CorrespondentId, string? NewName, RecognitionNote Note);

public sealed record TypeReading(long TypeId, RecognitionNote Note);

public sealed record DateReading(DateTime Date, RecognitionNote Note);

/// <summary>What the text says about an invoice besides its amounts.</summary>
public sealed record ReferenceReading(string? InvoiceNumber = null, DateTime? DueDate = null, string? SellerIban = null, string? SellerVatId = null);

public sealed record TitleReading(string Title, RecognitionNote Note);
