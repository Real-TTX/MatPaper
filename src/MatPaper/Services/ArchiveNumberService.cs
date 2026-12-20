using MatPaper.Configuration;
using MatPaper.Data;
using MatPaper.Services.Barcodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Services;

/// <summary>A number range as the settings list it: how many documents have a number in it, which number comes next and how far its labels are printed.</summary>
public sealed record ArchiveNumberRangeUse(ArchiveNumberRange Range, bool IsDefault, int Documents, long NextFree, long LastPrinted);

/// <summary>What the form of a number range sends. <see cref="IsDefault"/> puts it first; the first range cannot be put back, another one takes its place.</summary>
public sealed record ArchiveNumberRangeInput(string? Prefix, string? Name, int Digits, bool IsDefault);

/// <summary>Why a number range was not saved or deleted: the field of the form (empty: the form as a whole) and a message for a person.</summary>
public sealed record ArchiveNumberRangeRefusal(string Field, string Message);

/// <summary>The documents of an archive number.</summary>
public static class ArchiveNumberQueries
{
    /// <summary>The document that holds the number (a deleted one has given it up).</summary>
    public static IQueryable<Document> Holding(this IQueryable<Document> documents, ArchiveNumber wanted)
    {
        var (prefix, number) = (wanted.Prefix, wanted.Number);
        return documents.Where(d => d.ArchiveSerialNumber == number && d.ArchiveNumberPrefix == prefix && d.UpdateState != UpdateState.Deleted);
    }
}

/// <summary>
/// The archive serial numbers (ASN) of the paper originals and their number ranges: which number of a range comes next, whether one is taken, what has been
/// printed on labels so far, and the ranges themselves (kept in app.json, with the letters as their identity). A number belongs to one document that is not
/// deleted; a deleted document gives it up (it can be given again by hand), but the next free number is always behind everything that was ever used.
/// </summary>
public sealed class ArchiveNumberService(AppDbContext db, AppConfig config, ILogger<ArchiveNumberService> logger, IStringLocalizer<SharedResource> l)
{
    private const int MaxName = 60;

    /// <summary>The list of the ranges is replaced as a whole, one change at a time: a request that reads it never sees half of one.</summary>
    private static readonly Lock Changes = new();

    private List<ArchiveNumberRangeConfig> Ranges => (config.Barcodes ??= new BarcodeConfig()).Ranges;

    /// <summary>
    /// The number to give next in a range (the default one without letters): one behind the highest number ever given to a document (deleted ones included,
    /// their sticker may still be on a sheet in a folder) and behind the labels printed so far (those stickers are on paper whose scan has not arrived yet).
    /// </summary>
    public async Task<ArchiveNumber> NextFreeAsync(string? prefix, CancellationToken ct)
    {
        var wanted = config.ResolveBarcodeOptions().RangeOf(prefix).Prefix;
        var used = await db.Documents.AsNoTracking()
            .Where(d => d.ArchiveNumberPrefix == wanted && d.ArchiveSerialNumber != null)
            .MaxAsync(d => d.ArchiveSerialNumber, ct).ConfigureAwait(false) ?? 0;
        return new ArchiveNumber(wanted, Math.Max(used, LastPrinted(wanted)) + 1);
    }

    /// <summary>The number the labels of a range were printed up to (0 = no label has been printed).</summary>
    public long LastPrinted(string prefix) => Find(prefix)?.LastPrinted ?? 0;

    /// <summary>Remembers that labels of a range were printed up to this number. Never goes down; a config file that cannot be written is logged, not fatal.</summary>
    public void NotePrinted(string prefix, long last)
    {
        lock (Changes)
        {
            if (Find(prefix) is not { } range || last <= range.LastPrinted)
            {
                return;
            }

            range.LastPrinted = last;
            SaveBestEffort("the last printed archive number");
        }
    }

