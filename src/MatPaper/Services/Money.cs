using System.Globalization;
using System.Text.RegularExpressions;

namespace MatPaper.Services;

/// <summary>Amounts as people type and read them: German (1.234,56) and English (1,234.56) notation, with or without a currency sign.</summary>
public static partial class Money
{
    /// <summary>
    /// Reads an amount typed by a person: <c>1.234,56</c>, <c>1234,56</c>, <c>1,234.56</c>, <c>1234.56</c>, <c>-12</c>, <c>12,50 €</c>. The last
    /// separator followed by one or two digits is the decimal separator; a single separator followed by exactly three digits is a thousands
    /// separator (<c>1.234</c> = 1234). Amounts are rounded to cents.
    /// </summary>
    public static bool TryParse(string? input, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        // spaces of every kind (also the no-break and the narrow one) and apostrophes are thousands separators at most
        var text = new string(CurrencySigns().Replace(input, string.Empty).Where(c => !char.IsWhiteSpace(c) && c != '\'').ToArray());
        var negative = false;
        if (text.StartsWith('-') || text.StartsWith('−'))
        {
            negative = true;
            text = text[1..];
        }
        else if (text.EndsWith('-'))
        {
            negative = true;
            text = text[..^1];
        }

        if (text.Length == 0 || !PlainNumber().IsMatch(text))
        {
            return false;
        }

        var lastDot = text.LastIndexOf('.');
        var lastComma = text.LastIndexOf(',');
        var decimalAt = Math.Max(lastDot, lastComma);
        string integer, fraction;
        if (decimalAt < 0)
        {
            integer = text;
            fraction = string.Empty;
        }
        else
        {
            var digitsAfter = text.Length - decimalAt - 1;
            var separator = text[decimalAt];
            var other = separator == '.' ? ',' : '.';
            if (digitsAfter is 1 or 2)
            {
                // 1.234,56 / 1,234.56 / 12,5: the last separator is the decimal one, and it is not used before
                integer = text[..decimalAt];
                fraction = text[(decimalAt + 1)..];
                if (integer.Contains(separator))
                {
                    return false;
                }
            }
            else if (digitsAfter == 3 && !text.Contains(other))
            {
                // 1.234 / 1.234.567 / 1,234: thousands separators only
                integer = text;
                fraction = string.Empty;
            }
            else
            {
                return false;
            }
        }

        // the groups between thousands separators have three digits (the first one up to three)
        var groups = integer.Split('.', ',');
        if (groups.Length > 1 && (groups[0].Length is 0 or > 3 || groups.Skip(1).Any(g => g.Length != 3)))
        {
            return false;
        }

        integer = integer.Replace(".", string.Empty).Replace(",", string.Empty);
        if (integer.Length == 0)
        {
            integer = "0";
        }

        if (!decimal.TryParse(integer + (fraction.Length > 0 ? "." + fraction : string.Empty), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        value = Math.Round(negative ? -parsed : parsed, 2, MidpointRounding.AwayFromZero);
        return true;
    }

    /// <summary>
    /// Fills in the third of gross, net and tax when two are given (gross = net + tax), and checks the three when all are given (a cent
    /// either way is fine). Net alone becomes the gross with no tax known; tax alone is refused. Null when they do not add up.
    /// </summary>
    public static (decimal? Gross, decimal? Net, decimal? Tax)? Complete(decimal? gross, decimal? net, decimal? tax)
    {
        switch (gross, net, tax)
        {
            case (null, null, null):
                return (null, null, null);
            case (decimal g, decimal n, decimal t):
                return Math.Abs(n + t - g) <= 0.01m ? (g, n, t) : null;
            case (null, decimal n, decimal t):
                return (n + t, n, t);
            case (decimal g, decimal n, null):
                return (g, n, g - n);
            case (decimal g, null, decimal t):
                return (g, g - t, t);
            case (decimal g, null, null):
                return (g, null, null);
            case (null, decimal n, null):
                return (n, n, null);
            default:
                return null;
        }
    }

    /// <summary>A three-letter currency code in capitals (<c>EUR</c>), or null when <paramref name="input"/> is none.</summary>
    public static string? NormalizeCurrency(string? input)
    {
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return text switch
        {
            "€" => "EUR",
            "$" => "USD",
            "£" => "GBP",
            _ => text.Length == 3 && text.All(char.IsAsciiLetter) ? text.ToUpperInvariant() : null,
        };
    }

    /// <summary>1.234,56 € in German, € 1,234.56 is not used: the amount, then the currency (the euro as its sign, others as their code).</summary>
    public static string Format(decimal amount, string? currency, CultureInfo culture)
    {
        var number = amount.ToString("N2", culture);
        return string.IsNullOrWhiteSpace(currency) ? number
            : string.Equals(currency, "EUR", StringComparison.OrdinalIgnoreCase) ? number + " €"
            : number + " " + currency.ToUpperInvariant();
    }

    /// <summary>The amount as a form field shows it: 1234,56 (German, no thousands separator, so it reads back the same).</summary>
    public static string ToInput(decimal? amount)
        => amount is decimal v ? v.ToString("0.00", CultureInfo.GetCultureInfo("de-DE")) : string.Empty;

    [GeneratedRegex(@"€|EUR|USD|CHF|GBP|\$|£", RegexOptions.IgnoreCase)]
    private static partial Regex CurrencySigns();

    [GeneratedRegex(@"^[0-9.,]*[0-9][0-9.,]*$")]
    private static partial Regex PlainNumber();
}
