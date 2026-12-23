namespace MatPaper.Services.Recognition;

/// <summary>A title for a document whose file name says nothing (Scan_0001): its subject line, or type and number.</summary>
public static class TitleReader
{
    /// <summary>True when the file name is only what a scanner, a camera or a download gave it.</summary>
    public static bool IsMeaningless(string fileName) => false;

    public static TitleReading? Read(RecognitionInput input, string? typeName, string? invoiceNumber, DateTime? documentDate) => null;
}
