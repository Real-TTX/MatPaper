using MatPaper.Services;

namespace MatPaper.Tests;

/// <summary>
/// The learning of the inbox (no database): a new letter gets the correspondent of the earlier letters it resembles that the user
/// took over - and none when no earlier correspondent clearly fits. The letters are invented, built like real ones: a letterhead,
/// the recipient (the same person in all of them, with the same IBAN on every direct debit), a body that changes from month to
/// month, and a footer.
/// </summary>
public sealed class LearnedSuggestionTests
{
    private const string Recipient = """
        Max Mustermann
        Lindenweg 12
        50667 Köln
        """;

    // The user's own account: it appears on the direct debits of several senders, so it tells nothing about the sender.
    private const string OwnIban = "DE89 3704 0044 0532 0130 00";

    internal static string Telco(int month, decimal amount, string invoice) => $"""
        Fernsprech Deutschland GmbH · Postfach 2000 · 53105 Bonn
        {Recipient}
        Ihre Rechnung {month:00}/2026
        Kundennummer 4711 2345 67      Rechnungsnummer {invoice}
        Rechnungsdatum 03.{month:00}.2026
        Guten Tag Herr Mustermann,
        hier ist Ihre Rechnung für MagentaHeim L mit Festnetz-Flatrate und Internet bis 250 MBit/s.
        Monatlicher Grundpreis MagentaHeim L          {amount - 5:0.00} €
        Router-Miete Speedbox 4                        5,00 €
        Rechnungsbetrag                              {amount:0.00} €
        Der Rechnungsbetrag wird am 15.{month:00}.2026 von Ihrem Konto {OwnIban} abgebucht.
        Fragen zur Rechnung? Rufen Sie uns kostenlos an oder besuchen Sie www.fernsprech.de/hilfe
        Fernsprech Deutschland GmbH · Aufsichtsrat: Dr. Erika Beispiel · Geschäftsführung: Hans Vorstand
        Amtsgericht Bonn HRB 59190 · USt-IdNr. DE 811 222 333
        """;

    internal static string Power(int month, decimal amount, string invoice) => $"""
        Stadtwerke Musterhausen · Werkstraße 1 · 50999 Musterhausen
        {Recipient}
        Abschlagsrechnung Strom und Erdgas
        Vertragskonto 300 445 566    Rechnung {invoice}
        Musterhausen, 28.{month:00}.2026
        Sehr geehrter Herr Mustermann,
        für Ihre Belieferung mit Ökostrom MusterNatur und Erdgas MusterWärme berechnen wir den monatlichen Abschlag.
        Abschlag Strom    {amount * 0.6m:0.00} €
        Abschlag Erdgas   {amount * 0.4m:0.00} €
        Gesamtbetrag      {amount:0.00} €
        Wir ziehen den Betrag per SEPA-Lastschrift von {OwnIban} ein. Gläubiger-ID DE98ZZZ09999999999.
        Kundenzentrum: Werkstraße 1, Mo-Fr 8-18 Uhr, kundenservice@stadtwerke-musterhausen.de
        Stadtwerke Musterhausen GmbH · Sitz Musterhausen · Amtsgericht Köln HRB 1234 · USt-IdNr. DE 123 456 789
        Bankverbindung: Sparkasse Musterhausen IBAN DE02 1203 0000 0000 2020 51
        """;

    internal static string Handyman(int month, decimal amount, string invoice) => $"""
        Malerbetrieb Peter Pinsel
        Farbweg 7, 51111 Bergheim, Telefon 02271 12345
        {Recipient}
        Rechnung Nr. {invoice}
        Datum: 12.{month:00}.2026
        Für die ausgeführten Malerarbeiten in Ihrer Wohnung erlaube ich mir zu berechnen:
        Wände spachteln und streichen, Decke weißen, Material inklusive
        Pauschalpreis {amount:0.00} €
        Gemäß § 19 UStG wird keine Umsatzsteuer berechnet.
        Bitte überweisen Sie den Betrag innerhalb von 14 Tagen auf mein Konto bei der Volksbank Bergheim,
        IBAN DE12 5001 0517 0648 4898 90. Steuernummer 214/5678/9012
        Vielen Dank für Ihren Auftrag! Peter Pinsel, Malermeister
        """;

