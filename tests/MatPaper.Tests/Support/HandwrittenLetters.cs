using MatPaper.Services.Recognition;

namespace MatPaper.Tests.Support;

/// <summary>
/// Letters written by hand the way real ones are set: telephone and power bills, insurance, tax office, bank, doctor, till receipts, a web shop, English hosting
/// invoices. They keep the readers honest where the generator (<see cref="SyntheticLetters.Household"/>) only repeats its own patterns. People, companies, numbers
/// and accounts are invented.
/// </summary>
public static class HandwrittenLetters
{
    /// <summary>What a person would enter; null means that the letter does not say it.</summary>
    public sealed record Letter(string Name, string Text)
    {
        public string? Date { get; init; }
        public string? Type { get; init; }

        /// <summary>The words the title must have.</summary>
        public string[] Title { get; init; } = [];
        public double? Gross { get; init; }
        public double? Net { get; init; }
        public double? Tax { get; init; }
        public string? Number { get; init; }
        public string? Due { get; init; }
        public string? Iban { get; init; }
        public string? VatId { get; init; }

        /// <summary>The papers whose total nobody asks for (a statement, a contract).</summary>
        public bool HasNoTotal { get; init; }

        /// <summary>The letter as it comes in from the scanner of the invented household.</summary>
        public RecognitionInput Input => new() { Text = Text, FileName = "Scan_0001", Title = "Scan_0001", Today = new DateTime(2026, 6, 1), Recipients = SyntheticLetters.Household.Profiles, Types = SyntheticLetters.Household.Types };
    }

    /// <summary>The names of the letters a test asks about.</summary>
    public static TheoryData<string> Names(Func<Letter, bool>? which = null)
    {
        var names = new TheoryData<string>();
        foreach (var letter in All.Where(which ?? (_ => true))) { names.Add(letter.Name); }
        return names;
    }

    public static Letter Get(string name) => All.Single(l => l.Name == name);

