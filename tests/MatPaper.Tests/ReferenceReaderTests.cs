using MatPaper.Services.Recognition;
using MatPaper.Tests.Support;

namespace MatPaper.Tests;

/// <summary>Invoice number, due date, IBAN and VAT id of the seller (no database).</summary>
public sealed class ReferenceReaderTests
{
    private static ReferenceReading Read(string text, params RecipientProfile[] recipients)
        => ReferenceReader.Read(new RecognitionInput { Text = text, FileName = "Scan_0001", Today = new DateTime(2026, 6, 1), Recipients = recipients, Types = SyntheticLetters.Household.Types });

    public static TheoryData<string> Letters => HandwrittenLetters.Names();

    [Theory]
    [MemberData(nameof(Letters))]
    public void The_references_of_a_letter_set_by_hand_are_found(string name)
    {
        var letter = HandwrittenLetters.Get(name);
        var found = ReferenceReader.Read(letter.Input);
        Assert.Equal((letter.Number, letter.Due, letter.Iban, letter.VatId), (found.InvoiceNumber, found.DueDate?.ToString("yyyy-MM-dd"), found.SellerIban, found.SellerVatId));
    }

    [Theory]
    [InlineData("Rechnungsnummer: RE-2026-0815", "RE-2026-0815")]
    [InlineData("Rechnungs-Nr. 118/2026", "118/2026")]
    [InlineData("Rechnung Nr. 4711 vom 14.03.2026", "4711")]
    [InlineData("Rechnungsnummer 77 1234 5678 9012", "77 1234 5678 9012")]
    [InlineData("Rechnung\nKundennummer Rechnungsnummer Datum\n66726614 698/2025 14.03.2026", "698/2025")]
    [InlineData("Invoice\nInvoice number INV-4711", "INV-4711")]
    [InlineData("Invoice #A-4711", "A-4711")]
    [InlineData("Rechnungsnummer: 26-O147", "26-0147")] // as a scan reads it
    [InlineData("Mahnung zur Rechnung 4711 vom 14.02.2026", "4711")]
    [InlineData("Rechnungskorrektur\nBelegnummer GS-87\nzur Rechnung RE-1441 vom 02.03.2026", "GS-87")]
    public void The_number_of_the_invoice_is_read(string text, string expected) => Assert.Equal(expected, Read(text).InvoiceNumber);

    [Theory]
    [InlineData("Kontoauszug 3/2026\n03.03.2026 Lastschrift Rechnung 4711 -44,95\n05.03.2026 Rechnungsnummer 4712 -12,00")]
    [InlineData("Rechnung für März 2026")]
    [InlineData("Rechnung vom 14.03.2026")]
    [InlineData("Auftragsbestätigung 4711\nEine Rechnung folgt.")]
    [InlineData("Baumarkt Beispiel\nSumme EUR 12,00\nBon-Nr. 2467 Kasse 6\nVielen Dank für Ihren Einkauf")]
    public void Other_numbers_are_not_the_one_of_the_invoice(string text) => Assert.Null(Read(text).InvoiceNumber);

    [Theory]
    [InlineData("Rechnung vom 14.03.2026\nZahlbar bis 28.03.2026", "2026-03-28")]
    [InlineData("Rechnung vom 14.03.2026\nFällig am: 28. März 2026", "2026-03-28")]
    [InlineData("Rechnung vom 14.03.2026\nBitte überweisen Sie den Betrag bis zum 28.03.2026 auf unser Konto.", "2026-03-28")]
    [InlineData("Rechnungsdatum 14.03.2026\nZahlbar innerhalb von 14 Tagen ohne Abzug", "2026-03-28")]
    [InlineData("Invoice date: March 14, 2026\nPayment due within 30 days", "2026-04-13")]
    [InlineData("Rechnung\nZahlbar innerhalb von 14 Tagen ohne Abzug", null)] // from when on?
    [InlineData("Rechnungsdatum 14.03.2026\nBei Zahlung innerhalb von 8 Tagen gewähren wir 2 % Skonto.", null)]
    [InlineData("Rechnungsdatum 14.03.2026\nZahlbar innerhalb von 8 Tagen mit 2 % Skonto oder 30 Tagen netto", "2026-04-13")]
    [InlineData("Rechnungsdatum 14.03.2026\nZahlbar bis 22.03.2026 mit 2 % Skonto, bis 13.04.2026 ohne Abzug", "2026-04-13")]
    [InlineData("Angebot vom 14.03.2026\nDas Angebot ist gültig bis 30.04.2026.", null)]
    public void The_day_to_pay_is_read(string text, string? expected) => Assert.Equal(expected, Read(text).DueDate?.ToString("yyyy-MM-dd"));

    [Fact]
    public void The_account_of_the_seller_is_the_one_with_valid_check_digits()
    {
        Assert.Equal("DE89370400440532013000", Read("Rechnung 4711\nBitte überweisen Sie auf IBAN DE89 3704 0044 0532 0130 00").SellerIban);
        Assert.Null(Read("Rechnung 4711\nBitte überweisen Sie auf IBAN DE88 3704 0044 0532 0130 00").SellerIban);
        Assert.Null(Read("Rechnung 4711\nDer Betrag wird von Ihrem Konto DE89 3704 0044 0532 0130 00 abgebucht.").SellerIban);
    }

    [Fact]
    public void What_belongs_to_the_household_is_never_the_sellers()
    {
        var own = new RecipientProfile { Id = 1, Name = "Firma A GmbH", Names = ["Firma A GmbH"], Ibans = ["DE89 3704 0044 0532 0130 00"], VatIds = ["DE 811 569 869"] };
        const string text = """
            Handel Beispiel GmbH
            Rechnung 4711
            Konto DE89 3704 0044 0532 0130 00
            USt-IdNr. DE811569869
            """;
        Assert.Equal(("DE89370400440532013000", "DE811569869"), (Read(text).SellerIban, Read(text).SellerVatId));
        Assert.Equal((null, null), (Read(text, own).SellerIban, Read(text, own).SellerVatId));
    }

    [Fact]
    public void The_vat_id_of_the_buyer_is_not_the_sellers()
        => Assert.Equal("DE811569869", Read("Handel Beispiel GmbH\nRechnung 4711\nIhre USt-IdNr.: DE136695976\nUnsere USt-IdNr.: DE811569869").SellerVatId);
}
