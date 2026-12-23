using System.Globalization;
using MatPaper.Data;
using MatPaper.Services.Recognition;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services;

public sealed class AnalysisOptions
{
    /// <summary>Overwrite fields that already have a value, a person's as well (default: only empty fields and values the recognition found itself).</summary>
    public bool Overwrite { get; init; }

    /// <summary>Create a correspondent from the other party of an e-invoice when none matches.</summary>
    public bool CreateMissingCorrespondents { get; init; } = true;

    /// <summary>A copy of the file the caller has open anyway, so it is not fetched from its storage a second time.</summary>
    public string? LocalFile { get; init; }

    /// <summary>Recognise again from what is stored (the text, the data of the e-invoice): no file is read and no correspondent created.</summary>
    public bool StoredOnly { get; init; }

    /// <summary>A document of the archive: only its recipient and the tags of that recipient, and only when it is sure.</summary>
    public bool RecipientOnly { get; init; }
}

/// <summary>What an analysis changed: the fields (<see cref="RecognitionField"/>) with another value than before.</summary>
public sealed record AnalysisResult(bool UsedInvoiceData, IReadOnlySet<string> Changed)
{
    /// <summary>The document is an e-invoice whose data could not be read (file missing, storage offline): nothing was changed, its text would only be guessed at.</summary>
    public bool FileUnreadable { get; init; }

    /// <summary>The data an e-invoice brings besides the fields (buyer, VAT id and account of the seller) changed.</summary>
    public bool ChangedFacts { get; init; }

    public bool ChangedRecipient => Changed.Contains(RecognitionField.Recipient);
    public bool ChangedType => Changed.Contains(RecognitionField.Type);
    public bool ChangedCorrespondent => Changed.Contains(RecognitionField.Correspondent);
    public bool ChangedDate => Changed.Contains(RecognitionField.Date);
    public bool ChangedInvoiceNumber => Changed.Contains(RecognitionField.Number);
    public bool AnythingChanged => ChangedFacts || Changed.Count > 0;
}

/// <summary>
/// Fills the fields of a document, one after the other, each with a note that says why (<see cref="RecognitionNotes"/>): what an e-invoice says, for whom the
/// document is, from whom, what it is, its date, amounts and numbers, tags and project, and what its recipient brings along. The readers recognise
/// (<see cref="RecipientReader"/>, <see cref="CorrespondentReader"/> …), the learning (<see cref="LearnedSuggestions"/>) adds what a person decided for
/// documents like it, <see cref="RecognitionWriter"/> keeps what a person or the import decided. Changes the tracked document; the caller saves.
/// </summary>
public sealed class DocumentAnalysisService
{
    private static readonly IReadOnlySet<string> Nothing = new HashSet<string>();

    // The document types whose total is worth reading; a statement or a contract also has sums in it, but none that is "the amount" of the document.
    private static readonly string[] MoneyWords =
    [
        "rechnung", "angebot", "auftragsbestätigung", "gutschrift", "mahnung", "zahlungserinnerung", "quittung", "beleg", "kassenbon", "kostenvoranschlag",
        "invoice", "quote", "offer", "order confirmation", "credit note", "reminder", "receipt",
    ];

    private static readonly string[] CreditWords = ["gutschrift", "credit note"];

    private readonly AppDbContext _db;
    private readonly DocumentStorageService _storage;
    private readonly InvoiceDataExtractor _invoices;
    private readonly LearnedSuggestions _learned;
    private readonly RecipientPresets _presets;
    private readonly ILogger<DocumentAnalysisService> _logger;

    public DocumentAnalysisService(
        AppDbContext db,
        DocumentStorageService storage,
        InvoiceDataExtractor invoices,
        LearnedSuggestions learned,
        RecipientPresets presets,
        ILogger<DocumentAnalysisService> logger)
    {
        _db = db;
        _storage = storage;
        _invoices = invoices;
        _learned = learned;
        _presets = presets;
        _logger = logger;
    }

