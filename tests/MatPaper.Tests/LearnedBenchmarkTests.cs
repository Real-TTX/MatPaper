using System.Globalization;
using System.Text;
using MatPaper.Services;
using MatPaper.Tests.Support;
using Xunit.Abstractions;
using static MatPaper.Tests.Support.SyntheticLetters;

namespace MatPaper.Tests;

/// <summary>
/// How well the learning of the inbox does on an invented household's mail (<see cref="SyntheticLetters"/>): how often a new letter of
/// a known sender gets its correspondent (hit), the wrong one (wrong) or none (silent), and how often a letter of a sender never seen
/// before gets one anyway (false alarm). The guard test keeps the limits in use at least as good as measured (docs/RECOGNITION.md); the
/// sweep, which tries other limits and writes the tables of docs/RECOGNITION.md, runs only on request:
/// <c>MATPAPER_LEARNED_BENCH=report.md dotnet test --filter LearnedBenchmark</c>.
/// </summary>
public sealed class LearnedBenchmarkTests(ITestOutputHelper output)
{
    public sealed record Outcome(int Known, int Hit, int Wrong, int Unknown, int FalseAlarm, int TypeGiven, int TypeRight)
    {
        public int Silent => Known - Hit - Wrong;
        public double HitRate => Known == 0 ? 0 : (double)Hit / Known;
        public double WrongRate => Known == 0 ? 0 : (double)Wrong / Known;
        public double FalseAlarmRate => Unknown == 0 ? 0 : (double)FalseAlarm / Unknown;
        public double TypePrecision => TypeGiven == 0 ? 1 : (double)TypeRight / TypeGiven;

        /// <summary>Of all suggestions made, the share that is wrong (a wrong sender of a known one, or any for an unknown one).</summary>
        public double MistakeShare => Hit + Wrong + FalseAlarm == 0 ? 0 : (double)(Wrong + FalseAlarm) / (Hit + Wrong + FalseAlarm);

        public static Outcome operator +(Outcome a, Outcome b) => new(a.Known + b.Known, a.Hit + b.Hit, a.Wrong + b.Wrong,
            a.Unknown + b.Unknown, a.FalseAlarm + b.FalseAlarm, a.TypeGiven + b.TypeGiven, a.TypeRight + b.TypeRight);

        public static readonly Outcome Zero = new(0, 0, 0, 0, 0, 0, 0);
    }

    private sealed record Probe(Letter Letter, DocumentFingerprint Print, bool Known);

    private sealed record Scenario(string Name, List<LearnedEntry> Training, List<Probe> Probes);

    /// <summary>The noise of the archive: most letters born digital or scanned well, one in five a poor scan.</summary>
    private static int MixedNoise(Random r)
    {
        var x = r.NextDouble();
        return x < 0.5 ? 0 : x < 0.8 ? 1 : 2;
    }

    /// <summary>
    /// One household: <paramref name="perSender"/> earlier letters of every known sender (null = between 1 and 8, as in a real
    /// archive), then four new letters of every sender, known or not, one of each noise level and one at random.
    /// </summary>
    private static Scenario Build(int seed, int? perSender)
    {
        var r = new Random(seed);
        var training = new List<LearnedEntry>();
        var probes = new List<Probe>();
        long id = 0;
        foreach (var sender in Senders())
        {
            if (sender.Known)
            {
                var count = perSender ?? r.Next(1, 9);
                foreach (var letter in LettersOf(sender, count, r, _ => MixedNoise(r)))
                {
                    training.Add(new LearnedEntry(++id, sender.Id, letter.TypeId, 1, false, $"{sender.Name} {letter.Kind}", DocumentFingerprint.From(letter.Text)));
                }
            }
        }

        foreach (var sender in Senders())
        {
            foreach (var letter in LettersOf(sender, 4, r, i => i < 3 ? i : MixedNoise(r)))
            {
                probes.Add(new Probe(letter, DocumentFingerprint.From(letter.Text), sender.Known));
            }
        }

        return new Scenario(perSender is int k ? $"{k} per sender" : "1-8 per sender", training, probes);
    }

    private static Outcome Evaluate(Scenario scenario, LearnedThresholds limits, Func<Probe, bool>? where = null)
    {
        var index = new LearnedIndex(scenario.Training, limits);
        int known = 0, hit = 0, wrong = 0, unknown = 0, falseAlarm = 0, typeGiven = 0, typeRight = 0;
        foreach (var probe in scenario.Probes)
        {
            if (where is not null && !where(probe)) { continue; }
            var match = index.Match(probe.Print);
            if (probe.Known)
            {
                known++;
                if (match is null) { continue; }
                if (match.CorrespondentId == probe.Letter.SenderId) { hit++; } else { wrong++; }
            }
            else
            {
                unknown++;
                if (match is not null) { falseAlarm++; }
            }

            if (match?.DocumentTypeId is long type)
            {
                typeGiven++;
                if (type == probe.Letter.TypeId && match.CorrespondentId == probe.Letter.SenderId) { typeRight++; }
            }
        }

        return new Outcome(known, hit, wrong, unknown, falseAlarm, typeGiven, typeRight);
    }

