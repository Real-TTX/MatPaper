using System.Text;

namespace MatPaper.Services;

/// <summary>
/// Makes the text of a file one that can be kept and searched: without what PostgreSQL refuses (NUL, half a surrogate pair), with letters as people type them
/// ("ﬁ" is "fi", "u" and its dots on their own are "ü") and not longer than the full-text search can take. And tells text from what a broken font leaves.
/// </summary>
public static class TextCleaner
{
    /// <summary>The search index of one document ends at 1 MB; this many characters stay below it whatever they are (some 150 dense pages).</summary>
    public const int MaxLength = 400_000;

    private static readonly string[] Ligatures = ["ff", "fi", "fl", "ffi", "ffl", "st", "st"]; // U+FB00 to U+FB06

    public static string Clean(string? text, int maxLength = MaxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = new StringBuilder(Math.Min(text.Length, maxLength));
        for (var i = 0; i < text.Length && result.Length < maxLength; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '\n' or '\r' or '\t':
                    result.Append(c);
                    break;
                case '\f' or '\v' or '\u2028' or '\u2029' or '\u0085':
                    result.Append('\n');
                    break;
                case '\u00a0' or '\u2007' or '\u202f':
                    result.Append(' ');
                    break;
                case '\u00ad': // drawn on the page, so it is a hyphen that can be seen
                    result.Append('-');
                    break;
                case '\u200b' or '\u200c' or '\u200d' or '\u2060' or '\ufeff':
                    break;
                case >= '\ufb00' and <= '\ufb06':
                    result.Append(Ligatures[c - '\ufb00']);
                    break;
                default:
                    if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        result.Append(c).Append(text[++i]);
                    }
                    else if (!char.IsSurrogate(c) && !char.IsControl(c) && c < '\ufffe')
                    {
                        result.Append(c);
                    }

                    break;
            }
        }

        return result.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>How many letters and digits the text has: what there is to read, without spaces, lines and dots.</summary>
    public static int Count(string text) => text.Count(char.IsLetterOrDigit);

    /// <summary>
    /// Whether the text layer of a page is nothing a person could read: the font of the file does not say which letters its shapes are, so they come out as
    /// signs of no alphabet or as other letters ("5HFKQXQJ" for "Rechnung"). The page looks fine, so reading its picture helps.
    /// </summary>
    public static bool IsGarbage(string text)
    {
        int visible = 0, strange = 0, latin = 0, vowels = 0, rare = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                continue;
            }

            visible++;
            if (char.IsControl(c) || c is '\ufffd' or (>= '\ue000' and <= '\uf8ff'))
            {
                strange++;
            }
            else if (char.IsLetter(c) && c < '\u0250')
            {
                latin++;
                if ("aeiouyäöüàáâãåæèéêëìíîïòóôõøœùúûAEIOUYÄÖÜÀÁÂÃÅÆÈÉÊËÌÍÎÏÒÓÔÕØŒÙÚÛ".Contains(c)) { vowels++; }
                if ("jqvwxyJQVWXY".Contains(c)) { rare++; }
            }
        }

        // More than a third of the letters of German and English are vowels, and j, q, v, w, x and y together make some five in a hundred. Letters shifted by a
        // broken font turn that round: the usual shift makes n a Q, s a V, t a W and u an X, a third of the text.
        return strange * 5 > visible || (latin >= 50 && (vowels * 100 < latin * 14 || rare * 100 > latin * 28));
    }
}
