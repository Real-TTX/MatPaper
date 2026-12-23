using System.Globalization;
using System.Text.RegularExpressions;

namespace MatPaper.Services.Recognition;

/// <summary>
/// A title for a document whose file name says nothing (Scan_0001): its subject line, else what it is with its number ("Rechnung 4711") or its month
/// ("Kontoauszug März 2026").
/// </summary>
public static partial class TitleReader
{
    public const int MaxLength = 80;

    private const int Enough = 6, Sure = 9;

    // ----- file names that say nothing ------------------------------------------------------------------

    // What scanners, cameras, phones and downloads call a file; everything else in a name was written by somebody.
    private static readonly HashSet<string> Machine = new(StringComparer.OrdinalIgnoreCase)
    {
        "scan", "scans", "scanned", "scanner", "scannen", "gescannt", "scn", "camscanner", "scansnap", "img", "imgs", "image", "images", "imag", "bild", "bilder", "foto", "fotos", "photo", "photos", "pic", "picture", "dsc", "dscn", "dscf", "dscpdc",
        "mvimg", "pxl", "pano", "burst", "cam", "kamera", "camera", "doc", "docs", "document", "documents", "dokument", "dokumente", "file", "files", "datei", "dateien", "pdf", "page", "pages", "seite", "seiten", "blatt", "unbenannt", "unbenanntes",
        "untitled", "unnamed", "unknown", "unbekannt", "noname", "namenlos", "kopie", "copy", "neu", "neues", "neuer", "new", "titel", "title", "ohne", "screenshot", "bildschirmfoto", "bildschirmaufnahme", "whatsapp", "download", "downloads", "att", "attachment",
        "attachments", "anhang", "anlage", "ausdruck", "printout", "print", "fax", "telefax", "temp", "tmp", "skm", "skmbt", "brn", "brw", "hpscan", "epson", "xerox", "wa", "ocr", "output", "mfp", "smb", "kmbt", "ccf",
    };

    // They only join the others: "Bildschirmfoto 2026-12-23 um 10.15.33", "Scanned from a Xerox Multifunction Printer".
    private static readonly HashSet<string> Joining = new(StringComparer.OrdinalIgnoreCase)
    {
        "um", "at", "am", "pm", "vom", "von", "from", "of", "to", "the", "a", "an", "nr", "no", "uhr", "h", "v", "x", "c", "s", "p", "jpg", "jpeg", "png", "tif", "tiff", "multifunction", "multifunktion", "device", "printer", "drucker", "adobe", "genius", "tiny", "lens", "office",
        "microsoft", "app", "ce", "bizhub", "workcentre", "ios", "iphone", "android",
    };

    /// <summary>
    /// True when the file name is only what a scanner, a camera or a download gave it: "Scan_0001", "IMG_4711", "20261223_101500", a GUID. A name with one word somebody
    /// wrote ("Scan Mietvertrag") is never meaningless.
    /// </summary>
    public static bool IsMeaningless(string fileName)
    {
        var name = Extension().Replace(fileName.Trim(), string.Empty);
        if (name.Length == 0 || Guid().IsMatch(name) || Code().IsMatch(name))
        {
            return true;
        }

        name = WithoutDates().Replace(name.Replace('_', ' '), " ");
        foreach (var date in PrintedDates.In(name).Reverse())
        {
            name = name.Remove(date.Start, date.End - date.Start); // "23. Dezember 2026"
        }

        var words = PartsOfName().Matches(name).Select(m => m.Value).ToList();
        var written = words.Where(w => !char.IsDigit(w[0]) && !Machine.Contains(w)).ToList();
        if (written.Count == 0)
        {
            return true;
        }

        // "März 2026" was written by a person, "Adobe Scan 23. Dez. 2026" was not
        return written.Count < words.Count(w => !char.IsDigit(w[0])) && written.All(w => Joining.Contains(w) || PrintedDates.MonthOf(w) is not null);
    }

