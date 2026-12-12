namespace MatPaper.Services;

/// <summary>A document the user has taken over from the inbox: what it looked like and what the user gave it.</summary>
public sealed record LearnedEntry(
    long Id,
    long CorrespondentId,
    long? DocumentTypeId,
    long? OwnerId,
    bool IsCommon,
    string Title,
    DocumentFingerprint Print);

/// <summary>What the inbox learned for a new document: the correspondent (and, for a near twin, the type) of the earlier documents it resembles.</summary>
/// <param name="Similarity">The text similarity to the most similar earlier document of that correspondent, 0 … 1.</param>
/// <param name="SharedKeys">How many identifiers of that correspondent alone (IBAN, VAT id, customer number …) the document carries.</param>
/// <param name="Supporting">How many earlier documents of that correspondent back the answer: those alike (at least the key similarity) and those with one of its identifiers.</param>
/// <param name="KeyKinds">The kinds of those identifiers as in <see cref="DocumentFingerprint.Keys"/> (<c>iban</c>, <c>vat</c>, <c>tax</c>, <c>web</c>, <c>ref</c>), each once.</param>
public sealed record LearnedMatch(
    long CorrespondentId,
    long? DocumentTypeId,
    long SimilarDocumentId,
    string SimilarTitle,
    double Similarity,
    int SharedKeys,
    int Supporting = 1,
    IReadOnlyList<string>? KeyKinds = null);

/// <summary>When the learning answers: the limits of <see cref="LearnedIndex"/>, apart so that a benchmark can try others.</summary>
/// <param name="Sure">A near twin: the same correspondent on its own.</param>
/// <param name="Key">With an identifier of the correspondent, a weaker likeness is enough.</param>
/// <param name="Type">The type of the earlier document is taken only from a very close twin.</param>
/// <param name="Margin">The winner must lead the next correspondent by this much.</param>
/// <param name="Conflicts">Another sender's VAT id, tax number or domain in the letter speaks against a correspondent (off only to measure what it brings).</param>
public sealed record LearnedThresholds(
    double Sure = LearnedIndex.SureSimilarity,
    double Key = LearnedIndex.KeySimilarity,
    double Type = LearnedIndex.TypeSimilarity,
    double Margin = LearnedIndex.Margin,
    bool Conflicts = true)
{
    public static readonly LearnedThresholds Default = new();
}

/// <summary>
/// The learning of the inbox, without a database: the documents the user has taken over, and for a new document the correspondent
/// of those it resembles. "Resembles" is the cosine of the word sets weighted by rarity (a word every letter has - "Rechnung", the
/// user's own street - counts little, the sender's product names and footer count much), plus the sender's identifiers: an IBAN or
/// a customer number that only ever came with one correspondent is a strong hint, one that came with several (the user's own IBAN
/// on a direct debit) is none. It answers only when one correspondent clearly wins; otherwise the old rules decide.
/// The limits are measured on a synthetic set of letters (docs/LEARNING.md, <c>LearnedBenchmarkTests</c>).
/// </summary>
public sealed class LearnedIndex
{
    /// <summary>A near twin: the same correspondent on its own, and the type of that twin too.</summary>
    public const double SureSimilarity = 0.6;

    /// <summary>With an identifier of the correspondent, a weaker likeness is enough.</summary>
    public const double KeySimilarity = 0.1;

    /// <summary>The type of the earlier document is taken only from a very close twin (a contract and an invoice of one sender differ).</summary>
    public const double TypeSimilarity = 0.6;

    /// <summary>The winner must lead the next correspondent by this much.</summary>
    public const double Margin = 0.1;

    public static readonly LearnedIndex Empty = new(Array.Empty<LearnedEntry>());

    private readonly LearnedThresholds _limits;
    private readonly LearnedEntry[] _entries;
    private readonly double[] _norms;
    private readonly Dictionary<string, List<int>> _postings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<long>> _keyOwners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<int>> _keyEntries = new(StringComparer.Ordinal);
    private readonly Dictionary<long, HashSet<string>> _distinctKinds = new();

