namespace MatPaper.Services.Recognition;

/// <summary>Invoice number, due date and the seller's identifiers from the text.</summary>
public static class ReferenceReader
{
    public static ReferenceReading Read(RecognitionInput input) => new();
}
