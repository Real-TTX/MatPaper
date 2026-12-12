using System.Numerics;
using System.Text.RegularExpressions;

namespace MatPaper.Services;

/// <summary>
/// What a document looks like to the learning of the inbox: the words of its text (and pairs of neighbouring words, which carry the
/// letterhead, the footer and the fixed sentences of a sender) and the identifiers in it that belong to one sender - an IBAN, a
/// VAT id, a tax number, the domain of a web or mail address, a customer or contract number. Amounts, dates and invoice numbers
/// change from letter to letter and are left out: two invoices of the same sender share almost all of the rest.
/// </summary>
public sealed class DocumentFingerprint
{
    /// <summary>Only the start of a long text counts: the letterhead and the first page tell the sender, a call list of twenty pages does not.</summary>
    public const int TextLength = 6000;

    private static readonly Regex Word = new(@"[\p{L}\p{N}]+", RegexOptions.Compiled);
    private static readonly Regex Iban = new(@"\b[A-Z]{2}\d{2}(?:\s?[A-Z0-9]{4}){2,7}(?:\s?[A-Z0-9]{1,3})?\b", RegexOptions.Compiled);
    private static readonly Regex VatId = new(@"\b(?:DE\s?\d{3}\s?\d{3}\s?\d{3}|ATU\s?\d{8})\b", RegexOptions.Compiled);
    private static readonly Regex TaxNumber = new(@"\b\d{2,3}/\d{3,4}/\d{4,5}\b", RegexOptions.Compiled);
    private static readonly Regex Domain = new(@"(?:www\.|@)((?:[a-z0-9-]+\.)*([a-z0-9][a-z0-9-]{1,40})\.(?:de|com|net|org|eu|at|ch|info|io|biz|shop))\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "Kundennummer: 123 456", "Vertragskonto 4711-0815", "Versicherungsschein-Nr. AB12345" - the value after the label.
    private static readonly Regex Reference = new(
        @"\b(?:kunden|vertrags|mitglieds|versicherungs|policen|zähler|zaehler|abonnenten|teilnehmer|customer|account|contract|member)[\s-]*(?:nummer|nr\.?|konto|schein(?:nummer|-nr\.?)?|number|no\.?|id)[ \t]*[:.#]?[ \t]*((?-i:[A-Z0-9]+(?:[ ./-]?\d[A-Z0-9]*)*))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly DocumentFingerprint Empty = new(new HashSet<string>(), new HashSet<string>());

    private DocumentFingerprint(HashSet<string> terms, HashSet<string> keys)
    {
        Terms = terms;
        Keys = keys;
    }

    /// <summary>Single words and pairs of neighbouring words, lower case.</summary>
    public IReadOnlySet<string> Terms { get; }

    /// <summary>Identifiers of the sender, with their kind in front: <c>iban:DE…</c>, <c>vat:DE…</c>, <c>tax:…</c>, <c>web:telekom.de</c>, <c>ref:…</c>.</summary>
    public IReadOnlySet<string> Keys { get; }

    public bool IsEmpty => Terms.Count == 0 && Keys.Count == 0;

    /// <summary>The fingerprint of a text; <paramref name="extraKeys"/> are identifiers known from elsewhere (the seller's VAT id and IBAN of an e-invoice).</summary>
    public static DocumentFingerprint From(string? text, string? sellerVatId = null, string? sellerIban = null)
    {
        var source = text ?? string.Empty;
        if (source.Length > TextLength)
        {
            source = source[..TextLength];
        }

        var terms = new HashSet<string>(StringComparer.Ordinal);
        string? previous = null;
        foreach (Match match in Word.Matches(source.ToLowerInvariant()))
        {
            var word = match.Value;
            if (!IsWord(word))
            {
                // a number between two words breaks the pair: "Rechnung 0815 vom" is no pair "rechnung vom"
                previous = null;
                continue;
            }

            terms.Add(word);

            // pieces of four letters ("#rech", "#echn" …): a word the text recognition got one letter wrong still shares most of them
            if (word.Length >= 5)
            {
                for (var i = 0; i + 4 <= word.Length; i++)
                {
                    terms.Add(string.Concat("#", word.AsSpan(i, 4)));
                }
            }

            if (previous is not null)
            {
                terms.Add(previous + " " + word);
            }

            previous = word;
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        var upper = source.ToUpperInvariant();
        foreach (Match match in Iban.Matches(upper))
        {
            var iban = Compact(match.Value);
            if (IsIban(iban)) { keys.Add("iban:" + iban); }
        }

        foreach (Match match in VatId.Matches(upper)) { keys.Add("vat:" + Compact(match.Value)); }
        foreach (Match match in TaxNumber.Matches(source)) { keys.Add("tax:" + match.Value); }

        foreach (Match match in Domain.Matches(source))
        {
            var host = match.Groups[2].Value.ToLowerInvariant();
            if (!CorrespondentSuggester.IsMailProvider(host))
            {
                // the registered domain only: rechnung.telekom.de and www.telekom.de are the same sender
                var full = match.Groups[1].Value.ToLowerInvariant();
                keys.Add("web:" + host + full[(full.LastIndexOf('.'))..]);
            }
        }

        foreach (Match match in Reference.Matches(source))
        {
            var value = Compact(match.Groups[1].Value.ToUpperInvariant()).Trim('.', '-', '/');
            // a number of at least four digits, not a word that followed the label
            if (value.Length is >= 4 and <= 20 && value.Count(char.IsDigit) >= 4)
            {
                keys.Add("ref:" + value);
            }
        }

        if (!string.IsNullOrWhiteSpace(sellerVatId)) { keys.Add("vat:" + Compact(sellerVatId.ToUpperInvariant())); }
        if (!string.IsNullOrWhiteSpace(sellerIban) && IsIban(Compact(sellerIban.ToUpperInvariant()))) { keys.Add("iban:" + Compact(sellerIban.ToUpperInvariant())); }

        return new DocumentFingerprint(terms, keys);
    }

    /// <summary>A word worth comparing: three letters or more, not a number, an amount or a code that changes from letter to letter.</summary>
    private static bool IsWord(string word)
    {
        if (word.Length is < 3 or > 30) { return false; }
        var digits = 0;
        foreach (var c in word)
        {
            if (char.IsDigit(c)) { digits++; }
        }

        return digits == 0 || (digits * 3 <= word.Length && char.IsLetter(word[0]));
    }

    private static string Compact(string value) => Regex.Replace(value, @"\s+", string.Empty);

    /// <summary>The check digits of an IBAN (ISO 13616, mod 97): OCR noise and other numbers that look like one fail it.</summary>
    internal static bool IsIban(string iban)
    {
        if (iban.Length is < 15 or > 34 || !char.IsLetter(iban[0]) || !char.IsLetter(iban[1])) { return false; }
        var digits = new System.Text.StringBuilder();
        foreach (var c in iban[4..] + iban[..4])
        {
            if (char.IsDigit(c)) { digits.Append(c); }
            else if (c is >= 'A' and <= 'Z') { digits.Append(c - 'A' + 10); }
            else { return false; }
        }

        return BigInteger.Parse(digits.ToString()) % 97 == 1;
    }
}
