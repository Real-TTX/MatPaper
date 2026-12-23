namespace MatPaper.Services.Recognition;

/// <summary>The labels of a reference block ("Kundennummer", "Unser Zeichen"), and which value belongs to which label when they do not stand side by side.</summary>
internal static class ReferenceBlock
{
    private const int LastLine = 80;

    public static readonly PhraseList<bool> Labels = new(
        ["rechnungsnummer", "rechnungs nr", "rechnungsnr", "rechnung nr", "rechn nr", "rg nr", "re nr", "kundennummer", "kunden nummer", "kunden nr", "kundennr", "kd nr", "vertragsnummer", "vertragskonto", "vertragskontonummer", "vertrags nr", "auftragsnummer", "auftrags nr",
            "bestellnummer", "bestell nr", "belegnummer", "beleg nr", "belegnr", "angebotsnummer", "angebots nr", "lieferscheinnummer", "lieferschein nr", "kassenzeichen", "aktenzeichen", "geschäftszeichen", "buchungszeichen", "steuernummer", "steuer nr", "ihr zeichen",
            "ihre zeichen", "unser zeichen", "unsere zeichen", "zeichen", "ansprechpartner", "ansprechpartnerin", "sachbearbeiter", "bearbeiter", "telefon", "durchwahl", "seite", "mitgliedsnummer", "mitglieds nr", "versicherungsnummer", "versichertennummer",
            "versicherungsschein nr", "versicherungsscheinnummer", "kontonummer", "konto nr", "zählernummer", "buchungskonto", "personalnummer", "schadennummer", "objekt nr", "projektnummer", "ihre ust idnr", "ihre ust id nr", "ust idnr", "ust id nr",
            "invoice number", "invoice no", "customer number", "customer no", "customer id", "account number", "order number", "order no", "reference", "your reference", "our reference", "page", "po number"], true);

    /// <summary>Whether the line is a label and nothing else.</summary>
    public static bool IsLabel(LetterText.Line line)
    {
        if (line.Words.Count is 0 or > 5 || line.Text.Any(char.IsDigit))
        {
            return false;
        }

        // "Kundennummer Rechnungsnummer" is the head of a table
        var known = Labels.At(line.Words, 0)?.Length ?? DateReader.LabelLength(line);
        return known > 0 && (known == line.Words.Count || (known == line.Words.Count - 1 && Labels.At(line.Words, known) is null && DateReader.LabelLength(new LetterText.Line(0, line.Text, [line.Words[known]])) == 0));
    }

    /// <summary>Runs of label lines followed by as many lines that are none, as pairs in both directions.</summary>
    public static IReadOnlyDictionary<int, int> ColumnsIn(IReadOnlyList<LetterText.Line> lines)
    {
        var pairs = new Dictionary<int, int>();
        var end = Math.Min(lines.Count, LastLine);
        for (var first = 0; first < end; first++)
        {
            var count = 0;
            while (first + count < end && IsLabel(lines[first + count])) { count++; }
            if (count == 0)
            {
                continue;
            }

            var labels = lines.Skip(first).Take(count).ToList();
            var values = lines.Skip(first + count).Take(count).ToList();
            // a date below "Kundennummer" means that a line is missing: then nothing is certain
            if (values.Count == count && values.All(v => v.Words.Count is > 0 and <= 8 && !IsLabel(v)) && labels.Zip(values).All(p => DateReader.LabelLength(p.First) > 0 || PrintedDates.In(p.Second.Text).Count == 0))
            {
                for (var i = 0; i < count; i++)
                {
                    pairs[labels[i].Index] = values[i].Index;
                    pairs[values[i].Index] = labels[i].Index;
                }
            }

            first += count - 1;
        }

        return pairs;
    }
}
