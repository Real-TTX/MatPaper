using MatPaper.Services;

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
}
