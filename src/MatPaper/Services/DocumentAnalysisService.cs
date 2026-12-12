using System.Text.RegularExpressions;
using MatPaper.Data;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services;

public sealed class AnalysisOptions
{
    /// <summary>Overwrite fields that already have a value (default: only fill empty fields).</summary>
    public bool Overwrite { get; init; }

    /// <summary>Create a correspondent from a structured e-invoice seller when none matches.</summary>
    public bool CreateMissingCorrespondents { get; init; } = true;
}

public sealed record AnalysisResult(
    bool UsedInvoiceData,
    bool ChangedType,
    bool ChangedCorrespondent,
    bool ChangedDate,
    bool ChangedInvoiceNumber)
{
    public bool AnythingChanged => ChangedType || ChangedCorrespondent || ChangedDate || ChangedInvoiceNumber;
}

/// <summary>
/// Auto-assigns a document's type, correspondent and date. Structured e-invoice data
/// (XRechnung / ZUGFeRD) takes priority; otherwise falls back to keyword/regex matching
/// against the title + OCR text (Correspondent.MatchPattern and DocumentType.MatchPattern)
/// and a date heuristic. Mutates the tracked <see cref="Document"/>; the caller saves.
/// </summary>
public sealed class DocumentAnalysisService
{
    private static readonly Regex DateRegex = new(
        @"\b(\d{4})-(\d{2})-(\d{2})\b|\b(\d{1,2})\.(\d{1,2})\.(\d{4})\b",
        RegexOptions.Compiled);

    private readonly AppDbContext _db;
    private readonly DocumentStorageService _storage;
    private readonly InvoiceDataExtractor _invoices;
    private readonly LearnedSuggestions _learned;
    private readonly ILogger<DocumentAnalysisService> _logger;

    public DocumentAnalysisService(
        AppDbContext db,
        DocumentStorageService storage,
        InvoiceDataExtractor invoices,
        LearnedSuggestions learned,
        ILogger<DocumentAnalysisService> logger)
    {
        _db = db;
        _storage = storage;
        _invoices = invoices;
        _learned = learned;
        _logger = logger;
    }

