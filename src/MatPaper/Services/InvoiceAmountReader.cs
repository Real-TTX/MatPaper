using System.Globalization;
using System.Text.RegularExpressions;
using MatPaper.Services.Recognition;

namespace MatPaper.Services;

/// <summary>What <see cref="InvoiceAmountReader"/> found in a text: the total, and net and tax when they add up to it.</summary>
public sealed record AmountGuess(decimal Gross, decimal? Net, decimal? Tax, string? Currency)
{
    /// <summary>The words it was read from ("Rechnungsbetrag 119,00 €").</summary>
    public string? Text { get; init; }

    /// <summary>Worth a second look: only a weak word stands next to it ("Summe"), or another amount is as likely.</summary>
    public bool Unsure { get; init; }
}

/// <summary>
/// Finds the total of an invoice or a quote in its recognised text (for documents without structured e-invoice data). Every amount next to a word such as
/// "Rechnungsbetrag", "Gesamtsumme" or "Total due" is weighed: by the word, by what else stands between them ("Summe Arbeitszeit"), by whether net and tax add up
/// to it, whether it is there more than once, and where it stands. Net and tax are only kept when they fit the total; a total alone is fine. Dates, rates, hours
/// and prices per unit are not money. It is a suggestion: the document waits in the inbox, where the person confirms or corrects it.
/// </summary>
public static partial class InvoiceAmountReader
{
    private enum What
    {
        /// <summary>A word that only looks like one of the others: "USt-IdNr.".</summary>
        Nothing,
        Gross, Net, Tax,

        /// <summary>Something else that has an amount: a discount, a deposit, the change.</summary>
        Other,

        /// <summary>The same, wherever it stands in the line: "Zahlbetrag bei 2 % Skonto", "zu zahlen in Raten zu je".</summary>
        AlwaysOther,
    }

    private readonly record struct Label(What What, int Weight, int Line, int Start, int End);

    /// <summary>An amount; one that lost a digit ("318,4 €") only keeps its place in a table.</summary>
    private readonly record struct Amount(decimal Value, string? Currency, int Line, int Start, int End, bool HasDecimals, bool IsDamaged)
    {
        /// <summary>14367, not 14.367, 14367,- or 14367,00.</summary>
        public bool IsBare { get; init; }
    }

    private sealed record Total(Amount Amount, int Score, int Weight, string Text)
    {
        /// <summary>No word says so: net and tax add up to it.</summary>
        public bool IsUnnamed { get; init; }
    }

    private const int MaxLength = 200_000, Enough = 50, Strong = 80, Lead = 5, Weak = 54;

    /// <summary>Net, tax and total of one invoice stand at most this many lines apart, also when the file was drawn column by column.</summary>
    private const int Near = 15;

    private static readonly PhraseList<(What What, int Weight)> Labels = new(
        (["gesamtforderung", "offener gesamtbetrag"], (What.Gross, 125)), // with the fees of a reminder, below the invoice it is about
        (["rechnungsbetrag", "rechnungsendbetrag", "rechnungsgesamtbetrag", "rechnungssumme", "rechnungstotal", "gesamtrechnungsbetrag", "gutschriftsbetrag", "gutschriftbetrag", "invoice total", "invoice amount", "total invoice amount"], (What.Gross, 110)),
        (["gesamtbetrag", "gesamt betrag", "endbetrag", "zu zahlender betrag", "zu zahlender gesamtbetrag", "angebotssumme", "auftragssumme", "forderungsbetrag", "total amount", "grand total", "total due", "total incl vat", "total inc vat",
            "total including vat", "total incl tax", "gesamtbetrag brutto", "betrag brutto", "gesamtendbetrag", "gesamtbruttobetrag", "reisepreis", "gesamtreisepreis"], (What.Gross, 100)),
        (["zahlbetrag", "zahlungsbetrag", "zu zahlen", "zu überweisen", "noch zu zahlen", "offener betrag", "offenen betrag", "amount due", "amount payable", "balance due"], (What.Gross, 95)),
        (["gesamtsumme", "endsumme", "summe brutto", "bruttobetrag", "bruttosumme", "bruttowert", "summe bruttowert", "brutto gesamt", "gesamt brutto", "gesamtpreis", "gesamt eur", "summe eur", "total eur", "total", "order total", "gesamt inkl", "summe inkl"], (What.Gross, Strong)),
        (["brutto", "summe", "gesamt", "sum"], (What.Gross, 62)),
        (["betrag von", "betrag in höhe von", "betrag über", "betrag", "berechnen wir", "berechne ich ihnen", "beitrag", "in höhe von", "amount of", "amount"], (What.Gross, Weak)),
        (["nettobetrag", "netto betrag", "summe netto", "netto summe", "netto gesamt", "gesamt netto", "nettosumme", "nettowert", "gesamtbetrag netto", "gesamtsumme netto", "rechnungsbetrag netto", "zwischensumme", "zwischensumme netto", "warenwert", "warenwert netto",
            "summe ohne mwst", "subtotal", "sub total", "net amount", "net total", "total net", "total excl vat", "total excluding vat", "total ex vat", "total before tax", "netto", "net"], (What.Net, 0)),
        (["umsatzsteuer", "umsatzsteuerbetrag", "mehrwertsteuer", "mehrwertsteuerbetrag", "mwst", "mwsf", "mwst betrag", "ust", "ust betrag", "steuerbetrag", "steuer", "vat", "vat amount", "sales tax", "tax"], (What.Tax, 0)),
        (["ust idnr", "ust id", "ust id nr", "ust ident nr", "vat id", "vat no", "vat number", "vat reg", "vat registration", "tax id", "tax no", "tax number", "tax invoice", "mwst satz", "ust satz", "vat rate", "steuersatz", "steuer nr", "steuer nummer", "steuer id", "steuer id nr", "umsatzsteuer id", "umsatzsteuer identifikationsnummer",
            "gesamt seiten", "summe seiten", "net 30", "net 14", "ohne ust", "ohne mwst", "ohne umsatzsteuer", "ohne mehrwertsteuer"], (What.Nothing, 0)),
        (["übertrag", "uebertrag", "rabatt", "nachlass", "anzahlung", "anzahlungen", "bereits bezahlt", "bereits gezahlt", "geleistete zahlungen", "geleistete abschläge", "geleistete abschlagszahlungen", "abschlagszahlungen", "gegeben", "gegeben bar", "rückgeld",
            "wechselgeld", "gutschein", "einzelpreis", "versandkosten", "versand", "mahngebühr", "mahngebühren", "seitensumme", "summe seite", "kaution", "trinkgeld", "sie sparen", "ersparnis", "alter saldo", "vormonat", "guthaben", "amount paid", "paid", "discount",
            "shipping", "deposit", "change", "tip", "credit", "you save", "kontostand", "saldo", "versicherungssumme", "selbstbeteiligung", "restzahlung"], (What.Other, 0)),
        (["skonto", "rate", "raten", "teilbetrag", "teilbeträge", "teilbeträgen", "monatlich", "monatliche", "je", "pro monat", "per month", "instalment", "instalments", "installments"], (What.AlwaysOther, 0)));