    public async Task<AnalysisResult> AnalyzeAsync(Document document, AnalysisOptions options, long? actingUserId, CancellationToken ct)
    {
        await LoadTagsAsync(document, ct);
        if (options.RecipientOnly)
        {
            return await AssignRecipientAsync(document, actingUserId, ct);
        }

        var (invoice, isStored, isUnreadable) = await InvoiceOfAsync(document, options, ct);
        if (isUnreadable)
        {
            return new AnalysisResult(false, Nothing) { FileUnreadable = true };
        }

        var run = new Run
        {
            Document = document,
            Options = options,
            ActingUserId = actingUserId,
            Writer = new RecognitionWriter(document, options.Overwrite),
            Input = await InputAsync(document, invoice, ct),
            IsStored = isStored,
        };

        // The facts first: the learning knows a sender by its VAT id and account.
        var changedFacts = invoice is not null && !isStored && ApplyInvoiceFacts(run, invoice);
        var references = invoice is null ? ReferenceReader.Read(run.Input) : new ReferenceReading();
        changedFacts |= invoice is null && ApplySellerMarks(run, references);

        run.Index = await _learned.IndexAsync(_db, ct);
        run.Print = LearnedSuggestions.PrintOf(document);
        run.Ranking = run.Index.Rank(run.Print, LearnedSuggestions.VisibleTo(document.OwnerId), document.Id);

        var recipient = ApplyRecipient(run);
        ApplyCorrespondent(run, recipient);
        ApplyUsualRecipient(run, recipient);
        ApplyType(run);
        ApplyDate(run);
        ApplyReferences(run, references);
        ApplyAmounts(run);
        await ApplyLabelsAsync(run, ct);
        await ApplyPresetsAsync(run, ct);
        ApplyTitle(run);

        run.Writer.Finish();
        run.Changed.UnionWith(run.Writer.Changed);
        return new AnalysisResult(invoice is not null, run.Changed) { ChangedFacts = changedFacts };
    }

    /// <summary>One analysis: the document, what is known about it, and what has changed so far.</summary>
    private sealed class Run
    {
        public required Document Document { get; init; }
        public required AnalysisOptions Options { get; init; }
        public required long? ActingUserId { get; init; }
        public required RecognitionWriter Writer { get; init; }
        public required RecognitionInput Input { get; init; }

        /// <summary>The data of the e-invoice is what the document keeps of it, not its file.</summary>
        public required bool IsStored { get; init; }
        public LearnedIndex Index { get; set; } = LearnedIndex.Empty;
        public DocumentFingerprint Print { get; set; } = DocumentFingerprint.Empty;
        public IReadOnlyList<LearnedIndex.Candidate> Ranking { get; set; } = [];

        /// <summary>What was changed past the writer: tags, a location, a correspondent that was just made.</summary>
        public HashSet<string> Changed { get; } = new(StringComparer.Ordinal);

        /// <summary>The correspondent it has by now; none while it is one that was just made: nothing is known of its letters.</summary>
        public long? CorrespondentId => Document.Correspondent is { Id: 0 } ? null : Document.CorrespondentId;

        /// <summary>It still waits for a person, or was filed without one: there is somebody to look at suggestions, or nobody whose choice they would disturb.</summary>
        public bool IsOpen => Document.ReviewState == ReviewState.Pending || Document.IsAutoFiled;

        /// <summary>
        /// The field has a value this run cannot do better than: MatAi's where the rules have nothing sure, and what the file of an e-invoice said while only the
        /// part of it that is stored is looked at.
        /// </summary>
        public bool Keeps(string field, RecognitionNote? found)
        {
            var isThere = field switch
            {
                RecognitionField.Recipient => Input.Recipients.Any(r => r.Id == Document.RecipientId),
                RecognitionField.Correspondent => Input.Correspondents.Any(c => c.Id == Document.CorrespondentId),
                RecognitionField.Type => Input.Types.Any(t => t.Id == Document.DocumentTypeId),
                _ => true,
            };
            return isThere && Writer.Notes[field] switch
            {
                { Source: RecognitionSource.Ai, Confirmed: false } => found is null or { Unsure: true },
                { Source: RecognitionSource.EInvoice, Confirmed: false } => IsStored && found?.Source != RecognitionSource.EInvoice,
                _ => false,
            };
        }
    }

    // ----- for whom ---------------------------------------------------------------------------------------

    private static RecipientReading? ApplyRecipient(Run run)
    {
        var writer = run.Writer;
        if (!writer.MaySet(RecognitionField.Recipient))
        {
            // Somebody decided it: only whether the recipient wrote the document is still to be found out.
            var given = run.Input.Recipients.Where(r => r.Id == run.Document.RecipientId).ToList();
            return given.Count == 0 ? null
                : RecipientReader.Read(run.Input with { Recipients = given }) ?? new RecipientReading(given[0].Id, IsSender: false, RecognitionNote.ByUser);
        }

        // An identifier that always went to one recipient goes before a guess of the rules.
        var reading = RecipientReader.Read(run.Input);
        if (reading is null or { Note.Unsure: true } && LearnedRecipientOf(run) is { Confidence: >= LearnedRecipientMatch.High } match)
        {
            reading = new RecipientReading(match.RecipientId, reading is { IsSender: true } && reading.RecipientId == match.RecipientId, NoteOf(match));
        }

        if (reading is not null && !run.Keeps(RecognitionField.Recipient, reading.Note))
        {
            writer.Recipient(reading.RecipientId, reading.Note);
        }

        return reading;
    }

