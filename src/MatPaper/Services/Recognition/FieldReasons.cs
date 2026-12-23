using System.Globalization;
using MatPaper.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Services.Recognition;

/// <summary>
/// One sentence that says why a field has its value. <see cref="ExampleId"/> and <see cref="ExampleTitle"/> are the most alike confirmed document, only when
/// the reader may open it. <see cref="IsName"/>: it proposes a name for a field that is still empty.
/// </summary>
public sealed record FieldReason(string Text, bool Unsure, bool Given, long? ExampleId = null, string? ExampleTitle = null, bool IsName = false)
{
    /// <summary>The sentence without its link, for a screen reader.</summary>
    public string Plain => ExampleTitle is null ? Text : $"{Text} {ExampleTitle}";
}

/// <summary>A reason together with the value it is about: another value in the field hides it, the same one shows it again.</summary>
public sealed record ReasonLine(FieldReason Reason, string Value, string? About = null);

/// <summary>
/// What <c>_FieldReason</c> draws under one field: the name of the input, the label of the field and its reasons (several only for the tags, where the input
/// holds a list). <paramref name="Compact"/>: a mark on the line of the label that opens the sentence, instead of the sentence itself; with
/// <paramref name="Pill"/> the mark is a pill with that text (the amount of a row, which is no field there).
/// </summary>
public sealed record FieldReasonView(string Input, string Label, IReadOnlyList<ReasonLine> Lines, bool Compact, bool InList = false, string? Pill = null)
{
    public bool Unsure => Lines.Any(line => line.Reason.Unsure);
}

/// <summary>The reasons of one document by field (<see cref="RecognitionField"/>).</summary>
public sealed class DocumentReasons(IReadOnlyDictionary<string, FieldReason> reasons)
{
    public static readonly DocumentReasons None = new(new Dictionary<string, FieldReason>());

    public FieldReason? this[string field] => reasons.GetValueOrDefault(field);

    /// <summary>The reason of one field that holds <paramref name="value"/>; an empty field needs none, unless it is a name MatAi proposes for it.</summary>
    public FieldReasonView Of(string field, string input, string label, object? value, bool compact = true)
    {
        var text = value switch
        {
            null => string.Empty,
            DateTime date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
        };

        return new FieldReasonView(input, label, this[field] is { } reason && (text.Length > 0 || reason.IsName) ? [new ReasonLine(reason, text)] : [], compact);
    }

    /// <summary>The reasons of the tags, each with the name of its tag.</summary>
    public FieldReasonView OfTags(string input, string label, IEnumerable<long> tagIds, Func<long, string?> nameOf)
        => new(input, label,
            tagIds.Select(id => (Id: id, Reason: this[RecognitionField.Tag(id)], Name: nameOf(id)))
                .Where(tag => tag.Reason is not null && tag.Name is not null)
                .Select(tag => new ReasonLine(tag.Reason!, tag.Id.ToString(CultureInfo.InvariantCulture), tag.Name))
                .ToList(),
            Compact: true, InList: true);
}

/// <summary>
/// Puts the notes of the recognition (<see cref="RecognitionNotes"/>) into sentences of the reader's language, for the inbox and the document page. What a
/// person decided or confirmed needs no reason. The title of a learned document is looked up here and only for somebody who may open it.
/// </summary>
public sealed class FieldReasons(AppDbContext db, CurrentUser user, IStringLocalizer<SharedResource> l)
{
    public async Task<DocumentReasons> OfAsync(RecognitionNotes notes, CancellationToken ct)
        => (await OfAsync(new Dictionary<long, RecognitionNotes> { [0] = notes }, ct))[0];

    /// <summary>The reasons of several documents (a page of the inbox), with one query for the names they mention.</summary>
    public async Task<IReadOnlyDictionary<long, DocumentReasons>> OfAsync(IReadOnlyDictionary<long, RecognitionNotes> notesById, CancellationToken ct)
    {
        var shown = notesById.Values.SelectMany(n => n.All.Values).Where(IsShown).ToList();

        var exampleIds = shown.Where(n => n.DocumentId is not null).Select(n => n.DocumentId!.Value).Distinct().ToList();
        var examples = exampleIds.Count == 0
            ? []
            : await db.Documents.AsNoTracking().AccessibleTo(user)
                .Where(d => exampleIds.Contains(d.Id) && d.UpdateState != UpdateState.Deleted)
                .ToDictionaryAsync(d => d.Id, d => d.Title, ct);

        var recipientIds = shown.Where(n => n.RecipientId is not null).Select(n => n.RecipientId!.Value).Distinct().ToList();
        var recipients = recipientIds.Count == 0
            ? []
            : await db.Recipients.AsNoTracking().Where(r => recipientIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Name, ct);

        return notesById.ToDictionary(
            entry => entry.Key,
            entry => new DocumentReasons(entry.Value.All.Where(n => IsShown(n.Value)).ToDictionary(n => n.Key, n =>
            {
                var note = n.Value;
                var recipient = note.RecipientId is long recipientId ? recipients.GetValueOrDefault(recipientId) : null;
                var title = note.DocumentId is long id ? examples.GetValueOrDefault(id) : null;
                var text = Say(n.Key, note, recipient);
                return new FieldReason(
                    title is null ? text : l["{0}, for example", text].Value,
                    note.Unsure,
                    note.Source == RecognitionSource.Import,
                    title is null ? null : note.DocumentId,
                    title,
                    IsName: n.Key == RecognitionField.Correspondent && note is { Source: RecognitionSource.Ai, Value.Length: > 0 });
            })));
    }

