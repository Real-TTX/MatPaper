using MatPaper.Services;
using MatPaper.Services.Recognition;
using MatPaper.Tests.Support;

namespace MatPaper.Tests;

/// <summary>Which file names say nothing, and what the document is called instead (no database).</summary>
public sealed class TitleReaderTests
{
    [Theory]
    [InlineData("Scan_0001")]
    [InlineData("scan0042")]
    [InlineData("IMG_4711")]
    [InlineData("IMG-20261223-WA0004")]
    [InlineData("PXL_20261223_101500123")]
    [InlineData("P1010234")]
    [InlineData("DSC01234")]
    [InlineData("doc00123")]
    [InlineData("doc12345620261223101500")]
    [InlineData("document(3)")]
    [InlineData("Dokument 3")]
    [InlineData("Unbenanntes Dokument")]
    [InlineData("Scan 2026-12-23 10-15")]
    [InlineData("Scan 2026-12-23 10.15.33")]
    [InlineData("2026-12-23")]
    [InlineData("20261223_101500")]
    [InlineData("23.12.2026 10_15")]
    [InlineData("Adobe Scan 23. Dez. 2026")]
    [InlineData("CamScanner 23.12.2026 10.15")]
    [InlineData("Bildschirmfoto 2026-12-23 um 10.15.33")]
    [InlineData("Scanned from a Xerox Multifunction Printer")]
    [InlineData("SKM_C25826122310150")]
    [InlineData("BRW1C4D7012F3A4_000123")]
    [InlineData("a2fdc414-66cd-4f21-8b47-3b719c5b65b9")]
    [InlineData("{A2FDC414-66CD-4F21-8B47-3B719C5B65B9}")]
    [InlineData("d41d8cd98f00b204e9800998ecf8427e")]
    [InlineData("Scan_0001.pdf")]
    [InlineData("12345")]
    [InlineData("")]
    public void What_a_machine_calls_a_file_says_nothing(string name) => Assert.True(TitleReader.IsMeaningless(name));

    [Theory]
    [InlineData("Rechnung Stadtwerke März")]
    [InlineData("Scan Mietvertrag")]
    [InlineData("Mietvertrag 2026-03-14")]
    [InlineData("Rechnung_4711")]
    [InlineData("RE-2026-0815")]
    [InlineData("Dokument Oma")]
    [InlineData("März 2026")]
    [InlineData("Steuer 2025")]
    [InlineData("KFZ")]
    [InlineData("Foto Führerschein")]
    [InlineData("invoice-4711")]
    [InlineData("Telekom_2026_03")]
    public void A_name_somebody_gave_is_never_meaningless(string name) => Assert.False(TitleReader.IsMeaningless(name));

    public static TheoryData<string> Letters => HandwrittenLetters.Names(l => l.Title.Length > 0);

    [Theory]
    [MemberData(nameof(Letters))]
    public void The_title_of_a_letter_set_by_hand_says_what_it_is(string name)
    {
        var letter = HandwrittenLetters.Get(name);
        var type = TypeReader.Read(letter.Input) is { } t ? letter.Input.Types.Single(x => x.Id == t.TypeId).Name : null;
        var title = TitleReader.Read(letter.Input, type, ReferenceReader.Read(letter.Input).InvoiceNumber, DateReader.Read(letter.Input)?.Date)?.Title;

        Assert.NotNull(title);
        Assert.All(letter.Title, word => Assert.Contains(word, title, StringComparison.OrdinalIgnoreCase));
        Assert.InRange(title.Length, 4, TitleReader.MaxLength);
        Assert.DoesNotContain("Mustermann", title);
        Assert.DoesNotContain("Lindenweg", title);
    }

    private static TitleReading? Read(string text, string? type = null, string? number = null, DateTime? date = null, string? mailSubject = null)
        => TitleReader.Read(new RecognitionInput { Text = text, FileName = "Scan_0001", Title = "Scan_0001", Recipients = SyntheticLetters.Household.Profiles, Types = SyntheticLetters.Household.Types, Source = new DocumentSource { Subject = mailSubject } }, type, number, date);

    [Theory]
    [InlineData("Betreff: Preisanpassung zum 01.01.2027\nSehr geehrter Herr Mustermann,", "Preisanpassung zum 01.01.2027")]
    [InlineData("Max Mustermann\nLindenweg 12\n50667 Köln\nIhre Mobilfunkrechnung für März 2026          Seite 1 von 4\nGuten Tag,", "Ihre Mobilfunkrechnung für März 2026")]
    [InlineData("Max Mustermann\nKöln, den 14.03.2026\nEinladung zur Mitgliederversammlung\nLiebe Mitglieder,", "Einladung zur Mitgliederversammlung")]
    [InlineData("RECHNUNG NR. 4711\nSehr geehrte Damen und Herren,", "Rechnung NR. 4711")]
    [InlineData("Bescheid über\nGrundbesitzabgaben 2026\nSehr geehrter Herr Mustermann,", "Bescheid über Grundbesitzabgaben 2026")]
    public void The_subject_line_is_the_title(string text, string expected) => Assert.Equal(expected, Read(text)!.Title);

    [Fact]
    public void A_bare_heading_gets_its_number_or_its_month()
    {
        Assert.Equal("Rechnung 4711", Read("RECHNUNG\nSehr geehrte Damen und Herren,", "Rechnung", "4711", new DateTime(2026, 3, 14))!.Title);
        Assert.Equal("Rechnung März 2026", Read("RECHNUNG\nSehr geehrte Damen und Herren,", "Rechnung", null, new DateTime(2026, 3, 14))!.Title);
        Assert.Equal("Invoice March 2026", Read("Invoice\nDear customer,\nthank you for your order. Please find the details of the invoice below.", "Rechnung", null, new DateTime(2026, 3, 14))!.Title);
        Assert.Equal("Kündigungsbestätigung", Read("Kündigungsbestätigung\nSehr geehrte Damen und Herren,")!.Title);
    }

    [Fact]
    public void Without_a_subject_the_type_makes_the_title()
    {
        var reading = Read("unleserlich", "Kontoauszug", null, new DateTime(2026, 3, 31));
        Assert.Equal(("Kontoauszug März 2026", true), (reading!.Title, reading.Note.Unsure));
        Assert.Null(Read("unleserlich"));
        Assert.Null(Read("unleserlich", "Rechnung"));
    }

    [Fact]
    public void The_subject_of_the_mail_is_better_than_nothing()
    {
        Assert.Equal("Unterlagen zum Hauskauf", Read("unleserlich", "Vertrag", null, new DateTime(2026, 3, 31), "WG: Unterlagen zum Hauskauf")!.Title);
        Assert.Equal("Vertrag März 2026", Read("unleserlich", "Vertrag", null, new DateTime(2026, 3, 31), "Scan 2026-03-31")!.Title);
    }

    [Fact]
    public void Neither_a_name_nor_a_salutation_nor_an_address_is_a_title()
    {
        Assert.Null(Read("Mustermann IT GmbH\nLindenweg 12\n50667 Köln\nTelefon 0221 123456\nSehr geehrter Herr Mustermann,\nwir freuen uns auf Sie."));
        Assert.Equal("Rechnung 4711", Read("Rechnung 4711 Max Mustermann\nSehr geehrter Herr Mustermann,")!.Title);
    }
}