    /// <summary>Nothing in the document names its recipient: the one who gets the letters of its correspondent, else an earlier find is taken back.</summary>
    private static void ApplyUsualRecipient(Run run, RecipientReading? reading)
    {
        var writer = run.Writer;
        if (reading is not null || !writer.MaySet(RecognitionField.Recipient))
        {
            return;
        }

        var match = LearnedRecipientOf(run);
        var note = match is null ? null : NoteOf(match);
        if (run.Keeps(RecognitionField.Recipient, note))
        {
            return;
        }

        if (match is not null)
        {
            writer.Recipient(match.RecipientId, note!);
        }
        else
        {
            writer.Withdraw(RecognitionField.Recipient);
        }
    }

    private static LearnedRecipientMatch? LearnedRecipientOf(Run run) => LearnedRecipientOf(run.Index, run.Print, run.CorrespondentId, run.Document, run.Input);

    private static LearnedRecipientMatch? LearnedRecipientOf(LearnedIndex index, DocumentFingerprint print, long? correspondentId, Document document, RecognitionInput input)
    {
        var match = index.MatchRecipient(print, correspondentId, LearnedSuggestions.VisibleTo(document.OwnerId), document.Id);

        // a letter that names somebody else is not for the one its sender usually writes to
        return match is { Confidence: < LearnedRecipientMatch.High } && RecipientReader.IsToSomebodyElse(input) ? null : match;
    }

    private static RecognitionNote NoteOf(LearnedRecipientMatch match) => new()
    {
        Source = RecognitionSource.Learned,
        Kind = match.IsHabit ? ReasonKind.Habit : ReasonKind.Similar,
        Count = match.Supporting,
        Percent = (int)Math.Round(match.Confidence * 100),
        DocumentId = match.SimilarDocumentId,
        Identifiers = match.KeyKinds.Count > 0 ? match.KeyKinds : null,
        Unsure = match.IsHabit,
    };

    /// <summary>"Assign the archive": only the recipient and its tags, only what is sure; project, place and every other field stay as a person left them.</summary>
    private async Task<AnalysisResult> AssignRecipientAsync(Document document, long? actingUserId, CancellationToken ct)
    {
        var writer = new RecognitionWriter(document);
        if (!writer.MaySet(RecognitionField.Recipient))
        {
            return new AnalysisResult(document.IsEInvoice, Nothing);
        }

        var input = await InputAsync(document, StoredInvoice(document), ct);
        var found = (Id: 0L, Note: (RecognitionNote?)null);
        if (RecipientReader.Read(input) is { Note: { Unsure: false, Source: RecognitionSource.EInvoice or RecognitionSource.Marks } } reading)
        {
            found = (reading.RecipientId, reading.Note);
        }
        else if (LearnedRecipientOf(await _learned.IndexAsync(_db, ct, mayBeOld: true), LearnedSuggestions.PrintOf(document), document.CorrespondentId, document, input)
            is { Confidence: >= LearnedRecipientMatch.High } match)
        {
            found = (match.RecipientId, NoteOf(match));
        }

        var changed = new HashSet<string>(StringComparer.Ordinal);
        if (found.Note is not null && writer.Recipient(found.Id, found.Note))
        {
            var before = document.DocumentTags.Select(t => t.TagId).ToHashSet();
            await _presets.ApplyAsync(document, found.Id, writer.Notes, actingUserId, ct, tagsOnly: true);
            AddTagChanges(changed, before, document);
            changed.Add(RecognitionField.Recipient);
        }

        writer.Finish();
        return new AnalysisResult(document.IsEInvoice, changed);
    }

    // ----- from whom --------------------------------------------------------------------------------------

    /// <summary>
    /// The marks somebody entered (keywords, mail address) and the seller of an e-invoice that is in the list go first, then what a person did with letters like
    /// this one, then the name. Only the other party of an e-invoice is created when it is not in the list.
    /// </summary>
    private void ApplyCorrespondent(Run run, RecipientReading? recipient)
    {
        var writer = run.Writer;
        if (!writer.MaySet(RecognitionField.Correspondent))
        {
            return;
        }

        var reading = CorrespondentReader.Read(run.Input, recipient);
        var isSure = reading is { CorrespondentId: not null, Note: { Unsure: false, Source: RecognitionSource.Marks or RecognitionSource.EInvoice } };

        // An own letter looks like every other own letter, whoever it went to.
        var learned = isSure || recipient is { IsSender: true, Note.Unsure: false } ? null : LearnedCorrespondent(run, recipient);
        if (learned is not null)
        {
            writer.Correspondent(learned.CorrespondentId, new RecognitionNote
            {
                Source = RecognitionSource.Learned,
                Kind = ReasonKind.Similar,
                DocumentId = learned.SimilarDocumentId,
                Count = learned.Supporting,
                Percent = (int)Math.Round(learned.Similarity * 100),
                Identifiers = learned.KeyKinds is { Count: > 0 } kinds ? kinds : null,
            });
            return;
        }

        if (run.Keeps(RecognitionField.Correspondent, reading?.Note))
        {
            return;
        }

        if (reading?.CorrespondentId is long id)
        {
            writer.Correspondent(id, reading.Note);
        }
        else if (reading?.NewName is { } name && run.Input.Invoice is not null && run.Options is { CreateMissingCorrespondents: true, StoredOnly: false })
        {
            Create(run, name, reading.Note);
        }
        else
        {
            writer.Withdraw(RecognitionField.Correspondent);
        }
    }

