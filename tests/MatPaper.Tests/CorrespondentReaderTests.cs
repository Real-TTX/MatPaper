using MatPaper.Services;
using MatPaper.Services.Recognition;

namespace MatPaper.Tests;

/// <summary>
/// Who a document is from, on invented letters: names, keywords and contact data by where they stand, the recipient's own names and marks taken out, and the
/// cases in which nobody may be named. No database.
/// </summary>
public sealed class CorrespondentReaderTests
{
    private static readonly RecipientProfile FirmaA = RecipientReaderTests.FirmaA;

    private static CorrespondentReading? Read(string text, params NamedCandidate[] correspondents) => Read(new RecognitionInput(), text, correspondents);

    private static CorrespondentReading? Read(RecognitionInput input, string text, params NamedCandidate[] correspondents)
    {
        input = input with { Text = text, Correspondents = correspondents, Recipients = [FirmaA, RecipientReaderTests.FirmaB, RecipientReaderTests.Privat] };
        return CorrespondentReader.Read(input, RecipientReader.Read(input));
    }

    private const string Address = "Firma A GmbH\nLindenweg 12\n50667 Köln\n\n";

    // ----- names ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Zahlungsart: PayPal")]
    [InlineData("Zahlungsart     PayPal")]
    [InlineData("Bezahlt mit PayPal")]
    [InlineData("Krankenkasse: PayPal")]
    public void Whom_a_bill_was_paid_through_did_not_write_it(string line)
        => Assert.Null(Read($"Fahrradladen Speiche\n{Address}Rechnungsnummer: 88\n{line}\nVersandart: DHL Paket\nRechnung\n", new NamedCandidate(1, "PayPal"), new NamedCandidate(2, "DHL")));

    [Fact]
    public void The_insurer_stays_the_sender_of_a_letter_about_its_customer()
        => Assert.Equal(1, Read("""
            Versicherung Nord AG
            Am Markt 1 · 20095 Hamburg

            Frau Sabine Beispiel
            Gartenstr. 8
            50996 Köln

            Versicherungsnehmer: Max Mustermann
            Leistungsabrechnung
            Sehr geehrte Frau Beispiel,
            """, new NamedCandidate(1, "Versicherung Nord"))!.CorrespondentId);

    [Theory]
    [InlineData("OBI", "Immobilien Beispiel GmbH")]
    [InlineData("ING", "Ihre Zahlungsbedingungen")]
    [InlineData("E.ON", "Telefon und Internet")]
    [InlineData("Rhein", "Rheinenergie AG")]
    [InlineData("Otto", "Ottobrunner Werkstätten")]
    public void A_name_is_no_part_of_another_word(string name, string line)
        => Assert.Null(Read($"{line}\n{Address}Rechnung\n", new NamedCandidate(1, name)));

    [Theory]
    [InlineData("Stadtwerke Köln GmbH", "Stadtwerke Köln")]
    [InlineData("Stadtwerke Köln", "STADTWERKE KOELN GmbH")]
    [InlineData("Stadtwerke Köln GmbH", "Stadtwcrke Köln GrnbH")]
    [InlineData("Rechtsanwälte Beispiel & Partner", "Rechtsanwälte Beispiel und Partner")]
    [InlineData("OBI", "OBI Markt Köln")]
    public void A_name_in_the_letterhead_is_found_with_another_legal_form_and_misread_letters(string name, string line)
    {
        var reading = Read($"{line}\nParkgürtel 24 · 50823 Köln\n{Address}Rechnung\n", new NamedCandidate(1, name), new NamedCandidate(2, "Elektro Huber"));
        Assert.Equal((1L, ReasonKind.Name, RecognitionSource.Text, false), (reading!.CorrespondentId!.Value, reading.Note.Kind, reading.Note.Source, reading.Note.Unsure));
    }

