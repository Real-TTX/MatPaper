using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Recognition;

namespace MatPaper.Tests;

/// <summary>
/// For whom a document is, on invented letters of a household with two companies: the marks, the address field, the names – and the cases in which nothing may
/// be guessed. No database.
/// </summary>
public sealed class RecipientReaderTests
{
    internal static readonly RecipientProfile FirmaA = new()
    {
        Id = 1, Name = "Firma A GmbH", Kind = RecipientKind.Company, Names = ["Firma A GmbH", "Firma A Handel"], Address = ["Lindenweg 12", "50667 Köln"],
        VatIds = ["DE811234567"], TaxNumbers = ["215/5012/3456"], Ibans = ["DE02 1203 0000 0000 2020 51"], CustomerNumbers = ["4711"], Emails = ["rechnung@firma-a.example", "@firma-a.example"],
    };

    internal static readonly RecipientProfile FirmaB = new()
    {
        Id = 2, Name = "Muster Beteiligungen UG (haftungsbeschränkt)", Kind = RecipientKind.Company, Names = ["Muster Beteiligungen UG (haftungsbeschränkt)"],
        Address = ["Hafenstraße 5", "20457 Hamburg"], VatIds = ["DE822345678"], Emails = ["@beteiligungen.example"],
    };

    internal static readonly RecipientProfile Privat = new()
    {
        Id = 3, Name = "Max Mustermann", Kind = RecipientKind.Person, Names = ["Max Mustermann", "Erika Mustermann", "Familie Mustermann"],
        Address = ["Gartenstr. 8", "50996 Köln"], Ibans = ["DE89370400440532013000"], CustomerNumbers = ["88120077"], Emails = ["max@mustermann.example"],
    };

    internal static RecognitionInput Letter(string text, params RecipientProfile[] recipients) => new()
    {
        Text = text, Today = new DateTime(2026, 6, 1), Recipients = recipients.Length > 0 ? recipients : [FirmaA, FirmaB, Privat],
    };

    private static RecipientReading Expect(RecognitionInput input, RecipientProfile recipient, string kind, bool unsure = false, bool isSender = false)
    {
        var reading = RecipientReader.Read(input);
        Assert.NotNull(reading);
        Assert.Equal((recipient.Id, kind, unsure, isSender), (reading.RecipientId, reading.Note.Kind, reading.Note.Unsure, reading.IsSender));
        return reading;
    }

    // ----- letters about a recipient, to somebody else ----------------------------------------------------

    [Fact]
    public void A_tax_assessment_sent_to_the_adviser_was_not_written_by_the_company()
        => Expect(Letter("""
            Finanzamt Köln-Mitte
            Blaubach 7 · 50676 Köln

            Steuerkanzlei Schmidt
            Ringstr. 1
            50667 Köln

            Steuernummer: 215/5012/3456
            Bescheid für 2025 über Körperschaftsteuer
            Firma A GmbH
            Sehr geehrte Damen und Herren,
            festgesetzt werden 1.200,00 EUR.
            """), FirmaA, ReasonKind.Tax, unsure: true);

    [Theory]
    [InlineData("Versicherungsnehmer: Max Mustermann")]
    [InlineData("Patient   Max Mustermann")]
    public void A_name_in_the_reference_block_is_no_letterhead(string reference)
    {
        var reading = RecipientReader.Read(Letter($"""
            Versicherung Nord AG
            Am Markt 1 · 20095 Hamburg

            Frau Sabine Beispiel
            Gartenstr. 8
            50996 Köln

            {reference}
            Leistungsabrechnung
            Sehr geehrte Frau Beispiel,
            anbei die Abrechnung.
            """));
        Assert.True(reading is null or { Note.Unsure: true }, $"{reading}");
    }

    [Fact]
    public void An_invoice_the_company_sends_is_still_its_own()
        => Expect(Letter("""
            Firma A GmbH
            Firma A GmbH · Lindenweg 12 · 50667 Köln

            Bäckerei Krume GmbH
            Backgasse 4
            53111 Bonn

            Rechnung 2026-044
            Sehr geehrte Damen und Herren,
            wir berechnen Ihnen 595,00 EUR.
            Steuernummer: 215/5012/3456
            """), FirmaA, ReasonKind.Sender, isSender: true);