    private static bool IsShown(RecognitionNote note) => !note.Confirmed && note.Source != RecognitionSource.User;

    private string Say(string field, RecognitionNote note, string? recipient) => note switch
    {
        { Source: RecognitionSource.Import } => l["Set by the import"].Value,
        { Source: RecognitionSource.Preset } => recipient is null ? l["Preset of the recipient"].Value : l["Preset of {0}", recipient].Value,
        { Source: RecognitionSource.Ai } or { Kind: ReasonKind.Ai } => With(note.Value, "Suggested by MatAi: {0}", "Suggested by MatAi"),
        { Kind: ReasonKind.Rule } => l["Set by the import"].Value,
        { Kind: ReasonKind.Habit } => l["As with the other documents of this correspondent"].Value,
        { Kind: ReasonKind.Similar } or { Source: RecognitionSource.Learned } => Learned(note),
        { Kind: ReasonKind.Buyer } => With(note.Value, "Buyer of the e-invoice: {0}", "Buyer of the e-invoice"),
        { Kind: ReasonKind.Seller } => With(note.Value, "Seller of the e-invoice: {0}", "Seller of the e-invoice"),
        { Kind: ReasonKind.Vat } => With(note.Value, "VAT ID {0} found", "VAT ID found"),
        { Kind: ReasonKind.Tax } => With(note.Value, "Tax number {0} found", "Tax number found"),
        { Kind: ReasonKind.Iban } => With(note.Value, "IBAN {0} found", "IBAN found"),
        { Kind: ReasonKind.CustomerNumber } => With(note.Value, "Customer number {0} found", "Customer number found"),
        { Kind: ReasonKind.Mail } => With(note.Value, "Mail address {0} found", "Mail address found"),
        { Kind: ReasonKind.Address } => l["Name and address in the address field"].Value,
        { Kind: ReasonKind.Name } => With(note.Value, "Name in the text: {0}", "Name in the text"),
        { Kind: ReasonKind.Sender } => field == RecognitionField.Recipient ? l["Is the sender of this letter"].Value : l["This letter was written to them"].Value,
        { Kind: ReasonKind.Keyword } => With(note.Value, "Keyword in the text: {0}", "Keyword in the text"),
        { Kind: ReasonKind.Label } => With(note.Value, "In the text: {0}", "Read from the text"),
        { Kind: ReasonKind.Position } => field == RecognitionField.Title ? l["Subject line of the letter"].Value : With(note.Value, "At the top of the letter: {0}", "At the top of the letter"),
        { Kind: ReasonKind.FileName } => l["From the file name"].Value,
        { Source: RecognitionSource.EInvoice } => l["From the e-invoice"].Value,
        { Source: RecognitionSource.Marks } => l["Known by its details"].Value,
        _ => l["Read from the text"].Value,
    };

    private string With(string? value, string text, string without)
        => string.IsNullOrWhiteSpace(value) ? l[without].Value : l[text, value].Value;

    /// <summary>"As with 3 confirmed documents (same IBAN, tax number)".</summary>
    private string Learned(RecognitionNote note)
    {
        var text = note.Count is > 1 ? l["As with {0} confirmed documents", note.Count].Value : l["As with a confirmed document"].Value;
        var same = (note.Identifiers ?? []).Select(IdentifierName).OfType<string>().Distinct().ToList();
        return same.Count == 0 ? text : $"{text} ({l["same {0}", string.Join(", ", same)].Value})";
    }

    private string? IdentifierName(string kind) => kind switch
    {
        "iban" => l["IBAN"].Value,
        "vat" => l["VAT ID"].Value,
        "tax" => l["tax number"].Value,
        "web" => l["web address"].Value,
        "ref" => l["customer number"].Value,
        "mail" => l["mail address"].Value,
        _ => null,
    };
}