    [Theory]
    [InlineData("1&1", "1&1 Telecom GmbH")]
    [InlineData("Vodafone", "Vodafone West GmbH")]
    public void The_name_of_the_house_is_a_guess_for_one_of_its_companies(string name, string line)
        => Assert.True(Read($"{line}\n{Address}Rechnung\n", new NamedCandidate(1, name)) is { CorrespondentId: 1, Note.Unsure: true });

    [Fact]
    public void Similar_names_are_told_apart()
    {
        var both = new[] { new NamedCandidate(1, "Müller Bau GmbH"), new NamedCandidate(2, "Möller Bau GmbH"), new NamedCandidate(3, "Stadtwerke Köln"), new NamedCandidate(4, "Stadtwerke Köln Netz GmbH") };
        Assert.Equal(2, Read($"Möller Bau GmbH\n{Address}Angebot\n", both)!.CorrespondentId);
        Assert.Equal(4, Read($"Stadtwerke Köln Netz GmbH\n{Address}Bescheid\n", both)!.CorrespondentId);
        Assert.Equal(3, Read($"Stadtwerke Köln GmbH\n{Address}Bescheid\n", both)!.CorrespondentId);
    }

    [Fact]
    public void The_bank_of_the_sender_is_not_the_sender()
    {
        var known = new[] { new NamedCandidate(1, "Sparkasse Köln"), new NamedCandidate(2, "Dachdecker Beispiel") };
        const string foot = "Dachdecker Beispiel GmbH · Bankverbindung: Sparkasse Köln · IBAN DE12 3705 0198 0000 0000 00\n";
        Assert.Equal(2, Read($"Rechnung 12\n{Address}Dacharbeiten\n{foot}", known)!.CorrespondentId);
        Assert.Null(Read($"Rechnung 12\n{Address}Dacharbeiten\nBankverbindung\nSparkasse Köln\nIBAN DE12 3705 0198 0000 0000 00\n", known[0]));

        // on its own statement the bank stands in the letterhead
        Assert.Equal(1, Read($"Sparkasse Köln\nHahnenstr. 57 · 50667 Köln\n{Address}Kontoauszug 5/2026\n", known)!.CorrespondentId);
    }

    [Fact]
    public void The_sender_on_top_goes_before_somebody_mentioned_in_the_text()
    {
        var body = string.Concat(Enumerable.Range(1, 14).Select(i => $"Zeile {i} mit Beschreibung\n"));
        var known = new[] { new NamedCandidate(1, "Elektro Huber"), new NamedCandidate(2, "Vodafone") };
        Assert.Equal(1, Read($"Elektro Huber GmbH\nWerkstr. 5 · 50823 Köln\n{Address}{body}Verlegung für den Anschluss von Vodafone.\n{body}", known)!.CorrespondentId);
        Assert.True(Read($"Telefon und Internet\n{Address}{body}Ihr Vertrag mit Vodafone.\n{body}", known)!.Note.Unsure);
    }

    [Fact]
    public void Two_that_are_equally_likely_are_none_but_one_entered_twice_is_the_first()
    {
        Assert.Null(Read($"Autohaus Nord · Autohaus Süd\n{Address}Rechnung\n", new NamedCandidate(1, "Autohaus Nord"), new NamedCandidate(2, "Autohaus Süd")));
        var doubled = Read($"Stadtwerke Köln\n{Address}Rechnung\n", new NamedCandidate(7, "Stadtwerke Köln GmbH"), new NamedCandidate(8, "Stadtwerke Köln"));
        Assert.Equal((7L, true), (doubled!.CorrespondentId!.Value, doubled.Note.Unsure));
    }

    [Fact]
    public void An_ordinary_word_is_a_name_only_as_a_letterhead()
    {
        var phone = new NamedCandidate(1, "Telefon");
        Assert.Null(Read($"Elektro Huber GmbH\nTelefon 0221 12345\n{Address}Rechnung\n", phone));
        Assert.Null(Read($"Vertrag über Telefon und Strom\n{Address}", phone, new NamedCandidate(2, "Strom")));
    }

