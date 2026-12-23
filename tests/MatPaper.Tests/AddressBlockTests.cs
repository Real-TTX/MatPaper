using MatPaper.Services;
using MatPaper.Tests.Support;

namespace MatPaper.Tests;

/// <summary>
/// The address field of the first page: letters as they come (window envelopes of DIN 5008, Swiss ones, forms, photos), and the pages where there is
/// none - there the answer is nothing, not the address of the sender.
/// </summary>
public sealed class AddressBlockTests
{
    private const string Max = "Max Mustermann\nLindenweg 12\n50667 Musterstadt";

    static AddressBlockTests() => QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

    /// <summary>What a letter with these lines gives, read out of a real PDF.</summary>
    private static async Task<string?> ReadAsync(params TextAt[] lines) => (await TestPages.ExtractAsync(TestPages.Pdf([.. lines]), ".pdf")).AddressBlock;

    /// <summary>What a scan or a photo of it gives, read out of the table of tesseract.</summary>
    private static string? Scan(int turned, params TextAt[] lines) => AddressBlockReader.Read(TesseractTsv.Parse(TestPages.Tsv(210, 297, turned, lines)).FirstPage!);

    /// <summary>Lines one below the other.</summary>
    private static TextAt[] Block(double left, double baseline, params string[] lines) => lines.Select((l, i) => new TextAt(l, left, baseline + (i * 4.8))).ToArray();

    private static TextAt[] Body(double baseline = 120) =>
    [
        new("Rechnung 4711", 25, baseline, 14),
        .. Block(25, baseline + 12, "Sehr geehrter Herr Mustermann,", "wir danken fuer Ihren Auftrag und berechnen Ihnen wie folgt."),
    ];

    // ---------------------------------------------------------------- where it is

    [Fact]
    public async Task The_window_of_a_business_letter()
    {
        // form B: return address in small print, a column with the data of the invoice at the same height as the address
        Assert.Equal(Max, await ReadAsync(
        [
            new("Firma A GmbH", 140, 20, 20),
            new("Firma A GmbH, Hauptstr. 1, 10115 Berlin", 25, 52, 7),
            .. Block(25, 62, "Max Mustermann", "Lindenweg 12", "50667 Musterstadt"),
            .. Block(125, 62, "Kundennummer: 4711", "Datum: 01.02.2026", "Seite 1"),
            .. Body(),
        ]));

        // form A sits higher; the return address is as big as the address and has lost its dots
        Assert.Equal(Max, await ReadAsync(
        [
            new("Firma A GmbH Hauptstr. 1 10115 Berlin", 20, 38),
            .. Block(20, 46, "Max Mustermann", "Lindenweg 12", "50667 Musterstadt"),
            .. Body(95),
        ]));
    }

    [Fact]
    public async Task Six_lines_an_empty_line_before_the_town_and_a_country()
    {
        Assert.Equal("Firma B AG\nEinkauf\nFrau Erika Musterfrau\nc/o Hausverwaltung\nQ7, 24\nD-68161 Musterheim", await ReadAsync(
            [.. Block(25, 60, "Firma B AG", "Einkauf", "Frau Erika Musterfrau", "c/o Hausverwaltung", "Q7, 24", "D-68161 Musterheim"), .. Body()]));

        Assert.Equal(Max, await ReadAsync(
            [.. Block(25, 60, "Max Mustermann", "Lindenweg 12"), new("50667 Musterstadt", 25, 74.4), new("Deutschland", 25, 79.2), .. Body()]));
    }

    [Theory]
    [InlineData("Einschreiben Rueckschein")]
    [InlineData("Persoenlich/Vertraulich")]
    [InlineData("Wenn unzustellbar, zurueck")]
    [InlineData("DV 02.26 0,85 Deutsche Post")]
    [InlineData("Per E-Mail")]
    public async Task Notes_of_the_post_are_not_part_of_it(string note) => Assert.Equal(Max, await ReadAsync(
    [
        new("Firma A GmbH - Hauptstr. 1 - 10115 Berlin", 25, 52, 7),
        .. Block(25, 57, note, "Max Mustermann", "Lindenweg 12", "50667 Musterstadt"),
        .. Body(),
    ]));

    [Fact]
    public async Task A_big_recipient_needs_no_street()
    {
        Assert.Equal("Finanzamt Musterstadt\n50600 Musterstadt", await ReadAsync([.. Block(25, 65, "Finanzamt Musterstadt", "50600 Musterstadt"), .. Body()]));
        Assert.Equal("Firma B AG\nPostfach 12 34\n10001 Berlin", await ReadAsync([.. Block(25, 60, "Firma B AG", "Postfach 12 34", "10001 Berlin"), .. Body()]));
    }

