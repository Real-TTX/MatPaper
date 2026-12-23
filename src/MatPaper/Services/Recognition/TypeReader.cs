using System.Text.RegularExpressions;

namespace MatPaper.Services.Recognition;

/// <summary>
/// What kind of document it is. What the paper calls itself decides (its subject line or heading, then its file name), not how often a word is in it: every
/// dunning letter says "Rechnung" more often than "Mahnung". The user's own types are matched by name, by the German and English words of the common kinds
/// (<see cref="LetterKinds"/>) and by the words or patterns the user entered. A kind of paper the user has no type for (a cancellation) still competes, so it gives
/// no type instead of the next best one.
/// </summary>
public static partial class TypeReader
{
    private const int InHeading = 12, InSubject = 9, InHead = 3, InFileName = 7, InMailSubject = 5, InBody = 1, Phrases = 6;

    // A pattern somebody entered means it: it is enough on its own, and at the top it beats what the paper calls itself.
    private const int PatternOnTop = 14, PatternInBody = 5;

    private const int Enough = 5, Sure = 9, Lead = 3;

    private static readonly TimeSpan PatternTime = TimeSpan.FromMilliseconds(250);

    // Types that say nothing about a paper: only a person picks them.
    private static readonly HashSet<string> CatchAll = LetterText.Folded("sonstiges", "sonstige", "andere", "anderes", "verschiedenes", "allgemein", "allgemeines", "dokument", "dokumente", "other", "others", "misc", "miscellaneous", "general", "document", "documents");

    // Words around the name of a kind that do not make it another one: "Eingangsrechnung" and "Rechnungen (Firma)" are still the invoices.
    private static readonly HashSet<string> NeutralWords = LetterText.Folded("und", "and", "oder", "or", "eingang", "eingehend", "eingehende", "firma", "privat", "private", "business", "alle", "all", "incoming", "sonstige", "diverse");
    private static readonly string[] NeutralBeginnings = ["eingangs", "lieferanten", "kreditoren"];

    /// <summary>One kind or type in the race: how much speaks for it, and the strongest piece of the document that does.</summary>
    private sealed class Contender(LetterKind kind, long? typeId)
    {
        public LetterKind Kind { get; } = kind;
        public long? TypeId { get; set; } = typeId;
        public int Score { get; private set; }
        public bool IsHeading { get; private set; }

        /// <summary>A word or pattern of the user's stands at the top of the paper.</summary>
        public bool IsPatternOnTop { get; set; }
        public RecognitionNote? Note { get; private set; }
        private int _strongest;

        public void Add(int points, string source, string reason, string text, bool isHeading = false)
        {
            Score += points;
            IsHeading |= isHeading;
            if (points > _strongest)
            {
                _strongest = points;
                Note = new RecognitionNote { Source = source, Kind = reason, Value = LetterText.Shorten(text, 60) };
            }
        }
    }

    public static TypeReading? Read(RecognitionInput input)
    {
        if (input.Invoice is { } invoice)
        {
            // an e-invoice says what it is
            var kinds = invoice.IsCreditNote ? new[] { LetterKind.CreditNote, LetterKind.Invoice } : [LetterKind.Invoice];
            var type = kinds.Select(k => TypeOf(input.Types, k)).FirstOrDefault(t => t is not null);
            return type is null ? null : new TypeReading(type.Id, new RecognitionNote { Source = RecognitionSource.EInvoice });
        }

        var letter = new LetterText(input.Text);
        var contenders = KindsIn(letter, input);
        foreach (var type in input.Types)
        {
            if (LetterText.WordsOf(type.Name).All(w => CatchAll.Contains(w.Fold)))
            {
                AddPattern(contenders, type, LetterKind.None, letter, input);
                continue;
            }

            var kinds = KindsOf(type.Name);
            if (kinds.Count == 0)
            {
                AddOwnName(contenders, type, letter, input);
            }

            AddPattern(contenders, type, kinds.FirstOrDefault(), letter, input);
        }

        var winner = Winner(contenders);
        if (winner is not { Note: { } note })
        {
            return null;
        }

        var unsure = winner.Score < Sure;
        var typeId = winner.TypeId ?? TypeOf(input.Types, winner.Kind)?.Id;
        if (typeId is null && LetterKinds.Substitutes.TryGetValue(winner.Kind, out var substitute))
        {
            typeId = TypeOf(input.Types, substitute.Kind)?.Id;
            unsure |= substitute.IsUnsure;
        }

        return typeId is long id ? new TypeReading(id, note with { Unsure = unsure }) : null;
    }

