using System.Text.RegularExpressions;

namespace MatPaper.Services.Recognition;

/// <summary>The kinds of paper the readers tell apart, more than the types a new installation has: a payslip is not an invoice, even when there is no type for it.</summary>
internal enum LetterKind
{
    None, Invoice, CreditNote, Reminder, Offer, Inquiry, OrderConfirmation, Order, DeliveryNote, Contract, Policy, Statement, Notice, Receipt, Payslip, Cancellation,
    Certificate, Settlement,
}

/// <summary>What the kinds call themselves in German and English, what else is typical for them, and which kind counts when a paper is called two things.</summary>
internal static partial class LetterKinds
{
    /// <summary>The names a paper of the kind carries at its top.</summary>
    public static readonly PhraseList<LetterKind> Names = new(
        (["rechnung", "rechnungen", "faktura", "liquidation", "privatliquidation", "honorarnote", "kostennote", "invoice", "invoices", "tax invoice", "bill", "jahresabrechnung",
            "verbrauchsabrechnung", "jahresverbrauchsabrechnung", "stromabrechnung", "gasabrechnung", "energieabrechnung", "endabrechnung", "schlussabrechnung",
            "turnusabrechnung", "mobilfunkabrechnung", "utility bill"], LetterKind.Invoice),
        (["gutschrift", "gutschriften", "rechnungskorrektur", "stornorechnung", "korrekturrechnung", "credit note", "credit memo", "credit notes"], LetterKind.CreditNote),
        (["mahnung", "mahnungen", "zahlungserinnerung", "zahlungserinnerungen", "mahnschreiben", "payment reminder", "reminder", "reminders", "overdue notice", "past due notice",
            "dunning letter", "final notice", "final demand"], LetterKind.Reminder),
        (["angebot", "angebote", "kostenvoranschlag", "kostenvoranschläge", "offerte", "preisangebot", "quote", "quotes", "quotation", "offer", "offers", "estimate", "proposal"], LetterKind.Offer),
        (["anfrage", "anfragen", "preisanfrage", "angebotsanfrage", "inquiry", "enquiry", "inquiries", "request for quotation", "request for quote", "rfq"], LetterKind.Inquiry),
        (["auftragsbestätigung", "auftragsbestätigungen", "auftragsbestaetigung", "bestellbestätigung", "bestellbestaetigung", "buchungsbestätigung", "reservierungsbestätigung", "order confirmation",
            "order confirmations", "booking confirmation", "order acknowledgement"], LetterKind.OrderConfirmation),
        (["bestellung", "bestellungen", "purchase order", "purchase orders"], LetterKind.Order),
        (["lieferschein", "lieferscheine", "warenbegleitschein", "packliste", "packzettel", "delivery note", "delivery notes", "delivery slip", "packing slip", "packing list", "dispatch note"], LetterKind.DeliveryNote),
        (["vertrag", "verträge", "vereinbarung", "vertragsurkunde", "contract", "contracts", "agreement", "agreements"], LetterKind.Contract),
        (["versicherungsschein", "versicherungspolice", "police", "versicherungsurkunde", "insurance policy", "policy schedule", "certificate of insurance"], LetterKind.Policy),
        (["kontoauszug", "kontoauszüge", "kontoauszuege", "depotauszug", "rechnungsabschluss", "umsatzübersicht", "kreditkartenabrechnung", "finanzreport", "bank statement", "bank statements",
            "account statement", "account statements", "statement of account", "credit card statement", "statement"], LetterKind.Statement),
        (["bescheid", "bescheide", "tax assessment", "notice of assessment", "assessment notice", "assessment"], LetterKind.Notice),
        (["quittung", "quittungen", "kassenbon", "kassenbeleg", "kassenzettel", "bon", "beleg", "belege", "kundenbeleg", "bewirtungsbeleg", "parkschein", "tankquittung", "receipt", "receipts", "sales receipt", "till receipt"],
            LetterKind.Receipt),
        (["gehaltsabrechnung", "lohnabrechnung", "entgeltabrechnung", "verdienstabrechnung", "bezügemitteilung", "gehaltsnachweis", "entgeltnachweis", "brutto netto abrechnung",
            "abrechnung der brutto netto bezüge", "payslip", "payslips", "pay slip", "salary slip"], LetterKind.Payslip),
        (["kündigung", "kündigungen", "kuendigung", "kündigungsbestätigung", "termination", "cancellation", "notice of termination"], LetterKind.Cancellation),
        (["bescheinigung", "bescheinigungen", "steuerbescheinigung", "lohnsteuerbescheinigung", "mitgliedsbescheinigung", "certificate", "certificates", "spendenbescheinigung", "zuwendungsbestätigung"], LetterKind.Certificate),
        (["betriebskostenabrechnung", "nebenkostenabrechnung", "heizkostenabrechnung", "hausgeldabrechnung", "reisekostenabrechnung", "abrechnung", "abrechnungen"], LetterKind.Settlement));

