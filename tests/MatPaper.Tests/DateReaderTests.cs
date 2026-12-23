using MatPaper.Services;
using MatPaper.Services.Recognition;
using MatPaper.Tests.Support;

namespace MatPaper.Tests;

/// <summary>Which of the dates in a letter is the date of the letter (no database).</summary>
public sealed class DateReaderTests
{
    private static readonly DateTime Today = new(2026, 12, 23);

    private static RecognitionInput Input(string text, string fileName = "Scan_0001") => new() { Text = text, FileName = fileName, Title = fileName, Today = Today };

    private static string? Read(string text) => DateReader.Read(Input(text))?.Date.ToString("yyyy-MM-dd");

    public static TheoryData<string> Letters => HandwrittenLetters.Names();

    [Theory]
    [MemberData(nameof(Letters))]
    public void The_date_of_a_letter_set_by_hand_is_found(string name)
    {
        var letter = HandwrittenLetters.Get(name);
        Assert.Equal(letter.Date, DateReader.Read(letter.Input)?.Date.ToString("yyyy-MM-dd"));
    }

    [Theory]
    [InlineData("Invoice\nBill to: Firma A GmbH, Lindenweg 12, DE 50667 Köln\nInvoice date: 03/04/2026\nThe total amount is due", "2026-04-03", true)]
    [InlineData("Invoice\nInvoice date: 03/04/2026\nPlease pay the total of $ 40.00", "2026-03-04", true)]
    [InlineData("Invoice\nAustin, TX 78701\nInvoice date: 03/04/2026\nDue date: 03/18/2026\nPlease pay the total", "2026-03-04", false)]
    [InlineData("Rechnung\nRechnungsdatum: 03/04/2026\nBitte zahlen Sie den Betrag", "2026-04-03", false)]
    public void A_day_that_can_be_read_either_way_is_a_guess(string text, string expected, bool unsure)
    {
        var reading = DateReader.Read(Input(text))!;
        Assert.Equal((expected, unsure), (reading.Date.ToString("yyyy-MM-dd"), reading.Note.Unsure));
    }

    // the letters the first date of which is another one
    [Theory]
    [InlineData("Patient geb. 14.05.1992\nRechnung\nRechnungsdatum 03.07.2026", "2026-07-03")]
    [InlineData("Leistungszeitraum 01.05.2026 - 31.05.2026\nRechnungsdatum 05.06.2026", "2026-06-05")]
    [InlineData("Rechnung 4711\nZahlbar bis 17.07.2026\nDatum 03.07.2026", "2026-07-03")]
    [InlineData("Versicherungsbeginn 01.01.2020\nVersicherungsschein\nKöln, 12.03.2026", "2026-03-12")]
    [InlineData("Ihr Schreiben vom 02.03.2026\nUnser Zeichen 4711\nDatum 14.03.2026", "2026-03-14")]
    [InlineData("Lieferdatum: 10.03.2026\nBestelldatum: 08.03.2026\nRechnungsdatum: 14.03.2026", "2026-03-14")]
    [InlineData("Form.-Nr. 005231 Stand 11.2024\nDatum 14.03.2026", "2026-03-14")]
    [InlineData("Rechnungsdatum Fällig am\n14.03.2026 28.03.2026", "2026-03-14")]
    [InlineData("Fällig am 28.03.2026\nRechnung vom 14.03.2026", "2026-03-14")]
    [InlineData("Invoice\nDue date: March 28, 2026\nInvoice date: March 14, 2026", "2026-03-14")]
    public void The_label_tells_which_date_it_is(string text, string expected) => Assert.Equal(expected, Read(text));

    [Theory]
    [InlineData("14.03.2026")]
    [InlineData("14.3.26")]
    [InlineData("14. 03. 2026")]
    [InlineData("14. März 2026")]
    [InlineData("14. Mrz. 2026")]
    [InlineData("14 March 2026")]
    [InlineData("14th March 2026")]
    [InlineData("March 14, 2026")]
    [InlineData("2026-03-14")]
    [InlineData("14/03/2026")]
    [InlineData("14-Mar-2026")]
    [InlineData("l4.O3.2026")]
    [InlineData("14. Marz 2026")]
    public void Every_way_to_write_a_day_is_read(string printed) => Assert.Equal("2026-03-14", Read($"Datum: {printed}"));

