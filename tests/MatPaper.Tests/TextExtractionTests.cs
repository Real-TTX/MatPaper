using MatPaper.Configuration;
using MatPaper.Services;
using MatPaper.Tests.Support;
using UglyToad.PdfPig;

namespace MatPaper.Tests;

/// <summary>Which pages are read as a picture, what is kept when something goes wrong, and what the text looks like. Tesseract itself is played by <see cref="FakeOcr"/>.</summary>
public sealed class TextExtractionTests
{
    private const string Letter = "Sehr geehrter Herr Mustermann, anbei erhalten Sie unsere Rechnung.";
    private const string Scanned = "Lieferschein der Firma A GmbH, eingescannt mit dem Kopierer im Flur";

    private static readonly PictureAt Scan = new(0, 0, 210, 297);

    static TextExtractionTests() => QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

    // ---------------------------------------------------------------- which page is read how

    [Fact]
    public async Task Each_page_is_looked_at_on_its_own()
    {
        var ocr = new FakeOcr(new OcrResult(Scanned));
        var read = await TestPages.ExtractAsync(
            TestPages.Pdf([new TextAt(Letter, 20, 100)], [Scan], [new TextAt("Seite drei: Mit freundlichen Gruessen", 20, 100)], []), ".pdf", ocr);

        Assert.Single(ocr.Pictures); // the scan; not the text pages, and not the empty back of the sheet
        Assert.Equal(300, ocr.Pictures[0].Dpi);
        Assert.InRange(ocr.Pictures[0].Width, 2470, 2490);
        Assert.True(ocr.Pictures[0] is { Grey: true, DarkTopLeft: true }); // drawn, and the right way up
        Assert.Equal(4, read.PageCount);
        Assert.True(read.UsedOcr);
        Assert.Null(read.Error);
        Assert.Equal([Letter, Scanned, "Seite drei: Mit freundlichen Gruessen"], Lines(read.Text));
    }

    [Fact]
    public async Task A_line_on_top_of_a_scan_is_not_its_text_and_a_logo_does_not_make_a_scan()
    {
        // the stamp of the scanner is a text layer of 30 characters over the picture of a whole letter
        var stamped = new FakeOcr(new OcrResult("Eingegangen 12.03.2026 " + Scanned));
        var read = await TestPages.ExtractAsync(TestPages.Pdf([Scan, new TextAt("Eingegangen 12.03.2026 Posteingang", 120, 10)]), ".pdf", stamped);
        Assert.Single(stamped.Pictures);
        Assert.Equal(["Eingegangen 12.03.2026 " + Scanned], Lines(read.Text));

        // tesseract read less than the layer says: the layer stays
        var poor = await TestPages.ExtractAsync(TestPages.Pdf([Scan, new TextAt("Eingegangen 12.03.2026 Posteingang", 120, 10)]), ".pdf", new FakeOcr(new OcrResult("Ein")));
        Assert.Equal(["Eingegangen 12.03.2026 Posteingang"], Lines(poor.Text));

        // a letter with a logo, and one on letter paper that is a picture behind the whole page
        var written = new FakeOcr();
        await TestPages.ExtractAsync(TestPages.Pdf([new PictureAt(150, 10, 40, 20), new TextAt("Kuendigung zum 31.12.2026", 20, 100)]), ".pdf", written);
        await TestPages.ExtractAsync(TestPages.Pdf([Scan, .. Enumerable.Range(0, 5).Select(i => new TextAt(Letter, 20, 100 + (i * 5)))]), ".pdf", written);
        Assert.Empty(written.Pictures);
    }

