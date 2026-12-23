using System.Text.RegularExpressions;

namespace MatPaper.Services.Recognition;

/// <summary>A date as it stands in a line.</summary>
internal readonly record struct PrintedDate(DateTime Date, int Start, int End);

/// <summary>
/// Finds dates in a line: 14.03.2026, 14.3.26, 14. 03. 2026, 14/03/2026, 2026-03-14, 14. März 2026, 14 Mar 2026, March 14, 2026 - also with digits the text
/// recognition read as letters (l4.O3.2026). A month without a day is no date.
/// </summary>
internal static partial class PrintedDates
{
    private static readonly PhraseList<int> Months = new(
        (["januar", "jänner", "jan", "january"], 1),
        (["februar", "feb", "february", "febr"], 2),
        (["märz", "maerz", "mrz", "mär", "march", "mar"], 3),
        (["april", "apr"], 4),
        (["mai", "may"], 5),
        (["juni", "jun", "june"], 6),
        (["juli", "jul", "july", "juii"], 7), // short words are not folded, so the usual misreading stands here itself
        (["august", "aug"], 8),
        (["september", "sept", "sep"], 9),
        (["oktober", "okt", "october", "oct"], 10),
        (["november", "nov"], 11),
        (["dezember", "dez", "december", "dec"], 12));

    /// <summary>The number of a month by its name, German or English, or null.</summary>
    public static int? MonthOf(string word)
        => LetterText.WordsOf(word) is [var only] && Months.At([only], 0) is { } month ? month.Value : null;

    public static IReadOnlyList<PrintedDate> In(string line, bool isAmerican = false)
    {
        // most lines have no date: at least three digits belong to one
        if (line.Count(char.IsAsciiDigit) < 3)
        {
            return [];
        }

        var found = new List<PrintedDate>();
        void Find(Regex pattern, Func<Match, DateTime?> read)
        {
            // what looked like a date and is none ("12 Stück 28") may hide the beginning of a real one
            for (var m = pattern.Match(line); m.Success;)
            {
                var date = found.Any(f => m.Index < f.End && f.Start < m.Index + m.Length) ? null : read(m);
                if (date is { } day)
                {
                    found.Add(new PrintedDate(day, m.Index, m.Index + m.Length));
                }

                m = pattern.Match(line, date is null ? m.Index + 1 : m.Index + m.Length);
            }
        }

        static DateTime? InNumbers(Match m) => ToDate(m.Groups["y"].Value, m.Groups["m"].Value, m.Groups["d"].Value);
        static DateTime? WithName(Match m) => MonthOf(m.Groups["m"].Value) is { } month ? ToDate(m.Groups["y"].Value, month.ToString(), m.Groups["d"].Value) : null;

        Find(YearFirst(), InNumbers);
        Find(DayAndMonthName(), WithName);
        Find(MonthNameAndDay(), WithName);
        Find(Dotted(), InNumbers);
        Find(Dashed(), InNumbers);
        Find(Slashed(), m =>
        {
            var (first, second) = (m.Groups["d"].Value, m.Groups["m"].Value);
            // 03/14/2026 can only be the American way; 03/04/2026 is it when the rest of the letter is American
            var monthFirst = int.TryParse(second, out var s) && int.TryParse(first, out var f) && f <= 12 && (s > 12 || isAmerican);
            return ToDate(m.Groups["y"].Value, monthFirst ? first : second, monthFirst ? second : first);
        });

        found.Sort((a, b) => a.Start.CompareTo(b.Start));
        return found;
    }

    /// <summary>03/04/2026 is 3 April or 4 March, whoever writes it.</summary>
    public static bool IsEitherWay(string date)
        => Slashed().Match(date) is { Success: true } m && int.TryParse(m.Groups["d"].Value, out var first) && int.TryParse(m.Groups["m"].Value, out var second)
            && first <= 12 && second <= 12 && first != second;

    /// <summary>Another date of the letter has a day after the 12th, so it shows which way round its writer has them.</summary>
    public static bool SettlesOrder(string line)
        => Slashed().Matches(line).Any(m => int.TryParse(m.Groups["d"].Value, out var first) && int.TryParse(m.Groups["m"].Value, out var second) && (first > 12) != (second > 12));