    private static readonly int[] Seeds = [1, 2, 3, 4, 5];

    private static readonly int?[] Archives = [1, 2, 3, 6, null];

    private static Outcome Run(LearnedThresholds limits, int? perSender, IEnumerable<int> seeds, Func<Probe, bool>? where = null)
        => seeds.Select(s => Evaluate(Build(s * 101 + (perSender ?? 0), perSender), limits, where)).Aggregate(Outcome.Zero, (a, b) => a + b);

    /// <summary>The limits in use stay as good as measured (docs/RECOGNITION.md): few mistakes, and most letters of a known sender found.</summary>
    [Fact]
    public void The_limits_in_use_keep_their_measured_quality()
    {
        var limits = LearnedThresholds.Default;
        var mixed = Run(limits, null, [1, 2]);
        var one = Run(limits, 1, [1, 2]);
        output.WriteLine($"1-8: {Describe(mixed)}");
        output.WriteLine($"1:   {Describe(one)}");

        // measured on these two households: hit 77.2 %, wrong 0.9 %, false alarm 3.1 %, type 97.3 %; one letter: hit 61.6 %, no mistake
        Assert.True(mixed.WrongRate <= 0.015, $"wrong {mixed.WrongRate:P1}");
        Assert.True(mixed.FalseAlarmRate <= 0.05, $"false alarms {mixed.FalseAlarmRate:P1}");
        Assert.True(mixed.HitRate >= 0.72, $"hits {mixed.HitRate:P1}");
        Assert.True(mixed.TypePrecision >= 0.95, $"types {mixed.TypePrecision:P1}");
        Assert.True(one.WrongRate <= 0.01, $"wrong with one letter {one.WrongRate:P1}");
        Assert.True(one.FalseAlarmRate <= 0.02, $"false alarms with one letter {one.FalseAlarmRate:P1}");
        Assert.True(one.HitRate >= 0.55, $"hits with one letter {one.HitRate:P1}");
    }

    [Fact]
    public void The_synthetic_letters_carry_what_the_learning_reads()
    {
        var senders = Senders();
        Assert.True(senders.Count >= 35);
        Assert.Contains(senders, s => !s.Known);
        foreach (var sender in senders)
        {
            var letter = LettersOf(sender, 1, new Random(1), _ => 0)[0];
            var keys = DocumentFingerprint.From(letter.Text).Keys;
            Assert.Single(DocumentFingerprint.From("IBAN " + sender.Iban).Keys, "iban:" + sender.Iban.Replace(" ", string.Empty));
            // the first letter of every sender has at least one identifier of its own (a domain, an IBAN, a customer number …)
            Assert.Contains(keys, k => !k.EndsWith("DE89370400440532013000", StringComparison.Ordinal));
        }
    }

