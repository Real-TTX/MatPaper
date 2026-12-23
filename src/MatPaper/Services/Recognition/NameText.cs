using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MatPaper.Services.Recognition;

/// <summary>
/// How two spellings of a word compare: without case and accents, "ü" like "ue" and "u", and with the letters a text recognition mixes up made one
/// (l, I and 1; rn and m). What is still different is measured in steps, a likely misreading (c for e) costing less than any other.
/// </summary>
internal static class WordKey
{
    // pairs a text recognition takes for each other and that no two real names differ in alone
    private static readonly HashSet<(char, char)> Lookalikes =
        [('c', 'e'), ('e', 'c'), ('b', 'h'), ('h', 'b'), ('n', 'u'), ('u', 'n'), ('f', 't'), ('t', 'f'), ('c', 'o'), ('o', 'c'), ('v', 'y'), ('y', 'v')];

    public static string Of(string word)
    {
        var folded = new StringBuilder(word.Length + 2);
        var letters = false;
        foreach (var c in word.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            letters |= char.IsLetter(c);
            folded.Append(c is 'ß' or 'ẞ' ? "ss" : char.ToLowerInvariant(c).ToString());
        }

        if (!letters)
        {
            return folded.ToString();
        }

        folded.Replace("ae", "a").Replace("oe", "o").Replace("ue", "u");
        for (var i = 0; i < folded.Length; i++)
        {
            folded[i] = folded[i] switch { '0' => 'o', '1' or 'i' or 'j' => 'l', '5' => 's', '8' => 'b', 'q' => 'g', var c => c };
        }

        return folded.Replace("rn", "m").Replace("vv", "w").ToString();
    }

    /// <summary>How many steps a word of this length may be off: short ones must be right.</summary>
    public static int Tolerance(int length) => length switch { < 5 => 0, < 8 => 1, < 11 => 2, _ => 3 };

    /// <summary>The steps between two keys (a likely misreading 1, anything else 2), or null when there are more than <paramref name="most"/>.</summary>
    public static int? Distance(string a, string b, int most)
    {
        if (a == b)
        {
            return 0;
        }

        if (most == 0 || Math.Abs(a.Length - b.Length) * 2 > most)
        {
            return null;
        }

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) { previous[j] = j * 2; }
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i * 2;
            var best = current[0];
            for (var j = 1; j <= b.Length; j++)
            {
                var swap = previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : Lookalikes.Contains((a[i - 1], b[j - 1])) ? 1 : 2);
                current[j] = Math.Min(swap, Math.Min(previous[j], current[j - 1]) + 2);
                best = Math.Min(best, current[j]);
            }

            if (best > most) { return null; }
            (previous, current) = (current, previous);
        }

        return previous[b.Length] <= most ? previous[b.Length] : null;
    }
}

/// <summary>A word of a text: its key to compare by and where it stands.</summary>
internal readonly record struct TextWord(string Key, int Line, int Start, int End);

/// <summary>How a found name fits the piece of the line it stands in.</summary>
internal enum NameFit
{
    /// <summary>The line (or the piece between two separators) is this name, legal form and salutation aside.</summary>
    Whole,

    /// <summary>It begins with the name ("Stadtwerke Köln Kundenservice").</summary>
    Start,

    /// <summary>The name stands among other words.</summary>
    Within,

    /// <summary>It is only a part of the name of another company ("Stadtwerke Köln" in "Stadtwerke Köln Netz GmbH").</summary>
    Part,
}

/// <summary>
/// A name found in a text: its first and last word, how far it is off (0: as written) and how it fits. <paramref name="Opens"/>: nothing stands before it in
/// its piece of the line ("Vodafone" in "Vodafone West GmbH").
/// </summary>
internal sealed record NameHit(int First, int Last, int Cost, NameFit Fit, bool LegalFormFollows, bool Opens);

/// <summary>A name (or a phrase) taken apart for the search.</summary>
internal sealed class NameForm
{
    private static readonly HashSet<string> Connectors = new(new[] { "und", "u", "and" }.Select(WordKey.Of), StringComparer.Ordinal);