    // ----- the title ------------------------------------------------------------------------------------

    // Where the subject ends and the reference block begins, when both stand in one line.
    private static readonly PhraseList<bool> References = new(
        ["fragen zu", "fragen zur", "questions about", "kundennummer", "kunden nr", "kundennr", "kunden nummer", "vertragskonto", "vertragsnummer", "vertragskontonummer", "vertrags nr", "mitgliedsnummer", "mitglieds nr", "kassenzeichen", "aktenzeichen", "steuernummer", "steuer nr", "ust idnr", "ust id nr", "telefon",
            "tel", "telefax", "fax", "seite", "rechnungsdatum", "belegdatum", "datum", "ansprechpartner", "bearbeiter", "sachbearbeiter", "bestellnummer", "bestell nr", "auftragsnummer", "auftrags nr", "lieferdatum", "leistungsdatum", "kontonummer",
            "iban", "bic", "versichertennummer", "versicherungsschein nr", "versicherungsnummer", "versicherungsscheinnummer", "ihr zeichen", "unser zeichen", "ihre nachricht", "unsere nachricht", "durchwahl", "e mail", "email", "internet", "zählernummer",
            "customer number", "customer no", "account number", "invoice date", "order number", "page", "phone", "your reference", "our reference", "date", "due date", "bill to", "vat id", "vat no", "rechnungsadresse", "lieferadresse", "rechnungsanschrift",
            "lieferanschrift", "rechnungsnummer", "rechnungs nr", "rechnungsnr", "rg nr", "beleg nr", "belegnr", "belegnummer", "angebots nr", "angebotsnummer", "kd nr", "invoice number", "invoice no", "buchungskonto", "id nr", "steuer id", "identifikationsnummer", "schadennummer", "personalnummer", "geschäftszeichen", "geb", "geburtsdatum", "rg datum", "ausstellungsdatum"], true);

    // Words a subject likes to begin with, besides the names of the kinds.
    private static readonly PhraseList<bool> SubjectWords = new(
        ["änderung", "änderungen", "anpassung", "preisanpassung", "beitragsanpassung", "information", "informationen", "einladung", "mitteilung", "hinweis", "erinnerung", "terminerinnerung", "terminbestätigung", "antrag", "bestätigung", "eingangsbestätigung",
            "mieterhöhung", "nachtrag", "umstellung", "zugangsdaten", "schadenmeldung", "schaden", "widerspruch", "festsetzung", "beitrag", "beiträge", "vorläufige", "ergebnis", "befund", "arztbrief", "abschlag", "abschlagsplan", "abschlagszahlung", "abmahnung", "jahresmitteilung",
            "renteninformation", "kostenplan", "heil und kostenplan", "behandlungsplan", "attest", "rezept", "zeugnis", "urkunde", "protokoll", "gutachten", "vollmacht", "garantie", "reservierung", "eintrittskarte", "ticket", "notice", "change", "changes", "invitation", "confirmation", "your order", "update", "important", "wichtige", "wichtiger", "freistellungsauftrag", "zahlungsaufforderung", "zahlungsplan", "willkommen", "welcome"], true);

    private static readonly HashSet<string> Letterhead = LetterText.Folded("gmbh", "ag", "kg", "ohg", "ug", "ev", "eg", "mbh", "gbr", "kgaa", "vvag", "ltd", "inc", "llc", "se", "partner", "postfach");
    // "Wir freuen uns auf Sie" is a sentence, not a subject.
    private static readonly HashSet<string> Speaking = LetterText.Folded("wir", "ich", "sie", "uns", "we", "you", "i", "us", "bitte", "please", "vielen", "danke", "thank");