    // Words between the label and the amount that do not make it the sum of something else ("Summe Arbeitszeit").
    private static readonly HashSet<string> Harmless = LetterText.Folded(
        "inkl", "incl", "inc", "including", "einschl", "einschließlich", "mwst", "ust", "vat", "tax", "eur", "euro", "usd", "chf", "gbp", "brutto", "in", "der", "die", "den", "das", "dieser", "diese", "ihrer", "ihre", "rechnung", "zu", "zahlen", "von", "beträgt", "lautet",
        "fällig", "am", "zum", "bis", "höhe", "wird", "ist", "nach", "abzug", "rabatt", "versand", "aller", "und", "the", "is", "of", "for", "to", "pay", "due", "now", "gesetzl", "gesetzlicher", "gesetzliche", "mehrwertsteuer", "umsatzsteuer", "gesamt", "summe", "betrag", "total", "sofort", "ohne",
        "schlussrechnung", "abschlagsrechnung", "angebot", "auftrag", "leistungen", "positionen", "s", "d", "noch", "offen", "jetzt", "items", "item", "artikel");

    private static readonly HashSet<string> Including = LetterText.Folded("inkl", "inki", "inl", "ink", "lnkl", "incl", "inc", "including", "einschl", "einschließlich", "enthalten", "enthält", "darin");

    // Germany (also 2020), Austria, Switzerland, the 20 % of most English invoices, and the 21 % of Spain, the Netherlands and Belgium
    private static readonly decimal[] Rates = [19m, 7m, 16m, 5m, 20m, 10m, 8.1m, 21m];

    /// <summary>The total found in <paramref name="text"/>, or null when no line names one.</summary>
    public static AmountGuess? Read(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = Apart(text.Length > MaxLength ? text[..MaxLength] : text);
        var letter = new LetterText(text, MaxLength);
        var amounts = letter.Lines.Select(AmountsIn).ToArray();
        var labels = letter.Lines.Select(LabelsIn).ToArray();
        var totals = new List<Total>();
        var nets = new List<Amount>();
        var taxes = new List<Amount>();

        void Take(What what, int weight, Amount amount, LetterText.Line labelled, Label label, int penalty)
        {
            switch (amount.IsDamaged ? What.Nothing : what)
            {
                case What.Gross:
                    var text = labelled.Index == amount.Line ? labelled.Text[label.Start..Math.Max(label.End, amount.End)] : labelled.Text[label.Start..label.End] + " " + letter.Lines[amount.Line].Text[amount.Start..amount.End];
                    totals.Add(new Total(amount, weight - penalty, weight, LetterText.Shorten(text, 60)));
                    break;
                case What.Net:
                    nets.Add(amount);
                    break;
                case What.Tax:
                    taxes.Add(amount);
                    break;
            }
        }

        for (var i = 0; i < letter.Lines.Count; i++)
        {
            if (amounts[i].Count > 0 && labels[i].Count > 0)
            {
                ReadLine(letter.Lines[i], amounts[i], labels[i], Take);
            }
            else if (amounts[i].Count > 0 && IsOnlyAmounts(letter.Lines[i], amounts[i]) && i > 0)
            {
                i = ReadColumns(letter, amounts, labels, i, Take);
            }
            else if (amounts[i].Count == 1 && i > 0 && amounts[i - 1].Count == 0 && labels[i - 1] is [.., { What: What.Gross, Weight: Weak } column] && column.End >= letter.Lines[i - 1].Text.Length - 1
                     && (i + 1 == letter.Lines.Count || amounts[i + 1].Count == 0 || labels[i + 1].Count > 0))
            {
                Take(What.Gross, Weak, amounts[i][0], letter.Lines[i - 1], column, 0); // a table of one row, the amount in its last column
            }
        }

        return Decide(letter, text, amounts, labels, totals, nets, taxes) ?? FromColumn(letter, text, amounts, labels);
    }

