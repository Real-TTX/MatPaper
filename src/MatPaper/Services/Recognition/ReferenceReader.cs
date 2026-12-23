using System.Text.RegularExpressions;

namespace MatPaper.Services.Recognition;

/// <summary>
/// Invoice number, due date and the seller's identifiers from the text. Marks of the recipients, an account that is debited and "Ihre USt-IdNr." are the
/// reader's own side, never the seller's.
/// </summary>
public static partial class ReferenceReader
{
    private const int LongestTerm = 120;

    private static readonly PhraseList<int> NumberLabels = new(
        (["rechnungsnummer", "rechnungs nummer", "rechnungs nr", "rechnungsnr", "rechnung nr", "rechnung nummer", "rechn nr", "rg nr", "rgnr", "re nr", "faktura nr", "fakturanummer", "gutschrift nr", "gutschriftsnummer", "liquidation nr",
            "privatliquidation nr", "invoice number", "invoice no", "invoice nr", "invoice id", "credit note number", "credit note no"], 3),
        (["rechnung", "invoice", "liquidation", "privatliquidation", "gutschrift", "faktura", "credit note"], 2),
        (["belegnummer", "beleg nr", "belegnr", "receipt number", "receipt no", "document number"], 1));

    // What stands next to the number in a table besides the labels of a reference block.
    private static readonly PhraseList<bool> OtherColumns = new(
        ["datum", "rechnungsdatum", "rg datum", "belegdatum", "ausstellungsdatum", "datum der rechnung", "lieferdatum", "leistungsdatum", "bestelldatum", "auftragsdatum", "geburtsdatum", "geb am", "patient geb", "ihr schreiben vom", "ihre nachricht vom", "zeitraum",
            "abrechnungszeitraum", "leistungszeitraum", "fälligkeit", "fälligkeitsdatum", "fällig am", "zahlbar bis", "zahlungsziel", "betrag", "date", "invoice date", "due date", "amount"], true);

    private static readonly PhraseList<bool> DueLabels = new(
        ["fällig am", "fällig zum", "fällig bis", "fällig", "fälligkeit", "fälligkeitsdatum", "fälligkeitstermin", "zahlbar bis", "zahlbar bis zum", "zahlbar am", "zahlbar spätestens", "zahlungsziel", "zahlungstermin", "zahlungsfrist", "zahlen bis",
            "zu zahlen bis", "due date", "due on", "due by", "payment due", "payment due date", "payable by", "pay by", "abbuchung am", "abbuchungsdatum", "abbuchungstermin", "einzug am", "due"], true);

    // Words that make "bis zum 28.03.2026" and "innerhalb von 14 Tagen" about paying, and not about a cancellation or an objection.
    private static readonly HashSet<string> Paying = LetterText.Folded(
        "zahlbar", "zahlen", "zahlung", "zahlungsziel", "zahlungsbedingungen", "zahlungsbedingung", "überweisen", "überweisung", "begleichen", "betrag", "rechnungsbetrag", "gesamtbetrag", "abgebucht", "abbuchen", "eingezogen", "einziehen", "lastschrift", "netto",
        "fällig", "payable", "payment", "pay", "settle", "outstanding", "due", "net", "terms", "ausgleich", "rechnungserhalt");
    private static readonly HashSet<string> Mentioning = LetterText.Folded("zu", "zur", "unserer", "unsere", "ihrer", "auf", "der", "gegen", "aus", "mit", "to", "for", "against");
    private static readonly HashSet<string> NotPaying = LetterText.Folded("widerrufen", "widerruf", "widerrufsrecht", "kündigen", "kündigung", "einspruch", "widerspruch", "klage", "einwände", "zurücksenden", "rückgabe", "gültig", "termin", "erhalten", "bezahlt", "gezahlt", "beglichen", "return", "cancel", "valid", "received", "paid");

    public static ReferenceReading Read(RecognitionInput input)
    {
        var letter = new LetterText(input.Text);
        var kind = TypeReader.KindOf(letter, input);
        var invoice = input.Invoice;

        // a statement shows the account of the one who gets it, not one to pay to
        var iban = invoice?.SellerIban ?? (kind is LetterKind.Statement or LetterKind.Payslip ? null : SellerIban(letter, input));
        var number = invoice?.InvoiceNumber ?? InvoiceNumber(letter, kind);
        return new ReferenceReading(number, invoice?.DueDate ?? DueDate(letter, input), iban, invoice?.SellerVatId ?? SellerVatId(letter, input));
    }