    internal static string Insurance(int month, decimal amount, string invoice) => $"""
        Sicher & Gut Versicherung AG · 80331 München
        {Recipient}
        Beitragsrechnung zu Ihrer Hausratversicherung
        Versicherungsschein-Nr. HR 7788 9900      Beleg {invoice}
        München, 01.{month:00}.2026
        Sehr geehrter Herr Mustermann,
        der Beitrag für Ihre Hausratversicherung Komfort einschließlich Fahrraddiebstahl und Elementarschäden ist fällig.
        Beitrag für den Zeitraum {month:00}/2026 bis {month:00}/2027     {amount:0.00} €
        Der Beitrag wird zum Fälligkeitstag von Ihrem Konto {OwnIban} eingezogen.
        Ihre Ansprechpartnerin: Frau Lena Schaden, service@sicher-gut.de
        Sicher & Gut Versicherung AG · Vorstand: Paul Prämie · Sitz München · Registergericht München HRB 98765
        Versicherungsteuer-Nr. 802/V90802000123
        """;

    // Another utility on the same billing software as the Stadtwerke: much text in common, but its own name, accounts and IDs.
    internal static string OtherPower(int month, decimal amount, string invoice) => $"""
        Gemeindewerke Beispieldorf · Am Wasserturm 3 · 50777 Beispieldorf
        {Recipient}
        Abschlagsrechnung Strom und Erdgas
        Vertragskonto 900 112 233    Rechnung {invoice}
        Beispieldorf, 28.{month:00}.2026
        Sehr geehrter Herr Mustermann,
        für Ihre Belieferung mit Ökostrom DorfNatur und Erdgas DorfWärme berechnen wir den monatlichen Abschlag.
        Abschlag Strom    {amount * 0.6m:0.00} €
        Abschlag Erdgas   {amount * 0.4m:0.00} €
        Gesamtbetrag      {amount:0.00} €
        Wir ziehen den Betrag per SEPA-Lastschrift von {OwnIban} ein. Gläubiger-ID DE11ZZZ01111111111.
        Kundenzentrum: Am Wasserturm 3, Mo-Fr 8-16 Uhr, info@gemeindewerke-beispieldorf.de
        Gemeindewerke Beispieldorf GmbH · Sitz Beispieldorf · Amtsgericht Köln HRB 5678 · USt-IdNr. DE 987 654 321
        Bankverbindung: Kreissparkasse IBAN DE75 5121 0800 1245 1261 99
        """;

    private const long TelcoId = 1, PowerId = 2, HandymanId = 3, InsuranceId = 4, OtherPowerId = 5;
    private const long InvoiceType = 10, ContractType = 11;

    private static long _nextId = 100;

    private static LearnedEntry Learned(long correspondent, string text, long? owner = 1, long? type = InvoiceType, bool common = false)
        => new(Interlocked.Increment(ref _nextId), correspondent, type, owner, common, "Dokument", DocumentFingerprint.From(text));

    /// <summary>Three earlier invoices of every sender, taken over by the user.</summary>
    private static List<LearnedEntry> Archive() =>
    [
        Learned(TelcoId, Telco(1, 44.95m, "1234567801")), Learned(TelcoId, Telco(2, 44.95m, "1234567802")), Learned(TelcoId, Telco(3, 49.95m, "1234567803")),
        Learned(PowerId, Power(1, 120m, "S-2026-0001")), Learned(PowerId, Power(2, 120m, "S-2026-0002")), Learned(PowerId, Power(3, 135m, "S-2026-0003")),
        Learned(HandymanId, Handyman(1, 870m, "2026-001")), Learned(HandymanId, Handyman(5, 1450m, "2026-014")),
        Learned(InsuranceId, Insurance(1, 98.40m, "B-55667788")),
        Learned(OtherPowerId, OtherPower(1, 80m, "GW-0001")), Learned(OtherPowerId, OtherPower(2, 80m, "GW-0002")),
    ];

    public static TheoryData<string, long> NewInvoices => new()
    {
        { Telco(7, 52.95m, "1234567807"), TelcoId },
        { Power(7, 140m, "S-2026-0007"), PowerId },
        { Handyman(9, 320m, "2026-031"), HandymanId },
        { Insurance(2, 101.20m, "B-55669999"), InsuranceId },
        { OtherPower(7, 85m, "GW-0007"), OtherPowerId },
    };

