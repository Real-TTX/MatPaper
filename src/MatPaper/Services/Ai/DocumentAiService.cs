using System.Text.Json;
using MatPaper.Configuration;
using MatPaper.Data;
using MatPaper.Services.Recognition;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services.Ai;

/// <summary>
/// Asks MatAi about the documents of <see cref="DocumentAiQueue"/>, one after the other, after the rules have done their work: what they left empty or were
/// unsure about in a document that waits in an inbox. Nobody waits for it and nothing depends on it: without an answer the document stays as the rules left it.
/// </summary>
public sealed class DocumentAiService(
    IServiceScopeFactory scopes,
    DocumentAiQueue queue,
    IAiGateway gateway,
    AppConfig config,
    ILogger<DocumentAiService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var documentId in queue.Reader.ReadAllAsync(stoppingToken))
            {
                await gateway.ResumedAsync(stoppingToken);

                var later = false;
                queue.Begin(documentId);
                try
                {
                    later = await HandleAsync(documentId, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "The suggestions of the AI for document {DocumentId} failed", documentId);
                }
                finally
                {
                    queue.End(documentId, later);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // MatPaper stops
        }
    }

    /// <summary>One document: asks when something is missing, checks the answer, writes what stands up. True when it should come again later.</summary>
    public async Task<bool> HandleAsync(long documentId, CancellationToken ct)
    {
        if (!gateway.IsAvailable || await PrepareAsync(documentId, ct) is not { } prepared)
        {
            return false;
        }

        var question = DocumentAiAdvisor.Ask(prepared.Document, prepared.Wanted, prepared.Catalog, config.Ai.TextLimit);
        var fingerprint = DocumentAiAdvisor.FingerprintOf(question);
        var answer = queue.AnswerTo(documentId, fingerprint);
        if (answer is null)
        {
            if (queue.IsDayFull)
            {
                return false;
            }

            var response = await gateway.AskAsync(RequestFor(question), ct);
            if (response.Failure == AiFailure.TooLong)
            {
                question = DocumentAiAdvisor.Ask(prepared.Document, prepared.Wanted, prepared.Catalog, config.Ai.TextLimit / 2);
                response = await gateway.AskAsync(RequestFor(question), ct);
            }

            // what the document cannot help comes again; a document the model can do nothing with does not
            var later = response.Failure is AiFailure.Paused or AiFailure.Unreachable or AiFailure.Timeout or AiFailure.RateLimited or AiFailure.Quota
                or AiFailure.KeyRefused or AiFailure.Forbidden or AiFailure.NotFound or AiFailure.NotConfigured;
            if (!later && response.Failure != AiFailure.Off)
            {
                queue.CountToday();
            }

            if (response.Json is not { } json)
            {
                return later;
            }

            answer = json;
            queue.Remember(documentId, fingerprint, json);
        }

        await WriteAsync(prepared.Document, question, DocumentAiAdvisor.Validate(answer.Value, question, DateTime.UtcNow), ct);
        return false;
    }

    private static AiRequest RequestFor(AiQuestion question) => new()
    {
        Messages = DocumentAiAdvisor.Messages(question, DocumentAiAdvisor.NewMarker()),
        Schema = DocumentAiAdvisor.Schema(),
        SchemaName = "document_facts",
    };

    /// <summary>The document as it is now, what is asked for and what the archive knows; null when there is nothing to ask.</summary>
    private async Task<(Document Document, IReadOnlySet<string> Wanted, AiCatalog Catalog)?> PrepareAsync(long documentId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var document = await db.Documents.AsNoTracking().Include(d => d.DocumentTags).Include(d => d.DocumentType).FirstOrDefaultAsync(d => d.Id == documentId, ct);
        if (document is null || !DocumentAiAdvisor.MayBeSent(document))
        {
            return null;
        }

        var recipients = await db.Recipients.AsNoTracking().Where(r => r.UpdateState != UpdateState.Deleted).OrderBy(r => r.Name).ThenBy(r => r.Id).ToListAsync(ct);
        var wanted = DocumentAiAdvisor.Wanted(document, recipients.Count > 0);
        if (wanted.Count == 0)
        {
            return null;
        }

        return (document, wanted, new AiCatalog
        {
            Recipients = recipients.Select(RecipientProfile.From).ToList(),
            Correspondents = await db.Correspondents.AsNoTracking().Where(c => c.UpdateState != UpdateState.Deleted).OrderBy(c => c.Id)
                .Select(c => new NamedCandidate(c.Id, c.Name, c.MatchPattern, c.Email, null, null)).ToListAsync(ct),
            Types = await db.DocumentTypes.AsNoTracking().Where(t => t.UpdateState != UpdateState.Deleted).OrderBy(t => t.Name).ThenBy(t => t.Id)
                .Select(t => new NamedCandidate(t.Id, t.Name, null, null, null, null)).ToListAsync(ct),
            Tags = wanted.Contains(DocumentAiAdvisor.TagsField) ? await TagsAsync(db, document, ct) : [],
            Projects = wanted.Contains(RecognitionField.Project) ? await ProjectsAsync(db, document, ct) : [],
        });
    }

    /// <summary>The tags whose name stands in the document, then the most used ones.</summary>
    private static async Task<IReadOnlyList<NamedCandidate>> TagsAsync(AppDbContext db, Document document, CancellationToken ct)
    {
        var tags = await db.Tags.AsNoTracking().Where(t => t.UpdateState != UpdateState.Deleted)
            .Select(t => new { t.Id, t.Name, Used = db.DocumentTags.Count(link => link.TagId == t.Id) }).ToListAsync(ct);
        return tags.OrderByDescending(t => document.OcrText!.Contains(t.Name, StringComparison.OrdinalIgnoreCase)).ThenByDescending(t => t.Used).ThenBy(t => t.Id)
            .Take(DocumentAiAdvisor.MaxTagsOffered).Select(t => new NamedCandidate(t.Id, t.Name)).ToList();
    }

    /// <summary>
    /// A project shows its documents to everybody it is shared with, and nobody has looked at the suggestion yet: so only projects that show the document to
    /// nobody new. Any for a document of everybody, else the owner's own that are shared with nobody.
    /// </summary>
    private static async Task<IReadOnlyList<NamedCandidate>> ProjectsAsync(AppDbContext db, Document document, CancellationToken ct)
        => await db.Projects.AsNoTracking()
            .Where(p => p.UpdateState != UpdateState.Deleted
                && (document.IsCommon || (document.OwnerId != null && p.OwnerId == document.OwnerId && !p.IsCommon && p.Shares.All(s => s.UpdateState == UpdateState.Deleted))))
            .OrderBy(p => p.Name).ThenBy(p => p.Id).Take(DocumentAiAdvisor.MaxProjects)
            .Select(p => new NamedCandidate(p.Id, p.Name, null, null, null, null)).ToListAsync(ct);

    /// <summary>
    /// The answer took seconds: the document is read again and held while it is written, and only what is still open gets a value. What a person did in the
    /// meantime stands.
    /// </summary>
    private async Task WriteAsync(Document asked, AiQuestion question, AiFindings findings, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var document = (await db.Documents.FromSql($"""SELECT * FROM "Document" WHERE "Id" = {asked.Id} FOR UPDATE""").ToListAsync(ct)).SingleOrDefault();
        if (document is null || !DocumentAiAdvisor.MayBeSent(document) || document.OcrText != asked.OcrText)
        {
            return;
        }

        await db.Entry(document).Collection(d => d.DocumentTags).LoadAsync(ct);
        await db.Entry(document).Reference(d => d.DocumentType).LoadAsync(ct);
        var open = DocumentAiAdvisor.Wanted(document, question.Catalog.Recipients.Count > 0).Where(question.Wanted.Contains).ToHashSet(StringComparer.Ordinal);
        var sameType = document.DocumentTypeId == asked.DocumentTypeId;

        var writer = new RecognitionWriter(document);
        if (open.Contains(RecognitionField.Recipient) && findings.Recipient is { } recipient && recipient.RecipientId != document.RecipientId)
        {
            writer.Recipient(recipient.RecipientId, recipient.Note);

            // The presets of the recipient before go with it. Those of the new one wait for a person: a guess must not hand on tags, a project or a location.
            await scope.ServiceProvider.GetRequiredService<RecipientPresets>().ApplyAsync(document, null, writer.Notes, null, ct);
        }

        if (open.Contains(RecognitionField.Correspondent) && findings.Correspondent is { } correspondent)
        {
            if (correspondent.CorrespondentId is { } id && id != document.CorrespondentId)
            {
                writer.Correspondent(id, correspondent.Note);
            }
            else if (correspondent.NewName is { } name && document.CorrespondentId is null && !CorrespondentSuggester.SameName(name, writer.Notes[RecognitionField.Correspondent]?.Value))
            {
                // Only the name, on the empty field: nobody is created for it.
                writer.Notes.Set(RecognitionField.Correspondent, correspondent.Note);
            }
        }

        if (open.Contains(RecognitionField.Type) && findings.Type is { } type && type.TypeId != document.DocumentTypeId)
        {
            writer.Type(type.TypeId, type.Note);
        }

        if (open.Contains(RecognitionField.Date) && findings.Date is { } date && date.Date != document.DocumentDate?.Date)
        {
            writer.Date(date.Date, date.Note);
        }

        // whether a total belongs to the document, and its sign, was told from the type it had
        if (sameType && open.Contains(RecognitionField.Amount) && findings.Amount is { } amount && amount.Gross != document.GrossAmount)
        {
            writer.Amounts(amount.Gross, net: null, tax: null, amount.Currency, amount.Note);
        }

        if (open.Contains(RecognitionField.Title) && findings.Title is { } title)
        {
            writer.Title(title.Title, title.Note);
        }

        var note = new RecognitionNote { Source = RecognitionSource.Ai, Kind = ReasonKind.Ai, Unsure = true };
        if (open.Contains(RecognitionField.Project) && findings.ProjectId is { } projectId && projectId != document.ProjectId)
        {
            writer.Project(projectId, note);
        }

        if (open.Contains(DocumentAiAdvisor.TagsField))
        {
            var now = DateTime.UtcNow;
            foreach (var tagId in findings.TagIds.Where(id => document.DocumentTags.All(t => t.TagId != id) && !writer.Notes.IsTagRefused(id, isOnDocument: false)))
            {
                document.DocumentTags.Add(new DocumentTag { DocumentId = document.Id, TagId = tagId, CreateDate = now, UpdateDate = now });
                writer.Notes.Set(RecognitionField.Tag(tagId), note);
            }
        }

        writer.Finish();
        if (!db.ChangeTracker.HasChanges())
        {
            return;
        }

        document.UpdateDate = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        logger.LogInformation("The AI suggested {Fields} for document {DocumentId}", string.Join(", ", writer.Notes.All.Where(n => n.Value.Source == RecognitionSource.Ai).Select(n => n.Key)), document.Id);
    }
}