    private static LearnedMatch? LearnedCorrespondent(Run run, RecipientReading? recipient)
    {
        if (run.Index.Decide(run.Ranking) is not { } match || run.Input.Correspondents.FirstOrDefault(c => c.Id == match.CorrespondentId) is not { } known)
        {
            return null;
        }

        // taught before the recipients were entered: the own company is not who wrote a letter to it
        return CorrespondentReader.IsOwnSide(run.Input, recipient, known.Name) ? null : match;
    }

    private void Create(Run run, string name, RecognitionNote note)
    {
        var now = DateTime.UtcNow;
        var created = new Correspondent
        {
            Name = name.Length > 200 ? name[..200] : name,
            UpdateState = UpdateState.Created,
            CreateDate = now,
            UpdateDate = now,
            CreateUserId = run.ActingUserId,
            UpdateUserId = run.ActingUserId,
        };
        _db.Correspondents.Add(created);
        run.Document.Correspondent = created; // EF sets CorrespondentId on save
        run.Writer.Notes.Set(RecognitionField.Correspondent, note);
        run.Changed.Add(RecognitionField.Correspondent);
    }

    // ----- what it is -------------------------------------------------------------------------------------

    private static void ApplyType(Run run)
    {
        var writer = run.Writer;
        if (!writer.MaySet(RecognitionField.Type))
        {
            return;
        }

        if (run.Input.Invoice is { } invoice && InvoiceType(run.Input.Types, invoice.IsCreditNote) is { } type)
        {
            writer.Type(type.Id, new RecognitionNote { Source = RecognitionSource.EInvoice });
            return;
        }

        // The type most close twins from the same correspondent have; the letters of another one with the same text say nothing about it.
        if (run.CorrespondentId is long correspondentId
            && run.Ranking.FirstOrDefault(c => c.CorrespondentId == correspondentId) is { TypeId: long learned, Conflicts: 0 } twin
            && run.Input.Types.Any(t => t.Id == learned))
        {
            writer.Type(learned, new RecognitionNote
            {
                Source = RecognitionSource.Learned,
                Kind = ReasonKind.Similar,
                DocumentId = twin.Twin.Id,
                Count = Math.Max(1, twin.Supporting),
                Percent = (int)Math.Round(twin.Similarity * 100),
            });
            return;
        }

        // There is no type for credit notes, and the text of one reads like an invoice: better none than the wrong one.
        var reading = run.Input.Invoice is { IsCreditNote: true } ? null : TypeReader.Read(run.Input);
        if (run.Keeps(RecognitionField.Type, reading?.Note))
        {
            return;
        }

        if (reading is not null)
        {
            writer.Type(reading.TypeId, reading.Note);
        }
        else
        {
            writer.Withdraw(RecognitionField.Type);
        }
    }