    /// <summary>
    /// A PDF file drawn column by column loses the space between an amount and what stands next to it: "238,00Endsumme", "35.70 EURTOTAL", "5,955,95" (the same
    /// amount twice). Without the space neither the amount nor its word would be seen, and another amount taken for the total.
    /// </summary>
    private static string Apart(string text) => GluedCurrency().Replace(GluedWord().Replace(GluedTwice().Replace(text, "$1 "), "$0 "), "$0 ");

    // ----- which word belongs to which amount -----------------------------------------------------------

    private delegate void Taker(What what, int weight, Amount amount, LetterText.Line labelled, Label label, int penalty);

    private static void ReadLine(LetterText.Line line, List<Amount> amounts, List<Label> labels, Taker take)
    {
        // "100,00 € netto   19,00 € MwSt   119,00 € brutto"
        var namesFollow = labels[0].Start > amounts[0].Start && labels[^1].Start > amounts[^1].Start;
        Label? current = null;
        var series = new List<Amount>();
        void Close()
        {
            if (current is { } label && series.Count > 0)
            {
                TakeSeries(line, label, series, take);
            }

            series.Clear();
        }

        var from = 0;
        for (var i = 0; i < amounts.Count; i++)
        {
            var amount = amounts[i];
            var next = i + 1 < amounts.Count ? amounts[i + 1].Start : line.Text.Length;
            var behind = labels.Where(l => l.Start >= amount.End && l.Start < next).ToList();
            if (namesFollow)
            {
                if (Together(line, behind) is { } name)
                {
                    take(name.What, name.Weight, amount, line, name with { Start = amount.Start }, 0);
                }

                continue;
            }

            var before = labels.Where(l => l.Start >= from && l.End <= amount.Start).ToList();
            from = amount.End;

            // "(inkl. 19,00 € MwSt)", "Gesamtbetrag 100,00 € netto": the word follows, and no amount comes after it
            if (behind.Count > 0 && i == amounts.Count - 1 && behind[0].What is What.Tax or What.Net && LetterText.WordsOf(line.Text[amount.End..behind[0].Start]).Count(w => !w.IsNumber) <= 1
                && (behind[0].What == What.Tax ? before.Count == 0 && (i > 0 || current is null) || IsIncluded(line, amount) : before.All(b => b.What == What.Gross)))
            {
                if (!(behind[0].What == What.Tax && IsRateBehind(line, amount, behind[0])))
                {
                    Close();
                    take(behind[0].What, 0, amount, line, behind[0], 0);
                    continue;
                }
            }

            if (Together(line, before) is { } label)
            {
                Close();
                current = label;
            }

            series.Add(amount);
        }

        Close();
    }

    // "Gesamtsumme 119,00 € inkl. 19 % MwSt": the tax word belongs to the rate, not to the amount
    private static bool IsRateBehind(LetterText.Line line, Amount amount, Label tax)
        => line.Text[amount.End..tax.Start].Any(char.IsDigit) && !IsIncluded(line, amount) || LetterText.WordsOf(line.Text[amount.End..tax.Start]).Any(w => Including.Contains(w.Fold));

    private static bool IsIncluded(LetterText.Line line, Amount amount)
        => LetterText.WordsOf(line.Text[..amount.Start]) is [.., var last] && (Including.Contains(last.Fold) || last.Fold is "eur" or "davon" or "ist" or "sind");

    /// <summary>What the words before an amount say together: "Gesamtbetrag netto" is net, "Gesamtbetrag inkl. MwSt" a total, "Rabatt gesamt" neither.</summary>
    private static Label? Together(LetterText.Line line, List<Label> labels)
    {
        labels = labels.Where(l => l.What != What.Nothing).ToList();
        if (labels.Count == 0)
        {
            return null;
        }

        if (labels.FirstOrDefault(l => l.What == What.AlwaysOther) is { What: What.AlwaysOther } other)
        {
            return other;
        }

        if (labels[0].What == What.Other)
        {
            return labels[0];
        }

        var last = labels[^1];
        if (last.What == What.Tax && labels.Count > 1 && LetterText.WordsOf(line.Text[labels[^2].Start..last.Start]).Any(w => Including.Contains(w.Fold)))
        {
            labels = labels.Take(labels.Count - 1).ToList(); // "Gesamtbetrag inkl. 19 % MwSt"
            last = labels[^1];
        }

        if (last.What == What.Tax && labels.Count > 1 && labels[^2].What == What.Net && AtRate().IsMatch(line.Text[labels[^2].End..last.Start]))
        {
            return labels[^2]; // "Summe netto 7 % MwSt", "Netto (MwSt. 19 %)": the net that is taxed at this rate
        }

        if (last.What == What.Tax)
        {
            return last;
        }

        if (labels.FirstOrDefault(l => l.What == What.Net) is { What: What.Net } net)
        {
            return net;
        }

        var totals = labels.Where(l => l.What == What.Gross).ToList();
        return totals.Count == 0 ? last : totals.MaxBy(l => l.Weight) with { End = totals.Max(l => l.End) };
    }