    [Theory]
    [InlineData("Angebotsdatum 28. Jul. 2026", "2026-07-28")] // the "s" in front is no 5
    [InlineData("Datum: 30. September 2026", "2026-09-30")]
    [InlineData("Köln, den 14. März 2026", "2026-03-14")]
    [InlineData("Invoice\nIssued 10 August 2026", "2026-08-10")]
    public void A_day_is_read_as_it_is_printed(string text, string expected) => Assert.Equal(expected, Read(text));

    [Theory]
    [InlineData("")]
    [InlineData("Rechnung für März 2026")] // a month is no day
    [InlineData("Rechnung\nZahlbar bis 28.03.2026")]
    [InlineData("Patient geb. 14.05.1992")]
    [InlineData("Datum: 31.02.2026")]
    [InlineData("Datum: 14.03.2099")]
    public void Without_a_date_of_its_own_a_letter_gets_none(string text) => Assert.Null(Read(text));

    [Fact]
    public void A_date_after_tomorrow_is_not_the_date_of_a_letter_that_is_here()
    {
        Assert.Equal("2026-12-24", Read("Datum: 24.12.2026"));
        Assert.Null(Read("Datum: 25.12.2026"));
    }

    [Fact]
    public void A_bank_statement_without_a_date_is_from_the_end_of_its_period()
        => Assert.Equal("2026-03-31", Read("Sparkasse Musterstadt\nKontoauszug 3/2026\nZeitraum 01.03.2026 - 31.03.2026\n03.03.2026 Lastschrift Rechnung 4711 -44,95\n05.03.2026 Gehalt 2.100,00"));

    [Fact]
    public void A_reminder_is_not_from_the_day_of_the_invoice_it_is_about()
        => Assert.Equal("2026-03-30", Read("2. Mahnung\nKöln, 30.03.2026\nRechnungsnummer 4711\nRechnungsdatum 14.02.2026\nRechnungsbetrag 119,00 EUR"));

    [Fact]
    public void Only_a_delivery_date_stands_in_but_is_not_certain()
    {
        var reading = DateReader.Read(Input("Rechnung Nr. 4711\nLeistungsdatum: 10.03.2026\nRechnungsbetrag 119,00 EUR"));
        Assert.Equal(new DateTime(2026, 3, 10), reading!.Date);
        Assert.True(reading.Note.Unsure);
    }

    [Fact]
    public void The_note_says_where_the_date_was_read()
    {
        var labelled = DateReader.Read(Input("Rechnung\nRechnungsdatum: 14.03.2026"))!.Note;
        Assert.Equal((RecognitionSource.Text, ReasonKind.Label, "Rechnungsdatum: 14.03.2026", false), (labelled.Source, labelled.Kind, labelled.Value, labelled.Unsure));

        var town = DateReader.Read(Input("Köln, den 14. März 2026\nSehr geehrter Herr Mustermann,"))!.Note;
        Assert.Equal((ReasonKind.Position, "Köln, den 14. März 2026"), (town.Kind, town.Value));
    }

    [Fact]
    public void A_name_somebody_gave_the_file_and_the_mail_are_the_last_resort()
    {
        var named = DateReader.Read(Input("Mietvertrag", "Mietvertrag 2026-03-14"));
        Assert.Equal(new DateTime(2026, 3, 14), named!.Date);
        Assert.Equal((ReasonKind.FileName, true), (named.Note.Kind, named.Note.Unsure));

        // the scanner writes when the paper was scanned
        Assert.Null(DateReader.Read(Input("Mietvertrag", "Scan 2026-12-23 10-15")));

        var mail = DateReader.Read(Input("Mietvertrag") with { Source = new DocumentSource { DateUtc = new DateTime(2026, 3, 20, 9, 30, 0, DateTimeKind.Utc) } });
        Assert.Equal(new DateTime(2026, 3, 20), mail!.Date);
        Assert.Equal((ReasonKind.Mail, true), (mail.Note.Kind, mail.Note.Unsure));

        Assert.Equal("2026-01-07", DateReader.Read(Input("Datum 07.01.2026", "Mietvertrag 2026-03-14"))!.Date.ToString("yyyy-MM-dd"));
    }
}