    // "Rechnung March 2026" would be two languages: the month follows the name of the type.
    private static readonly HashSet<string> EnglishTypes = LetterText.Folded("invoice", "bill", "receipt", "offer", "quote", "order", "contract", "reminder", "statement", "notice", "delivery", "credit", "letter", "policy", "certificate", "payslip");
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    public static TitleReading? Read(RecognitionInput input, string? typeName, string? invoiceNumber, DateTime? documentDate)
    {
        var letter = new LetterText(input.Text);
        var subject = Subject(letter, input, TypeReader.KindOf(letter, input));
        var number = invoiceNumber?.Trim() is { Length: > 0 and <= 40 } given ? given : null;

        if (subject is { } found && found.Score >= Enough)
        {
            var title = found.Text;
            // "Rechnung" alone names nothing: with its number or its month it does
            if (IsOnlyName(title))
            {
                // "Rechnunq" is the type itself, only misread
                title = typeName is not null && LetterText.Fold(title) == LetterText.Fold(typeName.Trim()) ? typeName.Trim() : title;
                title = Named(title, number, documentDate, letter.IsEnglish) ?? (title == typeName?.Trim() ? null : title);
            }

            if (title is not null)
            {
                return new TitleReading(title, new RecognitionNote { Source = RecognitionSource.Text, Kind = ReasonKind.Position, Value = LetterText.Shorten(found.Line, 60), Unsure = found.Score < Sure });
            }
        }

        if (MailSubject(input) is { } mail)
        {
            return new TitleReading(mail, new RecognitionNote { Source = RecognitionSource.Text, Kind = ReasonKind.Mail, Value = LetterText.Shorten(input.Source.Subject!, 60) });
        }

        return typeName?.Trim() is { Length: > 0 } type && Named(type, number, documentDate, letter.IsEnglish && LetterText.WordsOf(type).Any(w => EnglishTypes.Contains(w.Fold))) is { } named
            ? new TitleReading(named, new RecognitionNote { Source = RecognitionSource.Text, Kind = ReasonKind.Label, Value = named, Unsure = true })
            : null;
    }

    private static string? Named(string name, string? number, DateTime? date, bool isEnglish)
        => number is not null ? LetterText.Shorten($"{name} {number}", MaxLength)
            : date is { } day ? $"{name} {day.ToString("MMMM yyyy", isEnglish ? CultureInfo.InvariantCulture : German)}"
            : null;

    private static string? MailSubject(RecognitionInput input)
    {
        var subject = MailPrefix().Replace(input.Source.Subject ?? string.Empty, string.Empty).Trim();
        return subject.Length >= 6 && !IsMeaningless(subject) && LetterText.WordsOf(subject).Count >= 2 ? LetterText.Shorten(subject, MaxLength) : null;
    }

    // ----- the subject line -----------------------------------------------------------------------------

    private static (string Text, string Line, int Score)? Subject(LetterText letter, RecognitionInput input, LetterKind kind)
    {
        var addressees = Addressees(input);
        (string Text, string Line, int Score)? best = null;
        var end = Math.Min(letter.Lines.Count, letter.Salutation >= 0 ? letter.Salutation + 2 : letter.HeadEnd);
        for (var i = 0; i < end; i++)
        {
            var line = letter.Lines[i];
            var marked = Marked().Match(line.Text);
            var text = marked.Success ? line.Text[marked.Length..].Trim() : line.Text;
            if (marked.Success && text.Length == 0 && i + 1 < letter.Lines.Count)
            {
                text = letter.Lines[i + 1].Text; // "Betreff:" with the subject below
            }

            // the subject may stand in the right one of two columns: "Max Mustermann          Kreditkartenabrechnung"
            foreach (var column in WideGap().Split(text))
            {
                if (Clean(column, addressees, isSubject: marked.Success || (letter.Salutation >= 0 && Math.Abs(i - letter.Salutation) == 1)) is not { } clean)
                {
                    continue;
                }

                var score = Score(letter, i, clean, marked.Success, kind);
                if (score > (best?.Score ?? 0))
                {
                    best = (WithNextLine(letter, i, text, clean, addressees), line.Text, score);
                }
            }
        }

        return best;
    }

