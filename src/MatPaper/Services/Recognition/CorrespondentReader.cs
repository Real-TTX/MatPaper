using System.Text.RegularExpressions;

namespace MatPaper.Services.Recognition;

/// <summary>
/// Who the document is from, found by the rules (what was learned is asked in between by the analysis). The recipient's own names and marks are taken out
/// first; then every correspondent is weighed by where its keywords, its mail address, its telephone number and its name stand: the letterhead and the imprint
/// tell the sender, a name in the text or next to an account number hardly. Two that are equally likely are none. For a letter the recipient wrote it is the
/// other side: the buyer of the e-invoice, or whom the address field names.
/// </summary>
public static partial class CorrespondentReader
{
    /// <summary>Below this a find says nothing; below <see cref="Sure"/> it is a guess.</summary>
    private const int Enough = 35;
    private const int Sure = 50;

    /// <summary>The best must lead the next correspondent by this much.</summary>
    private const int Lead = 8;

    private const int MaxValue = 80;

    // names of correspondents that are ordinary words of a letter: only a letterhead or a legal form next to them makes them a name
    private static readonly HashSet<string> OrdinaryWords = new(
        new[]
        {
            "telefon", "telefonie", "handy", "mobilfunk", "mobil", "internet", "strom", "gas", "wasser", "abwasser", "energie", "wärme", "heizung", "müll", "post",
            "bank", "versicherung", "versicherungen", "krankenkasse", "auto", "werkstatt", "haus", "wohnung", "miete", "vermieter", "hausverwaltung", "steuer",
            "steuerberater", "finanzamt", "stadt", "gemeinde", "kirche", "verein", "schule", "kindergarten", "arzt", "zahnarzt", "praxis", "apotheke", "arbeitgeber",
            "gehalt", "reise", "reisen", "hotel", "restaurant", "büro", "privat", "sonstige", "sonstiges", "shop", "online", "service", "kundenservice",
        }.Select(WordKey.Of), StringComparer.Ordinal);

    private sealed record Evidence(NamedCandidate Candidate, int Score, string Source, string Kind, string Value, int First = -1, int Last = -1);

    /// <summary>A web or mail address in the letter.</summary>
    private sealed record WebTrace(string Domain, string? Mail, string Written, bool IsInBody);

    /// <summary>What a letter shows of its sender, taken apart once for all correspondents.</summary>
    private sealed record Traces(LetterLayout Letter, WordText FileName, string? Sender, WordText? SenderName, WordText? Subject, List<WebTrace> Web);

    /// <summary>
    /// The name is the document's own side: its recipient, or any recipient as long as it is not known which. (Of a letter from one own company to the other
    /// the first is the correspondent.)
    /// </summary>
    internal static bool IsOwnSide(RecognitionInput input, RecipientReading? recipient, string? name) => IsOneOf(OwnSides(input, recipient), name);

    private static List<RecipientReader.OwnSide> OwnSides(RecognitionInput input, RecipientReading? recipient)
        => input.Recipients.Where(r => recipient is null || r.Id == recipient.RecipientId).Select(r => new RecipientReader.OwnSide(r)).ToList();

    private static bool IsOneOf(List<RecipientReader.OwnSide> sides, string? name) => NameForm.Of(name) is { } form && sides.Any(s => s.IsCalled(form));

    public static CorrespondentReading? Read(RecognitionInput input, RecipientReading? recipient)
    {
        var sides = OwnSides(input, recipient);
        bool IsOwn(string? name) => IsOneOf(sides, name);
        var candidates = input.Correspondents.Where(c => !IsOwn(c.Name)).ToList();

        if (input.Invoice is { } invoice)
        {
            var party = recipient is { IsSender: true } ? invoice.BuyerName : invoice.SellerName;
            if (!string.IsNullOrWhiteSpace(party))
            {
                if (IsOwn(party))
                {
                    return null;
                }

                // a known own side may be the correspondent of the other, but none is made of one
                var reading = FromInvoice(invoice, party.Trim(), recipient is { IsSender: true }, candidates);
                return reading.CorrespondentId is null && IsOwnSide(input, null, party) ? null : reading;
            }
        }

        var letter = LetterLayout.Of(input);
        return recipient is { IsSender: true }
            ? OtherSide(input, letter, candidates) ?? (recipient.Note.Unsure ? FromLetter(input, letter, sides, candidates) : null)
            : FromLetter(input, letter, sides, candidates);
    }

