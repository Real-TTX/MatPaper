using System.Text;
using PDFtoImage;
using UglyToad.PdfPig;
using UglyToad.PdfPig.AcroForms;
using UglyToad.PdfPig.AcroForms.Fields;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

namespace MatPaper.Services;

/// <summary>
/// Reads the text of PDFs and pictures, how many pages they have and the address field of the first one. Each page of a PDF is looked at on its own: its text
/// layer is taken (PdfPig) unless the page is a scan or its text nothing a person could read - then its picture is read with tesseract, like a picture file.
/// A page that cannot be read costs the others nothing. Never throws except when cancelled: what went wrong is in <see cref="TextExtractionResult.Error"/>.
/// </summary>
public sealed class DocumentTextExtractor(TesseractOcrRunner ocr, ILogger<DocumentTextExtractor> logger)
{
    /// <summary>With fewer letters and digits than this a page has no text worth the name.</summary>
    private const int NoText = 16;

    /// <summary>With fewer than this the text of a page that is one big picture is only a line on top of it: the head of a fax, "Scanned by …", a stamp.</summary>
    private const int LittleText = 200;

    private const int RecognitionDpi = 300;

    private static readonly HashSet<string> PictureExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp", ".webp"
    };

    /// <summary>What phones save photos as and nothing here can open.</summary>
    private static readonly HashSet<string> UnknownPictureExtensions = new(StringComparer.OrdinalIgnoreCase) { ".heic", ".heif", ".avif" };

    // A font that is missing in the file costs its own letters, not the page.
    private static readonly ParsingOptions Options = new() { SkipMissingFonts = true };

    /// <summary>
    /// One page of a PDF as its text layer has it. <paramref name="Characters"/> is how much of the text can be read, <paramref name="NativeDpi"/> the
    /// resolution of the biggest picture on the page.
    /// </summary>
    private sealed record PdfPage(int Number, string Text, int Characters, bool NeedsRecognition, PageLayout? Layout = null, double NativeDpi = 0);

    public async Task<TextExtractionResult> ExtractAsync(string absolutePath, string extension, CancellationToken ct)
    {
        var ext = "." + (extension ?? string.Empty).Trim().TrimStart('.');
        try
        {
            if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                return await ExtractPdfAsync(absolutePath, ct);
            }

            if (PictureExtensions.Contains(ext))
            {
                return await ExtractPictureAsync(absolutePath, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Text extraction failed for {Path}", absolutePath);
            return new TextExtractionResult { Error = TextExtractionError.Unreadable };
        }

        return UnknownPictureExtensions.Contains(ext)
            ? new TextExtractionResult { PageCount = 1, Error = TextExtractionError.UnknownPicture }
            : new TextExtractionResult();
    }

    // ----- pictures -------------------------------------------------------------------------------------

    private async Task<TextExtractionResult> ExtractPictureAsync(string path, CancellationToken ct)
    {
        OcrResult read;
        var prepared = TempPicture();
        try
        {
            bool upright;
            using (var picture = PictureReader.Load(path))
            {
                upright = picture is not null;
                if (picture is not null) { PictureReader.WriteForRecognition(picture, prepared, enlarge: true); }
            }

            // a TIFF is given to tesseract as it is: it reads all pages of it, and the file says its resolution
            read = await ocr.RunAsync(upright ? prepared : path, upright ? RecognitionDpi : null, ct);
        }
        finally
        {
            TesseractOcrRunner.TryDelete(prepared);
        }

        return new TextExtractionResult
        {
            Text = TextCleaner.Clean(read.Text),
            PageCount = Math.Max(read.PageCount, 1),
            UsedOcr = true,
            AddressBlock = read.FirstPage is null ? null : AddressBlockReader.Read(read.FirstPage, photo: true),
            Error = read.Error
        };
    }

    // ----- PDF ------------------------------------------------------------------------------------------

    private async Task<TextExtractionResult> ExtractPdfAsync(string path, CancellationToken ct)
    {
        var pages = new List<PdfPage>();
        IReadOnlyList<string> form = [];
        var hasAddressField = true;
        try
        {
            using var pdf = PdfDocument.Open(path, Options);
            hasAddressField = pdf.Information.Creator != HtmlToPdfConverter.Creator; // a mail has none; what looks like one is somebody's signature
            for (var number = 1; number <= pdf.NumberOfPages; number++)
            {
                ct.ThrowIfCancellationRequested();
                pages.Add(ReadPage(pdf, number, withLayout: number == 1 && hasAddressField, path));
            }

            form = FormValues(pdf, string.Join('\n', pages.Select(p => p.Text)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to read the text layer of {Path}", path);
        }

        byte[]? content = null;
        if (pages.Count == 0)
        {
            // PdfPig gave up on the file. PDFium, which draws the pages, often still can: then all of them are read as pictures.
            content = await File.ReadAllBytesAsync(path, ct);
            pages.AddRange(Enumerable.Range(1, Conversion.GetPageCount(content)).Select(n => new PdfPage(n, string.Empty, 0, NeedsRecognition: true)));
        }

        string? error = null;
        var usedOcr = false;
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            if (!page.NeedsRecognition)
            {
                continue;
            }

            ct.ThrowIfCancellationRequested();
            content ??= await File.ReadAllBytesAsync(path, ct);
            var read = await RecogniseAsync(content, page, path, ct);
            error ??= read.Error;
            if (read.Error is TextExtractionError.NotInstalled or TextExtractionError.NoLanguage)
            {
                break; // the next page would say the same
            }

            // The picture shows the stamp or the head of the fax as well, so the longer text is the whole one.
            usedOcr = usedOcr || read.Error is null;
            if (TextCleaner.Count(read.Text) > page.Characters)
            {
                pages[i] = page with { Text = TextCleaner.Clean(read.Text), Layout = read.FirstPage };
            }
        }

        var text = new StringBuilder();
        foreach (var part in pages.Select(p => p.Text).Concat(form).Where(t => t.Length > 0))
        {
            text.AppendLine(part);
        }

        return new TextExtractionResult
        {
            Text = TextCleaner.Clean(text.ToString()),
            PageCount = pages.Count,
            UsedOcr = usedOcr,
            AddressBlock = hasAddressField && pages.Count > 0 && pages[0].Layout is { } first ? AddressBlockReader.Read(first) : null,
            Error = error
        };
    }

    private PdfPage ReadPage(PdfDocument pdf, int number, bool withLayout, string path)
    {
        try
        {
            var page = pdf.GetPage(number);
            var text = ContentOrderTextExtractor.GetText(page);
            if (string.IsNullOrWhiteSpace(text))
            {
                text = page.Text ?? string.Empty;
            }

            var characters = TextCleaner.IsGarbage(text) ? 0 : TextCleaner.Count(text);
            var pictures = Pictures(page);
            return new PdfPage(number, TextCleaner.Clean(text), characters, NeedsRecognition(page, characters, pictures), withLayout ? LayoutOf(page) : null,
                pictures.Count == 0 ? 0 : pictures.MaxBy(p => p.Share).Dpi);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read the text of page {Page} of {Path}", number, path);
            return new PdfPage(number, string.Empty, 0, NeedsRecognition: true);
        }
    }

    /// <summary>Whether the picture of the page says more than its text layer.</summary>
    private static bool NeedsRecognition(Page page, int characters, IReadOnlyList<(double Share, double Dpi)> pictures)
    {
        if (characters == 0)
        {
            return page.Operations.Count > 0; // an empty page has nothing to read
        }

        var covered = pictures.Sum(p => p.Share); // some scanners cut a page into strips
        return characters < NoText
            ? covered >= 0.2 || page.Paths.Count >= 50 // letters that were turned into outlines are paths
            : characters < LittleText && covered >= 0.5;
    }

    /// <summary>The pictures on the page: how much of it each one covers, and its resolution.</summary>
    private static List<(double Share, double Dpi)> Pictures(Page page)
    {
        var area = page.Width * page.Height;
        var found = new List<(double, double)>();
        foreach (var picture in page.GetImages())
        {
            var box = picture.BoundingBox;
            var (left, right) = (Math.Max(0, Math.Min(box.TopLeft.X, box.BottomRight.X)), Math.Min(page.Width, Math.Max(box.TopLeft.X, box.BottomRight.X)));
            var (bottom, top) = (Math.Max(0, Math.Min(box.TopLeft.Y, box.BottomRight.Y)), Math.Min(page.Height, Math.Max(box.TopLeft.Y, box.BottomRight.Y)));
            if (right > left && top > bottom && area > 0)
            {
                found.Add(((right - left) * (top - bottom) / area, picture.WidthInSamples / (Math.Max(box.Width, 1) / 72)));
            }
        }

        return found;
    }

    private static PageLayout LayoutOf(Page page)
    {
        var words = page.GetWords(NearestNeighbourWordExtractor.Instance)
            .Where(w => w.TextOrientation == TextOrientation.Horizontal && !string.IsNullOrWhiteSpace(w.Text))
            .Select(w => new PageWord(TextCleaner.Clean(w.Text).Trim(), w.BoundingBox.Left / page.Width, 1 - (w.BoundingBox.Top / page.Height),
                w.BoundingBox.Width / page.Width, w.BoundingBox.Height / page.Height));
        return new PageLayout(words.ToList(), page.Width / page.Height);
    }

    /// <summary>
    /// What somebody typed into the fields of a form: it is not part of the text of its page. Values that are there already (printed on the page as well, or
    /// the same name in ten fields) are not repeated.
    /// </summary>
    private List<string> FormValues(PdfDocument pdf, string text)
    {
        var values = new List<string>();
        try
        {
            if (!pdf.TryGetForm(out var form))
            {
                return values;
            }

            foreach (var field in form.GetFields())
            {
                var value = field switch
                {
                    AcroTextField typed => typed.Value,
                    AcroComboBoxField chosen => string.Join(", ", chosen.SelectedOptions),
                    AcroListBoxField chosen => string.Join(", ", chosen.SelectedOptions),
                    _ => null
                };
                value = TextCleaner.Clean(value, 2000).Trim();
                if (value.Length > 0 && !values.Contains(value) && !text.Contains(value, StringComparison.OrdinalIgnoreCase))
                {
                    values.Add(value);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "The form fields of the PDF could not be read");
        }

        return values;
    }

    // ----- reading the picture of a page ----------------------------------------------------------------

    private async Task<OcrResult> RecogniseAsync(byte[] pdf, PdfPage page, string path, CancellationToken ct)
    {
        var picture = TempPicture();
        try
        {
            var size = Conversion.GetPageSize(pdf, page.Number - 1);
            using (var drawn = Conversion.ToImage(pdf, page.Number - 1, options: new RenderOptions(
                       Dpi: DpiFor(size.Width, size.Height, page.NativeDpi), WithAnnotations: true, WithFormFill: true, Grayscale: true)))
            {
                PictureReader.WriteForRecognition(drawn, picture, enlarge: false);
            }

            return await ocr.RunAsync(picture, RecognitionDpi, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Page {Page} of {Path} could not be drawn for the text recognition", page.Number, path);
            return OcrResult.Failed(TextExtractionError.Unreadable);
        }
        finally
        {
            TesseractOcrRunner.TryDelete(picture);
        }
    }

    /// <summary>
    /// The resolution a page (its size in points) is drawn in: 300 dpi, less for a page so big that the picture would take the memory of the server, more for a
    /// scan whose file claims to be a small piece of paper.
    /// </summary>
    public static int DpiFor(double width, double height, double nativeDpi)
    {
        const double sheet = 3508; // the long side of A4 at 300 dpi
        double dpi = RecognitionDpi;
        var longSide = Math.Max(width, height) / 72;
        if (nativeDpi > dpi && longSide * dpi < sheet * 0.8)
        {
            dpi = Math.Min(nativeDpi, sheet / longSide);
        }

        var pixels = width / 72 * dpi * (height / 72 * dpi);
        return Math.Max(1, (int)(pixels > PictureReader.MaxPixels ? dpi * Math.Sqrt(PictureReader.MaxPixels / pixels) : dpi));
    }

    private static string TempPicture() => Path.Combine(Path.GetTempPath(), $"matpaper-page-{Guid.NewGuid():N}.png");
}