    // ----- the number -----------------------------------------------------------------------------------

    private static string? InvoiceNumber(LetterText letter, LetterKind kind)
    {
        // the bookings of a statement name other people's invoices; other papers only mention one ("Rechnung 4711 folgt"), there it takes a real label
        if (kind is LetterKind.Statement or LetterKind.Payslip)
        {
            return null;
        }

        var least = kind is LetterKind.None or LetterKind.Invoice or LetterKind.CreditNote or LetterKind.Reminder or LetterKind.Receipt ? 1 : 3;
        (string Number, int Score)? best = null;
        foreach (var line in letter.Lines)
        {
            for (var i = 0; i < line.Words.Count; i++)
            {
                // "Schlussrechnung 4711" is as good as "Rechnung 4711"
                var label = NumberLabels.At(line.Words, i) ?? (LetterKinds.NameAt(line.Words, i) is { Length: 1, Kind: LetterKind.Invoice or LetterKind.CreditNote } ? (1, 2) : (0, 0));
                if (label.Value == 0 || label.Value < least || (label.Value < 3 && kind == LetterKind.None && LetterKinds.EndsWithAmount(line.Text)))
                {
                    continue; // "03.03. Lastschrift Rechnung 4711  -44,95" is a booking
                }

                // "Rechnungskorrektur GS-87 zur Rechnung RE-1441": only a reminder is about the invoice it names
                if (label.Value == 2 && kind != LetterKind.Reminder && i > 0 && Mentioning.Contains(line.Words[i - 1].Fold))
                {
                    continue;
                }

                var rest = line.Text[line.Words[i + label.Length - 1].End..];
                var number = label.Value == 2 && !StartsLikeNumber().IsMatch(rest) ? null
                    : NumberAt(rest, label.Value) ?? (label.Value == 2 ? null : letter.Counterpart(line) is { } value ? NumberAt(value.Text, label.Value) : NumberBelow(letter, line, i));
                var score = label.Value * 10 - Math.Min(line.Index / 10, 5);
                if (number is not null && (best is null || score > best.Value.Score))
                {
                    best = (number, score);
                }

                i += label.Length - 1;
            }
        }

        return best?.Number ?? (kind is LetterKind.Invoice or LetterKind.CreditNote ? NumberOfHeading(letter) : null);
    }

    /// <summary>The heading "RECHNUNG", and "Nr. 118 vom 05.02.2026" somewhere below it or "Nr. 118" at the end of one of the next lines (the right one of two columns).</summary>
    private static string? NumberOfHeading(LetterText letter)
    {
        var heading = -10;
        foreach (var line in letter.Lines.Take(letter.HeadEnd))
        {
            if ((OwnLine().Match(line.Text) is { Success: true } own ? own : line.Index - heading <= 3 ? AtEndOfLine().Match(line.Text) : Match.Empty) is { Success: true } found)
            {
                return found.Groups["number"].Value;
            }

            if (line.Words.Count > 0 && LetterKinds.NameAt(line.Words, line.Words.Count - 1) is { Kind: LetterKind.Invoice or LetterKind.CreditNote })
            {
                heading = line.Index;
            }
        }

        return null;
    }

    private static string? NumberAt(string rest, int strength)
    {
        var match = NumberValue().Match(rest);
        if (!match.Success)
        {
            return null;
        }

        var number = match.Groups["number"].Value.TrimEnd('.', '-', '/', ',');
        if (!number.Any(char.IsAsciiDigit) || number.Length < (strength == 3 ? 1 : 3) || (strength < 3 && Month().IsMatch(number)) || DamagedDate().IsMatch(number) || BeginsIban().IsMatch(number)
            || PrintedDates.In(rest) is [var date, ..] && date.Start <= match.Groups["number"].Index)
        {
            return null;
        }

        // "12 3456 7890 1234": a long number set in groups, as phone companies do
        var groups = strength == 3 && number.Length is 2 or 3 or 4 ? NumberGroups().Match(rest[match.Groups["number"].Index..]) : Match.Empty;
        return groups.Success ? groups.Value.Trim() : LetterText.WithDigits(number);
    }

