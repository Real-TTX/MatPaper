using System.Text.RegularExpressions;

namespace MatPaper.Services;

/// <summary>
/// Finds the address field of a letter by the places of its words: a line with nothing but postcode and town, and above it the lines with the same left edge
/// at the normal distance. That is where a letter for a window envelope has it (DIN 5008 form A and B on the left, a Swiss one on the right). The return
/// address in small print over it, the notes of the post and headings are left out.
/// <para>Pure, and rather silent than wrong: a sender's letterhead, a till receipt, two addresses that are equally likely are no address field (null).</para>
/// </summary>
public static partial class AddressBlockReader
{
    // Everything below is in millimetres of a sheet that is 210 wide (297 when it lies on its side), whatever size the file claims to have: scanners and
    // phones write the oddest page sizes, but what they show is a sheet of paper.
    private const double Portrait = 210;
    private const double Landscape = 297;

    // Where the line with the town can be. DIN 5008 puts the six address lines at 45 to 72 (form A) or 63 to 90 (form B).
    private const double Top = 34;
    private const double Bottom = 114;
    private const double FieldTop = 50;
    private const double FieldBottom = 93;

    /// <summary>How far lines of one block may differ at the left edge (a scan that lies a little askew).</summary>
    private const double Edge = 3.2;

    private const int MaxLines = 7;
    private const int MaxLength = 500;

    private sealed record Line(string Text, double Left, double Right, double Middle, double Cap);

    private sealed record Candidate(string Text, int Score, bool IsNamedRecipient);

    /// <param name="photo">A picture taken by hand: its margins are anybody's guess, so the place on the page proves less and is not insisted on.</param>
    public static string? Read(PageLayout page, bool photo = false)
    {
        // a strip of paper is a till receipt: the address on it is the shop's
        if (page.Words.Count == 0 || page.Aspect is < 0.5 or > 2)
        {
            return null;
        }

        var width = page.Aspect <= 1 ? Portrait : Landscape;
        var lines = Lines(page.Words, width, width / page.Aspect);
        var (left, right) = (Best(lines, right: false, photo), Best(lines, right: true, photo));

        // the seller on the left, "Bill to" on the right: the layout of many shops and online services
        return (right is { IsNamedRecipient: true } && left is not null && right.Score > left.Score ? right : left ?? right)?.Text;
    }

    private static Candidate? Best(IReadOnlyList<Line> lines, bool right, bool photo)
    {
        var found = lines
            .Where(l => l.Middle is >= Top and <= Bottom && (right ? l.Left is >= 95 and <= 160 : l.Left is >= 5 and <= 70))
            .Select(l => Block(lines, l, right, photo))
            .OfType<Candidate>()
            .OrderByDescending(c => c.Score)
            .ToList();
        return found.Count == 0 || (found.Count > 1 && found[1].Score == found[0].Score && found[1].Text != found[0].Text) ? null : found[0];
    }

    /// <summary>The block that ends with the town in <paramref name="line"/>, or null when the line is no town or the block no address of a recipient.</summary>
    private static Candidate? Block(IReadOnlyList<Line> lines, Line line, bool right, bool photo)
    {
        if (TownLine(line.Text) is not { } town)
        {
            return null;
        }

        var block = new List<string> { town.Text };
        var streets = 0;
        var returnAddress = false;
        var complete = false;
        var heading = Heading.None;
        var last = line;
        while (block.Count < MaxLines && Next(lines, line, last, above: true) is { } next)
        {
            var distance = last.Middle - next.Middle;
            last = next;
            var letters = next.Text.Count(char.IsLetter);
            if (letters < 2 && !Street().IsMatch(next.Text))
            {
                continue; // the code of the franking machine, a stroke of the scanner
            }

            heading = HeadingOf(next.Text);
            if (heading != Heading.None)
            {
                break;
            }

            if (next.Cap < line.Cap * 0.82 || ReturnAddress().IsMatch(next.Text))
            {
                returnAddress = letters >= 10;
                break;
            }

            if (PostalNote().IsMatch(next.Text))
            {
                complete = true; // the return address can still come above it
                continue;
            }

            // An empty line stands only between street and town (typed letters have it there); above the name it is the end of the address.
            if (complete || next.Cap > line.Cap * 1.4 || (block.Count > 1 && distance > line.Cap * 2.6) || next.Right - next.Left > 100
                || TownLine(next.Text) is not null || Label().IsMatch(next.Text))
            {
                break;
            }

            if (Street().IsMatch(next.Text)) { streets++; }
            block.Insert(0, next.Text);
        }

        // "Tel. …" right below the town: the letterhead of the sender
        var below = Next(lines, line, line, above: false);
        if (block.Count < 2 || heading == Heading.Sender || (below is not null && Label().IsMatch(below.Text)))
        {
            return null;
        }

        var inField = line.Middle is >= FieldTop and <= FieldBottom;
        var evidence = returnAddress || heading == Heading.Recipient;
        var valid = streets == 0
            ? !photo && inField && !town.Foreign && block[0].Contains(' ') // a big recipient has a postcode of its own and no street
            : block.Count > 2 && (photo || inField || evidence); // a street alone has lost its name
        if (valid && right && heading != Heading.Recipient)
        {
            // the right half is where a German letter has the sender's data: only what is written as for a window there counts
            valid = returnAddress || town.Foreign || (below is not null && Country().IsMatch(below.Text));
        }

        if (!valid)
        {
            return null;
        }

        var score = (heading == Heading.Recipient ? 3 : heading == Heading.Delivery ? -1 : 0) + (returnAddress ? 2 : 0) + (inField ? 2 : 0) + (streets > 0 ? 1 : 0);
        var text = string.Join('\n', block);
        return new Candidate(text.Length > MaxLength ? text[..MaxLength] : text, score, heading == Heading.Recipient);
    }