    /// <summary>The kind of paper by its text alone, whatever types the user has: the other readers need to know that "Rechnungsdatum" in a reminder is not its date.</summary>
    internal static LetterKind KindOf(LetterText letter, RecognitionInput input)
        => Winner(KindsIn(letter, input)) is { } winner && winner.Score > Enough ? winner.Kind : LetterKind.None;

    // ----- the race -------------------------------------------------------------------------------------

    private static Contender? Winner(List<Contender> contenders)
    {
        var standing = contenders
            .Where(c => !contenders.Any(other => other != c && IsBeaten(c, other)))
            .OrderByDescending(c => c.Score)
            .ToList();
        return standing.Count == 0 || standing[0].Score < Enough || (standing.Count > 1 && !AreBills(standing[0], standing[1]) && standing[0].Score - standing[1].Score < Lead) ? null : standing[0];
    }

    // "Receipt" with an invoice number below it: either name is right, most users have one type for both.
    private static bool AreBills(Contender one, Contender other)
        => one.Kind is LetterKind.Invoice or LetterKind.Receipt && other.Kind is LetterKind.Invoice or LetterKind.Receipt && (one.TypeId is null || other.TypeId is null);

    // "2. Mahnung zur Rechnung 4711" is a reminder, a statement with bookings "Rechnung 4711" a statement - unless the paper itself is headed "Rechnung" and the
    // other is only mentioned. The user's own "Stromrechnung" goes before the kind it belongs to, and the user's own words before what the paper calls itself (though a
    // word entered for "Rechnung" does not make an invoice of the reminder).
    private static bool IsBeaten(Contender loser, Contender winner)
        => (winner.Kind == loser.Kind && winner.TypeId is not null && loser.TypeId is null && winner.IsHeading)
            || (winner.IsPatternOnTop && !loser.IsPatternOnTop && !(loser.IsHeading && Beats(loser.Kind, winner.Kind)))
            || (Beats(winner.Kind, loser.Kind) && (loser.IsPatternOnTop ? winner.IsHeading : winner.IsHeading || (winner.Score >= Enough && !loser.IsHeading)));

    private static bool Beats(LetterKind winner, LetterKind loser) => LetterKinds.Beats.TryGetValue(winner, out var beaten) && beaten.Contains(loser);