    /// <summary>A day and a month without the year ("bis zum 28.03."): the first such day on or after <paramref name="from"/>.</summary>
    public static IReadOnlyList<PrintedDate> WithoutYear(string line, DateTime from)
    {
        var full = In(line);
        var found = new List<PrintedDate>();
        foreach (Match m in DayAndMonth().Matches(line))
        {
            if (full.Any(f => m.Index < f.End && f.Start < m.Index + m.Length))
            {
                continue;
            }

            var date = ToDate(from.Year.ToString(), m.Groups["m"].Value, m.Groups["d"].Value);
            if (date < from.Date)
            {
                date = ToDate((from.Year + 1).ToString(), m.Groups["m"].Value, m.Groups["d"].Value);
            }

            if (date is { } day)
            {
                found.Add(new PrintedDate(day, m.Index, m.Index + m.Length));
            }
        }

        return found;
    }

    private static DateTime? ToDate(string year, string month, string day)
    {
        if (!int.TryParse(LetterText.Digits(year) ?? OnlyLetters(year), out var y) || !int.TryParse(LetterText.Digits(month) ?? OnlyLetters(month), out var m)
            || !int.TryParse(LetterText.Digits(day) ?? OnlyLetters(day), out var d))
        {
            return null;
        }

        if (y < 100)
        {
            y += y < 50 ? 2000 : 1900;
        }

        return y is >= 1900 and < 2100 && m is >= 1 and <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, m) ? new DateTime(y, m, d, 0, 0, 0, DateTimeKind.Utc) : null;
    }

    // "ll" for 11, "O3" for 03: in a part of two characters both may be misread, the patterns ask for a real digit elsewhere.
    private static string? OnlyLetters(string part) => part.Length <= 2 && LetterText.Digits(part + "00") is { } digits ? digits[..^2] : null;

    private const string D = @"[0-9OoQlI|SBZ]";

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?<y>(?:19|20|2O|[l1]9)" + D + @"{2})\s?[-./]\s?(?<m>" + D + @"{2})\s?[-./]\s?(?<d>" + D + @"{2})(?![\p{L}\p{N}])")]
    private static partial Regex YearFirst();

    // 14. März 2026, 14 March 2026, 14th March 2026, 14-Mar-26; "5. Mai 12 Uhr" has no year, and "September 2026" is not the 5th ("S" for 5)
    [GeneratedRegex(@"(?<![\p{N}.,/])(?:(?<d>\d{1,2})(?:st|nd|rd|th)?\s?[.,-]?\s?|(?<!\p{L})(?<d>" + D + @"{1,2})[ .,-]\s?)(?<m>\p{L}{3,10})\s?[.,-]?\s?(?:(?<y>[12lI]" + D + @"{3})|['’]?(?<y>\d{2})(?!\s?(?:Uhr|h\b|Stück|EUR|€|%|[.,:]\d)))(?![\p{L}\p{N}])")]
    private static partial Regex DayAndMonthName();

    [GeneratedRegex(@"(?<!\p{L})(?<m>\p{L}{3,10})\.?\s?(?<d>" + D + @"{1,2})(?:st|nd|rd|th)?\s?,?\s(?<y>20\d{2}|19\d{2})(?![\p{L}\p{N}])")]
    private static partial Regex MonthNameAndDay();

    // Blanks only with a year of four digits: "2. 3. 14" may be anything. One of the dots may have been read as a comma.
    [GeneratedRegex(@"(?<![\p{L}\p{N}]|\d[.,])(?<d>" + D + @"{1,2})(?:\s?\.\s?(?<m>" + D + @"{1,2})\s?[.,]\s?|\s?,\s?(?<m>" + D + @"{1,2})\s?\.\s?)(?<y>[12lI]" + D + @"{3})(?![\p{L}\p{N}])|(?<![\p{L}\p{N}]|\d[.,])(?<d>\d{1,2})\.(?<m>\d{1,2})\.(?<y>\d{2})(?![\p{L}\p{N}]|[.,]\d)")]
    private static partial Regex Dotted();

    [GeneratedRegex(@"(?<![\p{L}\p{N}]|\d-)(?<d>\d{1,2})-(?<m>\d{1,2})-(?<y>\d{4}|\d{2})(?![\p{L}\p{N}]|-\d)")]
    private static partial Regex Dashed();

    [GeneratedRegex(@"(?<![\p{L}\p{N}]|\d/)(?<d>\d{1,2})/(?<m>\d{1,2})/(?<y>\d{4}|\d{2})(?![\p{L}\p{N}]|/\d)")]
    private static partial Regex Slashed();

    [GeneratedRegex(@"(?<![\p{L}\p{N}]|\d[.,])(?<d>\d{1,2})\.\s?(?<m>\d{1,2})\.(?!\s?\d)")]
    private static partial Regex DayAndMonth();
}
