using MatPaper.Data;
using MatPaper.Services.Recognition;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Services;

/// <summary>
/// What may change in a recipient. A field left null stays as it is (a new one starts empty), an empty text or list removes it; the lists hold one entry per line.
/// </summary>
public sealed record RecipientInput
{
    public string? Name { get; init; }
    public RecipientKind? Kind { get; init; }
    public string? OtherNames { get; init; }
    public string? Address { get; init; }
    public string? VatIds { get; init; }
    public string? TaxNumbers { get; init; }
    public string? Ibans { get; init; }
    public string? CustomerNumbers { get; init; }
    public string? Emails { get; init; }
    public string? Notes { get; init; }
    public IReadOnlyList<long>? TagIds { get; init; }

    /// <summary>0 removes it.</summary>
    public long? ProjectId { get; init; }

    /// <summary>0 removes it.</summary>
    public long? StorageLocationId { get; init; }
}

/// <summary>
/// The recipients, made, changed and deleted for the pages and the API alike. Everybody sees them; administrators manage them, like the document types: a
/// recipient steers the recognition for all and its presets decide where documents go. A VAT id, tax number, IBAN or mail address belongs to one recipient
/// only, or nothing could be told by it. Every change recognises the documents that wait in the inboxes again (<see cref="RecognitionJobs"/>).
/// </summary>
public sealed class RecipientService(AppDbContext db, CurrentUser user, RecognitionJobs jobs, IStringLocalizer<SharedResource> l)
{
    private const int MaxName = 200;
    private const int MaxList = 4000;

    public async Task<NameOutcome<Recipient>> SaveAsync(long? id, RecipientInput input, CancellationToken ct)
    {
        if (!user.IsAdmin)
        {
            return Forbidden();
        }

        Recipient? entry = null;
        if (id is long existing)
        {
            entry = await db.Recipients.FirstOrDefaultAsync(r => r.Id == existing && r.UpdateState != UpdateState.Deleted, ct);
            if (entry is null)
            {
                return NotFound();
            }
        }

        var name = (input.Name ?? entry?.Name ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return new NameRefusal(NameProblem.Invalid, "name", l["Name is required."].Value);
        }

        if (name.Length > MaxName)
        {
            return new NameRefusal(NameProblem.Invalid, "name", l["The name is empty or too long."].Value);
        }

        var others = await db.Recipients.AsNoTracking().Where(r => r.Id != (id ?? 0) && r.UpdateState != UpdateState.Deleted).ToListAsync(ct);
        if (others.Any(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            return new NameRefusal(NameProblem.Taken, "name", l["A recipient with that name already exists."].Value);
        }

        foreach (var (field, wanted, of) in new (string, string?, Func<Recipient, string?>)[]
        {
            ("vatIds", input.VatIds, r => r.VatIds),
            ("taxNumbers", input.TaxNumbers, r => r.TaxNumbers),
            ("ibans", input.Ibans, r => r.Ibans),
            ("emails", input.Emails, r => r.Emails),
        })
        {
            var marks = Entries(wanted).ToDictionary(Key, m => m, StringComparer.Ordinal);
            foreach (var other in others)
            {
                if (Entries(of(other)).Select(Key).FirstOrDefault(marks.ContainsKey) is string taken)
                {
                    return new NameRefusal(NameProblem.Taken, field, string.Format(l["{0} already belongs to {1}."].Value, marks[taken], other.Name));
                }
            }
        }

        foreach (var (field, value) in new[]
        {
            ("otherNames", input.OtherNames), ("address", input.Address), ("vatIds", input.VatIds), ("taxNumbers", input.TaxNumbers), ("ibans", input.Ibans),
            ("customerNumbers", input.CustomerNumbers), ("emails", input.Emails), ("notes", input.Notes),
        })
        {
            if (value is { Length: > MaxList })
            {
                return new NameRefusal(NameProblem.Invalid, field, l["The text is too long."].Value);
            }
        }

        entry ??= db.Recipients.Add(new Recipient()).Entity;
        entry.Name = name;
        entry.Kind = input.Kind ?? entry.Kind;
        entry.OtherNames = Listed(input.OtherNames, entry.OtherNames);
        entry.Address = Listed(input.Address, entry.Address);
        entry.VatIds = Listed(input.VatIds, entry.VatIds);
        entry.TaxNumbers = Listed(input.TaxNumbers, entry.TaxNumbers);
        entry.Ibans = Listed(input.Ibans, entry.Ibans);
        entry.CustomerNumbers = Listed(input.CustomerNumbers, entry.CustomerNumbers);
        entry.Emails = Listed(input.Emails, entry.Emails);
        entry.Notes = input.Notes is null ? entry.Notes : string.IsNullOrWhiteSpace(input.Notes) ? null : input.Notes.Trim();
        if (input.TagIds is { } tags)
        {
            var known = await db.Tags.Where(t => tags.Contains(t.Id) && t.UpdateState != UpdateState.Deleted).Select(t => t.Id).ToListAsync(ct);
            entry.TagIds = known.Count == 0 ? null : string.Join(',', known);
        }

        if (input.ProjectId is long projectId)
        {
            entry.ProjectId = await db.Projects.Where(p => p.UpdateState != UpdateState.Deleted).AccessibleTo(user).AnyAsync(p => p.Id == projectId, ct) ? projectId : null;
        }

        if (input.StorageLocationId is long locationId)
        {
            entry.StorageLocationId = await db.StorageLocations.AnyAsync(s => s.Id == locationId && s.UpdateState != UpdateState.Deleted, ct) ? locationId : null;
        }

        var now = DateTime.UtcNow;
        var isNew = db.Entry(entry).State == EntityState.Added;
        if (isNew)
        {
            entry.CreateDate = now;
            entry.CreateUserId = user.UserId;
        }

        entry.UpdateDate = now;
        entry.UpdateUserId = user.UserId;
        entry.UpdateState = isNew ? UpdateState.Created : UpdateState.Updated;
        await db.SaveChangesAsync(ct);
        await jobs.QueueOpenAsync(ct);
        return NameOutcome<Recipient>.Ok(entry);
    }

    /// <summary>The soft delete of all names: its documents keep pointing at it until they get another one, and it is offered and recognised no more.</summary>
    public async Task<NameRefusal?> DeleteAsync(long id, CancellationToken ct)
    {
        if (!user.IsAdmin)
        {
            return Forbidden();
        }

        var entry = await db.Recipients.FirstOrDefaultAsync(r => r.Id == id && r.UpdateState != UpdateState.Deleted, ct);
        if (entry is null)
        {
            return NotFound();
        }

        entry.UpdateState = UpdateState.Deleted;
        entry.UpdateDate = DateTime.UtcNow;
        entry.UpdateUserId = user.UserId;
        await db.SaveChangesAsync(ct);
        await jobs.QueueOpenAsync(ct);
        return null;
    }

    private static IEnumerable<string> Entries(string? value) => RecipientProfile.Lines(value).DistinctBy(Key);

    /// <summary>How two spellings of one mark compare: "DE 123 456 789" is "de123456789".</summary>
    private static string Key(string mark) => string.Concat(mark.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();

    private static string? Listed(string? wanted, string? current)
    {
        if (wanted is null)
        {
            return current;
        }

        var lines = RecipientProfile.Lines(wanted);
        return lines.Count == 0 ? null : string.Join('\n', lines);
    }

    private NameRefusal NotFound() => new(NameProblem.NotFound, "id", l["There is no such entry (or you may not see it)."].Value);

    private NameRefusal Forbidden() => new(NameProblem.Forbidden, string.Empty, l["Recipients are managed by administrators."].Value);
}