    // ----- the e-invoice ----------------------------------------------------------------------------------

    private static CorrespondentReading FromInvoice(InvoiceData invoice, string party, bool isOutgoing, List<NamedCandidate> candidates)
    {
        var kind = isOutgoing ? ReasonKind.Buyer : ReasonKind.Seller;
        var note = new RecognitionNote { Source = RecognitionSource.EInvoice, Kind = kind, Value = Short(party) };

        // the keywords somebody entered, on the data of this party
        var data = new WordText(string.Join('\n', new[] { party, isOutgoing ? invoice.BuyerVatId : invoice.SellerVatId, isOutgoing ? null : invoice.SellerIban, isOutgoing ? invoice.BuyerEmail : null }
            .Where(v => !string.IsNullOrWhiteSpace(v))));
        foreach (var candidate in candidates.Where(c => !string.IsNullOrWhiteSpace(c.Pattern)))
        {
            if (KeywordPattern.Of(candidate.Pattern!).Find(data).Take(1).ToList() is [var (start, end, _)])
            {
                return new CorrespondentReading(candidate.Id, null, new RecognitionNote { Source = RecognitionSource.Marks, Kind = ReasonKind.Keyword, Value = Short(data.Text[start..end]) });
            }
        }

        if (NameForm.Of(party) is not { } name)
        {
            return new CorrespondentReading(null, party, note);
        }

        var forms = candidates.Select(c => (Candidate: c, Form: NameForm.Of(c.Name))).Where(c => c.Form is not null).ToList();
        var same = forms.Where(f => f.Form!.IsSame(name)).OrderByDescending(f => string.Equals(f.Candidate.Name.Trim(), party, StringComparison.OrdinalIgnoreCase))
            .ThenBy(f => f.Candidate.Id).Select(f => f.Candidate).FirstOrDefault();
        if (same is not null)
        {
            return new CorrespondentReading(same.Id, null, note);
        }

        // "Stadtwerke Köln" for the seller "Stadtwerke Köln Vertrieb GmbH": likely, but a person should look
        var alike = forms.Where(f => IsPartOf(f.Form!, name) || IsPartOf(name, f.Form!)).Select(f => f.Candidate).ToList();
        return alike.Count == 1 ? new CorrespondentReading(alike[0].Id, party, note with { Unsure = true }) : new CorrespondentReading(null, party, note);
    }

    /// <summary>The name is all but one word of the longer one, in one piece.</summary>
    private static bool IsPartOf(NameForm part, NameForm whole)
        => whole.Words.Length == part.Words.Length + 1 && (part.Words.Length >= 2 || part.Letters >= 8)
           && Enumerable.Range(0, 2).Any(skip => whole.Words.Skip(skip).Take(part.Words.Length).SequenceEqual(part.Words, StringComparer.Ordinal));

    // ----- a letter the recipient wrote -------------------------------------------------------------------