    [Theory]
    [InlineData("Rechnung 4711 vom 01.02.2026, zahlbar bis 15.02.2026 ohne Abzug. Vielen Dank fuer Ihren Auftrag.", false)]
    [InlineData("Invoice total 119.00 EUR. IBAN DE00 1234 5678 9012 3456 78, BIC XXXXDEXXXXX, VAT DE123456789, HRB 12345", false)]
    [InlineData("\u0420\u0430\u0445\u0443\u043d\u043e\u043a \u0444\u0456\u0440\u043c\u0438 \u0432\u0456\u0434 01.02.2026 \u043d\u0430 \u0441\u0443\u043c\u0443 119,00", false)]
    [InlineData("5HFKQXQJ YRP )HEUXDU ]DKOEDU ELV RKQH $E]XJ 9LHOHQ 'DQN IU ,KUHQ $XIWUDJ PLW IUHXQGOLFKHQ *UVVHQ", true)]
    [InlineData("\uf052\uf065\uf063\uf068\uf06e\uf075\uf06e\uf067 4711", true)]
    public void Text_of_a_broken_font_is_told_from_text(string text, bool garbage) => Assert.Equal(garbage, TextCleaner.IsGarbage(text));

    [Fact]
    public async Task A_page_with_garbage_for_text_is_read_as_a_picture()
    {
        var ocr = new FakeOcr(new OcrResult(Scanned));
        var read = await TestPages.ExtractAsync(
            TestPages.Pdf([new TextAt("5HFKQXQJ YRP )HEUXDU ]DKOEDU ELV RKQH $E]XJ 9LHOHQ 'DQN IU ,KUHQ $XIWUDJ PLW IUHXQGOLFKHQ", 10, 100, 8)]), ".pdf", ocr);
        Assert.Equal([Scanned], Lines(read.Text));
    }

    [Theory]
    [InlineData(595, 842, 0, 300)] // A4
    [InlineData(2384, 3370, 0, 124)] // A0: as many pixels as the server can take, not 300 dpi
    [InlineData(153, 217, 1155, 1155)] // a scan of A4 whose file claims to be a stamp: as sharp as the picture in it
    [InlineData(227, 1100, 200, 300)] // a till receipt
    public void The_resolution_fits_the_page(double width, double height, double nativeDpi, int expected)
        => Assert.InRange(DocumentTextExtractor.DpiFor(width, height, nativeDpi), expected - 15, expected + 15);

    // ---------------------------------------------------------------- what goes wrong

    [Fact]
    public async Task What_was_read_is_kept_and_the_error_says_what_is_missing()
    {
        var pages = TestPages.Pdf([new TextAt(Letter, 20, 100)], [Scan], [Scan]);

        var late = await TestPages.ExtractAsync(pages, ".pdf", new FakeOcr(OcrResult.Failed(TextExtractionError.Timeout), new OcrResult(Scanned)));
        Assert.Equal([Letter, Scanned], Lines(late.Text));
        Assert.Equal(TextExtractionError.Timeout, late.Error);

        var missing = new FakeOcr(OcrResult.Failed(TextExtractionError.NotInstalled));
        var read = await TestPages.ExtractAsync(pages, ".pdf", missing);
        Assert.Equal([Letter], Lines(read.Text));
        Assert.Equal(3, read.PageCount);
        Assert.False(read.UsedOcr);
        Assert.Equal(TextExtractionError.NotInstalled, read.Error);
        Assert.Single(missing.Pictures); // no use in asking again for the next page
    }

    [Fact]
    public async Task A_damaged_page_does_not_take_the_others_with_it()
    {
        const string font = "<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>";
        static string Page(string contents) => $"<</Type/Page/Parent 2 0 R/MediaBox[0 0 595 842]/Resources<</Font<</F1 4 0 R>>/XObject<</X1 9 0 R>>>>/Contents {contents}>>";
        var pdf = TestPages.RawPdf(
            "<</Type/Catalog/Pages 2 0 R>>",
            "<</Type/Pages/Count 3/Kids[3 0 R 5 0 R 7 0 R]>>",
            Page("6 0 R"), font, Page("8 0 R"),
            TestPages.Stream($"BT /F1 11 Tf 60 600 Td ({Letter}) Tj ET"), Page("6 0 R"),
            TestPages.Stream("/X1 Do"),
            "<</Type/XObject/Subtype/Form/BBox[0 0 (a) 9]/Length 0>>\nstream\n\nendstream");

        var read = await TestPages.ExtractAsync(pdf, ".pdf", new FakeOcr(new OcrResult(Scanned)));
        Assert.Equal(3, read.PageCount);
        Assert.Equal([Letter, Scanned, Letter], Lines(read.Text));
    }