    private static int Score(LetterText letter, int index, string text, bool isMarked, LetterKind kind)
    {
        var words = LetterText.WordsOf(text);
        var start = LetterKinds.SkipLeading(words);
        var names = LetterKinds.NameAt(words, start) is not null;
        var likely = names || SubjectWords.At(words, start) is not null || (start > 0 && SubjectWords.At(words, 0) is not null);
        var says = !likely && Enumerable.Range(0, words.Count).Any(i => LetterKinds.NameAt(words, i) is not null || SubjectWords.At(words, i) is not null);
        var isAbove = letter.Salutation > 0 && index == letter.Salutation - 1;
        var isBelow = letter.Salutation >= 0 && index == letter.Salutation + 1 && !EndsLikeSentence().IsMatch(text);

        // the place alone makes a subject too, when the line looks like one
        var isPhrase = words.Count is >= 2 and <= 9 && index >= 3 && !Addressee().IsMatch(text) && !words.Any(w => Speaking.Contains(w.Fold));
        var score = isMarked ? 12 : likely ? 8 : says ? 5 : isPhrase && isAbove ? 4 : isPhrase && isBelow ? 3 : 0;
        if (isAbove || isBelow)
        {
            score += 3;
        }
        else if (letter.Salutation >= 0 && index > letter.Salutation)
        {
            return 0;
        }

        // below the salutation the sentence begins: "hiermit stellen wir Ihnen in Rechnung:"
        if (isBelow && !isMarked && (char.IsLower(letter.Lines[index].Text[0]) || letter.Lines[index].Text.EndsWith(':')))
        {
            return 0;
        }

        // what the whole letter is goes before what else it names ("Bestellung vom ...")
        if (kind != LetterKind.None && words.Count <= 9 && Enumerable.Range(0, words.Count).Any(i => LetterKinds.NameAt(words, i)?.Kind == kind)) { score += 2; }
        if (words.Count >= 2) { score += 1; }
        if (words.Count > 14 || char.IsLower(text[0])) { score -= 4; }
        else if (words.Count > 9 && !isMarked && !names) { score -= 3; }
        if (EndsLikeSentence().IsMatch(text)) { score -= 4; }
        if (words.Any(w => Letterhead.Contains(w.Fold))) { score -= 4; }

        // the paper's own heading stands above "Lieferschein Nr. 12", but below the letterhead
        return score - (names && index > 0 ? 0 : 1) - index / 12;
    }

    /// <summary>A subject of two lines: the first ends in the middle of a phrase, or the second goes on in lower case.</summary>
    private static string WithNextLine(LetterText letter, int index, string raw, string clean, IReadOnlyList<string> addressees)
    {
        if (index + 1 >= letter.Lines.Count || index + 1 == letter.Salutation || (letter.Salutation >= 0 && index > letter.Salutation) || clean.Length > 60 || !raw.EndsWith(clean[^1]))
        {
            return clean;
        }

        var next = letter.Lines[index + 1].Text;
        if (EndsLikeSentence().IsMatch(next) || next.EndsWith(':') || letter.Lines[index + 1].Words.Any(w => Speaking.Contains(w.Fold)))
        {
            return clean;
        }

        var goesOn = OpenEnd().IsMatch(clean) || (char.IsLower(next[0]) && GoesOn().IsMatch(next));
        return goesOn && Clean(next, addressees) is { } more ? LetterText.Shorten(clean.EndsWith('-') ? clean[..^1] + more : clean + " " + more, MaxLength) : clean;
    }