    private static CorrespondentReading? OtherSide(RecognitionInput input, LetterLayout letter, List<NamedCandidate> candidates)
    {
        var mailed = RecipientReader.MailAddresses(input.Source.To).ToList();
        var byMail = candidates.Where(c => RecipientReader.MailAddresses(c.Email).Any(mailed.Contains)).ToList();
        if (byMail.Count == 1)
        {
            return new CorrespondentReading(byMail[0].Id, null, new RecognitionNote { Source = RecognitionSource.Marks, Kind = ReasonKind.Mail, Value = Short(input.Source.To) });
        }

        if (letter.Address is not { } field)
        {
            return null;
        }

        var found = candidates.SelectMany(c => InAddress(c, field.Text)).ToList();
        found = found.Where(f => !found.Any(o => Covers(o, f))).ToList();
        var best = found.Select(f => f.Candidate.Id).Distinct().Count() == 1 ? found[0] : null;
        return best is null ? null : new CorrespondentReading(best.Candidate.Id, null, new RecognitionNote
        {
            Source = best.Source,
            Kind = ReasonKind.Sender,
            Value = Short(best.Value),
            Unsure = field.Trust < AddressTrust.Likely,
        });
    }

    private static IEnumerable<Evidence> InAddress(NamedCandidate candidate, WordText address)
    {
        if (NameForm.Of(candidate.Name) is { } name)
        {
            foreach (var hit in address.Find(name, eitherOrder: true).Where(h => h.Fit != NameFit.Part))
            {
                yield return new Evidence(candidate, Sure, RecognitionSource.Text, ReasonKind.Sender, address.Slice(hit.First, hit.Last), hit.First, hit.Last);
            }
        }

        if (!string.IsNullOrWhiteSpace(candidate.Pattern))
        {
            foreach (var (start, end, _) in KeywordPattern.Of(candidate.Pattern).Find(address))
            {
                yield return new Evidence(candidate, Sure, RecognitionSource.Marks, ReasonKind.Sender, address.Text[start..end]);
            }
        }
    }

    // ----- a letter to the recipient ----------------------------------------------------------------------

    private static CorrespondentReading? FromLetter(RecognitionInput input, LetterLayout letter, List<RecipientReader.OwnSide> sides, List<NamedCandidate> candidates)
    {
        if (letter.Address is { Trust: not AddressTrust.Proven, FirstLine: >= 0 } field)
        {
            var named = sides.SelectMany(s => s.Find(letter.Text)).Where(h => h.Fit != NameFit.Part).Select(h => letter.Text.Words[h.First].Line)
                .Where(l => l >= field.FirstLine && l <= field.LastLine).DefaultIfEmpty(-1).Min();
            letter = letter.WithAddressFrom(named);
        }

        var text = letter.Without(OwnPlaces(letter, sides));
        var isForwarded = RecipientReader.MailAddresses(input.Source.From).Any(from => input.Recipients.Any(r => new RecipientReader.OwnSide(r).MailFit(from) > 0));
        var sender = isForwarded ? null : input.Source.From;
        var traces = new Traces(text, new WordText($"{input.Title}\n{input.FileName}".Replace('_', ' ').Replace('-', ' ')), sender,
            sender is null ? null : new WordText(MailAddress().Replace(sender, " ")),
            string.IsNullOrWhiteSpace(input.Source.Subject) ? null : new WordText(input.Source.Subject), WebOf(text));

        var evidence = candidates.SelectMany(c => EvidenceOf(c, traces)).ToList();

        // "Stadtwerke Köln" within "Stadtwerke Köln Netz" is the longer one when both are in the list
        evidence = evidence.Where(e => e.First < 0 || !evidence.Any(o => Covers(o, e))).ToList();

        var ranking = evidence.GroupBy(e => e.Candidate.Id).Select(g =>
        {
            var best = g.OrderByDescending(e => e.Score).First();
            var total = best.Score + Math.Min(10, 5 * (g.Select(e => e.Kind).Distinct().Count() - 1)) + Math.Min(6, 2 * (g.Count() - 1));
            return (Best: best, Total: total, HasMark: g.Any(e => e.Source == RecognitionSource.Marks && e.Score >= Sure));
        }).Where(r => r.Total >= Enough).OrderByDescending(r => r.Total).ThenBy(r => r.Best.Candidate.Id).ToList();

        // what somebody entered on purpose goes before a name that happens to stand there
        if (ranking.Any(r => r.HasMark))
        {
            ranking = ranking.Where(r => r.HasMark).ToList();
        }

        if (ranking.Count == 0)
        {
            return null;
        }

        var top = ranking[0];
        var isDouble = false;
        if (ranking.Count > 1 && top.Total - ranking[1].Total < Lead)
        {
            // one correspondent entered twice ("Stadtwerke Köln", "Stadtwerke Köln GmbH"): the first of them, to be looked at
            isDouble = NameForm.Of(top.Best.Candidate.Name) is { } form
                && ranking.Skip(1).Where(r => top.Total - r.Total < Lead).All(r => NameForm.Of(r.Best.Candidate.Name)?.IsSame(form) == true);
            if (!isDouble)
            {
                return null;
            }
        }

        return new CorrespondentReading(top.Best.Candidate.Id, null, new RecognitionNote
        {
            Source = top.Best.Source,
            Kind = top.Best.Kind,
            Value = Short(top.Best.Value),
            Unsure = isDouble || top.Total < Sure,
        });
    }