    public async Task<AnalysisResult> AnalyzeAsync(
        Document document, AnalysisOptions options, long? actingUserId, CancellationToken ct)
    {
        var invoice = await TryExtractInvoiceAsync(document, ct);
        var matchText = ((document.Title ?? string.Empty) + "\n" + (document.OcrText ?? string.Empty)).Trim();

        bool changedType = false, changedCorr = false, changedDate = false, changedInvoiceNo = false;

        // What the documents the user took over before say about this one (asked once, only when needed).
        LearnedMatch? learned = null;
        var askedLearned = false;
        async Task<LearnedMatch?> LearnedAsync()
        {
            if (!askedLearned)
            {
                askedLearned = true;
                learned = await _learned.MatchAsync(_db, document, ct);
            }

            return learned;
        }

        if (invoice is not null)
        {
            // 1) Type => the "Rechnung" document type.
            if (CanSet(document.DocumentTypeId, options))
            {
                var invoiceType = await _db.DocumentTypes
                    .FirstOrDefaultAsync(t => t.UpdateState != UpdateState.Deleted && t.Name.ToLower() == "rechnung", ct);
                if (invoiceType is not null && document.DocumentTypeId != invoiceType.Id)
                {
                    document.DocumentTypeId = invoiceType.Id;
                    changedType = true;
                }
            }

            // 2) Date => the invoice date.
            if (invoice.InvoiceDate.HasValue && CanSet(document.DocumentDate, options))
            {
                document.DocumentDate = DateTime.SpecifyKind(invoice.InvoiceDate.Value, DateTimeKind.Utc);
                changedDate = true;
            }

            // 3) Correspondent => match (or create) from the seller name.
            if (!string.IsNullOrWhiteSpace(invoice.SellerName) && CanSet(document.CorrespondentId, options))
            {
                changedCorr = await AssignCorrespondentFromSellerAsync(document, invoice.SellerName!, options, actingUserId, LearnedAsync, ct);
            }

            // 4) Invoice number.
            if (!string.IsNullOrWhiteSpace(invoice.InvoiceNumber) && CanSet(document.InvoiceNumber, options))
            {
                document.InvoiceNumber = invoice.InvoiceNumber;
                changedInvoiceNo = true;
            }

            // The structured facts belong to the document whatever the user typed elsewhere.
            changedInvoiceNo |= ApplyInvoiceFacts(document, invoice);

            AppendInvoiceSummary(document, invoice);
        }
        else
        {
            // Fallback: match correspondents by pattern OR by their name appearing in the
            // document text, then keyword-match the type, then a date heuristic.
            var learnedType = false;
            var correspondentDecided = false;
            if (CanSet(document.CorrespondentId, options))
            {
                // 1) The user's own rules (alternative names, keywords, regex) come first.
                var before = document.CorrespondentId;
                correspondentDecided = await MatchPatternAsync(document, matchText, ct);
                changedCorr = correspondentDecided && before != document.CorrespondentId;

                // 2) Then what the user did with documents like this one: the same letterhead, IBAN or customer number
                //    as the documents they gave a correspondent before.
                if (!correspondentDecided && await LearnedAsync() is { } match
                    && await _db.Correspondents.AnyAsync(c => c.Id == match.CorrespondentId && c.UpdateState != UpdateState.Deleted, ct))
                {
                    correspondentDecided = true;
                    changedCorr = document.CorrespondentId != match.CorrespondentId;
                    document.CorrespondentId = match.CorrespondentId;
                    _logger.LogInformation(
                        "Document {Id}: correspondent {Correspondent} learned from document {Twin} (similarity {Similarity}, identifiers {Keys})",
                        document.Id, match.CorrespondentId, match.SimilarDocumentId, match.Similarity, match.SharedKeys);
                }
            }

            // A near twin of an earlier document of the same correspondent has its type as well.
            if (CanSet(document.DocumentTypeId, options) && document.CorrespondentId is not null
                && await LearnedAsync() is { DocumentTypeId: long typeId } twin
                && twin.CorrespondentId == document.CorrespondentId
                && await _db.DocumentTypes.AnyAsync(t => t.Id == typeId && t.UpdateState != UpdateState.Deleted, ct))
            {
                changedType = document.DocumentTypeId != typeId;
                document.DocumentTypeId = typeId;
                learnedType = true;
            }

            // 3) Otherwise the old rules: contact details or the name of a correspondent in the text.
            if (CanSet(document.CorrespondentId, options) && !correspondentDecided)
            {
                changedCorr = await MatchInTextAsync<Correspondent>(matchText,
                    () => _db.Correspondents.Where(c => c.UpdateState != UpdateState.Deleted),
                    c => c.Name, c => c.MatchPattern,
                    id => { document.CorrespondentId = id; }, ct,
                    extraTerms: c => new[] { c.Email, c.Phone });
            }

            if (!learnedType && CanSet(document.DocumentTypeId, options))
            {
                changedType = await MatchTypeAsync(document, ct);
            }

            if (CanSet(document.DocumentDate, options))
            {
                var date = FindFirstDate(matchText);
                if (date.HasValue)
                {
                    document.DocumentDate = date;
                    changedDate = true;
                }
            }

            // The total of an invoice or a quote without structured data, read from its text: a suggestion the inbox shows.
            if (!document.IsEInvoice && CanSet(document.GrossAmount, options) && await MoneyKindAsync(document, ct) is { } kind
                && kind != MoneyKind.None && InvoiceAmountReader.Read(document.OcrText) is { } amount)
            {
                // a credit note gives money back: negative, like the structured ones
                decimal? Signed(decimal? v) => kind == MoneyKind.Credit && v is decimal x ? -Math.Abs(x) : v;
                document.GrossAmount = Signed(amount.Gross);
                document.NetAmount = Signed(amount.Net);
                document.TaxAmount = Signed(amount.Tax);
                document.Currency = amount.Currency;
                changedInvoiceNo = true;
            }
        }

        return new AnalysisResult(invoice is not null, changedType, changedCorr, changedDate, changedInvoiceNo);
    }