    [Theory]
    [MemberData(nameof(NewInvoices))]
    public void A_new_invoice_gets_the_correspondent_of_the_earlier_ones(string text, long expected)
    {
        var match = new LearnedIndex(Archive()).Match(DocumentFingerprint.From(text));

        Assert.NotNull(match);
        Assert.Equal(expected, match.CorrespondentId);
    }

    [Fact]
    public void A_twin_also_gives_its_type()
    {
        var match = new LearnedIndex(Archive()).Match(DocumentFingerprint.From(Telco(8, 44.95m, "1234567808")));

        Assert.NotNull(match);
        Assert.Equal(InvoiceType, match.DocumentTypeId);
        Assert.True(match.Similarity >= LearnedIndex.TypeSimilarity, $"similarity {match.Similarity}");
    }

    [Fact]
    public void A_letter_of_an_unknown_sender_gets_nothing()
    {
        var text = $"""
            Autohaus Blechle KG · Motorstraße 9 · 50823 Köln
            {Recipient}
            Rechnung Inspektion und Reifenwechsel
            Auftragsnummer 556677, Kennzeichen K-MM 1234
            Ölwechsel, Bremsflüssigkeit, Saisonwechsel Winterreifen, Einlagerung
            Gesamtbetrag 389,00 € inkl. 19 % MwSt.
            Zahlbar sofort ohne Abzug. Bankverbindung: IBAN DE44 5001 0517 5407 3249 31
            Autohaus Blechle KG · Amtsgericht Köln HRA 9988 · USt-IdNr. DE 555 666 777
            """;

        Assert.Null(new LearnedIndex(Archive()).Match(DocumentFingerprint.From(text)));
    }

    [Fact]
    public void The_users_own_iban_says_nothing_about_the_sender()
    {
        // only the recipient and the direct debit - what every letter of the archive has in common
        var text = $"""
            {Recipient}
            Der Betrag wird von Ihrem Konto {OwnIban} abgebucht.
            """;

        Assert.Null(new LearnedIndex(Archive()).Match(DocumentFingerprint.From(text)));
    }

    [Fact]
    public void A_poor_scan_without_the_letterhead_is_found_by_the_customer_number_and_the_footer()
    {
        // the logo line was not recognised, half the body is noise; the customer number and the footer remain
        var text = """
            Max Mustermann Lindenweg 12 50667 Köln
            lhre Rechnunq 09/2026
            Kundennummer 4711 2345 67  Rechnungsnummer 1234567809
            hier ist lhre Rechnunq fur MaqentaHeim L
            Rechnungsbetraq 44,95
            Amtsgericht Bonn HRB 59190
            """;

        var match = new LearnedIndex(Archive()).Match(DocumentFingerprint.From(text));

        Assert.NotNull(match);
        Assert.Equal(TelcoId, match.CorrespondentId);
        Assert.True(match.SharedKeys >= 1);
    }

    [Fact]
    public void One_earlier_invoice_is_enough()
    {
        var index = new LearnedIndex([Learned(InsuranceId, Insurance(1, 98.40m, "B-1")), Learned(TelcoId, Telco(1, 44.95m, "1"))]);

        var match = index.Match(DocumentFingerprint.From(Insurance(2, 99.10m, "B-2")));

        Assert.NotNull(match);
        Assert.Equal(InsuranceId, match.CorrespondentId);
    }

    [Fact]
    public void A_mistake_is_outvoted_by_the_corrections()
    {
        // The user once filed the painter under the insurance by mistake, then twice under the painter: the majority of twins wins.
        var archive = Archive().Where(e => e.CorrespondentId != HandymanId).ToList();
        archive.Add(Learned(InsuranceId, Handyman(1, 870m, "2026-001")));
        archive.Add(Learned(HandymanId, Handyman(2, 410m, "2026-007")));
        archive.Add(Learned(HandymanId, Handyman(4, 620m, "2026-011")));

        var match = new LearnedIndex(archive).Match(DocumentFingerprint.From(Handyman(3, 990m, "2026-009")));

        Assert.Equal(HandymanId, match?.CorrespondentId);
    }

