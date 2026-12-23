using System.Text.Json;
using System.Text.Json.Serialization;
using MatPaper.Data;

namespace MatPaper.Services.Recognition;

/// <summary>The fields the recognition fills, as they are named in <see cref="RecognitionNotes"/> and in the API.</summary>
public static class RecognitionField
{
    public const string Recipient = "recipient";
    public const string Correspondent = "correspondent";
    public const string Type = "type";
    public const string Date = "date";
    public const string Title = "title";
    public const string Amount = "amount";
    public const string Number = "number";
    public const string DueDate = "due";
    public const string Project = "project";
    public const string Location = "location";

    /// <summary>One note per tag: <c>tag:12</c>.</summary>
    public static string Tag(long tagId) => "tag:" + tagId;
}

/// <summary>Who gave a field its value.</summary>
public static class RecognitionSource
{
    /// <summary>A person: never touched by the recognition again, not even when the person left it empty.</summary>
    public const string User = "user";

    /// <summary>The import rule (or group) that brought the document, or the metadata file that came with it.</summary>
    public const string Import = "import";

    /// <summary>The structured data of an e-invoice.</summary>
    public const string EInvoice = "einvoice";

    /// <summary>A mark somebody entered: the VAT id of a recipient, the keywords of a correspondent.</summary>
    public const string Marks = "marks";

    /// <summary>Read from the text by a rule of thumb (a date next to "Rechnungsdatum").</summary>
    public const string Text = "text";

    /// <summary>What a person decided for documents like this one.</summary>
    public const string Learned = "learned";

    /// <summary>MatAi.</summary>
    public const string Ai = "ai";

    /// <summary>The presets of the recipient.</summary>
    public const string Preset = "preset";
}

/// <summary>
/// Why a field has its value. <see cref="Kind"/> says what was recognised (<see cref="ReasonKind"/>), <see cref="Value"/> the piece of the document it was
/// recognised by; the pages put both into a sentence of the reader's language. Small on purpose: it is kept with every document.
/// </summary>
public sealed record RecognitionNote
{
    [JsonPropertyName("s")] public required string Source { get; init; }

    /// <summary>What it was recognised by, one of <see cref="ReasonKind"/>.</summary>
    [JsonPropertyName("k")] public string? Kind { get; init; }

    /// <summary>The text it was recognised by, shortened ("DE123456789", "Rechnungsdatum 05.06.2026").</summary>
    [JsonPropertyName("v")] public string? Value { get; init; }

    /// <summary>Learned: the most alike confirmed document. Its title is looked up when it is shown, so nobody reads the title of a document they may not see.</summary>
    [JsonPropertyName("d")] public long? DocumentId { get; init; }

    /// <summary>Learned: how many confirmed documents speak for it.</summary>
    [JsonPropertyName("n")] public int? Count { get; init; }

    /// <summary>Learned: how alike the most alike one is, 0 to 100.</summary>
    [JsonPropertyName("p")] public int? Percent { get; init; }

    /// <summary>Learned: the kinds of identifiers both have (iban, vat, tax, web, ref, mail).</summary>
    [JsonPropertyName("i")] public IReadOnlyList<string>? Identifiers { get; init; }

    /// <summary>Preset: the recipient whose preset it is.</summary>
    [JsonPropertyName("r")] public long? RecipientId { get; init; }

    /// <summary>A guess worth a second look.</summary>
    [JsonPropertyName("u")] public bool Unsure { get; init; }

    /// <summary>A person saw it and left it as it is.</summary>
    [JsonPropertyName("c")] public bool Confirmed { get; init; }

    public static RecognitionNote ByUser { get; } = new() { Source = RecognitionSource.User, Confirmed = true };
}

