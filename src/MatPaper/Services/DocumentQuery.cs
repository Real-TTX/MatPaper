using MatPaper.Data;
using MatPaper.Services.Barcodes;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services;

/// <summary>
/// What a list of documents is narrowed to: the filters of the document list, the export, the API and the MCP server are this one record,
/// so they cannot drift apart. An id of 0 in a list of ids means "none" (documents without a value in that field).
/// </summary>
public sealed record DocumentFilter
{
    public string? Search { get; init; }
    public IReadOnlyCollection<long> CorrespondentIds { get; init; } = [];

    /// <summary>Recipients; 0 stands for the documents without one.</summary>
    public IReadOnlyCollection<long> RecipientIds { get; init; } = [];
    public IReadOnlyCollection<long> DocumentTypeIds { get; init; } = [];
    public IReadOnlyCollection<long> TagIds { get; init; } = [];

    /// <summary>All of these tags (the API's <c>tag=a&amp;tag=b</c> with <c>tagMatch=all</c>); <see cref="TagIds"/> is any of them.</summary>
    public IReadOnlyCollection<long> AllTagIds { get; init; } = [];
    public IReadOnlyCollection<long> ProjectIds { get; init; } = [];
    public IReadOnlyCollection<long> StorageLocationIds { get; init; } = [];

    /// <summary>From this day on (the document date, else the day it was added).</summary>
    public DateTime? DateFrom { get; init; }

    /// <summary>Up to and including this day.</summary>
    public DateTime? DateTo { get; init; }

    /// <summary>Ownership: all | mine | shared | common.</summary>
    public string Scope { get; init; } = "all";

    /// <summary>Review state: all (= the archive) | pending | reviewed | ignored | deleted | any (everything that is not deleted).</summary>
    public string Review { get; init; } = "all";

    /// <summary>Archive number: all | with | without.</summary>
    public string Asn { get; init; } = "all";

    /// <summary>Only numbers of this number range (its letters); empty or letters no range has: all of them.</summary>
    public string? AsnRange { get; init; }
    public long? AsnFrom { get; init; }
    public long? AsnTo { get; init; }

    /// <summary>Amount: all | with | without.</summary>
    public string Amount { get; init; } = "all";

    /// <summary>Only documents changed (or added) after this moment (UTC): for a consumer that asks again and again.</summary>
    public DateTime? ChangedSince { get; init; }

    /// <summary>added (default) | newest | oldest | title | asn | asn_desc | amount | amount_desc.</summary>
    public string Sort { get; init; } = "added";