    private NameForm(string name, string[] words, bool legalForm)
    {
        Name = name;
        Words = words;
        HasLegalForm = legalForm;
        Letters = words.Sum(w => w.Length);
    }

    public string Name { get; }

    /// <summary>The keys of its words, without the legal form.</summary>
    public string[] Words { get; }
    public bool HasLegalForm { get; }
    public int Letters { get; }

    /// <summary>A name of so few letters (OBI, E.ON, 1&amp;1) is only looked for exactly as it is written.</summary>
    public bool IsLiteral => Letters < 5;

    public static bool IsConnector(string key) => Connectors.Contains(key);

    /// <summary>A name of a company or a person; null when nothing is left to look for.</summary>
    public static NameForm? Of(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var text = new WordText(name.Trim());
        var words = new List<string>();
        var legalForm = false;
        for (var i = 0; i < text.Words.Count; i++)
        {
            if (i > 0 && text.LegalFormAt(i, anyCase: true) is var length and > 0)
            {
                legalForm = true;
                i += length - 1;
            }
            else if (!IsConnector(text.Words[i].Key))
            {
                words.Add(text.Words[i].Key);
            }
        }

        return words.Count == 0 ? null : new NameForm(name.Trim(), [.. words], legalForm);
    }

    /// <summary>A phrase, every word of it.</summary>
    public static NameForm? Phrase(string phrase)
    {
        var words = new WordText(phrase).Words.Select(w => w.Key).Where(k => !IsConnector(k)).ToArray();
        return words.Length == 0 ? null : new NameForm(phrase.Trim(), words, legalForm: false);
    }

    /// <summary>The same name: the legal form may be missing or another, a letter misread.</summary>
    public bool IsSame(NameForm other)
        => Words.Length == other.Words.Length
           && Words.Zip(other.Words).All(p => WordKey.Distance(p.First, p.Second, WordKey.Tolerance(p.First.Length)) is not null);
}

/// <summary>A text as a row of words, with the names found in it.</summary>
internal sealed partial class WordText
{
    private static readonly HashSet<string> LegalForms = new(
        new[] { "gmbh", "ggmbh", "mbh", "ohg", "gbr", "kgaa", "vvag", "ltd", "limited", "inc", "llc", "sarl", "srl", "corp", "plc", "partg", "partgmbb", "haftungsbeschränkt" }
            .Select(WordKey.Of), StringComparer.Ordinal);

    // short forms are words of their own only when they are written like this: 12 kg is a weight, EG a floor
    private static readonly HashSet<string> ShortForms = new(StringComparer.Ordinal) { "AG", "SE", "UG", "KG", "eG", "eK", "SA", "BV", "NV", "AöR" };

    // what stands before a name without being part of it
    private static readonly HashSet<string> Salutations = new(
        new[] { "herr", "herrn", "frau", "familie", "fam", "firma", "fa", "an", "die", "den", "das", "dr", "prof", "med", "dent", "dipl", "ing", "mag", "z", "zu", "hd", "händen", "mr", "mrs", "ms", "eheleute", "von" }
            .Select(WordKey.Of), StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, Regex> Literals = new(StringComparer.Ordinal);

    private readonly Dictionary<string, List<int>> _positions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(int Word, int Cost)>> _alike = new(StringComparer.Ordinal);

    public WordText(string text)
    {
        Text = text;
        var words = new List<TextWord>();
        var line = 0;
        var at = 0;
        foreach (Match match in Word().Matches(text))
        {
            for (; at < match.Index; at++)
            {
                if (text[at] == '\n') { line++; }
            }

            var key = WordKey.Of(match.Value);
            if (!_positions.TryGetValue(key, out var list)) { _positions[key] = list = []; }
            list.Add(words.Count);
            words.Add(new TextWord(key, line, match.Index, match.Index + match.Length));
        }

        Words = words;
    }

    public string Text { get; }
    public IReadOnlyList<TextWord> Words { get; }

    public string Raw(int word) => Text[Words[word].Start..Words[word].End];

    /// <summary>The text from one word to another, as it is written.</summary>
    public string Slice(int first, int last) => Text[Words[first].Start..Words[last].End];

    /// <summary>The word that begins at or after a place in the text.</summary>
    public int WordAt(int index)
    {
        int low = 0, high = Words.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (Words[middle].End <= index) { low = middle + 1; } else { high = middle; }
        }

        return low;
    }