    /// <summary>The line as a title: without the reference block beside it, without page numbers and addressees; null when it is an address, a label or no text.</summary>
    private static string? Clean(string line, IReadOnlyList<string> addressees, bool isSubject = false)
    {
        var text = PageNumber().Replace(line, " ");
        if (LetterKinds.EndsWithAmount(text.TrimEnd()))
        {
            return null; // a position of the invoice
        }

        // the date that stood beside the subject ("Köln, den 14.03.2026  Rechnung"), and a "Nr." whose number got lost
        if (PrintedDates.In(text) is [var first, ..] && (first.Start <= 1 || Town().IsMatch(text[..first.Start])))
        {
            text = text[first.End..];
        }

        text = LetterText.WithDigits(LostNumber().Replace(text, string.Empty));
        var words = LetterText.WordsOf(text);
        if (DateReader.LabelLength(new LetterText.Line(0, text, words)) is > 0 and var label && (words.Count <= label || char.IsDigit(words[label].Text[0])))
        {
            return null; // "Fällig am 28.03.2026"
        }

        for (var i = 0; i < words.Count; i++)
        {
            if (References.At(words, i) is null)
            {
                continue;
            }

            if (i == 0)
            {
                return null;
            }

            text = text[..words[i].Start];
            break;
        }

        foreach (var addressee in addressees)
        {
            if (text.Contains(addressee, StringComparison.OrdinalIgnoreCase))
            {
                text = text.Replace(addressee, " ", StringComparison.OrdinalIgnoreCase);
            }
        }

        text = LetterText.Shorten(text, MaxLength).Trim(' ', ',', ';', ':', '·', '|', '-', '–', '*', '#', '=', '_', '/');
        words = LetterText.WordsOf(text);
        var letters = text.Count(char.IsLetter);
        if (letters < 4 || letters * 2 < text.Count(c => !char.IsWhiteSpace(c)) && LetterKinds.NameAt(words, LetterKinds.SkipLeading(words)) is null
            || Address().IsMatch(text) || Contact().IsMatch(text) || IsSalutation().IsMatch(text) || Town().IsMatch(text))
        {
            return null;
        }

        // "Bill to", "Rechnung an", "Vertrag 4711" in a reference block - but "Bestellung 4711" right above the salutation is the subject
        var start = LetterKinds.SkipLeading(words);
        if (!isSubject && LetterKinds.NameAt(words, start) is { } name && LetterKinds.IsLabel(new LetterText.Line(0, text, words), start, name.Length, name.Kind))
        {
            return null;
        }

        text = AnyWord().Replace(text, m => LetterKinds.Spelled(m.Value));

        // RECHNUNG NR. 4711
        if (letters > 4 && !text.Any(char.IsLower))
        {
            text = AllCaps().Replace(text, m => m.Value[0] + m.Value[1..].ToLower(German));
        }

        return text;
    }