    [Fact]
    public void Two_correspondents_with_the_same_kind_of_letter_are_no_clear_answer()
    {
        // The same letter filed once under each of two correspondents: the learning does not guess.
        var text = Insurance(1, 98.40m, "B-1");
        var index = new LearnedIndex([Learned(InsuranceId, text), Learned(TelcoId, Insurance(1, 98.40m, "B-2"))]);

        Assert.Null(index.Match(DocumentFingerprint.From(Insurance(3, 98.40m, "B-3"))));
    }

    [Fact]
    public void Only_the_owners_own_and_the_common_documents_count()
    {
        var index = new LearnedIndex([Learned(InsuranceId, Insurance(1, 98.40m, "B-1"), owner: 2)]);
        var print = DocumentFingerprint.From(Insurance(2, 98.40m, "B-2"));

        Assert.Null(LearnedSuggestions.Match(index, 999, ownerId: 1, print));
        Assert.Equal(InsuranceId, LearnedSuggestions.Match(index, 999, ownerId: 2, print)?.CorrespondentId);

        var common = new LearnedIndex([Learned(InsuranceId, Insurance(1, 98.40m, "B-1"), owner: 2, common: true)]);
        Assert.Equal(InsuranceId, LearnedSuggestions.Match(common, 999, ownerId: 1, print)?.CorrespondentId);
    }

    [Fact]
    public void A_document_does_not_learn_from_itself()
    {
        var self = Learned(InsuranceId, Insurance(1, 98.40m, "B-1"));
        var index = new LearnedIndex([self]);

        Assert.Null(index.Match(self.Print, exceptId: self.Id));
    }

    [Fact]
    public void The_type_of_a_different_letter_of_the_same_sender_is_not_taken()
    {
        var contract = $"""
            Fernsprech Deutschland GmbH · Postfach 2000 · 53105 Bonn
            {Recipient}
            Auftragsbestätigung Ihres Vertrags MagentaHeim L
            Kundennummer 4711 2345 67
            vielen Dank für Ihren Auftrag. Ihr Anschluss wird am 01.04.2026 freigeschaltet. Die Mindestlaufzeit beträgt 24 Monate,
            danach verlängert sich der Vertrag auf unbestimmte Zeit und ist monatlich kündbar. Ihr Widerrufsrecht: Sie können
            Ihre Vertragserklärung innerhalb von 14 Tagen ohne Angabe von Gründen widerrufen.
            Fernsprech Deutschland GmbH · Amtsgericht Bonn HRB 59190 · USt-IdNr. DE 811 222 333
            """;

        var match = new LearnedIndex(Archive()).Match(DocumentFingerprint.From(contract));

        Assert.NotNull(match);
        Assert.Equal(TelcoId, match.CorrespondentId);
        Assert.Null(match.DocumentTypeId);
    }

    [Fact]
    public void Identifiers_are_read_from_the_text()
    {
        var keys = DocumentFingerprint.From(Power(1, 120m, "S-1")).Keys;

        Assert.Contains("iban:DE02120300000000202051", keys);
        Assert.Contains("iban:DE89370400440532013000", keys);
        Assert.Contains("vat:DE123456789", keys);
        Assert.Contains("ref:300445566", keys);
        Assert.Contains("web:stadtwerke-musterhausen.de", keys);

        var painter = DocumentFingerprint.From(Handyman(1, 870m, "2026-001")).Keys;
        Assert.Contains("tax:214/5678/9012", painter);
        Assert.Contains("iban:DE12500105170648489890", painter);

        // a mistyped IBAN fails its check digits
        Assert.DoesNotContain(DocumentFingerprint.From("IBAN DE02 1203 0000 0000 2020 52").Keys, k => k.StartsWith("iban:"));
        // a mail address at a big provider names no sender
        Assert.Empty(DocumentFingerprint.From("Fragen an peter.pinsel@gmail.com").Keys);
    }