    /// <summary>The number under its label: the only value of the next line, or the one in the same column of a table.</summary>
    private static string? NumberBelow(LetterText letter, LetterText.Line line, int labelAt)
    {
        // in a column of labels with a line missing nobody knows which value is whose
        if (line.Index + 1 >= letter.Lines.Count || (line.Index > 0 && ReferenceBlock.IsLabel(letter.Lines[line.Index - 1])))
        {
            return null;
        }

        var before = 0;
        for (var i = 0; i < labelAt; i++)
        {
            if ((ReferenceBlock.Labels.At(line.Words, i) ?? OtherColumns.At(line.Words, i)) is { } other)
            {
                before++;
                i += other.Length - 1;
            }
        }

        // a date is one cell, and a period of two dates too
        var values = letter.Lines[line.Index + 1].Text;
        foreach (var date in PrintedDates.In(values).Reverse())
        {
            values = values[..date.Start] + "*" + values[date.End..];
        }

        var cells = Period().Replace(values, "*").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return before < cells.Length ? NumberAt(cells[before], 3) : null;
    }

    // ----- the due date ---------------------------------------------------------------------------------

    private static DateTime? DueDate(LetterText letter, RecognitionInput input)
    {
        var reading = DateReader.Read(input);
        var document = reading is { Note.Unsure: false } ? reading.Date : (DateTime?)null;
        bool IsPossible(DateTime due) => document is { } date ? due >= date && due <= date.AddDays(LongestTerm) : input.Today == default || due <= input.Today.AddDays(LongestTerm);

        foreach (var line in letter.Lines)
        {
            var dates = PrintedDates.In(line.Text, letter.IsAmerican).Concat(document is { } from ? PrintedDates.WithoutYear(line.Text, from) : []).OrderBy(d => d.Start).ToList();
            for (var i = 0; i < line.Words.Count && dates.Count > 0; i++)
            {
                if (DueLabels.At(line.Words, i) is { } label)
                {
                    var end = line.Words[i + label.Length - 1].End;
                    if (IsDiscount(SentenceAround(line.Text, line.Words[i].Start)))
                    {
                        // "zahlbar bis 22.03.2026 mit 2 % Skonto, bis 13.04.2026 ohne Abzug": the later day is the one to pay by
                        if (dates.Count(d => d.Start >= end) > 1 && IsPossible(dates[^1].Date))
                        {
                            return dates[^1].Date;
                        }

                        continue;
                    }

                    var next = dates.FirstOrDefault(d => d.Start >= end);
                    if (next.End > 0 && LetterText.WordsOf(line.Text[end..next.Start]).Count <= 4 && IsPossible(next.Date))
                    {
                        return next.Date;
                    }

                    // "am 28.03.2026 fällig"
                    var previous = dates.LastOrDefault(d => d.End <= line.Words[i].Start);
                    if (previous.End > 0 && line.Text[previous.End..line.Words[i].Start].Trim().Length == 0 && IsPossible(previous.Date))
                    {
                        return previous.Date;
                    }
                }
            }
        }

        // the label in one column, its date in the next
        foreach (var line in letter.Lines.Where(l => l.Words.Count > 0 && DueLabels.At(l.Words, 0) is not null))
        {
            if (letter.Counterpart(line) is { } value && PrintedDates.In(value.Text, letter.IsAmerican) is [var only] && IsPossible(only.Date))
            {
                return only.Date;
            }
        }

        // "Bitte überweisen Sie den Betrag bis zum 28.03.2026", also over two lines
        for (var i = 0; i < letter.Lines.Count; i++)
        {
            var text = i + 1 < letter.Lines.Count ? letter.Lines[i].Text + " " + letter.Lines[i + 1].Text : letter.Lines[i].Text;
            foreach (Match match in By().Matches(text))
            {
                var sentence = SentenceAround(text, match.Index);
                var rest = text[match.Index..Math.Min(text.Length, match.Index + 40)];
                var due = PrintedDates.In(rest, letter.IsAmerican).Concat(document is { } from ? PrintedDates.WithoutYear(rest, from) : []).OrderBy(d => d.Start).FirstOrDefault();
                var isDeadline = match.Value.StartsWith("bis", StringComparison.OrdinalIgnoreCase) || match.Value.StartsWith("spät", StringComparison.OrdinalIgnoreCase) || match.Value.StartsWith("by", StringComparison.OrdinalIgnoreCase);
                if (due.End > 0 && due.Start <= match.Length + 2 && (isDeadline || document is not null) && IsAboutPaying(sentence) && IsPossible(due.Date))
                {
                    if (!IsDiscount(sentence))
                    {
                        return due.Date;
                    }

                    if (PrintedDates.In(sentence, letter.IsAmerican) is [_, .., var last] && IsPossible(last.Date))
                    {
                        return last.Date;
                    }
                }
            }
        }

        // "zahlbar innerhalb von 14 Tagen" is a date only when the letter has one
        return document is { } known && Days(letter) is { } days ? known.AddDays(days) : null;
    }

