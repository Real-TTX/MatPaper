using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace MatPaper.Services.Recognition;

/// <summary>
/// The alternative names and keywords somebody entered for a correspondent: a list, separated by comma, semicolon, bar or line. A plain entry is a word or a
/// phrase of its own ("OBI" is not in "Immobilien"), an entry with the signs of a regular expression is one.
/// </summary>
internal sealed class KeywordPattern
{
    private static readonly ConcurrentDictionary<string, KeywordPattern> Known = new(StringComparer.Ordinal);
    private static readonly char[] RegexSigns = ['\\', '[', ']', '(', ')', '{', '}', '*', '+', '?', '^', '$'];
    private static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(300);

    private readonly List<Entry> _entries;

    private KeywordPattern(string pattern) => _entries = Split(pattern).Select(p => new Entry(p)).ToList();

    public static KeywordPattern Of(string pattern) => Known.GetOrAdd(pattern, p => new KeywordPattern(p));

    /// <summary>Where the entries stand in the text; <c>IsTelling</c>: a number or several words, which mean the same wherever they stand.</summary>
    public IEnumerable<(int Start, int End, bool IsTelling)> Find(WordText text)
        => _entries.SelectMany(e => e.Find(text));

    /// <summary>Splits at the separators outside of brackets: the comma of <c>\d{3,5}</c> and the bar of <c>(a|b)</c> belong to the expression.</summary>
    private static IEnumerable<string> Split(string pattern)
    {
        var part = new StringBuilder();
        var depth = 0;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                part.Append(c).Append(pattern[++i]);
                continue;
            }

            depth = c is '(' or '[' or '{' ? depth + 1 : c is ')' or ']' or '}' ? Math.Max(0, depth - 1) : depth;
            if (c is '\n' or '\r' || (depth == 0 && c is ',' or ';' or '|'))
            {
                yield return part.ToString().Trim();
                part.Clear();
                depth = 0;
            }
            else
            {
                part.Append(c);
            }
        }

        yield return part.ToString().Trim();
    }

    private sealed class Entry
    {
        private readonly List<Regex> _patterns = [];
        private readonly NameForm? _tolerant;
        private readonly string? _number;
        private readonly bool _isTelling;

        public Entry(string text)
        {
            if (text.Length < 2)
            {
                return;
            }

            var digits = text.Count(char.IsAsciiDigit);
            var letters = text.Count(char.IsLetter);
            _isTelling = digits >= 4 || text.Contains(' ');
            if (digits >= 6 && digits > letters && text.All(c => char.IsLetterOrDigit(c) || " ./()+-".Contains(c)))
            {
                _number = text;
            }
            else if (text.IndexOfAny(RegexSigns) >= 0)
            {
                Add(text, RegexOptions.IgnoreCase);
            }
            else if (letters >= 8)
            {
                _tolerant = NameForm.Phrase(text);
            }

            // short capitals are a name (OBI, AOK), not the letters of another word
            Add(Literal(text, letters), text.Length <= 3 && text.All(char.IsUpper) ? RegexOptions.None : RegexOptions.IgnoreCase);
        }

        public IEnumerable<(int Start, int End, bool IsTelling)> Find(WordText text)
        {
            var found = false;
            foreach (var pattern in _patterns)
            {
                foreach (var (start, length) in Matches(pattern, text.Text))
                {
                    found = true;
                    yield return (start, start + length, _isTelling || length >= 12);
                }
            }

            if (_number is not null && !found)
            {
                foreach (var hit in MarkText.Find(text.Text, _number)) { yield return (hit.Index, hit.Index + hit.Length, true); }
            }

            if (_tolerant is not null && !found)
            {
                foreach (var hit in text.Find(_tolerant)) { yield return (text.Words[hit.First].Start, text.Words[hit.Last].End, _isTelling); }
            }
        }

        private void Add(string pattern, RegexOptions options)
        {
            try
            {
                _patterns.Add(new Regex(pattern, options | RegexOptions.CultureInvariant, Patience));
            }
            catch (ArgumentException)
            {
                // no valid expression: the entry still counts as it is written
            }
        }

        private static List<(int Start, int Length)> Matches(Regex pattern, string text)
        {
            try
            {
                return pattern.Matches(text).Where(m => m.Length >= 2).Take(50).Select(m => (m.Index, m.Length)).ToList();
            }
            catch (RegexMatchTimeoutException)
            {
                return [];
            }
        }

        /// <summary>The entry as words of its own: umlauts may be spelled out, blanks may be line breaks, a longer word may have an ending ("Stadtwerken").</summary>
        private static string Literal(string text, int letters)
        {
            var pattern = new StringBuilder(@"(?<![\p{L}\p{N}])");
            foreach (var c in Regex.Replace(text, @"\s+", " "))
            {
                pattern.Append(c switch
                {
                    ' ' => @"\s+",
                    'ä' or 'Ä' => "(?:ä|ae|a)",
                    'ö' or 'Ö' => "(?:ö|oe|o)",
                    'ü' or 'Ü' => "(?:ü|ue|u)",
                    'ß' => "(?:ß|ss)",
                    _ => Regex.Escape(c.ToString()),
                });
            }

            return pattern.Append(letters >= 6 && char.IsLetter(text[^1]) ? @"\p{L}{0,2}" : string.Empty).Append(@"(?![\p{L}\p{N}])").ToString();
        }
    }
}