    // German puts words together: a "Handwerkerrechnung" is a "Rechnung", an "Abrechnung" is not one.
    private static readonly (string End, LetterKind Kind)[] Compounds = new[]
    {
        ("abrechnung", LetterKind.Settlement), ("rechnung", LetterKind.Invoice), ("vertrag", LetterKind.Contract), ("bescheid", LetterKind.Notice), ("mahnung", LetterKind.Reminder),
        ("auszug", LetterKind.Statement), ("angebot", LetterKind.Offer), ("anfrage", LetterKind.Inquiry), ("lieferschein", LetterKind.DeliveryNote), ("kündigung", LetterKind.Cancellation),
        ("bescheinigung", LetterKind.Certificate), ("quittung", LetterKind.Receipt), ("versicherungsschein", LetterKind.Policy), ("vereinbarung", LetterKind.Contract), ("gutschrift", LetterKind.CreditNote),
    }.Select(c => (LetterText.Fold(c.Item1), c.Item2)).ToArray();

    private static readonly HashSet<string> NoCompounds = LetterText.Folded(
        "berechnung", "verrechnung", "anrechnung", "aufrechnung", "zurechnung", "umrechnung", "hochrechnung", "vorausberechnung", "beitragsberechnung", "neuberechnung", "zinsberechnung",
        "stellenangebot", "sonderangebot", "leistungsangebot", "registerauszug", "grundbuchauszug", "ermahnung", "terminvereinbarung", "ratenzahlungsvereinbarung");

    // Words before the name that belong to it: "Ihre Rechnung", "2. Mahnung", "Betreff: Kündigung".
    private static readonly HashSet<string> Leading = LetterText.Folded(
        "ihre", "ihr", "unsere", "unser", "die", "der", "das", "eine", "ein", "betreff", "betr", "betrifft", "thema", "subject", "re", "wg", "aw", "fwd", "erste", "zweite", "dritte", "letzte", "1", "2", "3",
        "korrigierte", "elektronische", "digitale", "neue", "neuer", "neues", "aktuelle", "aktueller", "monatliche", "monatlicher", "your", "our", "the", "a", "an", "final", "first", "second", "proforma", "commercial",
        "kopie", "duplikat", "original", "unverbindliches", "freibleibendes", "verbindliche", "letztmalige", "freundliche", "electronic", "e", "sales", "vat", "copy", "zweitschrift", "anbei", "nachtrag", "nr", "zum", "den");