    /// <summary>The address field and every name and mark of the own side: none of it is the sender.</summary>
    private static IEnumerable<(int Start, int End)> OwnPlaces(LetterLayout letter, List<RecipientReader.OwnSide> sides)
    {
        var text = letter.Text;
        if (letter.Address is { FirstLine: >= 0 } field
            && (field.Trust == AddressTrust.Proven || sides.Any(s => s.Find(field.Text).Any(h => h.Fit != NameFit.Part))))
        {
            foreach (var word in text.Words.Where(w => w.Line >= field.FirstLine && w.Line <= field.LastLine)) { yield return (word.Start, word.End); }
        }

        foreach (var side in sides)
        {
            foreach (var hit in side.Find(text).Where(h => h.Fit != NameFit.Part)) { yield return (text.Words[hit.First].Start, text.Words[hit.Last].End); }

            var profile = side.Profile;
            foreach (var mark in profile.VatIds.Concat(profile.TaxNumbers).Concat(profile.Ibans).Concat(profile.CustomerNumbers))
            {
                foreach (var hit in MarkText.Find(text.Text, mark)) { yield return (hit.Index, hit.Index + hit.Length); }
            }
        }

        foreach (Match mail in MailAddress().Matches(text.Text))
        {
            if (sides.Any(s => s.MailFit(mail.Value) > 0)) { yield return (mail.Index, mail.Index + mail.Length); }
        }
    }

    private static List<WebTrace> WebOf(LetterLayout letter)
    {
        var text = letter.Text.Text;
        var mails = MailAddress().Matches(text).ToDictionary(m => m.Index + m.Length, m => m.Value.ToLowerInvariant());
        return Host().Matches(text).Take(40)
            .Select(h => new WebTrace(Registered(h.Groups[1].Value.ToLowerInvariant()), mails.GetValueOrDefault(h.Index + h.Length), h.Groups[1].Value,
                letter.ZoneAt(h.Index) == LetterZone.Body))
            .ToList();
    }

