using System.Text.RegularExpressions;
using MatPaper.Data;

namespace MatPaper.Services.Recognition;

/// <summary>
/// For whom the document is. The first that answers wins: the buyer (or seller) of the e-invoice, the mail address it went to, the marks in the text (VAT id,
/// tax number, IBAN, customer number, mail address), name and address in the address field, the name in the text. A recipient whose marks stand where the
/// sender's do – in the letterhead or the imprint, with somebody else in the address field – wrote the document (<see cref="RecipientReading.IsSender"/>).
/// What is ambiguous or contradicts itself stays empty.
/// </summary>
public static partial class RecipientReader
{
    private const int MaxValue = 80;

    public static RecipientReading? Read(RecognitionInput input)
    {
        if (input.Recipients.Count == 0)
        {
            return null;
        }

        var sides = input.Recipients.Select(r => new OwnSide(r)).ToList();
        if (input.Invoice is { } invoice && FromInvoice(invoice, sides) is { } bySides)
        {
            return bySides;
        }

        var letter = LetterLayout.Of(input);
        var address = AddressOf(letter, sides);
        return FromMail(input.Source, sides, address)
            ?? FromMarks(letter, sides, address)
            ?? address.Reading
            ?? AsSender(letter, sides, address)
            ?? (string.IsNullOrWhiteSpace(input.Invoice?.BuyerName) ? FromText(letter, sides, address) : null);
    }

    /// <summary>The document names somebody else as the one it is for: the buyer of the e-invoice, or a proven address field without any recipient.</summary>
    internal static bool IsToSomebodyElse(RecognitionInput input)
    {
        if (input.Recipients.Count == 0)
        {
            return false;
        }

        var sides = input.Recipients.Select(r => new OwnSide(r)).ToList();
        if (!string.IsNullOrWhiteSpace(input.Invoice?.BuyerName))
        {
            return FromInvoice(input.Invoice, sides) is null;
        }

        var letter = LetterLayout.Of(input);
        return letter.Address is { Trust: AddressTrust.Proven } && AddressOf(letter, sides).IsStranger;
    }

    // ----- the e-invoice ----------------------------------------------------------------------------------

    private static RecipientReading? FromInvoice(InvoiceData invoice, List<OwnSide> sides)
    {
        static RecognitionNote Note(string kind, string? value) => new() { Source = RecognitionSource.EInvoice, Kind = kind, Value = Short(value) };

        var buyer = Party(sides, invoice.BuyerName, invoice.BuyerVatId, invoice.BuyerTaxNumber, invoice.BuyerEmail, invoice.BuyerId, invoice.BuyerAddress);
        if (buyer is not null)
        {
            return new RecipientReading(buyer.Id, IsSender: false, Note(ReasonKind.Buyer, invoice.BuyerName ?? invoice.BuyerVatId));
        }

        var seller = Party(sides, invoice.SellerName, invoice.SellerVatId, null, null, null, invoice.SellerAddress, invoice.SellerIban);
        return seller is null ? null : new RecipientReading(seller.Id, IsSender: true, Note(ReasonKind.Sender, invoice.SellerName ?? invoice.SellerVatId));
    }

    /// <summary>The recipient a party of an e-invoice is: by its identifiers, else by its name; the address decides between two of one name.</summary>
    private static OwnSide? Party(List<OwnSide> sides, string? name, string? vatId, string? taxNumber, string? email, string? customerNumber, string? address, string? iban = null)
    {
        var known = sides.Where(s => s.HasMark(s.Profile.VatIds, vatId) || s.HasMark(s.Profile.TaxNumbers, taxNumber) || s.HasMark(s.Profile.Ibans, iban)
            || (email is not null && s.MailFit(email) > 0)).ToList();
        var named = NameForm.Of(name) is { } form ? sides.Where(s => s.IsCalled(form)).ToList() : [];

        // two suppliers may have given the same customer number to two recipients: it decides nothing against the name
        if (known.Count == 0)
        {
            known = sides.Where(s => s.HasMark(s.Profile.CustomerNumbers, customerNumber) && (named.Count == 0 || named.Contains(s))).ToList();
        }

        if (known.Count > 1)
        {
            known = known.Intersect(named).ToList();
        }

        if (known.Count == 0 && named.Count > 1 && !string.IsNullOrWhiteSpace(address))
        {
            named = named.Where(s => s.LivesAt(address)).ToList();
        }

        return known.Count == 1 ? known[0] : known.Count == 0 && named.Count == 1 ? named[0] : null;
    }

