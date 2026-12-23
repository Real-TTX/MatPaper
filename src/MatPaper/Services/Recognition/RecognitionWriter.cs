using MatPaper.Data;

namespace MatPaper.Services.Recognition;

/// <summary>
/// Puts what was recognised into a document, field by field, with the note that says why. Every write goes through <see cref="RecognitionNotes.MaySet"/>: what
/// a person or the import decided stays (unless <paramref name="overwrite"/>: a person asked for it), and an empty find never empties a field. The caller
/// saves; the notes are written back with <see cref="Finish"/>.
/// </summary>
public sealed class RecognitionWriter(Document document, bool overwrite = false)
{
    private readonly HashSet<string> _changed = new(StringComparer.Ordinal);

    public Document Document => document;

    public RecognitionNotes Notes { get; } = RecognitionNotes.Of(document);

    /// <summary>The fields whose value is another one now.</summary>
    public IReadOnlySet<string> Changed => _changed;

    public bool MaySet(string field) => Notes.MaySet(field, IsEmpty(field), overwrite);

    public bool Recipient(long id, RecognitionNote note)
        => Set(RecognitionField.Recipient, document.RecipientId, id, v => { document.RecipientId = v; document.Recipient = null; }, note);

    public bool Correspondent(long id, RecognitionNote note)
        => Set(RecognitionField.Correspondent, document.CorrespondentId, id, v => { document.CorrespondentId = v; document.Correspondent = null; }, note);

    public bool Type(long id, RecognitionNote note)
        => Set(RecognitionField.Type, document.DocumentTypeId, id, v => { document.DocumentTypeId = v; document.DocumentType = null; }, note);

    public bool Date(DateTime date, RecognitionNote note)
        => Set(RecognitionField.Date, document.DocumentDate, DateTime.SpecifyKind(date.Date, DateTimeKind.Utc), v => document.DocumentDate = v, note);

    public bool DueDate(DateTime date, RecognitionNote note)
        => Set(RecognitionField.DueDate, document.DueDate, DateTime.SpecifyKind(date.Date, DateTimeKind.Utc), v => document.DueDate = v, note);

    public bool InvoiceNumber(string number, RecognitionNote note)
        => Set(RecognitionField.Number, document.InvoiceNumber, number, v => document.InvoiceNumber = v, note);

    public bool Project(long id, RecognitionNote note)
        => Set(RecognitionField.Project, document.ProjectId, id, v => { document.ProjectId = v; document.Project = null; }, note);

    /// <summary>A title is never empty (it starts as the file name): it is only replaced where the caller found that the file name says nothing.</summary>
    public bool Title(string title, RecognitionNote note)
    {
        if (!Notes.MaySet(RecognitionField.Title, isEmpty: true, overwrite))
        {
            return false;
        }

        Notes.Set(RecognitionField.Title, note);
        if (document.Title == title)
        {
            return false;
        }

        document.Title = title;
        _changed.Add(RecognitionField.Title);
        return true;
    }

    public bool Amounts(decimal gross, decimal? net, decimal? tax, string? currency, RecognitionNote note)
    {
        if (!MaySet(RecognitionField.Amount))
        {
            return false;
        }

        Notes.Set(RecognitionField.Amount, note);
        if ((document.GrossAmount, document.NetAmount, document.TaxAmount, document.Currency) == (gross, net, tax, currency))
        {
            return false;
        }

        (document.GrossAmount, document.NetAmount, document.TaxAmount, document.Currency) = (gross, net, tax, currency);
        _changed.Add(RecognitionField.Amount);
        return true;
    }

    /// <summary>
    /// Takes back a value the recognition found itself earlier and does not find any more (a mark was moved to another recipient); a person's value stays.
    /// </summary>
    public void Withdraw(string field)
    {
        if (Notes[field] is null || IsEmpty(field) || !Notes.MaySet(field, isEmpty: false))
        {
            return;
        }

        switch (field)
        {
            case RecognitionField.Recipient: document.RecipientId = null; document.Recipient = null; break;
            case RecognitionField.Correspondent: document.CorrespondentId = null; document.Correspondent = null; break;
            case RecognitionField.Type: document.DocumentTypeId = null; document.DocumentType = null; break;
            case RecognitionField.Date: document.DocumentDate = null; break;
            case RecognitionField.DueDate: document.DueDate = null; break;
            case RecognitionField.Number: document.InvoiceNumber = null; break;
            case RecognitionField.Amount: (document.GrossAmount, document.NetAmount, document.TaxAmount, document.Currency) = (null, null, null, null); break;
            case RecognitionField.Project: document.ProjectId = null; document.Project = null; break;
            default: return;
        }

        Notes.Remove(field);
        _changed.Add(field);
    }

    public void Finish() => Notes.SaveTo(document);

    private bool Set<T>(string field, T? current, T value, Action<T> set, RecognitionNote note)
        where T : struct
        => Write(field, current is T c && EqualityComparer<T>.Default.Equals(c, value), () => set(value), note);

    private bool Set(string field, string? current, string value, Action<string> set, RecognitionNote note)
        => Write(field, current == value, () => set(value), note);

    private bool Write(string field, bool same, Action set, RecognitionNote note)
    {
        if (!MaySet(field))
        {
            return false;
        }

        Notes.Set(field, note);
        if (same)
        {
            return false;
        }

        set();
        _changed.Add(field);
        return true;
    }

    private bool IsEmpty(string field) => field switch
    {
        RecognitionField.Recipient => document.RecipientId is null,
        RecognitionField.Correspondent => document.CorrespondentId is null && document.Correspondent is null,
        RecognitionField.Type => document.DocumentTypeId is null,
        RecognitionField.Date => document.DocumentDate is null,
        RecognitionField.DueDate => document.DueDate is null,
        RecognitionField.Number => string.IsNullOrWhiteSpace(document.InvoiceNumber),
        RecognitionField.Amount => document.GrossAmount is null,
        RecognitionField.Project => document.ProjectId is null,
        _ => true,
    };
}