    private static IEnumerable<Evidence> EvidenceOf(NamedCandidate candidate, Traces traces)
    {
        var letter = traces.Letter;
        foreach (var found in Contacts(candidate, traces)) { yield return found; }

        if (!string.IsNullOrWhiteSpace(candidate.Pattern))
        {
            var pattern = KeywordPattern.Of(candidate.Pattern);
            foreach (var (start, end, isTelling) in pattern.Find(letter.Text)) { yield return OfKeyword(candidate, letter, start, end, isTelling); }
            foreach (var place in new[] { traces.FileName, traces.SenderName, traces.Subject }.OfType<WordText>())
            {
                foreach (var (start, end, _) in pattern.Find(place).Take(1))
                {
                    yield return new Evidence(candidate, 85, RecognitionSource.Marks, ReasonKind.Keyword, place.Text[start..end]);
                }
            }
        }

        if (NameForm.Of(candidate.Name) is not { } name)
        {
            yield break;
        }

        foreach (var hit in letter.Text.Find(name))
        {
            var score = ScoreOf(letter, name, hit);
            if (score > 0) { yield return new Evidence(candidate, score, RecognitionSource.Text, ReasonKind.Name, letter.Text.Slice(hit.First, hit.Last), hit.First, hit.Last); }
        }

        if (name.Words.Length == 1 && OrdinaryWords.Contains(name.Words[0]))
        {
            yield break;
        }

        foreach (var hit in traces.FileName.Find(name).Where(h => h.Fit != NameFit.Part).Take(1))
        {
            yield return new Evidence(candidate, 46, RecognitionSource.Text, ReasonKind.FileName, traces.FileName.Slice(hit.First, hit.Last));
        }

        if (traces.SenderName?.Find(name).Any(h => h.Fit != NameFit.Part) == true)
        {
            yield return new Evidence(candidate, 72, RecognitionSource.Text, ReasonKind.Mail, traces.Sender!);
        }

        if (traces.Subject?.Find(name).Any(h => h.Fit != NameFit.Part) == true)
        {
            yield return new Evidence(candidate, 48, RecognitionSource.Text, ReasonKind.Name, candidate.Name);
        }
    }

    /// <summary>The mail address and telephone number entered for the correspondent, and a web address made of its name.</summary>
    private static IEnumerable<Evidence> Contacts(NamedCandidate candidate, Traces traces)
    {
        var letter = traces.Letter;
        var from = RecipientReader.MailAddresses(traces.Sender).FirstOrDefault();
        var known = RecipientReader.MailAddresses(candidate.Email).ToList();
        var hosts = known.Select(HostOf).Where(h => !CorrespondentSuggester.IsMailProvider(h.Split('.')[0])).ToHashSet(StringComparer.Ordinal);
        if (from is not null && (known.Contains(from) || hosts.Contains(HostOf(from))))
        {
            yield return new Evidence(candidate, known.Contains(from) ? 92 : 78, RecognitionSource.Marks, ReasonKind.Mail, from);
        }

        var spelled = NameForm.Of(candidate.Name) is { Letters: >= 6 } name ? string.Concat(name.Words) : null;
        if (from is not null && spelled is not null && IsSpelled(HostOf(from), spelled))
        {
            yield return new Evidence(candidate, 70, RecognitionSource.Text, ReasonKind.Mail, from);
        }

        foreach (var web in traces.Web)
        {
            if ((web.Mail is not null && known.Contains(web.Mail)) || hosts.Contains(web.Domain))
            {
                yield return new Evidence(candidate, web.IsInBody ? 52 : 66, RecognitionSource.Marks, ReasonKind.Mail, web.Mail ?? web.Written);
            }
            else if (spelled is not null && IsSpelled(web.Domain, spelled))
            {
                yield return new Evidence(candidate, web.IsInBody ? 40 : 56, RecognitionSource.Text, ReasonKind.Name, web.Written);
            }
        }

        var phone = string.Concat((candidate.Phone ?? string.Empty).Where(char.IsAsciiDigit));
        phone = phone.StartsWith("0049", StringComparison.Ordinal) ? phone[4..] : candidate.Phone?.TrimStart().StartsWith("+49", StringComparison.Ordinal) == true ? phone[2..] : phone;
        phone = phone.TrimStart('0');
        if (phone.Length >= 6 && new[] { "0", "49", "490" }.SelectMany(p => MarkText.Find(letter.Text.Text, p + phone)).FirstOrDefault() is { } call)
        {
            yield return new Evidence(candidate, letter.ZoneAt(call.Index) == LetterZone.Body ? 52 : 66, RecognitionSource.Marks, ReasonKind.Keyword, call.Value);
        }
    }

