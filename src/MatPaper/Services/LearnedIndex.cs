using System.Runtime.InteropServices;
using MatPaper.Services.Recognition;

namespace MatPaper.Services;

/// <summary>A document the user has taken over from the inbox: what it looked like and what the user gave it.</summary>
/// <param name="CorrespondentId">Null when it has none any more (deleted): then it still tells for whom letters like it are.</param>
/// <param name="RecipientId">Only a recipient a person, the import, a mark or an e-invoice gave it, never one that was only guessed.</param>
/// <param name="TagIds">The tags without those a recipient brought along.</param>
public sealed record LearnedEntry(
    long Id,
    long? CorrespondentId,
    long? DocumentTypeId,
    long? OwnerId,
    bool IsCommon,
    string Title,
    DocumentFingerprint Print,
    long? RecipientId = null,
    long? ProjectId = null,
    IReadOnlyList<long>? TagIds = null);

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

/// <summary>For whom a new document is, by the earlier ones.</summary>
/// <param name="Confidence">0.95: a customer number that always went there … 0.5: only the habit of the correspondent.</param>
/// <param name="Supporting">How many earlier documents speak for it.</param>
/// <param name="KeyKinds">The kinds of identifiers it was known by (<c>ref</c>, <c>iban</c>, <c>vat</c>, <c>tax</c>, <c>mail</c>).</param>
/// <param name="IsHabit">Nothing in the document itself, only that the letters of this correspondent went there.</param>
public sealed record LearnedRecipientMatch(
    long RecipientId,
    double Confidence,
    int Supporting,
    IReadOnlyList<string> KeyKinds,
    long SimilarDocumentId,
    string SimilarTitle,
    bool IsHabit)
{
    /// <summary>Sure enough to be given to a document of the archive nobody looks at again.</summary>
    public const double High = 0.9;
}

/// <summary>A tag most documents of this kind have.</summary>
public sealed record LearnedTag(long TagId, int Count, long SimilarDocumentId);

