using System.Globalization;
using System.Numerics;
using System.Text;

namespace MatPaper.Tests.Support;

/// <summary>
/// An invented household's mail, to measure the learning of the inbox on more than a handful of letters: about forty senders in
/// families that share a template (four municipal utilities on the same billing software, three phone companies, insurers, doctors
/// with the same fee schedule text …), two or three kinds of letter per sender, each with its own layout, and the noise of a
/// scan (misread letters, words that fell out, a letterhead the recognition lost). Every name, address, IBAN and number is made up;
/// the IBANs carry valid check digits, so they count as identifiers exactly like real ones.
/// </summary>
public static partial class SyntheticLetters
{
    public sealed record Sender(
        long Id,
        string Family,
        string Name,
        string Street,
        string City,
        string Domain,
        string Iban,
        string VatId,
        string Reference,
        string Product,
        string Person,
        bool Known);

    public sealed record Letter(long SenderId, string Family, string Kind, long TypeId, int Noise, string Text);

    /// <summary>Document types of the invented archive.</summary>
    public const long Invoice = 1, Contract = 2, Reminder = 3, Notice = 4, Statement = 5, Order = 6;

    private const string OwnIban = "DE89 3704 0044 0532 0130 00";

    private static readonly string[] Recipients =
    [
        "Max Mustermann\nLindenweg 12\n50667 Köln",
        "Erika Mustermann\nLindenweg 12\n50667 Köln",
        "Familie Mustermann\nLindenweg 12\n50667 Köln",
    ];

    private delegate string Layout(Sender s, Random r, string recipient);

    private sealed record Kind(string Name, long TypeId, Layout Write);

    // ----- the senders ----------------------------------------------------------------------------------

