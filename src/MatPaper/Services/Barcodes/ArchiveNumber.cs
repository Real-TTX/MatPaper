namespace MatPaper.Services.Barcodes;

/// <summary>
/// The number of a paper original with the letters of its number range: <c>RE</c> and 17 is the sticker <c>RE00017</c>. Every range counts for
/// itself, so ASN 17 and RE 17 are two papers.
/// </summary>
public readonly record struct ArchiveNumber(string Prefix, long Number)
{
    /// <summary>For a log; on a screen a number is written as its label says it (<see cref="BarcodeOptions.AsnReadable"/>).</summary>
    public override string ToString() => $"{Prefix} {Number}";
}

/// <summary>A number somebody looks for. Without letters (a bare 17 was typed or scanned) it is meant in any range.</summary>
public readonly record struct ArchiveNumberSearch(string? Prefix, long Number);

/// <summary>
/// A number range of the paper originals: the letters in front of its numbers (they tell the ranges apart, on the sticker as well as in the
/// database), what it is for, and how many digits a number gets.
/// </summary>
public sealed record ArchiveNumberRange(string Prefix, string Name = "", int Digits = ArchiveNumberRange.DefaultDigits)
{
    public const string DefaultPrefix = "ASN";
    public const int DefaultDigits = 5;
    public const int MaxDigits = 12;

    /// <summary>At most this many letters (the column of the document holds no more).</summary>
    public const int MaxPrefixLength = 8;

    /// <summary>The highest number a label can have.</summary>
    public const long MaxNumber = 999_999_999_999;

    /// <summary>Whether the letters can be the letters of a range: 1 to 8 plain letters – a digit would run into the number behind it.</summary>
    public static bool IsValidPrefix(string? prefix)
        => prefix is { Length: >= 1 and <= MaxPrefixLength } && prefix.All(char.IsAsciiLetter);

    /// <summary>The range as a list shows it: <c>RE – Invoices</c>, just the letters without a name.</summary>
    public string Label => Name.Length == 0 ? Prefix : $"{Prefix} – {Name}";

    /// <summary>The text of a code: the letters and the number with leading zeros (<c>RE00017</c>).</summary>
    public string Code(long number) => Prefix + Padded(number);

    /// <summary>The number as a person reads it on a label (<c>RE 00017</c>).</summary>
    public string Readable(long number) => Prefix + " " + Padded(number);

    private string Padded(long number) => number.ToString().PadLeft(Math.Clamp(Digits, 1, MaxDigits), '0');
}