    /// <summary>The ranges in their order (the default one first) with what is in them.</summary>
    public async Task<IReadOnlyList<ArchiveNumberRangeUse>> ListAsync(CancellationToken ct)
    {
        var numbers = await db.Documents.AsNoTracking()
            .Where(d => d.ArchiveSerialNumber != null && d.ArchiveNumberPrefix != null)
            .GroupBy(d => d.ArchiveNumberPrefix!)
            .Select(g => new { Prefix = g.Key, Highest = g.Max(d => d.ArchiveSerialNumber), Count = g.Count(d => d.UpdateState != UpdateState.Deleted) })
            .ToDictionaryAsync(g => g.Prefix, ct).ConfigureAwait(false);

        var options = config.ResolveBarcodeOptions();
        return options.Ranges.Select((range, index) =>
        {
            var used = numbers.GetValueOrDefault(range.Prefix);
            var printed = LastPrinted(range.Prefix);
            return new ArchiveNumberRangeUse(range, index == 0, used?.Count ?? 0, Math.Max(used?.Highest ?? 0, printed) + 1, printed);
        }).ToList();
    }

    /// <summary>
    /// Makes a range (<paramref name="original"/> null) or changes the one with the letters <paramref name="original"/>. New letters go into every document of
    /// the range; the stickers on the papers keep what they say. Null when it is saved.
    /// </summary>
    public async Task<ArchiveNumberRangeRefusal?> SaveRangeAsync(string? original, ArchiveNumberRangeInput input, CancellationToken ct)
    {
        var before = original is null ? null : Find(original);
        if (original is not null && before is null)
        {
            return new ArchiveNumberRangeRefusal(string.Empty, l["This number range does not exist anymore."].Value);
        }

        var prefix = (input.Prefix ?? string.Empty).Trim();
        var name = (input.Name ?? string.Empty).Trim();
        if (!ArchiveNumberRange.IsValidPrefix(prefix))
        {
            return new ArchiveNumberRangeRefusal(nameof(input.Prefix), l["Use 1 to 8 letters."].Value);
        }

        if (Find(prefix) is { } same && same != before)
        {
            return new ArchiveNumberRangeRefusal(nameof(input.Prefix), l["Another number range has these letters already."].Value);
        }

        if (name.Length > MaxName)
        {
            return new ArchiveNumberRangeRefusal(nameof(input.Name), l["Enter at most {0} characters.", MaxName].Value);
        }

        if (input.Digits is < 1 or > ArchiveNumberRange.MaxDigits)
        {
            return new ArchiveNumberRangeRefusal(nameof(input.Digits), l["Enter a number between 1 and 12."].Value);
        }

        var options = config.ResolveBarcodeOptions();
        if ((options with { Ranges = [new ArchiveNumberRange(prefix)] }).ParseAsn(options.SeparatorText) is not null)
        {
            return new ArchiveNumberRangeRefusal(nameof(input.Prefix), l["The separator sheets say {0}: that would be read as a number of this range.", options.SeparatorText].Value);
        }

        var entry = new ArchiveNumberRangeConfig { Prefix = prefix, Name = name, Digits = input.Digits, LastPrinted = before?.LastPrinted ?? 0 };
        var ranges = Ranges.Select(r => r == before ? entry : r).ToList();
        if (before is null)
        {
            ranges.Add(entry);
        }

        if (input.IsDefault)
        {
            ranges.Remove(entry);
            ranges.Insert(0, entry);
        }

        if (before is null || before.Prefix == prefix)
        {
            return SaveRanges(ranges);
        }

        // the documents carry the letters: both change together or not at all (and programs that keep a copy hear of it)
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var (from, now) = (before.Prefix, DateTime.UtcNow);
        await db.Documents.Where(d => d.ArchiveNumberPrefix == from)
            .ExecuteUpdateAsync(d => d.SetProperty(x => x.ArchiveNumberPrefix, prefix).SetProperty(x => x.UpdateDate, now), ct).ConfigureAwait(false);
        if (SaveRanges(ranges) is { } refusal)
        {
            return refusal;
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>Deletes a range no document has a number in (the bin does not count). One range always stays. Null when it is gone.</summary>
    public async Task<ArchiveNumberRangeRefusal?> DeleteRangeAsync(string prefix, CancellationToken ct)
    {
        if (Find(prefix) is not { } range)
        {
            return null;
        }

        if (Ranges.Count == 1)
        {
            return new ArchiveNumberRangeRefusal(string.Empty, l["The last number range cannot be deleted. Switch the archive numbers off instead."].Value);
        }

        var letters = range.Prefix;
        var used = await db.Documents.CountAsync(d => d.ArchiveNumberPrefix == letters && d.ArchiveSerialNumber != null && d.UpdateState != UpdateState.Deleted, ct)
            .ConfigureAwait(false);
        return used > 0
            ? new ArchiveNumberRangeRefusal(string.Empty, l["{0} document(s) have a number in this range: it cannot be deleted.", used].Value)
            : SaveRanges(Ranges.Where(r => r != range).ToList());
    }

    /// <summary>
    /// The letters as a range of this MatPaper writes them. Letters no range has yet (a metadata file of another MatPaper, a document that comes back out of the
    /// bin) become a range of their own, like the names such a file brings along; letters that cannot be a range are the default one.
    /// </summary>
    public string EnsureRange(string? prefix)
    {
        var options = config.ResolveBarcodeOptions();
        if (options.FindRange(prefix) is { } known)
        {
            return known.Prefix;
        }

        var letters = prefix?.Trim();
        if (!ArchiveNumberRange.IsValidPrefix(letters))
        {
            return options.DefaultRange.Prefix;
        }

        lock (Changes)
        {
            if (Find(letters!) is null)
            {
                config.Barcodes.Ranges = [.. Ranges, new ArchiveNumberRangeConfig { Prefix = letters! }];
                SaveBestEffort("a new number range");
            }
        }

        return letters!;
    }

    /// <summary>
    /// At the start, after the migrations: numbers from the time before there were several ranges belong to the default one, and letters that documents carry but
    /// app.json does not know (it was lost or replaced) become ranges again.
    /// </summary>
    public async Task AdoptAsync(CancellationToken ct)
    {
        var letters = config.ResolveBarcodeOptions().DefaultRange.Prefix;
        var adopted = await db.Documents.Where(d => d.ArchiveSerialNumber != null && d.ArchiveNumberPrefix == null)
            .ExecuteUpdateAsync(d => d.SetProperty(x => x.ArchiveNumberPrefix, letters), ct).ConfigureAwait(false);
        if (adopted > 0)
        {
            logger.LogInformation("{Count} archive numbers belong to the number range {Prefix} now.", adopted, letters);
        }

        var inUse = await db.Documents.AsNoTracking()
            .Where(d => d.ArchiveSerialNumber != null && d.ArchiveNumberPrefix != null && d.UpdateState != UpdateState.Deleted)
            .Select(d => d.ArchiveNumberPrefix!).Distinct().ToListAsync(ct).ConfigureAwait(false);
        foreach (var prefix in inUse)
        {
            EnsureRange(prefix);
        }
    }

    private ArchiveNumberRangeConfig? Find(string prefix)
        => Ranges.FirstOrDefault(r => string.Equals(r.Prefix, prefix.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Writes the file first; the running app changes only when that worked.</summary>
    private ArchiveNumberRangeRefusal? SaveRanges(List<ArchiveNumberRangeConfig> ranges)
    {
        lock (Changes)
        {
            var updated = AppConfigLoader.Clone(config);
            updated.Barcodes ??= new BarcodeConfig();
            updated.Barcodes.Ranges = ranges;
            try
            {
                AppConfigLoader.Save(AppInfo.DataDir, updated);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var path = AppConfigLoader.ConfigPath(AppInfo.DataDir);
                logger.LogWarning(ex, "Could not write {ConfigPath}.", path);
                return new ArchiveNumberRangeRefusal(string.Empty, l["The settings could not be saved: {0} is not writable. Nothing was changed.", path].Value);
            }

            config.Barcodes.Ranges = ranges;
            return null;
        }
    }

    private void SaveBestEffort(string what)
    {
        try
        {
            AppConfigLoader.Save(AppInfo.DataDir, config);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not remember {What} in {ConfigPath}.", what, AppConfigLoader.ConfigPath(AppInfo.DataDir));
        }
    }
}