    [Fact]
    public async Task A_file_that_cannot_be_opened_says_so()
    {
        var damaged = await TestPages.ExtractAsync("%PDF-1.7 that is all there is"u8.ToArray(), ".pdf");
        Assert.Equal((string.Empty, 0, TextExtractionError.Unreadable), (damaged.Text, damaged.PageCount, damaged.Error));

        var heic = await TestPages.ExtractAsync([1, 2, 3], "HEIC");
        Assert.Equal(TextExtractionError.UnknownPicture, heic.Error);

        var xml = await TestPages.ExtractAsync("<a/>"u8.ToArray(), ".xml");
        Assert.Null(xml.Error);
    }

    // ---------------------------------------------------------------- pictures

    [Theory]
    [InlineData(1, 800, 600)]
    [InlineData(3, 800, 600)]
    [InlineData(6, 600, 800)] // held upright, the usual photo of a letter
    [InlineData(8, 600, 800)]
    public async Task A_photo_is_turned_the_way_it_was_held(byte orientation, int width, int height)
    {
        var ocr = new FakeOcr(new OcrResult(Scanned));
        var read = await TestPages.ExtractAsync(TestPages.Photo(800, 600, orientation), ".jpg", ocr);

        var shown = Assert.Single(ocr.Pictures);
        Assert.Equal((width * 2, height * 2), (shown.Width, shown.Height)); // a small picture is doubled for the recognition
        Assert.True(shown.Grey);
        Assert.Equal(orientation == 1, shown.DarkTopLeft);
        Assert.Equal((1, true, Scanned), (read.PageCount, read.UsedOcr, read.Text));
    }

    [Fact]
    public async Task A_picture_only_tesseract_can_open_is_given_to_it_as_it_is()
    {
        var ocr = new FakeOcr(new OcrResult(Scanned + "\f" + Scanned, PageCount: 2));
        var read = await TestPages.ExtractAsync("II*\0 a TIFF with two pages"u8.ToArray(), ".TIF", ocr);
        Assert.Equal((".TIF", null), (ocr.Pictures[0].Extension, ocr.Pictures[0].Dpi));
        Assert.Equal(2, read.PageCount);
        Assert.Equal([Scanned, Scanned], Lines(read.Text));
    }

    [Fact]
    public void Pictures_become_pages_of_their_own_shape()
    {
        var pdf = new ImageToPdfService().Build(
            [TestPages.Picture(600, 800), TestPages.Picture(800, 600), TestPages.Photo(800, 600, 6), TestPages.Picture(200, 1000)], fullPage: true);
        using var read = PdfDocument.Open(pdf);
        Assert.Equal([(595, 842), (842, 595), (595, 842), (227, 1134)], read.GetPages().Select(p => ((int)Math.Round(p.Width), (int)Math.Round(p.Height))));
    }

    // ---------------------------------------------------------------- the text

