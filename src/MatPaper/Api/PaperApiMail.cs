using MatPaper.Configuration;
using MatPaper.Data;
using MatPaper.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Api;

/// <summary>
/// Whether MatPaper sends mail (<c>GET /api/v1/mail</c>): <see cref="Via"/> is <c>matsmtp</c>, <c>matcloud</c> or <c>none</c>; <see cref="TaxAdvisor"/> is the
/// address a mail goes to when the client names none (System › App connections › Mails of MatPaper).
/// </summary>
public sealed record MailStatusAnswer(bool Available, string Via, string? TaxAdvisor);

/// <summary>
/// A document by mail (<c>POST /api/v1/documents/{id}/mail</c>): addresses separated by commas or semicolons; without <see cref="To"/> it goes to the tax advisor,
/// without <see cref="Subject"/> and <see cref="Text"/> MatPaper writes them as the page "Per Mail senden" does.
/// </summary>
public sealed record DocumentMailInput(string? To, string? Cc, string? Subject, string? Text);

/// <summary>Where the mail went and which way.</summary>
public sealed record DocumentMailAnswer(IReadOnlyList<string> To, IReadOnlyList<string> Cc, string Via);

/// <summary>
/// The mail of the API (MatDesign docs/CLOUD.md section 3): a client such as ThixPaper sends a document through MatPaper – its MatSMTP or its MatCloud
/// (<see cref="PaperMailService"/>) – with the file as it was added, the rules of the page "Per Mail senden" (<c>Pages/Documents/Mail</c>).
/// </summary>
public static class PaperApiMail
{
    public static string ViaOf(PaperMailWay way) => way switch
    {
        PaperMailWay.MatSmtp => "matsmtp",
        PaperMailWay.MatCloud => "matcloud",
        _ => "none",
    };

    public static void MapMailApi(this RouteGroupBuilder api)
    {
        api.MapGet("/mail", (PaperMailService mail, AppConfig config) =>
                new MailStatusAnswer(mail.Way != PaperMailWay.None, ViaOf(mail.Way), Blank(config.Mail?.TaxAdvisorEmail)))
            .WithSummary("Whether MatPaper sends mail (via: matsmtp, matcloud or none) and the tax advisor's address it uses when a mail names none.");

        api.MapPost("/documents/{id:long}/mail", async (long id, HttpRequest request, DocumentApiService documents, DocumentStorageService storage,
                PaperMailService mail, AppConfig config, AppDbContext db, CurrentUser user, IStringLocalizer<SharedResource> l, CancellationToken ct) =>
            {
                documents.RequireWrite();
                var input = await PaperApi.BodyAsync<DocumentMailInput>(request, l, ct);
                var document = await documents.FindForFileAsync(id, ct);

                var to = PaperMailAddresses.Split(string.IsNullOrWhiteSpace(input.To) ? config.Mail?.TaxAdvisorEmail : input.To);
                var cc = PaperMailAddresses.Split(input.Cc);
                if (to.Count == 0)
                {
                    throw new ApiException(StatusCodes.Status422UnprocessableEntity, "to", "No address: name one, or set the tax advisor's address in MatPaper.");
                }

                foreach (var address in to.Concat(cc).Where(a => !PaperMailAddresses.IsValid(a)))
                {
                    throw new ApiException(StatusCodes.Status400BadRequest, to.Contains(address) ? "to" : "cc", $"{address} is not a mail address.");
                }

                if (mail.Way == PaperMailWay.None)
                {
                    throw new ApiException(StatusCodes.Status503ServiceUnavailable, "mail", "MatPaper sends no mail: connect MatCloud (System › App connections).");
                }

                byte[] content;
                try
                {
                    await using var stream = await storage.OpenDocumentReadAsync(document, ct);
                    using var copy = new MemoryStream();
                    await stream.CopyToAsync(copy, ct);
                    content = copy.ToArray();
                }
                catch (FileNotFoundException)
                {
                    throw new ApiException(StatusCodes.Status404NotFound, "file", "The file of the document is missing in its storage location.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not ApiException)
                {
                    throw new ApiException(StatusCodes.Status502BadGateway, "file", "The storage location is not reachable.");
                }

                var name = user.DisplayName ?? user.Username ?? string.Empty;
                var subject = string.IsNullOrWhiteSpace(input.Subject) ? document.Title : input.Subject.Trim();
                var text = input.Text ?? $"{l["Hello,"]}\n\n{l["attached are the documents:"]}\n- {document.Title}\n\n{l["Kind regards"]}\n{name}";
                var replyTo = user.UserId is { } userId ? await db.Users.Where(u => u.Id == userId).Select(u => u.Email).FirstOrDefaultAsync(ct) : null;
                var attachment = new PaperMailAttachment(document.OriginalFileName, DocumentContentType.FromFileName(document.OriginalFileName), content);
                try
                {
                    await mail.SendAsync(new PaperMail(to, cc, subject, text, [attachment], replyTo), ct);
                }
                catch (PaperMailException ex)
                {
                    throw new ApiException(StatusCodes.Status502BadGateway, "mail", ex.Message);
                }

                return new DocumentMailAnswer(to, cc, ViaOf(mail.Way));
            })
            .AddOpenApiOperationTransformer(PaperApi.JsonBody<DocumentMailInput>)
            .Produces<DocumentMailAnswer>()
            .WithSummary("Send a document with its file by mail through MatPaper (MatSMTP, else MatCloud; a key that may write): to the tax advisor unless to is given; 422 without an address, 503 when MatPaper sends no mail, 502 when the mail did not go out.");
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