    /// <summary>The neighbour of <paramref name="from"/> in the block that starts at the left edge of <paramref name="anchor"/>; an empty line in between is allowed.</summary>
    private static Line? Next(IReadOnlyList<Line> lines, Line anchor, Line from, bool above)
    {
        var reach = Math.Max(anchor.Cap, 2) * 3.7;
        return lines
            .Where(l => Math.Abs(l.Left - anchor.Left) <= Edge && (above ? from.Middle - l.Middle : l.Middle - from.Middle) is var distance
                && distance > anchor.Cap * 0.7 && distance <= reach)
            .MinBy(l => Math.Abs(l.Middle - from.Middle));
    }

    // ----- lines ----------------------------------------------------------------------------------------

    /// <summary>
    /// The words put together to lines again: a word belongs to the line whose last word stands closely left of it at the same height. Two columns side by side
    /// stay two lines, and a line that climbs a little (a scan put in askew) stays one.
    /// </summary>
    private static List<Line> Lines(IReadOnlyList<PageWord> words, double width, double height)
    {
        var open = new List<List<PageWord>>();
        foreach (var word in words
                     .Where(w => !string.IsNullOrWhiteSpace(w.Text) && w is { Width: > 0, Height: > 0 } && w.Y * height < Bottom + 20)
                     .Select(w => new PageWord(w.Text.Trim(), w.X * width, w.Y * height, w.Width * width, w.Height * height))
                     .OrderBy(w => w.X))
        {
            List<PageWord>? best = null;
            var smallest = double.MaxValue;
            foreach (var line in open)
            {
                var last = line[^1];
                var size = Math.Max(last.Height, word.Height);
                var gap = word.X - last.Right;
                var overlap = Math.Min(last.Bottom, word.Bottom) - Math.Max(last.Y, word.Y);
                if (gap >= -size && gap <= Math.Max(size * 2, 4) && overlap >= Math.Min(last.Height, word.Height) * 0.4 && Math.Abs(gap) < smallest)
                {
                    best = line;
                    smallest = Math.Abs(gap);
                }
            }

            if (best is null)
            {
                open.Add([word]);
            }
            else
            {
                best.Add(word);
            }
        }

        return open.Select(l =>
        {
            var caps = l.Where(w => w.Text.Any(char.IsLetterOrDigit)).DefaultIfEmpty(l[0]).Select(CapHeight).Order().ToList();
            var middles = l.Select(w => w.Y + (w.Height / 2)).Order().ToList();
            return new Line(string.Join(' ', l.Select(w => w.Text)).Trim(' ', '|', '_', '·', '•', '*', ',', ';'), l[0].X, l.Max(w => w.Right), middles[middles.Count / 2], caps[caps.Count / 2]);
        }).Where(l => l.Text.Length > 0).ToList();
    }

    /// <summary>The height of a capital letter in the word's font: the box of a word with "g" is taller, the one of "am" lower, and only alike heights compare.</summary>
    private static double CapHeight(PageWord word)
    {
        var descends = word.Text.IndexOfAny(['g', 'j', 'p', 'q', 'y', 'Q', ',', ';', '(', ')', '|', '/']) >= 0;
        var ascends = word.Text.Any(c => char.IsUpper(c) || char.IsDigit(c) || "bdfhklitßäöü".Contains(c));
        return word.Height * (ascends ? 1 : 1.35) * (descends ? 0.77 : 1);
    }

    // ----- what a line says -----------------------------------------------------------------------------

    /// <summary>
    /// The line when it holds only postcode and town ("D-50667 Köln"), the letters a scan reads into the number put right ("5O667"), and whether it is a town
    /// outside Germany; else null.
    /// </summary>
    private static (string Text, bool Foreign)? TownLine(string text)
    {
        var match = Town().Match(text);
        if (!match.Success)
        {
            return null;
        }

        var code = match.Groups["code"].Value;
        if (code.Count(char.IsDigit) < 3)
        {
            return null;
        }

        code = code.Replace('O', '0').Replace('o', '0').Replace('I', '1').Replace('l', '1');
        var land = match.Groups["land"].Value;
        return (land + code + " " + match.Groups["town"].Value.Trim(), code.Length != 5 || (land.Length > 0 && !land.StartsWith('D')));
    }

    private enum Heading
    {
        None,
        Recipient,
        Delivery,
        Sender
    }