/// <summary>What a value was recognised by.</summary>
public static class ReasonKind
{
    public const string Rule = "rule";               // the import rule
    public const string Buyer = "buyer";             // the buyer of the e-invoice
    public const string Seller = "seller";           // the seller of the e-invoice
    public const string Vat = "vat";
    public const string Tax = "tax";
    public const string Iban = "iban";
    public const string CustomerNumber = "customer";
    public const string Mail = "mail";               // the address the mail went to, or one in the text
    public const string Address = "address";         // name and address in the address field
    public const string Name = "name";               // the name in the text
    public const string Sender = "sender";           // the recipient's own marks stand where the sender's do: a letter it wrote
    public const string Keyword = "keyword";         // a keyword or pattern somebody entered
    public const string Label = "label";             // a date or amount next to its word
    public const string Position = "position";       // a date in the head of the letter, the subject line
    public const string FileName = "file";
    public const string Similar = "similar";         // like confirmed documents
    public const string Habit = "habit";             // everything from this correspondent went there
    public const string Ai = "ai";
}

/// <summary>
/// The notes of a document, by field (<see cref="Document.Recognition"/>). They decide what the recognition may fill: an empty field nobody emptied on
/// purpose, or a value it found itself and nobody has confirmed.
/// </summary>
public sealed class RecognitionNotes
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

    private readonly Dictionary<string, RecognitionNote> _notes;

    public RecognitionNotes() => _notes = new(StringComparer.Ordinal);

    private RecognitionNotes(Dictionary<string, RecognitionNote> notes) => _notes = notes;

    public static RecognitionNotes Of(Document document) => Parse(document.Recognition);

    public static RecognitionNotes Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new RecognitionNotes();
        }

        try
        {
            var notes = JsonSerializer.Deserialize<Dictionary<string, RecognitionNote>>(json, Json);
            return notes is null ? new RecognitionNotes() : new RecognitionNotes(new Dictionary<string, RecognitionNote>(notes, StringComparer.Ordinal));
        }
        catch (JsonException)
        {
            return new RecognitionNotes();
        }
    }

    public string? ToJson() => _notes.Count == 0 ? null : JsonSerializer.Serialize(_notes, Json);

    public void SaveTo(Document document) => document.Recognition = ToJson();

    public RecognitionNote? this[string field] => _notes.GetValueOrDefault(field);

    public IReadOnlyDictionary<string, RecognitionNote> All => _notes;

    public void Set(string field, RecognitionNote note) => _notes[field] = note;

    public void Remove(string field) => _notes.Remove(field);

    /// <summary>
    /// Whether the recognition may set <paramref name="field"/>: always with <paramref name="overwrite"/> (a person asked for it), never when a person or the
    /// import decided it, else when it is empty or holds an unconfirmed value of the recognition itself. A value without a note is somebody's.
    /// </summary>
    public bool MaySet(string field, bool isEmpty, bool overwrite = false)
    {
        if (overwrite)
        {
            return true;
        }

        var note = this[field];
        if (note is null)
        {
            return isEmpty;
        }

        return !note.Confirmed && note.Source is not (RecognitionSource.User or RecognitionSource.Import);
    }

    /// <summary>
    /// A person saved the field: changed, it is theirs (an emptied one stays empty); unchanged, the value of the recognition is confirmed when
    /// <paramref name="confirm"/> (the document is taken into the archive), else it stays a suggestion.
    /// </summary>
    public void Decided(string field, bool changed, bool confirm)
    {
        if (changed)
        {
            _notes[field] = RecognitionNote.ByUser;
        }
        else if (confirm && this[field] is { Confirmed: false } note)
        {
            _notes[field] = note with { Confirmed = true };
        }
    }

    /// <summary>
    /// A person has seen the document and leaves it as it is now: everything that was recognised is confirmed – but for <paramref name="unseen"/>, the fields
    /// the person was not shown (found while the page was open; a client of the API that knows no recipients yet).
    /// </summary>
    public void ConfirmAll(IReadOnlyCollection<string>? unseen = null)
    {
        foreach (var field in _notes.Keys.Where(f => unseen?.Contains(f) != true).ToList())
        {
            Decided(field, changed: false, confirm: true);
        }
    }

    /// <summary>The tags a person took off again: they do not come back.</summary>
    public bool IsTagRefused(long tagId, bool isOnDocument)
        => !isOnDocument && this[RecognitionField.Tag(tagId)] is { Source: RecognitionSource.User };
}
