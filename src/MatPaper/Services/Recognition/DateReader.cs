using System.Text.RegularExpressions;

namespace MatPaper.Services.Recognition;

/// <summary>
/// The date of the document, not just any date in it. Every date is weighed by what stands around it: the label in front ("Rechnungsdatum"), the label above it in
/// a table, the town ("Köln, den 14. März 2026"), or its place alone in the head of the letter. A date that is due, was delivered, booked, somebody's birthday or
/// of another letter ("Ihr Schreiben vom") does not count. Only when the text has none at all, the date in the file name or of the mail is given, marked as unsure.
/// </summary>
public static partial class DateReader
{
    private enum Role
    {
        Document,

        /// <summary>"vom": the date of what stands before it, this document or another one.</summary>
        Of,

        /// <summary>The next best thing when a document has no date of its own.</summary>
        Delivery, Order,
        Period,

        /// <summary>The day it was paid: all that the receipt of a card payment says.</summary>
        Paid,

        /// <summary>The balance of an account on a day: the last one is the date of the statement.</summary>
        Balance,

        /// <summary>Another date: due, birth, previous letter, beginning, appointment, form version.</summary>
        Other,
    }

    private readonly record struct Meaning(Role Role, int Score = 0, bool IsPreposition = false);

    /// <summary>A label in a line with its meaning.</summary>
    private readonly record struct Label(Meaning Meaning, int Start, int End, int FirstWord);

    private sealed record Candidate(DateTime Date, int Score, string Kind, string Text, int Line);

    private const int Enough = 35, Sure = 60, Lead = 4, JustDatum = 85;

    // What a place in the letter is worth without a label.
    private const int InHeading = 92, BesideTown = 88, BesideHeading = 75, WithTime = 72, AloneInHead = 64, EndOfPeriod = 63, AtSignature = 45, SomewhereInHead = 45;

