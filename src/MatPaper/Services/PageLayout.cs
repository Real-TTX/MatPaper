namespace MatPaper.Services;

/// <summary>One word on a page and where it stands, in fractions of the page: 0,0 is the top left corner, 1,1 the bottom right one.</summary>
public readonly record struct PageWord(string Text, double X, double Y, double Width, double Height)
{
    public double Right => X + Width;

    public double Bottom => Y + Height;
}

/// <summary>
/// The words of one page with their places, whatever they come from (the text layer of a PDF, tesseract): what <see cref="AddressBlockReader"/> looks at.
/// <paramref name="Aspect"/> is the width of the page divided by its height.
/// </summary>
public sealed record PageLayout(IReadOnlyList<PageWord> Words, double Aspect);