    // ----- the mail ---------------------------------------------------------------------------------------

    private static RecipientReading? FromMail(DocumentSource source, List<OwnSide> sides, AddressResult address)
    {
        if (string.IsNullOrWhiteSpace(source.To))
        {
            return null;
        }

        // somebody sent it to the archive from an own address: the address it went to says nothing about the letter
        if (MailAddresses(source.From).Any(from => sides.Any(s => s.MailFit(from) > 0)))
        {
            return null;
        }

        var fits = (from to in MailAddresses(source.To)
                    from side in sides
                    let fit = side.MailFit(to)
                    where fit > 0
                    select (Side: side, Fit: fit, To: to)).ToList();
        var best = fits.Where(f => f.Fit == fits.Max(o => o.Fit)).DistinctBy(f => f.Side.Id).ToList();
        return best.Count == 1
            ? new RecipientReading(best[0].Side.Id, IsSender: false, new RecognitionNote
            {
                Source = RecognitionSource.Marks,
                Kind = ReasonKind.Mail,
                Value = Short(best[0].To),
                Unsure = address.Reading is { } other && other.RecipientId != best[0].Side.Id,
            })
            : null;
    }

    internal static IEnumerable<string> MailAddresses(string? list) => MailAddress().Matches(list ?? string.Empty).Select(m => m.Value.ToLowerInvariant());

    // ----- the marks --------------------------------------------------------------------------------------

    private enum Direction { Unknown, To, From }

    private sealed record Mark(OwnSide Side, string Kind, string Value, Direction Direction, LetterZone Zone)
    {
        /// <summary>A VAT id or a tax number is the recipient itself; an account or a customer number may belong to somebody else in the house.</summary>
        public int Rank => Kind switch { ReasonKind.Vat => 5, ReasonKind.Tax => 4, ReasonKind.CustomerNumber => 3, ReasonKind.Iban => 2, _ => 1 };
        public bool IsIdentity => Rank >= 4;
    }

