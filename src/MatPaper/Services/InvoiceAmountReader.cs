using System.Globalization;
using System.Text.RegularExpressions;

namespace MatPaper.Services;

/// <summary>What <see cref="InvoiceAmountReader"/> found in a text: the total, and net and tax when they add up to it.</summary>
public sealed record AmountGuess(decimal Gross, decimal? Net, decimal? Tax, string? Currency);

/// <summary>
/// Finds the total of an invoice or a quote in its recognised text (for documents without structured e-invoice data): the amount on the
/// line of a word such as "Gesamtbetrag", "Rechnungsbetrag", "zu zahlen" or "Total", the stronger words first, the last one of a kind wins
/// (a total stands below the positions). Net and tax are only kept when net + tax = total; a total alone is fine. Only amounts with two
/// decimals count, so dates, quantities and percentages are not taken for money. It is a suggestion: the document waits in the inbox, where
/// the person confirms or corrects it.
/// </summary>
public static partial class InvoiceAmountReader
{
    // The words of a total, strongest first: each tier is looked at only when the ones before found nothing.
    private static readonly string[][] GrossTiers =
    [
        ["zu zahlender betrag", "zu zahlen", "zahlbetrag", "rechnungsbetrag", "gesamtbetrag", "endbetrag", "amount due", "total due", "grand total", "total amount", "gutschriftsbetrag", "angebotssumme"],
        ["gesamtsumme", "summe brutto", "bruttobetrag", "brutto gesamt", "gesamt brutto", "gesamtpreis", "rechnungssumme", "total eur", "total"],
        ["brutto", "summe", "gesamt"],
    ];

    private static readonly string[] NetWords = ["nettobetrag", "summe netto", "netto gesamt", "gesamt netto", "nettosumme", "zwischensumme", "subtotal", "net amount", "netto"];

    private static readonly string[] TaxWords = ["umsatzsteuer", "mehrwertsteuer", "mwst", "ust", "vat", "steuerbetrag", "tax"];

    // Words that make a line something else: a sum of positions per page, a running balance, a discount.
    private static readonly string[] NotATotal = ["übertrag", "uebertrag", "zwischensumme", "skonto", "rabatt", "anzahlung", "bereits bezahlt", "stück", "menge", "seite"];

    /// <summary>The total found in <paramref name="text"/>, or null when no line names one.</summary>
    public static AmountGuess? Read(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var lines = text.Replace("\r", string.Empty).Split('\n').Select(l => l.Trim()).ToArray();

        (decimal Value, string? Currency)? gross = null;
        foreach (var tier in GrossTiers)
        {
            gross = LastAmountAfter(lines, tier, skipNotATotal: true);
            if (gross is not null)
            {
                break;
            }
        }

        var net = LastAmountAfter(lines, NetWords, skipNotATotal: false);
        var tax = LastAmountAfter(lines, TaxWords, skipNotATotal: true);

        if (gross is null)
        {
            // no word for the total, but net and tax: their sum is the total
            if (net is { } n && tax is { } t && n.Value > 0 && t.Value >= 0 && t.Value < n.Value)
            {
                return new AmountGuess(n.Value + t.Value, n.Value, t.Value, n.Currency ?? t.Currency ?? DocumentCurrency(text));
            }

            return null;
        }

        var total = gross.Value;
        var currency = total.Currency ?? DocumentCurrency(text);
        if (net is { } netAmount && tax is { } taxAmount && Math.Abs(netAmount.Value + taxAmount.Value - total.Value) <= 0.02m)
        {
            return new AmountGuess(total.Value, netAmount.Value, taxAmount.Value, currency);
        }

        if (net is { } onlyNet && onlyNet.Value == total.Value)
        {
            // no tax (small business, abroad): net is the total
            return new AmountGuess(total.Value, onlyNet.Value, 0m, currency);
        }

        return new AmountGuess(total.Value, null, null, currency);
    }

    /// <summary>The amount on the last line that holds one of <paramref name="words"/> (or on the line after it, when the amount stands below).</summary>
    private static (decimal Value, string? Currency)? LastAmountAfter(string[] lines, string[] words, bool skipNotATotal)
    {
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var lower = lines[i].ToLower(CultureInfo.GetCultureInfo("de-DE"));
            var at = FirstWord(lower, words);
            if (at < 0 || (skipNotATotal && NotATotal.Any(lower.Contains) && !words.Any(w => NotATotal.Contains(w))))
            {
                continue;
            }

            var found = LastAmount(lines[i][at..]) ?? (i + 1 < lines.Length && LastAmount(lines[i + 1]) is { } below && !HasLetters(lines[i + 1]) ? below : null);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>Where the first of <paramref name="words"/> stands in the line as a word of its own (so "ust" is not found in "August"), or -1.</summary>
    private static int FirstWord(string lower, string[] words)
    {
        foreach (var word in words)
        {
            var from = 0;
            while (from < lower.Length)
            {
                var at = lower.IndexOf(word, from, StringComparison.Ordinal);
                if (at < 0)
                {
                    break;
                }

                var before = at == 0 || !char.IsLetter(lower[at - 1]);
                var end = at + word.Length;
                var after = end >= lower.Length || !char.IsLetter(lower[end]);
                if (before && after)
                {
                    return at;
                }

                from = at + 1;
            }
        }

        return -1;
    }

    private static (decimal Value, string? Currency)? LastAmount(string line)
    {
        (decimal, string?)? last = null;
        foreach (Match m in AmountPattern().Matches(line))
        {
            // 19,00 % is a rate, not money
            var rest = line[(m.Index + m.Length)..].TrimStart();
            if (rest.StartsWith('%'))
            {
                continue;
            }

            if (Money.TryParse(m.Groups["number"].Value, out var value))
            {
                var sign = m.Groups["sign"].Value;
                var currency = Money.NormalizeCurrency(m.Groups["before"].Value) ?? Money.NormalizeCurrency(m.Groups["after"].Value);
                last = (sign is "-" or "−" ? -Math.Abs(value) : value, currency);
            }
        }

        return last;
    }

    private static bool HasLetters(string line) => line.Any(c => char.IsLetter(c) && c is not ('E' or 'U' or 'R' or 'e' or 'u' or 'r'));

    /// <summary>The currency of the whole text: the euro when its sign or code appears, else the first other code, else none.</summary>
    private static string? DocumentCurrency(string text)
    {
        if (text.Contains('€') || EuroCode().IsMatch(text))
        {
            return "EUR";
        }

        var other = OtherCode().Match(text);
        return other.Success ? other.Value.ToUpperInvariant() : text.Contains('$') ? "USD" : text.Contains('£') ? "GBP" : null;
    }

    // An amount with two decimals, German or English, optionally with a sign and a currency before or after it. Not a part of a longer
    // number: a date (15.12.2026) holds no amount.
    [GeneratedRegex(@"(?<before>€|EUR|USD|CHF|GBP|\$|£)?\s?(?<sign>[-−])?\s?(?<![\d.,])(?<number>\d{1,3}(?:[.,'  ]\d{3})+[,.]\d{2}|\d+[,.]\d{2})(?![.,]?\d)\s?(?<after>€|EUR|USD|CHF|GBP|\$|£)?", RegexOptions.IgnoreCase)]
    private static partial Regex AmountPattern();

    [GeneratedRegex(@"\bEUR\b")]
    private static partial Regex EuroCode();

    [GeneratedRegex(@"\b(CHF|USD|GBP)\b")]
    private static partial Regex OtherCode();
}