    private static List<Contender> KindsIn(LetterText letter, RecognitionInput input)
    {
        var contenders = new Dictionary<LetterKind, Contender>();
        Contender Of(LetterKind kind)
        {
            if (!contenders.TryGetValue(kind, out var contender))
            {
                contenders[kind] = contender = new Contender(kind, null);
            }

            return contender;
        }

        var headings = 0;
        var inHead = new Dictionary<LetterKind, string>();
        var inBody = new Dictionary<LetterKind, string>();
        foreach (var line in letter.Lines)
        {
            // the subject may stand below the salutation
            var isHead = line.Index <= letter.HeadEnd + 1 && line.Index < 40;
            var start = LetterKinds.SkipLeading(line.Words);
            for (var i = 0; i < line.Words.Count; i++)
            {
                if (LetterKinds.NameAt(line.Words, i) is not { } name)
                {
                    continue;
                }

                var kind = name.Kind;
                var called = line.Text[line.Words[i].Start..line.Words[i + name.Length - 1].End];
                // "unsere Rechnung 4711 ist noch offen" goes on in the middle of a sentence
                var isSentence = line.Words.Count > 4 && char.IsLower(line.Text[0]);
                if (!isHead || isSentence || LetterKinds.IsLabel(line, i, name.Length, kind) || LetterKinds.EndsWithAmount(line.Text))
                {
                    inBody.TryAdd(kind, called);
                }
                else if ((i == start || IsBehindGap(line, i)) && line.Words.Count <= 14 && line.Index != letter.Salutation && !Of(kind).IsHeading)
                {
                    // of two headings the first one is the title of the paper ("Rechnung", below it "Lieferschein Nr. 12 vom ...")
                    Of(kind).Add(InHeading - Math.Min(headings, 2) * 2, RecognitionSource.Text, ReasonKind.Position, line.Text, isHeading: true);
                    headings++;
                }
                else if (i > start && line.Words.Count <= 12 && char.IsUpper(line.Words[i].Text[0]) && LetterKinds.NameAt(line.Words, start) is not null && !Of(kind).IsHeading)
                {
                    // "Rechnung 4711 - 2. Mahnung"
                    Of(kind).Add(InSubject, RecognitionSource.Text, ReasonKind.Position, line.Text, isHeading: true);
                }
                else
                {
                    inHead.TryAdd(kind, called);
                }

                i += name.Length - 1;
            }
        }

        foreach (var (kind, called) in inHead) { Of(kind).Add(InHead, RecognitionSource.Text, ReasonKind.Label, called); }
        foreach (var (kind, called) in inBody) { Of(kind).Add(InBody, RecognitionSource.Text, ReasonKind.Label, called); }

        var phrases = new Dictionary<(LetterKind, int), (int Points, string Text)>();
        foreach (var line in letter.Lines)
        {
            for (var i = 0; i < line.Words.Count; i++)
            {
                if (LetterKinds.Phrases.At(line.Words, i) is { } phrase)
                {
                    var text = line.Text[line.Words[i].Start..line.Words[i + phrase.Length - 1].End];
                    phrases.TryAdd((phrase.Value.Kind, phrase.Value.Number), (phrase.Value.Points, text));
                    i += phrase.Length - 1;
                }
            }
        }

        foreach (var group in phrases.GroupBy(p => p.Key.Item1))
        {
            var strongest = group.MaxBy(p => p.Value.Points).Value;
            Of(group.Key).Add(Math.Min(Phrases, group.Sum(p => p.Value.Points)), RecognitionSource.Text, ReasonKind.Label, strongest.Text);
        }

        if (NameOfFile(input) is { } file && LetterKinds.In(file) is { } inFile)
        {
            Of(inFile).Add(InFileName, RecognitionSource.Text, ReasonKind.FileName, input.FileName);
        }

        if (input.Source.Subject is { Length: > 0 } subject && LetterKinds.In(LetterText.WordsOf(subject)) is { } inSubject)
        {
            Of(inSubject).Add(InMailSubject, RecognitionSource.Text, ReasonKind.Mail, subject);
        }

        return contenders.Values.Where(c => c.Score > 0).ToList();
    }

    // The right one of two columns: "Sparkasse Musterstadt          Kontoauszug 3/2026".
    private static bool IsBehindGap(LetterText.Line line, int index)
        => index > 0 && line.Words[index].Start - line.Words[index - 1].End >= 3 && string.IsNullOrWhiteSpace(line.Text[line.Words[index - 1].End..line.Words[index].Start]);

    // ----- the user's types -----------------------------------------------------------------------------

    /// <summary>The type that stands for a kind; of several ("Rechnung" and "Rechnungen Firma") the one with the plainest name.</summary>
    private static NamedCandidate? TypeOf(IReadOnlyList<NamedCandidate> types, LetterKind kind)
        => kind == LetterKind.None ? null : types.Where(t => KindsOf(t.Name).Contains(kind)).OrderBy(t => t.Name.Length).ThenBy(t => t.Id).FirstOrDefault();