    /// <summary>
    /// One word and the amounts behind it: "Gesamt 100,00 19,00 119,00" is net, tax and total (also the other way round), "MwSt 19 % auf 100,00 19,00" the net and
    /// its tax.
    /// </summary>
    private static void TakeSeries(LetterText.Line line, Label label, List<Amount> series, Taker take)
    {
        var last = series[^1];
        if (series.Count >= 3 && label.What is What.Gross or What.Tax or What.Net && series.Count >= 3 && Fits(last.Value, series[^3].Value, series[^2].Value))
        {
            take(What.Net, 0, series[^3], line, label, 0);
            take(What.Tax, 0, series[^2], line, label, 0);
            take(What.Gross, Math.Max(label.Weight, 62), last, line, label, 0);
            return;
        }

        // "Summe 119,00 100,00 19,00" below "Brutto Netto MwSt"
        if (series.Count >= 3 && label.What == What.Gross && series[^3].Value > series[^2].Value && Fits(series[^3].Value, series[^2].Value, last.Value))
        {
            var (net, tax) = series[^2].Value > last.Value ? (series[^2], last) : (last, series[^2]);
            take(What.Net, 0, net, line, label, 0);
            take(What.Tax, 0, tax, line, label, 0);
            take(What.Gross, Math.Max(label.Weight, 62), series[^3], line, label, 0);
            return;
        }

        // "MwSt 19 % 14,9 2,84 17,80": a value of the row is damaged, so nothing says which one is the tax
        if (label.What == What.Tax && (series.Count >= 3 || (series.Count == 2 && series.Any(s => s.IsDamaged))))
        {
            return;
        }

        // "Rechnungsbetrag 235,99 44,84": net and tax of a table whose last column got lost
        if (series.Count == 2 && label.What is What.Gross or What.Tax or What.Net && IsTaxOf(series[0].Value, last.Value))
        {
            take(What.Net, 0, series[0], line, label, 0);
            take(What.Tax, 0, last, line, label, 0);
            return;
        }

        var penalty = label.What == What.Gross ? Math.Min(3, StrangeWords(line, label, series[0])) * 14 : 0;
        // "Gesamtbetrag 59,90 € ... 12,00 €": without a word of its own a second amount far behind belongs to something else
        var amount = series.Count > 1 && label.What == What.Gross && LetterText.WordsOf(line.Text[series[0].End..last.Start]).Any(w => !w.IsNumber && !Harmless.Contains(w.Fold)) ? series[0] : last;
        take(label.What, label.Weight, amount, line, label, penalty);
    }

    private static int StrangeWords(LetterText.Line line, Label label, Amount amount)
        => label.End >= amount.Start ? 0 : LetterText.WordsOf(line.Text[label.End..amount.Start]).Count(w => !w.IsNumber && w.Text.Length > 1 && !Harmless.Contains(w.Fold) && PrintedDates.MonthOf(w.Text) is null);

    /// <summary>
    /// Amounts without a word in their line: the words stand above, either in one line in the same order ("Netto MwSt Brutto"), or one below the other - PDF files
    /// drawn column by column give all words first and then all amounts. Returns the last line read.
    /// </summary>
    private static int ReadColumns(LetterText letter, List<Amount>[] amounts, List<Label>[] labels, int first, Taker take)
    {
        var header = letter.Lines[first - 1];
        if (amounts[first - 1].Count == 0 && amounts[first].Count > 1)
        {
            // rows of a table under one line of words; a word the scan damaged still has its place ("etto MwSt. Brutto")
            var names = labels[first - 1].Where(l => l.What != What.Nothing).Cast<Label?>().ToList();
            if (names.Count == amounts[first].Count + 1 && names[0]!.Value.What == What.Tax)
            {
                names.RemoveAt(0); // "MwSt  Netto  Steuer  Brutto" above "1 19 %  2,93  0,56  3,49": the first column is the rate
            }

            if (names.Count > 0 && names.Count != amounts[first].Count && header.Words.Count == amounts[first].Count)
            {
                names = header.Words.Select(w => names.FirstOrDefault(n => w.Start >= n!.Value.Start && w.End <= n.Value.End)).ToList();
            }

            var row = first;
            while (names.Count > 0 && row < letter.Lines.Count && amounts[row].Count == names.Count && IsOnlyAmounts(letter.Lines[row], amounts[row]))
            {
                row++;
            }

            for (var i = 0; i < names.Count; i++)
            {
                if (names[i] is not { } name)
                {
                    continue;
                }

                // one row for every rate of tax: the total is in none of them, unless the last one adds them up
                var column = Enumerable.Range(first, row - first).Select(at => amounts[at][i]).ToList();
                var isSum = column.Count > 2 && column.SkipLast(1).Sum(a => a.Value) == column[^1].Value;
                foreach (var amount in isSum || (column.Count > 1 && name.What == What.Gross) ? column.TakeLast(isSum ? 1 : 0) : column)
                {
                    take(name.What, name.Weight, amount, header, name, 6);
                }
            }

            return Math.Max(first, row - 1);
        }

        var end = first;
        while (end + 1 < letter.Lines.Count && amounts[end + 1].Count == 1 && labels[end + 1].Count == 0 && IsOnlyAmounts(letter.Lines[end + 1], amounts[end + 1]))
        {
            end++;
        }

        var values = end - first + 1;
        var words = 0;
        while (first - words - 1 >= 0 && amounts[first - words - 1].Count == 0 && Together(letter.Lines[first - words - 1], labels[first - words - 1]) is not null)
        {
            words++;
        }

        if (words > values)
        {
            return end; // an amount is missing, and nobody knows which
        }

        for (var i = 0; i < words; i++)
        {
            // as many words as amounts belong together one by one; a single word means the first amount below it; else both columns end with the total
            var line = letter.Lines[first - words + i];
            var amount = words == 1 ? first : end - words + 1 + i;
            var label = Together(line, labels[line.Index])!.Value;
            take(label.What, label.Weight, amounts[amount][^1], line, label, 3);
        }

        return end;
    }

