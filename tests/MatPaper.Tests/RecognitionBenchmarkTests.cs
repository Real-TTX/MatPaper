using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MatPaper.Services;
using MatPaper.Services.Recognition;
using MatPaper.Tests.Support;
using Xunit.Abstractions;
using static MatPaper.Tests.Support.SyntheticLetters;
using static MatPaper.Tests.Support.SyntheticLetters.Household;

namespace MatPaper.Tests;

/// <summary>
/// How well the readers of the recognition do on the invented archive of a household and two companies (<see cref="Household"/>): recipient, date, type, title, total and
/// numbers, each counted as hit, wrong, silent, or guess (a value although the letter has none). The guards keep the readers at least as good as measured
/// (docs/RECOGNITION-measured.md); the sweep writes the tables of that file and the letters that went wrong, only on request:
/// <c>MATPAPER_RECOGNITION_BENCH=C:/temp/report.md dotnet test --filter RecognitionBenchmarkTests.Sweep</c>.
/// </summary>
public sealed class RecognitionBenchmarkTests(ITestOutputHelper output)
{
    private enum Outcome { Hit, Wrong, Silent, Guess, RightlySilent }

    /// <summary>Counted like docs/RECOGNITION.md: a wrong value costs the user more than an empty field.</summary>
    private readonly record struct Score(int Known, int Hit, int Wrong, int Unknown, int Guess)
    {
        public int Silent => Known - Hit - Wrong;
        public double HitRate => Known == 0 ? 0 : (double)Hit / Known;
        public double WrongRate => Known == 0 ? 0 : (double)Wrong / Known;
        public double GuessRate => Unknown == 0 ? 0 : (double)Guess / Unknown;
        public double Merit => Known + Unknown == 0 ? 0 : (Hit - 3.0 * (Wrong + Guess)) / (Known + Unknown);

        public static Score Of(IEnumerable<Outcome> outcomes)
        {
            var o = outcomes.ToList();
            int Count(Outcome which) => o.Count(x => x == which);
            return new Score(Count(Outcome.Hit) + Count(Outcome.Wrong) + Count(Outcome.Silent), Count(Outcome.Hit), Count(Outcome.Wrong), Count(Outcome.Guess) + Count(Outcome.RightlySilent), Count(Outcome.Guess));
        }

        public override string ToString() => $"hit {P(HitRate)}, wrong {P(WrongRate)}, guess {(Unknown == 0 ? "-" : P(GuessRate))}, merit {Merit:0.000} ({Known} known, {Unknown} without)";
    }

    private static readonly IReadOnlyList<NamedCandidate> Correspondents = Senders().Where(s => s.Known).Select(s => new NamedCandidate(s.Id, s.Name)).ToList();

    private static RecognitionInput InputOf(Paper paper, bool withAddressBlock = true) => new()
    {
        Text = paper.Text,
        AddressBlock = withAddressBlock ? paper.AddressBlock : null,
        FileName = paper.FileName,
        Title = paper.FileName,
        Today = paper.Received,
        Invoice = paper.Invoice,
        Recipients = Profiles,
        Correspondents = Correspondents,
        Types = Household.Types,
    };

    // ----- one letter, one field ------------------------------------------------------------------------

    private static Outcome Judge<T>(T? truth, T? found) where T : struct
        => truth is { } t ? (found is not { } f ? Outcome.Silent : f.Equals(t) ? Outcome.Hit : Outcome.Wrong) : found is null ? Outcome.RightlySilent : Outcome.Guess;

    private static (Outcome Outcome, string? Found) DateOf(Paper paper)
    {
        var reading = DateReader.Read(InputOf(paper));
        var outcome = Judge(paper.Date, reading?.Date);

        // the day of the delivery stands in for a missing date, but not as a certain one (unless a scan ate its label)
        return (outcome == Outcome.Hit && paper is { DateCase: DateCase.OnlyDelivery, Noise: 0 } && !reading!.Note.Unsure ? Outcome.Wrong : outcome, reading is null ? null : $"{reading.Date:yyyy-MM-dd} ({reading.Note.Value}){(reading.Note.Unsure ? " ?" : "")}");
    }