    private static readonly PhraseList<Meaning> Labels = new(
        (["rechnungsdatum", "rechnungs datum", "rechnungsdatum vom", "rechnungs und lieferdatum", "rechnungs und leistungsdatum", "rechn datum", "rg datum", "re datum", "datum der rechnung",
            "datum der ausstellung", "belegdatum", "beleg datum", "ausstellungsdatum", "ausstellungstag", "tag der ausstellung", "ausgestellt am", "bescheiddatum", "datum des bescheides", "datum des bescheids",
            "briefdatum", "dokumentdatum", "dokumentendatum", "auszugsdatum", "gutschriftsdatum", "angebotsdatum", "mahndatum", "lieferscheindatum", "erstellungsdatum", "erstellt am", "kaufdatum",
            "quittungsdatum", "vertragsdatum", "datum des schreibens", "invoice date", "date of invoice", "date of issue", "issue date", "issued on", "date issued", "issued",
            "document date", "statement date", "billing date", "bill date", "receipt date", "quote date", "quotation date", "credit note date", "letter date", "date of this letter", "abrechnungsdatum", "assessment date"],
            new Meaning(Role.Document, 100)),
        (["datum", "date", "datum uhrzeit", "datum zeit", "date time", "datum seite"], new Meaning(Role.Document, JustDatum)),
        (["ort datum", "druckdatum", "gedruckt am", "ausgedruckt am", "printed on", "print date", "tax point"], new Meaning(Role.Document, 70)),
        (["vom", "vorn", "of", "from", "dated"], new Meaning(Role.Of, IsPreposition: true)),

        (["lieferdatum", "leistungsdatum", "liefer und leistungsdatum", "liefer leistungsdatum", "lieferung am", "geliefert am", "lieferung vom", "leistung vom", "leistung am", "ausgeführt am", "leistungstag", "liefertag",
            "versanddatum", "versand am", "versendet am", "delivery date", "date of delivery", "delivered on", "ship date", "shipping date", "shipped on", "date of supply", "supply date", "service date",
            "date of service"], new Meaning(Role.Delivery, 42)),
        (["bestelldatum", "bestellt am", "auftragsdatum", "order date", "order placed", "ordered on", "date of order", "buchungsdatum", "gebucht am", "booking date", "booked on"], new Meaning(Role.Order, 40)),
        (["date paid", "paid on", "payment date"], new Meaning(Role.Paid, 38)),
        (["zeitraum", "abrechnungszeitraum", "leistungszeitraum", "rechnungszeitraum", "lieferzeitraum", "verbrauchszeitraum", "buchungszeitraum", "auszugszeitraum", "billing period", "service period", "statement period",
            "period", "für die zeit vom", "für die zeit von", "in der zeit vom"], new Meaning(Role.Period)),

        (["fällig", "fällig am", "fälligkeit", "fälligkeitsdatum", "fälligkeitstermin", "fällig zum", "zahlbar", "zahlbar bis", "zahlbar bis zum", "zahlbar am", "zahlungsziel", "zahlungstermin", "zahlungsfrist", "frist", "bis spätestens",
            "spätestens am", "spätestens bis", "due", "due date", "due on", "due by", "payment due", "payment due date", "payable", "payable by", "pay by", "abbuchung am", "abbuchungsdatum", "einzug am", "wird am",
            "geboren", "geboren am", "geb", "geb am", "geb datum", "geburtsdatum", "geburtstag", "date of birth", "dob", "born", "born on",
            "ihr schreiben vom", "ihre nachricht vom", "ihr zeichen vom", "ihre e mail vom", "ihre mail vom", "ihr antrag vom", "unser schreiben vom", "unsere nachricht vom", "unsere e mail vom", "your letter of", "your letter dated",
            "our letter of", "our letter dated", "your message of", "your email of",
            "beginn", "versicherungsbeginn", "vertragsbeginn", "mietbeginn", "ablauf", "vertragsende", "gültig", "gültig ab", "gültig bis", "gültig bis zum", "valid until", "valid from", "valid to", "valid", "wirksam", "effective",
            "effective date", "expires", "expires on", "expiry date", "expiration date", "renewal date", "renews on", "next billing date", "next invoice date", "next payment", "start date", "end date", "starts on", "ends on",
            "stand", "stand vom", "stand am", "fassung", "fassung vom", "version", "termin", "termin am", "appointment", "ihr termin", "zählerstand am", "ablesung", "ablesung am", "abgelesen am", "bezahlt am", "gezahlt am", "zahlung am",
            "zahlung vom", "eingegangen am", "eingang am", "received on", "registriert am", "zugestellt am", "nächste abrechnung", "nächster abschlag", "eintritt", "eintrittsdatum", "eintrittstermin",
            "wertstellung", "valuta", "buchungstag", "posting date", "value date"],
            new Meaning(Role.Other)),
        (["kontostand am", "saldo am", "neuer kontostand", "neuer saldo", "closing balance on", "balance on"], new Meaning(Role.Balance)),
        (["am", "zum", "bis", "bis zum", "ab", "ab dem", "seit", "seit dem", "von", "nach", "vor", "until", "by", "since", "on", "before", "after", "zwischen", "between", "per", "as of"], new Meaning(Role.Other, IsPreposition: true)));

    // Papers other than the one in hand: "Ihre Anfrage vom 02.03.2026".
    private static readonly PhraseList<bool> OtherPapers = new(
        ["schreiben", "schreibens", "brief", "briefes", "nachricht", "mail", "email", "e mail", "antrag", "antrages", "antrags", "anfrage", "schadenmeldung", "schadensmeldung", "meldung", "widerspruch", "einspruch", "telefonat",
            "telefonates", "gespräch", "gesprächs", "besprechung", "besuch", "urteil", "beschluss", "gesetz", "verordnung", "vollmacht", "satzung", "unfall", "schaden", "untersuchung", "behandlung", "sendung", "zahlung",
            "vertrages", "vertrags", "rechnungen", "letter", "message", "request", "application", "act", "payment"], true);

