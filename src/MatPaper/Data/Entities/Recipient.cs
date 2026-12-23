namespace MatPaper.Data;

/// <summary>What a recipient is. A company line in the address beats the name of the person below it ("Firma A, z. Hd. Max Mustermann" is the company).</summary>
public enum RecipientKind
{
    Company = 0,
    Person = 1
}

/// <summary>
/// For whom a document is: one of the companies of this archive or the private household. The marks (names, address, VAT id …) say how it is recognised in a
/// document (<see cref="Services.Recognition.RecipientReader"/>), the presets what a document of this recipient gets (<see cref="Services.Recognition.RecipientPresets"/>).
/// The lists are kept one entry per line.
/// </summary>
public class Recipient : BaseEntity
{
    public string Name { get; set; } = string.Empty;
    public RecipientKind Kind { get; set; }

    /// <summary>Other spellings of the name, one per line ("Max Mustermann", "Familie Mustermann").</summary>
    public string? OtherNames { get; set; }

    /// <summary>The postal address: street, postcode and town, on lines of their own.</summary>
    public string? Address { get; set; }

    public string? VatIds { get; set; }
    public string? TaxNumbers { get; set; }

    /// <summary>The recipient's own bank accounts (they stand on every direct debit).</summary>
    public string? Ibans { get; set; }

    /// <summary>Customer, contract and member numbers others know the recipient by.</summary>
    public string? CustomerNumbers { get; set; }

    /// <summary>Mail addresses, or whole domains written as <c>@firma-a.de</c>.</summary>
    public string? Emails { get; set; }

    public string? Notes { get; set; }

    // ---- presets: what a document of this recipient gets

    /// <summary>Comma-separated tag ids (read with <see cref="Services.ImportGroupDefaults.ParseTagIds"/>).</summary>
    public string? TagIds { get; set; }
    public long? ProjectId { get; set; }
    public long? StorageLocationId { get; set; }

    public UpdateState UpdateState { get; set; }
}