    /// <summary>
    /// The senders: per family a few that the user has letters of (<see cref="Sender.Known"/>), and some that never came before -
    /// a new sender must get no suggestion, least of all the one of its sibling on the same template.
    /// </summary>
    public static IReadOnlyList<Sender> Senders()
    {
        var list = new List<Sender>();
        var r = new Random(4711);
        long id = 0;

        void Add(string family, string name, string street, string city, string domain, string product, string person, bool known = true)
            => list.Add(new Sender(++id, family, name, street, city, domain, MakeIban(r), MakeVat(r), MakeReference(r), product, person, known));

        Add("telco", "Fernsprech Deutschland GmbH", "Postfach 2000", "53105 Bonn", "fernsprech.de", "MagentaHeim L", "Hans Vorstand");
        Add("telco", "Funknetz Mobil AG", "Netzallee 4", "40547 Düsseldorf", "funknetz.de", "FunkUnlimited Max", "Clara Antenne");
        Add("telco", "Kabelwelle GmbH", "Koaxweg 9", "85774 Unterföhring", "kabelwelle.de", "KabelSpeed 500", "Otto Signal");
        Add("telco", "Glasfaser Nord eG", "Lichtleiterstraße 1", "24103 Kiel", "glasfaser-nord.de", "NordFiber 1000", "Ina Faser", known: false);

        Add("utility", "Stadtwerke Musterhausen GmbH", "Werkstraße 1", "50999 Musterhausen", "stadtwerke-musterhausen.de", "MusterNatur", "Karl Kraft");
        Add("utility", "Gemeindewerke Beispieldorf GmbH", "Am Wasserturm 3", "50777 Beispieldorf", "gemeindewerke-beispieldorf.de", "DorfNatur", "Rita Strom");
        Add("utility", "Stadtwerke Musterhausen Netz GmbH", "Werkstraße 3", "50999 Musterhausen", "swm-netz.de", "Netznutzung", "Karl Kraft");
        Add("utility", "Energieversorgung Rheinaue AG", "Uferweg 20", "53111 Bonn", "rheinaue-energie.de", "AueStrom Fix", "Jan Welle");
        Add("utility", "Stadtwerke Talstadt GmbH", "Brunnenplatz 2", "42103 Talstadt", "stadtwerke-talstadt.de", "TalNatur", "Uwe Quelle", known: false);

        Add("insurance", "Sicher & Gut Versicherung AG", "Prämienplatz 1", "80331 München", "sicher-gut.de", "Hausrat Komfort", "Lena Schaden");
        Add("insurance", "Rheinische Kfz-Versicherung VVaG", "Autobahnring 5", "50678 Köln", "rheinische-kfz.de", "Kfz-Vollkasko Plus", "Tom Blech");
        Add("insurance", "Haftpflichtkasse Mittelstadt VVaG", "Schutzweg 8", "64283 Darmstadt", "hk-mittelstadt.de", "Privathaftpflicht Premium", "Eva Deckung");
        Add("insurance", "Allgemeine Rechtsschutz AG", "Paragrafenweg 11", "65189 Wiesbaden", "allg-rechtsschutz.de", "Rechtsschutz Aktiv", "Paul Anwalt", known: false);

        Add("health", "Gesundkasse Rheinland", "Vitalstraße 10", "50674 Köln", "gesundkasse.de", "Familienversicherung", "Sabine Fit");
        Add("health", "BKK Musterwerk", "Fabrikweg 2", "70173 Stuttgart", "bkk-musterwerk.de", "Bonusprogramm Aktiv", "Rolf Kasse");

        Add("craft", "Malerbetrieb Peter Pinsel", "Farbweg 7", "51111 Bergheim", "maler-pinsel.de", "Malerarbeiten", "Peter Pinsel");
        Add("craft", "Elektro Funke GmbH", "Stromgasse 3", "50823 Köln", "elektro-funke.de", "Elektroinstallation", "Fritz Funke");
        Add("craft", "Sanitär Rohrbach", "Wasserweg 14", "50259 Pulheim", "sanitaer-rohrbach.de", "Sanitärinstallation", "Rudi Rohrbach");
        Add("craft", "Schreinerei Hobel", "Holzstraße 21", "50354 Hürth", "schreinerei-hobel.de", "Schreinerarbeiten", "Hanna Hobel");
        Add("craft", "Dachdeckerei Ziegler", "Firstweg 6", "50126 Bergheim", "dach-ziegler.de", "Dacharbeiten", "Dieter Ziegler", known: false);

        Add("shop", "Bücherwurm Versand GmbH", "Leseweg 1", "04109 Leipzig", "buecherwurm-versand.de", "Bücher und Medien", "Lisa Seite");
        Add("shop", "Technikhaus Online GmbH", "Chipstraße 12", "90402 Nürnberg", "technikhaus-online.de", "Elektronik", "Bernd Byte");
        Add("shop", "Gartenparadies Versand KG", "Blumenring 4", "30159 Hannover", "gartenparadies.de", "Gartenbedarf", "Rosa Beet");
        Add("shop", "Möbelstadt Direkt GmbH", "Sofaweg 30", "33602 Bielefeld", "moebelstadt-direkt.de", "Wohnmöbel", "Kurt Kommode", known: false);

        Add("doctor", "Praxis Dr. med. Anna Herz", "Am Markt 5", "50667 Köln", "praxis-herz.de", "Kardiologie", "Dr. med. Anna Herz");
        Add("doctor", "Zahnarztpraxis Dr. Bernd Zahn", "Kauweg 2", "50670 Köln", "zahnarzt-zahn.de", "Zahnheilkunde", "Dr. Bernd Zahn");
        Add("doctor", "Hautarztpraxis Dr. Ulla Derma", "Ringstraße 9", "50672 Köln", "derma-koeln.de", "Dermatologie", "Dr. Ulla Derma", known: false);

        Add("bank", "Volksbank Rheinkreis eG", "Bankplatz 1", "50667 Köln", "vb-rheinkreis.de", "Girokonto Komfort", "Gerd Zins");
        Add("bank", "Direktbank Plus AG", "Onlineweg 100", "60311 Frankfurt", "direktbank-plus.de", "Depot Smart", "Nina Rendite");

        Add("housing", "Hausverwaltung Ziegel & Partner", "Mauerweg 4", "50668 Köln", "hv-ziegel.de", "Lindenweg 12", "Uta Ziegel");
        Add("housing", "Wohnbau Domstadt eG", "Turmstraße 8", "50670 Köln", "wohnbau-domstadt.de", "Lindenweg 12", "Ole Miete", known: false);

        Add("public", "Stadt Köln Steueramt", "Willy-Brandt-Platz 2", "50679 Köln", "stadt-koeln-steuern.de", "Grundbesitzabgaben", "Steueramt");
        Add("public", "Stadt Bergheim Kämmerei", "Bethlehemer Straße 9", "50126 Bergheim", "bergheim-kaemmerei.de", "Grundbesitzabgaben", "Kämmerei");
        Add("public", "Beitragsservice Rundfunk", "Postfach 10 80", "50656 Köln", "beitragsservice-rundfunk.de", "Rundfunkbeitrag", "Beitragsservice");

        Add("club", "Turnverein Lindenhöhe 1888 e.V.", "Sportplatz 1", "50668 Köln", "tv-lindenhoehe.de", "Mitgliedsbeitrag", "Gisela Turner");
        Add("club", "Fitnessstudio Muskelkater", "Hantelweg 3", "50672 Köln", "muskelkater-fitness.de", "Premium Mitgliedschaft", "Mo Kraft");
        Add("club", "Musikschule Taktvoll", "Notenweg 7", "50674 Köln", "musikschule-taktvoll.de", "Klavierunterricht", "Frau Dur", known: false);

        return list;
    }