    /// <summary>The sweep behind docs/RECOGNITION.md: every combination of limits on every archive size, written as Markdown.</summary>
    [Fact]
    public void Sweep()
    {
        var path = Environment.GetEnvironmentVariable("MATPAPER_LEARNED_BENCH");
        if (string.IsNullOrEmpty(path)) { return; }

        var report = new StringBuilder();
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var scenarios = Archives.SelectMany(k => Seeds.Select(s => (k, Scenario: Build(s * 101 + (k ?? 0), k)))).ToList();
        var probes = scenarios.Count(x => x.k is null) == 0 ? 0 : scenarios.Where(x => x.k is null).Sum(x => x.Scenario.Probes.Count);

        Outcome On(LearnedThresholds limits, int? k, Func<Probe, bool>? where = null)
            => scenarios.Where(x => x.k == k).Select(x => Evaluate(x.Scenario, limits, where)).Aggregate(Outcome.Zero, (a, b) => a + b);

        report.AppendLine($"Senders: {Senders().Count} ({Senders().Count(s => s.Known)} known, {Senders().Count(s => !s.Known)} new), seeds: {Seeds.Length}, probes per archive size: {probes}");
        report.AppendLine();

        // 1. the limits in use, per archive size - and without the rule that another sender's identifiers speak against a candidate
        var d = LearnedThresholds.Default;
        foreach (var (title, limits) in new[] { ($"Limits in use (sure {d.Sure}, key {d.Key}, margin {d.Margin}, type {d.Type})", d), ("The same without the contradiction rule", d with { Conflicts = false }), ("Before this measurement (sure 0.5, key 0.2, no contradiction rule)", d with { Sure = 0.5, Key = 0.2, Conflicts = false }) })
        {
            report.AppendLine($"### {title}");
            report.AppendLine();
            report.AppendLine("| Earlier letters per sender | Hit | Wrong | Silent | False alarm (new sender) | Wrong share of suggestions | Type right |");
            report.AppendLine("|---|---|---|---|---|---|---|");
            foreach (var k in Archives)
            {
                var o = On(limits, k);
                report.AppendLine($"| {(k?.ToString() ?? "1-8")} | {P(o.HitRate)} | {P(o.WrongRate)} | {P((double)o.Silent / o.Known)} | {P(o.FalseAlarmRate)} | {P(o.MistakeShare)} | {P(o.TypePrecision)} |");
            }

            report.AppendLine();
        }

        report.AppendLine("### Limits in use, by scan quality (1-8 per sender)");
        report.AppendLine();
        report.AppendLine("| Scan | Hit | Wrong | False alarm |");
        report.AppendLine("|---|---|---|---|");
        foreach (var level in new[] { 0, 1, 2 })
        {
            var o = On(LearnedThresholds.Default, null, p => p.Letter.Noise == level);
            report.AppendLine($"| {(level switch { 0 => "born digital", 1 => "good scan", _ => "poor scan" })} | {P(o.HitRate)} | {P(o.WrongRate)} | {P(o.FalseAlarmRate)} |");
        }

        report.AppendLine();
        report.AppendLine("### Limits in use, by family (1-8 per sender)");
        report.AppendLine();
        report.AppendLine("| Family | Hit | Wrong | False alarm |");
        report.AppendLine("|---|---|---|---|");
        foreach (var family in Senders().Select(s => s.Family).Distinct())
        {
            var o = On(LearnedThresholds.Default, null, p => p.Letter.Family == family);
            report.AppendLine($"| {family} | {P(o.HitRate)} | {P(o.WrongRate)} | {(o.Unknown == 0 ? "–" : P(o.FalseAlarmRate))} |");
        }

        // 2. the grid
        var grid = new List<(LearnedThresholds Limits, Outcome Mixed, Outcome One)>();
        foreach (var sure in new[] { 0.3, 0.35, 0.4, 0.45, 0.5, 0.55, 0.6, 0.65, 0.7 })
        foreach (var key in new[] { 0.05, 0.1, 0.15, 0.2, 0.25, 0.3 })
        foreach (var margin in new[] { 0.05, 0.1, 0.15, 0.2, 0.25 })
        {
            if (key > sure) { continue; }
            var limits = new LearnedThresholds(sure, key, LearnedIndex.TypeSimilarity, margin);
            grid.Add((limits, On(limits, null), On(limits, 1)));
        }

        report.AppendLine();
        report.AppendLine("### Grid (1-8 per sender; one letter per sender alongside), ordered by hits less three times the mistakes (a wrong correspondent costs the user more than an empty field), the best 25");
        report.AppendLine();
        report.AppendLine("| Sure | Key | Margin | Hit | Wrong | False alarm | Hit (1) | Wrong (1) | False alarm (1) | Merit |");
        report.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
        foreach (var g in grid
                     .OrderByDescending(g => Merit(g.Mixed) + Merit(g.One))
                     .Take(25))
        {
            report.AppendLine($"| {g.Limits.Sure} | {g.Limits.Key} | {g.Limits.Margin} | {P(g.Mixed.HitRate)} | {P(g.Mixed.WrongRate)} | {P(g.Mixed.FalseAlarmRate)} | {P(g.One.HitRate)} | {P(g.One.WrongRate)} | {P(g.One.FalseAlarmRate)} | {Merit(g.Mixed) + Merit(g.One):0.000} |");
        }

        // 3. the type
        report.AppendLine();
        report.AppendLine("### Type from a twin (1-8 per sender)");
        report.AppendLine();
        report.AppendLine("| Type limit | Types given | Right |");
        report.AppendLine("|---|---|---|");
        foreach (var type in new[] { 0.4, 0.5, 0.6, 0.7, 0.8 })
        {
            var o = On(LearnedThresholds.Default with { Type = type }, null);
            report.AppendLine($"| {type} | {o.TypeGiven} | {P(o.TypePrecision)} |");
        }

        File.WriteAllText(path, report.ToString());
        output.WriteLine(report.ToString());
    }

    /// <summary>Hits less three times the mistakes, with a false alarm counted like a wrong correspondent.</summary>
    private static double Merit(Outcome o) => (o.Hit - 3.0 * (o.Wrong + o.FalseAlarm)) / (o.Known + o.Unknown);

    private static string Describe(Outcome o)
        => $"hit {P(o.HitRate)}, wrong {P(o.WrongRate)}, silent {P((double)o.Silent / o.Known)}, false alarm {P(o.FalseAlarmRate)}, type {P(o.TypePrecision)} ({o.Known} known, {o.Unknown} new)";

    private static string P(double value) => value.ToString("0.0 %", CultureInfo.InvariantCulture);
}