    private static (Outcome Outcome, string? Found) TypeOf(Paper paper)
    {
        var reading = TypeReader.Read(InputOf(paper));
        var truth = paper.TypeName is null ? (long?)null : Household.Types.Single(t => t.Name == paper.TypeName).Id;
        return (Judge(truth, reading?.TypeId), reading is null ? null : $"{Household.Types.Single(t => t.Id == reading.TypeId).Name} ({reading.Note.Value}){(reading.Note.Unsure ? " ?" : "")}");
    }

    private static (Outcome Outcome, string? Found) TotalOf(Paper paper)
    {
        var guess = InvoiceAmountReader.Read(paper.Text);
        return (Judge(paper.Gross, guess?.Gross), guess is null ? null : $"{guess.Gross} = {guess.Net} + {guess.Tax} ({guess.Text}){(guess.Unsure ? " ?" : "")}");
    }

    private static (Outcome Outcome, string? Found) NetAndTaxOf(Paper paper)
    {
        var guess = InvoiceAmountReader.Read(paper.Text);
        return (Judge<(decimal, decimal)>(paper.Net is { } n && paper.Tax is { } t ? (n, t) : null, guess is { Net: { } net, Tax: { } tax } && tax != 0 ? (net, tax) : null), $"{guess?.Net} + {guess?.Tax}");
    }

    private static (Outcome Outcome, string? Found) NumberOf(Paper paper)
    {
        var found = ReferenceReader.Read(InputOf(paper)).InvoiceNumber;
        return (paper.Number is null ? (found is null ? Outcome.RightlySilent : Outcome.Guess) : found is null ? Outcome.Silent : string.Equals(found, paper.Number, StringComparison.OrdinalIgnoreCase) ? Outcome.Hit : Outcome.Wrong, found);
    }

    private static (Outcome Outcome, string? Found) TitleOf(Paper paper)
    {
        var input = InputOf(paper);
        var type = TypeReader.Read(input) is { } t ? Household.Types.Single(x => x.Id == t.TypeId).Name : null;
        var reading = TitleReader.Read(input, type, ReferenceReader.Read(input).InvoiceNumber, DateReader.Read(input)?.Date);
        if (reading is null) { return (Outcome.Silent, null); }

        var words = Words(reading.Title);
        var isForbidden = reading.Title.Length > TitleReader.MaxLength || Forbidden.IsMatch(reading.Title);
        // the right line, whatever the scan did to it: all of it, or it names something else
        var isRight = !isForbidden && paper.TitleMust.All(group => group.Any(wanted => words.Any(w => IsAlike(w, wanted)) || Words(wanted).All(part => words.Any(w => IsAlike(w, part)))));
        return (isRight ? Outcome.Hit : Outcome.Wrong, $"{reading.Title}{(reading.Note.Unsure ? " ?" : "")}{(isForbidden ? " FORBIDDEN" : "")}");
    }

    // who it is to, where they live, a salutation, a page number, an account: nothing of it belongs in a title
    private static readonly Regex Forbidden = new(@"Mustermann|Domstadt Immobilien|Lindenweg|Hafenstra|\b\d{5} K.ln|Sehr geehrte|Guten Tag|Seite \d|IBAN|USt-?Id", RegexOptions.IgnoreCase);

    private static string[] Words(string text) => Regex.Matches(text, @"[\p{L}\p{N}]+").Select(m => m.Value).ToArray();