    /// <summary>The kinds a type is named after ("Rechnung / Quittung" has two); none when the name says more than that ("Stromrechnung", "Zeugnis").</summary>
    private static IReadOnlyList<LetterKind> KindsOf(string name)
    {
        var words = LetterText.WordsOf(name);
        var kinds = new List<LetterKind>();
        for (var i = 0; i < words.Count; i++)
        {
            if (LetterKinds.Names.At(words, i) is { } found)
            {
                kinds.Add(found.Value);
                i += found.Length - 1;
            }
            else if (NeutralBeginnings.FirstOrDefault(b => words[i].Text.StartsWith(b, StringComparison.OrdinalIgnoreCase)) is { } beginning
                     && LetterKinds.In(LetterText.WordsOf(words[i].Text[beginning.Length..])) is { } kind)
            {
                kinds.Add(kind);
            }
            else if (!NeutralWords.Contains(words[i].Fold))
            {
                return [];
            }
        }

        return kinds;
    }

    /// <summary>A type of the user's own making ("Zeugnis", "Stromrechnung"): its name, as whole words or as the end of a compound.</summary>
    private static void AddOwnName(List<Contender> contenders, NamedCandidate type, LetterText letter, RecognitionInput input)
    {
        var name = LetterText.WordsOf(type.Name);
        if (name.Count == 0 || type.Name.Trim().Length < 3)
        {
            return;
        }

        // more than the kind it belongs to: "Stromrechnung" wins against "Rechnung" where the paper says so
        var contender = new Contender(LetterKinds.In(name) ?? LetterKind.None, type.Id);
        bool heading = false, head = false, body = false;
        foreach (var line in letter.Lines)
        {
            for (var i = 0; i < line.Words.Count; i++)
            {
                if (!StartsWith(line.Words, i, name))
                {
                    continue;
                }

                var isHead = line.Index <= letter.HeadEnd + 1 && line.Index < 40;
                if (isHead && i == LetterKinds.SkipLeading(line.Words) && line.Words.Count <= 14 && !LetterKinds.EndsWithAmount(line.Text) && !LetterKinds.IsLabel(line, i, name.Count, LetterKind.None) && !heading)
                {
                    heading = true;
                    contender.Add(InHeading + Lead, RecognitionSource.Text, ReasonKind.Position, line.Text, isHeading: true);
                }

                head |= isHead;
                body |= !isHead;
            }
        }

        if (head && !heading) { contender.Add(InHead, RecognitionSource.Text, ReasonKind.Label, type.Name); }
        if (body) { contender.Add(InBody, RecognitionSource.Text, ReasonKind.Label, type.Name); }
        if (NameOfFile(input) is { } file && Enumerable.Range(0, file.Count).Any(i => StartsWith(file, i, name)))
        {
            contender.Add(InFileName + Lead, RecognitionSource.Text, ReasonKind.FileName, input.FileName);
        }

        if (contender.Score > 0)
        {
            contenders.Add(contender);
        }
    }

    private static bool StartsWith(IReadOnlyList<LetterText.Word> words, int index, IReadOnlyList<LetterText.Word> name)
    {
        if (index + name.Count > words.Count)
        {
            return false;
        }

        for (var i = 0; i < name.Count; i++)
        {
            var (word, wanted) = (words[index + i].Fold, name[i].Fold);
            if (word != wanted && !(i == 0 && wanted.Length >= 6 && word.EndsWith(wanted, StringComparison.Ordinal)))
            {
                return false;
            }
        }

        return true;
    }

    // ----- the user's patterns --------------------------------------------------------------------------

