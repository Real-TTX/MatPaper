using System.Text.Json;
using System.Text.Json.Serialization;
using MatPaper.Data;
using MatPaper.Services.Recognition;

namespace MatPaper.Services;

/// <summary>
/// The fields of a document as a form showed them; the form brings them back in a hidden input. The recognition goes on in the background while a page is open:
/// a field the person left as it was drawn is no decision of theirs, so what was found meanwhile stays.
/// </summary>
public sealed record SeenValues
{
    /// <summary>The name of the hidden input.</summary>
    public const string InputName = "seen";

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

    public string Title { get; init; } = string.Empty;
    public long? RecipientId { get; init; }
    public long? CorrespondentId { get; init; }
    public long? DocumentTypeId { get; init; }
    public DateTime? DocumentDate { get; init; }
    public long? ProjectId { get; init; }
    public IReadOnlyList<long> TagIds { get; init; } = [];

    /// <summary>The location the form had chosen, the default one for a document without a target.</summary>
    public long? StorageLocationId { get; init; }
    public decimal? GrossAmount { get; init; }
    public decimal? NetAmount { get; init; }
    public decimal? TaxAmount { get; init; }
    public string? Currency { get; init; }
    public DateTime? DueDate { get; init; }
    public string? InvoiceNumber { get; init; }

    public static SeenValues Of(Document document, long? shownLocationId) => new()
    {
        Title = document.Title,
        RecipientId = document.RecipientId,
        CorrespondentId = document.CorrespondentId,
        DocumentTypeId = document.DocumentTypeId,
        DocumentDate = document.DocumentDate,
        ProjectId = document.ProjectId,
        TagIds = document.DocumentTags.Select(t => t.TagId).ToList(),
        StorageLocationId = shownLocationId,
        GrossAmount = document.GrossAmount,
        NetAmount = document.NetAmount,
        TaxAmount = document.TaxAmount,
        Currency = document.Currency,
        DueDate = document.DueDate,
        InvoiceNumber = document.InvoiceNumber,
    };

    /// <summary>Null without the input (a form of an older page) or with one that is damaged: then every field of the form counts as entered.</summary>
    public static SeenValues? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SeenValues>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>
    /// The entered values with those the person left alone brought up to what the <paramref name="document"/> holds by now. <paramref name="unseen"/> gets the
    /// fields that changed meanwhile: nobody has looked at their values, so taking the document over does not confirm them.
    /// </summary>
    public DocumentValues Rebase(DocumentValues entered, Document document, ISet<string> unseen)
    {
        bool IsUntouched(string field, bool isSame, bool hasMoved)
        {
            if (isSame && hasMoved) { unseen.Add(field); }
            return isSame && hasMoved;
        }

        Posted<T> Current<T>(string field, Posted<T> value, T seen, T now)
            => value.Has && IsUntouched(field, EqualityComparer<T>.Default.Equals(value.Value, seen), !EqualityComparer<T>.Default.Equals(seen, now)) ? now : value;

        var result = entered with
        {
            Title = IsUntouched(RecognitionField.Title, entered.Title?.Trim() == Title.Trim(), Title != document.Title) ? document.Title : entered.Title,
            RecipientId = Current(RecognitionField.Recipient, entered.RecipientId, RecipientId, document.RecipientId),
            CorrespondentId = Current(RecognitionField.Correspondent, entered.CorrespondentId, CorrespondentId, document.CorrespondentId),
            DocumentTypeId = Current(RecognitionField.Type, entered.DocumentTypeId, DocumentTypeId, document.DocumentTypeId),
            DocumentDate = Current(RecognitionField.Date, entered.DocumentDate, DocumentDate, document.DocumentDate),
        };

        // Another recipient swapped its presets in front of the person: what these fields hold now is what they left there.
        if (result.RecipientId.Has && result.RecipientId.Value != document.RecipientId)
        {
            return result;
        }

        if (entered.TagIds is { } tags)
        {
            var now = document.DocumentTags.Select(t => t.TagId).ToHashSet();
            foreach (var tagId in now.Except(TagIds).Where(id => !tags.Contains(id)))
            {
                unseen.Add(RecognitionField.Tag(tagId));
            }

            // the tags put on and taken off in the form, on top of those it has now
            result = result with { TagIds = now.Except(TagIds.Except(tags)).Union(tags.Except(TagIds)).ToList() };
        }

        return result with
        {
            ProjectId = Current(RecognitionField.Project, entered.ProjectId, ProjectId, document.ProjectId),
            StorageLocationId = document.StorageLocationId is null
                ? entered.StorageLocationId
                : Current(RecognitionField.Location, entered.StorageLocationId, StorageLocationId, document.StorageLocationId),
        };
    }
}