    private static readonly HashSet<string> PointingAway = LetterText.Folded("zum", "zur", "zu", "gegen", "gemäß", "laut", "lt", "auf", "aus", "bezüglich", "unseres", "unserer", "unserem", "unseren", "ihres", "ihrem", "ihren", "against", "regarding", "per", "under");
    private static readonly HashSet<string> InvoiceWords = LetterText.Folded("rechnungsdatum", "rechnungs", "rechn", "rg", "re", "belegdatum", "beleg", "invoice", "billing", "bill");
    private static readonly HashSet<string> ClaimWords = LetterText.Folded("betrag", "offen", "offener", "saldo", "summe", "fälligkeit", "fällig", "amount", "outstanding", "balance", "due", "total");
    private static readonly HashSet<string> Weekdays = LetterText.Folded("montag", "dienstag", "mittwoch", "donnerstag", "freitag", "samstag", "sonnabend", "sonntag", "mo", "di", "mi", "do", "fr", "sa", "so", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday");
    private static readonly HashSet<string> NoText = LetterText.Folded("seite", "page", "blatt", "von", "of", "uhr", "den", "am", "the", "im");
    private static readonly HashSet<string> Afterwards = LetterText.Folded("fällig", "abgebucht", "eingezogen", "belastet", "geboren", "freigeschaltet", "statt", "zahlbar", "uhr", "zugestellt", "gutgeschrieben", "ausgezahlt", "überwiesen", "beendet", "widerrufen", "debited", "charged", "due", "geliefert");

    public static DateReading? Read(RecognitionInput input)
    {
        if (input.Invoice?.InvoiceDate is { } given)
        {
            return new DateReading(given.Date, new RecognitionNote { Source = RecognitionSource.EInvoice });
        }

        var letter = new LetterText(input.Text);
        var kind = TypeReader.KindOf(letter, input);
        var latest = input.Today == default ? DateTime.MaxValue : input.Today.Date.AddDays(1);

        // a letter does not date itself many years before the other day it could be from: that is a birth date whose label got lost
        var candidates = Candidates(letter, kind, latest).ToList();
        candidates.RemoveAll(c => candidates.Any(other => other.Date > c.Date.AddYears(12)));

        // a date on several places of the letter is a little more likely the right one
        var dates = candidates
            .Select(c => IsFarFromMail(c, input) ? c with { Score = c.Score - 20 } : c)
            .GroupBy(c => c.Date)
            .Select(g => (Best: g.MaxBy(c => c.Score)!, Score: g.Max(c => c.Score) + Math.Min(6, (g.Count(c => c.Score >= Enough) - 1) * 3)))
            .OrderByDescending(d => d.Score).ThenByDescending(d => d.Best.Score == EndOfPeriod ? d.Best.Date : default).ThenBy(d => d.Best.Line)
            .ToList();
        if (dates.Count > 0 && dates[0].Score >= Enough)
        {
            var (best, score) = dates[0];
            var unsure = score < Sure || (dates.Count > 1 && score - dates[1].Score < Lead) || (letter.IsEnglish && PrintedDates.IsEitherWay(best.Text) && !letter.Lines.Any(l => PrintedDates.SettlesOrder(l.Text)));
            return new DateReading(best.Date, new RecognitionNote { Source = RecognitionSource.Text, Kind = best.Kind, Value = best.Text, Unsure = unsure });
        }

        return FromOutside(input, latest);
    }

    /// <summary>The last resort. The time stamp of a scanner says when the paper was scanned, not when it was written: only a name somebody gave counts.</summary>
    private static DateReading? FromOutside(RecognitionInput input, DateTime latest)
    {
        if (!TitleReader.IsMeaningless(input.FileName) && InName(input.FileName) is { } inName && inName <= latest)
        {
            return new DateReading(inName, new RecognitionNote { Source = RecognitionSource.Text, Kind = ReasonKind.FileName, Value = LetterText.Shorten(input.FileName, 60), Unsure = true });
        }

        return input.Source.DateUtc is { } sent && sent.Date <= latest
            ? new DateReading(DateTime.SpecifyKind(sent.Date, DateTimeKind.Utc), new RecognitionNote { Source = RecognitionSource.Text, Kind = ReasonKind.Mail, Value = sent.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture), Unsure = true })
            : null;
    }

    private static DateTime? InName(string name)
    {
        var spaced = name.Replace('_', ' ');
        if (PrintedDates.In(spaced) is [var first, ..])
        {
            return first.Date;
        }

        var compact = CompactDate().Match(spaced);
        return compact.Success && PrintedDates.In($"{compact.Groups["y"].Value}-{compact.Groups["m"].Value}-{compact.Groups["d"].Value}") is [var only] ? only.Date : null;
    }

    // Written long before or after the mail that brought it: rather another date.
    private static bool IsFarFromMail(Candidate candidate, RecognitionInput input)
        => candidate.Score < 80 && input.Source.DateUtc is { } sent && (candidate.Date > sent.Date.AddDays(3) || candidate.Date < sent.Date.AddDays(-400));

    // ----- weighing -------------------------------------------------------------------------------------