    /// <summary>The same word, give or take what a scan does to it (one letter in four).</summary>
    private static bool IsAlike(string a, string b)
    {
        (a, b) = (a.ToLowerInvariant(), b.ToLowerInvariant());
        if (a == b) { return true; }

        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                (diagonal, row[j]) = (row[j], Math.Min(Math.Min(row[j], row[j - 1]) + 1, diagonal + (a[i - 1] == b[j - 1] ? 0 : 1)));
            }
        }

        return row[b.Length] <= Math.Max(a.Length, b.Length) / 4;
    }

    private static (Outcome Outcome, string? Found) RecipientOf(Paper paper, bool withAddressBlock)
    {
        var reading = RecipientReader.Read(InputOf(paper, withAddressBlock));
        var truth = paper.Evidence == Evidence.Text ? paper.RecipientId : null;
        var outcome = Judge(truth, reading?.RecipientId);
        return (outcome == Outcome.Hit && reading!.IsSender != paper.IsOutgoing ? Outcome.Wrong : outcome, reading is null ? null : $"{reading.RecipientId}{(reading.IsSender ? " as sender" : "")} ({reading.Note.Kind} {reading.Note.Value})");
    }

    // ----- the rules before this recognition, for the first column of the report ----------------------------

    /// <summary>The first date of title and text, dd.MM.yyyy or yyyy-MM-dd.</summary>
    private static (Outcome Outcome, string? Found) FirstDateOf(Paper paper)
    {
        foreach (Match m in Regex.Matches(paper.FileName + "\n" + paper.Text, @"\b(\d{4}-\d{2}-\d{2}|\d{1,2}\.\d{1,2}\.\d{4})\b"))
        {
            if (DateTime.TryParseExact(m.Value, ["yyyy-MM-dd", "dd.MM.yyyy", "d.M.yyyy", "dd.M.yyyy", "d.MM.yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date.Year is >= 1990 and <= 2100)
            {
                return (Judge(paper.Date, (DateTime?)date), null);
            }
        }

        return (Judge(paper.Date, null), null);
    }

    /// <summary>The type whose name is counted most often as part of any word.</summary>
    private static (Outcome Outcome, string? Found) CountedTypeOf(Paper paper)
    {
        static int Count(string text, string word) => Regex.Matches(text, Regex.Escape(word), RegexOptions.IgnoreCase).Count;
        var best = Household.Types.Select(t => (t.Id, Points: 10 * Count(paper.FileName, t.Name) * 2 + 4 * Math.Min(5, Count(paper.Text[..Math.Min(800, paper.Text.Length)], t.Name)) + Math.Min(5, Count(paper.Text[Math.Min(800, paper.Text.Length)..], t.Name))))
            .MaxBy(t => t.Points);
        var truth = paper.TypeName is null ? (long?)null : Household.Types.Single(t => t.Name == paper.TypeName).Id;
        return (Judge(truth, best.Points > 0 ? best.Id : null), null);
    }

    // ----- the guards -----------------------------------------------------------------------------------

    private static readonly string[] Noises = ["born digital", "good scan", "poor scan"];

    // e-invoices bring their facts along, they prove nothing about reading
    private static bool IsRead(Paper p) => p.Invoice is null;

    private sealed record Field(string Name, Func<Paper, bool> Where, Func<Paper, (Outcome Outcome, string? Found)> Read, Func<Paper, (Outcome Outcome, string? Found)>? Before = null, Func<Paper, string>? By = null);

    private static readonly Field[] Fields =
    [
        new("Date", IsRead, DateOf, FirstDateOf, p => p.DateCase.ToString()),
        new("Type", IsRead, TypeOf, CountedTypeOf, p => p.Kind),
        new("Total", p => IsRead(p) && (p.HasTotal || p.TypeName is null), TotalOf, By: p => p.Kind),
        new("Net and tax", p => IsRead(p) && p.HasTotal, NetAndTaxOf),
        new("Invoice number", IsRead, NumberOf, By: p => p.Kind),
        new("Title", p => IsRead(p) && p.TitleMust.Count > 0, TitleOf, By: p => p.Kind),
    ];

    private static readonly Lazy<List<Paper>> GuardPapers = new(() => new[] { 1, 2, 3 }.SelectMany(seed => Papers(seed, 450)).ToList());

    private static Score Guarded(string field, int noise)
    {
        var asked = Fields.Single(f => f.Name == field);
        return Score.Of(GuardPapers.Value.Where(p => p.Noise == noise && asked.Where(p)).Select(p => asked.Read(p).Outcome));
    }

    // Measured on these letters minus a slack: one hundredth born digital, two on a good scan, four on a poor one (a guess: two letters of the few that have nothing to
    // find). A change that costs more than that is one to look at with the sweep.
    [Theory]
    [InlineData("Date", 0, 0.99, 0.01, 0.08)]
    [InlineData("Date", 1, 0.95, 0.02, 0.08)]
    [InlineData("Date", 2, 0.66, 0.10, 0.10)]
    [InlineData("Type", 0, 0.99, 0.005, 0.03)]
    [InlineData("Type", 1, 0.98, 0.01, 0.03)]
    [InlineData("Type", 2, 0.90, 0.02, 0.05)]
    [InlineData("Total", 0, 0.99, 0.005, 0.02)]
    [InlineData("Total", 1, 0.97, 0.01, 0.02)]
    [InlineData("Total", 2, 0.73, 0.05, 0.03)]
    [InlineData("Net and tax", 0, 0.99, 0.005, 0.02)]
    [InlineData("Net and tax", 1, 0.95, 0.01, 0.02)]
    [InlineData("Net and tax", 2, 0.62, 0.03, 0.03)]
    [InlineData("Invoice number", 0, 0.99, 0.005, 0.01)]
    [InlineData("Invoice number", 1, 0.93, 0.07, 0.01)]
    [InlineData("Invoice number", 2, 0.67, 0.15, 0.04)]
    [InlineData("Title", 0, 0.98, 0.01, 0)]
    [InlineData("Title", 1, 0.97, 0.02, 0)]
    [InlineData("Title", 2, 0.77, 0.15, 0)]
    public void The_readers_keep_their_measured_quality(string field, int noise, double hit, double wrong, double guess)
    {
        var score = Guarded(field, noise);
        output.WriteLine($"{field}, {Noises[noise]}: {score}");
        Assert.True(score.HitRate >= hit && score.WrongRate <= wrong && score.GuessRate <= guess, $"{field}, {Noises[noise]}: {score}");
    }

    [Fact]
    public void Nobody_loses_the_name_they_gave_a_file()
    {
        Assert.Contains(GuardPapers.Value, p => p.IsNamed);
        Assert.Empty(GuardPapers.Value.Where(p => p.FileName.Length > 0 && TitleReader.IsMeaningless(p.FileName) == p.IsNamed).Select(p => p.FileName));
    }

    [Fact]
    public void The_birth_date_of_a_patient_is_never_the_date_of_the_letter()
        => Assert.DoesNotContain(GuardPapers.Value.Where(p => p.Noise < 2), p => DateReader.Read(InputOf(p)) is { } d && p.Dates.Any(x => x.Role == DateRole.Birth && x.Date == d.Date));

    // A scan can turn a letter into anything, and an exception would leave the document without any reading at all.
    [Fact]
    public void No_text_breaks_a_reader()
    {
        var r = new Random(7);
        var words = GuardPapers.Value.Take(200).Select(p => p.Text).Concat(HandwrittenLetters.All.Select(l => l.Text)).SelectMany(t => t.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)).ToArray();
        var paper = GuardPapers.Value.First(IsRead);
        for (var i = 0; i < 4000; i++)
        {
            // half of them words at random, half of them real letters whose lines got mixed up
            var text = i % 2 == 0
                ? string.Concat(Enumerable.Range(0, r.Next(1, 120)).Select(_ => words[r.Next(words.Length)] + (r.Next(5) == 0 ? "\n" : r.Next(12) == 0 ? "" : r.Next(9) == 0 ? "    " : " ")))
                : string.Join('\n', GuardPapers.Value[r.Next(GuardPapers.Value.Count)].Text.Split('\n').OrderBy(_ => r.Next(3)));
            Assert.Null(Record.Exception(() => ReadAll(InputOf(paper) with { Text = text, AddressBlock = null })) is { } broken ? $"{broken}\n{text}" : null);
        }

        foreach (var text in new[] { "", " \n \n", new string('9', 5000), string.Join(' ', Enumerable.Repeat("Rechnungsbetrag 99999999999999999999999,99 €", 2000)), string.Concat(Enumerable.Repeat("1.", 20_000)), string.Concat(Enumerable.Repeat("a-", 20_000)), "Datum: 31.12.9999\nzahlbar innerhalb von 999 Tagen" })
        {
            ReadAll(InputOf(paper) with { Text = text, AddressBlock = null });
        }
    }

    private static void ReadAll(RecognitionInput input)
    {
        var recipient = RecipientReader.Read(input);
        CorrespondentReader.Read(input, recipient);
        InvoiceAmountReader.Read(input.Text);
        TypeReader.Read(input);
        TitleReader.Read(input, "Rechnung", ReferenceReader.Read(input).InvoiceNumber, DateReader.Read(input)?.Date);
    }

    // ----- the recipient ----------------------------------------------------------------------------------

    // The rules may use what the letter says; what only earlier letters could tell (a person at a company's address, a customer number) is for the learning, and what nothing
    // tells stays open. The limits are what the plan asked for.
    [RecipientTheory]
    [InlineData(0, 0.97, 0.005)]
    [InlineData(1, 0.92, 0.01)]
    [InlineData(2, 0.65, 0.02)]
    public void The_recipient_is_found_when_the_letter_names_one(int noise, double hit, double wrong)
    {
        var results = GuardPapers.Value.Where(p => p.Noise == noise && p.Evidence == Evidence.Text).Select(p => (Paper: p, Result: RecipientOf(p, withAddressBlock: true))).ToList();
        var score = Score.Of(results.Select(r => r.Result.Outcome));
        output.WriteLine($"Recipient, {Noises[noise]}: {score}");
        foreach (var (paper, result) in results.Where(r => r.Result.Outcome == Outcome.Wrong).Take(5)) { output.WriteLine($"{paper.Case}, wanted {paper.RecipientId}: {result.Found}\n{paper.Text}\n"); }
        Assert.True(score.HitRate >= hit && score.WrongRate <= wrong, $"Recipient, {Noises[noise]}: {score}");
    }

    [RecipientFact]
    public void A_letter_that_names_nobody_gets_no_recipient()
    {
        foreach (var evidence in new[] { Evidence.None, Evidence.LearnedOnly })
        {
            var score = Score.Of(GuardPapers.Value.Where(p => p.Evidence == evidence).Select(p => RecipientOf(p, withAddressBlock: true).Outcome));
            output.WriteLine($"Recipient, {evidence}: {score}");
            Assert.True(score.GuessRate <= 0.02, $"Recipient, {evidence}: {score}");
        }
    }

    [RecipientFact]
    public void The_own_company_is_never_the_correspondent_of_its_invoice()
    {
        foreach (var paper in GuardPapers.Value.Where(p => p.IsOutgoing))
        {
            var own = Profiles.Select((p, i) => new NamedCandidate(9000 + i, p.Name));
            var input = InputOf(paper) with { Correspondents = [.. Correspondents, .. own] };
            var reading = CorrespondentReader.Read(input, RecipientReader.Read(input));
            Assert.False(reading?.CorrespondentId >= 9000 || (reading?.NewName is { } name && Profiles.Any(p => p.Names.Contains(name, StringComparer.OrdinalIgnoreCase))), $"{reading?.CorrespondentId} {reading?.NewName}\n{paper.Text}");
        }
    }

    /// <summary>The recipient reader comes from another package; as long as it says nothing about the plainest letter to a company, there is nothing to measure.</summary>
    private static bool RecipientReaderAnswers { get; } = RecipientReader.Read(InputOf(Write(RecipientCase.CompanyPlain, 0, new Random(1)))) is not null;

    private const string NoReader = "RecipientReader.Read gives no recipient yet";

    private sealed class RecipientFactAttribute : FactAttribute
    {
        public RecipientFactAttribute() { if (!RecipientReaderAnswers) { Skip = NoReader; } }
    }

    private sealed class RecipientTheoryAttribute : TheoryAttribute
    {
        public RecipientTheoryAttribute() { if (!RecipientReaderAnswers) { Skip = NoReader; } }
    }

    // ----- the tables -------------------------------------------------------------------------------------

    [Fact]
    public void Sweep()
    {
        var path = Environment.GetEnvironmentVariable("MATPAPER_RECOGNITION_BENCH");
        if (string.IsNullOrEmpty(path)) { return; }

        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var papers = Enumerable.Range(201, 5).SelectMany(s => Papers(s, 1200)).ToList();
        var report = new StringBuilder();
        var failures = new StringBuilder();

        void Table(Field field)
        {
            var (title, where, read, before, by) = field;
            var asked = papers.Where(where).ToList();
            var results = asked.Select(p => (Paper: p, Result: read(p))).ToList();
            report.AppendLine($"### {title}").AppendLine();
            report.AppendLine("| | Hit | Wrong | Silent | Guess (nothing to find) | Merit | Letters |").AppendLine("|---|---|---|---|---|---|---|");
            void Row(string name, Score s) => report.AppendLine($"| {name} | {P(s.HitRate)} | {P(s.WrongRate)} | {(s.Known == 0 ? "-" : P((double)s.Silent / s.Known))} | {(s.Unknown == 0 ? "-" : P(s.GuessRate))} | {s.Merit:0.00} | {s.Known + s.Unknown} |");
            foreach (var noise in new[] { 0, 1, 2 })
            {
                if (before is not null) { Row(Noises[noise] + ", before", Score.Of(asked.Where(p => p.Noise == noise).Select(p => before(p).Outcome))); }
                Row(before is null ? Noises[noise] : $"**{Noises[noise]}, now**", Score.Of(results.Where(x => x.Paper.Noise == noise).Select(x => x.Result.Outcome)));
            }

            if (by is not null)
            {
                foreach (var group in results.GroupBy(x => by(x.Paper)).OrderBy(g => g.Key, StringComparer.Ordinal)) { Row(group.Key, Score.Of(group.Select(x => x.Result.Outcome))); }
            }

            report.AppendLine();
            foreach (var (paper, result) in results.Where(x => x.Result.Outcome is Outcome.Wrong or Outcome.Guess || (x.Result.Outcome == Outcome.Silent && x.Paper.Noise < 2)).Take(60))
            {
                failures.AppendLine($"##### {title} | {result.Outcome} | noise {paper.Noise} | {paper.Kind} | {paper.Case} | {paper.DateCase} | file {paper.FileName}")
                    .AppendLine($"found: {result.Found}").AppendLine($"truth: date {paper.Date:yyyy-MM-dd}, type {paper.TypeName}, number {paper.Number}, total {paper.Gross} = {paper.Net} + {paper.Tax}, title {string.Join(" & ", paper.TitleMust.Select(g => string.Join("/", g)))}")
                    .AppendLine(paper.Text).AppendLine();
            }
        }

        foreach (var field in Fields) { Table(field); }
        if (RecipientReaderAnswers)
        {
            Table(new("Recipient (address field handed over in every other letter)", _ => true, p => RecipientOf(p, true), By: p => $"{p.Case} ({p.Evidence})"));
            Table(new("Recipient, from the text alone", _ => true, p => RecipientOf(p, false)));
        }

        ByHand(report, failures);
        report.AppendLine("### The letters of the guard").AppendLine();
        foreach (var field in Fields) { for (var noise = 0; noise < 3; noise++) { report.AppendLine($"- {field.Name}, {Noises[noise]}: {Guarded(field.Name, noise)}"); } }
        File.WriteAllText(path, report.ToString());
        File.WriteAllText(path + ".failures.txt", failures.ToString());
        output.WriteLine(report.ToString());
    }

    /// <summary>The letters written by hand, as they are and scanned ten times each way.</summary>
    private static void ByHand(StringBuilder report, StringBuilder failures)
    {
        report.AppendLine($"### {HandwrittenLetters.All.Count} letters written by hand").AppendLine().AppendLine("| | " + string.Join(" | ", Noises) + " |").AppendLine("|---|---|---|---|");
        var outcomes = new Dictionary<(string Field, int Noise), List<Outcome>>();
        var fields = new List<string>();
        for (var noise = 0; noise < 3; noise++)
        {
            foreach (var letter in HandwrittenLetters.All)
            {
                for (var run = 0; run < (noise == 0 ? 1 : 10); run++)
                {
                    var input = letter.Input with { Text = Scan(letter.Text.Replace("\r", ""), noise, new Random(run * 100 + noise)) };
                    var date = DateReader.Read(input);
                    var type = TypeReader.Read(input) is { } t ? Household.Types.Single(x => x.Id == t.TypeId).Name : null;
                    var reference = ReferenceReader.Read(input);
                    var title = TitleReader.Read(input, type, reference.InvoiceNumber, date?.Date)?.Title;
                    var amount = InvoiceAmountReader.Read(input.Text);

                    void Add(string field, object? truth, object? found)
                    {
                        if (!fields.Contains(field)) { fields.Add(field); }
                        var outcome = truth is null ? (found is null ? Outcome.RightlySilent : Outcome.Guess) : found is null ? Outcome.Silent : truth.Equals(found) ? Outcome.Hit : Outcome.Wrong;
                        if (!outcomes.TryGetValue((field, noise), out var list)) { outcomes[(field, noise)] = list = []; }
                        list.Add(outcome);
                        if (outcome is Outcome.Wrong or Outcome.Guess) { failures.AppendLine($"##### By hand | {field} | noise {noise} | {letter.Name}: wanted {truth ?? "nothing"}, found {found}"); }
                    }

                    Add("Date", letter.Date, date?.Date.ToString("yyyy-MM-dd"));
                    Add("Type", letter.Type, type);
                    if (letter.Title.Length > 0) { Add("Title", string.Join(" ", letter.Title), title is not null && letter.Title.All(w => Words(title).Any(x => IsAlike(x, w)) || title.Contains(w, StringComparison.OrdinalIgnoreCase)) ? string.Join(" ", letter.Title) : title); }
                    if (!letter.HasNoTotal)
                    {
                        Add("Total", (decimal?)letter.Gross, amount?.Gross);
                        Add("Net and tax", letter.Net is { } net ? ((decimal)net, (decimal)letter.Tax!) : null, amount is { Net: { } n, Tax: { } x } ? (n, x) : null);
                    }

                    Add("Invoice number", letter.Number, reference.InvoiceNumber);
                    Add("Due date", letter.Due, reference.DueDate?.ToString("yyyy-MM-dd"));
                    Add("IBAN of the seller", letter.Iban, reference.SellerIban);
                    Add("VAT id of the seller", letter.VatId, reference.SellerVatId);
                }
            }
        }

        foreach (var field in fields)
        {
            report.AppendLine($"| {field} | {string.Join(" | ", Enumerable.Range(0, 3).Select(noise => Score.Of(outcomes[(field, noise)])).Select(s => $"{P(s.HitRate)} / {P(s.WrongRate)} / {(s.Unknown == 0 ? "-" : P(s.GuessRate))}"))} |");
        }

        report.AppendLine();
    }

    private static string P(double value) => value.ToString("0.0 %", CultureInfo.InvariantCulture);
}
