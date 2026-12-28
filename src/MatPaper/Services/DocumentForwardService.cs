using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MatPaper.Data;
using Microsoft.EntityFrameworkCore;

namespace MatPaper.Services;

/// <summary>A delivery that did not work. <see cref="IsFinal"/>: trying again would not help (the file is too large).</summary>
public sealed class ForwardException(string message, bool isFinal = false, Exception? inner = null) : Exception(message, inner)
{
    public bool IsFinal { get; } = isFinal;
}

/// <summary>
/// The forwarding rules: every document that is filed (confirmed in the inbox, or filed by an import rule) and matches the filters of a rule goes out once, by
/// mail or to a webhook. The scheduler asks <see cref="DueRulesAsync"/> every minute and runs the rules that have something to do. A rule only takes what was
/// filed since it is active (<see cref="DocumentExportSettings.ActiveFrom"/>); older documents only go when somebody asks for it (<see cref="QueueExistingAsync"/>).
/// </summary>
public sealed class DocumentForwardService(
    AppDbContext db,
    DocumentStorageService storage,
    DocumentExporter exporter,
    PaperMailService mail,
    SecretProtector secrets,
    IHttpClientFactory http,
    ILogger<DocumentForwardService> logger)
{
    public const string HttpClientName = "MatPaper.Webhook";
    public const long MaxWebhookBytes = 100L * 1024 * 1024;

    /// <summary>The pause after each failed attempt; when the list is through, the document has failed.</summary>
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(12), TimeSpan.FromHours(24)];
    private const int FailuresInARow = 3;
    private const int MaxErrorLength = 500;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // ---------------------------------------------------------------- which documents

    /// <summary>The filters of a rule; all of them combine.</summary>
    public static IQueryable<Document> Matching(IQueryable<Document> query, DocumentExportSettings s)
    {
        if (s.TagIds.Count > 0) { var tags = s.TagIds; query = query.Where(d => d.DocumentTags.Any(t => tags.Contains(t.TagId))); }
        if (s.RecipientId is long rid) { query = query.Where(d => d.RecipientId == rid); }
        if (s.CorrespondentId is long cid) { query = query.Where(d => d.CorrespondentId == cid); }
        if (s.DocumentTypeId is long tid) { query = query.Where(d => d.DocumentTypeId == tid); }
        if (s.ProjectId is long pid) { query = query.Where(d => d.ProjectId == pid); }
        if (s.OwnerUserId is long oid) { query = query.Where(d => d.OwnerId == oid); }
        if (s.SourceLocationId is long lid) { query = query.Where(d => d.StorageLocationId == lid); }
        var folder = (s.SourceFolder ?? string.Empty).Trim().Trim('/', '\\').Replace('\\', '/');
        if (folder.Length > 0) { var prefix = folder + "/"; query = query.Where(d => d.RelativePath.StartsWith(prefix)); }
        return query;
    }

    private IQueryable<Document> Filed(DocumentExportSettings s)
        => Matching(db.Documents.AsNoTracking().Where(d => d.UpdateState != UpdateState.Deleted && !d.IsStaged && d.RelativePath != ""
            && d.ReviewState == ReviewState.Reviewed), s);

    /// <summary>Filed since the rule is active, read (its type and correspondent may come from the text) and not taken up yet.</summary>
    private IQueryable<Document> New(long ruleId, DocumentExportSettings s)
    {
        var from = s.ActiveFrom ?? DateTime.MaxValue;
        return Filed(s).Where(d => d.FiledAt != null && d.FiledAt >= from && d.OcrState != OcrState.Pending
            && !db.DocumentForwards.Any(f => f.ExportTaskId == ruleId && f.DocumentId == d.Id));
    }

    private IQueryable<Document> Existing(long ruleId, DocumentExportSettings s)
        => Filed(s).Where(d => !db.DocumentForwards.Any(f => f.ExportTaskId == ruleId && f.DocumentId == d.Id));

    /// <summary>The enabled rules that have something to send now.</summary>
    public async Task<IReadOnlyList<long>> DueRulesAsync(DateTime now, CancellationToken ct)
    {
        var rules = await db.ExportTasks.AsNoTracking()
            .Where(t => t.IsEnabled && t.UpdateState != UpdateState.Deleted && (t.Type == ExportTaskType.Mail || t.Type == ExportTaskType.Webhook))
            .OrderBy(t => t.Id)
            .ToListAsync(ct);
        var due = new List<long>();
        foreach (var rule in rules)
        {
            var isDue = await db.DocumentForwards.AnyAsync(f => f.ExportTaskId == rule.Id
                    && (f.State == DocumentForwardState.Sending || (f.State == DocumentForwardState.Waiting && f.NextAttemptAt <= now)), ct)
                || await New(rule.Id, TaskSettingsJson.Read<DocumentExportSettings>(rule.SettingsJson)).AnyAsync(ct);
            if (isDue)
            {
                due.Add(rule.Id);
            }
        }

        return due;
    }

    /// <summary>How many documents of the archive match the rule and were never taken up by it.</summary>
    public Task<int> CountExistingAsync(ExportTask rule, CancellationToken ct)
        => Existing(rule.Id, TaskSettingsJson.Read<DocumentExportSettings>(rule.SettingsJson)).CountAsync(ct);

    /// <summary>Takes the documents up that are in the archive already; the next run sends them. Returns how many.</summary>
    public async Task<int> QueueExistingAsync(ExportTask rule, long? actingUserId, CancellationToken ct)
        => await TakeUpAsync(rule, Existing(rule.Id, TaskSettingsJson.Read<DocumentExportSettings>(rule.SettingsJson)), actingUserId, ct);

    private async Task<int> TakeUpAsync(ExportTask rule, IQueryable<Document> documents, long? actingUserId, CancellationToken ct)
    {
        var ids = await documents.OrderBy(d => d.FiledAt).ThenBy(d => d.Id).Select(d => d.Id).ToListAsync(ct);
        var now = DateTime.UtcNow;
        db.DocumentForwards.AddRange(ids.Select(id => new DocumentForward
        {
            ExportTaskId = rule.Id, DocumentId = id, DeliveryId = Guid.NewGuid(), State = DocumentForwardState.Waiting, NextAttemptAt = now,
            CreateDate = now, UpdateDate = now, CreateUserId = actingUserId, UpdateUserId = actingUserId,
        }));
        await db.SaveChangesAsync(ct);
        return ids.Count;
    }

    // ---------------------------------------------------------------- a run

    /// <summary>
    /// Sends what is due. <paramref name="retryAll"/> (a person pressed "Run now"): also what waits for its next attempt and what had failed for good.
    /// Only the scheduler's single consumer calls this, so a rule never runs twice at the same time.
    /// </summary>
    public async Task<RunReport> RunAsync(ExportTask rule, bool retryAll, CancellationToken ct)
    {
        var s = TaskSettingsJson.Read<DocumentExportSettings>(rule.SettingsJson);
        await SettleInterruptedAsync(rule, ct);
        await TakeUpAsync(rule, New(rule.Id, s), null, ct);

        var now = DateTime.UtcNow;
        var rows = await db.DocumentForwards
            .Where(f => f.ExportTaskId == rule.Id
                && ((f.State == DocumentForwardState.Waiting && (retryAll || f.NextAttemptAt <= now)) || (retryAll && f.State == DocumentForwardState.Failed)))
            .OrderBy(f => f.Id)
            .ToListAsync(ct);
        if (rows.Count == 0)
        {
            return new RunReport(true, 0, "Nothing to send.");
        }

        if (rule.Type == ExportTaskType.Mail && mail.Way == PaperMailWay.None)
        {
            await PostponeAsync(rows, now.AddHours(1), ct);
            return new RunReport(false, 0, $"{rows.Count} document(s) wait: MatPaper sends no mail, connect MatCloud (System › App connections).");
        }

        int sent = 0, failed = 0, dropped = 0, inARow = 0;
        var log = new StringBuilder();
        for (var i = 0; i < rows.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var row = rows[i];
            var document = await Filed(s)
                .Include(d => d.StorageLocation).ThenInclude(l => l!.Connection)
                .Include(d => d.Correspondent).Include(d => d.Recipient).Include(d => d.DocumentType).Include(d => d.Project)
                .Include(d => d.DocumentTags).ThenInclude(t => t.Tag)
                .FirstOrDefaultAsync(d => d.Id == row.DocumentId, ct);
            if (document is null)
            {
                // Deleted, back in the inbox or no longer what the rule asks for.
                db.DocumentForwards.Remove(row);
                await db.SaveChangesAsync(ct);
                dropped++;
                continue;
            }

            if (document.OcrState == OcrState.Pending)
            {
                await PostponeAsync([row], DateTime.UtcNow.AddMinutes(5), ct);
                continue;
            }

            if (row.State == DocumentForwardState.Failed)
            {
                row.Attempts = 0;
            }

            try
            {
                // Noted before it goes out: a crash in between must not send it a second time unnoticed.
                row.State = DocumentForwardState.Sending;
                row.Attempts++;
                row.UpdateDate = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);

                row.Target = rule.Type == ExportTaskType.Mail
                    ? await SendMailAsync(s, document, ct)
                    : await SendWebhookAsync(rule, s, document, row, ct);
                row.State = DocumentForwardState.Sent;
                row.SentAt = row.UpdateDate = DateTime.UtcNow;
                row.Error = null;
                await db.SaveChangesAsync(CancellationToken.None);
                sent++;
                inARow = 0;
                log.AppendLine($"{document.Title}: sent to {row.Target}");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                var isFinal = ex is ForwardException { IsFinal: true } || row.Attempts > Pauses.Length;
                row.State = isFinal ? DocumentForwardState.Failed : DocumentForwardState.Waiting;
                row.Error = ex.Message.Length > MaxErrorLength ? ex.Message[..MaxErrorLength] : ex.Message;
                row.UpdateDate = DateTime.UtcNow;
                row.NextAttemptAt = isFinal ? row.UpdateDate : row.UpdateDate + Pauses[row.Attempts - 1];
                await db.SaveChangesAsync(CancellationToken.None);
                failed++;
                log.AppendLine($"{document.Title}: {row.Error} ({(isFinal ? "given up" : "next attempt " + row.NextAttemptAt.ToString("yyyy-MM-dd HH:mm") + " UTC")})");
                logger.LogWarning("Rule {RuleId} could not forward document {DocumentId} (attempt {Attempt}): {Error}", rule.Id, row.DocumentId, row.Attempts, row.Error);

                if (ex is ForwardException { IsFinal: true })
                {
                    continue;
                }

                if (++inARow >= FailuresInARow && i + 1 < rows.Count)
                {
                    // The other side is down: the rest waits and loses no attempt.
                    var rest = rows.Skip(i + 1).Where(r => r.State == DocumentForwardState.Waiting).ToList();
                    await PostponeAsync(rest, DateTime.UtcNow.AddMinutes(15), CancellationToken.None);
                    log.AppendLine($"{FailuresInARow} failures in a row: {rest.Count} more document(s) wait for 15 minutes.");
                    break;
                }
            }
        }

        var head = $"{sent} document(s) sent" + (failed > 0 ? $", {failed} failed" : "") + (dropped > 0 ? $", {dropped} no longer match" : "") + ".";
        return new RunReport(failed == 0, sent, head + "\n" + log.ToString().TrimEnd());
    }

    /// <summary>A delivery the app was stopped in. A webhook is repeated (same delivery id); a mail may have gone out, so a person decides.</summary>
    private async Task SettleInterruptedAsync(ExportTask rule, CancellationToken ct)
    {
        var rows = await db.DocumentForwards.Where(f => f.ExportTaskId == rule.Id && f.State == DocumentForwardState.Sending).ToListAsync(ct);
        foreach (var row in rows)
        {
            row.State = rule.Type == ExportTaskType.Webhook ? DocumentForwardState.Waiting : DocumentForwardState.Failed;
            row.Error = "Interrupted while sending: it may have arrived.";
            row.NextAttemptAt = row.UpdateDate = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task PostponeAsync(IEnumerable<DocumentForward> rows, DateTime until, CancellationToken ct)
    {
        foreach (var row in rows)
        {
            row.NextAttemptAt = until;
        }

        await db.SaveChangesAsync(ct);
    }

    // ---------------------------------------------------------------- the two ways out

    private async Task<string> SendMailAsync(DocumentExportSettings s, Document document, CancellationToken ct)
    {
        var (file, xml) = await ReadAsync(document, PaperMailService.MaxAttachmentBytes, ct);
        var attachments = new List<PaperMailAttachment> { new(document.OriginalFileName, DocumentContentType.FromFileName(document.OriginalFileName), file) };
        if (xml is not null)
        {
            attachments.Add(new PaperMailAttachment(XmlName(document), "application/xml", xml));
        }

        var to = PaperMailAddresses.Split(s.MailTo);
        var subject = Fill(string.IsNullOrWhiteSpace(s.MailSubject) ? DocumentExportSettings.DefaultMailSubject : s.MailSubject, document).ReplaceLineEndings(" ").Trim();
        var text = Fill(string.IsNullOrWhiteSpace(s.MailText) ? DocumentExportSettings.DefaultMailSubject : s.MailText, document);
        await mail.SendAsync(new PaperMail(to, [], subject.Length == 0 ? document.Title : subject, text, attachments, null), ct);
        return string.Join(", ", to);
    }

    private async Task<string> SendWebhookAsync(ExportTask rule, DocumentExportSettings s, Document document, DocumentForward row, CancellationToken ct)
    {
        if (!Uri.TryCreate(s.WebhookUrl, UriKind.Absolute, out var url))
        {
            throw new ForwardException("The webhook has no address.");
        }

        var facts = JsonSerializer.Serialize(Payload(rule, document, row), Json);
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        if (s.WebhookWithFile)
        {
            var (file, xml) = await ReadAsync(document, MaxWebhookBytes, ct);
            var form = new MultipartFormDataContent { { new StringContent(facts, Encoding.UTF8, "application/json"), "\"document\"" } };
            Attach(form, "file", document.OriginalFileName, DocumentContentType.FromFileName(document.OriginalFileName), file);
            if (xml is not null)
            {
                Attach(form, "xml", XmlName(document), "application/xml", xml);
            }

            request.Content = form;
        }
        else
        {
            request.Content = new StringContent(facts, Encoding.UTF8, "application/json");
        }

        request.Headers.Add("X-MatPaper-Event", "document.filed");
        request.Headers.Add("X-MatPaper-Delivery", row.DeliveryId.ToString());
        var token = secrets.Unprotect(s.ProtectedWebhookToken ?? string.Empty);
        if (token.Length > 0)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        }
        else if (!string.IsNullOrEmpty(s.ProtectedWebhookToken))
        {
            throw new ForwardException("The token of the webhook can no longer be read: enter it again.");
        }

        try
        {
            using var response = await http.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new ForwardException($"{url.Host} answered {(int)response.StatusCode} {response.StatusCode}."
                    + (response.StatusCode == HttpStatusCode.RequestEntityTooLarge ? " The file is too large for it." : string.Empty));
            }
        }
        catch (HttpRequestException ex)
        {
            throw new ForwardException($"{url.Host} cannot be reached: {ex.Message}", inner: ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ForwardException($"{url.Host} took too long to answer.", inner: ex);
        }

        return url.Host;
    }

    private static void Attach(MultipartFormDataContent form, string name, string fileName, string type, byte[] bytes)
    {
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = MediaTypeHeaderValue.TryParse(type, out var known) ? known : new MediaTypeHeaderValue("application/octet-stream");
        // Quoted, and a plain name for receivers that do not know filename*: not every parser takes what .NET writes by itself.
        part.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = $"\"{name}\"",
            FileName = "\"" + new string([.. fileName.Select(c => c is < ' ' or > '~' or '"' or '\\' ? '_' : c)]) + "\"",
            FileNameStar = fileName,
        };
        form.Add(part);
    }

    private static object Payload(ExportTask rule, Document d, DocumentForward row)
    {
        static object? Ref(long? id, string? name) => id is long value ? new { id = value, name } : null;
        return new
        {
            @event = "document.filed",
            deliveryId = row.DeliveryId,
            rule = new { id = rule.Id, name = rule.Name },
            document = new
            {
                id = d.Id,
                title = d.Title,
                date = d.DocumentDate?.ToString("yyyy-MM-dd"),
                filedAt = d.FiledAt,
                correspondent = Ref(d.CorrespondentId, d.Correspondent?.Name),
                recipient = Ref(d.RecipientId, d.Recipient?.Name),
                documentType = Ref(d.DocumentTypeId, d.DocumentType?.Name),
                project = Ref(d.ProjectId, d.Project?.Name),
                tags = d.DocumentTags.Where(t => t.Tag is not null).Select(t => t.Tag!.Name).Order().ToList(),
                archiveNumber = d.GetArchiveNumber() is { } number ? new { prefix = number.Prefix, number = number.Number } : null,
                fileName = d.OriginalFileName,
                fileSize = d.FileSize,
                invoice = d.GrossAmount is null && d.InvoiceNumber is null ? null : new
                {
                    number = d.InvoiceNumber,
                    net = d.NetAmount,
                    tax = d.TaxAmount,
                    gross = d.GrossAmount,
                    currency = d.Currency,
                    dueDate = d.DueDate?.ToString("yyyy-MM-dd"),
                    isEInvoice = d.IsEInvoice,
                },
            },
        };
    }

    private async Task<(byte[] File, byte[]? Xml)> ReadAsync(Document document, long limit, CancellationToken ct)
    {
        var tooLarge = $"The file is larger than {limit / 1024 / 1024} MB.";
        if (document.FileSize > limit)
        {
            throw new ForwardException(tooLarge, isFinal: true);
        }

        using var copy = new MemoryStream();
        try
        {
            await using var stream = await storage.OpenDocumentReadAsync(document, ct);
            await stream.CopyToAsync(copy, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ForwardException("The file could not be read: " + ex.Message, inner: ex);
        }

        byte[]? xml = null;
        if (document.HasEInvoiceXml)
        {
            // For the bookkeeping the XML is the invoice: without it nothing goes out.
            xml = await exporter.ReadXmlAsync(document, ct) ?? throw new ForwardException("The XML of the e-invoice could not be read.");
        }

        return copy.Length + (xml?.Length ?? 0) > limit ? throw new ForwardException(tooLarge, isFinal: true) : (copy.ToArray(), xml);
    }

    private static string XmlName(Document document) => Path.GetFileNameWithoutExtension(document.OriginalFileName) + ".xml";

    /// <summary>The placeholders of a mail, in one pass: a title that looks like a placeholder stays a title.</summary>
    public static string Fill(string template, Document d)
    {
        var date = d.DocumentDate ?? d.FileModifiedUtc ?? d.CreateDate;
        return System.Text.RegularExpressions.Regex.Replace(template, @"\{(\w+)\}", match => match.Groups[1].Value.ToLowerInvariant() switch
        {
            "title" => d.Title,
            "date" => date.ToString("yyyy-MM-dd"),
            "year" => date.ToString("yyyy"),
            "month" => date.ToString("MM"),
            "correspondent" => d.Correspondent?.Name ?? string.Empty,
            "recipient" => d.Recipient?.Name ?? string.Empty,
            "documenttype" => d.DocumentType?.Name ?? string.Empty,
            "invoicenumber" => d.InvoiceNumber ?? string.Empty,
            "id" => d.Id.ToString(),
            _ => match.Value,
        });
    }
}