    private static IEnumerable<Candidate> Candidates(LetterText letter, LetterKind kind, DateTime latest)
    {
        var printed = letter.Lines.Select(l => (Line: l, Dates: PrintedDates.In(l.Text, letter.IsAmerican))).Where(l => l.Dates.Count > 0).ToList();
        var isPadded = printed.Any(l => l.Dates.Any(d => PaddedDay().IsMatch(l.Line.Text[d.Start..d.End])));
        foreach (var (line, dates) in printed)
        {
            var labels = LabelsOf(line);
            for (var i = 0; i < dates.Count; i++)
            {
                if (dates[i].Date > latest || dates[i].Date.Year < 1950)
                {
                    continue;
                }

                if (Weigh(letter, line, dates, i, labels, kind) is { Score: > 0 } candidate)
                {
                    // "1.06.2026" in a letter that writes "05.06.2026" lost its first digit
                    var isDamaged = OneDigitDay().IsMatch(line.Text[dates[i].Start..dates[i].End]) && isPadded;
                    yield return candidate with { Score = candidate.Score - (isDamaged ? 45 : 0) - (line.Index > 90 ? 20 : line.Index > 50 ? 8 : 0) };
                }
            }
        }
    }

    private static Candidate? Weigh(LetterText letter, LetterText.Line line, IReadOnlyList<PrintedDate> dates, int i, IReadOnlyList<Label> labels, LetterKind kind)
    {
        var date = dates[i];
        Candidate Is(int score, string reason, int from) => new(date.Date, score, reason, Quote(line.Text, from, date), line.Index);

        var from = i == 0 ? 0 : dates[i - 1].End;
        var before = line.Text[from..date.Start];
        var near = labels.Where(l => l.Start >= from && l.End <= date.Start).ToList();

        if (IsInRange(line.Text, dates, i))
        {
            // a statement is dated by the end of its period when it has no date of its own
            return kind == LetterKind.Statement && i > 0 ? Is(EndOfPeriod, ReasonKind.Label, dates[i - 1].Start) : null;
        }

        // "Köln, den 14. März 2026", but not "geboren in Köln, 14.05.1992"
        if (dates.Count == 1 && near.All(l => l.Meaning.IsPreposition || l.Meaning.Role == Role.Document) && Town().Match(before) is { Success: true } town && Money.NormalizeCurrency(town.Groups["town"].Value) is null && !Weekdays.Contains(LetterText.Fold(town.Groups["town"].Value)) && PrintedDates.MonthOf(town.Groups["town"].Value) is null
            && LabelsOf(new LetterText.Line(0, town.Groups["town"].Value, LetterText.WordsOf(town.Groups["town"].Value))).Count == 0
            && (line.Index < letter.HeadEnd || LetterText.WordsOf(before).Count <= 4))
        {
            return Is(BesideTown, ReasonKind.Position, from + town.Groups["town"].Index);
        }

        // "Rechnungsdatum Fällig am 14.03.2026 28.03.2026": as many labels in front as dates behind them
        var strong = labels.Where(l => !l.Meaning.IsPreposition).ToList();
        if (dates.Count > 1 && strong.Count == dates.Count && strong[^1].End <= dates[0].Start)
        {
            return ByLabel(letter, line, strong[i], date, kind);
        }

        if (near.Count > 0)
        {
            // "Rechnungsdatum / Lieferdatum 14.03.2026": the document's own label counts, whatever else the date is
            var own = near.Where(l => l.Meaning.Role == Role.Document).ToList();
            var isBoth = own.Count > 0 && near.All(l => l.Meaning.Role is Role.Document or Role.Delivery);
            var chosen = isBoth ? own.MaxBy(l => l.Meaning.Score) : near[^1];
            var between = LetterText.WordsOf(line.Text[chosen.End..date.Start]);
            if (between.Count <= (chosen.Meaning.Score == JustDatum ? 1 : 3) && !SentenceEnd().IsMatch(line.Text[chosen.End..date.Start]))
            {
                // "Geburtsdatum Vertragsnummer Datum 11.03.1982 791942 ...": the head of a table read into one line with its values
                var isTable = between.Any(w => w.Text.Count(char.IsDigit) >= 4) || (!isBoth && chosen.Meaning.Role == Role.Document && near.Any(l => l.Meaning.Role is Role.Other or Role.Delivery or Role.Order && !l.Meaning.IsPreposition));
                return isTable ? null : ByLabel(letter, line, chosen, date, kind);
            }
        }

        var words = LetterText.WordsOf(before);
        var after = LetterText.WordsOf(line.Text[date.End..(i + 1 < dates.Count ? dates[i + 1].Start : line.Text.Length)]);
        if (after.Take(3).Any(w => Afterwards.Contains(w.Fold)) || line.Text[..date.Start].TrimEnd().EndsWith('*'))
        {
            return null;
        }

        // a booking or a position: the date first, the amount last
        if (words.Count == 0 && LetterKinds.EndsWithAmount(line.Text))
        {
            return null;
        }

        var others = line.Words.Count(w => !dates.Any(d => w.Start < d.End && d.Start < w.End) && !Weekdays.Contains(w.Fold) && !NoText.Contains(w.Fold) && !w.IsNumber);
        var above = others <= 6 && !(kind == LetterKind.Statement && others > 0 && words.Count == 0) ? LabelAbove(letter, line, dates, i, kind) : null;
        if (above is { } label)
        {
            return label.Meaning.Role switch
            {
                Role.Document when !(kind == LetterKind.Reminder && label.Meaning.Score == 100) => Is(label.Meaning.Score - 3, ReasonKind.Label, date.Start) with { Text = $"{label.Text} {Printed(line.Text, date)}" },
                Role.Delivery => Is(label.Meaning.Score - 2, ReasonKind.Label, date.Start) with { Text = $"{label.Text} {Printed(line.Text, date)}" },
                _ => null,
            };
        }

        var isHead = line.Index < letter.HeadEnd;
        if (Time().IsMatch(line.Text[date.End..]) && kind is LetterKind.Receipt or LetterKind.None && others <= 6)
        {
            return Is(WithTime, ReasonKind.Position, date.Start);
        }

        if (others == 0)
        {
            return isHead ? Is(AloneInHead, ReasonKind.Position, date.Start) : line.Index >= letter.Lines.Count - 5 ? Is(AtSignature, ReasonKind.Position, date.Start) : null;
        }

        if (!isHead)
        {
            return null;
        }

        // "Kontoauszug 3/2026 31.03.2026"
        if (LetterKinds.NameAt(line.Words, LetterKinds.SkipLeading(line.Words)) is { } name && name.Kind == kind && line.Words.Count <= 12)
        {
            return Is(BesideHeading, ReasonKind.Position, 0);
        }

        return others <= 4 && !LetterKinds.EndsWithAmount(line.Text) ? Is(SomewhereInHead, ReasonKind.Position, from) : null;
    }