    [Fact]
    public async Task The_window_of_a_Swiss_letter_is_on_the_right()
    {
        Assert.Equal("Herr\nMax Muster\nBahnhofstrasse 5\n8001 Musterwil", await ReadAsync(
        [
            .. Block(25, 20, "Firma A AG", "Dorfplatz 1", "3000 Bern", "Tel. 031 000 00 00"),
            .. Block(118, 55, "Herr", "Max Muster", "Bahnhofstrasse 5", "8001 Musterwil"),
            .. Body(),
        ]));

        // in a German letter the right half has the data of the sender
        Assert.Null(await ReadAsync([.. Block(130, 55, "Firma A GmbH", "Hauptstr. 1", "10115 Berlin"), .. Body()]));
    }

    [Fact]
    public async Task A_heading_on_the_right_goes_before_the_seller_on_the_left()
    {
        var seller = Block(25, 60, "Kleines SaaS GmbH", "Musterstr. 1", "10115 Berlin");
        Assert.Equal("Firma A GmbH\nLindenweg 12\n50667 Musterstadt", await ReadAsync([.. seller, .. Block(118, 55, "Bill to", "Firma A GmbH", "Lindenweg 12", "50667 Musterstadt"), .. Body()]));
        Assert.Equal("Kleines SaaS GmbH\nMusterstr. 1\n10115 Berlin", await ReadAsync([.. seller, .. Block(118, 60, "Firma A GmbH", "Lindenweg 12", "50667 Musterstadt"), .. Body()]));
    }

    // ---------------------------------------------------------------- whose it is

    [Fact]
    public async Task The_letterhead_of_the_sender_is_not_the_recipient()
    {
        TextAt[] letterhead = Block(25, 42, "Firma A GmbH", "Hauptstr. 1", "10115 Berlin", "Telefon 030 000000");
        Assert.Null(await ReadAsync([.. letterhead, .. Body()]));
        Assert.Equal(Max, await ReadAsync([.. letterhead, .. Block(25, 75, "Max Mustermann", "Lindenweg 12", "50667 Musterstadt"), .. Body()]));
    }

    [Fact]
    public async Task Headings_say_whose_address_it_is()
    {
        TextAt[] sender = [new("Verkaeufer", 25, 60, 9), .. Block(25, 66, "Firma A GmbH", "Hauptstr. 1", "10115 Berlin")];
        TextAt[] buyer = [new("Rechnungsadresse:", 115, 60, 9), .. Block(115, 66, "Max Mustermann", "Lindenweg 12", "50667 Musterstadt")];
        Assert.Null(await ReadAsync([.. sender, .. Body()]));
        Assert.Equal(Max, await ReadAsync([.. sender, .. buyer, .. Body()]));

        // two equal addresses side by side below each other's heading: the invoice counts, not where the parcel goes
        Assert.Equal(Max, await ReadAsync(
        [
            new("Rechnungsadresse", 25, 60, 9), .. Block(25, 66, "Max Mustermann", "Lindenweg 12", "50667 Musterstadt"),
            new("Lieferadresse", 25, 88, 9), .. Block(25, 94, "Erika Musterfrau", "Gartenweg 3", "50668 Musterstadt"),
        ]));
    }