    private static RecipientReading? FromMarks(LetterLayout letter, List<OwnSide> sides, AddressResult address)
    {
        var marks = sides.SelectMany(s => MarksOf(letter, s)).ToList();
        if (marks.Count == 0)
        {
            return null;
        }

        // two VAT ids in one letter, the other one in the imprint: that is the sender's, so the own one was named as the customer's
        var strangerSigns = VatId().Matches(letter.Text.Text)
            .Any(m => letter.ZoneAt(m.Index) == LetterZone.Foot && !sides.Any(s => s.HasMark(s.Profile.VatIds, m.Value)));
        var signs = strangerSigns ? [] : sides.Where(s => SignsAtTheFoot(letter, s, marks)).ToList();

        // The letter is addressed to somebody else. Did an own side write it, or is it about it (the tax assessment of the company, sent to its tax adviser)?
        bool Wrote(OwnSide side) => signs.Contains(side) || marks.Any(m => m.Side == side && m.Kind == ReasonKind.Iban && m.Direction == Direction.From)
            || side.Find(letter.Text).Any(hit => hit.Fit != NameFit.Part && letter.IsLetterhead(hit));
        var writers = address.IsStranger ? sides.Where(Wrote).ToList() : [];
        marks = marks.Select(m => m.Direction != Direction.Unknown ? m : m with
        {
            Direction = (address.Reading is null && signs.Contains(m.Side) && m.Zone != LetterZone.Body)
                || (writers.Contains(m.Side) && !(strangerSigns && m.Kind == ReasonKind.Vat && m.Zone == LetterZone.Body))
                || (address.Reading is { } to && to.RecipientId != m.Side.Id && m.Zone is LetterZone.Head or LetterZone.Foot)
                    ? Direction.From : Direction.To,
        }).ToList();

        if (marks.Where(m => m.Direction == Direction.To).ToList() is { Count: > 0 } toOwn)
        {
            var to = To(toOwn, address);
            return to is not null && address.IsStranger && !(strangerSigns && to.Note.Kind == ReasonKind.Vat) ? to with { Note = to.Note with { Unsure = true } } : to;
        }

        // Only marks of the sender: a letter of an own side to somebody else, or to another own side
        var from = marks.DistinctBy(m => m.Side.Id).ToList();
        if (address.Reading is not null || from.Count > 1)
        {
            return null;
        }

        var best = marks.MaxBy(m => m.Rank)!;
        return address.IsStranger || best.IsIdentity
            ? new RecipientReading(best.Side.Id, IsSender: true, new RecognitionNote
            {
                Source = RecognitionSource.Marks,
                Kind = ReasonKind.Sender,
                Value = Short(best.Value),
                Unsure = !address.IsStranger || !best.IsIdentity,
            })
            : null;
    }

    /// <summary>
    /// The imprint is the recipient's own: its VAT id stands in the foot together with its name or its account, or its tax number with its account (a tax
    /// office prints the tax number beside the name, too). Who the letter is to need not be known for that: the address field may be lost in a scan.
    /// </summary>
    private static bool SignsAtTheFoot(LetterLayout letter, OwnSide side, List<Mark> marks)
        => InFoot(marks, side).Any(m => m.IsIdentity) && (InFoot(marks, side).Any(m => m.Kind == ReasonKind.Iban)
            || InFoot(marks, side).Any(m => m.Kind == ReasonKind.Vat) && side.Find(letter.Text).Any(hit => letter.ZoneOf(hit) == LetterZone.Foot && hit.Fit != NameFit.Part));

    private static IEnumerable<Mark> InFoot(List<Mark> marks, OwnSide side) => marks.Where(m => m.Side == side && m.Zone == LetterZone.Foot && m.Direction != Direction.To);

    private static RecipientReading? To(List<Mark> marks, AddressResult address)
    {
        var best = marks.MaxBy(m => m.Rank)!;
        var named = address.Reading?.RecipientId;
        if (marks.Any(m => m.Side.Id != best.Side.Id))
        {
            // marks of two: the address field says which; without it only an identity nobody else has in this letter does
            if (named is not null && marks.Where(m => m.Side.Id == named).MaxBy(m => m.Rank) is { } confirmed)
            {
                best = confirmed;
            }
            else if (!best.IsIdentity || marks.Any(m => m.IsIdentity && m.Side.Id != best.Side.Id))
            {
                return null;
            }
        }

        // An invoice to the company that is taken from a private account is still the company's.
        if (named is not null && named != best.Side.Id && best.Rank < 3)
        {
            return address.Reading! with { Note = address.Reading.Note with { Unsure = true } };
        }

        return new RecipientReading(best.Side.Id, IsSender: false, new RecognitionNote
        {
            Source = RecognitionSource.Marks,
            Kind = best.Kind,
            Value = Short(best.Value),
            Unsure = (named is not null && named != best.Side.Id) || marks.Any(m => m.Side.Id != best.Side.Id && m.Side.Id != named),
        });
    }