    [Fact]
    public async Task What_was_typed_into_a_form_is_part_of_the_text()
    {
        var pdf = TestPages.RawPdf(
            "<</Type/Catalog/Pages 2 0 R/AcroForm<</Fields[6 0 R 7 0 R 8 0 R]>>>>",
            "<</Type/Pages/Count 1/Kids[3 0 R]>>",
            "<</Type/Page/Parent 2 0 R/MediaBox[0 0 595 842]/Resources<</Font<</F1 4 0 R>>>>/Contents 5 0 R/Annots[6 0 R 7 0 R 8 0 R]>>",
            "<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>",
            TestPages.Stream("BT /F1 11 Tf 60 700 Td (Antrag auf Erstattung, Name des Antragstellers, Ort Musterstadt) Tj ET"),
            "<</Type/Annot/Subtype/Widget/FT/Tx/T(name)/V(Erika Mustermann)/Rect[60 600 300 620]/P 3 0 R>>",
            "<</Type/Annot/Subtype/Widget/FT/Tx/T(ort)/V(Musterstadt)/Rect[60 560 300 580]/P 3 0 R>>",
            "<</Type/Annot/Subtype/Widget/FT/Tx/T(leer)/Rect[60 520 300 540]/P 3 0 R>>");
        var read = await TestPages.ExtractAsync(pdf, ".pdf");
        Assert.Equal(["Antrag auf Erstattung, Name des Antragstellers, Ort Musterstadt", "Erika Mustermann"], Lines(read.Text));
    }

    [Fact]
    public void The_text_is_one_that_can_be_stored_and_found()
    {
        Assert.Equal("Rechnung", TextCleaner.Clean("Rech\0nung\ud83d\uffff"));
        Assert.Equal("Müller 🙂 Büro-artikel", TextCleaner.Clean("Mu\u0308ller 🙂 Bu\u0308ro\u00adartikel\u200b"));
        Assert.Equal("Pflicht Offen", TextCleaner.Clean("P\ufb02icht\u00a0O\ufb00en"));
        Assert.Equal("Seite 1\nSeite 2", TextCleaner.Clean("Seite 1\fSeite 2"));
        Assert.Equal(TextCleaner.MaxLength, TextCleaner.Clean(new string('a', TextCleaner.MaxLength + 5)).Length);
    }

    [Fact]
    public async Task A_mail_becomes_a_page_that_reads_like_the_mail()
    {
        const string html = """
            <p>Guten Tag,</p><table><tr><td>Rechnungsbetrag</td><td>119,00 EUR</td></tr><tr><th>Kundennummer</th><td>4711</td></tr></table>
            <p>Viele Gr&uuml;&szlig;e<br>Firma A GmbH<br>Hauptstr. 1<br>10115 Berlin</p>
            """;
        var pdf = new HtmlToPdfConverter(new AppConfig()).Convert(html, "Ihre Rechnung", "Firma A GmbH <rechnung@firma-a.example>", "max@example.com", DateTimeOffset.UnixEpoch);
        var read = await TestPages.ExtractAsync(pdf, ".pdf");

        Assert.Contains("Betreff", read.Text, StringComparison.Ordinal);
        Assert.Matches(@"Rechnungsbetrag\s+119,00 EUR", read.Text);
        Assert.Matches(@"Kundennummer\s+4711", read.Text);
        Assert.Null(read.AddressBlock); // the signature of the sender is no address field
    }

    // ---------------------------------------------------------------- the command line of tesseract

    [Fact]
    public void Tesseract_is_told_the_resolution_and_writes_text_and_table_in_one_go()
    {
        Assert.Equal(["deu", "eng", "osd"], TesseractOcrRunner.Languages("List of available languages in \"/usr/share/tessdata/\" (3):\ndeu\neng\nosd\n").Order());
        Assert.Equal("a.png out -l deu+eng --psm 1 --dpi 300 -c tessedit_create_txt=1 -c tessedit_create_tsv=1",
            string.Join(' ', TesseractOcrRunner.Arguments("a.png", "out", 300, ["deu", "eng"], orientation: true)));
        Assert.Equal("a.tif out -l eng --psm 3 -c tessedit_create_txt=1 -c tessedit_create_tsv=1",
            string.Join(' ', TesseractOcrRunner.Arguments("a.tif", "out", null, ["eng"], orientation: false)));
    }

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