    /// <summary>The type of an e-invoice: by its name, else the one with that keyword (a renamed type).</summary>
    private static NamedCandidate? InvoiceType(IReadOnlyList<NamedCandidate> types, bool isCreditNote)
    {
        string[] names = isCreditNote ? ["Gutschrift", "Credit note"] : ["Rechnung", "Invoice"];
        return names.Select(n => types.FirstOrDefault(t => t.Name.Trim().Equals(n, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(t => t is not null)
            ?? names.Select(n => new WordText(n)).Select(n => types.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Pattern) && KeywordPattern.Of(t.Pattern).Find(n).Any()))
                .FirstOrDefault(t => t is not null);
    }

    // ----- date, numbers, amounts -------------------------------------------------------------------------

    private static void ApplyDate(Run run)
    {
        var reading = run.Input.Invoice?.InvoiceDate is DateTime issued
            ? new DateReading(issued, new RecognitionNote { Source = RecognitionSource.EInvoice })
            : DateReader.Read(run.Input);
        if (run.Keeps(RecognitionField.Date, reading?.Note))
        {
            return;
        }

        if (reading is not null)
        {
            run.Writer.Date(reading.Date, reading.Note);
        }
        else
        {
            run.Writer.Withdraw(RecognitionField.Date);
        }
    }

    private static void ApplyReferences(Run run, ReferenceReading references)
    {
        var writer = run.Writer;
        if (run.Input.Invoice is { } invoice)
        {
            var given = new RecognitionNote { Source = RecognitionSource.EInvoice };
            if (!string.IsNullOrWhiteSpace(invoice.InvoiceNumber)) { writer.InvoiceNumber(invoice.InvoiceNumber.Trim(), given); }
            if (invoice.DueDate is DateTime payable) { writer.DueDate(payable, given); }
            return;
        }

        var note = new RecognitionNote { Source = RecognitionSource.Text, Kind = ReasonKind.Label };
        if (!string.IsNullOrWhiteSpace(references.InvoiceNumber))
        {
            writer.InvoiceNumber(references.InvoiceNumber, note);
        }
        else if (!run.Keeps(RecognitionField.Number, null))
        {
            writer.Withdraw(RecognitionField.Number);
        }

        if (references.DueDate is DateTime due)
        {
            writer.DueDate(due, note);
        }
        else if (!run.Keeps(RecognitionField.DueDate, null))
        {
            writer.Withdraw(RecognitionField.DueDate);
        }
    }

    /// <summary>VAT id and account of the sender, when the text names them: what the sender is known by next time. The own ones say nothing.</summary>
    private static bool ApplySellerMarks(Run run, ReferenceReading references)
    {
        var document = run.Document;
        var own = run.Input.Recipients.SelectMany(r => r.VatIds.Concat(r.Ibans)).Select(MarkText.Compact).ToHashSet(StringComparer.Ordinal);
        string? Foreign(string? mark) => string.IsNullOrWhiteSpace(mark) || own.Contains(MarkText.Compact(mark)) ? null : mark.Trim();

        var before = (document.SellerVatId, document.SellerIban);
        document.SellerVatId = Foreign(references.SellerVatId) ?? Foreign(document.SellerVatId);
        document.SellerIban = Foreign(references.SellerIban) ?? Foreign(document.SellerIban);
        return before != (document.SellerVatId, document.SellerIban);
    }

    /// <summary>The total of an invoice or a quote without structured data, read from its text.</summary>
    private static void ApplyAmounts(Run run)
    {
        if (run.Input.Invoice is not null)
        {
            return;
        }

        if (AmountsOf(run.Input, TypeName(run)) is var (amount, note))
        {
            if (!run.Keeps(RecognitionField.Amount, note))
            {
                run.Writer.Amounts(amount.Gross, amount.Net, amount.Tax, amount.Currency, note);
            }
        }
        else if (!run.Keeps(RecognitionField.Amount, null))
        {
            run.Writer.Withdraw(RecognitionField.Amount);
        }
    }

    /// <summary>Whether a document of this type has a total worth reading; one without a type may have.</summary>
    internal static bool HasTotal(string? typeName)
        => typeName?.ToLowerInvariant() is not { } name || (MoneyWords.Any(name.Contains) && !name.Contains("gehalt") && !name.Contains("lohn"));

    private static (AmountGuess Amount, RecognitionNote Note)? AmountsOf(RecognitionInput input, string? typeName)
    {
        if (!HasTotal(typeName) || InvoiceAmountReader.Read(input.Text) is not { } amount)
        {
            return null;
        }

        // A credit note gives money back: negative, so a sum over invoices and credit notes is right. Not everybody has a type of that name.
        if ((typeName?.ToLowerInvariant() is { } name && CreditWords.Any(name.Contains)) || TypeReader.KindOf(new LetterText(input.Text), input) == LetterKind.CreditNote)
        {
            static decimal? Back(decimal? value) => value is decimal v ? -Math.Abs(v) : null;
            amount = amount with { Gross = -Math.Abs(amount.Gross), Net = Back(amount.Net), Tax = Back(amount.Tax) };
        }

        return (amount, new RecognitionNote
        {
            Source = RecognitionSource.Text, Kind = ReasonKind.Label, Value = amount.Text is { } words ? LetterText.Shorten(words, 60) : null, Unsure = amount.Unsure,
        });
    }

    /// <summary>
    /// "Read the amounts" of the archive: fills those of a document that has none, only when the total is sure. An amount without a note may be somebody's: it is
    /// only put right when it is the net or the tax of the total found (what the recognition took for the total before it kept notes), and completed when it is
    /// the total itself. True when something changed; the caller saves.
    /// </summary>
    internal async Task<bool> ReadAmountsAsync(Document document, CancellationToken ct)
    {
        if (document.IsEInvoice)
        {
            return false;
        }

        var input = await InputAsync(document, invoice: null, ct);
        if (AmountsOf(input, input.Types.FirstOrDefault(t => t.Id == document.DocumentTypeId)?.Name) is not var (amount, note) || note.Unsure)
        {
            return false;
        }

        var isPart = RecognitionNotes.Of(document)[RecognitionField.Amount] is null && document.GrossAmount is decimal stored
            && (stored == amount.Gross ? document is { NetAmount: null, TaxAmount: null } && amount.Net is not null : stored == amount.Net || stored == amount.Tax);
        var writer = new RecognitionWriter(document, overwrite: isPart);
        var isChanged = writer.Amounts(amount.Gross, amount.Net, amount.Tax, amount.Currency, note);
        writer.Finish();
        return isChanged;
    }

    private static string? TypeName(Run run) => run.Input.Types.FirstOrDefault(t => t.Id == run.Document.DocumentTypeId)?.Name;

    // ----- tags, project, presets, title ------------------------------------------------------------------

    /// <summary>The tags and the project the documents of this correspondent and type have.</summary>
    private async Task ApplyLabelsAsync(Run run, CancellationToken ct)
    {
        if (!run.IsOpen)
        {
            return;
        }

        var document = run.Document;
        var notes = run.Writer.Notes;
        var labels = run.CorrespondentId is long correspondentId
            ? run.Index.Labels(correspondentId, document.DocumentTypeId, document.RecipientId, LearnedSuggestions.VisibleTo(document.OwnerId), document.Id)
            : LearnedLabels.None;

        foreach (var link in document.DocumentTags
            .Where(t => notes[RecognitionField.Tag(t.TagId)] is { Source: RecognitionSource.Learned, Confirmed: false } && labels.Tags.All(l => l.TagId != t.TagId)).ToList())
        {
            document.DocumentTags.Remove(link);
            _db.DocumentTags.Remove(link);
            notes.Remove(RecognitionField.Tag(link.TagId));
            run.Changed.Add(RecognitionField.Tag(link.TagId));
        }

        var wanted = labels.Tags.Where(t => document.DocumentTags.All(link => link.TagId != t.TagId) && !notes.IsTagRefused(t.TagId, isOnDocument: false)).ToList();
        var ids = wanted.Select(t => t.TagId).ToList();
        var known = ids.Count == 0 ? [] : await _db.Tags.Where(t => ids.Contains(t.Id) && t.UpdateState != UpdateState.Deleted).Select(t => t.Id).ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var tag in wanted.Where(t => known.Contains(t.TagId)))
        {
            document.DocumentTags.Add(new DocumentTag
            {
                DocumentId = document.Id, TagId = tag.TagId, CreateDate = now, UpdateDate = now, CreateUserId = run.ActingUserId, UpdateUserId = run.ActingUserId,
            });
            notes.Set(RecognitionField.Tag(tag.TagId), Habit(tag.Count, tag.SimilarDocumentId));
            run.Changed.Add(RecognitionField.Tag(tag.TagId));
        }

        var isLearnedProject = notes[RecognitionField.Project] is { Source: RecognitionSource.Learned, Confirmed: false };
        if (labels.ProjectId is long projectId && (document.ProjectId is null || isLearnedProject) && await KeepsToItselfAsync(projectId, document, ct))
        {
            run.Writer.Project(projectId, Habit(labels.ProjectCount, labels.ProjectDocumentId));
        }
        else if (isLearnedProject)
        {
            run.Writer.Withdraw(RecognitionField.Project);
        }

        static RecognitionNote Habit(int count, long? documentId)
            => new() { Source = RecognitionSource.Learned, Kind = ReasonKind.Habit, Count = count, DocumentId = documentId };
    }