    private static IEnumerable<Mark> MarksOf(LetterLayout letter, OwnSide side)
    {
        var text = letter.Text.Text;
        foreach (var vat in side.Profile.VatIds)
        {
            foreach (var hit in MarkText.Find(text, vat)) { yield return new Mark(side, ReasonKind.Vat, vat, DirectionOf(letter, hit.Index), letter.ZoneAt(hit.Index)); }
        }

        foreach (var number in side.Profile.TaxNumbers)
        {
            foreach (var hit in MarkText.Find(text, number)) { yield return new Mark(side, ReasonKind.Tax, number, DirectionOf(letter, hit.Index), letter.ZoneAt(hit.Index)); }
        }

        foreach (var iban in side.Profile.Ibans)
        {
            foreach (var hit in MarkText.Find(text, iban)) { yield return new Mark(side, ReasonKind.Iban, iban, AccountDirection(letter, hit.Index), letter.ZoneAt(hit.Index)); }
        }

        foreach (var number in side.Profile.CustomerNumbers)
        {
            // a short number may be anything: only next to its label it is the customer's
            var isTelling = MarkText.Compact(number).Length >= 7;
            if (MarkText.Find(text, number).Any(hit => isTelling || CustomerLabel().IsMatch(letter.LabelBefore(hit.Index))))
            {
                yield return new Mark(side, ReasonKind.CustomerNumber, number, Direction.To, LetterZone.Body);
            }
        }

        foreach (Match hit in MailAddress().Matches(text))
        {
            if (side.MailFit(hit.Value) > 0) { yield return new Mark(side, ReasonKind.Mail, hit.Value, DirectionOf(letter, hit.Index), letter.ZoneAt(hit.Index)); }
        }
    }

    /// <summary>"Ihre USt-IdNr." is the customer's, "Unsere" and the imprint are the sender's; anything else is told by the address field.</summary>
    private static Direction DirectionOf(LetterLayout letter, int index)
    {
        var label = letter.LabelBefore(index);
        return Theirs().IsMatch(label) ? Direction.To : Ours().IsMatch(label) ? Direction.From : Direction.Unknown;
    }

    /// <summary>The own account the money is taken from or paid to makes it a letter to the recipient; one to pay to makes it the recipient's own invoice.</summary>
    private static Direction AccountDirection(LetterLayout letter, int index)
    {
        var text = letter.Text.Text;
        var around = text[Math.Max(0, index - 260)..Math.Min(text.Length, index + 120)];
        var label = letter.LabelBefore(index);
        return Theirs().IsMatch(label) || Debit().IsMatch(around) ? Direction.To
            : Ours().IsMatch(label) || PayTo().IsMatch(around) ? Direction.From
            : Direction.Unknown;
    }

    // ----- the address field and the names ----------------------------------------------------------------

    /// <summary>Who the address field names: a recipient, somebody else (<paramref name="IsStranger"/>), or it cannot be told which (<paramref name="IsAmbiguous"/>).</summary>
    private sealed record AddressResult(RecipientReading? Reading = null, bool IsStranger = false, bool IsAmbiguous = false, bool IsGuess = false);

