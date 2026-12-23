using System.Globalization;

namespace MatPaper.Services;

/// <summary>
/// Reads the table tesseract writes next to the text (<c>tessedit_create_tsv</c>): one row per word with its place in the picture. The words come back
/// upright: the places in the table are those of the picture as it was, also when the page lay on its side or upside down and tesseract turned it for reading.
/// </summary>
public static class TesseractTsv
{
    private const int PageLevel = 1;
    private const int WordLevel = 5;

    /// <summary>Below this confidence (of 100) a word is a stain or a piece of a logo.</summary>
    private const double MinConfidence = 25;

    private readonly record struct Box(string Text, string Line, double X, double Y, double Width, double Height)
    {
        public double CentreX => X + (Width / 2);

        public double CentreY => Y + (Height / 2);
    }

    /// <summary>How many pages the table has (a TIFF can have several) and the words of the first one, null when there are none.</summary>
    public static (int PageCount, PageLayout? FirstPage) Parse(string? tsv)
    {
        var pages = 0;
        double width = 0, height = 0;
        var boxes = new List<Box>();

        foreach (var row in (tsv ?? string.Empty).Split('\n'))
        {
            // level, page, block, paragraph, line, word, left, top, width, height, conf, text
            var cells = row.TrimEnd('\r').Split('\t', 12);
            if (cells.Length < 11 || !int.TryParse(cells[0], out var level) || !int.TryParse(cells[1], out var page))
            {
                continue; // the head of the table
            }

            pages = Math.Max(pages, page);
            if (page != 1 || !Number(cells[6], out var x) || !Number(cells[7], out var y) || !Number(cells[8], out var w) || !Number(cells[9], out var h))
            {
                continue;
            }

            if (level == PageLevel)
            {
                (width, height) = (w, h);
            }
            else if (level == WordLevel && cells.Length == 12 && !string.IsNullOrWhiteSpace(cells[11]) && Number(cells[10], out var confidence) && confidence >= MinConfidence)
            {
                boxes.Add(new Box(TextCleaner.Clean(cells[11]).Trim(), string.Join('/', cells[2], cells[3], cells[4]), x, y, w, h));
            }
        }

        return (pages, boxes.Count == 0 || width <= 0 || height <= 0 ? null : Upright(boxes, width, height));
    }

    private static PageLayout Upright(List<Box> boxes, double width, double height)
    {
        // Which way the lines run: from each word to the next one in its line.
        double right = 0, down = 0;
        for (var i = 1; i < boxes.Count; i++)
        {
            if (boxes[i].Line == boxes[i - 1].Line)
            {
                right += boxes[i].CentreX - boxes[i - 1].CentreX;
                down += boxes[i].CentreY - boxes[i - 1].CentreY;
            }
        }

        var turned = Math.Abs(down) > Math.Abs(right);
        var words = boxes.Select(b => (turned, right < 0, down < 0) switch
        {
            (false, false, _) => new PageWord(b.Text, b.X / width, b.Y / height, b.Width / width, b.Height / height),
            (false, true, _) => new PageWord(b.Text, 1 - ((b.X + b.Width) / width), 1 - ((b.Y + b.Height) / height), b.Width / width, b.Height / height),
            (true, _, false) => new PageWord(b.Text, b.Y / height, 1 - ((b.X + b.Width) / width), b.Height / height, b.Width / width),
            (true, _, true) => new PageWord(b.Text, 1 - ((b.Y + b.Height) / height), b.X / width, b.Height / height, b.Width / width),
        });
        return new PageLayout(words.ToList(), turned ? height / width : width / height);
    }

    private static bool Number(string text, out double value) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