    // What the kinds say in their text besides their name. The number tells one evidence from the next, so three ways to say "invoice date" count once.
    public static readonly PhraseList<(LetterKind Kind, int Number, int Points)> Phrases = new(
        (["rechnungsnummer", "rechnungs nr", "rechnungsnr", "rechnung nr", "rg nr", "invoice number", "invoice no", "invoice nr"], (LetterKind.Invoice, 1, 3)),
        (["rechnungsdatum", "rechnungs datum", "rg datum", "invoice date", "date of invoice"], (LetterKind.Invoice, 2, 2)),
        (["rechnungsbetrag", "rechnungssumme", "rechnungsendbetrag", "invoice total", "invoice amount", "amount due", "balance due"], (LetterKind.Invoice, 3, 2)),
        (["stellen wir ihnen in rechnung", "stelle ich ihnen in rechnung", "in rechnung", "zu berechnen", "berechnen wir", "berechnen ihnen", "berechne ich", "we invoice you", "we charge you"], (LetterKind.Invoice, 4, 3)),
        (["bill to", "billed to", "invoice to", "rechnung an", "rechnungsempfänger"], (LetterKind.Invoice, 5, 2)),
        (["mahngebühr", "mahngebühren", "mahnkosten", "verzugszinsen", "mahnstufe", "late fee"], (LetterKind.Reminder, 1, 3)),
        (["bereits gezahlt haben", "bereits bezahlt haben", "bereits überwiesen haben", "zwischenzeitlich gezahlt", "zahlung überschnitten", "als gegenstandslos", "sie es bitte als gegenstandslos", "already paid", "disregard this"],
            (LetterKind.Reminder, 2, 3)),
        (["noch nicht eingegangen", "noch keinen zahlungseingang", "keinen zahlungseingang", "keine zahlung", "noch offen", "offener betrag", "überfällig", "überfälligen", "in verzug", "overdue", "past due", "nicht ausgeglichen", "not received"],
            (LetterKind.Reminder, 3, 2)),
        (["angebotssumme", "angebotsnummer", "angebots nr", "bieten wir ihnen", "biete ich ihnen", "unterbreiten wir", "we are pleased to offer", "we are pleased to quote", "quote number"], (LetterKind.Offer, 1, 4)),
        (["freibleibend", "angebot gilt", "angebot ist gültig", "gültigkeit des angebots", "offer is valid", "quote is valid", "valid for 30 days"], (LetterKind.Offer, 2, 2)),
        (["bitten um ihr angebot", "bitten sie um ein angebot", "bitte um ein angebot", "bitten um ein angebot", "bitten um abgabe", "please quote", "please send us your offer"], (LetterKind.Inquiry, 1, 5)),
        (["bestätigen ihren auftrag", "bestätigen wir ihren auftrag", "bestätigen wir den auftrag", "bestätigen ihre bestellung", "bestätigen wir ihre bestellung", "ihre bestellung ist eingegangen",
            "we confirm your order", "we have received your order"], (LetterKind.OrderConfirmation, 1, 3)),
        // an invoice says that too
        (["vielen dank für ihren auftrag", "vielen dank für ihre bestellung", "danke für ihre bestellung", "thank you for your order"], (LetterKind.OrderConfirmation, 2, 1)),
        (["ware erhalten", "ware ordnungsgemäß erhalten", "lieferung erhalten", "empfang bestätigt", "ware vollständig erhalten", "goods received", "received in good condition", "liefermenge"], (LetterKind.DeliveryNote, 1, 4)),
        (["vertragsparteien", "wird folgender vertrag geschlossen", "folgender vertrag", "nachstehend", "nachfolgend", "vertragsgegenstand", "gegenstand des vertrages", "the parties agree"], (LetterKind.Contract, 1, 2)),
        (["salvatorische klausel", "schlussbestimmungen", "schriftform", "vertragsdauer", "mindestlaufzeit", "vertragsbeginn", "governing law"], (LetterKind.Contract, 2, 2)),
        (["alter kontostand", "alter saldo", "anfangssaldo", "kontostand am", "opening balance", "previous balance", "letzter kontostand"], (LetterKind.Statement, 1, 4)),
        (["neuer kontostand", "neuer saldo", "endsaldo", "closing balance", "new balance", "ending balance"], (LetterKind.Statement, 2, 4)),
        (["buchungstag", "wertstellung", "valuta", "buchungstext"], (LetterKind.Statement, 3, 2)),
        (["rechtsbehelfsbelehrung", "rechtsmittelbelehrung"], (LetterKind.Notice, 1, 5)),
        (["festsetzung", "festgesetzt", "wird festgesetzt", "ergeht folgender bescheid"], (LetterKind.Notice, 2, 2)),
        (["rückgeld", "wechselgeld", "gegeben bar", "change due", "cash tendered"], (LetterKind.Receipt, 1, 4)),
        (["bon nr", "bonnummer", "kasse", "kassierer", "es bediente sie", "terminal id", "ta nr", "tse signatur", "cashier"], (LetterKind.Receipt, 2, 3)),
        (["vielen dank für ihren einkauf", "danke für ihren einkauf", "vielen dank für ihren besuch", "gute fahrt", "thank you for shopping", "thank you for your purchase"], (LetterKind.Receipt, 3, 3)),
        (["girocard", "ec cash", "kontaktlos", "contactless", "zapfsäule", "total eur"], (LetterKind.Receipt, 4, 2)),
        (["steuerklasse", "sozialversicherungsnummer", "auszahlungsbetrag", "gesamtbrutto", "steuerbrutto"], (LetterKind.Payslip, 1, 3)),
        (["kündige ich", "kündigen wir", "hiermit kündige", "bestätigen ihre kündigung", "bestätigen wir ihre kündigung", "we confirm your cancellation"], (LetterKind.Cancellation, 1, 5)),
        (["hiermit bestätigen wir", "hiermit wird bescheinigt", "wird hiermit bescheinigt", "hiermit bescheinigen wir", "this is to certify"], (LetterKind.Certificate, 1, 4)));