    /// <summary>The days to pay in: with a discount for the quick ones, the longer term counts; the one of the discount alone is none.</summary>
    private static int? Days(LetterText letter)
    {
        for (var i = 0; i < letter.Lines.Count; i++)
        {
            var text = i + 1 < letter.Lines.Count ? letter.Lines[i].Text + " " + letter.Lines[i + 1].Text : letter.Lines[i].Text;
            var days = Term().Matches(text)
                .Select(m => (Match: m, Sentence: SentenceAround(text, m.Index)))
                .Where(t => IsAboutPaying(t.Sentence) && (!IsDiscount(t.Sentence) || Term().Count(t.Sentence) > 1))
                .Select(t => int.Parse(t.Match.Groups["days"].Value))
                .Where(d => d is > 0 and <= LongestTerm)
                .ToList();
            if (days.Count > 0)
            {
                return days.Max();
            }
        }

        return null;
    }

    private static bool IsAboutPaying(string sentence)
    {
        var words = LetterText.WordsOf(sentence);
        return words.Any(w => Paying.Contains(w.Fold)) && !words.Any(w => NotPaying.Contains(w.Fold));
    }

    private static bool IsDiscount(string sentence) => LetterText.WordsOf(sentence).Any(w => w.Fold is "skonto" or "discount");

    private static string SentenceAround(string text, int index)
    {
        var start = 0;
        var end = text.Length;
        foreach (Match match in SentenceEnd().Matches(text))
        {
            if (match.Index < index) { start = match.Index + 1; }
            else { end = match.Index; break; }
        }

        return text[start..end];
    }

    // ----- IBAN and VAT id ------------------------------------------------------------------------------

    private static string? SellerIban(LetterText letter, RecognitionInput input)
    {
        var own = input.Recipients.SelectMany(r => r.Ibans).Select(Compact).ToHashSet(StringComparer.Ordinal);
        (string Iban, int Score)? best = null;
        foreach (var line in letter.Lines)
        {
            foreach (Match match in IbanStart().Matches(line.Text))
            {
                if (IbanAt(line.Text, match.Index) is not { } iban || own.Contains(iban) || IsDebited(letter, line, match.Index))
                {
                    continue;
                }

                var score = Bank().IsMatch(line.Text) ? 2 : line.Index > 0 && Bank().IsMatch(letter.Lines[line.Index - 1].Text) ? 1 : 0;
                if (best is null || score > best.Value.Score)
                {
                    best = (iban, score);
                }
            }
        }

        return best?.Iban;
    }

    /// <summary>The IBAN that starts at <paramref name="index"/>, with misread digits put right when the check digits then fit.</summary>
    private static string? IbanAt(string line, int index)
    {
        var country = line.Substring(index, 2).ToUpperInvariant();
        if (!IbanLengths.TryGetValue(country, out var length))
        {
            return null;
        }

        var characters = new List<char>(length);
        for (var i = index; i < line.Length && characters.Count < length; i++)
        {
            var c = line[i];
            if (char.IsAsciiLetterOrDigit(c) || c == '|')
            {
                characters.Add(char.ToUpperInvariant(c));
            }
            else if (c is not (' ' or '.' or '-'))
            {
                break;
            }
        }

        if (characters.Count < length)
        {
            return null;
        }

        var iban = new string(characters.ToArray());
        if (DocumentFingerprint.IsIban(iban))
        {
            return iban;
        }

        return country is "DE" or "AT" or "CH" && LetterText.Digits(iban[2..]) is { } digits && DocumentFingerprint.IsIban(country + digits) ? country + digits : null;
    }

    // "Wir buchen den Betrag von Ihrem Konto DE.. ab": the account of the one who pays
    private static bool IsDebited(LetterText letter, LetterText.Line line, int index)
    {
        var before = (line.Index > 0 ? letter.Lines[line.Index - 1].Text + " " : string.Empty) + line.Text[..index];
        return Debited().IsMatch(before.Length > 140 ? before[^140..] : before);
    }