    private static Candidate? ByLabel(LetterText letter, LetterText.Line line, Label label, PrintedDate date, LetterKind kind)
    {
        Candidate Is(int score, string reason, int from) => new(date.Date, score, reason, Quote(line.Text, from, date), line.Index);
        switch (label.Meaning.Role)
        {
            case Role.Document:
                // the invoice a reminder is about, not the reminder
                return kind == LetterKind.Reminder && label.Meaning.Score == 100 && LetterText.WordsOf(line.Text[label.Start..label.End])[0].Fold is var word && InvoiceWords.Contains(word)
                    ? null
                    : Is(label.Meaning.Score, ReasonKind.Label, label.Start);
            case Role.Of:
                return OfPaper(letter, line, label, kind) is { } paper ? Is(paper.Score, ReasonKind.Label, paper.Start) : null;
            case Role.Delivery:
                return Is(label.Meaning.Score, ReasonKind.Label, label.Start);
            case Role.Order:
                // only for the paper about the order itself; an invoice comes days later
                return kind is LetterKind.OrderConfirmation or LetterKind.Order or LetterKind.None ? Is(label.Meaning.Score, ReasonKind.Label, label.Start) : null;
            case Role.Paid:
                return kind is LetterKind.Receipt or LetterKind.Invoice or LetterKind.None ? Is(label.Meaning.Score, ReasonKind.Label, label.Start) : null;
            case Role.Period or Role.Balance when kind == LetterKind.Statement:
                return Is(EndOfPeriod, ReasonKind.Label, label.Start);
            default:
                return kind == LetterKind.Statement && LetterText.WordsOf(line.Text[label.Start..label.End])[0].Fold is "stand" or "per" ? Is(EndOfPeriod, ReasonKind.Label, label.Start) : null;
        }
    }