    [Fact]
    public async Task The_buyer_of_an_electronic_invoice()
    {
        var invoice = new InvoiceData("Firma A GmbH", "4711", new DateTime(2026, 2, 1), null, "EUR")
        {
            SellerAddress = "Hauptstr. 1, 10115 Berlin",
            BuyerName = "Müller & Söhne KG",
            BuyerAddress = "Lindenweg 12, 50667 Köln",
            GrossAmount = 119m,
        };
        var read = await TestPages.ExtractAsync(new InvoicePdfRenderer().Render(invoice, german: true), ".pdf");
        Assert.DoesNotContain("Firma A", read.AddressBlock ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pages_without_an_address_field_have_none()
    {
        Assert.Null(await ReadAsync(Body()));
        Assert.Null(await ReadAsync([.. Block(25, 60, "Lindenweg 12", "50667 Musterstadt"), .. Body()])); // no name
        Assert.Null(await ReadAsync([new("Der Vertrag gilt ab 01.02.2026 fuer das Haus Lindenweg 12 in", 25, 70), new("50667 Musterstadt und alle Nebengebaeude nach dem beigefuegten Plan.", 25, 75), .. Body()]));

        // a till receipt: the shop's address stands where a letter has its window
        var receipt = await TestPages.ExtractAsync(TestPages.Pdf(80, 220, [.. Block(8, 22, "Markt A", "Hauptstr. 1", "10115 Berlin"), .. Block(8, 60, "Brot 2,50", "Summe 2,50")]), ".pdf");
        Assert.Null(receipt.AddressBlock);
    }

    // ---------------------------------------------------------------- scans and photos

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void A_scan_gives_it_whichever_way_the_sheet_lay(int turned) => Assert.Equal("Jörg Müller\nLindenweg 12\n50667 Köln", Scan(turned,
    [
        new("Firma A GmbH · Hauptstr. 1 · 10115 Berlin", 25, 52, 7),
        .. Block(25, 62, "Jörg Müller", "Lindenweg 12 |", "5O667 Köln"), // the stroke at the fold, and an O for a zero
        .. Block(125, 62, "Kundennummer: 4711", "Datum: 01.02.2026"),
        .. Body(),
    ]));

    [Fact]
    public void A_scan_put_in_askew_still_has_its_lines()
    {
        // one degree: over the width of the page a line climbs by more than its own height
        static TextAt Askew(TextAt line) => line with { Left = line.Left + (line.Baseline * 0.0175), Baseline = line.Baseline - (line.Left * 0.0175) };
        Assert.Equal(Max, Scan(0,
        [
            Askew(new("Firma A GmbH, Hauptstr. 1, 10115 Berlin", 25, 52, 7)),
            .. Block(25, 62, "Max Mustermann", "Lindenweg 12", "50667 Musterstadt").Select(Askew),
            .. Block(125, 62, "Kundennummer: 4711", "Datum: 01.02.2026").Select(Askew),
        ]));
    }

    [Fact]
    public async Task A_photo_with_the_table_around_the_sheet()
    {
        // the sheet fills four fifths of the picture, so everything is smaller and further in
        static TextAt Shot(TextAt line) => new(line.Text, 21 + (line.Left * 0.8), 20 + (line.Baseline * 0.8), line.Size * 0.8);
        var lines = Block(25, 62, "Max Mustermann", "Lindenweg 12", "50667 Musterstadt").Concat(Body()).Select(Shot).ToArray();
        var (pages, first) = TesseractTsv.Parse(TestPages.Tsv(210, 280, 0, lines));
        var read = await TestPages.ExtractAsync(TestPages.Photo(300, 400, 1), ".jpg", new FakeOcr(new OcrResult("Rechnung", pages, first)));
        Assert.Equal(Max, read.AddressBlock);
    }

    [Fact]
    public void The_table_of_tesseract_as_it_is_written()
    {
        // two pages of a TIFF; blocks without text have the confidence -1, a stain is a word nobody is sure of
        const string tsv =
            "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext\r\n"
            + "1\t1\t0\t0\t0\t0\t0\t0\t2480\t3508\t-1\t\r\n"
            + "2\t1\t1\t0\t0\t0\t295\t697\t520\t150\t-1\t\r\n"
            + "4\t1\t1\t1\t1\t0\t295\t697\t420\t33\t-1\t\r\n"
            + "5\t1\t1\t1\t1\t1\t295\t697\t120\t33\t96.063461\tMax\r\n"
            + "5\t1\t1\t1\t1\t2\t430\t697\t285\t33\t91.5\tMustermann\r\n"
            + "5\t1\t1\t1\t2\t1\t20\t20\t9\t60\t11.2\t|\r\n"
            + "5\t1\t1\t1\t2\t2\t30\t20\t9\t60\t95\t \r\n"
            + "1\t2\t0\t0\t0\t0\t0\t0\t2480\t3508\t-1\t\r\n"
            + "5\t2\t1\t1\t1\t1\t295\t697\t120\t33\t96\tSeite\r\n";
        var (pages, first) = TesseractTsv.Parse(tsv);
        Assert.Equal(2, pages);
        Assert.Equal(["Max", "Mustermann"], first!.Words.Select(w => w.Text));
        Assert.Equal(295 / 2480.0, first.Words[0].X, 6);
        Assert.Equal(697 / 3508.0, first.Words[0].Y, 6);
        Assert.Equal((0, null), TesseractTsv.Parse(null));
    }
}