/// <summary>What else the documents of a correspondent got: the tags most of them have, and the project of the last ones.</summary>
public sealed record LearnedLabels(IReadOnlyList<LearnedTag> Tags, long? ProjectId, int ProjectCount, long? ProjectDocumentId)
{
    public static readonly LearnedLabels None = new([], null, 0, null);
}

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
/// on a direct debit, a mark of a recipient) is none. It answers only when one correspondent clearly wins; otherwise the rules decide.
/// The same documents say for whom a letter is (<see cref="MatchRecipient"/>) and which tags and project its kind gets (<see cref="Labels"/>).
/// The limits are measured on a synthetic set of letters (docs/RECOGNITION.md, <c>LearnedBenchmarkTests</c>).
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

    /// <summary>An identifier belongs to the correspondent of this share of its documents, when the others were filed by mistake.</summary>
    private const double Majority = 0.8;

    private const double TypeSpread = 0.1;
    private const int LabelSample = 12;

    private readonly LearnedThresholds _limits;
    private readonly IReadOnlySet<string> _ownKeys;
    private readonly LearnedEntry[] _entries;
    private readonly double[] _norms;

    // the documents of every term, one after the other in one array: with thousands of documents a list per term would be most of the memory
    private readonly Dictionary<int, int> _termIds = [];
    private readonly int[] _postingStarts;
    private readonly int[] _postings;

    private readonly Dictionary<string, List<int>> _keyEntries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<int>> _mailEntries = new(StringComparer.Ordinal);
    private readonly Dictionary<int, List<int>> _addressEntries = [];
    private readonly Dictionary<long, HashSet<string>> _correspondentKeys = [];
    private readonly Dictionary<long, List<int>> _correspondentEntries = [];

    /// <param name="ownKeys">The marks of the recipients (<see cref="DocumentFingerprint.Keys"/>): never a sender's identifier.</param>
    public LearnedIndex(IEnumerable<LearnedEntry> entries, LearnedThresholds? thresholds = null, IReadOnlySet<string>? ownKeys = null)
    {
        _limits = thresholds ?? LearnedThresholds.Default;
        _ownKeys = ownKeys ?? new HashSet<string>();
        _entries = entries.ToArray();

        var counts = new List<int>();
        foreach (var entry in _entries)
        {
            foreach (var term in entry.Print.Terms)
            {
                ref var id = ref CollectionsMarshal.GetValueRefOrAddDefault(_termIds, term, out var known);
                if (!known)
                {
                    id = counts.Count;
                    counts.Add(0);
                }

                counts[id]++;
            }
        }

        _postingStarts = new int[counts.Count + 1];
        for (var t = 0; t < counts.Count; t++) { _postingStarts[t + 1] = _postingStarts[t] + counts[t]; }
        _postings = new int[_postingStarts[^1]];
        _norms = new double[_entries.Length];
        var next = _postingStarts.AsSpan(0, counts.Count).ToArray();
        for (var i = 0; i < _entries.Length; i++)
        {
            double sum = 0;
            foreach (var term in _entries[i].Print.Terms)
            {
                var id = _termIds[term];
                _postings[next[id]++] = i;
                var w = Weight(counts[id]);
                sum += w * w;
            }

            _norms[i] = Math.Sqrt(sum);
            foreach (var key in _entries[i].Print.Keys) { Add(_keyEntries, key, i); }
            foreach (var mail in _entries[i].Print.Mails) { Add(_mailEntries, mail, i); }
            foreach (var line in _entries[i].Print.Address) { Add(_addressEntries, line, i); }
            if (_entries[i].CorrespondentId is long c)
            {
                Add(_correspondentEntries, c, i);
                if (!_correspondentKeys.TryGetValue(c, out var keys)) { _correspondentKeys[c] = keys = new HashSet<string>(StringComparer.Ordinal); }
                keys.UnionWith(_entries[i].Print.Keys);
            }
        }

        static void Add<TKey>(Dictionary<TKey, List<int>> map, TKey key, int entry) where TKey : notnull
        {
            if (!map.TryGetValue(key, out var list)) { map[key] = list = []; }
            list.Add(entry);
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
        return Decide(Rank(print, visible, exceptId));
    }

    /// <summary>The first of a <see cref="Rank"/>, when it is sure enough and clearly ahead.</summary>
    public LearnedMatch? Decide(IReadOnlyList<Candidate> ranking)
    {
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
            top.TypeId,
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
        int Conflicts, long? TypeId);

    /// <summary>Every correspondent the earlier documents point to, the best first: the evidence <see cref="Match"/> decides on.</summary>
    public IReadOnlyList<Candidate> Rank(DocumentFingerprint print, Func<LearnedEntry, bool>? visible = null, long? exceptId = null)
    {
        if (_entries.Length == 0 || print.IsEmpty)
        {
            return Array.Empty<Candidate>();
        }

        var view = new View(this, visible, exceptId);

        // the dot products, over the terms the document shares with each earlier one
        var dots = new double[_entries.Length];
        double queryNorm = 0;
        foreach (var term in print.Terms)
        {
            if (!_termIds.TryGetValue(term, out var id))
            {
                var unknown = Weight(0);
                queryNorm += unknown * unknown;
                continue;
            }

            var list = _postings.AsSpan(_postingStarts[id], _postingStarts[id + 1] - _postingStarts[id]);
            var w = Weight(list.Length);
            queryNorm += w * w;
            foreach (var i in list) { dots[i] += w * w; }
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
        var close = new Dictionary<long, List<(int Entry, double Similarity)>>();
        for (var i = 0; i < dots.Length; i++)
        {
            if (dots[i] == 0 || _entries[i].CorrespondentId is not long c || !view.Has(i)) { continue; }
            var similarity = dots[i] / (_norms[i] * queryNorm);
            if (similarity >= _limits.Key) { Back(c, i); }
            if (similarity >= _limits.Type)
            {
                if (!close.TryGetValue(c, out var list)) { close[c] = list = []; }
                list.Add((i, similarity));
            }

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

        // identifiers that belong to one correspondent alone
        var keyHits = new Dictionary<long, (int Count, int Entry)>();
        var keyKinds = new Dictionary<long, List<string>>();
        foreach (var key in print.Keys.Order(StringComparer.Ordinal))
        {
            if (view.OwnerOf(key) is not long c) { continue; }
            var usable = _keyEntries[key].Where(i => _entries[i].CorrespondentId == c && view.Has(i)).ToList();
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
                var conflicts = _limits.Conflicts ? Conflicts(print, c, view) : 0;
                // an identifier of this correspondent alone weighs a lot, one of another sender where it has its own as much against it;
                // every further near twin is a vote (a mistake once is outvoted)
                var votes = hasText ? Math.Clamp(b.Twins - 1, 0, 3) : 0;
                return new Candidate(c, similarity, keys, similarity + 0.3 * Math.Min(keys, 2) - 0.3 * Math.Min(conflicts, 2) + 0.1 * votes,
                    _entries[hasText ? b.Entry : k.Entry],
                    backing.TryGetValue(c, out var set) ? set.Count : 0,
                    keyKinds.TryGetValue(c, out var kinds) ? kinds : Array.Empty<string>(),
                    conflicts,
                    close.TryGetValue(c, out var twins) ? TypeOf(twins) : null);
            })
            .OrderByDescending(s => s.Score)
            .ToList();
    }

    /// <summary>The type most of the closest twins have (those hardly less alike than the closest), so a wrong type given once is outvoted.</summary>
    private long? TypeOf(List<(int Entry, double Similarity)> twins)
    {
        var closest = twins.Max(t => t.Similarity);
        return twins.Where(t => t.Similarity >= closest - TypeSpread)
            .GroupBy(t => _entries[t.Entry].DocumentTypeId)
            .OrderByDescending(g => g.Count()).ThenByDescending(g => g.Max(t => t.Similarity))
            .First().Key;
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
    private int Conflicts(DocumentFingerprint print, long c, View view)
    {
        var conflicts = 0;
        foreach (var (kind, unknownCounts) in SenderKinds)
        {
            var prefix = kind + ":";
            var foreign = false;
            var own = false;
            foreach (var key in print.Keys)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal) || _ownKeys.Contains(key)) { continue; }
                if (view.HasKey(c, key)) { own = true; break; }
                foreign |= unknownCounts || view.IsKnown(key);
            }

            if (foreign && !own && _correspondentKeys.TryGetValue(c, out var keys)
                && keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal) && view.OwnerOf(k) == c))
            {
                conflicts++;
            }
        }

        return conflicts;
    }

    /// <summary>
    /// The documents one question may use, and whose the identifiers are among them: what other people filed, or the document itself said before, does not count.
    /// </summary>
    private sealed class View(LearnedIndex index, Func<LearnedEntry, bool>? visible, long? exceptId)
    {
        private readonly Dictionary<string, long?> _owners = new(StringComparer.Ordinal);

        public bool Has(int i) => index._entries[i].Id != exceptId && (visible is null || visible(index._entries[i]));

        public bool IsKnown(string key) => index._keyEntries.TryGetValue(key, out var list) && list.Any(i => index._entries[i].CorrespondentId is not null && Has(i));

        public bool HasKey(long correspondentId, string key)
            => index._keyEntries.TryGetValue(key, out var list) && list.Any(i => index._entries[i].CorrespondentId == correspondentId && Has(i));

        /// <summary>
        /// The one correspondent an identifier belongs to. One document filed by mistake does not take it away: with most of its documents at one correspondent
        /// it is still that one's, when the others look like its letters by everything else in them too. (The own account on the direct debits of several
        /// senders is nobody's, however many come from one of them.)
        /// </summary>
        public long? OwnerOf(string key)
        {
            if (_owners.TryGetValue(key, out var known))
            {
                return known;
            }

            long? owner = null;
            if (!index._ownKeys.Contains(key) && index._keyEntries.TryGetValue(key, out var list))
            {
                var entries = list.Where(i => index._entries[i].CorrespondentId is not null && Has(i)).ToList();
                if (entries.Count > 0)
                {
                    var most = entries.GroupBy(i => index._entries[i].CorrespondentId!.Value).MaxBy(g => g.Count())!;
                    var isOwner = most.Count() == entries.Count
                        || (most.Count() >= Majority * entries.Count
                            && entries.Where(i => index._entries[i].CorrespondentId != most.Key).All(i => LooksLike(most.Key, i, key)));
                    owner = isOwner ? most.Key : null;
                }
            }

            return _owners[key] = owner;
        }

        private bool LooksLike(long correspondentId, int entry, string except)
        {
            var others = index._entries[entry].Print.Keys
                .Where(k => k != except && !k.StartsWith("ref:", StringComparison.Ordinal) && !index._ownKeys.Contains(k)).ToList();
            return others.Count > 0 && others.All(k => HasKey(correspondentId, k));
        }
    }

    // ----- for whom, and what else ------------------------------------------------------------------------

    /// <summary>
    /// For whom a document is, by the earlier ones: a customer number that always went to one recipient, an account, tax id or mail address that came with several
    /// correspondents and one recipient (with only one correspondent it is probably the sender's), the lines of the address field – counted once per
    /// correspondent, so a hundred letters of one sender do not make its words the recipient's – and at last the habit of the correspondent. Two recipients
    /// that are equally likely are none.
    /// </summary>
    public LearnedRecipientMatch? MatchRecipient(DocumentFingerprint print, long? correspondentId, Func<LearnedEntry, bool>? visible = null, long? exceptId = null)
    {
        var view = new View(this, visible, exceptId);
        List<int> Lessons(List<int>? list) => list is null ? [] : list.Where(i => _entries[i].RecipientId is not null && view.Has(i)).ToList();

        var references = print.Keys.Where(k => k.StartsWith("ref:", StringComparison.Ordinal))
            .Select(k => (Kind: "ref", Entries: Lessons(_keyEntries.GetValueOrDefault(k)))).ToList();
        if (Agreed(references, senders: 1) is { } byReference)
        {
            return byReference.RecipientId is null ? null : Match(byReference, 0.95);
        }

        var identities = print.Keys.Where(k => k.StartsWith("iban:", StringComparison.Ordinal) || k.StartsWith("vat:", StringComparison.Ordinal) || k.StartsWith("tax:", StringComparison.Ordinal))
            .Select(k => (Kind: k[..k.IndexOf(':')], Entries: Lessons(_keyEntries.GetValueOrDefault(k))))
            .Concat(print.Mails.Select(m => (Kind: "mail", Entries: Lessons(_mailEntries.GetValueOrDefault(m))))).ToList();
        if (Agreed(identities, senders: 2) is { } byIdentity)
        {
            return byIdentity.RecipientId is null ? null : Match(byIdentity, LearnedRecipientMatch.High);
        }

        if (Agreed(print.Address.Select(l => (Kind: string.Empty, Entries: Lessons(_addressEntries.GetValueOrDefault(l)))).ToList(), senders: 2) is { } byAddress)
        {
            return byAddress.RecipientId is null ? null : Match(byAddress, 0.8);
        }

        var habit = correspondentId is long c ? Lessons(_correspondentEntries.GetValueOrDefault(c)) : [];
        var most = habit.GroupBy(i => _entries[i].RecipientId!.Value).MaxBy(g => g.Count());
        return most is null || habit.Count < 3 || most.Count() < 0.9 * habit.Count
            ? null
            : Match((most.Key, most.ToList(), []), 0.5) with { IsHabit = true };
    }

    private LearnedRecipientMatch Match((long? RecipientId, List<int> Entries, List<string> Kinds) found, double confidence)
    {
        var example = _entries[found.Entries.MaxBy(i => _entries[i].Id)];
        return new LearnedRecipientMatch(found.RecipientId!.Value, confidence, found.Entries.Count, found.Kinds, example.Id, example.Title, IsHabit: false);
    }

    /// <summary>
    /// The recipient all telling traces agree on: a trace tells when all its documents went to one recipient and they came from at least
    /// <paramref name="senders"/> correspondents. Null when none tells, a null recipient when they contradict each other.
    /// </summary>
    private (long? RecipientId, List<int> Entries, List<string> Kinds)? Agreed(List<(string Kind, List<int> Entries)> traces, int senders)
    {
        var telling = traces.Where(t => t.Entries.Count > 0
            && t.Entries.Select(i => _entries[i].RecipientId).Distinct().Count() == 1
            && t.Entries.Select(i => _entries[i].CorrespondentId).OfType<long>().Distinct().Count() >= senders).ToList();
        if (telling.Count == 0)
        {
            return null;
        }

        var recipients = telling.Select(t => _entries[t.Entries[0]].RecipientId).Distinct().ToList();
        return (recipients.Count == 1 ? recipients[0] : null, telling.SelectMany(t => t.Entries).Distinct().ToList(),
            telling.Select(t => t.Kind).Where(k => k.Length > 0).Distinct().ToList());
    }

    /// <summary>
    /// The tags and the project of the newest documents of a correspondent with the same type (and recipient, where there are such): a tag two thirds of them
    /// have, the project of the last three.
    /// </summary>
    public LearnedLabels Labels(long correspondentId, long? documentTypeId, long? recipientId, Func<LearnedEntry, bool>? visible = null, long? exceptId = null)
    {
        var view = new View(this, visible, exceptId);
        var group = (_correspondentEntries.GetValueOrDefault(correspondentId) ?? [])
            .Where(i => view.Has(i) && _entries[i].DocumentTypeId == documentTypeId)
            .Select(i => _entries[i]).ToList();
        if (recipientId is not null)
        {
            group = group.Where(e => e.RecipientId == recipientId || e.RecipientId is null).ToList();
        }

        var sample = group.OrderByDescending(e => e.Id).Take(LabelSample).ToList();
        if (sample.Count < 2)
        {
            return LearnedLabels.None;
        }

        var tags = sample.SelectMany(e => (e.TagIds ?? []).Select(t => (TagId: t, e.Id))).GroupBy(t => t.TagId)
            .Where(g => g.Count() >= 2 && g.Count() * 3 >= sample.Count * 2)
            .Select(g => new LearnedTag(g.Key, g.Count(), g.Max(t => t.Id))).ToList();
        var last = sample.Take(3).ToList();
        var project = last.Count == 3 && last.All(e => e.ProjectId == last[0].ProjectId) ? last[0].ProjectId : null;
        return new LearnedLabels(tags, project, project is null ? 0 : sample.TakeWhile(e => e.ProjectId == project).Count(), project is null ? null : last[0].Id);
    }

    /// <summary>Rarity of a term that <paramref name="documents"/> of the learned documents have: ln(1 + (N+1)/(df+1)); smooth, so a handful already works.</summary>
    private double Weight(int documents) => Math.Log(1 + (_entries.Length + 1.0) / (documents + 1.0));
}