    private static AddressResult AddressOf(LetterLayout letter, List<OwnSide> sides)
    {
        if (letter.Address is not { } field)
        {
            return new AddressResult();
        }

        var isUnsure = field.Trust == AddressTrust.Guess;
        var place = field.Text;
        var found = NamedIn(sides, place, WithinToo);
        if (found.Count == 0 && field.CareOf is { } careOf)
        {
            // "Musterfrau c/o Firma A GmbH": in the house, but not to the company itself
            found = NamedIn(sides, careOf, WithinToo);
            place = careOf;
            isUnsure = true;
        }

        if (found.Count == 0)
        {
            return new AddressResult(IsStranger: field.Trust != AddressTrust.Top, IsGuess: field.Trust == AddressTrust.Guess);
        }

        // "Firma A GmbH / Herrn Max Mustermann" is a letter to the company
        var companies = found.Where(f => f.Side.Profile.Kind == RecipientKind.Company).ToList();
        var home = place.Text;
        if (companies.Count == 0 && field.FirstLine > 0 && CompanyAbove(letter, sides, field.FirstLine) is { } above)
        {
            companies = [above];
            place = letter.Text;
        }

        var isPerson = companies.Count == 0;
        var one = isPerson ? found : companies;
        if (one.Count != 1)
        {
            return new AddressResult(IsAmbiguous: true);
        }

        var (side, hit) = one[0];
        var isAtHome = side.LivesAt(home);
        if (isPerson && !isAtHome)
        {
            if (HasStrangeCompany(place, hit))
            {
                return new AddressResult(IsStranger: field.Trust != AddressTrust.Top); // to an employer that is no recipient
            }

            if (sides.Any(s => s != side && s.LivesAt(home)))
            {
                return new AddressResult(IsAmbiguous: true); // the person at the address of the company
            }
        }

        return new AddressResult(new RecipientReading(side.Id, IsSender: false, new RecognitionNote
        {
            Source = RecognitionSource.Marks,
            Kind = isAtHome ? ReasonKind.Address : ReasonKind.Name,
            Value = Short(place.Slice(hit.First, hit.Last)),
            Unsure = isUnsure,
        }));
    }

    /// <summary>An own company right above the field, behind the return address of the sender: the first line of the field.</summary>
    private static (OwnSide Side, NameHit Hit)? CompanyAbove(LetterLayout letter, List<OwnSide> sides, int firstLine)
        => NamedIn(sides.Where(s => s.Profile.Kind == RecipientKind.Company).ToList(), letter.Text, (_, hit) => hit.Fit != NameFit.Part
            && firstLine - letter.Text.Words[hit.First].Line is 0 or 1 && letter.IsBehindReturnAddress(hit)) is [var one] ? one : null;

    /// <summary>The own name in the letterhead or the imprint, and somebody else in the address field: a letter the recipient wrote.</summary>
    private static RecipientReading? AsSender(LetterLayout letter, List<OwnSide> sides, AddressResult address)
    {
        if (address.IsAmbiguous || (!address.IsStranger && letter.Address is not { Trust: AddressTrust.Top }))
        {
            return null;
        }

        var zones = address.IsStranger ? new[] { LetterZone.Head, LetterZone.Foot } : [LetterZone.Foot];
        var found = NamedIn(sides, letter.Text, (side, hit) => zones.Contains(letter.ZoneOf(hit))
            && (hit.Fit is NameFit.Whole or NameFit.Start || hit.LegalFormFollows));
        return found.Count == 1
            ? new RecipientReading(found[0].Side.Id, IsSender: true, new RecognitionNote
            {
                Source = RecognitionSource.Text,
                Kind = ReasonKind.Sender,
                Value = Short(letter.Text.Slice(found[0].Hit.First, found[0].Hit.Last)),
                // "Versicherungsnehmer: Max Mustermann" in a letter to somebody of the family is no letterhead
                Unsure = !address.IsStranger || address.IsGuess || !letter.IsLetterhead(found[0].Hit),
            })
            : null;
    }

