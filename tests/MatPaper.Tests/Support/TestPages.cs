using System.Globalization;
using System.Text;
using MatPaper.Services;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace MatPaper.Tests.Support;

/// <summary>A line of text on a page: where it starts and its baseline, in millimetres from the top left corner, and the size of its font.</summary>
public sealed record TextAt(string Text, double Left, double Baseline, double Size = 11);

/// <summary>A picture (a PNG; without one some picture) on a page, in millimetres from the top left corner.</summary>
public sealed record PictureAt(double Left, double Top, double Width, double Height, byte[]? Png = null);

/// <summary>Small PDFs, pictures and tesseract tables for the tests of the text recognition; everything in them is made up.</summary>
public static class TestPages
{
    private const double Point = 72 / 25.4;

    public static byte[] Pdf(params object[][] pages) => Pdf(210, 297, pages);

    public static byte[] Pdf(double width, double height, params object[][] pages)
    {
        using var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var picture = Picture(60, 80);
        foreach (var content in pages)
        {
            var page = builder.AddPage(width * Point, height * Point);
            foreach (var item in content)
            {
                switch (item)
                {
                    case TextAt text:
                        page.AddText(text.Text, text.Size, new PdfPoint(text.Left * Point, (height - text.Baseline) * Point), font);
                        break;
                    case PictureAt at:
                        page.AddPng(at.Png ?? picture, new PdfRectangle(at.Left * Point, (height - at.Top - at.Height) * Point, (at.Left + at.Width) * Point, (height - at.Top) * Point));
                        break;
                }
            }
        }

        return builder.Build();
    }

    /// <summary>A PDF written object by object, for what the builder does not make: forms, damage. Object 1 is the catalog.</summary>
    public static byte[] RawPdf(params string[] objects)
    {
        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var table = pdf.Length;
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        offsets.ForEach(o => pdf.Append(CultureInfo.InvariantCulture, $"{o:D10} 00000 n \n"));
        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<</Size {objects.Length + 1}/Root 1 0 R>>\nstartxref\n{table}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(pdf.ToString());
    }

    public static string Stream(string content) => $"<</Length {content.Length}>>\nstream\n{content}\nendstream";

    /// <summary>A light picture with a dark corner at the top left, to see how it lies.</summary>
    public static byte[] Picture(int width, int height, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.LightYellow);
            using var paint = new SKPaint { Color = SKColors.DarkBlue };
            canvas.DrawRect(0, 0, width / 4f, height / 4f, paint);
        }

        using var data = bitmap.Encode(format, 95);
        return data.ToArray();
    }

    /// <summary>A photo as a phone saves it: the note (EXIF) says how it has to be turned.</summary>
    public static byte[] Photo(int width, int height, byte orientation)
    {
        var jpeg = Picture(width, height, SKEncodedImageFormat.Jpeg);
        byte[] exif =
        [
            0xFF, 0xE1, 0, 34, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
            (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8, // a TIFF head, its directory right behind it
            0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, orientation, 0, 0, // one entry: the orientation
            0, 0, 0, 0
        ];
        return [.. jpeg[..2], .. exif, .. jpeg[2..]];
    }

    /// <summary>
    /// The table tesseract writes for a page with these lines, 300 dpi. <paramref name="turned"/> is how far the sheet lay turned clockwise on the glass
    /// (0, 90, 180, 270): the places are those in the picture as it was.
    /// </summary>
    public static string Tsv(double width, double height, int turned, params TextAt[] lines)
    {
        const double dot = 300 / 25.4;
        double w = width * dot, h = height * dot;
        var (pictureWidth, pictureHeight) = turned % 180 == 0 ? (w, h) : (h, w);
        var table = new StringBuilder("level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext\n");
        Row(table, 1, 0, 0, 0, 0, pictureWidth, pictureHeight, "-1", string.Empty);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var em = line.Size / 72 * 300;
            var left = line.Left * dot;
            var words = line.Text.Split(' ');
            for (var n = 0; n < words.Length; n++)
            {
                var descends = words[n].IndexOfAny(['g', 'j', 'p', 'q', 'y', ',', '|']) >= 0;
                double wide = words[n].Length * em * 0.52, high = em * (descends ? 0.93 : 0.72), top = (line.Baseline * dot) - (em * 0.72);
                var (x, y, bw, bh) = turned switch
                {
                    90 => (h - top - high, left, high, wide),
                    180 => (w - left - wide, h - top - high, wide, high),
                    270 => (top, w - left - wide, high, wide),
                    _ => (left, top, wide, high),
                };
                Row(table, 5, i + 1, n + 1, x, y, bw, bh, "96.2", words[n]);
                left += wide + (em * 0.28);
            }
        }

        return table.ToString();

        static void Row(StringBuilder table, int level, int line, int word, double x, double y, double w, double h, string confidence, string text)
            => table.Append(CultureInfo.InvariantCulture, $"{level}\t1\t1\t1\t{line}\t{word}\t{x:0}\t{y:0}\t{w:0}\t{h:0}\t{confidence}\t{text}\n");
    }

    /// <summary>Reads a file as the text recognition does, tesseract replaced by <paramref name="ocr"/>.</summary>
    public static async Task<TextExtractionResult> ExtractAsync(byte[] content, string extension, TesseractOcrRunner? ocr = null)
    {
        var path = Path.Combine(Path.GetTempPath(), "matpaper-test-" + Guid.NewGuid().ToString("N") + extension);
        await File.WriteAllBytesAsync(path, content);
        try
        {
            return await new DocumentTextExtractor(ocr ?? new FakeOcr(), NullLogger<DocumentTextExtractor>.Instance).ExtractAsync(path, extension, CancellationToken.None);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

/// <summary>Stands in for tesseract, which is not on every PC: gives the answers it was told, one per picture, and remembers what it was shown.</summary>
public sealed class FakeOcr(params OcrResult[] answers) : TesseractOcrRunner(NullLogger<TesseractOcrRunner>.Instance)
{
    public sealed record Shown(string Extension, int? Dpi, int Width, int Height, bool Grey, bool DarkTopLeft);

    public List<Shown> Pictures { get; } = [];

    public override Task<OcrResult> RunAsync(string imagePath, int? dpi, CancellationToken ct)
    {
        using var picture = SKBitmap.Decode(imagePath);
        Pictures.Add(picture is null
            ? new Shown(Path.GetExtension(imagePath), dpi, 0, 0, false, false)
            : new Shown(Path.GetExtension(imagePath), dpi, picture.Width, picture.Height, picture.ColorType == SKColorType.Gray8,
                picture.GetPixel(picture.Width / 10, picture.Height / 10).Red < 100));
        return Task.FromResult(Pictures.Count <= answers.Length ? answers[Pictures.Count - 1] : new OcrResult(string.Empty));
    }
}