    private Task<bool> KeepsToItselfAsync(long projectId, Document document, CancellationToken ct)
        => _db.Projects.ThatKeepToThemselves(document).AnyAsync(p => p.Id == projectId, ct);

    private async Task ApplyPresetsAsync(Run run, CancellationToken ct)
    {
        if (!run.IsOpen && !run.Writer.Changed.Contains(RecognitionField.Recipient))
        {
            return;
        }

        var document = run.Document;
        var before = (Tags: document.DocumentTags.Select(t => t.TagId).ToHashSet(), document.ProjectId, document.StorageLocationId);
        var recipient = run.Writer.Notes[RecognitionField.Recipient];
        await _presets.ApplyAsync(document, IsOpenGuessOfAi(recipient) ? null : document.RecipientId, run.Writer.Notes, run.ActingUserId, ct, isGuess: recipient is { Unsure: true, Confirmed: false });
        AddTagChanges(run.Changed, before.Tags, document);
        if (before.ProjectId != document.ProjectId) { run.Changed.Add(RecognitionField.Project); }
        if (before.StorageLocationId != document.StorageLocationId) { run.Changed.Add(RecognitionField.Location); }
    }

    /// <summary>A recipient MatAi suggested hands on nothing until a person has taken it over (<see cref="DocumentActions.ConfirmAsync"/>).</summary>
    internal static bool IsOpenGuessOfAi(RecognitionNote? recipient) => recipient is { Source: RecognitionSource.Ai, Confirmed: false };