    public static IReadOnlyList<Letter> All { get; } =
    [
        new("mobile phone bill", """
            Fernsprech Deutschland GmbH, Postfach 30 04 24, 53184 Bonn

            Herrn
            Max Mustermann
            Lindenweg 12
            50667 Köln

            Datum               14.03.2026
            Seite               1 von 4
            Kundennummer        2345678901
            Rechnungsnummer     77 1234 5678 9012
            Buchungskonto       2345 678 901
            Fragen zur Rechnung 0800 33 01000

            Ihre Mobilfunk-Rechnung für März 2026

            Guten Tag Herr Mustermann,

            die Rechnung im Überblick
            Monatliche Beträge                       34,95
            Einmalige Beträge                         2,82
            Summe der Beträge (netto)                37,77
            Umsatzsteuer 19 % auf 37,77 €             7,18
            Rechnungsbetrag                          44,95 €

            Der Rechnungsbetrag wird nicht vor dem 7. Tag nach Zugang der Rechnung von Ihrem Konto
            DE89 3704 0044 0532 0130 00 abgebucht.

            Fernsprech Deutschland GmbH, Landgrabenweg 151, 53227 Bonn, USt-IdNr.: DE122334456
            Bank: Beispielbank, IBAN: DE28 3701 0050 0012 3456 78
            Rechnungsnummer 77 1234 5678 9012   Seite 2 von 4
            Einzelpositionen   01.02.2026 - 28.02.2026
            Roaming EU          3,20
            Summe Roaming       3,20
            """)
        { Date = "2026-03-14", Type = "Rechnung", Title = ["Mobilfunk", "März"], Gross = 44.95, Net = 37.77, Tax = 7.18, Number = "77 1234 5678 9012", Iban = "DE28370100500012345678", VatId = "DE122334456" },

        new("yearly power bill", """
            Stadtwerke Musterhausen GmbH
            Werkstraße 1 · 50999 Musterhausen

            Familie Mustermann
            Lindenweg 12
            50667 Köln

            Vertragskonto: 4001 2233 44
            Rechnungsnummer: 9002458812
            Musterhausen, 27. Januar 2026

            Ihre Jahresabrechnung Strom für den Zeitraum 01.01.2025 bis 31.12.2025

            Sehr geehrte Damen und Herren,
            Ihr Verbrauch: 3.214 kWh   Zählerstand am 31.12.2025: 48.120

            Arbeitspreis   3.214 kWh x 28,50 ct/kWh        915,99 €
            Grundpreis     365 Tage                        129,28 €
            Summe netto                                  1.045,27 €
            Umsatzsteuer 19 %                              198,60 €
            Rechnungsbetrag                              1.243,87 €
            abzüglich geleisteter Abschläge             -1.100,00 €
            Noch zu zahlen                                 143,87 €

            Bitte überweisen Sie den Betrag von 143,87 € bis zum 13.02.2026.
            Ihr neuer Abschlag beträgt ab dem 01.03.2026 monatlich 104,00 €.

            Bankverbindung: IBAN DE31 4401 0046 1234 5678 90   USt-IdNr. DE812345673
            """)
        { Date = "2026-01-27", Type = "Rechnung", Title = ["Jahresabrechnung", "Strom"], Gross = 1243.87, Net = 1045.27, Tax = 198.60, Number = "9002458812", Due = "2026-02-13", Iban = "DE31440100461234567890", VatId = "DE812345673" },

        new("car insurance premium", """
            Sicher & Gut Versicherung AG
            80331 München
            Sicher & Gut Versicherung AG, Prämienplatz 1, 80331 München
            Herrn Max Mustermann
            Lindenweg 12
            50667 Köln
            Ihr Ansprechpartner: Frau Schaden
            Telefon: 089 / 55 44 330
            Versicherungsschein-Nr.: K 4711.8822.01
            München, 05.12.2025
            Beitragsrechnung zu Ihrer Kfz-Versicherung
            Sehr geehrter Herr Mustermann,
            für den Zeitraum vom 01.01.2026 bis 31.12.2026 berechnen wir Ihnen:
            Kfz-Haftpflicht 268,40 EUR
            Teilkasko 78,12 EUR
            Beitrag inkl. 19 % Versicherungsteuer 412,36 EUR
            Der Beitrag ist am 01.01.2026 fällig. Wir buchen ihn von dem uns bekannten Konto ab.
            Mit freundlichen Grüßen
            """)
        { Date = "2025-12-05", Type = "Rechnung", Title = ["Beitragsrechnung", "Kfz"], Gross = 412.36, Due = "2026-01-01" },

        new("income tax assessment", """
            Finanzamt Köln-Mitte
            Steuernummer 214/5071/3388
            (Bitte bei Rückfragen angeben)
            50667 Köln
            Blaubach 7
            Telefon 0221 92400-0
            12.06.2025
            Herrn
            Max Mustermann
            Lindenweg 12
            50667 Köln

            Bescheid für 2024 über
            Einkommensteuer
            und Solidaritätszuschlag

            Festsetzung
            Der Bescheid ist nach § 165 Abs. 1 Satz 2 AO teilweise vorläufig.
            Einkommensteuer Solidaritätszuschlag
            Festgesetzt werden 8.412,00 € 0,00 €
            ab Steuerabzug vom Lohn 9.120,00 € 0,00 €
            verbleibende Steuer -708,00 € 0,00 €
            Das Guthaben von 708,00 € wird erstattet auf das Konto mit der IBAN DE89 3704 0044 0532 0130 00.
            Rechtsbehelfsbelehrung
            Die Festsetzung kann mit dem Einspruch angefochten werden.
            Form.-Nr. 005231 St 2024 Stand 11.2024
            """)
        { Date = "2025-06-12", Type = "Bescheid", Title = ["Bescheid", "2024", "Einkommensteuer"], HasNoTotal = true },

        new("property levies", """
            Stadt Bergheim
            Der Bürgermeister
            Kämmerei - Abt. Steuern
            Stadt Bergheim, 50126 Bergheim
            Domstadt Immobilien UG (haftungsbeschränkt)
            Hafenstraße 8
            50678 Köln
            Auskunft erteilt: Frau Zins, Zimmer 114
            Kassenzeichen: 01.234567.8
            Ihr Schreiben vom 08.12.2025
            Datum: 15.01.2026
            Bescheid über Grundbesitzabgaben 2026
            Objekt: Werkstraße 4, 50126 Bergheim
            Sehr geehrte Damen und Herren,
            für das oben genannte Objekt werden festgesetzt:
            Grundsteuer B    612,40 EUR
            Abfallgebühren    284,16 EUR
            Fälligkeiten: 15.02.2026 224,14 EUR, 15.05.2026 224,14 EUR, 15.08.2026 224,14 EUR, 15.11.2026 224,14 EUR
            Rechtsbehelfsbelehrung: Gegen diesen Bescheid kann innerhalb eines Monats Klage erhoben werden.
            """)
        { Date = "2026-01-15", Type = "Bescheid", Title = ["Bescheid", "Grundbesitzabgaben", "2026"], HasNoTotal = true },

        new("bank statement", """
            Sparkasse Musterstadt                         Kontoauszug 3/2026
            BIC MUSTDEFFXXX                               Seite 1 von 2
            Girokonto 1234567, DE89 3704 0044 0532 0130 00
            Herrn Max Mustermann, Lindenweg 12, 50667 Köln
            Kontostand am 27.02.2026, Auszug Nr. 2                       2.114,20
            Datum   Erläuterung                                          Betrag
            02.03.2026 Lastschrift Miete Wohnbau Domstadt eG                -890,00
            05.03.2026 Rechnung 4711 Elektro Funke GmbH                     -119,00
            27.03.2026 Gehalt Mustermann IT GmbH                           3.150,00
            Kontostand am 31.03.2026 um 20:03 Uhr                         4.255,20
            """)
        { Date = "2026-03-31", Type = "Kontoauszug", Title = ["Kontoauszug"], HasNoTotal = true },

        new("till receipt", """
            REWO Markt Krause oHG
            Hauptstr. 12
            50733 Köln
            UID Nr.: DE267890126
                                          EUR
            BIO BANANEN                  1,89 B
            0,842 kg x 1,99 EUR/kg
            VOLLMILCH 3,5%               2,38 B
             2 Stk x    1,19
            SPUELMITTEL                  1,45 A
            PFAND 0,25 EUR               0,25 A *
            --------------------------------------
            SUMME               EUR      5,97
            ======================================
            Geg. Bar            EUR     10,00
            Rückgeld Bar        EUR      4,03
            Steuer  %      Netto   Steuer   Brutto
            A= 19,0%        1,43     0,27     1,70
            B=  7,0%        3,99     0,28     4,27
            Gesamtbetrag    5,42     0,55     5,97
            14.03.2026   18:42   Bon-Nr.:4711
            Markt:0815   Kasse:3   Bed.:121212
            Vielen Dank für Ihren Einkauf
            """)
        { Date = "2026-03-14", Type = "Rechnung", Gross = 5.97, Net = 5.42, Tax = 0.55, VatId = "DE267890126" },

        new("fuel receipt", """
            Tankstelle Nordring
            Inh. Petra Beispiel
            Nordring 200, 50733 Köln
            Beleg-Nr. 7712/003   02.04.26 07:58
            *Zp 03 Super E10
            41,37 l   1,739 EUR/l
            Total EUR 71,94
            Girocard EUR 71,94
            MwSt 19,00% 11,49  Netto 60,45
            Danke und gute Fahrt!
            """)
        { Date = "2026-04-02", Type = "Rechnung", Gross = 71.94, Net = 60.45, Tax = 11.49, Number = "7712/003" },

        new("web shop invoice", """
            Regenwald EU S.a r.l., Niederlassung Deutschland
            Rechnung
            Bezahlt
            Zahlungsreferenznummer 2fKx81LmQ
            Verkauft von Regenwald EU S.a r.l.
            USt-IdNr. DE300456788
            Rechnungsdatum/Lieferdatum 14 März 2026
            Rechnungsnummer DE61ABCD7XY2I
            Zahlbetrag 59,90 €
            MUSTERMANN IT GMBH
            LINDENWEG 12
            KÖLN, 50667
            DE
            Rechnungsadresse Lieferadresse Verkauft von
            Mustermann IT GmbH Max Mustermann Regenwald EU S.a r.l.
            Bestellinformationen
            Bestelldatum 12 März 2026
            Bestellnummer 304-1234567-7654321
            Rechnungsdetails
            Beschreibung Menge Stückpreis USt. % Stückpreis Zwischensumme
            (ohne USt.) (inkl. USt.) (inkl. USt.)
            USB-C Dockingstation 1 50,34 € 19% 59,90 € 59,90 €
            ASIN: B0ABCDEFGH
            Versandkosten 0,00 € 0,00 € 0,00 €
            Gesamtpreis 59,90 €
            USt. % Zwischensumme USt.
            (ohne USt.)
            19% 50,34 € 9,56 €
            USt. Gesamt 50,34 € 9,56 €
            """)
        { Date = "2026-03-14", Type = "Rechnung", Title = ["Rechnung", "DE61ABCD7XY2I"], Gross = 59.90, Net = 50.34, Tax = 9.56, Number = "DE61ABCD7XY2I", VatId = "DE300456788" },

        new("hosting invoice", """
            Cloudhorst Inc.
            101 Harbor Drive, Floor 6
            Boston, MA 02110
            Invoice
            Final invoice for the February 2026 billing period

            From                          Details
            Cloudhorst Inc.               Invoice number: 512345678
            101 Harbor Drive              Date of issue: March 1, 2026
                                          Payment due on: March 1, 2026
            For
            Mustermann IT GmbH
            VAT ID: DE455667780

            Summary
            Total usage charges           $20.34
            Subtotal                      $20.34
            VAT DE (19.00%)               $3.86
            Total due                     $24.20
            If you have a credit card on file, it will be automatically charged within 24 hours.
            """)
        { Date = "2026-03-01", Type = "Rechnung", Title = ["invoice", "2026"], Gross = 24.20, Net = 20.34, Tax = 3.86, Number = "512345678", Due = "2026-03-01" },

        new("web services invoice", """
            Rainwood Web Services EMEA SARL
            VAT Invoice
            Account number: 123456789012
            Bill to Address: Mustermann IT GmbH, Lindenweg 12, Koeln, 50667, DE
            Invoice Summary
            VAT Invoice Number: EUINDE26-118822
            VAT Invoice Date: April 2, 2026
            TOTAL AMOUNT USD 12.47
            TOTAL VAT USD 1.99
            This invoice is for the billing period March 1 - March 31, 2026
            Summary
            Service charges USD 10.48
            VAT - 19% USD 1.99
            Total for this invoice USD 12.47
            """)
        { Date = "2026-04-02", Type = "Rechnung", Title = ["Invoice"], Gross = 12.47, Net = 10.48, Tax = 1.99, Number = "EUINDE26-118822" },

        new("second reminder", """
            Sanitär Rohrbach
            Wasserweg 14, 50259 Pulheim

            Mustermann IT GmbH
            Lindenweg 12
            50667 Köln
                                                              Pulheim, den 20.01.2026
            2. Mahnung
            Sehr geehrte Damen und Herren,
            leider konnten wir auf unsere Rechnung Nr. 2025-118 vom 14.11.2025 über 1.190,00 EUR noch keinen Zahlungseingang feststellen.
            Rechnungsbetrag 1.190,00 EUR
            Mahngebühren 5,00 EUR
            Gesamtforderung 1.195,00 EUR
            Wir bitten Sie, den Betrag bis spätestens 03.02.2026 auf unser Konto IBAN DE12 5004 0000 0987 6543 21 zu überweisen.
            Sollte sich Ihre Zahlung mit diesem Schreiben überschnitten haben, betrachten Sie es bitte als gegenstandslos.
            """)
        { Date = "2026-01-20", Type = "Mahnung", Title = ["Mahnung"], Gross = 1195, Number = "2025-118", Due = "2026-02-03", Iban = "DE12500400000987654321" },

        new("craftsman's invoice", """
            Dachdeckerei Ziegler
            Meisterbetrieb
            Firstweg 6
            50126 Bergheim
            Domstadt Immobilien UG (haftungsbeschränkt)
            Hafenstraße 8
            50678 Köln
            Rechnung
            Rechnungs-Nr.: 26-0147
            Kunden-Nr.: 10233
            Bearbeiter: D. Ziegler
            Datum: 09.04.2026
            Leistungsdatum: 02.04.2026
            Bauvorhaben: Lindenweg 12, Dachrinne
            Pos Menge Einh. Bezeichnung E-Preis G-Preis
            1 6,50 Std Facharbeiter 58,00 377,00
            2 12,00 m Dachrinne Zink 24,90 298,80
            3 1,00 psch Anfahrt 45,00 45,00
            Summe Netto 720,80 €
            zzgl. 19,00 % MwSt. 136,95 €
            Gesamtbetrag 857,75 €
            Im Gesamtbetrag sind Lohnkosten in Höhe von 502,18 € brutto enthalten (§ 35a EStG).
            Zahlbar innerhalb von 10 Tagen ohne Abzug.
            Steuernummer 203/5118/2233   IBAN: DE47 7002 0270 0043 2198 76
            """)
        { Date = "2026-04-09", Type = "Rechnung", Title = ["Rechnung", "26-0147"], Gross = 857.75, Net = 720.80, Tax = 136.95, Number = "26-0147", Due = "2026-04-19", Iban = "DE47700202700043219876" },

        new("cost estimate", """
            Elektro Funke GmbH · Stromgasse 3 · 50823 Köln
            Frau
            Erika Mustermann
            Lindenweg 12
            50667 Köln
            Köln, 11.02.2026
            Kostenvoranschlag Nr. 26-041
            Erneuerung der Elektroverteilung
            Sehr geehrte Frau Mustermann,
            vielen Dank für Ihre Anfrage vom 03.02.2026. Wir unterbreiten Ihnen folgendes freibleibendes Angebot:
            1 Unterverteilung 3-reihig 420,00
            2 FI-Schutzschalter 4 Stk 260,00
            Nettosumme 680,00 €
            MwSt. 19 % 129,20 €
            Angebotssumme 809,20 €
            An dieses Angebot halten wir uns bis zum 31.03.2026 gebunden.
            """)
        { Date = "2026-02-11", Type = "Angebot", Title = ["Kostenvoranschlag", "26-041"], Gross = 809.20, Net = 680, Tax = 129.20 },

        new("order confirmation", """
            Möbelstadt Direkt GmbH
            Auftragsbestätigung
            Auftragsnummer Kundennummer Datum
            A-2026-55120 338812 18.02.2026
            Rechnungsadresse
            Erika Mustermann
            Lindenweg 12
            50667 Köln
            vielen Dank für Ihre Bestellung vom 17.02.2026.
            Artikel Menge Preis
            Stuhl Oslo 4 316,00 €
            Lieferkosten 29,90 €
            Gesamtsumme inkl. MwSt. 345,90 €
            Voraussichtliche Lieferung: 09.03.2026
            """)
        { Date = "2026-02-18", Type = "Auftragsbestätigung", Title = ["Auftragsbestätigung"], Gross = 345.90 },

        new("delivery note", """
            Bücherwurm Versand GmbH
            Lieferschein
            Lieferschein-Nr.: 5521908
            Lieferscheindatum: 23.02.2026
            Auftrags-Nr.: 88123
            Bestellung vom: 20.02.2026
            Lieferadresse: Max Mustermann, Lindenweg 12, 50667 Köln
            Rechnungsadresse: Mustermann IT GmbH, Lindenweg 12, 50667 Köln
            Pos. Artikelnr. Bezeichnung Menge
            1 978-3-000 Taschenbuch 2
            Die Rechnung erhalten Sie per E-Mail.
            Ware vollständig erhalten: ________________
            """)
        { Date = "2026-02-23", Type = "Lieferschein", Title = ["Lieferschein"], HasNoTotal = true },

        new("tenancy agreement", """
            Mietvertrag über Wohnraum
            Zwischen
            Domstadt Immobilien UG (haftungsbeschränkt), Hafenstraße 8, 50678 Köln - Vermieter -
            und
            Frau Petra Beispiel, geboren am 14.05.1988, Rosenweg 77, 51065 Köln - Mieterin -
            wird folgender Vertrag geschlossen:
            § 1 Mieträume
            Vermietet wird die Wohnung im 2. OG, Werkstraße 4, 50126 Bergheim.
            § 2 Mietzeit
            Das Mietverhältnis beginnt am 01.03.2026 und läuft auf unbestimmte Zeit.
            § 3 Miete
            Die Grundmiete beträgt monatlich 640,00 €. Vorauszahlung Betriebskosten 180,00 €.
            Die Kaution beträgt 1.920,00 €.
            § 17 Salvatorische Klausel
            Änderungen dieses Vertrages bedürfen der Schriftform.
            Köln, den 02.02.2026
            Vermieter    Mieterin
            """)
        { Date = "2026-02-02", Type = "Vertrag", Title = ["Mietvertrag"], HasNoTotal = true },

        new("cancellation confirmed", """
            Funknetz Mobil AG, Netzallee 4, 40547 Düsseldorf
            Max Mustermann
            Lindenweg 12
            50667 Köln
            Datum 19.03.2026
            Kundennummer 88120034
            Wir bestätigen Ihre Kündigung
            Hallo Max Mustermann,
            Ihre Kündigung vom 16.03.2026 haben wir erhalten. Ihr Vertrag endet am 30.06.2026.
            Ihre letzte Rechnung erhalten Sie im Juli 2026.
            """)
        { Date = "2026-03-19", Type = null, Title = ["Kündigung"], HasNoTotal = true },

        new("doctor's bill", """
            Hautarztpraxis Dr. med. Ulla Derma
            Privatliquidation
            Herrn Max Mustermann
            Lindenweg 12
            50667 Köln
            Rechnungsnummer 2026/00417
            Rechnungsdatum 03.03.2026
            Patient: Max Mustermann, geb. 04.07.1979
            Diagnose: L20.9
            Für meine ärztlichen Leistungen erlaube ich mir zu berechnen:
            Datum GOÄ Leistung Faktor Betrag
            12.01.2026 1 Beratung 2,3 10,72
            12.01.2026 7 Untersuchung 2,3 21,45
            26.01.2026 5 Symptombezogene Untersuchung 2,3 10,72
            Rechnungsbetrag: 42,89 EUR
            Bitte überweisen Sie den Betrag bis zum 02.04.2026 unter Angabe der Rechnungsnummer.
            IBAN DE93 1005 0000 1122 3344 55
            """)
        { Date = "2026-03-03", Type = "Rechnung", Title = ["liquidation", "2026/00417"], Gross = 42.89, Number = "2026/00417", Due = "2026-04-02", Iban = "DE93100500001122334455" },

        new("payslip", """
            Mustermann IT GmbH * Lindenweg 12 * 50667 Köln
            Abrechnung der Brutto/Netto-Bezüge für März 2026
            Personal-Nr. Geburtsdatum Steuerklasse Eintritt
            00012 04.07.1979 3 01.04.2015
            Max Mustermann
            Sozialversicherungsnummer 53 040779 M 128
            Gesamtbrutto 4.800,00
            Gesetzliches Netto 3.150,00
            Auszahlungsbetrag 3.150,00
            """)
        { Date = null, Type = null, HasNoTotal = true },

        new("invoice cancelled", """
            Technikhaus Online GmbH
            Chipstraße 12, 90402 Nürnberg
            Mustermann IT GmbH
            Lindenweg 12
            50667 Köln
            Rechnungskorrektur
            Belegnummer: GS-2026-0087
            Belegdatum: 17.03.2026
            zur Rechnung RE-2026-1441 vom 02.03.2026
            1 Funkmaus Retoure -29,41 €
            Nettobetrag -29,41 €
            19 % USt -5,59 €
            Gutschriftsbetrag -35,00 €
            Der Betrag wird Ihrem Konto gutgeschrieben.
            """)
        { Date = "2026-03-17", Type = "Rechnung", Title = ["Rechnungskorrektur"], Gross = -35, Net = -29.41, Tax = -5.59, Number = "GS-2026-0087" },

        new("small business", """
            Yogastudio Atempause
            Inh. Lea Ruhe, Stilleweg 3, 50674 Köln
            RECHNUNG
            Erika Mustermann
            Lindenweg 12, 50667 Köln
            Nr. 118 vom 5. Februar 2026
            10er-Karte Hatha Yoga     150,- €
            Gesamt     150,- €
            Als Kleinunternehmerin im Sinne von § 19 UStG berechne ich keine Umsatzsteuer.
            """)
        { Date = "2026-02-05", Type = "Rechnung", Title = ["Rechnung", "118"], Gross = 150, Number = "118" },

        new("hotel bill with two rates", """
            Hotel Seeblick, Uferstraße 1, 78462 Konstanz
            Rechnung 88217
            Firma Mustermann IT GmbH, Lindenweg 12, 50667 Köln
            Anreise 10.03.2026 Abreise 12.03.2026 Zimmer 214
            Konstanz, 12.03.2026
            10.03.2026 Übernachtung 107,00
            11.03.2026 Übernachtung 107,00
            11.03.2026 Frühstück 23,80
            Gesamtbetrag EUR 237,80
            MwSt-Satz Netto MwSt Brutto
            7,00 % 200,00 14,00 214,00
            19,00 % 20,00 3,80 23,80
            Betrag dankend erhalten: Kreditkarte
            """)
        { Date = "2026-03-12", Type = "Rechnung", Title = ["Rechnung", "88217"], Gross = 237.80, Net = 220, Tax = 17.80, Number = "88217" },

        new("insurance policy", """
            Haftpflichtkasse Mittelstadt VVaG
            Versicherungsschein
            zur Privat-Haftpflichtversicherung
            Nummer 12-3456789-0
            Versicherungsnehmer Max Mustermann, Lindenweg 12, 50667 Köln
            Versicherungsbeginn 01.04.2026, 12 Uhr
            Versicherungsablauf 01.04.2027, 12 Uhr
            Versicherungssumme 50.000.000 €
            Jahresbeitrag 68,90 €
            Darmstadt, den 16.03.2026
            """)
        { Date = "2026-03-16", Type = "Vertrag", Title = ["Versicherungsschein"], HasNoTotal = true },

        new("bill of an English utility", """
            Thameside Energy Ltd
            Your electricity bill
            Bill date: 14 March 2026
            Account number: 850 012 345 678
            Billing period: 10 Dec 2025 to 9 Mar 2026
            Mr Max Mustermann
            Flat 2, 14 Rose Lane, London
            Electricity charges £80.11
            VAT at 5% £4.01
            Total amount due £84.12
            Please pay by 28 March 2026
            """)
        { Date = "2026-03-14", Type = "Rechnung", Title = ["bill"], Gross = 84.12, Net = 80.11, Tax = 4.01, Due = "2026-03-28" },

        new("broadcasting fee", """
            Beitragsservice Rundfunk, 50656 Köln
            Max Mustermann
            Lindenweg 12
            50667 Köln
            Beitragsnummer 412 345 678
            Köln, 02.01.2026
            Zahlung der Rundfunkbeiträge
            Sehr geehrter Herr Mustermann,
            für den Zeitraum 01.2026 bis 03.2026 ist der Rundfunkbeitrag von 55,08 EUR am 15.02.2026 fällig.
            """)
        { Date = "2026-01-02", Type = null, Title = ["Rundfunkbeiträge"], Due = "2026-02-15", HasNoTotal = true },

        new("pension information", """
            Deutsche Altersvorsorge Bund
            10704 Berlin
            Herrn
            Max Mustermann
            Lindenweg 12
            50667 Köln
            Versicherungsnummer 53 040779 M 128
            Berlin, 27.08.2025
            Ihre Renteninformation 2025
            Sehr geehrter Herr Mustermann,
            in dieser Renteninformation haben wir die für Sie vom 01.08.1995 bis zum 31.12.2024 gespeicherten Daten berücksichtigt.
            Die Regelaltersrente würde am 01.08.2046 beginnen.
            """)
        { Date = "2025-08-27", Type = null, Title = ["Renteninformation", "2025"], HasNoTotal = true },

        new("drawn column by column", """
            Glasfaser Nord eG
            Lichtleiterstraße 1 · 24103 Kiel
            Mustermann IT GmbH
            Lindenweg 12
            50667 Köln
            Rechnungsnummer
            Kundennummer
            Rechnungsdatum
            Fälligkeitsdatum
            GN-260311
            55120
            11.03.2026
            25.03.2026
            Rechnung
            Internet 1000
            Statische IP-Adresse
            59,00 €
            5,00 €
            Nettobetrag
            Umsatzsteuer 19 %
            Gesamtbetrag
            64,00 €
            12,16 €
            76,16 €
            Bankverbindung DE59 3705 0198 1900 4455 66
            """)
        { Date = "2026-03-11", Type = "Rechnung", Title = ["Rechnung", "GN-260311"], Gross = 76.16, Net = 64, Tax = 12.16, Number = "GN-260311", Due = "2026-03-25", Iban = "DE59370501981900445566" },

        new("invoice in instalments", """
            Technikhaus Online GmbH
            Rechnung Nr. 710023
            Nürnberg, den 14.03.2026
            Herrn Max Mustermann
            Notebook 14 Zoll 1.199,00
            Gesamtsumme 1.199,00 €
            darin enthaltene MwSt 191,43 €
            zu zahlen in 12 Raten zu je 99,92 €
            erste Rate fällig am 01.04.2026
            """)
        { Date = "2026-03-14", Type = "Rechnung", Title = ["Rechnung", "710023"], Gross = 1199, Net = 1007.57, Tax = 191.43, Number = "710023", Due = "2026-04-01" },

        new("request for a quote", """
            Mustermann IT GmbH
            Lindenweg 12, 50667 Köln
            Elektro Funke GmbH
            Stromgasse 3
            50823 Köln
            Köln, 6. Mai 2026
            Anfrage Netzwerkverkabelung Büro
            Sehr geehrte Damen und Herren,
            wir bitten um ein Angebot für die Verkabelung von zwölf Arbeitsplätzen bis zum 20.05.2026.
            """)
        { Date = "2026-05-06", Type = "Anfrage", Title = ["Anfrage", "Netzwerkverkabelung"], HasNoTotal = true },

        new("service charges of the flat", """
            Hausverwaltung Grundstein GmbH
            Rheinallee 40 · 53173 Bonn

            Max Mustermann
            Lindenweg 12
            50667 Köln

                                                                    Bonn, 18.05.2026
                                                                    Objekt: Lindenweg 12, Whg. 07

            Nebenkostenabrechnung für den Zeitraum 01.01.2025 bis 31.12.2025

            Sehr geehrter Herr Mustermann,

            anbei erhalten Sie die Abrechnung der Betriebskosten.

            Kostenart                Gesamtkosten    Schlüssel    Ihr Anteil
            Grundsteuer                  2.418,00    72/980 qm        177,65
            Müllabfuhr                   3.112,40    2/28 Pers.       222,31
            Hausstrom                      884,12    1/14 WE           63,15
            Heizung laut Techem                                       812,40

            Summe Ihrer Kosten                                      1.275,51 €
            abzüglich Ihrer Vorauszahlungen                         1.140,00 €
            Nachzahlung                                               135,51 €

            Bitte überweisen Sie die Nachzahlung bis zum 18.06.2026 auf das Ihnen bekannte Konto.
            """)
        { Date = "2026-05-18", Type = null, Title = ["Nebenkostenabrechnung"], Due = "2026-06-18", HasNoTotal = true },

        new("fine for speeding", """
            Stadt Bergheim - Bußgeldstelle
            Postfach 11 20, 50101 Bergheim

            Frau
            Erika Mustermann
            Lindenweg 12
            50667 Köln

            Aktenzeichen: 512.44.017332.1
            Auskunft erteilt: Frau Muster, Zimmer 114
            Datum: 21.04.2026

            Bußgeldbescheid

            Sehr geehrte Frau Mustermann,

            Ihnen wird zur Last gelegt, am 02.03.2026 um 14:07 Uhr in Bergheim, B 55, als Führerin des PKW K-MM 4711 folgende
            Ordnungswidrigkeit begangen zu haben: Sie überschritten die zulässige Höchstgeschwindigkeit um 14 km/h.

            Geldbuße                 50,00 EUR
            Gebühr                   25,00 EUR
            Auslagen                  3,50 EUR
            Gesamtbetrag             78,50 EUR

            Der Betrag ist innerhalb von zwei Wochen nach Rechtskraft zu zahlen.
            Rechtsbehelfsbelehrung: Gegen diesen Bescheid können Sie innerhalb von zwei Wochen Einspruch einlegen.
            """)
        { Date = "2026-04-21", Type = "Bescheid", Title = ["Bußgeldbescheid"], Gross = 78.50 },

        new("credit card statement", """
            Direktbank Musterstadt AG

            Herrn Max Mustermann                          Kreditkartenabrechnung
            Lindenweg 12                                  Abrechnungsdatum 27.04.2026
            50667 Köln                                    Karte 4543 **** **** 1881

            Datum    Buchung   Verwendungszweck                         Betrag EUR
            31.03.   01.04.    Hotel Seeblick Ostseebad                  -238,00
            04.04.   06.04.    Tankstelle Beispiel, Köln                  -71,94
            11.04.   13.04.    BUCHHANDLUNG RECHNUNG 8841                 -24,90
            Neuer Saldo                                                  -334,84
            Der Betrag wird am 04.05.2026 von Ihrem Girokonto abgebucht.
            """)
        { Date = "2026-04-27", Type = "Kontoauszug", Title = ["Kreditkartenabrechnung"], Due = "2026-05-04", HasNoTotal = true },

        new("receipt of a software subscription", """
            Receipt
            Invoice number 9F3A2C71-0004
            Receipt number 2714-8890
            Date paid May 3, 2026
            Payment method Visa - 1881

            Cloudnote Ltd
            12 Mill Lane
            Cambridge CB2 1TN
            United Kingdom
            support@cloudnote.example

            Bill to
            Max Mustermann
            Lindenweg 12
            50667 Köln
            Germany

            €9.52 paid on May 3, 2026

            Description                         Qty   Unit price   Tax   Amount
            Cloudnote Personal                    1        €8.00   19%    €8.00
            May 3 - Jun 3, 2026
            Subtotal                                                      €8.00
            VAT - Germany (19% on €8.00)                                  €1.52
            Total                                                         €9.52
            Amount paid                                                   €9.52
            """)
        { Date = "2026-05-03", Type = "Rechnung", Gross = 9.52, Net = 8.00, Tax = 1.52, Number = "9F3A2C71-0004" },

        new("garage bill", """
            Autohaus Beispiel e.K.  Inh. Tom Schrauber
            Industriestr. 9 - 50126 Bergheim

            Mustermann IT GmbH
            Lindenweg 12
            50667 Köln                                   Rechnungs-Nr.:   R 260517
                                                         Auftrags-Nr.:    A 118820
                                                         Kunden-Nr.:      10442
                                                         Annahme:         04.05.2026
                                                         Rechnungsdatum:  06.05.2026
            Fahrzeug: Transporter  Kennzeichen: K-MI 200  Erstzulassung: 17.09.2021  km-Stand: 84.210

            RECHNUNG

            Arbeitsposition / Teil                  Menge     Einzel       Gesamt EUR
            Inspektion nach Herstellervorgabe        2,4      98,00           235,20
            Ölfilter                                 1        14,80            14,80
            Motoröl 5W-30                            6,5      12,90            83,85
            Lohn                                                               235,20
            Material                                                            98,65
            Nettosumme                                                         333,85
            19 % MwSt.                                                          63,43
            Gesamtbetrag                                                       397,28

            Zahlbar sofort ohne Abzug.  Sparkasse Musterstadt  IBAN DE90 5001 0517 0987 6543 21
            USt-IdNr. DE274183657
            """)
        { Date = "2026-05-06", Type = "Rechnung", Title = ["Rechnung"], Gross = 397.28, Net = 333.85, Tax = 63.43, Number = "R 260517", Iban = "DE90500105170987654321", VatId = "DE274183657" },

        new("donation receipt", """
            Hilfe im Veedel e.V., Kirchweg 3, 50735 Köln

            Familie
            Erika und Max Mustermann
            Lindenweg 12
            50667 Köln

            Bestätigung über Geldzuwendungen
            im Sinne des § 10b des Einkommensteuergesetzes

            Art der Zuwendung: Geldzuwendung/Mitgliedsbeitrag
            Betrag der Zuwendung in Ziffern: 120,00 EUR   in Buchstaben: einhundertzwanzig
            Tag der Zuwendung: 22.12.2025

            Wir sind wegen Förderung mildtätiger Zwecke nach dem Freistellungsbescheid des Finanzamtes Köln-Nord,
            StNr. 217/5953/0112, vom 03.02.2024 von der Körperschaftsteuer befreit.

            Köln, 15.01.2026
            (Unterschrift)
            """)
        { Date = "2026-01-15", Type = null, Title = ["Geldzuwendungen"], HasNoTotal = true },

        new("price increase of the electricity", """
            Rheinstrom Vertriebs GmbH | Postfach 41 02 | 50923 Köln

            Erika Mustermann
            Lindenweg 12
            50667 Köln

            Kundennummer: 70 114 582
            Vertragskonto: 200 881 340
            Köln, im April 2026

            Anpassung Ihres Strompreises zum 01.06.2026

            Guten Tag Frau Mustermann,

            zum 1. Juni 2026 ändern sich unsere Preise. Ihr Arbeitspreis steigt von 32,11 auf 34,05 Cent/kWh. Sie haben das
            Recht, den Vertrag ohne Einhaltung einer Frist zu kündigen. Ihre nächste Rechnung erhalten Sie im Januar 2027.
            """)
        { Date = null, Type = null, Title = ["Anpassung", "Strompreises"], HasNoTotal = true },

        new("progress invoice of a builder", """
            Bau & Boden Meyer GmbH, Kiesgrubenweg 14, 50374 Erftstadt

            Domstadt Immobilien UG (haftungsbeschränkt)
            Hafenstraße 8
            50678 Köln

            2. Abschlagsrechnung AR-26-0093                                    Erftstadt, den 30. April 2026
            Bauvorhaben: Dachsanierung Hafenstraße 8, 50678 Köln
            Auftrag vom 12.01.2026

            Leistungsstand bis 28.04.2026                 48.500,00 €
            abzgl. 1. Abschlagsrechnung AR-26-0051       -20.000,00 €
            Netto dieser Rechnung                         28.500,00 €
            19 % Umsatzsteuer                              5.415,00 €
            Zahlbetrag                                    33.915,00 €

            Zahlungsziel: 14 Tage. Bankverbindung: IBAN DE51 2004 1133 0812 3456 00, BIC BEISPDEFFXXX
            Geschäftsführer: Karl Meyer · Amtsgericht Köln HRB 40112 · USt-IdNr.: DE813302550
            """)
        { Date = "2026-04-30", Type = "Rechnung", Title = ["Abschlagsrechnung", "AR-26-0093"], Gross = 33915, Net = 28500, Tax = 5415, Number = "AR-26-0093", Due = "2026-05-14", Iban = "DE51200411330812345600", VatId = "DE813302550" },

        new("railway ticket", """
            Online-Ticket
            Musterbahn AG
            Einfache Fahrt, 1 Erwachsener, 2. Klasse
            Köln Hbf - Hamburg Hbf
            Gültigkeit: ab 14.05.2026
            Zahlungspositionen und Preis
            Kreditkartenzahlung                      Betrag    MwSt D 7%
            Fahrkarte Sparpreis                      49,90 €    3,26 €
            Summe                                    49,90 €    3,26 €
            Buchungsdatum: 28.04.2026  Auftragsnummer: QX7P4M
            Reservierung Wagen 24, Platz 61. Bitte führen Sie einen Lichtbildausweis mit.
            """)
        { Date = "2026-04-28", Type = null, HasNoTotal = true },

        new("reminder in English", """
            Greenfield Hosting Ltd
            1 Harbour Row, Dublin 2, Ireland

            Mustermann IT GmbH
            Lindenweg 12
            50667 Köln

            11 May 2026

            Payment reminder - invoice GH-20261

            Dear customer,

            according to our records invoice GH-20261 dated 10 April 2026 is still unpaid.

            Invoice         Date            Due date         Outstanding
            GH-20261        10 April 2026   24 April 2026    EUR 142.80

            Please settle the outstanding amount of EUR 142.80 within 7 days. If you have already paid, please disregard this letter.
            """)
        { Date = "2026-05-11", Type = "Mahnung", Title = ["reminder", "GH-20261"], Gross = 142.80, Number = "GH-20261", Due = "2026-05-18" },

        new("pharmacy receipt", """
            Rosen-Apotheke
            Inh. Anna Beispiel e.Kfr.
            Neusser Platz 2, 50670 Köln
            Tel. 0221 7302211
            ------------------------------
            Ibu 400 20 St.         4,95 2
            Pflaster               3,49 1
            Zuzahlung Rezept       5,00 0
            ------------------------------
            Summe                 13,44 EUR
            EC-Karte              13,44 EUR
            MwSt  Netto  Steuer Brutto
            1 19%  2,93   0,56   3,49
            2 19%  4,16   0,79   4,95
            Bon 0817  Kasse 1  Bed. 3
            11.05.26  17:42
            Gute Besserung!
            """)
        { Date = "2026-05-11", Type = "Rechnung", Gross = 13.44 },

        new("order confirmation of a phone company", """
            Fernsprech Deutschland GmbH
            Kundenservice, 53171 Bonn

            Max Mustermann
            Lindenweg 12
            50667 Köln

            Ihre Kundennummer       2345678901
            Ihre Auftragsnummer     BE-7781 2204
            Datum                   05.05.2026
            Seite                   1

            Auftragsbestätigung: Ihr neuer Anschluss MagentaBeispiel L

            Guten Tag Herr Mustermann,

            vielen Dank für Ihren Auftrag vom 02.05.2026. Wir schalten Ihren Anschluss am 19.05.2026 zwischen 8 und 16 Uhr.

            Monatliche Kosten
            Grundpreis                      47,95 €
            Router                           6,95 €
            Gesamt monatlich                54,90 €

            Mindestvertragslaufzeit 24 Monate. Ihre erste Rechnung erhalten Sie im Juni 2026.
            """)
        { Date = "2026-05-05", Type = "Auftragsbestätigung", Title = ["Auftragsbestätigung", "Anschluss"], HasNoTotal = true },

        new("water bill of the town", """
            Wasserwerk Bergheim AöR · Am Pumpwerk 2 · 50126 Bergheim

            Frau                                                     Kundennummer:    300 114
            Erika Mustermann                                         Verbrauchsstelle: Lindenweg 12
            Lindenweg 12                                             Rechnung Nr.:    VR-2026-30114
            50667 Köln                                               Datum:           09.02.2026

            Verbrauchsabrechnung Trinkwasser und Abwasser 2025

            Zähler 8812345   Stand 31.12.2024: 412 m³   Stand 31.12.2025: 517 m³   Verbrauch 105 m³

            Trinkwasser      105 m³ x 2,05 €         215,25 €
            Grundpreis                                96,00 €
            Umsatzsteuer 7 %                          21,79 €
            Abwasser (ohne USt.)                     312,90 €
            Rechnungsbetrag                          645,94 €
            bereits gezahlte Abschläge               600,00 €
            noch zu zahlen                            45,94 €

            Den Betrag von 45,94 € buchen wir am 27.02.2026 von Ihrem Konto ab.
            """)
        { Date = "2026-02-09", Type = "Rechnung", Title = ["Verbrauchsabrechnung", "Trinkwasser"], Gross = 645.94, Number = "VR-2026-30114", Due = "2026-02-27" },

        new("freelancer to the company", """
            Lisa Entwurf
            Grafikdesign
            Atelierhof 3, 50825 Köln
            hallo@lisa-entwurf.example | 0171 0000000

            An
            Mustermann IT GmbH
            z. Hd. Herrn Max Mustermann
            Lindenweg 12
            50667 Köln

            Köln, 11.05.2026

            Rechnung 2026-17

            Hallo Max,

            für die Gestaltung eurer neuen Visitenkarten berechne ich wie besprochen:

            Entwurf, 6 Stunden à 75 €                 450 €
            Reinzeichnung pauschal                    120 €
            Summe                                     570 €
            zzgl. 19 % MwSt.                       108,30 €
            Gesamt                                 678,30 €

            Bitte überweise den Betrag innerhalb von 10 Tagen auf mein Konto DE64 7002 0270 0011 2233 44.
            Leistungszeitraum: April 2026. Steuernummer 217/5102/4471
            """)
        { Date = "2026-05-11", Type = "Rechnung", Title = ["Rechnung", "2026-17"], Gross = 678.30, Net = 570, Tax = 108.30, Number = "2026-17", Due = "2026-05-21", Iban = "DE64700202700011223344" },

        new("Austrian shop", """
            Bergsport Alpin GmbH, Dorfplatz 1, A-6020 Innsbruck, UID ATU12345675

            Max Mustermann
            Lindenweg 12
            50667 Köln
            Deutschland

            Rechnungsnummer      AT-99120
            Bestellnummer        771244
            Rechnungsdatum       22. Jänner 2026
            Lieferdatum          23. Jänner 2026

            RECHNUNG

            Pos  Artikel                      Menge   Preis       Gesamt
            1    Wanderschuh Gr. 43           1       € 129,90    € 129,90
            2    Versand nach DE              1       € 9,90      € 9,90

            Gesamtbetrag                                          € 139,80
            darin enthalten 19% USt                               € 22,32
            Bezahlt mit PayPal

            IBAN: AT31 1200 0000 1234 5678
            """)
        { Date = "2026-01-22", Type = "Rechnung", Title = ["Rechnung", "AT-99120"], Gross = 139.80, Net = 117.48, Tax = 22.32, Number = "AT-99120", VatId = "ATU12345675", Iban = "AT311200000012345678" },

        new("health insurance notice", """
            Gesundkasse Rheinland
            Die Gesundheitskasse

            Gesundkasse Rheinland, 50606 Köln
            Herrn
            Max Mustermann
            Lindenweg 12
            50667 Köln

            Ihr Gesprächspartner: Team Beiträge
            Versichertennummer: A123456780
            Datum: 17.12.2025

            Ihr Beitrag ändert sich zum 01.01.2026

            Sehr geehrter Herr Mustermann,

            der Gesetzgeber hat die Beitragsbemessungsgrenze angehoben. Ab dem 1. Januar 2026 zahlen Sie monatlich 214,77 Euro.
            Die Zahlung ist jeweils zum 15. des Folgemonats fällig. Ihre Beitragsbescheinigung erhalten Sie automatisch.
            """)
        { Date = "2025-12-17", Type = null, Title = ["Beitrag", "ändert"], HasNoTotal = true },

        new("purchase order of the company", """
            Mustermann IT GmbH · Lindenweg 12 · 50667 Köln

            Großhandel Kabel & Co. KG
            Industriering 77
            41460 Neuss

            Bestellung Nr. B-2026-044                         Köln, 03.03.2026

            Sehr geehrte Damen und Herren,

            wir bestellen gemäß Ihrem Angebot AN-8812 vom 24.02.2026:

            200 m Netzwerkkabel Cat 7            à 0,89 €       178,00 €
            10 Stück Patchfeld 24 Port           à 41,50 €      415,00 €

            Lieferung bis spätestens 16.03.2026 an die obige Adresse. Bitte senden Sie uns eine Auftragsbestätigung.
            """)
        { Date = "2026-03-03", Type = null, Title = ["Bestellung", "B-2026-044"], HasNoTotal = true },

        new("dunning letter of a collection agency", """
            Inkasso Beispiel GmbH - Rechtsdienstleister
            Postfach 90 01 17, 51111 Köln

            Frau Erika Mustermann
            Lindenweg 12
            50667 Köln

                                                          Aktenzeichen 26/0088123
                                                          Köln, den 08.05.2026

            Forderung der Musterversand AG aus Warenlieferung vom 11.01.2026
            Letzte außergerichtliche Mahnung

            Sehr geehrte Frau Mustermann,

            unsere Mandantin hat uns mit dem Einzug der folgenden Forderung beauftragt:

            Hauptforderung (Rechnung 5512098 vom 14.01.2026)       64,90 €
            Mahnkosten                                              5,00 €
            Zinsen                                                  0,87 €
            Inkassovergütung                                       32,40 €
            Gesamtforderung                                       103,17 €

            Wir fordern Sie auf, den Betrag bis spätestens 22.05.2026 zu überweisen. Konto: DE77 2504 0066 0998 8776 65
            """)
        { Date = "2026-05-08", Type = "Mahnung", Title = ["Mahnung"], Gross = 103.17, Number = "5512098", Due = "2026-05-22", Iban = "DE77250400660998877665" },

        new("American invoice", """
            INVOICE

            Pixel Tools Inc.
            500 Market Street, Suite 900
            San Francisco, CA 94105

            Invoice #: PT-004417
            Date: 02/05/2026
            Terms: Net 30
            Due Date: 03/07/2026

            Bill To:
            Mustermann IT GmbH
            Lindenweg 12
            50667 Cologne, Germany

            Item                      Hours/Qty    Rate        Amount
            Icon set, extended        1            $249.00     $249.00
            Custom work               4            $120.00     $480.00

                                                   Subtotal    $729.00
                                                   Tax (0%)    $0.00
                                                   Total       $729.00
                                                   Balance Due $729.00
            """)
        { Date = "2026-02-05", Type = "Rechnung", Title = ["Invoice", "PT-004417"], Gross = 729, Net = 729, Tax = 0, Number = "PT-004417", Due = "2026-03-07" },

        new("appointment at the doctor", """
            Praxis Dr. Zahn
            Neusser Straße 100, 50670 Köln, Tel. 0221 7000000

            Erika Mustermann, geb. 09.08.1984

            Heil- und Kostenplan
            Erstellt am 24.03.2026

            Regelversorgung Krone Zahn 36
            Voraussichtliches zahnärztliches Honorar          312,40 €
            Material- und Laborkosten                         388,00 €
            Voraussichtliche Gesamtkosten                     700,40 €
            Festzuschuss der Kasse                            280,18 €
            Voraussichtlicher Eigenanteil                     420,22 €

            Der Plan ist sechs Monate gültig.
            """)
        { Date = "2026-03-24", Type = null, Title = ["Kostenplan"], HasNoTotal = true },

        new("invoice of a mobile workshop with VAT on top", """
            REIFEN-BLITZ                                        Rechnung
            Inhaber Ali Muster                                  Nr. 20260311
            Ringstr. 5, 50996 Köln                              Datum 31.03.2026
            USt-ID DE304556120                             Seite 1/1

            Domstadt Immobilien UG (haftungsbeschränkt), Hafenstraße 8, 50678 Köln

            Menge  Bezeichnung                      EP netto     GP netto
            4      Radwechsel inkl. Wuchten          18,07        72,28
            1      Einlagerung Saison                33,61        33,61

                          Netto        USt 19%       Brutto
                          105,89       20,12         126,01

            Betrag dankend in bar erhalten am 31.03.2026
            """)
        { Date = "2026-03-31", Type = "Rechnung", Gross = 126.01, Net = 105.89, Tax = 20.12, Number = "20260311", VatId = "DE304556120" },

        new("account closing of the savings book", """
            Volksbank Beispiel eG

            Kontoinhaber: Familie Mustermann, Lindenweg 12, 50667 Köln
            Sparkonto 440 812 7

            Jahreskontoauszug 2025

            Datum        Text                                    Umsatz          Saldo
            31.12.2024   Saldovortrag                                         4.120,00 H
            30.06.2025   Einzahlung                          500,00 H         4.620,00 H
            31.12.2025   Zinsen                               23,11 H         4.643,11 H

            Kontostand am 31.12.2025                                          4.643,11 H
            Freistellungsauftrag genutzt: 23,11 EUR
            """)
        { Date = "2025-12-31", Type = "Kontoauszug", Title = ["kontoauszug", "2025"], HasNoTotal = true },
    ];
}
