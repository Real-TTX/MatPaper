namespace MatPaper.Services;

/// <summary>Why the text of a file could not be read, or only in part (<see cref="TextExtractionResult.Error"/>). Fixed texts: keys of the translations.</summary>
public static class TextExtractionError
{
    public const string NotInstalled = "The text recognition is not installed on the server.";
    public const string NoLanguage = "The text recognition has no language data for German or English.";
    public const string Timeout = "The text recognition took too long.";
    public const string Failed = "The text recognition failed.";
    public const string UnknownPicture = "This picture format cannot be read. Save it as JPEG or PDF.";
    public const string Unreadable = DocumentArchive.Unreadable;
}
