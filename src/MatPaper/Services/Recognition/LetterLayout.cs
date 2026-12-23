using System.Text.RegularExpressions;

namespace MatPaper.Services.Recognition;

/// <summary>Where in a letter something stands.</summary>
internal enum LetterZone
{
    /// <summary>The letterhead, the return address and the block with the sender's details.</summary>
    Head,

    /// <summary>The address field: who the letter is to.</summary>
    Address,
    Body,

    /// <summary>The imprint (register, board, VAT id, bank) and the signature: the sender once more.</summary>
    Foot,
}

/// <summary>How sure it is that a block of lines is the address field.</summary>
internal enum AddressTrust
{
    /// <summary>The very first block of a text: it may as well be the letterhead.</summary>
    Top,

    /// <summary>Chosen between two blocks that are equally likely.</summary>
    Guess,

    /// <summary>It looks like one and nothing speaks against it.</summary>
    Likely,

    /// <summary>Known by its place on the page, or by a return address or a heading above it.</summary>
    Proven,
}

/// <summary>The address field of a letter: whom it names, and whom only behind a "c/o".</summary>
internal sealed record AddressField(WordText Text, WordText? CareOf, int FirstLine, int LastLine, AddressTrust Trust);

/// <summary>A letter as the readers of recipient and correspondent look at it: its words, its address field and the zone of every line.</summary>
internal sealed partial class LetterLayout
{
    /// <summary>The first pages tell for whom and from whom a document is, a list of calls behind them does not.</summary>
    private const int MaxLength = 60_000;

    private const int HeadLines = 12;
    private const int AddressReach = 45;

    /// <summary>So many lines at the top are the letterhead when nobody knows where the address field is.</summary>
    private const int TopLines = 4;

    /// <summary>Two address blocks of one letter's head stand no further apart than this; the next one belongs to the foot.</summary>
    private const int HeadBlocksApart = 14;

    private readonly LetterZone[] _zones;
    private readonly bool[] _bank;

    private LetterLayout(string text, string? addressBlock, Func<WordText, bool> isOwn)
    {
        Text = new WordText(text);
        var lines = text.Split('\n');
        Address = string.IsNullOrWhiteSpace(addressBlock) ? Find(lines, isOwn) : Given(addressBlock, lines, isOwn);
        _zones = ZonesOf(lines, Address);
        _bank = BankLines(lines);
    }

    private LetterLayout(WordText text, AddressField? address, LetterZone[] zones, bool[] bank)
        => (Text, Address, _zones, _bank) = (text, address, zones, bank);

    public WordText Text { get; }
    public AddressField? Address { get; }

    public static LetterLayout Of(RecognitionInput input)
    {
        var text = input.Text.Length > MaxLength ? input.Text[..MaxLength] : input.Text;
        var own = input.Recipients.SelectMany(r => r.Names).Select(NameForm.Of).OfType<NameForm>().ToList();
        return new LetterLayout(
            text.Replace("\r", string.Empty).Replace('\f', '\n'),
            input.AddressBlock?.Replace("\r", string.Empty),
            block => own.Any(name => block.Find(name, eitherOrder: true).Any(hit => hit.Fit != NameFit.Part)));
    }

    /// <summary>
    /// The lines of the address field that say who it is to (names and street, not the town), for documents nobody knows the recipient of yet; empty when
    /// there is no field.
    /// </summary>
    public static IEnumerable<string> AddressLines(string text, string? addressBlock)
    {
        var lines = string.IsNullOrWhiteSpace(addressBlock)
            ? Find(text.Replace("\r", string.Empty).Split('\n'), _ => false) is { Trust: not AddressTrust.Top } field ? field.Text.Text.Split('\n') : []
            : addressBlock.Split('\n');
        return lines.Select(l => AddressForm().Replace(l.Trim(), string.Empty)).Where(l => l.Length > 0 && !Town().IsMatch(l));
    }

    /// <summary>The same letter with some of its text blanked out: every line stays where it is.</summary>
    public LetterLayout Without(IEnumerable<(int Start, int End)> places)
    {
        var text = Text.Text.ToCharArray();
        foreach (var (start, end) in places)
        {
            for (var i = start; i < end; i++)
            {
                if (text[i] != '\n') { text[i] = ' '; }
            }
        }

        return new LetterLayout(new WordText(new string(text)), Address, _zones, _bank);
    }

