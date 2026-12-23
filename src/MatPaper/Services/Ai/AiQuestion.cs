using MatPaper.Data;
using MatPaper.Services.Recognition;

namespace MatPaper.Services.Ai;

/// <summary>What the archive knows, as far as it is needed for one document. <see cref="Projects"/> only holds those the document may go to.</summary>
public sealed record AiCatalog
{
    public IReadOnlyList<RecipientProfile> Recipients { get; init; } = [];

    /// <summary>All of them: only those that have to do with the text are offered to the model.</summary>
    public IReadOnlyList<NamedCandidate> Correspondents { get; init; } = [];
    public IReadOnlyList<NamedCandidate> Types { get; init; } = [];
    public IReadOnlyList<NamedCandidate> Tags { get; init; } = [];
    public IReadOnlyList<NamedCandidate> Projects { get; init; } = [];
}

/// <summary>
/// One question about one document: what is asked for, the text as it is sent, and the choices. The model sees a choice under a key that is made up for this
/// question (<c>r1</c>, <c>c3</c>: the kind and its place in the list), never a number of the database.
/// </summary>
public sealed class AiQuestion
{
    /// <summary>The fields asked for: those of <see cref="RecognitionField"/> and <see cref="DocumentAiAdvisor.TagsField"/>.</summary>
    public required IReadOnlySet<string> Wanted { get; init; }

    /// <summary>The text of the document, cleaned and cut. An answer has to be found in it.</summary>
    public required string Text { get; init; }

    public IReadOnlyList<RecipientProfile> Recipients { get; init; } = [];
    public IReadOnlyList<NamedCandidate> Correspondents { get; init; } = [];
    public IReadOnlyList<NamedCandidate> Types { get; init; } = [];
    public IReadOnlyList<NamedCandidate> Tags { get; init; } = [];
    public IReadOnlyList<NamedCandidate> Projects { get; init; } = [];

    /// <summary>The recipient the document has at the moment, also when it is asked for because the rules were unsure.</summary>
    public RecipientProfile? CurrentRecipient { get; init; }

    /// <summary>The name of the type the document has at the moment.</summary>
    public string? CurrentType { get; init; }

    /// <summary>The rules read an amount that is paid back (a credit note filed as an invoice for want of a type): the total keeps its minus.</summary>
    public bool GivesMoneyBack { get; init; }

    /// <summary>What a name is compared with that the model writes instead of choosing one: not sent.</summary>
    public required AiCatalog Catalog { get; init; }
}

/// <summary>What is left of an answer after every value was checked: only this gets near a document.</summary>
public sealed record AiFindings
{
    public RecipientReading? Recipient { get; init; }
    public CorrespondentReading? Correspondent { get; init; }
    public TypeReading? Type { get; init; }
    public DateReading? Date { get; init; }
    public TitleReading? Title { get; init; }
    public AmountReading? Amount { get; init; }
    public long? ProjectId { get; init; }
    public IReadOnlyList<long> TagIds { get; init; } = [];
}

/// <summary>A total: negative for a credit note.</summary>
public sealed record AmountReading(decimal Gross, string? Currency, RecognitionNote Note);