    public LearnedIndex(IEnumerable<LearnedEntry> entries, LearnedThresholds? thresholds = null)
    {
        _limits = thresholds ?? LearnedThresholds.Default;
        _entries = entries.ToArray();
        for (var i = 0; i < _entries.Length; i++)
        {
            foreach (var term in _entries[i].Print.Terms)
            {
                if (!_postings.TryGetValue(term, out var list)) { _postings[term] = list = new List<int>(); }
                list.Add(i);
            }

            foreach (var key in _entries[i].Print.Keys)
            {
                if (!_keyOwners.TryGetValue(key, out var owners)) { _keyOwners[key] = owners = new HashSet<long>(); }
                owners.Add(_entries[i].CorrespondentId);
                if (!_keyEntries.TryGetValue(key, out var list)) { _keyEntries[key] = list = new List<int>(); }
                list.Add(i);
            }
        }

        foreach (var (key, owners) in _keyOwners)
        {
            if (owners.Count != 1) { continue; }
            var c = owners.First();
            if (!_distinctKinds.TryGetValue(c, out var kinds)) { _distinctKinds[c] = kinds = new HashSet<string>(StringComparer.Ordinal); }
            kinds.Add(key[..key.IndexOf(':')]);
        }

        _norms = new double[_entries.Length];
        for (var i = 0; i < _entries.Length; i++)
        {
            double sum = 0;
            foreach (var term in _entries[i].Print.Terms)
            {
                var w = Weight(term);
                sum += w * w;
            }

            _norms[i] = Math.Sqrt(sum);
        }
    }

    public int Count => _entries.Length;

    /// <summary>
    /// The correspondent the earlier documents suggest for <paramref name="print"/>, or null when none clearly wins.
    /// <paramref name="visible"/> limits the documents learned from (the owner's own and the common ones);
    /// <paramref name="exceptId"/> leaves out the document itself when it is analysed again.
    /// </summary>
    public LearnedMatch? Match(DocumentFingerprint print, Func<LearnedEntry, bool>? visible = null, long? exceptId = null)
    {
        var ranking = Rank(print, visible, exceptId);
        if (ranking.Count == 0)
        {
            return null;
        }

        var top = ranking[0];
        var runnerUp = ranking.Count > 1 ? ranking[1].Score : 0;
        // a letter that names another sender (its VAT id, its domain) is no twin, however alike the text: then only own identifiers decide
        var sure = (top.Similarity >= _limits.Sure && top.Conflicts == 0)
            || (top.SharedKeys >= 1 && top.Similarity >= _limits.Key && top.SharedKeys > top.Conflicts)
            || top.SharedKeys >= 2 + top.Conflicts;
        if (!sure || top.Score - runnerUp < _limits.Margin - 1e-9)
        {
            return null;
        }

        return new LearnedMatch(
            top.CorrespondentId,
            top.Similarity >= _limits.Type ? top.Twin.DocumentTypeId : null,
            top.Twin.Id,
            top.Twin.Title,
            Math.Round(top.Similarity, 3),
            top.SharedKeys,
            Math.Max(1, top.Supporting),
            top.KeyKinds);
    }

    /// <summary>
    /// One correspondent the earlier documents point to: its most similar document (the twin), its identifiers in the new one, the
    /// score, and what backs it - how many of its documents are alike or share an identifier, and the kinds of those identifiers.
    /// </summary>
    public sealed record Candidate(
        long CorrespondentId, double Similarity, int SharedKeys, double Score, LearnedEntry Twin, int Supporting, IReadOnlyList<string> KeyKinds,
        int Conflicts = 0);