    /// <summary>
    /// The same letter with an address field that begins at <paramref name="line"/>, where the name of the recipient stands: what a text shows right above it
    /// is the letterhead.
    /// </summary>
    public LetterLayout WithAddressFrom(int line)
    {
        if (Address is not { FirstLine: >= 0 } field || line <= field.FirstLine)
        {
            return this;
        }

        var zones = _zones.ToArray();
        for (var i = field.FirstLine; i < line; i++) { zones[i] = LetterZone.Head; }
        return new LetterLayout(Text, field with { FirstLine = line }, zones, _bank);
    }

    public LetterZone ZoneOf(NameHit hit) => _zones[Text.Words[hit.First].Line];

    /// <summary>The zone of a place in the text.</summary>
    public LetterZone ZoneAt(int index) => _zones[Text.Text.AsSpan(0, index).Count('\n')];

    /// <summary>
    /// The name stands behind an address in its line: a scan ran the return address and the first line of the address field together ("Verlag Nord · Hafenstraße 5
    /// · 20457 Hamburg Firma A GmbH").
    /// </summary>
    public bool IsBehindReturnAddress(NameHit hit) => ReturnAddress().IsMatch(LineBefore(hit));

    /// <summary>
    /// The line is where a sender prints its own name: above the address field, or among the first lines when the field is not known. "Versicherungsnehmer: ..." and
    /// "Bescheid für ..." stand below.
    /// </summary>
    public bool IsLetterhead(NameHit hit)
    {
        var line = Text.Words[hit.First].Line;
        return Address is { FirstLine: > 0, Trust: not AddressTrust.Top } field ? line < field.FirstLine : Text.Text.Split('\n').Take(line).Count(l => !string.IsNullOrWhiteSpace(l)) < TopLines;
    }

    /// <summary>What stands before a name in its line.</summary>
    private string LineBefore(NameHit hit)
    {
        var start = Text.Words[hit.First].Start;
        var lineStart = start == 0 ? 0 : Text.Text.LastIndexOf('\n', start - 1) + 1;
        return Text.Text[lineStart..start];
    }

    /// <summary>The words are the bank of an account, not who wrote the letter ("Bankverbindung: Sparkasse Köln").</summary>
    public bool IsBank(NameHit hit)
    {
        if (!_bank[Text.Words[hit.First].Line])
        {
            return false;
        }

        return BankName().IsMatch(Text.Slice(hit.First, hit.Last)) || Bank().IsMatch(LineBefore(hit));
    }

    /// <summary>Whom the bill is paid through, who brings the parcel, who insures the patient: "Zahlungsart: PayPal" is not from PayPal.</summary>
    public bool IsThirdParty(NameHit hit) => ThirdParty().IsMatch(LineBefore(hit));

    /// <summary>What stands before a place in its line, or the line above when it is the first thing in it: the label of a value.</summary>
    public string LabelBefore(int index)
    {
        var text = Text.Text;
        var start = index == 0 ? 0 : text.LastIndexOf('\n', index - 1) + 1;
        var before = text[start..index];
        if (string.IsNullOrWhiteSpace(before) && start > 1)
        {
            before = text[(text.LastIndexOf('\n', start - 2) + 1)..(start - 1)];
        }

        return before.Length > 70 ? before[^70..] : before;
    }

    // ----- the address field ------------------------------------------------------------------------------

    /// <summary>
    /// The field the text recognition found by its place on the page, with the lines of the text it takes. Where the goods go stands in the same place at some
    /// shops: a heading that says so sends the search on to whom the invoice is for.
    /// </summary>
    private static AddressField? Given(string block, string[] lines, Func<WordText, bool> isOwn)
    {
        var wanted = block.Split('\n').Select(Plain).Where(l => l.Length > 0).ToList();
        var first = -1;
        var last = -1;
        for (var i = 0; i < Math.Min(lines.Length, AddressReach * 2) && wanted.Count > 0; i++)
        {
            var line = Plain(lines[i]);
            if (line.Length > 0 && line == wanted[0] && lines.Skip(i).Take(wanted.Count + 4).Any(l => Plain(l) == wanted[^1]))
            {
                first = i;
                last = i + lines.Skip(i).Take(wanted.Count + 4).TakeWhile(l => Plain(l) != wanted[^1]).Count();
                break;
            }
        }

        if (first > 0 && CellsOf(lines[first - 1]).Any(c => DeliveryHeading().IsMatch(c.Text)) && Find(lines, isOwn) is { Trust: AddressTrust.Proven } billed)
        {
            return billed;
        }

        return Field(block.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList(), first, last, AddressTrust.Proven);
    }

    private static string Plain(string line) => NotLetterOrDigit().Replace(line, string.Empty).ToLowerInvariant();