    // ----- the decision ---------------------------------------------------------------------------------

    private static AmountGuess? Decide(LetterText letter, string text, List<Amount>[] amounts, List<Label>[] labels, List<Total> totals, List<Amount> nets, List<Amount> taxes)
    {
        var all = amounts.SelectMany(a => a).ToList();
        var largest = all.Count == 0 ? 0 : all.Max(a => Math.Abs(a.Value));

        // a deposit of 20 % and a discount of 5 % reckon like a tax
        var plain = all.Where(a => labels[a.Line].All(l => l.What is not (What.Other or What.AlwaysOther))).ToList();

        // the amount that net and tax add up to is the total, whatever the scan made of the word next to it - unless a larger one is called the total: then it is
        // the row of one rate of tax
        var called = totals.Where(t => t.Weight > Weak && t.Amount.HasDecimals).Select(t => t.Amount.Value).DefaultIfEmpty().Max();
        var rates = RatesIn(text);
        if (Reckoned(plain, rates) is { } reckoned && reckoned.Gross >= called)
        {
            if (nets.All(n => n.Value != reckoned.Net.Value)) { nets.Add(reckoned.Net); }
            if (taxes.All(t => t.Value != reckoned.Tax.Value)) { taxes.Add(reckoned.Tax); }
        }

        var sums = nets.Select(n => n.Value).SelectMany(n => taxes.Select(t => t.Value).Append(taxes.Select(t => t.Value).Distinct().Sum()).Where(t => t != 0).Select(t => n + t)).ToHashSet();
        foreach (var amount in all.Where(a => sums.Contains(a.Value) && a.Value >= called && totals.All(t => t.Amount != a) && !nets.Contains(a) && !taxes.Contains(a)).ToList())
        {
            totals.Add(new Total(amount, Strong - 5, Strong, LetterText.Shorten(letter.Lines[amount.Line].Text, 60)) { IsUnnamed = true });
        }

        // "375 96 EUR": the comma got lost, but the amount is there once more, or net and tax say so
        for (var i = 0; i < totals.Count; i++)
        {
            if (totals[i].Amount is { HasDecimals: false, Value: >= 100 or <= -100 } whole && (whole.Value / 100) is var value && (sums.Contains(value) || all.Any(a => a.HasDecimals && a.Value == value)))
            {
                totals[i] = totals[i] with { Amount = whole with { Value = value } };
            }
        }

        // tax is at most a fifth of a total: one that is smaller than every tax allows lost a digit (unless it is printed twice), and "14367 €" its comma
        var longest = all.Count(a => a.HasDecimals) > 1 ? 1000 : 10_000;
        totals.RemoveAll(t => (t.Amount.IsBare && Math.Abs(t.Amount.Value) >= longest)
            || (t.Amount.Value != 0 && taxes.Count > 0 && all.Count(a => a.Value == t.Amount.Value) < 2 && taxes.All(x => Math.Abs(x.Value) > Math.Abs(t.Amount.Value) / 4 && x.Value != t.Amount.Value)));

        // "Summe 100,00 / MwSt 19,00 / Gesamt 119,00": a weak total may be the net of a stronger one
        var netValues = nets.Select(n => n.Value).Concat(totals.Where(t => t.Weight <= Strong).Select(t => t.Amount.Value)).ToList();
        var ranked = totals
            .Where(t => t.Amount.Value != 0 || totals.All(o => o.Amount.Value == 0))
            .Select(t => (Total: t, Parts: PartsOf(t.Amount.Value, netValues, nets, taxes, rates)))
            .Select(t => (t.Total, t.Parts, Score: t.Total.Score
                + (t.Parts is null ? 0 : 15)
                + (t.Total.Amount.Currency is null ? 0 : 4)
                + (all.Count(a => Math.Abs(a.Value) == Math.Abs(t.Total.Amount.Value)) > 1 ? 6 : 0)
                + (Math.Abs(t.Total.Amount.Value) == largest ? 4 : t.Total.Weight == Weak ? -20 : 0)
                + 3.0 * t.Total.Amount.Line / letter.Lines.Count))
            .OrderByDescending(t => t.Score)
            .ToList();

        if (ranked.Count == 0 || ranked[0].Score < Enough)
        {
            return FromParts(text, nets, taxes); // no word for the total, but net and tax
        }

        var (total, parts, score) = ranked[0];
        var gross = total.Amount.Value;
        if (parts is null && FromParts(text, nets, taxes) is { } sum && gross > 0 && gross < sum.Net)
        {
            return sum; // less than its own net: a digit got lost
        }

        // there is an amount that is the tax on this one, or both together: it is the net, the words slipped by a line
        if (parts is null && total.Amount.HasDecimals && Taxed(gross, plain) is { } taxed)
        {
            return new AmountGuess(taxed, gross, taxed - gross, total.Amount.Currency ?? DocumentCurrency(text)) { Unsure = true };
        }

        var rival = ranked.Skip(1).Any(r => r.Total.Amount.Value != gross && score - r.Score < Lead);
        var named = totals.Where(t => !t.IsUnnamed && t.Amount.Value == gross).MaxBy(t => t.Weight);
        var guess = new AmountGuess(gross, null, null, total.Amount.Currency ?? DocumentCurrency(text))
        {
            Text = (named ?? total).Text,
            Unsure = parts is null ? total.Weight < Strong || rival || largest > Math.Abs(gross) : named is null && largest > Math.Abs(gross),
        };
        if (parts is { } both)
        {
            var sign = gross < 0 ? -1 : 1;
            return guess with { Net = sign * Math.Abs(both.Net), Tax = sign * Math.Abs(both.Tax) };
        }

        // no tax (small business, abroad): net is the total - unless a rate says that the tax is in it and only its amount was not read
        var isTaxed = letter.Lines.Any(l => labels[l.Index].Any(w => w.What == What.Tax) && RealRate().IsMatch(l.Text));
        return !isTaxed && taxes.All(t => t.Value == 0) && nets.Any(n => n.Value == gross) ? guess with { Net = gross, Tax = 0m, Unsure = guess.Unsure && taxes.Count == 0 } : guess;
    }