    // ----- the layouts ----------------------------------------------------------------------------------

    private static readonly Dictionary<string, Kind[]> Kinds = new()
    {
        ["telco"] =
        [
            new("invoice", Invoice, (s, r, to) => $"""
                {s.Name} · {s.Street} · {s.City}
                {to}
                Ihre Rechnung {Month(r)}
                Kundennummer {s.Reference}      Rechnungsnummer {Digits(r, 10)}
                Rechnungsdatum {Date(r)}
                Guten Tag,
                hier ist Ihre Rechnung für {s.Product}{Pick(r, " mit Festnetz-Flatrate", " inklusive Datenvolumen", " mit Rufnummernanzeige", "")}.
                {Lines(r, ["Monatlicher Grundpreis " + s.Product, "Router-Miete", "Verbindungen ins Ausland", "Sonderrufnummern", "Rabatt Treuebonus", "Zusatzoption Sicherheit"])}
                Rechnungsbetrag                              {Amount(r, 20, 90)} €
                Der Rechnungsbetrag wird am {Date(r)} von Ihrem Konto {OwnIban} abgebucht.
                Fragen zur Rechnung? Besuchen Sie www.{s.Domain}/hilfe
                {s.Name} · Geschäftsführung: {s.Person} · Amtsgericht {CityName(s)} HRB {Digits(r, 5)} · USt-IdNr. {s.VatId}
                """),
            new("contract", Contract, (s, r, to) => $"""
                {s.Name}
                {s.Street}, {s.City}
                {to}
                Auftragsbestätigung Ihres Vertrags {s.Product}
                Kundennummer {s.Reference}
                vielen Dank für Ihren Auftrag. Ihr Anschluss wird am {Date(r)} freigeschaltet. Die Mindestlaufzeit beträgt {Pick(r, "24", "12")} Monate,
                danach verlängert sich der Vertrag auf unbestimmte Zeit und ist monatlich kündbar. Ihr Widerrufsrecht: Sie können
                Ihre Vertragserklärung innerhalb von 14 Tagen ohne Angabe von Gründen widerrufen.
                Ihr Kundenservice erreicht Sie unter service@{s.Domain}
                {s.Name} · USt-IdNr. {s.VatId}
                """),
            new("reminder", Reminder, (s, r, to) => $"""
                {s.Name} · Forderungsmanagement
                {to}
                Zahlungserinnerung
                Kundennummer {s.Reference}
                leider konnten wir den Betrag von {Amount(r, 20, 90)} € für die Rechnung {Digits(r, 10)} nicht von Ihrem Konto abbuchen.
                Bitte überweisen Sie den offenen Betrag bis zum {Date(r)} auf unser Konto IBAN {s.Iban}.
                Sollten Sie bereits gezahlt haben, betrachten Sie dieses Schreiben bitte als gegenstandslos.
                {s.Name} · www.{s.Domain}
                """),
        ],
        // the same billing software for every utility: the text is the same, the names, products and accounts are not
        ["utility"] =
        [
            new("invoice", Invoice, (s, r, to) => $"""
                {s.Name} · {s.Street} · {s.City}
                {to}
                Abschlagsrechnung Strom und Erdgas
                Vertragskonto {s.Reference}    Rechnung {Digits(r, 8)}
                {CityName(s)}, {Date(r)}
                Sehr geehrte Kundin, sehr geehrter Kunde,
                für Ihre Belieferung mit {s.Product} Strom und {s.Product} Gas berechnen wir den monatlichen Abschlag.
                Abschlag Strom    {Amount(r, 40, 120)} €
                Abschlag Erdgas   {Amount(r, 30, 110)} €
                Gesamtbetrag      {Amount(r, 70, 230)} €
                Wir ziehen den Betrag per SEPA-Lastschrift von {OwnIban} ein.
                Kundenzentrum: {s.Street}, Mo-Fr 8-18 Uhr, kundenservice@{s.Domain}
                {s.Name} · Amtsgericht Köln HRB {Digits(r, 4)} · USt-IdNr. {s.VatId}
                Bankverbindung: IBAN {s.Iban}
                """),
            new("annual", Statement, (s, r, to) => $"""
                {s.Name}
                {to}
                Jahresverbrauchsabrechnung {Pick(r, "2025", "2026")}
                Vertragskonto {s.Reference}
                Zählernummer {Digits(r, 8)}   Abrechnungszeitraum 01.01. bis 31.12.
                Ihr Verbrauch Strom: {r.Next(1800, 4200)} kWh, Erdgas: {r.Next(6000, 16000)} kWh
                Arbeitspreis, Grundpreis, Netzentgelt, Messstellenbetrieb, Stromsteuer, Konzessionsabgabe
                {Pick(r, "Guthaben", "Nachzahlung")}  {Amount(r, 10, 400)} €
                Ihr neuer monatlicher Abschlag ab {Month(r)} beträgt {Amount(r, 60, 220)} €.
                {s.Name} · {s.Street} · {s.City} · www.{s.Domain}
                """),
            new("price", Notice, (s, r, to) => $"""
                {s.Name} · {s.Street} · {s.City}
                {to}
                Preisanpassung zum {Date(r)}
                Vertragskonto {s.Reference}
                aufgrund gestiegener Netzentgelte und Beschaffungskosten passen wir die Preise für {s.Product} an.
                Neuer Arbeitspreis {Amount(r, 0, 1)} € je kWh, neuer Grundpreis {Amount(r, 8, 18)} € im Monat.
                Sie haben ein Sonderkündigungsrecht. Ihre Fragen beantworten wir gern unter kundenservice@{s.Domain}
                """),
        ],
        ["insurance"] =
        [
            new("invoice", Invoice, (s, r, to) => $"""
                {s.Name} · {s.City}
                {to}
                Beitragsrechnung zu Ihrer {s.Product}
                Versicherungsschein-Nr. {s.Reference}      Beleg {Digits(r, 8)}
                {CityName(s)}, {Date(r)}
                der Beitrag für Ihre {s.Product} ist fällig.
                Beitrag für den Zeitraum {Month(r)} bis {Month(r)}     {Amount(r, 60, 600)} €
                Der Beitrag wird zum Fälligkeitstag von Ihrem Konto {OwnIban} eingezogen.
                Ihre Ansprechpartnerin: {s.Person}, service@{s.Domain}
                {s.Name} · Sitz {CityName(s)} · Registergericht {CityName(s)} HRB {Digits(r, 5)}
                """),
            new("policy", Contract, (s, r, to) => $"""
                {s.Name}
                {to}
                Nachtrag zum Versicherungsschein
                Versicherungsschein-Nr. {s.Reference}
                Gültig ab {Date(r)}
                Versicherte Gefahren: {Pick(r, "Feuer, Leitungswasser, Sturm, Hagel", "Teilkasko, Vollkasko, Haftpflicht", "Personen-, Sach- und Vermögensschäden")}
                Versicherungssumme {Amount(r, 50000, 900000)} €, Selbstbeteiligung {Pick(r, "150", "300", "500")} €
                Es gelten die Allgemeinen Versicherungsbedingungen in der Fassung {Month(r)}.
                {s.Name} · Vorstand: {s.Person}
                """),
            new("claim", Notice, (s, r, to) => $"""
                {to}
                Ihre Schadenmeldung vom {Date(r)}
                Schadennummer {Digits(r, 9)}, Versicherungsschein-Nr. {s.Reference}
                wir haben Ihre Schadenmeldung erhalten und prüfen den Vorgang. Bitte senden Sie uns Fotos und Belege an schaden@{s.Domain}
                Mit freundlichen Grüßen
                {s.Person}
                {s.Name}
                """),
        ],
        ["health"] =
        [
            new("contribution", Notice, (s, r, to) => $"""
                {s.Name}
                {to}
                Ihre Beiträge ab {Month(r)}
                Versichertennummer {s.Reference}
                der Zusatzbeitrag ändert sich auf {Pick(r, "1,7", "2,1", "2,5")} Prozent. Ihr Arbeitgeber führt die Beiträge ab.
                Fragen? Ihre Geschäftsstelle {s.Street}, {s.City}, oder www.{s.Domain}
                {s.Name} · Körperschaft des öffentlichen Rechts
                """),
            new("certificate", Statement, (s, r, to) => $"""
                {s.Name} · {s.Street} · {s.City}
                {to}
                Bescheinigung über die Mitgliedschaft
                Versichertennummer {s.Reference}
                hiermit bestätigen wir, dass Sie seit dem {Date(r)} bei uns versichert sind ({s.Product}).
                Diese Bescheinigung wurde maschinell erstellt und ist ohne Unterschrift gültig.
                """),
        ],
        ["craft"] =
        [
            new("invoice", Invoice, (s, r, to) => $"""
                {s.Name}
                {s.Street}, {s.City}, Telefon 0{Digits(r, 4)} {Digits(r, 5)}
                {to}
                Rechnung Nr. {Digits(r, 4)}-{Digits(r, 3)}
                Datum: {Date(r)}
                Für die ausgeführten {s.Product} {Pick(r, "in Ihrer Wohnung", "im Badezimmer", "im Treppenhaus", "in der Küche")} erlaube ich mir zu berechnen:
                {Lines(r, ["Arbeitszeit Geselle", "Arbeitszeit Meister", "Material laut Aufstellung", "Anfahrt", "Entsorgung", "Kleinmaterial"])}
                Summe {Amount(r, 120, 3000)} €
                {Pick(r, "Gemäß § 19 UStG wird keine Umsatzsteuer berechnet.", "Enthaltene Umsatzsteuer 19 %.")}
                Bitte überweisen Sie den Betrag innerhalb von 14 Tagen auf mein Konto IBAN {s.Iban}. Steuernummer {Tax(s, 0)}
                Vielen Dank für Ihren Auftrag! {s.Person}
                """),
            new("offer", Order, (s, r, to) => $"""
                {s.Name} · {s.Street} · {s.City}
                {to}
                Angebot {Digits(r, 4)}
                gerne bieten wir Ihnen folgende {s.Product} an:
                {Lines(r, ["Vorarbeiten", "Ausführung laut Besprechung", "Material", "Gerüst", "Abschlussreinigung"])}
                Angebotssumme {Amount(r, 300, 8000)} €. Das Angebot gilt 30 Tage. Kontakt: info@{s.Domain}
                {s.Person}
                """),
        ],
        ["shop"] =
        [
            new("invoice", Invoice, (s, r, to) => $"""
                {s.Name}
                {s.Street} · {s.City} · www.{s.Domain}
                Rechnungsadresse
                {to}
                Rechnung {Digits(r, 9)}   Bestellung {Digits(r, 7)}   Kundennummer {s.Reference}
                {Lines(r, ShopItems(s), 4)}
                Versandkosten {Amount(r, 0, 6)} €
                Gesamtsumme {Amount(r, 10, 400)} € inkl. 19 % MwSt.
                Bezahlt per {Pick(r, "PayPal", "Kreditkarte", "Rechnung", "Lastschrift")}.
                {s.Name} · Geschäftsführer {s.Person} · USt-IdNr. {s.VatId}
                """),
            new("order", Order, (s, r, to) => $"""
                Ihre Bestellung bei {s.Name}
                Hallo,
                vielen Dank für Ihre Bestellung {Digits(r, 7)} vom {Date(r)}. Wir haben folgende Artikel für Sie reserviert:
                {Lines(r, ShopItems(s), 3)}
                Lieferanschrift:
                {to}
                Voraussichtliche Lieferung: {Date(r)}. Ihr Team von {s.Name} – Fragen an kundenservice@{s.Domain}
                """),
            new("return", Notice, (s, r, to) => $"""
                {s.Name}
                {to}
                Ihre Rücksendung ist bei uns eingegangen
                Kundennummer {s.Reference}, Retoure {Digits(r, 8)}
                Den Betrag von {Amount(r, 10, 200)} € erstatten wir in den nächsten Tagen auf Ihr ursprüngliches Zahlungsmittel.
                www.{s.Domain}
                """),
        ],
        // the fee schedule text (GOÄ) is the same in every practice
        ["doctor"] =
        [
            new("invoice", Invoice, (s, r, to) => $"""
                {s.Name}
                {s.Product} · {s.Street} · {s.City}
                {to}
                Privatliquidation Nr. {Digits(r, 6)}
                für die Behandlung im Zeitraum {Date(r)} bis {Date(r)}
                Diagnose: {Pick(r, "Kontrolluntersuchung", "Vorsorge", "akute Beschwerden", "Nachsorge")}
                GOÄ 1 Beratung, GOÄ 5 symptombezogene Untersuchung, GOÄ {r.Next(250, 700)} {Pick(r, "Laborleistung", "Sonographie", "Röntgen", "EKG")}
                Steigerungssatz 2,3fach, Rechnungsbetrag {Amount(r, 30, 900)} €
                Bitte überweisen Sie den Betrag innerhalb von 30 Tagen auf das Konto der Praxis IBAN {s.Iban}.
                {s.Person} · Steuernummer {Tax(s, 1)}
                """),
            new("appointment", Notice, (s, r, to) => $"""
                {s.Name}
                {to}
                Terminerinnerung
                wir erinnern Sie an Ihren Termin am {Date(r)} um {r.Next(8, 18)}:{Pick(r, "00", "15", "30", "45")} Uhr.
                Bitte bringen Sie Ihre Versichertenkarte mit. Absagen bitte 24 Stunden vorher unter praxis@{s.Domain}
                Ihr Praxisteam {s.Person}
                """),
        ],
        ["bank"] =
        [
            new("statement", Statement, (s, r, to) => $"""
                {s.Name}
                {to}
                Kontoauszug Nr. {r.Next(1, 12)}/{Pick(r, "2025", "2026")}   {s.Product}
                Kontonummer {s.Reference}   IBAN {s.Iban}
                Alter Kontostand {Amount(r, 100, 9000)} €
                {Lines(r, ["Gutschrift Gehalt", "Lastschrift Strom", "Kartenzahlung Supermarkt", "Dauerauftrag Miete", "Lastschrift Versicherung", "Bargeldauszahlung"], 4)}
                Neuer Kontostand {Amount(r, 100, 9000)} €
                {s.Name} · {s.Street} · {s.City} · BIC {s.Domain[..4].ToUpperInvariant()}DEFFXXX · www.{s.Domain}
                """),
            new("notice", Notice, (s, r, to) => $"""
                {s.Name} · {s.Street} · {s.City}
                {to}
                Änderung unseres Preis- und Leistungsverzeichnisses
                Kontonummer {s.Reference}
                zum {Date(r)} ändern sich die Entgelte für {s.Product}. Die Änderungen gelten als genehmigt, wenn Sie nicht widersprechen.
                Ihr Berater {s.Person}, www.{s.Domain}
                """),
        ],
        ["housing"] =
        [
            new("utilities", Statement, (s, r, to) => $"""
                {s.Name} · {s.Street} · {s.City}
                {to}
                Betriebskostenabrechnung {Pick(r, "2025", "2026")} für die Wohnung {s.Product}
                Mietvertragsnummer {s.Reference}
                {Lines(r, ["Grundsteuer", "Müllabfuhr", "Hausreinigung", "Gartenpflege", "Allgemeinstrom", "Heizkosten", "Wasser und Abwasser"], 5)}
                {Pick(r, "Guthaben", "Nachzahlung")} {Amount(r, 20, 600)} €. Einwände innerhalb von 12 Monaten an {s.Person}, verwaltung@{s.Domain}
                Bankverbindung IBAN {s.Iban}
                """),
            new("rent", Contract, (s, r, to) => $"""
                {s.Name}
                {to}
                Mieterhöhung nach § 558 BGB, Wohnung {s.Product}
                Mietvertragsnummer {s.Reference}
                wir bitten Sie, einer Erhöhung der Nettokaltmiete auf {Amount(r, 500, 1400)} € ab {Date(r)} zuzustimmen. Begründung: Mietspiegel.
                Mit freundlichen Grüßen {s.Person}
                """),
        ],
        ["public"] =
        [
            new("notice", Notice, (s, r, to) => $"""
                {s.Name}
                {s.Street} · {s.City}
                {to}
                Bescheid über {s.Product} für das Jahr {Pick(r, "2025", "2026")}
                Kassenzeichen {s.Reference}
                Festsetzung: Grundsteuer B, Abfallgebühren, Straßenreinigung, Abwassergebühren
                Zu zahlen in Teilbeträgen zum 15.02., 15.05., 15.08. und 15.11. je {Amount(r, 50, 400)} €
                Rechtsbehelfsbelehrung: Gegen diesen Bescheid kann innerhalb eines Monats nach Bekanntgabe Klage erhoben werden.
                Bankverbindung IBAN {s.Iban}
                """),
            new("reminder", Reminder, (s, r, to) => $"""
                {s.Name}
                {to}
                Mahnung
                Kassenzeichen {s.Reference}
                der am {Date(r)} fällige Betrag von {Amount(r, 50, 400)} € ist noch nicht eingegangen. Mahngebühr {Amount(r, 2, 10)} €.
                Bitte zahlen Sie auf IBAN {s.Iban}.
                """),
        ],
        ["club"] =
        [
            new("invoice", Invoice, (s, r, to) => $"""
                {s.Name}
                {s.Street}, {s.City}
                {to}
                Beitragsrechnung {Pick(r, "2025", "2026")}
                Mitgliedsnummer {s.Reference}
                für Ihre {s.Product} berechnen wir {Amount(r, 60, 700)} €. Der Betrag wird per Lastschrift von {OwnIban} eingezogen.
                Vorstand {s.Person} · info@{s.Domain}
                """),
            new("letter", Notice, (s, r, to) => $"""
                {s.Name}
                {to}
                Einladung zur Mitgliederversammlung am {Date(r)}
                Mitgliedsnummer {s.Reference}
                Tagesordnung: Bericht des Vorstands, Kassenbericht, Entlastung, Wahlen, Verschiedenes.
                Mit sportlichen Grüßen {s.Person}, www.{s.Domain}
                """),
        ],
    };