    [Fact]
    public void The_customer_number_of_another_supplier_does_not_overrule_the_name_of_the_buyer()
    {
        RecognitionInput Invoice(string? buyer) => Letter("") with { Invoice = new InvoiceData("Bürobedarf Ost", null, null, null, null) { BuyerName = buyer, BuyerId = "4711" } };
        Assert.Equal(FirmaB.Id, RecipientReader.Read(Invoice(FirmaB.Name))!.RecipientId);
        Assert.Equal(FirmaA.Id, RecipientReader.Read(Invoice(null))!.RecipientId);
    }

    // ----- the address field ------------------------------------------------------------------------------

    [Theory]
    [InlineData("Firma A GmbH")]
    [InlineData("Firma A")]                      // the legal form got lost
    [InlineData("FIRMA A GMBH")]
    [InlineData("Firrna A Gmbl-I")]              // rn for m, l-I for H
    [InlineData("An die Firma A GmbH")]
    public void A_company_is_known_by_name_and_street_in_the_address_field(string name)
    {
        var letter = $"""
            Elektro Huber GmbH · Werkstr. 5 · 50823 Köln
            {name}
            Lindenweg 12
            50667 Köln

            Rechnung 2026-118
            Sehr geehrte Damen und Herren,
            """;
        var reading = Expect(Letter(letter), FirmaA, ReasonKind.Address);
        Assert.Equal(RecognitionSource.Marks, reading.Note.Source);
    }

    [Theory]
    [InlineData("Herrn\nMax Mustermann")]
    [InlineData("Mustermann, Max")]
    [InlineData("Herr Max A. Mustermann")]
    [InlineData("Familie\nMax und Erika Mustermann")]
    [InlineData("Max Musterrnann")]               // the text recognition again
    public void A_person_is_known_however_the_name_is_written(string name)
        => Expect(Letter($"Stadtwerke Köln GmbH\nParkgürtel 24\n50823 Köln\nTelefon 0221 1780\n\n{name}\nGartenstraße 8\n50996 Köln\n\nIhr Abschlag\n"), Privat, ReasonKind.Address);

    [Theory]
    [InlineData("Moritz Mustermann")]
    [InlineData("Max Musterfrau")]
    [InlineData("Max Mustermann GmbH")]          // a company of that name is not the person
    [InlineData("Firma B GmbH")]
    [InlineData("Firma AB GmbH")]
    [InlineData("Muster Immobilien UG")]
    public void A_similar_name_is_somebody_else(string name)
        => Assert.Null(RecipientReader.Read(Letter($"Elektro Huber GmbH · Werkstr. 5 · 50823 Köln\n{name}\nAm Markt 3\n50667 Köln\n\nRechnung\n")));

    [Fact]
    public void The_company_goes_before_the_person_it_is_addressed_to()
        => Expect(Letter("Elektro Huber GmbH · Werkstr. 5 · 50823 Köln\nFirma A GmbH\nHerrn Max Mustermann\nLindenweg 12\n50667 Köln\n\nAngebot\n"), FirmaA, ReasonKind.Address);

    [Fact]
    public void Who_stands_before_c_o_is_meant_and_who_only_stands_behind_it_is_a_guess()
    {
        Expect(Letter("Amt · Am Platz 1 · 50667 Köln\nMax Mustermann\nc/o Firma A GmbH\nLindenweg 12\n50667 Köln\n\nBescheid\n"), Privat, ReasonKind.Name);
        Expect(Letter("Amt · Am Platz 1 · 50667 Köln\nBeate Beispiel\nc/o Firma A GmbH\nLindenweg 12\n50667 Köln\n\nBescheid\n"), FirmaA, ReasonKind.Address, unsure: true);
    }

    [Fact]
    public void An_employer_that_is_no_recipient_two_companies_and_a_strange_house_stay_open()
    {
        Assert.Null(RecipientReader.Read(Letter("Bank · Am Platz 1 · 50667 Köln\nFremde Werke AG\nHerrn Max Mustermann\nIndustriestr. 1\n51063 Köln\n\nVertrag\n")));
        Assert.Null(RecipientReader.Read(Letter("Bank · Am Platz 1 · 50667 Köln\nFirma A GmbH\nMuster Beteiligungen UG\nLindenweg 12\n50667 Köln\n\nVertrag\n")));
        Assert.Null(RecipientReader.Read(Letter("Bank · Am Platz 1 · 50667 Köln\nMax Mustermann\nLindenweg 12\n50667 Köln\n\nVertrag\n")));
    }