    [Fact]
    public void Numbers_and_amounts_are_no_words()
    {
        var terms = DocumentFingerprint.From("Rechnung 1234567801 vom 03.07.2026 über 44,95 € MagentaHeim L").Terms;

        Assert.Contains(DocumentFingerprint.Term("rechnung"), terms);
        Assert.Contains(DocumentFingerprint.Term("magentaheim"), terms);
        Assert.DoesNotContain(DocumentFingerprint.Term("1234567801"), terms);
        Assert.DoesNotContain(DocumentFingerprint.Term("2026"), terms);
        Assert.DoesNotContain(DocumentFingerprint.Term("rechnung vom"), terms);
    }

    [Fact]
    public void One_letter_filed_by_mistake_does_not_take_the_identifiers_away()
    {
        var archive = Enumerable.Range(1, 5).Select(m => Learned(TelcoId, Telco(m, 44.95m, "B-" + m))).ToList();
        archive.Add(Learned(PowerId, Power(1, 120m, "S-1")));
        archive.Add(Learned(PowerId, Telco(6, 44.95m, "B-6"))); // the mistake

        // a letter of another kind: only the VAT id and the domain tell the sender
        var match = new LearnedIndex(archive).Match(DocumentFingerprint.From("Kündigungsbestätigung\nwww.fernsprech.de\nUSt-IdNr. DE 811 222 333"));
        Assert.Equal(TelcoId, match?.CorrespondentId);
        Assert.Equal(["vat", "web"], match!.KeyKinds!.Order());
    }

    [Fact]
    public void What_others_filed_does_not_take_an_identifier_away()
    {
        // somebody else keeps the same sender under another name
        var archive = new List<LearnedEntry> { Learned(TelcoId, Telco(1, 44.95m, "B-1"), owner: 1), Learned(PowerId, Telco(2, 44.95m, "B-2"), owner: 2) };
        var match = new LearnedIndex(archive).Match(DocumentFingerprint.From("Kündigungsbestätigung\nwww.fernsprech.de\nUSt-IdNr. DE 811 222 333"), e => e.OwnerId == 1);
        Assert.Equal(TelcoId, match?.CorrespondentId);
    }

    [Fact]
    public void The_marks_of_a_recipient_are_no_identifiers_of_a_sender()
    {
        // so far only one sender takes the money from the own account
        var archive = new[] { Learned(PowerId, Power(1, 120m, "S-1")) };
        var letter = DocumentFingerprint.From($"Fitness Beispiel\nWir buchen von Ihrem Konto {OwnIban} ab.");
        Assert.Equal(["iban"], new LearnedIndex(archive).Rank(letter)[0].KeyKinds);
        Assert.Empty(new LearnedIndex(archive, ownKeys: new HashSet<string> { "iban:" + OwnIban.Replace(" ", string.Empty) }).Rank(letter).SelectMany(c => c.KeyKinds));
    }

    [Fact]
    public void The_type_of_most_close_twins_wins_over_one_wrong_one()
    {
        var archive = Enumerable.Range(1, 4).Select(m => Learned(TelcoId, Telco(m, 44.95m, "B-" + m))).ToList();
        archive.Add(Learned(TelcoId, Telco(5, 44.95m, "B-5"), type: 99));
        Assert.Equal(InvoiceType, new LearnedIndex(archive).Match(DocumentFingerprint.From(Telco(5, 44.95m, "B-5b")))?.DocumentTypeId);
    }

    // ----- for whom, tags and project ---------------------------------------------------------------------

    private const long CompanyA = 71;
    private const long Household = 72;

    private static LearnedEntry For(long recipient, long correspondent, string text, long? project = null, params long[] tags)
        => Learned(correspondent, text) with { RecipientId = recipient, ProjectId = project, TagIds = tags };

    [Fact]
    public void A_customer_number_that_always_went_to_one_recipient_tells_it()
    {
        var index = new LearnedIndex([For(CompanyA, TelcoId, "Fernsprech\nKundennummer 4711 2345 67"), For(Household, TelcoId, "Fernsprech\nKundennummer 9988 7766 55")]);
        var match = index.MatchRecipient(DocumentFingerprint.From("Neue Tarife\nKundennummer 9988 7766 55"), TelcoId);
        Assert.Equal((Household, 1, "ref", false), (match!.RecipientId, match.Supporting, Assert.Single(match.KeyKinds), match.IsHabit));
        Assert.True(match.Confidence >= LearnedRecipientMatch.High);
    }