    // The document types whose total is worth reading (the seeded German names and their English counterparts); a statement or a contract
    // also has sums in it, but none that is "the amount" of the document.
    private static readonly HashSet<string> MoneyTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Rechnung", "Angebot", "Auftragsbestätigung", "Gutschrift", "Mahnung", "Quittung", "Beleg", "Kassenbon", "Kostenvoranschlag",
        "Invoice", "Quote", "Offer", "Order confirmation", "Credit note", "Reminder", "Receipt",
    };

    private static readonly HashSet<string> CreditTypes = new(StringComparer.OrdinalIgnoreCase) { "Gutschrift", "Credit note" };

    private enum MoneyKind { None, Amount, Credit }

    /// <summary>Whether the total of the document is worth reading: it has no type, or one with a total (invoice, quote, receipt ...); a credit note is told apart.</summary>
    private async Task<MoneyKind> MoneyKindAsync(Document document, CancellationToken ct)
    {
        if (document.DocumentTypeId is not long typeId)
        {
            return MoneyKind.Amount;
        }

        var name = document.DocumentType?.Id == typeId
            ? document.DocumentType.Name
            : await _db.DocumentTypes.Where(t => t.Id == typeId).Select(t => t.Name).FirstOrDefaultAsync(ct);
        return name is null ? MoneyKind.Amount
            : CreditTypes.Contains(name.Trim()) ? MoneyKind.Credit
            : MoneyTypes.Contains(name.Trim()) ? MoneyKind.Amount
            : MoneyKind.None;
    }

    private static bool ApplyInvoiceFacts(Document document, InvoiceData invoice)
    {
        var before = (document.IsEInvoice, document.NetAmount, document.TaxAmount, document.GrossAmount, document.Currency,
            document.DueDate, document.SellerVatId, document.SellerIban, document.BuyerName, document.BuyerReference);

        // A credit note gives money back: its amounts are kept negative, so a sum over invoices and credit notes is right.
        decimal? Signed(decimal? value) => invoice.IsCreditNote && value is decimal v ? -Math.Abs(v) : value;

        document.IsEInvoice = true;
        document.NetAmount = Signed(invoice.NetAmount);
        document.TaxAmount = Signed(invoice.TaxAmount);
        document.GrossAmount = Signed(invoice.GrossAmount);
        document.Currency = string.IsNullOrWhiteSpace(invoice.Currency) ? null : invoice.Currency;
        document.DueDate = invoice.DueDate.HasValue ? DateTime.SpecifyKind(invoice.DueDate.Value, DateTimeKind.Utc) : null;
        document.SellerVatId = invoice.SellerVatId;
        document.SellerIban = invoice.SellerIban;
        document.BuyerName = invoice.BuyerName;
        document.BuyerReference = invoice.BuyerReference;

        return before != (document.IsEInvoice, document.NetAmount, document.TaxAmount, document.GrossAmount, document.Currency,
            document.DueDate, document.SellerVatId, document.SellerIban, document.BuyerName, document.BuyerReference);
    }

    private async Task<InvoiceData?> TryExtractInvoiceAsync(Document document, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(document.RelativePath) || (!document.IsStaged && document.StorageLocation is null))
        {
            return null;
        }

        try
        {
            // An imported XRechnung: the XML next to the generated PDF is the source of truth.
            if (document.HasEInvoiceXml)
            {
                byte[]? xml;
                if (document.IsStaged)
                {
                    xml = await _storage.ReadStagedCompanionAsync(document.RelativePath, DocumentStorageService.XmlCompanion, ct);
                }
                else
                {
                    var location = document.StorageLocation
                        ?? (document.StorageLocationId is long locId
                            ? await _db.StorageLocations.Include(l => l.Connection).FirstOrDefaultAsync(l => l.Id == locId, ct)
                            : null);
                    xml = location is null ? null : await _storage.ReadCompanionAsync(location, document.RelativePath, DocumentStorageService.XmlCompanion, ct);
                }

                var fromXml = xml is null ? null : _invoices.TryExtractFromXml(xml);
                if (fromXml is not null)
                {
                    return fromXml;
                }
            }

            using var local = await _storage.GetLocalCopyAsync(document, ct);
            var ext = Path.GetExtension(document.OriginalFileName);
            return _invoices.TryExtract(local.FilePath, ext);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Invoice extraction skipped for document {Id}", document.Id);
            return null;
        }
    }

    private async Task<bool> AssignCorrespondentFromSellerAsync(
        Document document, string sellerName, AnalysisOptions options, long? actingUserId, Func<Task<LearnedMatch?>> learned, CancellationToken ct)
    {
        var seller = sellerName.Trim();
        var sellerLower = seller.ToLowerInvariant();

        var candidates = await _db.Correspondents
            .Where(c => c.UpdateState != UpdateState.Deleted)
            .ToListAsync(ct);

        // Exact, then contains, then alternative names / keywords.
        var match = candidates.FirstOrDefault(c => c.Name.Equals(seller, StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(c => sellerLower.Contains(c.Name.ToLowerInvariant()) || c.Name.ToLowerInvariant().Contains(sellerLower))
            ?? candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.MatchPattern) && MatchesPattern(seller, c.MatchPattern!));

        // The seller's name is not in the list, but the user gave earlier invoices with this VAT id, IBAN or letterhead a
        // correspondent (often under another name): that one, not a new one.
        if (match is null && await learned() is { } hit)
        {
            match = candidates.FirstOrDefault(c => c.Id == hit.CorrespondentId);
        }

        if (match is not null)
        {
            if (document.CorrespondentId == match.Id)
            {
                return false;
            }
            document.CorrespondentId = match.Id;
            return true;
        }

        if (!options.CreateMissingCorrespondents)
        {
            return false;
        }

        var now = DateTime.UtcNow;
        var created = new Correspondent
        {
            Name = seller.Length > 200 ? seller[..200] : seller,
            UpdateState = UpdateState.Created,
            CreateDate = now,
            UpdateDate = now,
            CreateUserId = actingUserId,
            UpdateUserId = actingUserId
        };
        _db.Correspondents.Add(created);
        document.Correspondent = created; // EF sets CorrespondentId on save
        return true;
    }

    /// <summary>
    /// Picks the document type whose words fit best, not the first one that appears anywhere: a
    /// contract that mentions "Rechnung" once in its payment terms is still a contract. Every
    /// word of a type (its name and its keywords) scores per hit - the title and the file name
    /// count most, the opening of the text next, the rest little and capped - and the highest
    /// total wins. Ties go to the type that comes first in the list.
    /// </summary>
    private async Task<bool> MatchTypeAsync(Document document, CancellationToken ct)
    {
        var title = $"{document.Title} {document.OriginalFileName}";
        var body = document.OcrText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        var types = await _db.DocumentTypes.Where(t => t.UpdateState != UpdateState.Deleted).OrderBy(t => t.Id).ToListAsync(ct);
        var head = body.Length > 800 ? body[..800] : body;
        var rest = body.Length > 800 ? body[800..] : string.Empty;

        DocumentType? best = null;
        var bestScore = 0;
        foreach (var type in types)
        {
            var score = 0;
            foreach (var word in TypeWords(type))
            {
                score += 10 * CountOf(title, word);
                score += 4 * Math.Min(CountOf(head, word), 5);
                score += Math.Min(CountOf(rest, word), 5);
            }

            if (score > bestScore)
            {
                best = type;
                bestScore = score;
            }
        }

        if (best is null || document.DocumentTypeId == best.Id)
        {
            return false;
        }

        document.DocumentTypeId = best.Id;
        return true;
    }

    private static IEnumerable<string> TypeWords(DocumentType type)
    {
        yield return type.Name;
        foreach (var part in (type.MatchPattern ?? string.Empty).Split(
            new[] { ',', ';', '|', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length >= 3)
            {
                yield return part;
            }
        }
    }

    private static int CountOf(string text, string word)
    {
        var count = 0;
        for (var i = text.IndexOf(word, StringComparison.OrdinalIgnoreCase); i >= 0;
             i = text.IndexOf(word, i + word.Length, StringComparison.OrdinalIgnoreCase))
        {
            count++;
        }
        return count;
    }

    /// <summary>The first correspondent whose own rule (alternative names, keywords, regex) fits the text.</summary>
    private async Task<bool> MatchPatternAsync(Document document, string matchText, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(matchText))
        {
            return false;
        }

        var rules = await _db.Correspondents.AsNoTracking()
            .Where(c => c.UpdateState != UpdateState.Deleted && c.MatchPattern != null && c.MatchPattern != "")
            .OrderBy(c => c.Id)
            .Select(c => new { c.Id, c.MatchPattern })
            .ToListAsync(ct);
        var hit = rules.FirstOrDefault(r => MatchesPattern(matchText, r.MatchPattern!));
        if (hit is null)
        {
            return false;
        }

        document.CorrespondentId = hit.Id;
        return true;
    }

    private async Task<bool> MatchInTextAsync<T>(
        string matchText,
        Func<IQueryable<T>> query,
        Func<T, string> name,
        Func<T, string?> pattern,
        Action<long> assign,
        CancellationToken ct,
        Func<T, IEnumerable<string?>>? extraTerms = null) where T : BaseEntity
    {
        if (string.IsNullOrWhiteSpace(matchText))
        {
            return false;
        }

        var candidates = await query().ToListAsync(ct);

        // 1) Explicit alternative names / keywords / regex (most precise).
        foreach (var candidate in candidates)
        {
            var p = pattern(candidate);
            if (!string.IsNullOrWhiteSpace(p) && MatchesPattern(matchText, p!))
            {
                assign(candidate.Id);
                return true;
            }
        }

        // 2) Extra contact terms (e.g. email / phone) appearing verbatim — a strong signal.
        if (extraTerms is not null)
        {
            foreach (var candidate in candidates)
            {
                foreach (var term in extraTerms(candidate))
                {
                    if (TermAppearsIn(matchText, term))
                    {
                        assign(candidate.Id);
                        return true;
                    }
                }
            }
        }

        // 3) The entity's own name appears in the document text.
        foreach (var candidate in candidates)
        {
            if (NameAppearsIn(matchText, name(candidate)))
            {
                assign(candidate.Id);
                return true;
            }
        }

        // 4) Same, ignoring the legal form and punctuation ("Stadtwerke Köln" in the text, "Stadtwerke Köln GmbH" in the list).
        var normalizedText = " " + CorrespondentSuggester.Normalize(matchText) + " ";
        foreach (var candidate in candidates)
        {
            var normalizedName = CorrespondentSuggester.Normalize(name(candidate));
            if (normalizedName.Length >= 4 && normalizedText.Contains(" " + normalizedName + " ", StringComparison.Ordinal))
            {
                assign(candidate.Id);
                return true;
            }
        }

        return false;
    }

    private static bool TermAppearsIn(string text, string? term)
    {
        var t = (term ?? string.Empty).Trim();
        return t.Length >= 5 && text.Contains(t, StringComparison.OrdinalIgnoreCase);
    }

    // Treats the stored pattern as a list of alternative names / keywords
    // (comma / semicolon / pipe / newline separated, each a case-insensitive
    // substring), and also as a regular expression for power users.
    private static bool MatchesPattern(string text, string pattern)
    {
        var parts = pattern.Split(
            new[] { ',', ';', '|', '\n', '\r' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (part.Length >= 2 && text.Contains(part, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        try
        {
            return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        }
        catch
        {
            return false;
        }
    }

    private static bool NameAppearsIn(string text, string name)
    {
        var n = (name ?? string.Empty).Trim();
        return n.Length >= 3 && text.Contains(n, StringComparison.OrdinalIgnoreCase);
    }

    private static bool CanSet<T>(T? current, AnalysisOptions options) where T : struct
        => options.Overwrite || current is null;

    private static bool CanSet(string? current, AnalysisOptions options)
        => options.Overwrite || string.IsNullOrWhiteSpace(current);

    private static DateTime? FindFirstDate(string text)
    {
        foreach (Match m in DateRegex.Matches(text))
        {
            try
            {
                if (m.Groups[1].Success)
                {
                    var y = int.Parse(m.Groups[1].Value);
                    var mo = int.Parse(m.Groups[2].Value);
                    var d = int.Parse(m.Groups[3].Value);
                    if (IsPlausible(y, mo, d)) return new DateTime(y, mo, d, 0, 0, 0, DateTimeKind.Utc);
                }
                else
                {
                    var d = int.Parse(m.Groups[4].Value);
                    var mo = int.Parse(m.Groups[5].Value);
                    var y = int.Parse(m.Groups[6].Value);
                    if (IsPlausible(y, mo, d)) return new DateTime(y, mo, d, 0, 0, 0, DateTimeKind.Utc);
                }
            }
            catch
            {
                // ignore malformed candidate
            }
        }
        return null;
    }

    private static bool IsPlausible(int year, int month, int day)
        => year is >= 1990 and <= 2100 && month is >= 1 and <= 12 && day is >= 1 and <= 31;

    private static void AppendInvoiceSummary(Document document, InvoiceData invoice)
    {
        var summary = invoice.ToSummary();
        var existing = document.OcrText ?? string.Empty;
        if (existing.Contains(summary, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        document.OcrText = string.IsNullOrWhiteSpace(existing) ? summary : existing + "\n" + summary;
    }
}