    private static string[] ShopItems(Sender s) => s.Family switch
    {
        _ when s.Product.StartsWith("Bücher") => ["Roman Taschenbuch", "Kochbuch", "Hörbuch CD", "Kalender", "Kinderbuch", "Reiseführer"],
        _ when s.Product == "Elektronik" => ["USB-C Kabel", "Ladegerät 65 W", "Funkmaus", "Monitorhalterung", "Powerbank", "Speicherkarte 128 GB"],
        _ when s.Product == "Gartenbedarf" => ["Rasensamen", "Blumenerde 40 l", "Gartenschlauch", "Rosenschere", "Pflanzkübel", "Dünger"],
        _ => ["Regal", "Stuhl", "Tisch", "Lampe", "Teppich", "Kissen"],
    };

    // ----- the corpus -----------------------------------------------------------------------------------

    /// <summary><paramref name="count"/> letters of <paramref name="sender"/>, kinds in turn, with the given noise per letter.</summary>
    public static List<Letter> LettersOf(Sender sender, int count, Random r, Func<int, int> noise)
    {
        var kinds = Kinds[sender.Family];
        var letters = new List<Letter>(count);
        // the first letter of a sender is the most common kind (its invoice); the others follow at random
        for (var i = 0; i < count; i++)
        {
            var kind = i == 0 ? kinds[0] : kinds[r.Next(kinds.Length)];
            var text = kind.Write(sender, r, Recipients[r.Next(Recipients.Length)]);
            var level = noise(i);
            letters.Add(new Letter(sender.Id, sender.Family, kind.Name, kind.TypeId, level, Scan(text, level, r)));
        }

        return letters;
    }