    /// <summary>What "vom 14.03.2026" is the date of: the paper named before it, when that is this one.</summary>
    private static (int Score, int Start)? OfPaper(LetterText letter, LetterText.Line line, Label of, LetterKind kind)
    {
        var words = line.Words;
        var last = of.FirstWord - 1;
        var isLineAbove = last < 0;
        if (isLineAbove)
        {
            // "Dated 14 March 2026"
            if (LetterText.Fold(line.Text[of.Start..of.End]) == "dated")
            {
                return (InHeading, of.Start);
            }

            // the heading "RECHNUNG", and "vom 14.03.2026" below it
            if (line.Index == 0)
            {
                return null;
            }

            words = letter.Lines[line.Index - 1].Words;
            last = words.Count - 1;
        }

        for (var i = last; i >= Math.Max(0, last - 8); i--)
        {
            if (OtherPapers.At(words, i) is not null)
            {
                return null;
            }

            // "Rechnungs-Nr. 4711 vom" names the invoice too
            var named = LetterKinds.NameAt(words, i) ?? (LetterKinds.Phrases.At(words, i) is { Value: (LetterKind.Invoice, 1, _) } number ? (LetterKind.Invoice, number.Length) : null);
            if (named is not { } name)
            {
                continue;
            }

            // "gegen Ihren Bescheid", and "Ihre Kündigung" is the letter of the one this is written to
            var isTheirs = i > 0 && (PointingAway.Contains(words[i - 1].Fold) || (words[i - 1].Fold is "ihre" or "ihr" or "your" && name.Kind is LetterKind.Cancellation or LetterKind.Order or LetterKind.Inquiry));
            if (isTheirs || (name.Kind != kind && (kind != LetterKind.None || name.Kind == LetterKind.Order)))
            {
                return null;
            }

            var isHeading = line.Index < letter.HeadEnd || line.Words.Count <= 9;
            return (isHeading ? InHeading : kind == LetterKind.None ? Sure - 5 : BesideHeading, isLineAbove ? 0 : words[i].Start);
        }

        // "Nr. 4711 vom 14.03.2026" somewhere below the heading
        if (!isLineAbove && kind != LetterKind.None && line.Index < letter.HeadEnd && last <= 3 && line.Words.Take(last + 1).All(w => w.Text.Any(char.IsDigit) || w.Fold is "nr" or "no" or "nummer"))
        {
            return (BesideHeading, 0);
        }

        // "Wartungsarbeiten am Hausanschluss vom 14.03.2026": a subject at least, whatever kind of paper it is
        var isSubject = !isLineAbove && letter.Salutation >= 0 && Math.Abs(line.Index - letter.Salutation) == 1 && char.IsUpper(line.Text[0]) && line.Words.Count <= 10;
        return isSubject && kind == LetterKind.None && PrintedDates.In(line.Text) is [.., var end] && end.End >= line.Text.Length - 1 ? (SomewhereInHead, 0) : null;
    }

    // ----- labels ---------------------------------------------------------------------------------------

    private static List<Label> LabelsOf(LetterText.Line line)
    {
        var labels = new List<Label>();
        for (var i = 0; i < line.Words.Count; i++)
        {
            var (length, meaning) = Labels.At(line.Words, i) is { } found ? found
                : line.Words[i].Fold.Length > 7 && line.Words[i].Fold.EndsWith("datnm", StringComparison.Ordinal) ? (1, new Meaning(Role.Other)) // every other kind of date: Ablesedatum, Kündigungsdatum
                : (0, default);
            if (length > 0)
            {
                labels.Add(new Label(meaning, line.Words[i].Start, line.Words[i + length - 1].End, i));
                i += length - 1;
            }
        }

        return labels;
    }