    [Fact]
    public void The_address_field_of_the_page_goes_before_the_order_of_the_text()
    {
        // two columns read as one: only the place on the page tells the field from the letterhead
        var input = Letter("Muster Beteiligungen UG\nHafenstraße 5\n20457 Hamburg\nFirma A GmbH\nLindenweg 12\n50667 Köln\nDarlehensvertrag\n") with
        {
            AddressBlock = "Firma A GmbH\nLindenweg 12\n50667 Köln",
        };
        Expect(input, FirmaA, ReasonKind.Address);
    }

    [Fact]
    public void The_invoice_address_is_meant_not_the_one_of_the_delivery()
        => Expect(Letter("Versandhaus Beispiel GmbH\nLieferanschrift:\nMax Mustermann\nGartenstr. 8\n50996 Köln\n\nRechnungsanschrift:\nFirma A GmbH\nLindenweg 12\n50667 Köln\n\nRechnung\n"), FirmaA, ReasonKind.Address);

    // ----- the marks --------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Ihre USt-IdNr.: DE 811 234 567", ReasonKind.Vat)]
    [InlineData("USt-IdNr. des Leistungsempfängers DE8l1234S67", ReasonKind.Vat)]
    [InlineData("Steuernummer 215 / 5012 / 3456", ReasonKind.Tax)]
    [InlineData("Kundennummer: 4711", ReasonKind.CustomerNumber)]
    [InlineData("Wir buchen den Betrag von Ihrem Konto DE02 1203 0000 0000 2020 51 ab.", ReasonKind.Iban)]
    [InlineData("Diese Nachricht ging an rechnung@firma-a.example", ReasonKind.Mail)]
    public void A_mark_tells_the_recipient_without_an_address(string line, string kind)
        => Expect(Letter($"Cloudspeicher Beispiel\nRechnung Mai\n{line}\nSumme 12,00 EUR\n"), FirmaA, kind);

    [Fact]
    public void A_short_customer_number_counts_only_next_to_its_label()
        => Assert.Null(RecipientReader.Read(Letter("Werkstatt Beispiel\nArtikel 4711 Bremsbelag\nSumme 89,00 EUR\n")));

    [Fact]
    public void An_invoice_to_the_company_taken_from_the_private_account_is_the_companys()
        => Expect(Letter("Telefon AG · Postfach 1 · 53105 Bonn\nFirma A GmbH\nLindenweg 12\n50667 Köln\n\nRechnung\nWir buchen von Ihrem Konto DE89 3704 0044 0532 0130 00 ab.\n"),
            FirmaA, ReasonKind.Address, unsure: true);

    [Fact]
    public void Marks_of_two_recipients_without_an_address_say_nothing()
        => Assert.Null(RecipientReader.Read(Letter("Buchungsliste\nIhre USt-IdNr. DE811234567\nIhre USt-IdNr. DE822345678\n")));

    // ----- mail -------------------------------------------------------------------------------------------

    [Fact]
    public void The_address_the_mail_went_to_tells_and_an_exact_one_goes_before_a_domain()
    {
        var input = Letter("Ihre Rechnung im Anhang.") with { Source = new DocumentSource("billing@cloud.example", "Buchhaltung <rechnung@firma-a.example>, info@beteiligungen.example", "Rechnung", null, null) };
        Expect(input, FirmaA, ReasonKind.Mail);
        Expect(input with { Source = input.Source with { To = "office@beteiligungen.example" } }, FirmaB, ReasonKind.Mail);
    }

    [Fact]
    public void A_mail_the_recipient_forwarded_to_the_archive_says_nothing_by_its_address()
    {
        var input = Letter("Ihre Rechnung im Anhang.") with { Source = new DocumentSource("max@mustermann.example", "scan@firma-a.example", "Fwd: Rechnung", null, null) };
        Assert.Null(RecipientReader.Read(input));
    }

    // ----- the recipient as the sender --------------------------------------------------------------------

    [Fact]
    public void An_own_invoice_is_known_by_the_marks_in_the_imprint_and_somebody_else_in_the_address_field()
    {
        const string invoice = """
            Firma A GmbH · Lindenweg 12 · 50667 Köln
            Beispiel Bau GmbH
            Am Kran 7
            51063 Köln

            Rechnung 2026-031
            Sehr geehrte Damen und Herren,
            wir berechnen Ihnen die Montage.
            Gesamtbetrag 1.190,00 EUR
            Bitte überweisen Sie auf DE02 1203 0000 0000 2020 51.
            Firma A GmbH · Amtsgericht Köln HRB 1234 · USt-IdNr. DE811234567
            """;
        Expect(Letter(invoice), FirmaA, ReasonKind.Sender, isSender: true);

        // an invoice to another EU country names both VAT ids
        Expect(Letter(invoice.Replace("Rechnung 2026-031", "Rechnung 2026-031\nIhre USt-IdNr.: ATU12345678")), FirmaA, ReasonKind.Sender, isSender: true);
    }