    // ----- the own side -----------------------------------------------------------------------------------

    [Fact]
    public void An_own_name_or_mark_is_never_the_sender()
    {
        var own = new NamedCandidate(1, "Firma A GmbH", Pattern: "Firma A, Lindenweg 12", Email: "rechnung@firma-a.example");
        const string letter = "Elektro Huber GmbH\nWerkstr. 5\n50823 Köln\nTel. 0221 5550\n\nFirma A GmbH\nLindenweg 12\n50667 Köln\n\nRechnung an rechnung@firma-a.example\n";
        Assert.Null(Read(letter, own));
        Assert.Equal(2, Read(letter, own, new NamedCandidate(2, "Elektro Huber"))!.CorrespondentId);
    }

    [Fact]
    public void One_own_company_may_be_the_sender_of_a_letter_to_the_other()
    {
        var known = new[] { new NamedCandidate(1, "Firma A GmbH"), new NamedCandidate(2, "Muster Beteiligungen UG") };
        Assert.Equal(1, Read("Firma A GmbH · Lindenweg 12 · 50667 Köln\nMuster Beteiligungen UG\nHafenstraße 5\n20457 Hamburg\n\nRechnung\n", known)!.CorrespondentId);
    }

    [Fact]
    public void Of_a_letter_the_recipient_wrote_it_is_who_the_address_field_names()
    {
        const string invoice = "Firma A GmbH · Lindenweg 12 · 50667 Köln\nBeispiel Bau GmbH\nAm Kran 7\n51063 Köln\n\nRechnung 2026-031\nMaterial von Elektro Huber\nFirma A GmbH · HRB 1234 · USt-IdNr. DE811234567\n";
        var reading = Read(invoice, new NamedCandidate(1, "Elektro Huber"), new NamedCandidate(2, "Beispiel Bau"), new NamedCandidate(3, "Firma A"));
        Assert.Equal((2L, ReasonKind.Sender), (reading!.CorrespondentId!.Value, reading.Note.Kind));
        Assert.Null(Read(invoice, new NamedCandidate(1, "Elektro Huber"), new NamedCandidate(3, "Firma A")));
    }

    // ----- keywords and contact data ----------------------------------------------------------------------

    [Theory]
    [InlineData("DB", "Handbuch und Angebot", false)]
    [InlineData("DB", "Ihre Reise mit der DB", true)]
    [InlineData("E.ON", "Telefon", false)]
    [InlineData("Magenta, T-Mobile", "Ihr T-Mobile Vertrag", true)]
    [InlineData("Stadtwerk", "Ihre Stadtwerke", true)]
    [InlineData("Kundendienst Süd", "Kundendienst  Süd", true)]
    [InlineData("Muster(haus|bau) (GmbH|AG)", "Musterbau AG", true)]
    [InlineData(@"kd-?nr\.? \d{3,5}", "Kd-Nr. 4488", true)]
    [InlineData("tele(kom|fonica", "Telekom", false)]
    [InlineData("300 445 566", "Vertragskonto 300445566", true)]
    [InlineData("x", "Extra", false)]
    public void A_plain_keyword_is_a_word_of_its_own_and_a_pattern_stays_one(string pattern, string line, bool found)
    {
        var reading = Read($"{line}\n{Address}Rechnung\n", new NamedCandidate(1, "Ganz anders", pattern));
        Assert.Equal(found, reading is { CorrespondentId: 1, Note: { Source: RecognitionSource.Marks, Kind: ReasonKind.Keyword, Unsure: false } });
    }