    /// <summary>
    /// What a scan makes of a letter: 0 = a born-digital PDF (the text as it is), 1 = a good scan (a few letters misread),
    /// 2 = a poor one (more misread letters, words lost, lines run together, the letterhead often lost entirely).
    /// </summary>
    public static string Scan(string text, int level, Random r)
    {
        if (level == 0) { return text; }

        var lines = text.Replace("\r", string.Empty).Split('\n').ToList();
        if (level >= 2 && lines.Count > 3 && r.NextDouble() < 0.5)
        {
            lines.RemoveAt(0); // the logo line
        }

        var charRate = level == 1 ? 0.015 : 0.05;
        var dropRate = level == 1 ? 0.0 : 0.08;
        var output = new StringBuilder();
        foreach (var line in lines)
        {
            var words = line.Split(' ');
            var kept = new List<string>(words.Length);
            foreach (var word in words)
            {
                if (word.Length > 0 && r.NextDouble() < dropRate) { continue; }
                kept.Add(Misread(word, charRate, r));
            }

            output.Append(string.Join(' ', kept));
            output.Append(level >= 2 && r.NextDouble() < 0.25 ? ' ' : '\n');
        }

        return output.ToString();
    }

    private static readonly (string From, string To)[] Confusions =
    [
        ("l", "I"), ("I", "l"), ("rn", "m"), ("m", "rn"), ("ü", "u"), ("ä", "a"), ("ö", "o"), ("e", "c"), ("c", "e"), ("g", "q"),
        ("0", "O"), ("O", "0"), ("1", "l"), ("5", "S"), ("8", "B"), ("h", "b"), ("n", "u"), ("ß", "B"), ("t", "f"), ("i", "j"),
    ];

