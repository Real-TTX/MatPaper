namespace MatPaper.Services;

/// <summary>
/// Result of extracting text from a document file. Shared between the text
/// extractor and the background processing service.
/// </summary>
public sealed class TextExtractionResult
{
    public string Text { get; set; } = string.Empty;

    public int PageCount { get; set; }

    public bool UsedOcr { get; set; }

    /// <summary>The address field of the first page (who the letter is to, one line per line); null when it could not be told from the rest.</summary>
    public string? AddressBlock { get; set; }

    /// <summary>Why the text could not be read, or only in part; null when all went well.</summary>
    public string? Error { get; set; }
}