    /// <summary>The names a title must not carry: who the letter is to is known anyway.</summary>
    private static IReadOnlyList<string> Addressees(RecognitionInput input)
        => input.Recipients.SelectMany(r => r.Names)
            .Concat((input.AddressBlock ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(n => n.Length >= 5)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(n => n.Length)
            .ToList();

    /// <summary>"Rechnung", "Ihre Rechnung", "2. Mahnung": what it is, but not which one.</summary>
    private static bool IsOnlyName(string title)
    {
        var words = LetterText.WordsOf(title);
        var start = LetterKinds.SkipLeading(words);
        return LetterKinds.NameAt(words, start) is { } name && start + name.Length == words.Count;
    }

    [GeneratedRegex(@"\.(?:pdf|jpe?g|png|tiff?|bmp|webp|heic|xml|docx?|txt)$", RegexOptions.IgnoreCase)]
    private static partial Regex Extension();

    [GeneratedRegex(@"^\{?[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}\}?(?:[ _(-]*\d{0,3}\)?)$", RegexOptions.IgnoreCase)]
    private static partial Regex Guid();

    // a hash, the P1010234 of a camera, the BRN001BA9A8B7C_000123 of a printer
    [GeneratedRegex(@"^(?:(?=[0-9a-f]*\d)(?=[0-9a-f]*[a-f])[0-9a-f]{16,}|P\d{7}|BR[NW][0-9A-F]{4,}(?:[_-]\d+)*)$", RegexOptions.IgnoreCase)]
    private static partial Regex Code();

    [GeneratedRegex(@"(?<!\d)(?:\d{4}[-. ]\d{1,2}[-. ]\d{1,2}|\d{1,2}[-. ]\d{1,2}[-. ]\d{2,4})(?:[T ,]+\d{1,2}[-.: ]\d{2}(?:[-.: ]\d{2})?)?(?!\d)")]
    private static partial Regex WithoutDates();

    [GeneratedRegex(@"\p{L}+|\d+")]
    private static partial Regex PartsOfName();

    [GeneratedRegex(@"^(?:\s*(?:re|aw|wg|fwd?|antwort|weitergeleitet)\s*:\s*)+", RegexOptions.IgnoreCase)]
    private static partial Regex MailPrefix();

    [GeneratedRegex(@"^\s*(?:b[ec]t+r?[ec]f+|betrifft|betr\.?|subject|re)\s*:\s*|^\s*betreff\s+", RegexOptions.IgnoreCase)]
    private static partial Regex Marked();

    [GeneratedRegex(@"\(?\b(?:Seite|Page|Blatt)\s*\d+(?:\s*(?:von|of|/)\s*\d+)?\)?", RegexOptions.IgnoreCase)]
    private static partial Regex PageNumber();

    [GeneratedRegex(@"\s{3,}|\t")]
    private static partial Regex WideGap();

    [GeneratedRegex(@"[\s,-]+(?:Nr|No)\.?\s*[:#]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LostNumber();

    // "Köln, den", also with what a scan left of the date
    [GeneratedRegex(@"^\s*\p{Lu}[\p{L}.-]+(?: \p{L}[\p{L}.-]*)?,\s*(?:d[ec][nm]\b\s*)?(?:\d.*)?$")]
    private static partial Regex Town();

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex AnyWord();

    [GeneratedRegex(@"^(?:Herrn?|Frau|Familie|Firma|Eheleute|z\.\s?Hd|c/o|An\b|Mr|Mrs|Ms|Attn)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Addressee();

    // postcode and town, or a street with its number
    [GeneratedRegex(@"\b\d{5}\s+\p{Lu}\p{L}+|^\p{L}[\p{L}. -]*(?:str(?:aße|aBe|asse|\.)|w[ec][gq]|platz|allee|gasse|ring|ufer|damm)\s*[\dl]+\s?[a-z]?$|\bPostfach\b", RegexOptions.IgnoreCase)]
    private static partial Regex Address();

    [GeneratedRegex(@"@|www\.|https?:|\btel(?:efon|\.)|\bfax\b|\biban\b|\bhrb\b", RegexOptions.IgnoreCase)]
    private static partial Regex Contact();

    [GeneratedRegex(@"^(?:sehr geehrte|guten tag|hallo|liebe[rs]?\b|dear\b|hello\b)", RegexOptions.IgnoreCase)]
    private static partial Regex IsSalutation();

    [GeneratedRegex(@"(?:(?<!\b(?:Nr|No|Str|Dr|\p{L}))[.!?]|,)$")]
    private static partial Regex EndsLikeSentence();

    [GeneratedRegex(@"(?:-|\b(?:und|für|zu|zur|zum|über|von|vom|der|die|des|mit|im|in|auf|and|for|of|to|the|with|your|on))$", RegexOptions.IgnoreCase)]
    private static partial Regex OpenEnd();

    [GeneratedRegex(@"^(?:und|für|zu|zur|zum|über|von|vom|der|des|mit|im|in|auf|nach|and|for|of|to|with|on)\b")]
    private static partial Regex GoesOn();

    [GeneratedRegex(@"\b\p{Lu}{4,}\b")]
    private static partial Regex AllCaps();
}