    /// <summary>A paper called two things is the first of these, not the second.</summary>
    public static readonly IReadOnlyDictionary<LetterKind, LetterKind[]> Beats = new Dictionary<LetterKind, LetterKind[]>
    {
        [LetterKind.Reminder] = [LetterKind.Invoice, LetterKind.Contract, LetterKind.Receipt, LetterKind.Order, LetterKind.Statement],
        [LetterKind.Statement] = [LetterKind.Invoice, LetterKind.CreditNote, LetterKind.Contract, LetterKind.Receipt],
        [LetterKind.OrderConfirmation] = [LetterKind.Invoice, LetterKind.Contract, LetterKind.Order, LetterKind.Offer],
        [LetterKind.CreditNote] = [LetterKind.Invoice],
        [LetterKind.Notice] = [LetterKind.Contract, LetterKind.Settlement],
        [LetterKind.Payslip] = [LetterKind.Settlement, LetterKind.Statement],
        [LetterKind.Cancellation] = [LetterKind.Contract, LetterKind.Policy, LetterKind.Invoice],
        [LetterKind.Policy] = [LetterKind.Contract],
        [LetterKind.Inquiry] = [LetterKind.Offer, LetterKind.Order],
        [LetterKind.Offer] = [LetterKind.Order, LetterKind.Contract],
        [LetterKind.Contract] = [LetterKind.Order],
        [LetterKind.DeliveryNote] = [LetterKind.Order],
    };

    /// <summary>The type to use when the user has none for the kind.</summary>
    public static readonly IReadOnlyDictionary<LetterKind, (LetterKind Kind, bool IsUnsure)> Substitutes = new Dictionary<LetterKind, (LetterKind, bool)>
    {
        [LetterKind.Policy] = (LetterKind.Contract, false),
        [LetterKind.CreditNote] = (LetterKind.Invoice, true),
        [LetterKind.Receipt] = (LetterKind.Invoice, true),
    };

    /// <summary>A word a scan damaged spelled the way it is, when it is the name of a kind: "Rechnuug" is "Rechnung".</summary>
    public static string Spelled(string word)
        => Spellings.TryGetValue(LetterText.Fold(word), out var name) && !string.Equals(name, word, StringComparison.OrdinalIgnoreCase) ? char.ToUpperInvariant(name[0]) + name[1..] : word;

    private static readonly Dictionary<string, string> Spellings = new[]
    {
        "rechnung", "invoice", "mahnung", "zahlungserinnerung", "angebot", "kostenvoranschlag", "anfrage", "auftragsbestätigung", "bestellbestätigung", "lieferschein", "kontoauszug", "bescheid", "gutschrift", "quittung", "kündigung", "versicherungsschein",
        "mietvertrag", "schlussrechnung", "abschlagsrechnung", "beitragsrechnung", "kündigungsbestätigung",
    }.ToDictionary(LetterText.Fold, StringComparer.Ordinal);