    /// <summary>
    /// Net, tax and total that stand near each other and whose sum and rate are right, whatever words they have: drawn column by column, the words of a table may
    /// be anywhere. The largest one; the others are the rows of a table or of one rate.
    /// </summary>
    private static (Amount Net, Amount Tax, decimal Gross)? Reckoned(List<Amount> all, decimal[] rates)
    {
        (Amount Net, Amount Tax, decimal Gross)? best = null;
        var printed = all.Where(a => a.HasDecimals && a.Value > 0).ToList(); // line by line, so the near ones are neighbours
        var (from, to) = (0, 0);
        foreach (var gross in printed)
        {
            while (printed[from].Line < gross.Line - Near) { from++; }
            while (to < printed.Count && printed[to].Line <= gross.Line + Near) { to++; }
            if (gross.Value <= (best?.Gross ?? 0))
            {
                continue;
            }

            var near = printed.GetRange(from, to - from).Where(a => a.Value < gross.Value).ToList();
            foreach (var net in near)
            {
                var rest = gross.Value - net.Value;
                if (rest >= 0.5m && IsTaxOf(net.Value, rest) && near.FirstOrDefault(a => a != net && a.Value == rest) is { Value: > 0 } tax
                    && (IsTaxOf(net.Value, rest, rates) || (net.Line == gross.Line && tax.Line == gross.Line)))
                {
                    best = (net, tax, gross.Value);
                    break;
                }
            }
        }

        return best;
    }

    /// <summary>
    /// "Gesamtbetrag" without an amount beside it, and nothing else found: the total stands alone on one of the next lines. Only the largest amount of the whole
    /// text can be it.
    /// </summary>
    private static AmountGuess? FromColumn(LetterText letter, string text, List<Amount>[] amounts, List<Label>[] labels)
    {
        var printed = amounts.SelectMany(a => a).Where(a => a.HasDecimals).ToList();
        var largest = printed.Select(a => a.Value).DefaultIfEmpty().Max();
        for (var i = letter.Lines.Count - 1; i >= 0 && largest > 0; i--)
        {
            if (amounts[i].Count > 0 || Together(letter.Lines[i], labels[i]) is not { What: What.Gross, Weight: >= Strong } label)
            {
                continue;
            }

            if (printed.FirstOrDefault(a => a.Line > i && a.Line <= i + Near && a.Value == largest && amounts[a.Line].Count == 1 && IsOnlyAmounts(letter.Lines[a.Line], amounts[a.Line])) is { Value: > 0 } total)
            {
                var words = letter.Lines[i].Text[label.Start..label.End] + " " + letter.Lines[total.Line].Text[total.Start..total.End];
                return new AmountGuess(largest, null, null, total.Currency ?? DocumentCurrency(text)) { Text = LetterText.Shorten(words, 60), Unsure = true };
            }
        }

        return null;
    }

    private static decimal? Taxed(decimal net, List<Amount> all)
    {
        foreach (var tax in new[] { 0.19m, 0.07m, 0.20m }.Select(rate => Math.Round(net * rate, 2, MidpointRounding.AwayFromZero)).Where(t => t >= 1))
        {
            if (all.Any(a => a.HasDecimals && (a.Value == tax || a.Value == net + tax)))
            {
                return net + tax;
            }
        }

        return null;
    }

    private static AmountGuess? FromParts(string text, List<Amount> nets, List<Amount> taxes)
    {
        if (nets.Count == 0 || taxes.Count == 0)
        {
            return null;
        }

        var net = nets.MaxBy(n => n.Value);
        var rates = taxes.Select(t => t.Value).Distinct().ToList();
        var tax = rates.Sum();
        return net.Value > 0 && (IsTaxOf(net.Value, tax) || (rates.Count > 1 && tax > 0 && tax < net.Value / 4))
            ? new AmountGuess(net.Value + tax, net.Value, tax, net.Currency ?? taxes[0].Currency ?? DocumentCurrency(text)) { Unsure = true }
            : null;
    }