    private readonly record struct Cell(string Text, int Column);

    private readonly record struct Found(AddressField Field, int Score);

    /// <summary>
    /// The field in a text without places: a line with only postcode and town, and the lines right above it. A letterhead can look the same, so what speaks for
    /// a field (the return address above it, a heading) decides, a block right above a telephone number is the sender's, and of two that are equally likely the
    /// sender's comes first.
    /// </summary>
    private static AddressField? Find(string[] lines, Func<WordText, bool> isOwn)
    {
        var cells = lines.Take(AddressReach + 10).Select(CellsOf).ToArray();
        var found = new List<Found>();
        for (var i = 0; i < Math.Min(cells.Length, AddressReach); i++)
        {
            foreach (var town in cells[i].Where(c => Town().IsMatch(c.Text)))
            {
                if (BlockAbove(cells, i, town) is { } block)
                {
                    var isFirst = cells.Take(block.First).All(l => l.Count == 0);
                    var trust = block.Score > 0 ? AddressTrust.Proven : isFirst ? AddressTrust.Top : AddressTrust.Likely;
                    if (Field(block.Lines, block.First, i, trust) is { } field)
                    {
                        found.Add(new Found(field, block.Score - (isFirst ? 2 : 0)));
                    }
                }
            }
        }

        if (found.Count == 0)
        {
            return null;
        }

        var likely = found.Where(f => f.Score == found.Max(o => o.Score)).Select(f => f.Field).ToList();
        var own = likely.FirstOrDefault(f => isOwn(f.Text));
        if (likely.Count == 1 || own is null)
        {
            return likely[0];
        }

        // the own block first and another right below it: a letter the recipient wrote, though the text alone does not prove it
        var other = own == likely[0] && likely[1].FirstLine - own.LastLine <= HeadBlocksApart ? likely[1] : null;
        return other is null ? own : other with { Trust = AddressTrust.Guess };
    }

    private static List<Cell> CellsOf(string line)
        => Column().Matches(line).SelectMany(Parts).Where(c => c.Text.Length > 0).ToList();

    /// <summary>
    /// A scan or a PDF often brings the block with the sender's details close to the address field: "Firma A GmbH Kundennummer: 4711" are two cells.
    /// </summary>
    private static IEnumerable<Cell> Parts(Match column)
    {
        var beside = Beside().Match(column.Value);
        if (!beside.Success)
        {
            return [new Cell(column.Value.Trim(), column.Index)];
        }

        var at = beside.Groups["label"].Index;
        return [new Cell(column.Value[..at].Trim(), column.Index), new Cell(column.Value[at..].Trim(), column.Index + at)];
    }

    private static (List<string> Lines, int First, int Score)? BlockAbove(List<Cell>[] cells, int townLine, Cell town)
    {
        var block = new List<string> { town.Text };
        var score = 0;
        var first = townLine;
        for (var i = townLine - 1; i >= 0 && block.Count < 7; i--)
        {
            var above = cells[i].Where(c => Math.Abs(c.Column - town.Column) <= 8 || cells[i].Count == 1).Select(c => c.Text).FirstOrDefault();
            if (above is null)
            {
                break;
            }

            if (RecipientHeading().IsMatch(above)) { score += 4; break; }
            if (DeliveryHeading().IsMatch(above)) { score -= 3; break; }
            if (SenderHeading().IsMatch(above)) { return null; }
            if (ReturnAddress().IsMatch(above)) { score += 3; break; }
            if (PostalNote().IsMatch(above)) { continue; }
            if (above.Length > 60 || Label().IsMatch(above) || Town().IsMatch(above))
            {
                break;
            }

            block.Insert(0, above);
            first = i;
        }

        // the telephone of the sender stands below the sender's own address; numbers and dates stand below either
        var below = townLine + 1 < cells.Length ? cells[townLine + 1].Select(c => c.Text).FirstOrDefault() : null;
        return block.Count < 2 || (score <= 0 && below is not null && Contact().IsMatch(below)) ? null : (block, first, score);
    }

    private static AddressField? Field(List<string> block, int first, int last, AddressTrust trust)
    {
        if (block.Count == 0)
        {
            return null;
        }

        // "Firma A GmbH / c/o Büroservice Beispiel": the letter is to the first, the second only takes it in
        var careOf = block.FindIndex(l => CareOf().IsMatch(l));
        if (careOf < 0)
        {
            return new AddressField(new WordText(string.Join('\n', block)), null, first, last, trust);
        }

        var split = CareOf().Match(block[careOf]);
        var before = block.Take(careOf).Append(block[careOf][..split.Index].Trim()).Where(l => l.Length > 0).ToList();
        var behind = block.Skip(careOf + 1).Prepend(block[careOf][(split.Index + split.Length)..].Trim()).Where(l => l.Length > 0).ToList();
        return new AddressField(new WordText(string.Join('\n', before)), new WordText(string.Join('\n', behind)), first, last, trust);
    }