    /// <summary>The kind named at a word, also as the end of a compound.</summary>
    public static (LetterKind Kind, int Length)? NameAt(IReadOnlyList<LetterText.Word> words, int index)
    {
        if (index >= words.Count)
        {
            return null;
        }

        if (Names.At(words, index) is { } name)
        {
            return (name.Value, name.Length);
        }

        var fold = words[index].Fold;
        if (fold.Length < 9 || NoCompounds.Any(no => fold.EndsWith(no, StringComparison.Ordinal)))
        {
            return null;
        }

        foreach (var (end, kind) in Compounds)
        {
            if (fold.EndsWith(end, StringComparison.Ordinal))
            {
                return (kind, 1);
            }
        }

        return null;
    }

    /// <summary>The kind a short text (a file name, a mail subject) names; the one that beats the others when there are several.</summary>
    public static LetterKind? In(IReadOnlyList<LetterText.Word> words)
    {
        var found = new List<LetterKind>();
        for (var i = 0; i < words.Count; i++)
        {
            if (NameAt(words, i) is { } name)
            {
                found.Add(name.Kind);
                i += name.Length - 1;
            }
        }

        return found.Count == 0 ? null : found.FirstOrDefault(k => found.All(other => other == k || (Beats.TryGetValue(k, out var beaten) && beaten.Contains(other))), found[0]);
    }

    /// <summary>The first word of a heading that is not only "Ihre", "2." or "Betreff".</summary>
    public static int SkipLeading(IReadOnlyList<LetterText.Word> words)
    {
        var index = 0;
        while (index < words.Count - 1 && index < 4 && (Leading.Contains(words[index].Fold) || (words[index].Text.Length <= 4 && LetterText.Digits(words[index].Text) is not null)))
        {
            index++;
        }

        return index;
    }

    /// <summary>
    /// Whether the name is only part of a label or a sentence: "Lieferschein-Nr.: 4711" and "Vertrag 123456" in the reference block of an invoice, "Rechnung an".
    /// </summary>
    public static bool IsLabel(LetterText.Line line, int index, int length, LetterKind kind)
    {
        var end = line.Words[index + length - 1].End;
        var rest = line.Text[end..];
        if (AddressLabel().IsMatch(rest))
        {
            return true;
        }

        if (kind is LetterKind.Invoice or LetterKind.Reminder or LetterKind.Statement or LetterKind.CreditNote)
        {
            return false;
        }

        // "Auftragsbestätigung: Ihr neuer Anschluss" is a heading
        if (kind is not (LetterKind.Contract or LetterKind.Policy or LetterKind.Order) && GoesOnInWords().IsMatch(rest))
        {
            return false;
        }

        // "Angebot Nr. 4711" is a heading, "Angebots-Nr.: 4711" and "Vertrag: 4711" are references
        return NumberLabel().IsMatch(rest) || (NumberFollows().IsMatch(rest) && (kind is LetterKind.Policy or LetterKind.Order || (kind == LetterKind.Contract && line.Words[index].Text.Length <= 8)));
    }

    public static bool EndsWithAmount(string line) => AmountAtEnd().IsMatch(line);

    [GeneratedRegex(@"^\s*(?:an|to|fo|t|o)\b|^\s*(?:für|for)\s*(?::|$)|^\s*(?:folgt|erhalten|wird|wurde|geht)\b|^s?(?:adresse|anschrift|empfänger)\b|^\s*(?:address|recipient)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AddressLabel();

    [GeneratedRegex(@"^(?:\s*:|\s*-\s?(?:nr|nummer|no|number)\b|\s+(?:nr|nummer|no|number|vom|am|from|of)\.?\s*:)", RegexOptions.IgnoreCase)]
    private static partial Regex NumberLabel();

    [GeneratedRegex(@"^\s*:\s*\p{L}+\s+\p{L}{2,}\s+\p{L}{2,}")]
    private static partial Regex GoesOnInWords();

    [GeneratedRegex(@"^\s*(?:-\s?)?(?:nr\.?|nummer|no\.?|number)?\s*[:#]?\s*[A-Z]{0,4}[ -]?\d{3,}", RegexOptions.IgnoreCase)]
    private static partial Regex NumberFollows();

    // 119,00 € but not 24.4.26
    [GeneratedRegex(@"(?<!\d[.,]\d?)\d[.,]\d{2}\s?(?:€|EUR|USD|CHF|GBP|[-+])?(?:\s?[SH])?$")]
    private static partial Regex AmountAtEnd();
}
