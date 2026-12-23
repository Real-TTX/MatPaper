using MatPaper.Services;
using MatPaper.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using PDFtoImage;
using SkiaSharp;

namespace MatPaper.Tests;

/// <summary>
/// The text recognition with the real tesseract, on letters that are drawn here: skipped where it is not installed. The container has it; to run these the
/// way it does: <c>docker run</c> with the SDK image, <c>apt-get install tesseract-ocr tesseract-ocr-deu tesseract-ocr-eng tesseract-ocr-osd libfontconfig1</c>.
/// </summary>
public sealed class TesseractTests
{
    static TesseractTests() => QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

    private static readonly TesseractOcrRunner Tesseract = new(NullLogger<TesseractOcrRunner>.Instance);

    private static byte[] Letter() => TestPages.Pdf(
    [
        new TextAt("Firma A GmbH, Hauptstr. 1, 10115 Berlin", 25, 52, 7),
        new TextAt("Max Mustermann", 25, 62), new TextAt("Lindenweg 12", 25, 66.8), new TextAt("50667 Musterstadt", 25, 71.6),
        new TextAt("Kundennummer: 4711", 125, 62), new TextAt("Datum: 01.02.2026", 125, 66.8),
        new TextAt("Rechnung 4711", 25, 110, 14),
        .. new[]
        {
            "Sehr geehrter Herr Mustermann,", "wir danken fuer Ihren Auftrag und berechnen Ihnen die folgenden Leistungen:",
            "Reinigung der Dachrinne am Haus Lindenweg 12, zwei Stunden Arbeit und Anfahrt.", "Der Betrag von 119,00 EUR ist bis zum 15.02.2026 ohne Abzug zu zahlen.",
            "Bitte geben Sie bei der Zahlung die Nummer der Rechnung an.", "Mit freundlichen Gruessen", "Firma A GmbH",
        }.Select((l, i) => new TextAt(l, 25, 125 + (i * 7))),
    ]);

    /// <summary>The first page as a scanner delivers it, the sheet turned clockwise.</summary>
    private static byte[] Scan(byte[] pdf, int turned)
    {
#pragma warning disable CA1416 // draws on every system the tests run on
        using var picture = Conversion.ToImage(pdf, 0, options: new RenderOptions(Dpi: 300, Rotation: (PdfRotation)(turned / 90)));
#pragma warning restore CA1416
        using var data = picture.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [TesseractTheory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task A_scanned_letter_is_read_whichever_way_it_lay(int turned)
    {
        var read = await TestPages.ExtractAsync(Scan(Letter(), turned), ".png", Tesseract);
        Assert.Null(read.Error);
        Assert.Contains("Reinigung der Dachrinne", read.Text, StringComparison.Ordinal);
        Assert.Contains("119,00 EUR", read.Text, StringComparison.Ordinal);
        Assert.Equal("Max Mustermann\nLindenweg 12\n50667 Musterstadt", read.AddressBlock);
    }

    [TesseractFact]
    public async Task A_scan_in_a_PDF_is_read_and_the_text_page_before_it_stays()
    {
        var invoice = new InvoicePdfRenderer().Render(new InvoiceData("Müller & Söhne KG", "R-4711", new DateTime(2026, 2, 1), null, "EUR") { BuyerName = "Größe Straßenbau" }, german: true);
        var read = await TestPages.ExtractAsync(
            TestPages.Pdf([new TextAt("Anbei die Rechnung in Kopie, wie besprochen.", 25, 100)], [new PictureAt(0, 0, 210, 297, Scan(invoice, 0))]), ".pdf", Tesseract);
        Assert.Null(read.Error);
        Assert.Equal((2, true), (read.PageCount, read.UsedOcr));
        Assert.StartsWith("Anbei die Rechnung in Kopie, wie besprochen.", read.Text, StringComparison.Ordinal);
        Assert.Contains("Müller & Söhne KG", read.Text, StringComparison.Ordinal);
        Assert.Contains("Größe Straßenbau", read.Text, StringComparison.Ordinal);
    }

    [TesseractFact]
    public async Task A_picture_that_is_none_says_so()
    {
        var read = await TestPages.ExtractAsync("no picture at all"u8.ToArray(), ".tif", Tesseract);
        Assert.Equal((string.Empty, TextExtractionError.Failed), (read.Text, read.Error));
    }

    private static bool Installed => (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Any(folder => File.Exists(Path.Combine(folder, OperatingSystem.IsWindows() ? "tesseract.exe" : "tesseract")));

    private const string SkipReason = "tesseract is not installed.";

    private sealed class TesseractFactAttribute : FactAttribute
    {
        public TesseractFactAttribute() => Skip = Installed ? null : SkipReason;
    }

    private sealed class TesseractTheoryAttribute : TheoryAttribute
    {
        public TesseractTheoryAttribute() => Skip = Installed ? null : SkipReason;
    }
}