    // ----- the zones --------------------------------------------------------------------------------------

    private static LetterZone[] ZonesOf(string[] lines, AddressField? address)
    {
        var zones = Enumerable.Repeat(LetterZone.Body, lines.Length).ToArray();
        var imprint = lines.Select(l => Imprint().IsMatch(l)).ToArray();
        var written = Enumerable.Range(0, lines.Length).Where(i => !string.IsNullOrWhiteSpace(lines[i])).ToList();

        // what surrounds the lines of the imprint belongs to it, and the last lines of a letter are its foot
        foreach (var i in written.Where(i => imprint[i]))
        {
            for (var j = Math.Max(0, i - 2); j <= Math.Min(lines.Length - 1, i + 2); j++) { zones[j] = LetterZone.Foot; }
        }

        foreach (var i in written.Skip(Math.Max(HeadLines, written.Count - 5))) { zones[i] = LetterZone.Foot; }
        foreach (var i in written.Where(i => Closing().IsMatch(lines[i])))
        {
            foreach (var j in written.Where(j => j > i).Take(3)) { zones[j] = LetterZone.Foot; }
        }

        bool InAddress(int i) => address is { FirstLine: >= 0, Trust: not AddressTrust.Top } && i >= address.FirstLine && i <= address.LastLine;
        foreach (var i in written.Where(i => !InAddress(i)).Take(HeadLines).TakeWhile(i => !Salutation().IsMatch(lines[i]))) { zones[i] = LetterZone.Head; }
        foreach (var i in written.Where(InAddress)) { zones[i] = LetterZone.Address; }
        return zones;
    }

    private static bool[] BankLines(string[] lines)
    {
        var bank = new bool[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            bank[i] = Bank().IsMatch(lines[i])
                || (BankName().IsMatch(lines[i]) && ((i > 0 && Bank().IsMatch(lines[i - 1])) || (i + 1 < lines.Length && Bank().IsMatch(lines[i + 1]))));
        }

        return bank;
    }

    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NotLetterOrDigit();

    /// <summary>The columns of a line: what stands apart by a wide gap.</summary>
    [GeneratedRegex(@"\S+(?:[ ]{1,3}\S+)*")]
    private static partial Regex Column();

    [GeneratedRegex(@"\b(?:Zahlungs?(?:art|weise|methode|mittel)|Zahlung\s+(?:per|mit|über|via)|(?:be|ge)zahlt\s+(?:mit|per|über|via)|Versandart|(?:Versand|Lieferung|Zustellung)\s+(?:mit|per|durch|via)|Paketdienst|Krankenkasse|Krankenversicherung|Kostenträger|Versicherung|Versicherer|Payment\s+method|Paid\s+(?:with|via|by)|Shipping\s+method|Shipped\s+(?:with|via|by)|Carrier)\W*$", Loose)]
    private static partial Regex ThirdParty();

    /// <summary>"Kundennummer: 4711", "Datum der Rechnung: 28. Februar 2026" behind something else in one line.</summary>
    [GeneratedRegex(@"\S\s+(?<label>(?:(?:Ihre?|Unsere?|Your|Our)\s+)?(?:[\p{L}.\-]*(?:nummer|datum|zeichen|zeitraum|date|number)|[\p{L}.]+-?Nr\b)\.?(?:\s(?:der|des)\s\p{L}+)?\s?:?\s+\S*\d.*|(?:\p{L}[\p{L}.\-]{4,}|geb\.)\s?:\s+\S.*)$", Loose)]
    private static partial Regex Beside();

    [GeneratedRegex(@"^(?:(?:[A-Z]{1,3}\s?[-–]\s?|(?:D|A|CH|DE|AT)\s)?)(?=\S*\d)[\dOoIlSB]{4,5}\s+\p{L}[\p{L} .'’()/\-]{1,40}$", RegexOptions.CultureInvariant)]
    private static partial Regex Town();

    [GeneratedRegex(@"(?:\d|Postfach|[·•|*–—,]).*\b\d{4,5}\s+\p{L}{2,}", Loose)]
    private static partial Regex ReturnAddress();