    private static RecipientReading? FromText(LetterLayout letter, List<OwnSide> sides, AddressResult address)
    {
        if (address.IsStranger || address.IsAmbiguous)
        {
            return null;
        }

        var found = NamedIn(sides, letter.Text, WithinToo);
        if (found.Count > 1)
        {
            // the company with its managing director in the next line is the company
            var companies = found.Where(f => f.Side.Profile.Kind == RecipientKind.Company).ToList();
            var line = companies.Count == 1 ? letter.Text.Words[companies[0].Hit.First].Line : -1;
            found = line >= 0 && found.All(f => Math.Abs(letter.Text.Words[f.Hit.First].Line - line) <= 1) ? companies : [];
        }

        if (found.Count != 1)
        {
            return null;
        }

        var (side, hit) = found[0];
        if (side.Profile.Kind == RecipientKind.Person)
        {
            // the person at the address of the company: it may be for either
            var lines = letter.Text.Text.Split('\n');
            var line = letter.Text.Words[hit.First].Line;
            var below = string.Join('\n', lines[line..Math.Min(lines.Length, line + 4)]);
            if (!side.LivesAt(below) && sides.Any(s => s != side && s.LivesAt(below)))
            {
                return null;
            }
        }

        return new RecipientReading(side.Id, IsSender: false, new RecognitionNote
        {
            Source = RecognitionSource.Text,
            Kind = ReasonKind.Name,
            Value = Short(letter.Text.Slice(hit.First, hit.Last)),
            Unsure = letter.ZoneOf(hit) != LetterZone.Head || hit.Fit == NameFit.Within,
        });
    }

    private static readonly Func<OwnSide, NameHit, bool> WithinToo = (_, hit) => hit.Fit != NameFit.Part;

    /// <summary>The recipients a text names, each with its best place. A name inside a longer one of another recipient is not it.</summary>
    private static List<(OwnSide Side, NameHit Hit)> NamedIn(List<OwnSide> sides, WordText text, Func<OwnSide, NameHit, bool> counts)
    {
        var all = sides.SelectMany(s => s.Find(text).Where(h => counts(s, h)).Select(h => (Side: s, Hit: h))).ToList();
        return all
            .Where(f => !all.Any(o => o.Side != f.Side && o.Hit.First <= f.Hit.First && o.Hit.Last >= f.Hit.Last
                && (o.Hit.Last - o.Hit.First > f.Hit.Last - f.Hit.First || (o.Hit.Cost < f.Hit.Cost && o.Hit.First == f.Hit.First && o.Hit.Last == f.Hit.Last))))
            .GroupBy(f => f.Side)
            .Select(g => g.OrderBy(f => f.Hit.Fit).ThenBy(f => f.Hit.Cost).ThenBy(f => f.Hit.First).First())
            .ToList();
    }

    private static bool HasStrangeCompany(WordText place, NameHit person)
        => Enumerable.Range(0, place.Words.Count).Any(i => place.Words[i].Line != place.Words[person.First].Line && place.LegalFormAt(i) > 0);

    private static string? Short(string? value)
    {
        var text = value is null ? null : Spaces().Replace(value, " ").Trim();
        return text is { Length: > MaxValue } ? text[..MaxValue].TrimEnd() : text;
    }

    /// <summary>One recipient with its names and address taken apart.</summary>
    internal sealed class OwnSide(RecipientProfile profile)
    {
        private readonly List<NameForm> _names = profile.Names.Select(NameForm.Of).OfType<NameForm>().ToList();
        private readonly List<NameForm> _streets = profile.Address
            .Where(l => l.Any(char.IsDigit) && !StartsWithPostcode().IsMatch(l)).Select(l => NameForm.Phrase(ShortStreets(l))).OfType<NameForm>().ToList();

        public RecipientProfile Profile => profile;
        public long Id => profile.Id;

        public IEnumerable<NameHit> Find(WordText text)
        {
            foreach (var name in _names)
            {
                foreach (var hit in text.Find(name, eitherOrder: profile.Kind == RecipientKind.Person))
                {
                    var isCompanyName = profile.Kind == RecipientKind.Company;

                    // "Max Mustermann GmbH" is not Max Mustermann, and a company of one plain word needs its legal form ("Muster" is on every form)
                    if (isCompanyName ? name.Words.Length > 1 || !name.HasLegalForm || hit.LegalFormFollows : !hit.LegalFormFollows)
                    {
                        yield return hit;
                    }
                }
            }
        }

