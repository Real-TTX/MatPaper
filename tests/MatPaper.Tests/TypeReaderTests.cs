using MatPaper.Services;
using MatPaper.Services.Recognition;
using MatPaper.Tests.Support;

namespace MatPaper.Tests;

/// <summary>What kind of paper it is, and the user's own types (no database).</summary>
public sealed class TypeReaderTests
{
    private static readonly IReadOnlyList<NamedCandidate> Types = SyntheticLetters.Household.Types;

    private static TypeReading? ReadWith(IReadOnlyList<NamedCandidate> types, string text, string fileName = "Scan_0001") => TypeReader.Read(new RecognitionInput { Text = text, FileName = fileName, Title = fileName, Types = types });

    private static string? NameWith(IReadOnlyList<NamedCandidate> types, string text, string fileName = "Scan_0001") => ReadWith(types, text, fileName) is { } r ? types.Single(t => t.Id == r.TypeId).Name : null;

    private static string? Read(string text) => NameWith(Types, text);

    private static List<NamedCandidate> With(params NamedCandidate[] own) => [.. Types, .. own];

    public static TheoryData<string> Letters => HandwrittenLetters.Names();

    [Theory]
    [MemberData(nameof(Letters))]
    public void The_type_of_a_letter_set_by_hand_is_found(string name)
    {
        var letter = HandwrittenLetters.Get(name);
        Assert.Equal(letter.Type, TypeReader.Read(letter.Input) is { } r ? Types.Single(t => t.Id == r.TypeId).Name : null);
    }

    // counting words took every one of them for something else
    [Theory]
    [InlineData("1. Mahnung\nRechnung Nr. 4711\nRechnungsdatum 14.02.2026\nRechnungsbetrag 119,00 EUR\nWir bitten um Zahlung der Rechnung.", "Mahnung")]
    [InlineData("Ihre Rechnung März 2026\nVertragsnummer 4711\nVertragskonto 0815\nVertragspartner Max Mustermann\nVertragslaufzeit bis 31.12.2026\nRechnungsbetrag 44,95 EUR", "Rechnung")]
    [InlineData("Kontoauszug 3/2026\n03.03.2026 Rechnung 4711 -44,95\n05.03.2026 Rechnung 4712 -12,00\n07.03.2026 Rechnung 4713 -8,50", "Kontoauszug")]
    [InlineData("Auftragsbestätigung 4711\nIhre Bestellung vom 14.03.2026\nEine Rechnung folgt nach der Lieferung.", "Auftragsbestätigung")]
    [InlineData("Lieferschein Nr. 4711\n1 Stück Regal\nDie Rechnung folgt separat.", "Lieferschein")]
    [InlineData("Zahlungserinnerung zu unserer Rechnung 4711\nunsere Rechnung ist noch offen", "Mahnung")]
    [InlineData("Gebührenbescheid\nRechtsbehelfsbelehrung: Gegen diesen Bescheid können Sie Widerspruch einlegen.", "Bescheid")]
    [InlineData("Kostenvoranschlag\nfür die Erneuerung der Heizung", "Angebot")]
    [InlineData("INVOICE\nInvoice number 4711\nTotal due $1,200.00", "Rechnung")]
    [InlineData("Quotation Q-4711\nWe are pleased to offer you", "Angebot")]
    public void What_the_paper_calls_itself_decides(string text, string expected) => Assert.Equal(expected, Read(text));

    [Theory]
    [InlineData("")]
    [InlineData("Sehr geehrte Damen und Herren,\nbei Fragen zu Ihrer Rechnung oder Ihrem Vertrag sind wir gerne für Sie da.")]
    [InlineData("Kündigungsbestätigung\nSehr geehrter Herr Mustermann,\nIhr Vertrag endet am 09.01.2026. Die letzte Rechnung geht Ihnen gesondert zu.")]
    [InlineData("Einladung zur Mitgliederversammlung\nLiebe Mitglieder,\ndie Rechnung des Vereins liegt aus.")]
    public void A_mention_is_not_enough(string text) => Assert.Null(Read(text));