    private static string Misread(string word, double rate, Random r)
    {
        if (rate == 0 || word.Length == 0) { return word; }
        var sb = new StringBuilder(word.Length + 2);
        for (var i = 0; i < word.Length;)
        {
            if (r.NextDouble() < rate)
            {
                var options = Confusions.Where(c => string.CompareOrdinal(word, i, c.From, 0, c.From.Length) == 0).ToList();
                if (options.Count > 0)
                {
                    var c = options[r.Next(options.Count)];
                    sb.Append(c.To);
                    i += c.From.Length;
                    continue;
                }

                if (r.NextDouble() < 0.3) { i++; continue; } // a letter lost
            }

            sb.Append(word[i]);
            i++;
        }

        return sb.ToString();
    }

    // ----- small helpers --------------------------------------------------------------------------------

    private static string Pick(Random r, params string[] options) => options[r.Next(options.Length)];

    private static string Digits(Random r, int length)
    {
        var sb = new StringBuilder(length);
        sb.Append((char)('1' + r.Next(9)));
        for (var i = 1; i < length; i++) { sb.Append((char)('0' + r.Next(10))); }
        return sb.ToString();
    }

    private static string Amount(Random r, double min, double max)
        => (min + r.NextDouble() * (max - min)).ToString("0.00", CultureInfo.GetCultureInfo("de-DE"));