    /// <summary>Every correspondent the earlier documents point to, the best first: the evidence <see cref="Match"/> decides on.</summary>
    public IReadOnlyList<Candidate> Rank(DocumentFingerprint print, Func<LearnedEntry, bool>? visible = null, long? exceptId = null)
    {
        if (_entries.Length == 0 || print.IsEmpty)
        {
            return Array.Empty<Candidate>();
        }

        bool Usable(int i) => _entries[i].Id != exceptId && (visible is null || visible(_entries[i]));

        // the dot products, over the terms the document shares with each earlier one
        var dots = new Dictionary<int, double>();
        double queryNorm = 0;
        foreach (var term in print.Terms)
        {
            var w = Weight(term);
            queryNorm += w * w;
            if (!_postings.TryGetValue(term, out var list)) { continue; }
            foreach (var i in list)
            {
                dots[i] = dots.GetValueOrDefault(i) + w * w;
            }
        }

        queryNorm = Math.Sqrt(queryNorm);

        // the documents that back each correspondent: alike, or with one of its identifiers (what the inbox shows as the reason)
        var backing = new Dictionary<long, HashSet<int>>();
        void Back(long c, int i)
        {
            if (!backing.TryGetValue(c, out var set)) { backing[c] = set = new HashSet<int>(); }
            set.Add(i);
        }

        // per correspondent: its most similar document, and how many of its documents are near twins (the votes)
        var best = new Dictionary<long, (double Similarity, int Entry, int Twins)>();
        foreach (var (i, dot) in dots)
        {
            if (!Usable(i) || _norms[i] == 0 || queryNorm == 0) { continue; }
            var similarity = dot / (_norms[i] * queryNorm);
            var c = _entries[i].CorrespondentId;
            if (similarity >= _limits.Key) { Back(c, i); }
            var isTwin = similarity >= _limits.Sure ? 1 : 0;
            if (!best.TryGetValue(c, out var current))
            {
                best[c] = (similarity, i, isTwin);
            }
            else
            {
                best[c] = similarity > current.Similarity ? (similarity, i, current.Twins + isTwin) : current with { Twins = current.Twins + isTwin };
            }
        }

        // identifiers that only one correspondent ever had (among all documents, not just the visible ones)
        var keyHits = new Dictionary<long, (int Count, int Entry)>();
        var keyKinds = new Dictionary<long, List<string>>();
        foreach (var key in print.Keys.Order(StringComparer.Ordinal))
        {
            if (!_keyOwners.TryGetValue(key, out var owners) || owners.Count != 1) { continue; }
            var usable = _keyEntries[key].Where(Usable).ToList();
            if (usable.Count == 0) { continue; }
            var c = owners.First();
            var hit = keyHits.GetValueOrDefault(c, (0, usable[0]));
            keyHits[c] = (hit.Item1 + 1, hit.Item2);
            foreach (var i in usable) { Back(c, i); }
            var kind = key[..key.IndexOf(':')];
            if (!keyKinds.TryGetValue(c, out var kinds)) { keyKinds[c] = kinds = new List<string>(); }
            if (!kinds.Contains(kind)) { kinds.Add(kind); }
        }

        return best.Keys.Union(keyHits.Keys)
            .Select(c =>
            {
                var hasText = best.TryGetValue(c, out var b);
                var hasKeys = keyHits.TryGetValue(c, out var k);
                var similarity = hasText ? b.Similarity : 0;
                var keys = hasKeys ? k.Count : 0;
                var conflicts = _limits.Conflicts ? Conflicts(print, c) : 0;
                // an identifier of this correspondent alone weighs a lot, one of another sender where it has its own as much against it;
                // every further near twin is a vote (a mistake once is outvoted)
                var votes = hasText ? Math.Clamp(b.Twins - 1, 0, 3) : 0;
                return new Candidate(c, similarity, keys, similarity + 0.3 * Math.Min(keys, 2) - 0.3 * Math.Min(conflicts, 2) + 0.1 * votes,
                    _entries[hasText ? b.Entry : k.Entry],
                    backing.TryGetValue(c, out var set) ? set.Count : 0,
                    keyKinds.TryGetValue(c, out var kinds) ? kinds : Array.Empty<string>(),
                    conflicts);
            })
            .OrderByDescending(s => s.Score)
            .ToList();
    }

    /// <summary>
    /// The kinds of identifier that can speak against a correspondent. A VAT id, a tax number, a domain and an IBAN (its check digits
    /// keep a misread one out) name the sender, and an unknown one says "someone else"; the user's own IBANs appear with several
    /// senders and so are never anybody's own. A customer number speaks against one only when it is known as another's: an unknown
    /// one may be a new contract with the same sender, or a misread digit.
    /// </summary>
    private static readonly (string Kind, bool UnknownCounts)[] SenderKinds = [("vat", true), ("tax", true), ("web", true), ("iban", true), ("ref", false)];

    /// <summary>
    /// How many kinds of sender identifier contradict correspondent <paramref name="c"/>: the document carries one of that kind that is
    /// not its own (an unknown one, or another sender's) while its earlier documents carry their own of that kind, and the document
    /// has none of those. Two utilities on the same billing software write the same letter, but never the same VAT id and domain.
    /// </summary>
    private int Conflicts(DocumentFingerprint print, long c)
    {
        var conflicts = 0;
        foreach (var (kind, unknownCounts) in SenderKinds)
        {
            var prefix = kind + ":";
            var foreign = false;
            var own = false;
            foreach (var key in print.Keys)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal)) { continue; }
                var known = _keyOwners.TryGetValue(key, out var owners);
                if (known && owners!.Contains(c)) { own = true; break; }
                if (known || unknownCounts) { foreign = true; }
            }

            if (foreign && !own && _distinctKinds.TryGetValue(c, out var kinds) && kinds.Contains(kind))
            {
                conflicts++;
            }
        }

        return conflicts;
    }

    /// <summary>Rarity of a term among the learned documents: ln(1 + (N+1)/(df+1)); smooth, so a handful of documents already work.</summary>
    private double Weight(string term)
    {
        var df = _postings.TryGetValue(term, out var list) ? list.Count : 0;
        return Math.Log(1 + (_entries.Length + 1.0) / (df + 1.0));
    }
}