    private static void AddTagChanges(HashSet<string> changed, HashSet<long> before, Document document)
    {
        var after = document.DocumentTags.Select(t => t.TagId).ToHashSet();
        after.SymmetricExceptWith(before);
        changed.UnionWith(after.Select(RecognitionField.Tag));
    }

    /// <summary>A title is only made where the file name says nothing ("Scan0001") and nobody gave the document one.</summary>
    private static void ApplyTitle(Run run)
    {
        var document = run.Document;
        var isOpen = document.Title == run.Input.FileName || run.Writer.Notes[RecognitionField.Title] is { Confirmed: false, Source: not (RecognitionSource.User or RecognitionSource.Import) };
        if (isOpen && TitleReader.IsMeaningless(run.Input.FileName)
            && TitleReader.Read(run.Input, TypeName(run), document.InvoiceNumber, document.DocumentDate) is { } reading
            && !run.Keeps(RecognitionField.Title, reading.Note))
        {
            run.Writer.Title(reading.Title, reading.Note);
        }
    }

    // ----- the e-invoice ----------------------------------------------------------------------------------

    /// <summary>The structured facts of an e-invoice. What a person corrected in a field stays; who the parties are is not theirs to correct.</summary>
    private static bool ApplyInvoiceFacts(Run run, InvoiceData invoice)
    {
        var document = run.Document;
        var before = (document.IsEInvoice, document.SellerVatId, document.SellerIban, document.BuyerName, document.BuyerReference, document.OcrText);

        document.IsEInvoice = true;
        document.SellerVatId = invoice.SellerVatId;
        document.SellerIban = invoice.SellerIban;
        document.BuyerName = invoice.BuyerName;
        document.BuyerReference = invoice.BuyerReference;

        // A credit note gives money back: its amounts are kept negative, so a sum over invoices and credit notes is right.
        decimal? Signed(decimal? value) => invoice.IsCreditNote && value is decimal v ? -Math.Abs(v) : value;
        if (Signed(invoice.GrossAmount ?? (invoice.NetAmount is decimal net ? net + (invoice.TaxAmount ?? 0) : invoice.DueAmount)) is decimal gross)
        {
            run.Writer.Amounts(gross, Signed(invoice.NetAmount), Signed(invoice.TaxAmount), string.IsNullOrWhiteSpace(invoice.Currency) ? null : invoice.Currency,
                new RecognitionNote { Source = RecognitionSource.EInvoice });
        }

        document.OcrText = WithSummary(TextOf(document), invoice.ToSummary());
        return before != (document.IsEInvoice, document.SellerVatId, document.SellerIban, document.BuyerName, document.BuyerReference, document.OcrText);
    }

    private const string SummaryStart = "E-Rechnung · ";

    /// <summary>The summary of an e-invoice stands as the last line of its text, so the search finds what only its data says.</summary>
    private static string WithSummary(string text, string summary) => string.IsNullOrWhiteSpace(text) ? summary : text + "\n" + summary;

    /// <summary>A text that was read again, with the summary the document has.</summary>
    internal static string WithSummaryOf(Document document, string text)
        => document.IsEInvoice && SummaryOf(document) is { } summary ? WithSummary(text, summary) : text;

    private static string? SummaryOf(Document document)
        => document.OcrText?.Split('\n').LastOrDefault(l => l.StartsWith(SummaryStart, StringComparison.Ordinal));

    /// <summary>The text without the summary line of the e-invoice, which would tell the readers what they are to find.</summary>
    private static string TextOf(Document document)
        => document.IsEInvoice && document.OcrText is { } text
            ? string.Join('\n', text.Split('\n').Where(l => !l.StartsWith(SummaryStart, StringComparison.Ordinal)))
            : document.OcrText ?? string.Empty;

