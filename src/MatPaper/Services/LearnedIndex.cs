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
public sealed record LearnedMatch(
    long CorrespondentId,
    long? DocumentTypeId,
    long SimilarDocumentId,
    string SimilarTitle,
    double Similarity,
    int SharedKeys);

/// <summary>
/// The learning of the inbox, without a database: the documents the user has taken over, and for a new document the correspondent
/// of those it resembles. "Resembles" is the cosine of the word sets weighted by rarity (a word every letter has - "Rechnung", the
/// user's own street - counts little, the sender's product names and footer count much), plus the sender's identifiers: an IBAN or
/// a customer number that only ever came with one correspondent is a strong hint, one that came with several (the user's own IBAN
/// on a direct debit) is none. It answers only when one correspondent clearly wins; otherwise the old rules decide.
/// </summary>
public sealed class LearnedIndex
{
    /// <summary>A near twin: the same correspondent on its own, and the type of that twin too.</summary>
    public const double SureSimilarity = 0.5;

    /// <summary>With an identifier of the correspondent, a weaker likeness is enough.</summary>
    public const double KeySimilarity = 0.2;

    /// <summary>The type of the earlier document is taken only from a very close twin (a contract and an invoice of one sender differ).</summary>
    public const double TypeSimilarity = 0.6;

    /// <summary>The winner must lead the next correspondent by this much.</summary>
    public const double Margin = 0.1;

    public static readonly LearnedIndex Empty = new(Array.Empty<LearnedEntry>());

    private readonly LearnedEntry[] _entries;
    private readonly double[] _norms;
    private readonly Dictionary<string, List<int>> _postings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<long>> _keyOwners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<int>> _keyEntries = new(StringComparer.Ordinal);

    public LearnedIndex(IEnumerable<LearnedEntry> entries)
    {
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
        var sure = top.Similarity >= SureSimilarity
            || (top.SharedKeys >= 1 && top.Similarity >= KeySimilarity)
            || top.SharedKeys >= 2;
        if (!sure || top.Score - runnerUp < Margin - 1e-9)
        {
            return null;
        }

        return new LearnedMatch(
            top.CorrespondentId,
            top.Similarity >= TypeSimilarity ? top.Twin.DocumentTypeId : null,
            top.Twin.Id,
            top.Twin.Title,
            Math.Round(top.Similarity, 3),
            top.SharedKeys);
    }

    /// <summary>One correspondent the earlier documents point to: its most similar document (the twin), its identifiers in the new one and the score.</summary>
    public sealed record Candidate(long CorrespondentId, double Similarity, int SharedKeys, double Score, LearnedEntry Twin);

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

        // per correspondent: its most similar document, and how many of its documents are near twins (the votes)
        var best = new Dictionary<long, (double Similarity, int Entry, int Twins)>();
        foreach (var (i, dot) in dots)
        {
            if (!Usable(i) || _norms[i] == 0 || queryNorm == 0) { continue; }
            var similarity = dot / (_norms[i] * queryNorm);
            var c = _entries[i].CorrespondentId;
            var isTwin = similarity >= SureSimilarity ? 1 : 0;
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
        foreach (var key in print.Keys)
        {
            if (!_keyOwners.TryGetValue(key, out var owners) || owners.Count != 1) { continue; }
            var entry = _keyEntries[key].Where(Usable).DefaultIfEmpty(-1).First();
            if (entry < 0) { continue; }
            var c = owners.First();
            var hit = keyHits.GetValueOrDefault(c, (0, entry));
            keyHits[c] = (hit.Item1 + 1, hit.Item2);
        }

        return best.Keys.Union(keyHits.Keys)
            .Select(c =>
            {
                var hasText = best.TryGetValue(c, out var b);
                var hasKeys = keyHits.TryGetValue(c, out var k);
                var similarity = hasText ? b.Similarity : 0;
                var keys = hasKeys ? k.Count : 0;
                // an identifier of this correspondent alone weighs a lot; every further near twin is a vote (a mistake once is outvoted)
                var votes = hasText ? Math.Clamp(b.Twins - 1, 0, 3) : 0;
                return new Candidate(c, similarity, keys, similarity + 0.3 * Math.Min(keys, 2) + 0.1 * votes, _entries[hasText ? b.Entry : k.Entry]);
            })
            .OrderByDescending(s => s.Score)
            .ToList();
    }

    /// <summary>Rarity of a term among the learned documents: ln(1 + (N+1)/(df+1)); smooth, so a handful of documents already work.</summary>
    private double Weight(string term)
    {
        var df = _postings.TryGetValue(term, out var list) ? list.Count : 0;
        return Math.Log(1 + (_entries.Length + 1.0) / (df + 1.0));
    }
}