    public bool ShowingDeleted => string.Equals(Review, "deleted", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The inbox and the ignored documents as the inbox page scopes them (<see cref="DocumentAccess.InInboxOf"/>, <see cref="DocumentAccess.IgnoredOf"/>: own
    /// and common ones) instead of everything the person may see; the API's <c>view=web</c>. The caller applies it (it knows whether the person is an administrator).
    /// </summary>
    public bool InboxScope { get; init; }

    /// <summary>With <see cref="InboxScope"/>: an administrator works through every owner's inbox.</summary>
    public bool AllOwners { get; init; }
}

/// <summary>The sums of the documents of a filter, one row per currency (documents without an amount are counted, not summed).</summary>
public sealed record DocumentTotals(int Count, int WithAmount, IReadOnlyList<CurrencyTotal> Currencies)
{
    public static readonly DocumentTotals Empty = new(0, 0, []);

    public int WithoutAmount => Count - WithAmount;
}

/// <summary>
/// The sums of one currency. <see cref="Net"/> and <see cref="Tax"/> are summed over the documents that have them; <see cref="NetComplete"/>
/// says whether every document with a total has them too (only then net + tax = gross).
/// </summary>
public sealed record CurrencyTotal(string? Currency, int Count, decimal Gross, decimal Net, decimal Tax, int WithNet, int WithTax)
{
    public bool NetComplete => WithNet == Count && WithTax == Count;
}

/// <summary>Applies a <see cref="DocumentFilter"/> to the documents a person may see.</summary>
public static class DocumentQuery
{
    /// <summary>
    /// The documents of <paramref name="filter"/> that <paramref name="user"/> may see, sorted. Nothing is included: the caller adds what it
    /// shows (<c>Include</c>) before or after.
    /// </summary>
    public static IQueryable<Document> Apply(IQueryable<Document> documents, DocumentFilter filter, CurrentUser user, BarcodeOptions barcodes)
        => Sort(Where(documents.AccessibleTo(user), filter, user.UserId, barcodes), filter, barcodes);

    /// <summary>The filter without the access check and the order (the caller already narrowed <paramref name="query"/> to what may be seen).</summary>
    public static IQueryable<Document> Where(IQueryable<Document> query, DocumentFilter filter, long? userId, BarcodeOptions barcodes)
    {
        var review = (filter.Review ?? "all").ToLowerInvariant();

        // The bin is the one view that looks past the soft delete.
        query = review == "deleted"
            ? query.Where(d => d.UpdateState == UpdateState.Deleted)
            : query.Where(d => d.UpdateState != UpdateState.Deleted);

        query = (filter.Scope ?? "all").ToLowerInvariant() switch
        {
            "mine" => query.Where(d => d.OwnerId == userId),
            "shared" => query.Where(d => d.OwnerId != userId
                && d.Shares.Any(s => s.UserId == userId && s.UpdateState != UpdateState.Deleted)),
            "common" => query.Where(d => d.IsCommon),
            _ => query,
        };

        query = review switch
        {
            "pending" => query.Where(d => d.ReviewState == ReviewState.Pending),
            "reviewed" => query.Where(d => d.ReviewState == ReviewState.Reviewed),
            "ignored" => query.Where(d => d.ReviewState == ReviewState.Ignored),
            "deleted" or "any" => query,
            // The archive: no ignored files and nothing a storage search merely found.
            _ => query.InArchive(),
        };

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var term = filter.Search.Trim();

            // a number (RE 00017, re17: in its number range; just 17: in every one) is looked up as an archive number as well as in the text
            var asn = barcodes.Enabled ? barcodes.ParseAsnLoosely(term) : null;
            var (prefix, number) = (asn?.Prefix, asn?.Number);
            query = number is not null
                ? query.Where(d => (d.ArchiveSerialNumber == number && (prefix == null || d.ArchiveNumberPrefix == prefix))
                    || (d.SearchVector != null && d.SearchVector.Matches(EF.Functions.WebSearchToTsQuery("german", term))))
                : query.Where(d =>
                    d.SearchVector != null &&
                    d.SearchVector.Matches(EF.Functions.WebSearchToTsQuery("german", term)));
        }

        if (barcodes.Enabled)
        {
            query = filter.Asn switch
            {
                "with" => query.Where(d => d.ArchiveSerialNumber != null),
                "without" => query.Where(d => d.ArchiveSerialNumber == null),
                _ => query,
            };

            if (barcodes.FindRange(filter.AsnRange) is { } range)
            {
                query = query.Where(d => d.ArchiveSerialNumber != null && d.ArchiveNumberPrefix == range.Prefix);
            }

            if (filter.AsnFrom is long from)
            {
                query = query.Where(d => d.ArchiveSerialNumber >= from);
            }

            if (filter.AsnTo is long upTo)
            {
                query = query.Where(d => d.ArchiveSerialNumber <= upTo);
            }
        }

        query = filter.Amount switch
        {
            "with" => query.Where(d => d.GrossAmount != null),
            "without" => query.Where(d => d.GrossAmount == null),
            _ => query,
        };

        if (filter.RecipientIds.Count > 0)
        {
            var ids = filter.RecipientIds.ToList();
            var withNone = ids.Contains(0);
            query = query.Where(d => (withNone && (d.RecipientId == null || d.Recipient!.UpdateState == UpdateState.Deleted))
                || (d.RecipientId.HasValue && ids.Contains(d.RecipientId.Value)));
        }

        if (filter.CorrespondentIds.Count > 0)
        {
            var ids = filter.CorrespondentIds.ToList();
            var withNone = ids.Contains(0);
            query = query.Where(d => (withNone && d.CorrespondentId == null)
                || (d.CorrespondentId.HasValue && ids.Contains(d.CorrespondentId.Value)));
        }

        if (filter.DocumentTypeIds.Count > 0)
        {
            var ids = filter.DocumentTypeIds.ToList();
            var withNone = ids.Contains(0);
            query = query.Where(d => (withNone && d.DocumentTypeId == null)
                || (d.DocumentTypeId.HasValue && ids.Contains(d.DocumentTypeId.Value)));
        }

        if (filter.ProjectIds.Count > 0)
        {
            var ids = filter.ProjectIds.ToList();
            var withNone = ids.Contains(0);
            query = query.Where(d => (withNone && d.ProjectId == null)
                || (d.ProjectId.HasValue && ids.Contains(d.ProjectId.Value)));
        }

        if (filter.StorageLocationIds.Count > 0)
        {
            var ids = filter.StorageLocationIds.ToList();
            query = query.Where(d => d.StorageLocationId.HasValue && ids.Contains(d.StorageLocationId.Value));
        }

        if (filter.TagIds.Count > 0)
        {
            var ids = filter.TagIds.ToList();
            var withNone = ids.Contains(0);
            query = query.Where(d => (withNone && !d.DocumentTags.Any())
                || d.DocumentTags.Any(dt => ids.Contains(dt.TagId)));
        }

        foreach (var tagId in filter.AllTagIds.Distinct())
        {
            var id = tagId;
            query = query.Where(d => d.DocumentTags.Any(dt => dt.TagId == id));
        }

        if (filter.DateFrom.HasValue)
        {
            var from = DateTime.SpecifyKind(filter.DateFrom.Value.Date, DateTimeKind.Utc);
            query = query.Where(d => (d.DocumentDate ?? d.CreateDate) >= from);
        }

        if (filter.DateTo.HasValue)
        {
            var to = DateTime.SpecifyKind(filter.DateTo.Value.Date.AddDays(1), DateTimeKind.Utc);
            query = query.Where(d => (d.DocumentDate ?? d.CreateDate) < to);
        }

        if (filter.ChangedSince is DateTime since)
        {
            var after = DateTime.SpecifyKind(since, DateTimeKind.Utc);
            query = query.Where(d => d.UpdateDate > after || d.CreateDate > after);
        }

        return query;
    }

    public static IQueryable<Document> Sort(IQueryable<Document> query, DocumentFilter filter, BarcodeOptions barcodes)
        => filter.Sort switch
        {
            // "added" (the default) keeps freshly imported documents on top even when
            // their document date is years old.
            "newest" => query.OrderByDescending(d => d.DocumentDate ?? d.CreateDate).ThenByDescending(d => d.Id),
            "oldest" => query.OrderBy(d => d.DocumentDate ?? d.CreateDate).ThenBy(d => d.Id),
            "title" => query.OrderBy(d => d.Title).ThenBy(d => d.Id),
            "amount" => query.OrderBy(d => d.GrossAmount == null).ThenBy(d => d.GrossAmount).ThenBy(d => d.Id),
            "amount_desc" => query.OrderBy(d => d.GrossAmount == null).ThenByDescending(d => d.GrossAmount).ThenByDescending(d => d.Id),
            // the papers as they lie in the folders: range by range, in the order of their numbers; documents without one at the end
            "asn" when barcodes.Enabled => query.OrderBy(d => d.ArchiveSerialNumber == null).ThenBy(d => d.ArchiveNumberPrefix).ThenBy(d => d.ArchiveSerialNumber).ThenBy(d => d.Id),
            "asn_desc" when barcodes.Enabled => query.OrderBy(d => d.ArchiveSerialNumber == null).ThenBy(d => d.ArchiveNumberPrefix).ThenByDescending(d => d.ArchiveSerialNumber).ThenByDescending(d => d.Id),
            _ => query.OrderByDescending(d => d.CreateDate).ThenByDescending(d => d.Id),
        };

    /// <summary>The sums of the documents in <paramref name="query"/> (filtered, the order does not matter), one row per currency.</summary>
    public static async Task<DocumentTotals> TotalsAsync(IQueryable<Document> query, CancellationToken ct)
    {
        var count = await query.CountAsync(ct);
        if (count == 0)
        {
            return DocumentTotals.Empty;
        }

        var rows = await query
            .Where(d => d.GrossAmount != null)
            .GroupBy(d => d.Currency)
            .Select(g => new
            {
                Currency = g.Key,
                Count = g.Count(),
                Gross = g.Sum(d => d.GrossAmount ?? 0m),
                Net = g.Sum(d => d.NetAmount ?? 0m),
                Tax = g.Sum(d => d.TaxAmount ?? 0m),
                WithNet = g.Count(d => d.NetAmount != null),
                WithTax = g.Count(d => d.TaxAmount != null),
            })
            .ToListAsync(ct);

        var currencies = rows
            .OrderByDescending(r => r.Count)
            .ThenBy(r => r.Currency)
            .Select(r => new CurrencyTotal(r.Currency, r.Count, r.Gross, r.Net, r.Tax, r.WithNet, r.WithTax))
            .ToList();
        return new DocumentTotals(count, currencies.Sum(c => c.Count), currencies);
    }
}