    [Fact]
    public void A_keyword_somebody_entered_goes_before_a_name_but_not_as_one_booking_of_a_statement()
    {
        var telco = new NamedCandidate(1, "Fernsprech Deutschland", "TELEKOM");
        Assert.Equal(1, Read($"Kundenzentrum West\nTelekom Festnetz\n{Address}Rechnung\n", telco, new NamedCandidate(2, "Kundenzentrum West"))!.CorrespondentId);

        var bookings = string.Concat(Enumerable.Range(1, 14).Select(i => $"0{i % 9 + 1}.05. Buchung {i} -10,00\n"));
        var statement = Read($"Sparkasse Köln\nKontoauszug 5/2026\n{Address}{bookings}12.05. TELEKOM -44,95\n{bookings}", telco, new NamedCandidate(2, "Sparkasse Köln"));
        Assert.Equal(2, statement!.CorrespondentId);
    }

    [Fact]
    public void Mail_address_telephone_and_web_address_tell_the_sender()
    {
        var known = new[]
        {
            new NamedCandidate(1, "Praxis Dr. Beispiel", Phone: "+49 221 7788990"), new NamedCandidate(2, "Malermeister Muster", Email: "info@maler-muster.example"),
            new NamedCandidate(3, "Stadtwerke Köln GmbH"),
        };
        Assert.Equal(1, Read($"Liquidation\nTel. (0221) 77 88 99-0\n{Address}", known)!.CorrespondentId);
        Assert.Equal(2, Read($"Rechnung\nbuero@maler-muster.example\n{Address}", known)!.CorrespondentId);
        Assert.Equal(3, Read($"Abschlag\nwww.stadtwerke-koeln.example\n{Address}", known)!.CorrespondentId);

        var mailed = new RecognitionInput { Source = new DocumentSource("\"Maler Muster\" <rechnung@maler-muster.example>", null, "Ihre Rechnung", null, null) };
        var reading = Read(mailed, "Anbei die Rechnung.", known);
        Assert.Equal((2L, ReasonKind.Mail, false), (reading!.CorrespondentId!.Value, reading.Note.Kind, reading.Note.Unsure));
    }

    // ----- the e-invoice ----------------------------------------------------------------------------------

    private static RecognitionInput Invoice(string seller, string buyer, string? vatId = null) => new()
    {
        Invoice = new InvoiceData(seller, "2026-9", new DateTime(2026, 5, 2), "Invoice", "EUR") { BuyerName = buyer, SellerVatId = vatId },
    };

    [Fact]
    public void The_seller_of_an_e_invoice_is_found_by_name_or_keyword_and_offered_when_unknown()
    {
        var known = new[] { new NamedCandidate(1, "OBI"), new NamedCandidate(2, "Vodafone"), new NamedCandidate(3, "Netzbetrieb", "DE899999999"), new NamedCandidate(4, "Stadtwerke Köln") };
        Assert.Equal((null, "Immobilien Müller GmbH"), Of("Immobilien Müller GmbH"));
        Assert.Equal((2L, null), Of("Vodafone GmbH"));
        Assert.Equal((3L, null), Of("Kabel Beispiel AG", "DE899999999"));

        var alike = Read(Invoice("Stadtwerke Köln Vertrieb GmbH", "Firma A GmbH"), string.Empty, known)!;
        Assert.Equal((4L, "Stadtwerke Köln Vertrieb GmbH", true), (alike.CorrespondentId!.Value, alike.NewName, alike.Note.Unsure));

        (long?, string?) Of(string seller, string? vatId = null)
        {
            var reading = Read(Invoice(seller, "Firma A GmbH", vatId), string.Empty, known)!;
            Assert.False(reading.Note.Unsure);
            return (reading.CorrespondentId, reading.NewName);
        }
    }

    [Fact]
    public void Of_an_outgoing_e_invoice_it_is_the_buyer_and_an_own_side_is_never_offered()
    {
        var reading = Read(Invoice("Firma A GmbH", "Beispiel Bau GmbH"), string.Empty)!;
        Assert.Equal((null, "Beispiel Bau GmbH", ReasonKind.Buyer), (reading.CorrespondentId, reading.NewName, reading.Note.Kind));

        // self-billed: both names are the own one
        Assert.Null(Read(Invoice("Firma A GmbH", "Firma A GmbH"), string.Empty));
    }
}