    /// <summary>
    /// Net and tax that make up the total: a pair, all of them with several rates, or only one of the two when the other follows from a real tax rate.
    /// </summary>
    private static (decimal Net, decimal Tax)? PartsOf(decimal gross, List<decimal> netValues, List<Amount> nets, List<Amount> taxes, decimal[] rates)
    {
        gross = Math.Abs(gross);
        if (gross == 0)
        {
            return null;
        }

        var taxValues = taxes.Select(t => t.Value).Where(t => t != 0).ToList();
        var taxSums = taxValues.Distinct().Prepend(taxValues.Sum()).Prepend(taxValues.Distinct().Sum()).Where(t => t != 0).Distinct().ToList();
        foreach (var tax in taxSums)
        {
            foreach (var net in netValues.Append(nets.Select(n => n.Value).Distinct().Sum()).Where(n => n != 0).Distinct())
            {
                if (Fits(gross, net, tax))
                {
                    return (Math.Abs(net), Math.Abs(tax));
                }
            }
        }

        foreach (var tax in taxSums.Select(Math.Abs).Where(t => t < gross && IsTaxOf(gross - t, t)))
        {
            return (gross - tax, tax);
        }

        foreach (var net in nets.Select(n => Math.Abs(n.Value)).Where(n => n < gross))
        {
            if (taxValues.Count == 0 && IsTaxOf(net, gross - net, rates))
            {
                return (net, gross - net);
            }
        }

        return null;
    }

    private static bool Fits(decimal gross, decimal net, decimal tax) => tax != 0 && Math.Abs(Math.Abs(net) + Math.Abs(tax) - Math.Abs(gross)) <= 0.02m;

    private static bool IsTaxOf(decimal net, decimal tax) => IsTaxOf(net, tax, Rates);

    private static bool IsTaxOf(decimal net, decimal tax, decimal[] rates) => tax != 0 && rates.Any(r => Math.Abs(net * r / 100 - tax) <= 0.02m);

    /// <summary>The rates to reckon with where no word says what is the tax: 19 and 7 %, any other one only when it is printed (or the three stand in one line). 5 € of postage on 50 € are no tax of 10 %.</summary>
    private static decimal[] RatesIn(string text)
    {
        var printed = RealRate().Matches(text).Select(m => decimal.Parse(m.Value.TrimEnd('%').Trim().Replace(',', '.'), CultureInfo.InvariantCulture)).ToHashSet();
        return Rates.Where(r => r is 19m or 7m || printed.Contains(r)).ToArray();
    }

    // ----- amounts and words ----------------------------------------------------------------------------

    private static List<Label> LabelsIn(LetterText.Line line)
    {
        var labels = new List<Label>();
        for (var i = 0; i < line.Words.Count; i++)
        {
            if (Labels.At(line.Words, i) is { } found)
            {
                labels.Add(new Label(found.Value.What, found.Value.Weight, line.Index, line.Words[i].Start, line.Words[i + found.Length - 1].End));
                i += found.Length - 1;
            }
        }

        return labels;
    }

    private static List<Amount> AmountsIn(LetterText.Line line)
    {
        var amounts = new List<Amount>();
        if (!line.Text.Any(char.IsAsciiDigit))
        {
            return amounts;
        }

        var dates = PrintedDates.In(line.Text);
        foreach (Match m in AmountPattern().Matches(line.Text))
        {
            var number = m.Groups["number"];
            var end = number.Index + number.Length;
            var before = Money.NormalizeCurrency(m.Groups["before"].Value);
            var after = Money.NormalizeCurrency(m.Groups["after"].Value);
            if (dates.Any(d => number.Index < d.End && d.Start < end) || NoMoney().IsMatch(line.Text[end..]) || UnitPrice().IsMatch(line.Text[(m.Index + m.Length)..]))
            {
                continue;
            }

            // "MwSt. mit Satz 19,00"
            if (before is null && after is null && RateWord().IsMatch(line.Text[..number.Index]))
            {
                continue;
            }

            // "am 28.03 abgebucht"
            if (before is null && after is null && DayAndMonth().IsMatch(number.Value) && DayWord().IsMatch(line.Text[..number.Index]))
            {
                continue;
            }

            var digits = number.Value.TrimEnd('-', '–', '—', '.', ',');
            if (LostComma().IsMatch(digits))
            {
                digits = digits[..^2] + "," + digits[^2..];
            }

            if (LetterText.Digits(new string(digits.Where(char.IsLetterOrDigit).ToArray())) is null || !Money.TryParse(string.Concat(digits.Select(c => char.IsLetter(c) ? LetterText.Digits("0" + c)![1] : c)), out var value))
            {
                continue;
            }

            var isNegative = m.Groups["sign"].Success || m.Groups["behind"].Success;
            amounts.Add(new Amount(isNegative ? -Math.Abs(value) : value, before ?? after, line.Index, number.Index, m.Index + m.Length, digits.Length > 2 && digits[^3] is ',' or '.', digits.Length > 1 && digits[^2] is ',' or '.')
            {
                IsBare = number.Value.All(char.IsAsciiDigit),
            });
        }

        return amounts;
    }

    /// <summary>A line with nothing but amounts, currencies and rates ("19 %   100,00   19,00").</summary>
    private static bool IsOnlyAmounts(LetterText.Line line, List<Amount> amounts)
        => line.Words.All(w => amounts.Any(a => w.Start < a.End && a.Start < w.End) || w.IsNumber || Money.NormalizeCurrency(w.Text) is "EUR" or "USD" or "CHF" or "GBP" || w.Text is "EU" or "UR" or "ER" or "EUP" or "EUB");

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