    [Fact]
    public void Types_are_known_by_their_name_whatever_their_number()
    {
        NamedCandidate[] own = [new(71, "Invoices"), new(72, "Reminder"), new(73, "Bank statement"), new(74, "Eingangsrechnungen Firma")];
        Assert.Equal("Reminder", NameWith(own, "1. Mahnung\nRechnung 4711"));
        Assert.Equal("Bank statement", NameWith(own, "Kontoauszug 3/2026\nAlter Kontostand 100,00"));
        Assert.Equal("Invoices", NameWith(own, "Rechnung Nr. 4711\nRechnungsbetrag 119,00 EUR"));
        Assert.Null(NameWith(own, "Lieferschein Nr. 4711\nDie Rechnung folgt separat."));
    }

    [Fact]
    public void A_type_of_ones_own_is_found_by_its_name()
    {
        var types = With(new(20, "Zeugnis"), new(21, "Stromrechnung"));
        Assert.Equal("Zeugnis", NameWith(types, "Grundschule Musterstadt\nZeugnis\nErika Mustermann, Klasse 3b"));
        Assert.Equal("Stromrechnung", NameWith(types, "Stadtwerke Musterstadt\nIhre Stromrechnung 2025\nRechnungsnummer 4711\nRechnungsbetrag 812,00 EUR"));
        Assert.Equal("Rechnung", NameWith(types, "Rechnung Nr. 4711\nRechnungsbetrag 119,00 EUR"));
    }

    [Fact]
    public void Words_the_user_entered_for_a_type_count()
    {
        var types = With(new(20, "Fahrzeug", "Hauptuntersuchung, TÜV"), new(21, "Arzt", "GOÄ|Liquidation"));
        Assert.Equal("Fahrzeug", NameWith(types, "Prüfstelle Musterstadt\nBericht über die Hauptuntersuchung\nKennzeichen K-MM 4711"));
        Assert.Equal("Arzt", NameWith(types, "Dr. med. Beispiel\nLiquidation\nZiffer 3 GOÄ 20,11"));
        Assert.Equal("Fahrzeug", NameWith(types, "Bitte denken Sie an den nächsten Termin.\nTÜV fällig"));
        Assert.Null(NameWith(types, "Die Hauptversammlung des Vereins")); // whole words

        // a word for the invoices does not make one of the reminder
        types = [new(1, "Rechnung", "Rechnungsnummer"), .. Types.Skip(1)];
        Assert.Equal("Mahnung", NameWith(types, "2. Mahnung\nRechnungsnummer 4711"));
    }

    [Fact]
    public void A_regular_expression_is_one_and_a_broken_one_harms_nobody()
    {
        var types = With(new(20, "Kfz", @"\bK-[A-Z]{2} \d{1,4}\b"), new(21, "Kaputt", "(unclosed"));
        Assert.Equal("Kfz", NameWith(types, "Zulassungsstelle\nKennzeichen K-MM 4711"));
        Assert.Equal("Rechnung", NameWith(types, "Rechnung Nr. 4711\nRechnungsbetrag 119,00 EUR"));
    }

    [Fact]
    public void Little_to_go_by_is_marked_as_unsure()
    {
        Assert.False(ReadWith(Types, "Rechnung Nr. 4711\nRechnungsbetrag 119,00 EUR")!.Note.Unsure);
        var byName = ReadWith(Types, "unleserlich", "Rechnung Stadtwerke März");
        Assert.Equal((ReasonKind.FileName, true), (byName!.Note.Kind, byName.Note.Unsure));
    }

    [Fact]
    public void An_e_invoice_says_what_it_is()
    {
        var types = With(new NamedCandidate(20, "Gutschrift"));
        RecognitionInput EInvoice(string code) => new() { Text = "Mahnung", Types = types, Invoice = new InvoiceData("Stadtwerke Beispiel GmbH", "4711", null, code, null) };
        Assert.Equal((1, RecognitionSource.EInvoice), (TypeReader.Read(EInvoice("CommercialInvoice"))!.TypeId, TypeReader.Read(EInvoice("CommercialInvoice"))!.Note.Source));
        Assert.Equal(20, TypeReader.Read(EInvoice("CreditNote"))!.TypeId);
    }
}