    /// <summary>The label of a date in the line above (a table), or in the column of labels above a column of values.</summary>
    private static (Meaning Meaning, string Text)? LabelAbove(LetterText letter, LetterText.Line line, IReadOnlyList<PrintedDate> dates, int index, LetterKind kind)
    {
        if (line.Index == 0)
        {
            return null;
        }

        if (letter.Counterpart(line) is { } own && LabelsOf(own) is [var only, ..])
        {
            return (only.Meaning, own.Text[only.Start..only.End]);
        }

        var header = letter.Lines[line.Index - 1];
        var labels = LabelsOfHeader(header);

        // the table of a reminder: "Invoice  Date  Due date  Outstanding"
        var isClaims = kind == LetterKind.Reminder && header.Words.Any(w => InvoiceWords.Contains(w.Fold)) && header.Words.Any(w => ClaimWords.Contains(w.Fold));
        if (labels.Count == 0 || isClaims)
        {
            return isClaims ? (new Meaning(Role.Other), header.Text) : null;
        }

        // a period is one value of the table, though it is two dates
        var values = Enumerable.Range(0, dates.Count).Where(i => i == 0 || !Between().IsMatch(line.Text[dates[i - 1].End..dates[i].Start])).ToList();
        var value = values.IndexOf(index);
        var at = value < 0 ? -1
            : labels.Count == values.Count ? value
            : values.Count == 1 && dates[^1].End >= line.Text.Length - 1 && labels[^1].End >= header.Text.Length - 1 ? labels.Count - 1
            : values.Count == 1 && dates[0].Start == 0 && labels[0].Start == 0 ? 0
            : -1;
        return at < 0 ? null : (labels[at].Meaning, header.Text[labels[at].Start..labels[at].End]);
    }

    /// <summary>How many words of the line the date label at its beginning has, 0 without one ("Patient geb." has two).</summary>
    internal static int LabelLength(LetterText.Line line)
        => LabelsOf(line).FirstOrDefault(l => !l.Meaning.IsPreposition && l.FirstWord <= 1) is { End: > 0 } label ? line.Words.Count(w => w.Start < label.End) : 0;

    /// <summary>The date labels of a line that is only labels: the head of a table, not a sentence with "Termin" in it.</summary>
    private static List<Label> LabelsOfHeader(LetterText.Line header)
    {
        if (header.Text.Count(char.IsDigit) > 2 || header.Words.Count > 14)
        {
            return [];
        }

        var labels = LabelsOf(header).Where(l => !l.Meaning.IsPreposition || l.Meaning.Role == Role.Of).ToList();
        var known = labels.Count + Enumerable.Range(0, header.Words.Count).Count(i => ReferenceBlock.Labels.At(header.Words, i) is not null);
        return labels.Any(l => !l.Meaning.IsPreposition) && (known >= 2 || header.Words.Count <= 3) ? labels.Where(l => !l.Meaning.IsPreposition).ToList() : [];
    }

    // ----- small things ---------------------------------------------------------------------------------

    /// <summary>01.05.2026 - 31.05.2026, "vom 01.05.2026 bis zum 31.05.2026", "01.05. bis 31.05.2026".</summary>
    private static bool IsInRange(string line, IReadOnlyList<PrintedDate> dates, int i)
        => (i > 0 && Between().IsMatch(line[dates[i - 1].End..dates[i].Start]))
            || (i + 1 < dates.Count && Between().IsMatch(line[dates[i].End..dates[i + 1].Start]))
            || HalfRange().IsMatch(line[..dates[i].Start]);

    private static string Printed(string line, PrintedDate date) => LetterText.Shorten(line[date.Start..date.End], 40);

    private static string Quote(string line, int from, PrintedDate date)
        => date.End - from <= 60 ? LetterText.Shorten(line[from..date.End], 60) : LetterText.Shorten(line[from..], 25) + " … " + Printed(line, date);

    [GeneratedRegex(@"(?<town>\p{Lu}[\p{L}.\-]{2,})(?:\s?\([\p{L}. ]+\))?\s*(?:,\s*(?:den|dem|the|am)?|\sden)\s*$")]
    private static partial Regex Town();

    [GeneratedRegex(@"^\s*(?:-|–|—|bis(?: zum| einschließlich)?|to|until|through|und|and)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Between();

    [GeneratedRegex(@"(?<!\d[.,])\b\d{1,2}\.\s?\d{1,2}\.?\s*(?:-|–|—|bis(?: zum)?)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex HalfRange();

    [GeneratedRegex(@"[.!?]\s+\p{Lu}")]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"^\s*(?:,|/|-|um|at)?\s*\d{1,2}[:.]\d{2}(?:[:.]\d{2})?\b")]
    private static partial Regex Time();

    [GeneratedRegex(@"^0\d\s?[./]")]
    private static partial Regex PaddedDay();

    [GeneratedRegex(@"^\d\s?[./]\s?\d")]
    private static partial Regex OneDigitDay();

    [GeneratedRegex(@"(?<!\d)(?<y>(?:19|20)\d{2})(?<m>\d{2})(?<d>\d{2})(?!\d)")]
    private static partial Regex CompactDate();
}