    private static string Date(Random r) => $"{r.Next(1, 29):00}.{r.Next(1, 13):00}.{r.Next(2025, 2027)}";

    private static string Month(Random r) => $"{r.Next(1, 13):00}/{r.Next(2025, 2027)}";

    private static string CityName(Sender s) => s.City[(s.City.IndexOf(' ') + 1)..];

    private static string Lines(Random r, string[] pool, int max = 3)
    {
        var count = r.Next(1, Math.Min(max, pool.Length) + 1);
        return string.Join('\n', pool.OrderBy(_ => r.Next()).Take(count).Select(p => $"{p}    {Amount(r, 1, 200)} €"));
    }

    private static string Tax(Sender s, int suffix)
    {
        var d = s.Reference.Replace(" ", string.Empty);
        return $"{d[..3]}/{d[3..7]}/{d[^3..]}{suffix}";
    }

    private static string MakeReference(Random r) => Digits(r, 4) + " " + Digits(r, 3) + " " + Digits(r, 3);

    private static string MakeVat(Random r) => "DE " + Digits(r, 3) + " " + Digits(r, 3) + " " + Digits(r, 3);

    /// <summary>A German IBAN with valid check digits (ISO 13616) for a random bank code and account.</summary>
    private static string MakeIban(Random r)
    {
        var bban = Digits(r, 8) + Digits(r, 10);
        var check = 98 - (int)(BigInteger.Parse(bban + "131400") % 97);
        var iban = $"DE{check:00}{bban}";
        return string.Join(' ', Enumerable.Range(0, (iban.Length + 3) / 4).Select(i => iban.Substring(i * 4, Math.Min(4, iban.Length - i * 4))));
    }
}