    private static Evidence OfKeyword(NamedCandidate candidate, LetterLayout letter, int start, int end, bool isTelling)
    {
        var first = letter.Text.WordAt(start);
        var hit = first < letter.Text.Words.Count ? new NameHit(first, Math.Max(first, letter.Text.WordAt(end) - 1), 0, NameFit.Within, false, false) : null;
        var score = letter.ZoneAt(start) switch
        {
            _ when hit is not null && letter.IsBank(hit) && !isTelling => 15,
            LetterZone.Head or LetterZone.Foot => 85,
            _ => isTelling ? 70 : 46,
        };
        return new Evidence(candidate, score, RecognitionSource.Marks, ReasonKind.Keyword, letter.Text.Text[start..end]);
    }

    private static int ScoreOf(LetterLayout letter, NameForm name, NameHit hit)
    {
        var zone = letter.ZoneOf(hit);
        var score = (zone, hit.Fit) switch
        {
            (LetterZone.Head, NameFit.Whole) => 80,
            (LetterZone.Head, NameFit.Start) => 70,
            (LetterZone.Head, NameFit.Within) => 46,
            (LetterZone.Foot, NameFit.Whole) => 70,
            (LetterZone.Foot, NameFit.Start) => 62,
            (LetterZone.Foot, NameFit.Within) => 50,
            (LetterZone.Address, NameFit.Whole) => 40,
            (LetterZone.Body, NameFit.Whole) => 45,
            (LetterZone.Body, NameFit.Start) => 42,
            (_, NameFit.Within) => 36,
            // "Vodafone" for a letter of "Vodafone West GmbH": of the same house, to be looked at
            (LetterZone.Head or LetterZone.Foot, NameFit.Part) when hit.Opens => 40,
            (_, NameFit.Part) => 10,
            _ => 30,
        };

        if (name.Words.Length == 1 && OrdinaryWords.Contains(name.Words[0]) && !hit.LegalFormFollows && !(zone == LetterZone.Head && hit.Fit == NameFit.Whole))
        {
            return 0;
        }

        score += (letter.Text.Words[hit.First].Line == 0 ? 6 : 0) + (hit.LegalFormFollows && name.HasLegalForm ? 4 : 0) - (4 * hit.Cost);
        return letter.IsBank(hit) || letter.IsThirdParty(hit) ? score / 5 : score;
    }

    /// <summary>The other find is a longer name around this one.</summary>
    private static bool Covers(Evidence other, Evidence one)
        => other.First >= 0 && one.First >= 0 && other.Candidate.Id != one.Candidate.Id
           && other.First <= one.First && other.Last >= one.Last && other.Last - other.First > one.Last - one.First;

    private static string HostOf(string mail) => Registered(mail[(mail.IndexOf('@') + 1)..]);

    /// <summary>rechnung.telekom.de and telekom.de are one sender.</summary>
    private static string Registered(string host) => host.Split('.') is { Length: > 2 } parts ? string.Join('.', parts[^2..]) : host;

    /// <summary>stadtwerke-koeln.de is spelled like "Stadtwerke Köln".</summary>
    private static bool IsSpelled(string host, string name) => WordKey.Of(host.Split('.')[0].Replace("-", string.Empty)) == name;

    private static string? Short(string? value)
    {
        var text = value is null ? null : Spaces().Replace(value, " ").Trim();
        return text is { Length: > MaxValue } ? text[..MaxValue].TrimEnd() : text;
    }

    [GeneratedRegex(@"[\p{L}\p{N}._%+-]+@[\p{L}\p{N}-]+(?:\.[\p{L}\p{N}-]+)+", RegexOptions.CultureInvariant)]
    private static partial Regex MailAddress();

    [GeneratedRegex(@"(?:www\.|@|https?://)((?:[\p{L}\p{N}-]+\.)+[a-z]{2,10})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Host();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