    private static Heading HeadingOf(string text)
        => RecipientHeading().IsMatch(text) ? Heading.Recipient
            : DeliveryHeading().IsMatch(text) ? Heading.Delivery
            : SenderHeading().IsMatch(text) ? Heading.Sender
            : Heading.None;

    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"^(?<land>(?:[A-Z]{1,3}\s?[-–]\s?|(?:D|A|CH|DE|AT|FL|LI|L)\s)?)(?<code>[\dOoIl]{4,5})\s+(?<town>\p{L}[\p{L} .'’()/\-]{1,40}\p{L}?\)?)(?:\s\d{1,2})?$", RegexOptions.CultureInvariant)]
    private static partial Regex Town();

    /// <summary>"Lindenweg 12", "Musterstr.5 a", "Q7, 24", "Postfach 12 34 56", "12, rue de la Gare".</summary>
    [GeneratedRegex(@"^(?:\p{L}.*\p{L}[.\s,]*\d{1,4}\s?[a-z]?(?:\s?[-/+]\s?\d{1,4}\s?[a-z]?)?|[A-Z]\s?\d{1,2}\s?,\s?\d{1,3}[a-z]?|(?:Postfach|Postbox|P\.?\s?O\.?\s?Box|PF|Case postale)\b.*|\d{1,3}\s?[a-z]?,?\s+\p{L}{3,}.*)$", Loose)]
    private static partial Regex Street();

    /// <summary>Street, postcode and town of one line, with or without the dots between them (a scan loses them).</summary>
    [GeneratedRegex(@"(?:\d|Postfach|[·•∙⋅|*–—]).*\b\d{4,5}\s+\p{L}{2,}", Loose)]
    private static partial Regex ReturnAddress();

    [GeneratedRegex(@"^(?:Deutsche Post(?: AG)?|DP ?AG|DV|P\.? ?P\.?|Entgelt bezahlt|Porto? (?:bezahlt|pay(?:é|e))|Premiumadress|Einschreiben|Einwurf-?Einschreiben|R(?:ü|ue)ckschein|Pers(?:ö|oe)nlich|Vertraulich|Nicht nachsenden|Bei (?:Umzug|Unzustellbarkeit)|(?:Wenn|Falls) (?:unzustellbar|Empf(?:ä|ae)nger)|Per (?:E-?Mail|Fax|Post|Boten)|Eil(?:zustellung|brief)|(?:Waren|B(?:ü|ue)cher|Presse)(?:sendung|post)|Info(?:post|brief)|Dialogpost|Postvertriebsst(?:ü|ue)ck|Postwurf\w*|[AB]-Post|(?:Vorab|Priority|Economy|Express|Registered(?: mail)?)\W*$)(?!\p{L})", Loose)]
    private static partial Regex PostalNote();

    [GeneratedRegex(@"@|\bwww\.|^(?:Tel(?:efon|efax)?|Fon|Phone|(?:Tele)?fax|Mobil|E-?Mail|Internet|Web|https?|USt|UID|VAT|St(?:euer)?\.?-?\s?(?:Nr|nummer|ID)|IBAN|BIC|HRB|Amtsgericht|(?:Ihr |Unser )?(?:Ansprechpartner|Zeichen|Nachricht)|Sachbearbeiter|Bearbeiter|(?:Kunden|Rechnungs|Vertrags|Auftrags|Bestell|Beleg)-?\s?(?:nr|nummer|datum|konto)|(?:Customer|Invoice|Order) (?:no|number|date)|Datum|Date|Seite|Page)\b", Loose)]
    private static partial Regex Label();

    [GeneratedRegex(@"^(?:Rechnungs(?:-?adresse|anschrift|empf(?:ä|ae)nger)|Rechnung an|Empf(?:ä|ae)nger|Kunden?(?:adresse|anschrift)?|K(?:ä|ae)ufer|Auftraggeber|Besteller|An|Bill(?:ing|ed)?(?: to| address)?|Invoice (?:to|address)|Sold to|Buyer|Customer|Recipient)\s*:?$", Loose)]
    private static partial Regex RecipientHeading();

    [GeneratedRegex(@"^(?:(?:Liefer|Versand)(?:-?adresse|anschrift)|Lieferung an|Warenempf(?:ä|ae)nger|(?:Ship|Deliver)(?:ping|y)?(?: to| address))\s*:?$", Loose)]
    private static partial Regex DeliveryHeading();

    [GeneratedRegex(@"^(?:Rechnungssteller|Absender|Verk(?:ä|ae)ufer|Lieferant|Anbieter|Auftragnehmer|Leistungserbringer|Seller|Sender|Supplier|Vendor|From|Von)\s*:?$", Loose)]
    private static partial Regex SenderHeading();

    [GeneratedRegex(@"^(?:Deutschland|Germany|Allemagne|Germania|(?:Ö|Oe)sterreich|Austria|Autriche|Schweiz|Suisse|Svizzera|Switzerland|(?:Fürstentum )?Liechtenstein|Lux(?:e|em)mbourg|Luxemburg|Luxembourg)$", Loose)]
    private static partial Regex Country();
}