    /// <summary>
    /// The structured data of the document, or none. An e-invoice whose file cannot be read right now is reported: its text would only lead to worse values than
    /// it has. One whose file is there without the data (its XML was lost, the values came with a metadata file) has what the document keeps of it.
    /// </summary>
    private async Task<(InvoiceData? Invoice, bool IsStored, bool IsUnreadable)> InvoiceOfAsync(Document document, AnalysisOptions options, CancellationToken ct)
    {
        if (options.StoredOnly)
        {
            return (StoredInvoice(document), true, false);
        }

        try
        {
            return await ReadInvoiceAsync(document, options.LocalFile, ct) is { } invoice ? (invoice, false, false) : (StoredInvoice(document), true, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The file of document {Id} could not be read for its invoice data", document.Id);
            return (null, false, document.IsEInvoice);
        }
    }

    private async Task<InvoiceData?> ReadInvoiceAsync(Document document, string? localFile, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(document.RelativePath))
        {
            return null;
        }

        if (!document.IsStaged && document.StorageLocation is null)
        {
            document.StorageLocation = await _db.StorageLocations.Include(l => l.Connection).FirstOrDefaultAsync(l => l.Id == document.StorageLocationId, ct);
            if (document.StorageLocation is null)
            {
                return null;
            }
        }

        // An imported XRechnung: the XML next to the generated PDF is the source of truth.
        if (document.HasEInvoiceXml)
        {
            var xml = document.IsStaged
                ? await _storage.ReadStagedCompanionAsync(document.RelativePath, DocumentStorageService.XmlCompanion, ct)
                : await _storage.ReadCompanionAsync(document.StorageLocation!, document.RelativePath, DocumentStorageService.XmlCompanion, ct);
            if (xml is not null && _invoices.TryExtractFromXml(xml) is { } fromXml)
            {
                return fromXml;
            }
        }

        var extension = Path.GetExtension(document.OriginalFileName);
        if (localFile is not null)
        {
            return _invoices.TryExtract(localFile, extension);
        }

        using var local = await _storage.GetLocalCopyAsync(document, ct);
        return _invoices.TryExtract(local.FilePath, extension);
    }

    /// <summary>The data of an e-invoice as the document keeps it: its columns, and the seller from the summary line of the text.</summary>
    private static InvoiceData? StoredInvoice(Document document)
    {
        if (!document.IsEInvoice || (document.InvoiceNumber is null && document.BuyerName is null && document.GrossAmount is null))
        {
            return null;
        }

        string? seller = null;
        if (SummaryOf(document) is { } summary)
        {
            var rest = summary[SummaryStart.Length..];
            var end = rest.IndexOf(" · ", StringComparison.Ordinal);
            var first = end < 0 ? rest : rest[..end];
            seller = first.StartsWith("Rechnungsnummer ", StringComparison.Ordinal) || DateTime.TryParseExact(first, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                ? null : first.Trim();
        }

        // its date may have been missing and read from the text
        var issued = RecognitionNotes.Of(document)[RecognitionField.Date]?.Source == RecognitionSource.EInvoice ? document.DocumentDate : null;
        return new InvoiceData(seller, document.InvoiceNumber, issued, document.GrossAmount < 0 ? "CreditNote" : "Invoice", document.Currency)
        {
            NetAmount = document.NetAmount,
            TaxAmount = document.TaxAmount,
            GrossAmount = document.GrossAmount,
            DueDate = document.DueDate,
            SellerVatId = document.SellerVatId,
            SellerIban = document.SellerIban,
            BuyerName = document.BuyerName,
            BuyerReference = document.BuyerReference,
        };
    }

    // ----- what is known ----------------------------------------------------------------------------------

    private async Task LoadTagsAsync(Document document, CancellationToken ct)
    {
        var tags = _db.Entry(document).Collection(d => d.DocumentTags);
        if (_db.Entry(document).State != EntityState.Detached && !tags.IsLoaded)
        {
            await tags.LoadAsync(ct);
        }
    }

    private async Task<RecognitionInput> InputAsync(Document document, InvoiceData? invoice, CancellationToken ct) => new()
    {
        Text = TextOf(document),
        AddressBlock = document.AddressBlock,
        FileName = Path.GetFileNameWithoutExtension(document.OriginalFileName ?? string.Empty),
        Title = document.Title ?? string.Empty,
        Source = new DocumentSource(document.SourceFrom, document.SourceTo, document.SourceSubject, document.SourceDateUtc, document.SourcePath),
        Today = DateTime.UtcNow.Date,
        Invoice = invoice,
        Recipients = (await _db.Recipients.AsNoTracking().Where(r => r.UpdateState != UpdateState.Deleted).OrderBy(r => r.Id).ToListAsync(ct))
            .Select(RecipientProfile.From).ToList(),
        Correspondents = await _db.Correspondents.AsNoTracking().Where(c => c.UpdateState != UpdateState.Deleted).OrderBy(c => c.Id)
            .Select(c => new NamedCandidate(c.Id, c.Name, c.MatchPattern, c.Email, c.Phone, c.Address)).ToListAsync(ct),
        Types = await _db.DocumentTypes.AsNoTracking().Where(t => t.UpdateState != UpdateState.Deleted).OrderBy(t => t.Id)
            .Select(t => new NamedCandidate(t.Id, t.Name, t.MatchPattern, null, null, null)).ToListAsync(ct),
    };
}
