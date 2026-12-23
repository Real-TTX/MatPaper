using System.Globalization;
using MatPaper.Data;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services.Recognition;

/// <summary>A recipient a form offers, with its presets: the page fills and swaps them as soon as another recipient is chosen (matpaper.js).</summary>
public sealed record RecipientChoice(long Id, string Name, string? TagIds, long? ProjectId, long? StorageLocationId)
{
    public static Task<List<RecipientChoice>> AllAsync(AppDbContext db, CancellationToken ct)
        => db.Recipients.AsNoTracking()
            .Where(r => r.UpdateState != UpdateState.Deleted)
            .OrderBy(r => r.Name)
            .Select(r => new RecipientChoice(r.Id, r.Name, r.TagIds, r.ProjectId, r.StorageLocationId))
            .ToListAsync(ct);
}

/// <summary>
/// What the presets put into a form and what they must leave alone, so the script does with another recipient what <see cref="RecipientPresets"/> does on the
/// server. The first four are the names of the inputs of the form.
/// </summary>
public sealed record PresetState(string RecipientInput, string TagsInput, string ProjectInput, string LocationInput)
{
    /// <summary>The tags that are on the document as presets, nobody has confirmed them yet.</summary>
    public string GivenTags { get; init; } = string.Empty;

    /// <summary>Tags a person took off.</summary>
    public string RefusedTags { get; init; } = string.Empty;
    public bool ProjectGiven { get; init; }

    /// <summary>A person or the import left the project empty.</summary>
    public bool ProjectKept { get; init; }
    public bool LocationGiven { get; init; }

    /// <summary>The document has a target of its own, or stays where it is.</summary>
    public bool LocationKept { get; init; }

    /// <summary>The location a document without a target goes to.</summary>
    public long? DefaultLocationId { get; init; }

    public PresetState With(RecognitionNotes notes, IReadOnlyCollection<long> tagIds, long? projectId, long? locationId, bool staged, long? defaultLocationId)
    {
        static bool IsPreset(RecognitionNote? note) => note is { Source: RecognitionSource.Preset, Confirmed: false };
        static string Csv(IEnumerable<long> ids) => string.Join(',', ids.Select(id => id.ToString(CultureInfo.InvariantCulture)));

        return this with
        {
            GivenTags = Csv(tagIds.Where(id => IsPreset(notes[RecognitionField.Tag(id)]))),
            RefusedTags = Csv(notes.All.Keys
                .Where(key => key.StartsWith("tag:", StringComparison.Ordinal))
                .Select(key => long.TryParse(key.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
                .Where(id => id > 0 && notes.IsTagRefused(id, tagIds.Contains(id)))),
            ProjectGiven = projectId is not null && IsPreset(notes[RecognitionField.Project]),
            ProjectKept = projectId is null && !notes.MaySet(RecognitionField.Project, isEmpty: true),
            LocationGiven = staged && locationId is not null && IsPreset(notes[RecognitionField.Location]),
            LocationKept = !staged || (locationId is null ? !notes.MaySet(RecognitionField.Location, isEmpty: true) : !IsPreset(notes[RecognitionField.Location])),
            DefaultLocationId = defaultLocationId,
        };
    }
}