    [Fact]
    public void An_account_is_the_recipients_only_when_several_senders_used_it()
    {
        var letter = DocumentFingerprint.From($"Fitness Beispiel\nEinzug von {OwnIban}");
        Assert.Null(new LearnedIndex([For(Household, TelcoId, "Fernsprech\nEinzug von " + OwnIban)]).MatchRecipient(letter, null));

        var two = new List<LearnedEntry> { For(Household, TelcoId, "Fernsprech\nEinzug von " + OwnIban), For(Household, PowerId, "Stadtwerke\nEinzug von " + OwnIban) };
        Assert.Equal(Household, new LearnedIndex(two).MatchRecipient(letter, null)?.RecipientId);

        // it paid for both already: then it tells nothing
        two.Add(For(CompanyA, InsuranceId, "Versicherung\nEinzug von " + OwnIban));
        Assert.Null(new LearnedIndex(two).MatchRecipient(letter, null));
    }

    [Fact]
    public void The_lines_of_the_address_field_tell_when_several_senders_wrote_there()
    {
        static string To(string sender, string name) => $"{sender} · Am Markt 1 · 50667 Köln\n{name}\nLindenweg 12\n50667 Köln\n\nBetreff\n";
        var archive = new List<LearnedEntry>
        {
            For(CompanyA, TelcoId, To("Fernsprech", "Firma Alpha Handel")), For(CompanyA, PowerId, To("Stadtwerke", "Firma Alpha Handel")),
            For(Household, TelcoId, To("Fernsprech", "Herrn Max Mustermann")), For(Household, InsuranceId, To("Versicherung", "Max Mustermann")),
        };
        var index = new LearnedIndex(archive);
        Assert.Equal(CompanyA, index.MatchRecipient(DocumentFingerprint.From(To("Neu GmbH", "Firma Alpha Handel")), null)?.RecipientId);
        Assert.Equal(Household, index.MatchRecipient(DocumentFingerprint.From(To("Neu GmbH", "Frau\nMax Mustermann")), null)?.RecipientId);

        // the street alone is the one of both
        Assert.Null(index.MatchRecipient(DocumentFingerprint.From(To("Neu GmbH", "Beate Beispiel")), null));
    }

    [Fact]
    public void The_habit_of_a_correspondent_is_the_last_hint()
    {
        var archive = Enumerable.Range(1, 3).Select(m => For(CompanyA, TelcoId, "Fernsprech Schreiben " + m)).ToList();
        var letter = DocumentFingerprint.From("Fernsprech\nNeue Bedingungen");
        Assert.True(new LearnedIndex(archive).MatchRecipient(letter, TelcoId) is { RecipientId: CompanyA, IsHabit: true, Supporting: 3 });
        Assert.Null(new LearnedIndex(archive).MatchRecipient(letter, PowerId));
        Assert.Null(new LearnedIndex(archive.Take(2)).MatchRecipient(letter, TelcoId));
        archive.Add(For(Household, TelcoId, "Fernsprech Schreiben 4"));
        Assert.Null(new LearnedIndex(archive).MatchRecipient(letter, TelcoId));
    }

    [Fact]
    public void Tags_most_have_and_the_project_of_the_last_three_are_learned()
    {
        var archive = new List<LearnedEntry>
        {
            For(CompanyA, TelcoId, Telco(1, 44.95m, "1"), 5, 100, 101), For(CompanyA, TelcoId, Telco(2, 44.95m, "2"), 6, 100), For(CompanyA, TelcoId, Telco(3, 44.95m, "3"), 6, 100),
            For(CompanyA, TelcoId, Telco(4, 44.95m, "4"), 6, 102),
        };
        var labels = new LearnedIndex(archive).Labels(TelcoId, InvoiceType, CompanyA);
        var tag = Assert.Single(labels.Tags);
        Assert.Equal((100, 3, 6, 3), (tag.TagId, tag.Count, labels.ProjectId, labels.ProjectCount));

        // another type or another recipient: nothing is known
        Assert.Same(LearnedLabels.None, new LearnedIndex(archive).Labels(TelcoId, 99, CompanyA));
        Assert.Same(LearnedLabels.None, new LearnedIndex(archive).Labels(TelcoId, InvoiceType, Household));
    }
}