    /// <summary>How many words a legal form takes that begins at <paramref name="i"/> (e.V. two, GmbH &amp; Co. KG three), 0 when there is none.</summary>
    public int LegalFormAt(int i, bool anyCase = false)
    {
        if (i >= Words.Count)
        {
            return 0;
        }

        string? RawAt(int at) => at < Words.Count && Words[at].Line == Words[i].Line ? Raw(at) : null;
        var raw = Raw(i);
        var length = 0;
        if (LegalForms.Contains(Words[i].Key) || (Words[i].Key.Length == 4 && WordKey.Distance(Words[i].Key, "gmbh", 1) is not null)
            || (anyCase ? ShortForms.Contains(raw, StringComparer.OrdinalIgnoreCase) : ShortForms.Contains(raw)))
        {
            length = 1;
        }
        else if (raw is "e" or "E" && RawAt(i + 1) is "V" or "v" or "K" or "G" && Text[Words[i].End] == '.')
        {
            length = 2;
        }
        else if (raw is "Co" or "CO" or "co" && RawAt(i + 1) is "KG" or "OHG" or "Kg")
        {
            return 2;
        }

        if (length > 0 && RawAt(i + length) is "Co" or "CO" or "co" && RawAt(i + length + 1) is "KG" or "OHG" or "Kg" or "KGaA")
        {
            return length + 2;
        }

        return length > 0 && i + length < Words.Count && Words[i + length].Key == HaftungsbeschraenktKey ? length + 1 : length;
    }

    private static readonly string HaftungsbeschraenktKey = WordKey.Of("haftungsbeschränkt");

    /// <summary>Whether something separates a word from the next one: a line break, a dot or bar of a letterhead, a comma, a wide gap.</summary>
    public bool BreakAfter(int i)
        => i + 1 >= Words.Count || Words[i].Line != Words[i + 1].Line || Gap().IsMatch(Text.AsSpan(Words[i].End, Words[i + 1].Start - Words[i].End));

    /// <summary>Every place the name stands at, as whole words: tolerant to a misread letter in long words, a missing "&amp;" and an initial in between.</summary>
    public List<NameHit> Find(NameForm name, bool eitherOrder = false)
    {
        var hits = name.IsLiteral ? FindLiteral(name) : FindWords(name, name.Words);
        if (eitherOrder && name.Words.Length == 2 && !name.IsLiteral)
        {
            // "Mustermann, Max"
            hits.AddRange(FindWords(name, [name.Words[1], name.Words[0]]).Where(h => hits.All(o => o.First != h.First)));
        }

        return hits;
    }

    private List<NameHit> FindWords(NameForm name, string[] words)
    {
        var hits = new List<NameHit>();
        var most = 1 + name.Letters / 8;
        foreach (var (first, cost) in Alike(words[0]))
        {
            var last = first;
            var total = cost;
            var found = true;
            for (var w = 1; w < words.Length && found; w++)
            {
                var next = last + 1;

                // "Sicher und Gut" is "Sicher & Gut", "Max A. Mustermann" is Max Mustermann
                if (next < Words.Count && (NameForm.IsConnector(Words[next].Key) || (Words[next].Key.Length == 1 && words[w].Length > 1)))
                {
                    next++;
                }

                found = next < Words.Count
                    && (Words[next].Line == Words[last].Line || (words.Length >= 3 && Words[next].Line == Words[last].Line + 1));
                if (found && WordKey.Distance(words[w], Words[next].Key, WordKey.Tolerance(words[w].Length)) is int step)
                {
                    total += step;
                    last = next;
                }
                else
                {
                    found = false;
                }
            }

            if (found && total <= most)
            {
                hits.Add(Fitted(first, last, total));
            }
        }

        return hits;
    }