    [GeneratedRegex(@"^(?:Rechnungs(?:-?adresse|anschrift|empf(?:ä|ae)nger)|Rechnung an|Empf(?:ä|ae)nger|Kunden?(?:adresse|anschrift)?|K(?:ä|ae)ufer|Auftraggeber|Besteller|An|Bill(?:ing|ed)?(?: to| address)?|Invoice (?:to|address)|Buyer|Customer|Recipient)\s*:?$", Loose)]
    private static partial Regex RecipientHeading();

    [GeneratedRegex(@"^(?:(?:Liefer|Versand)(?:-?adresse|anschrift)|Lieferung an|Warenempf(?:ä|ae)nger|(?:Ship|Deliver)(?:ping|y)?(?: to| address))\s*:?$", Loose)]
    private static partial Regex DeliveryHeading();

    [GeneratedRegex(@"^(?:Rechnungssteller|Absender|Verk(?:ä|ae)ufer|Lieferant|Anbieter|Auftragnehmer|Leistungserbringer|Seller|Sender|Supplier|Vendor|From|Von)\s*:?$", Loose)]
    private static partial Regex SenderHeading();

    [GeneratedRegex(@"^(?:Deutsche Post|DP ?AG|DV|P\.? ?P\.?$|Entgelt bezahlt|Einschreiben|Einwurf|R(?:ü|ue)ckschein|Pers(?:ö|oe)nlich|Vertraulich|Nicht nachsenden|Wenn unzustellbar|Per (?:E-?Mail|Fax|Post|Boten)|Vorab)", Loose)]
    private static partial Regex PostalNote();

    [GeneratedRegex(@"@|\bwww\.|^(?:Tel(?:efon|efax)?|Fon|Phone|(?:Tele)?fax|Mobil|E-?Mail|Internet|Web|https?|USt|UID|VAT|St(?:euer)?\.?-?\s?(?:Nr|nummer|ID)|IBAN|BIC|Bank|HRB|Amtsgericht|(?:Ihr |Unser )?(?:Ansprechpartner|Zeichen|Nachricht)|(?:Kunden|Rechnungs|Vertrags|Auftrags|Bestell|Beleg)-?\s?(?:nr|nummer|datum|konto)|Datum|Date|Seite|Page|Sehr geehrte)", Loose)]
    private static partial Regex Label();

    [GeneratedRegex(@"@|\bwww\.|^(?:Tel(?:efon|efax)?|Fon|Phone|(?:Tele)?fax|Mobil|E-?Mail|Internet|Web|https?|USt|UID|VAT|St(?:euer)?\.?-?\s?(?:Nr|nummer|ID)|IBAN|BIC|Bank|HRB|Amtsgericht)", Loose)]
    private static partial Regex Contact();

    [GeneratedRegex(@"^(?:(?:Herrn?|Frau|Familie|Eheleute|An (?:die|den|das))(?:\s+|$)|Firma$)", Loose)]
    private static partial Regex AddressForm();

    [GeneratedRegex(@"\bc\s?/\s?o\b\.?:?|\bcare of\b", Loose)]
    private static partial Regex CareOf();

    [GeneratedRegex(@"\bHR\s?[AB]\b|Gesch(?:ä|ae)ftsf(?:ü|ue)hr|\bVorstand|Aufsichtsrat|\bUSt\W{0,3}Id|Umsatzsteuer-?\s?Ident|\bVAT\b|Amtsgericht|Registergericht|Handelsregister|\bSitz (?:der|des)\b|\bSt(?:euer)?\.?-?\s?(?:Nr|Nummer)\b|Managing Director|Registered (?:in|office)", Loose)]
    private static partial Regex Imprint();

    [GeneratedRegex(@"\bBank(?:verbindung|konto|daten)?\s*:|\bBankverbindung|\bIBAN\b|\bBIC\b|\bBLZ\b|\bKonto-?\s?(?:nr|nummer)|\bSWIFT\b|Kreditinstitut|Geldinstitut", Loose)]
    private static partial Regex Bank();

    [GeneratedRegex(@"bank\b|\bbank|sparkasse|raiffeisen", Loose)]
    private static partial Regex BankName();

    [GeneratedRegex(@"^\s*(?:Sehr geehrte|Guten Tag|Hallo|Liebe[r]?\b|Dear\b)", Loose)]
    private static partial Regex Salutation();

    [GeneratedRegex(@"^\s*(?:Mit freundlichen Gr|Freundliche Gr|Viele Gr|Beste Gr|Hochachtungsvoll|Kind regards|Best regards|Yours )", Loose)]
    private static partial Regex Closing();
}