        /// <summary>The name is one of this recipient's, whatever its legal form; a company and a person of one name are two.</summary>
        public bool IsCalled(NameForm name)
            => _names.Any(n => n.IsSame(name) && (profile.Kind == RecipientKind.Company ? n.Words.Length > 1 || n.HasLegalForm == name.HasLegalForm : !name.HasLegalForm));

        /// <summary>The street with its number stands in the text.</summary>
        public bool LivesAt(string address)
        {
            var place = new WordText(ShortStreets(address));
            return _streets.Any(s => place.Find(s).Count > 0);
        }

        /// <summary>"Kölner Straße 5" and "Kölner Str. 5" are one address.</summary>
        private static string ShortStreets(string address) => Street().Replace(address, "str ");

        public bool HasMark(IReadOnlyList<string> marks, string? value)
            => MarkText.Compact(value ?? string.Empty) is { Length: >= 4 } compact && marks.Any(m => MarkText.Compact(m) == compact);

        /// <summary>2 for one of its addresses, 1 for one of its domains, else 0.</summary>
        public int MailFit(string address)
        {
            var mail = address.Trim().ToLowerInvariant();
            return profile.Emails.Any(e => e.Trim().ToLowerInvariant() == mail) ? 2
                : profile.Emails.Any(e => e.Trim().StartsWith('@') && mail.EndsWith(e.Trim().ToLowerInvariant(), StringComparison.Ordinal)) ? 1
                : 0;
        }
    }

    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"[\p{L}\p{N}._%+-]+@[\p{L}\p{N}-]+(?:\.[\p{L}\p{N}-]+)+", RegexOptions.CultureInvariant)]
    private static partial Regex MailAddress();

    [GeneratedRegex(@"\b(?:DE\s?\d{3}\s?\d{3}\s?\d{3}|ATU\s?\d{8}|(?:BE|DK|FI|HU|IT|LU|PL|PT|SI|SE|FR|NL|ES|IE|CZ|SK|HR|EL|RO|BG|EE|LV|LT|CY|MT)\s?[0-9A-Z]{8,12})\b", RegexOptions.CultureInvariant)]
    private static partial Regex VatId();

    [GeneratedRegex(@"\b(?:Ihre?|Kunden?|K(?:ä|ae)ufers?|(?:Leistungs|Rechnungs)?empf(?:ä|ae)ngers?|Bestellers?|Auftraggebers?|your|customer|buyer|recipient)\b[^\n]{0,40}$|\bKunden-?\s?(?:USt|UID|VAT)", Loose)]
    private static partial Regex Theirs();

    [GeneratedRegex(@"\b(?:unsere?|our|Lieferanten?|Verk(?:ä|ae)ufers?|seller|supplier)\b[^\n]{0,40}$", Loose)]
    private static partial Regex Ours();

    [GeneratedRegex(@"Kunden|Vertrag|Mitglied|Versicherung|Konto|Policen|Teilnehmer|Customer|Account|Member|\bKd\b", Loose)]
    private static partial Regex CustomerLabel();

    [GeneratedRegex(@"Lastschrift|abgebucht|Abbuchung|abbuchen|eingezogen|einziehen|Einzug|Mandat|\bIhr(?:em|es|er|e)? (?:Konto|Bankverbindung|IBAN)|Kontoauszug|Umsatz(?:ü|ue)bersicht|direct debit|debited", Loose)]
    private static partial Regex Debit();

    [GeneratedRegex(@"(?:ü|ue)berweis|Bankverbindung|\bzahlbar\b|auf (?:das|unser) (?:unten )?\S{0,12}\s?Konto|pay(?:able)? to|bank details", Loose)]
    private static partial Regex PayTo();

    [GeneratedRegex(@"^(?:[A-Z]{1,3}\s?-\s?)?\d{4,5}\s+\p{L}", RegexOptions.CultureInvariant)]
    private static partial Regex StartsWithPostcode();

    [GeneratedRegex(@"stra(?:ß|ss)e\b|str\.", Loose)]
    private static partial Regex Street();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