    private static string? SellerVatId(LetterText letter, RecognitionInput input)
    {
        var own = input.Recipients.SelectMany(r => r.VatIds).Select(Compact).ToHashSet(StringComparer.Ordinal);
        var names = input.Recipients.SelectMany(r => r.Names).Where(n => n.Length >= 5).ToList();
        (string Id, int Score)? best = null;
        foreach (var line in letter.Lines)
        {
            foreach (Match match in VatId().Matches(line.Text))
            {
                var id = Compact(match.Value);
                if (id.StartsWith("DE", StringComparison.Ordinal))
                {
                    if (LetterText.Digits(id[2..]) is not { } digits || (digits != id[2..] && !HasCheckDigit(digits)))
                    {
                        continue;
                    }

                    id = "DE" + digits;
                }

                var before = line.Text[..match.Index];
                if (own.Contains(id) || YourVat().IsMatch(before) || (line.Index > 0 && before.Trim().Length == 0 && YourVat().IsMatch(letter.Lines[line.Index - 1].Text)) || IsBelowRecipient(letter, line, names))
                {
                    continue;
                }

                var isLabelled = VatLabel().IsMatch(before) || (line.Index > 0 && VatLabel().IsMatch(letter.Lines[line.Index - 1].Text));
                if (!isLabelled && !id.StartsWith("DE", StringComparison.Ordinal) && !id.StartsWith("ATU", StringComparison.Ordinal))
                {
                    continue; // "FR 12345678901" may be anything without its label
                }

                var score = (isLabelled ? 2 : 0) + (id.StartsWith("DE", StringComparison.Ordinal) && HasCheckDigit(id[2..]) ? 1 : 0);
                if (best is null || score > best.Value.Score)
                {
                    best = (id, score);
                }
            }
        }

        return best?.Id;
    }