    private List<NameHit> FindLiteral(NameForm name)
    {
        // as it was written, or in capitals: "OBI" is no "obi" of another word, "Otto" may be OTTO
        var pattern = Literals.GetOrAdd(name.Name, n => new Regex(
            $@"(?<![\p{{L}}\p{{N}}])(?:{Regex.Escape(n)}|{Regex.Escape(n.ToUpperInvariant())})(?![\p{{L}}\p{{N}}])", RegexOptions.CultureInvariant));
        var hits = new List<NameHit>();
        foreach (Match match in pattern.Matches(Text))
        {
            var first = WordAt(match.Index);
            if (first < Words.Count && Words[first].Start < match.Index + match.Length)
            {
                hits.Add(Fitted(first, Math.Max(first, WordAt(match.Index + match.Length) - 1), 0));
            }
        }

        return hits;
    }

    private List<(int Word, int Cost)> Alike(string key)
    {
        if (_alike.TryGetValue(key, out var known))
        {
            return known;
        }

        var found = new List<(int, int)>();
        var most = WordKey.Tolerance(key.Length);
        if (most == 0)
        {
            if (_positions.TryGetValue(key, out var exact)) { found.AddRange(exact.Select(i => (i, 0))); }
        }
        else
        {
            foreach (var (word, places) in _positions)
            {
                if (WordKey.Distance(key, word, most) is int cost) { found.AddRange(places.Select(i => (i, cost))); }
            }
        }

        return _alike[key] = found;
    }

    /// <summary>How the words <paramref name="first"/> to <paramref name="last"/> fit the piece of the line they stand in.</summary>
    public NameHit Fitted(int first, int last, int cost)
    {
        var before = false;
        for (var i = first - 1; i >= 0 && !BreakAfter(i); i--)
        {
            before |= !Salutations.Contains(Words[i].Key);
        }

        var legal = BreakAfter(last) ? 0 : LegalFormAt(last + 1);
        var after = false;
        var legalLater = false;
        for (var i = last; !BreakAfter(i); i++)
        {
            after = true;
            legalLater |= LegalFormAt(i + 1) > 0;
        }

        var fit = legal > 0 ? (before ? NameFit.Part : NameFit.Whole)
            : legalLater ? NameFit.Part
            : before ? NameFit.Within
            : after ? NameFit.Start
            : NameFit.Whole;
        return new NameHit(first, last, cost, fit, legal > 0, !before);
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();

    [GeneratedRegex(@"[·•|–—;:,()\t]|\s-\s|\s{3,}")]
    private static partial Regex Gap();
}

/// <summary>Finds an identifier somebody entered (VAT id, IBAN, customer number …) in a text, however it is grouped there and with the digits a scan misreads.</summary>
internal static class MarkText
{
    private static readonly ConcurrentDictionary<string, Regex?> Patterns = new(StringComparer.Ordinal);

    public static string Compact(string mark) => string.Concat(mark.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    /// <summary>Every place the mark stands at, as a number of its own; none when the mark has too few digits to tell anything.</summary>
    public static IEnumerable<Match> Find(string text, string mark)
        => Patterns.GetOrAdd(Compact(mark), Build) is { } pattern ? pattern.Matches(text) : [];

    private static Regex? Build(string mark)
    {
        if (mark.Count(char.IsAsciiDigit) < 4)
        {
            return null;
        }

        var parts = mark.Select(c => c switch
        {
            '0' => "[0OoQ]",
            '1' => "[1lI|]",
            '5' => "[5S]",
            '8' => "[8B]",
            _ => Regex.Escape(c.ToString()),
        });
        return new Regex($@"(?<![\p{{L}}\p{{N}}]){string.Join(@"[ \t\u00A0./()-]{0,3}", parts)}(?![\p{{L}}\p{{N}}])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    }
}