    [Fact]
    public void A_private_letter_is_known_by_the_name_on_top()
    {
        var reading = Expect(Letter("Max Mustermann\nGartenstr. 8 · 50996 Köln\n\nHausverwaltung Beispiel\nAm Turm 2\n50667 Köln\n\nKündigung der Garage\nSehr geehrte Damen und Herren,\n"),
            Privat, ReasonKind.Sender, isSender: true);
        Assert.Equal(RecognitionSource.Text, reading.Note.Source);
    }

    [Fact]
    public void A_letter_of_one_company_to_the_other_is_for_the_other()
        => Expect(Letter("Firma A GmbH · Lindenweg 12 · 50667 Köln\nMuster Beteiligungen UG\nHafenstraße 5\n20457 Hamburg\n\nRechnung\nFirma A GmbH · HRB 1234 · USt-IdNr. DE811234567\n"),
            FirmaB, ReasonKind.Address);

    // ----- only the name ----------------------------------------------------------------------------------

    [Fact]
    public void A_name_deep_in_the_text_is_a_guess_and_none_when_the_address_field_names_somebody_else()
    {
        var body = string.Concat(Enumerable.Range(1, 16).Select(i => $"Position {i} der Liste mit Beschreibung\n"));
        Expect(Letter($"Teilnahmebestätigung\n{body}Hiermit bestätigen wir, dass Max Mustermann teilgenommen hat.\n{body}"), Privat, ReasonKind.Name, unsure: true);
        Assert.Null(RecipientReader.Read(Letter($"Verein · Am Platz 1 · 50667 Köln\nBeate Beispiel\nAm Turm 2\n50667 Köln\n\nTeilnehmerliste\n{body}Max Mustermann\n{body}")));
    }

    [Fact]
    public void A_company_of_one_common_word_needs_its_legal_form()
    {
        var muster = new RecipientProfile { Id = 9, Name = "Muster GmbH", Kind = RecipientKind.Company, Names = ["Muster GmbH"] };
        Assert.Null(RecipientReader.Read(Letter("Behörde\nDies ist ein Muster.\n", muster)));
        Assert.Equal(9, RecipientReader.Read(Letter("Behörde\nMuster GmbH\nBescheid\n", muster))?.RecipientId);
    }

    // ----- the e-invoice ----------------------------------------------------------------------------------

    private static InvoiceData Invoice(string seller, string buyer) => new(seller, "2026-9", new DateTime(2026, 5, 2), "Invoice", "EUR") { BuyerName = buyer };

    [Fact]
    public void The_buyer_of_an_e_invoice_is_the_recipient_and_an_own_seller_makes_it_an_outgoing_one()
    {
        // the text names the private person, the invoice the company: the invoice is right
        var input = Letter("Ansprechpartner: Max Mustermann\nGartenstr. 8\n50996 Köln\n") with { Invoice = Invoice("Elektro Huber GmbH", "Firma A") };
        Assert.Equal(RecognitionSource.EInvoice, Expect(input, FirmaA, ReasonKind.Buyer).Note.Source);

        Expect(input with { Invoice = Invoice("Elektro Huber GmbH", "Buchhaltung") with { BuyerVatId = "DE 822 345 678" } }, FirmaB, ReasonKind.Buyer);
        Expect(input with { Invoice = Invoice("Firma A GmbH", "Beispiel Bau GmbH") }, FirmaA, ReasonKind.Sender, isSender: true);
        Expect(input with { Invoice = Invoice("Firma A GmbH", "Muster Beteiligungen UG") }, FirmaB, ReasonKind.Buyer);
    }

    [Fact]
    public void An_unknown_buyer_is_not_replaced_by_a_name_in_the_text()
        => Assert.Null(RecipientReader.Read(Letter("Elektro Huber\nBauleiter: Max Mustermann\n") with { Invoice = Invoice("Elektro Huber GmbH", "Beispiel Bau GmbH") }));
}