    // An amount, German or English, with a sign and a currency before or after it: with two decimals (also with a digit read as a letter), as "1.200,-", or a whole
    // number right next to a currency. Not a part of a longer number.
    [GeneratedRegex(@"(?:(?<before>€|\bEUR|\bUSD|\bCHF|\bGBP|\$|£)\s?)?(?<sign>(?<![\p{L}\p{N}])[-−–](?=[\d€$£]))?(?:(?<=[-−–])(?<before>€|\$|£)\s?)?(?<![\p{L}\p{N}.,])(?:"
        + @"(?<number>\d{1,3}(?:[.,' ’]\d{3})+[,.]\d{2}|\d+[,.]\d{2}|(?=[OolISB.,]*\d)[0-9OolISB]{1,3}(?:\.[0-9OolISB]{3})*,[0-9OolISB]{2})(?![.,]?[\p{L}\p{N}])"
        + @"|(?<number>(?:\d{1,3}(?:[.' ’]\d{3})+|\d+)[,.][-–—]{1,2})(?!\d)"
        + @"|(?<number>\d{1,3}(?:[.,' ’]\d{3})+|\d{1,3}\.\d{5}|\d{1,6}(?:,\d)?)(?=\s?(?:€|EUR\b|USD\b|CHF\b|GBP\b))"
        + @"|(?<=(?:€|EUR|USD|CHF|GBP|\$|£)\s?)(?<number>(?=[OolISB,.]*\d)[0-9OolISB]{1,3}(?:,[0-9OolISB]{3})*\.[0-9OolISB]{2}|\d{1,3}(?:[.,' ’]\d{3})+|\d{1,3}\.\d{5}|\d{1,6})(?![.,]?[\p{L}\p{N}]))"
        + @"(?:(?<behind>[-−])(?![\d\p{L}]))?(?:\s?(?<after>€|EUR\b|USD\b|CHF\b|GBP\b|\$|£))?(?:(?<behind>[-−])(?![\d\p{L}]))?")]
    private static partial Regex AmountPattern();

    // a rate, hours, an energy, a time - not money
    [GeneratedRegex(@"^\s*(?:%|v\.\s?H\.|(?:Prozent|percent|Uhr|h|Std|Stunden?|hours?|kWh|MWh|km|kg|g|l|Liter|m²|m³|qm|cbm|m|cm|mm|MB|GB|TB|Min|Minuten|Stück|Stk|Tage?|Jahre?|Monate|fach|Punkte|ct|Cent)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex NoMoney();

    // 0,32 €/kWh, 12,00 € je Monat
    [GeneratedRegex(@"^\s*(?:/\s?\p{L}|(?:je|pro|per|a|each)\s)", RegexOptions.IgnoreCase)]
    private static partial Regex UnitPrice();

    [GeneratedRegex(@"^(?:0?[1-9]|[12]\d|3[01])\.(?:0[1-9]|1[0-2])$")]
    private static partial Regex DayAndMonth();

    [GeneratedRegex(@"\b(?:am|zum|bis|vom|ab|von|seit)\s+$", RegexOptions.IgnoreCase)]
    private static partial Regex DayWord();

    [GeneratedRegex(@"satz:?\s+$", RegexOptions.IgnoreCase)]
    private static partial Regex RateWord();

    // 19 %, 7,00 %, but not 0 %
    [GeneratedRegex(@"(?<![\d.,])(?!0+(?:[.,]0+)?\s?%)\d{1,2}(?:[.,]\d{1,2})?\s?%")]
    private static partial Regex RealRate();

    // what stands between "Netto" and "MwSt" when they are one: a rate, or a bracket
    [GeneratedRegex(@"^\s*(?:\(\s*)?(?:\d{1,2}(?:[.,]\d{1,2})?\s?%\s*|(?<=\(\s*))$")]
    private static partial Regex AtRate();

    // Behind an amount a word begins with a capital and small letters, or is all capitals: not 3.90GHz, 802.11ac, 4,90kg.
    [GeneratedRegex(@"(?<![\p{L}\d.,])(?:\d{1,3}(?:[.,]\d{3})+|\d+)[.,]\d{2}(?=\p{Lu}\p{Ll}{2,}|\p{Lu}{4,}|(?:EUR|USD|CHF|GBP)\b|(?:EUR|USD|CHF|GBP)\p{Lu}\p{Ll})")]
    private static partial Regex GluedWord();

    [GeneratedRegex(@"(?<!\p{L})(?:EUR|USD|CHF|GBP)(?=\p{Lu}\p{Ll}{2,}|TOTAL|SUMME|GESAMT|BRUTTO|NETTO|BETRAG)")]
    private static partial Regex GluedCurrency();

    [GeneratedRegex(@"(?<![\p{L}\d.,])(\d{1,3}(?:\.\d{3})*,\d{2})(?=\1(?!\d))")]
    private static partial Regex GluedTwice();

    // 1.12728 for 1.127,28
    [GeneratedRegex(@"^\d{1,3}\.\d{5}$")]
    private static partial Regex LostComma();

    [GeneratedRegex(@"\bEUR\b")]
    private static partial Regex EuroCode();

    [GeneratedRegex(@"\b(CHF|USD|GBP)\b")]
    private static partial Regex OtherCode();
}
