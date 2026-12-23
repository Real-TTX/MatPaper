using MatPaper.Services;
using MatPaper.Tests.Support;

namespace MatPaper.Tests;

/// <summary>Amounts as people type them and as invoices print them (no database).</summary>
public sealed class AmountTests
{
    [Theory]
    [InlineData("1.234,56", 1234.56)]
    [InlineData("1234,56", 1234.56)]
    [InlineData("1,234.56", 1234.56)]
    [InlineData("1234.56", 1234.56)]
    [InlineData("1.234", 1234)]
    [InlineData("1.234.567", 1234567)]
    [InlineData("12,5", 12.5)]
    [InlineData("-12,00", -12)]
    [InlineData("12,00-", -12)]
    [InlineData("119,00 €", 119)]
    [InlineData("EUR 1 234,56", 1234.56)]
    [InlineData("0,999", 999)]
    [InlineData(",50", 0.5)]
    public void Typed_amounts_are_read(string input, double expected)
    {
        Assert.True(Money.TryParse(input, out var value));
        Assert.Equal((decimal)expected, value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("12.3456")]
    [InlineData("1,234,56")]
    [InlineData("1.234,567")]
    [InlineData("12.34.56")]
    [InlineData("1.2345")]
    public void Nonsense_is_not_an_amount(string input) => Assert.False(Money.TryParse(input, out _));

    [Fact]
    public void Two_of_gross_net_and_tax_give_the_third()
    {
        Assert.Equal((119m, 100m, 19m), Money.Complete(null, 100m, 19m)!.Value);
        Assert.Equal((119m, 100m, 19m), Money.Complete(119m, 100m, null)!.Value);
        Assert.Equal((119m, 100m, 19m), Money.Complete(119m, null, 19m)!.Value);
        Assert.Equal((119m, null, null), Money.Complete(119m, null, null)!.Value);
        Assert.Equal((119m, 100m, 19m), Money.Complete(119m, 100m, 19m)!.Value);
        Assert.Null(Money.Complete(120m, 100m, 19m));
        Assert.Null(Money.Complete(null, null, 19m));
        Assert.Equal((null, null, null), Money.Complete(null, null, null)!.Value);
    }

    [Theory]
    [InlineData("EUR", "EUR")]
    [InlineData("eur", "EUR")]
    [InlineData("€", "EUR")]
    [InlineData(" usd ", "USD")]
    [InlineData("Euro", null)]
    [InlineData("", null)]
    public void Currencies_are_three_capital_letters(string input, string? expected) => Assert.Equal(expected, Money.NormalizeCurrency(input));

    [Fact]
    public void A_german_invoice_gives_gross_net_and_tax()
    {
        const string text = """
            Stadtwerke Musterstadt GmbH
            Rechnung Nr. 2025-0815 vom 14.03.2025
            Pos. Menge Bezeichnung Einzelpreis Gesamt
            1 2 Stück Zählermiete 12,50 25,00
            2 1 Grundpreis 75,00 75,00
            Nettobetrag 100,00 €
            zzgl. 19,00 % MwSt 19,00 €
            Rechnungsbetrag 119,00 €
            Zahlbar bis 28.03.2025
            """;

        var guess = InvoiceAmountReader.Read(text);
        Assert.NotNull(guess);
        Assert.Equal(119m, guess!.Gross);
        Assert.Equal(100m, guess.Net);
        Assert.Equal(19m, guess.Tax);
        Assert.Equal("EUR", guess.Currency);
    }

    [Fact]
    public void The_amount_may_stand_on_the_line_below_its_word()
    {
        var guess = InvoiceAmountReader.Read("Angebot 4711\nGesamtsumme\n2.380,00 EUR\nGültig bis 30.04.2025");
        Assert.Equal(2380m, guess!.Gross);
        Assert.Equal("EUR", guess.Currency);
    }

    [Fact]
    public void A_date_or_a_rate_on_the_line_is_not_the_total()
    {
        var guess = InvoiceAmountReader.Read("Gesamtbetrag 59,90 € fällig am 15.12.2026\nMwSt 19,00 %");
        Assert.Equal(59.9m, guess!.Gross);
        Assert.Null(guess.Net);
    }

    [Fact]
    public void Net_and_tax_that_do_not_add_up_are_left_out()
    {
        var guess = InvoiceAmountReader.Read("Netto 100,00\nMwSt 18,00\nGesamtbetrag 119,00 EUR");
        Assert.Equal(119m, guess!.Gross);
        Assert.Null(guess.Net);
        Assert.Null(guess.Tax);
    }

    [Fact]
    public void An_english_invoice_is_read()
    {
        var guess = InvoiceAmountReader.Read("Invoice 12\nSubtotal $1,000.00\nVAT $200.00\nTotal due $1,200.00");
        Assert.Equal(1200m, guess!.Gross);
        Assert.Equal(1000m, guess.Net);
        Assert.Equal(200m, guess.Tax);
        Assert.Equal("USD", guess.Currency);
    }

    [Fact]
    public void A_carried_sum_of_a_page_is_not_the_total()
    {
        var guess = InvoiceAmountReader.Read("Übertrag Summe 500,00\nPos 3 100,00\nGesamtbetrag 600,00 €");
        Assert.Equal(600m, guess!.Gross);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Sehr geehrte Damen und Herren, anbei der Vertrag vom 01.02.2025.")]
    [InlineData("Gesamtbetrag siehe Anlage")]
    public void Text_without_a_total_gives_nothing(string text) => Assert.Null(InvoiceAmountReader.Read(text));

    [Fact]
    public void A_word_inside_another_word_is_not_found()
    {
        // "ust" in "August", "summe" in "Summenzeile"
        Assert.Null(InvoiceAmountReader.Read("Im August 2025 wurden 12,50 Liter getankt"));
    }

    public static TheoryData<string> Letters => HandwrittenLetters.Names(l => !l.HasNoTotal);

    [Theory]
    [MemberData(nameof(Letters))]
    public void The_amounts_of_a_letter_set_by_hand_are_read(string name)
    {
        var letter = HandwrittenLetters.Get(name);
        var guess = InvoiceAmountReader.Read(letter.Text);
        Assert.Equal(((decimal?)letter.Gross, (decimal?)letter.Net, (decimal?)letter.Tax), (guess?.Gross, guess?.Net, guess?.Tax));
    }

    private static (decimal? Gross, decimal? Net, decimal? Tax) Read(string text) => InvoiceAmountReader.Read(text) is { } g ? (g.Gross, g.Net, g.Tax) : default;

    [Fact]
    public void The_total_wins_against_a_sum_on_a_later_page()
        => Assert.Equal(44.95m, Read("Rechnungsbetrag 44,95 €\nIhre Verbindungen im Einzelnen\nSumme Sonderrufnummern 3,20").Gross);

    [Theory]
    [InlineData("Nettobetrag\nUSt 19 %\nRechnungsbetrag\n100,00 EUR\n19,00 EUR\n119,00 EUR")]
    [InlineData("Nettobetrag\nUSt 19 %\nRechnungsbetrag\n\n100,00 EUR\n19,00 EUR\n119,00 EUR")]
    [InlineData("Nettobetrag USt 19 % Rechnungsbetrag\n100,00 EUR 19,00 EUR 119,00 EUR")]
    public void Totals_set_in_columns_find_their_words(string text) => Assert.Equal((119m, 100m, 19m), Read(text));

    [Theory]
    [InlineData("Rechnungsbetrag 119,00 €\nDer Rechnungsbetrag wird am 28.03. abgebucht.", 119)]
    [InlineData("Rechnungsbetrag 119,00 €\nZahlbetrag fällig am 28.03.2026", 119)]
    [InlineData("Rechnungsbetrag 119,00 €\nGesamtbetrag am 28.03.26 fällig", 119)]
    public void A_day_is_no_money(string text, double expected) => Assert.Equal((decimal)expected, Read(text).Gross);

    [Theory]
    [InlineData("Gesamtbetrag 1.200,- €", 1200)]
    [InlineData("Gesamtbetrag 1.200,-- EUR", 1200)]
    [InlineData("Gesamtbetrag 49 EUR", 49)]
    [InlineData("Gesamtbetrag: € 49", 49)]
    [InlineData("Gutschriftsbetrag 119,00- EUR", -119)]
    [InlineData("Gutschriftsbetrag -119,00 EUR", -119)]
    [InlineData("Gesamtbetrag 1.234 €", 1234)]
    [InlineData("Total due $1,234.56", 1234.56)]
    public void Every_way_to_print_a_total_is_read(string text, double expected) => Assert.Equal((decimal)expected, Read(text).Gross);

    [Theory]
    [InlineData("Gesamtbetrag 4711")] // a number without a currency
    [InlineData("Gesamtbetrag netto 100,00 €")]
    public void Neither_a_bare_number_nor_a_net_sum_is_the_total(string text) => Assert.Null(InvoiceAmountReader.Read(text));

    [Fact]
    public void A_net_sum_beside_the_total_is_the_net()
        => Assert.Equal((119m, 100m, 19m), Read("Gesamtbetrag netto 100,00 €\nMwSt. 19 % 19,00 €\nGesamtbetrag brutto 119,00 €"));

    [Fact]
    public void Two_rates_of_tax_add_up()
        => Assert.Equal((226m, 200m, 26m), Read("Summe netto 200,00 €\nMwSt. 19 % auf 100,00 € 19,00 €\nMwSt. 7 % auf 100,00 € 7,00 €\nGesamtbetrag 226,00 €"));

    [Fact]
    public void The_rows_of_the_rates_are_not_the_total()
    {
        Assert.Equal(13.44m, Read("Summe 13,44 EUR\nMwSt Netto Steuer Brutto\n19% 2,93 0,56 3,49\n7% 9,30 0,65 9,95").Gross);
        Assert.Equal((226m, 200m, 26m), Read("Netto MwSt Brutto\n100,00 19,00 119,00\n100,00 7,00 107,00\n200,00 26,00 226,00"));
    }

    [Fact]
    public void Words_about_a_discount_do_not_hide_the_total()
    {
        Assert.Equal(90m, Read("Zwischensumme 100,00 €\nRabatt 10,00 €\nGesamtbetrag inkl. Rabatt 90,00 €").Gross);
        Assert.Equal(90m, Read("Besuchen Sie unsere Webseite\nGesamtbetrag 90,00 € siehe Webseite").Gross);
    }

    [Theory]
    [InlineData("Rechnungsbetrag 1.200,00 €\nzu zahlen in 12 Raten zu je 100,00 €")]
    [InlineData("Rechnungsbetrag 1.200,00 €\nAnzahlung 200,00 €\nnoch zu zahlen 1.000,00 €")]
    [InlineData("Rechnungsbetrag 1.200,00 €\nBei Zahlung innerhalb von 8 Tagen 2 % Skonto, Zahlbetrag 1.176,00 €")]
    public void The_total_of_the_invoice_wins_against_what_is_left_to_pay(string text) => Assert.Equal(1200m, Read(text).Gross);

    [Theory]
    [InlineData("Summe Brutto\n38,00Umsatzsteuer 19 %\n8,00Versand Brutto\n230,00\n200,00Gesamt Netto 19 % EUR\n238,00Endsumme", 238, 200, 38)]
    [InlineData("1 1.190,00 1.190,00\n190,00Umsatzsteuer 19 %\n1.000,00Summe Netto\n1.190,00Endsumme", 1190, 1000, 190)]
    [InlineData("1 30.00\nVAT 19% 5.70 EUR\n35.70 EURTOTAL", 35.70, 30, 5.70)]
    [InlineData("Gesamtbetrag EURGesamtbetrag EUR 5,955,95\nNetto (MwSt. 19%) EUR 5,00\nMwSt. 19% EUR 0,95", 5.95, 5, 0.95)]
    public void An_amount_glued_to_its_word_is_read(string text, double gross, double net, double tax)
        => Assert.Equal(((decimal)gross, (decimal)net, (decimal)tax), Read(text));

    [Fact]
    public void A_rate_without_its_percent_sign_is_no_tax()
        => Assert.Equal((55m, null, null), Read("Zwischensumme EUR 50,00\n5,00 zzgl. Porto & Versand\n55,00Zwischensumme\nincl. MwSt. mit Satz 19,00 88,07% von\n55,00Endsumme EUR"));

    [Theory]
    [InlineData("Taktung 3.90GHz\nFunk 802.11ac\nGesamtbetrag 49,00 €", 49)]
    [InlineData("Datum 15.10.2026Datum\nGesamtbetrag 49,00 €", 49)]
    public void A_unit_glued_to_a_number_does_not_make_it_money(string text, double expected) => Assert.Equal((decimal)expected, Read(text).Gross);

    [Fact]
    public void The_net_at_a_rate_is_not_the_tax()
        => Assert.Equal((107m, 100m, 7m), Read("107,00 €\nSumme Netto 7 % Mwst.: 100,00 €\nzzgl. 7 % Mwst.: 7,00 €"));

    [Theory]
    [InlineData("MwSt. 19%\nRechnungsbetrag\nIhr Zeichen\nVielen Dank\n200,00\n38,00\n238,00", 238, 200, 38)]
    [InlineData("119,00 €0,00 € 19,00 €\n7,0 0,00 € 19,0 100,00 €\nNettosumme % MwSt auf % MwSt auf Bruttosumme", 119, 100, 19)]
    [InlineData("Brutto Netto MWSt Betrag\nSumme Rechnung EUR 238,00 200,00 1=19% 38,00", 238, 200, 38)]
    [InlineData("1 50,00 € 10,00 € 40,00 € 8,40 € 48,40 €", 48.40, 40, 8.40)]
    public void Net_tax_and_total_are_known_by_their_sum(string text, double gross, double net, double tax)
        => Assert.Equal(((decimal)gross, (decimal)net, (decimal)tax), Read(text));

    [Fact]
    public void A_deposit_is_no_tax()
        => Assert.Equal((1000m, null, null), Read("Reisepreis EUR 1000,00\nEUR 1000,00 zahlbar wie folgt\nAnzahlung: 200,00 Euro\nRestzahlung: 800,00 Euro"));

    [Fact]
    public void A_total_alone_below_its_word_is_only_a_guess()
    {
        var guess = InvoiceAmountReader.Read("Gesamtbetrag\nPos. Bezeichnung Menge\n1 Stuhl 1 Stück 300,00 300,00\n2 Versand 1 Stück 15,00 15,00\n315,00");
        Assert.Equal((315m, true), (guess!.Gross, guess.Unsure));
        Assert.Null(InvoiceAmountReader.Read("Gesamtbetrag\n1 Stuhl 1 Stück 300,00 300,00\n15,00")); // not the largest amount: something is missing
    }

    [Fact]
    public void A_total_nothing_confirms_is_marked()
    {
        Assert.True(InvoiceAmountReader.Read("Stuhl 40,00\nTisch 90,00\nSumme 40,00")!.Unsure);
        Assert.False(InvoiceAmountReader.Read("Nettobetrag 100,00 €\nMwSt. 19 % 19,00 €\nRechnungsbetrag 119,00 €")!.Unsure);
        Assert.Equal("Rechnungsbetrag 119,00 €", InvoiceAmountReader.Read("Nettobetrag 100,00 €\nMwSt. 19 % 19,00 €\nRechnungsbetrag 119,00 €")!.Text);
    }
}