    private static void AddPattern(List<Contender> contenders, NamedCandidate type, LetterKind kind, LetterText letter, RecognitionInput input)
    {
        if (string.IsNullOrWhiteSpace(type.Pattern))
        {
            return;
        }

        var top = string.Join('\n', letter.Lines.Take(Math.Min(letter.HeadEnd + 2, 40)).Select(l => l.Text));
        var names = string.Join('\n', new[] { input.FileName, input.Title, input.Source.Subject }.Where(n => !string.IsNullOrWhiteSpace(n)));
        (int Points, string Text)? best = null;
        foreach (var term in Terms(type.Pattern))
        {
            if ((Find(term, top) ?? Find(term, names)) is { } above)
            {
                best = (PatternOnTop, above);
                break;
            }

            if (best is null && Find(term, input.Text) is { } below)
            {
                best = (PatternInBody, below);
            }
        }

        if (best is not { } hit)
        {
            return;
        }

        var contender = contenders.FirstOrDefault(c => c.TypeId == type.Id || (kind != LetterKind.None && c.TypeId is null && c.Kind == kind));
        if (contender is null)
        {
            contenders.Add(contender = new Contender(kind, type.Id));
        }

        contender.TypeId = type.Id;
        contender.IsPatternOnTop = hit.Points == PatternOnTop;
        contender.Add(hit.Points, RecognitionSource.Marks, ReasonKind.Keyword, hit.Text, isHeading: hit.Points == PatternOnTop);
    }

    /// <summary>The words and patterns of the field, separated by commas - those inside brackets belong to a pattern ("rechnung\s+\d{2,4}").</summary>
    private static IEnumerable<string> Terms(string pattern)
    {
        var start = 0;
        var depth = 0;
        for (var i = 0; i <= pattern.Length; i++)
        {
            var c = i < pattern.Length ? pattern[i] : ',';
            if (c is '(' or '[' or '{') { depth++; }
            else if (c is ')' or ']' or '}') { depth--; }
            else if (i == pattern.Length || (c is ',' or ';' or '\n' && depth <= 0))
            {
                if (pattern[start..i].Trim() is { Length: >= 2 } term)
                {
                    yield return term;
                }

                start = i + 1;
            }
        }
    }

    /// <summary>What a term finds in the text: the words themselves (whole ones, or the end of a compound), or as a pattern when it is written as one.</summary>
    private static string? Find(string term, string text)
    {
        if (text.Length == 0)
        {
            return null;
        }

        var isExplicit = term.Length > 2 && term[0] == '/' && term[^1] == '/';
        try
        {
            if (!isExplicit)
            {
                var beginning = term.Length >= 6 && char.IsLetter(term[0]) ? @"\p{L}*" : @"(?<![\p{L}\p{N}])";
                var words = Regex.Match(text, beginning + string.Join(@"\s+", term.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape)) + @"(?![\p{L}\p{N}])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PatternTime);
                if (words.Success)
                {
                    return words.Value;
                }

                if (!PatternSigns().IsMatch(term))
                {
                    return null;
                }
            }

            var match = Regex.Match(text, isExplicit ? term[1..^1] : term, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline, PatternTime);
            return match.Success && match.Value.Trim().Length > 0 ? match.Value : null;
        }
        catch (ArgumentException)
        {
            return null; // not a valid pattern: it was only a word with signs in it
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static IReadOnlyList<LetterText.Word>? NameOfFile(RecognitionInput input)
        => string.IsNullOrWhiteSpace(input.FileName) || TitleReader.IsMeaningless(input.FileName) ? null
            : LetterText.WordsOf(BetweenLettersAndDigits().Replace(input.FileName, " "));

    // A dot alone makes no pattern: "E.ON", "Dr. Muster".
    [GeneratedRegex(@"[\\\[\](){}|*+?^$]")]
    private static partial Regex PatternSigns();

    [GeneratedRegex(@"(?<=\p{L})(?=\d)|(?<=\d)(?=\p{L})")]
    private static partial Regex BetweenLettersAndDigits();
}