    // "For / Mustermann IT GmbH / VAT ID: DE455667780": the end of the buyer's address
    private static bool IsBelowRecipient(LetterText letter, LetterText.Line line, List<string> names)
        => line.Words.Count <= 5 && letter.Lines.Skip(Math.Max(0, line.Index - 4)).Take(Math.Min(4, line.Index)).Any(l => l.Words.Count <= 8 && names.Any(n => l.Text.Contains(n, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The check digit of a German VAT id (ISO 7064, mod 11, 10).</summary>
    internal static bool HasCheckDigit(string digits)
    {
        if (digits.Length != 9)
        {
            return false;
        }

        var product = 10;
        for (var i = 0; i < 8; i++)
        {
            var sum = (digits[i] - '0' + product) % 10;
            product = 2 * (sum == 0 ? 10 : sum) % 11;
        }

        return (11 - product) % 10 == digits[8] - '0';
    }

    private static string Compact(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static readonly Dictionary<string, int> IbanLengths = new(StringComparer.Ordinal)
    {
        ["DE"] = 22, ["AT"] = 20, ["CH"] = 21, ["LI"] = 21, ["LU"] = 20, ["NL"] = 18, ["BE"] = 16, ["FR"] = 27, ["IT"] = 27, ["ES"] = 24, ["PT"] = 25, ["GB"] = 22, ["IE"] = 22, ["DK"] = 18, ["SE"] = 24, ["NO"] = 15,
        ["FI"] = 18, ["PL"] = 28, ["CZ"] = 24, ["SK"] = 24, ["HU"] = 28, ["SI"] = 19, ["HR"] = 21, ["LT"] = 20, ["LV"] = 21, ["EE"] = 20, ["RO"] = 24, ["BG"] = 22, ["GR"] = 27, ["MT"] = 31, ["CY"] = 28,
    };

    [GeneratedRegex(@"^\s*(?:-?\s*(?:nr|nummer|no|number)\b\.?)?\s*#?:?\s*[A-Z]{0,5}[-/ ]?\d", RegexOptions.IgnoreCase)]
    private static partial Regex StartsLikeNumber();

    [GeneratedRegex(@"^\s*(?:(?:nr|nummer|no|number)\b)?[\s.:#]*(?<number>[A-Z0-9][A-Z0-9]*(?:[-/._]+[A-Z0-9]+)*(?:(?<=(?:^|[\s.:#])(?:RE|RG|R|INV|RN|GS|AR)) \d[A-Z0-9/-]*)?)", RegexOptions.IgnoreCase)]
    private static partial Regex NumberValue();

    [GeneratedRegex(@"^\d{2,4}(?: \d{3,4}){2,4}(?![\d.,/-])")]
    private static partial Regex NumberGroups();

    [GeneratedRegex(@"^(?:0?[1-9]|1[0-2])[/.-](?:20)?\d{2}$|^20\d{2}$")]
    private static partial Regex Month();

    [GeneratedRegex(@"^\d{1,2}[.,]\d{1,2}[.,]\d{2,4}$")]
    private static partial Regex DamagedDate();

    [GeneratedRegex(@"^\s*(?:Nr|No)\.?\s*(?<number>[A-Z0-9/-]*\d[A-Z0-9/-]*)\s+(?:vom|of|from)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OwnLine();

    [GeneratedRegex(@"(?:^|\s{3,})(?:Nr|No)\.?:?\s*(?<number>[A-Z0-9/-]*\d[A-Z0-9/-]*)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex AtEndOfLine();

    [GeneratedRegex(@"\*\s*(?:-|–|bis(?: zum)?|to)\s*\*")]
    private static partial Regex Period();

    // the first group of an account set in groups of four
    [GeneratedRegex(@"^(?:DE|AT|CH|LU|NL|BE|FR)\d{2}$")]
    private static partial Regex BeginsIban();

    [GeneratedRegex(@"\b(?:bis|bis zum|bis spätestens|spätestens (?:am|zum|bis)|bis spätestens zum|am|zum|by|until|before)\s+(?=\S{0,3}\d)", RegexOptions.IgnoreCase)]
    private static partial Regex By();

    [GeneratedRegex(@"\b(?:(?:innerhalb|innert|binnen|within)\s+(?:von\s+|of\s+)?(?<days>\d{1,3})\s*(?:kalender|werk)?(?:tagen?|days)|(?<days>\d{1,3})\s+tagen?\b|net\s+(?<days>\d{1,3})\b|(?<days>\d{1,3})\s+days\b)", RegexOptions.IgnoreCase)]
    private static partial Regex Term();

    [GeneratedRegex(@"(?<!\b\p{L}{1,3}|\d)[.!?](?=\s+\p{Lu})")]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])[A-Z]{2}(?=[0-9OolISB|]{2}[ .]?[A-Z0-9oli|])")]
    private static partial Regex IbanStart();

    [GeneratedRegex(@"bankverbindung|unser(?:e|em)?\s+konto|mein\s+konto|das\s+konto|konto\s+der|empfänger|überweis|kontoinhaber|bank\s+details|bic", RegexOptions.IgnoreCase)]
    private static partial Regex Bank();

    [GeneratedRegex(@"(?:von\s+(?:ihrem|dem|deinem)\s+konto|ihre?r?\s+(?:iban|bankverbindung|konto)|lastschrift\s+von|konto\s*inhaber(?:in)?\s+zahlungspflichtig|zahlungspflichtig|vom\s+konto|abgebucht|abbuch|eingezogen|ziehen\s+wir|einzug|mandat|from\s+your\s+account|erstatt|gutschreib|auf\s+ihr\s+konto)[^.]*$", RegexOptions.IgnoreCase)]
    private static partial Regex Debited();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:DE\s?[0-9OolISB]{3}\s?[0-9OolISB]{3}\s?[0-9OolISB]{3}|ATU\s?\d{8}|LU\s?\d{8}|IE\s?\d[A-Z0-9]\d{5}[A-Z]{1,2}|NL\s?\d{9}B\d{2}|FR\s?[A-Z0-9]{2}\s?\d{9}|BE\s?0?\d{9}|IT\s?\d{11}|ES\s?[A-Z0-9]\d{7}[A-Z0-9]|PL\s?\d{10}|DK\s?\d{8}|SE\s?\d{12}|CZ\s?\d{8,10}|GB\s?\d{3}\s?\d{4}\s?\d{2}|EU\s?\d{9})(?![\p{L}\p{N}]| ?\d{4})")]
    private static partial Regex VatId();

    [GeneratedRegex(@"ust|umsatzsteuer|\bvat\b|\buid\b|mwst|identifikationsnummer|\btva\b|\bbtw\b", RegexOptions.IgnoreCase)]
    private static partial Regex VatLabel();

    [GeneratedRegex(@"(?:(?:\bihrer?\b|\byour\b|\bkunden?\b|customer|buyer|client|empfängers?\b)[^·|,;\d]{0,25}(?:ust|umsatzsteuer|vat|uid)|(?:ust|vat|uid)[^·|,;\d]{0,25}(?:\bkunden?\b|customer|buyer|empfänger))[^·|;\d]{0,30}$", RegexOptions.IgnoreCase)]
    private static partial Regex YourVat();
}
