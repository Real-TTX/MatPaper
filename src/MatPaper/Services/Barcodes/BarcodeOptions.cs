using System.Globalization;
using System.Text.RegularExpressions;

namespace MatPaper.Services.Barcodes;

/// <summary>
/// What the barcode features of MatPaper are set to: whether pages are searched for codes at all, the number ranges of the paper originals
/// (an "archive serial number", ASN: <c>ASN00123</c>) and what a separator sheet says. Plain values, so the engine can be used - and tested -
/// without the rest of the app.
/// </summary>
public sealed record BarcodeOptions
{
    /// <summary>Look for codes on incoming PDFs and images.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>The number ranges of the paper originals; the first one is the default.</summary>
    public IReadOnlyList<ArchiveNumberRange> Ranges { get; init; } = [new(ArchiveNumberRange.DefaultPrefix)];

    /// <summary>A page with the separator code starts a new document: the scan of a whole stack is split there.</summary>
    public bool SplitAtSeparators { get; init; } = true;

    /// <summary>What the code on a separator sheet says (the value Paperless uses is the default).</summary>
    public string SeparatorText { get; init; } = "PATCHT";

    /// <summary>Also read small labels at a higher resolution (slower).</summary>
    public bool HighResolution { get; init; }

    /// <summary>At most this many pages of a PDF are searched for separators.</summary>
    public int MaxPages { get; init; } = 250;

    /// <summary>The number is looked for on this many pages from the start (the label is on the first sheet).</summary>
    public int AsnPages { get; init; } = 1;

    /// <summary>The range a number belongs to when nobody says otherwise.</summary>
    public ArchiveNumberRange DefaultRange => Ranges.Count > 0 ? Ranges[0] : new ArchiveNumberRange(ArchiveNumberRange.DefaultPrefix);

    /// <summary>The range with these letters (in any case), or null when there is none.</summary>
    public ArchiveNumberRange? FindRange(string? prefix)
        => string.IsNullOrWhiteSpace(prefix) ? null : Ranges.FirstOrDefault(r => string.Equals(r.Prefix, prefix.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The range that writes a number with these letters: the default one without letters, one with the usual digits for letters no range has.</summary>
    public ArchiveNumberRange RangeOf(string? prefix)
        => string.IsNullOrWhiteSpace(prefix) ? DefaultRange : FindRange(prefix) ?? new ArchiveNumberRange(prefix.Trim());

    /// <summary>The text of a code for a number: the letters of its range and the number with leading zeros (<c>ASN00123</c>).</summary>
    public string AsnText(string? prefix, long number) => RangeOf(prefix).Code(number);

    /// <summary>A number as a person reads it on a label (<c>ASN 00123</c>).</summary>
    public string AsnReadable(string? prefix, long number) => RangeOf(prefix).Readable(number);

    /// <summary>A number where the range goes without saying as long as there is only one: <c>17</c>, and <c>RE 00017</c> as soon as there are several.</summary>
    public string AsnShort(string? prefix, long number)
        => Ranges.Count > 1 ? AsnReadable(prefix, number) : number.ToString(CultureInfo.InvariantCulture);

    /// <summary>The number in the text of a code (<c>ASN00123</c>, <c>asn 123</c> ...), or null when it is the code of no range.</summary>
    public ArchiveNumber? ParseAsn(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var match = Regex.Match(code, "^\\s*([A-Za-z]+)[\\s\\-_:]*(\\d{1,12})\\s*$", RegexOptions.CultureInvariant);
        return match.Success && FindRange(match.Groups[1].Value) is { } range && long.TryParse(match.Groups[2].Value, out var number) && number > 0
            ? new ArchiveNumber(range.Prefix, number)
            : null;
    }

    /// <summary>
    /// The number in something that was typed or scanned to FIND a document (not read from a file that is added): a label as
    /// <see cref="ParseAsn"/> reads it, else a bare number (a label of another kind that only says 17 or 00017), else a label with the letters
    /// of the default (ASN) when no range has them anymore - the last two are looked for in every range.
    /// </summary>
    public ArchiveNumberSearch? ParseAsnLoosely(string? code)
    {
        if (ParseAsn(code) is { } known)
        {
            return new ArchiveNumberSearch(known.Prefix, known.Number);
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        var match = Regex.Match(code, "^\\s*(?:ASN[\\s\\-_:]*)?(\\d{1,12})\\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success && long.TryParse(match.Groups[1].Value, out var loose) && loose > 0 ? new ArchiveNumberSearch(null, loose) : null;
    }

    public bool IsSeparator(string? code)
        => !string.IsNullOrWhiteSpace(SeparatorText) && string.Equals(code?.Trim(), SeparatorText.Trim(), StringComparison.OrdinalIgnoreCase);
}
