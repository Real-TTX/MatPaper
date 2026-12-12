using MatPaper.Configuration;
using MatPaper.Data;
using MatPaper.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.Documents;

/// <summary>
/// "Per Mail senden": one or more documents (<c>?t=&lt;token&gt;</c>, repeated) with their files as attachments, to the tax advisor by default
/// (System › App connections › Mails of MatPaper), through MatSMTP or MatCloud (<see cref="PaperMailService"/>). Only documents the person may see.
/// </summary>
public class MailModel(AppDbContext db, DocumentStorageService storage, CurrentUser currentUser, PaperMailService mail, AppConfig config,
    IStringLocalizer<SharedResource> l, ILogger<MailModel> logger) : PageModel
{
    [BindProperty(SupportsGet = true, Name = "t")]
    public List<Guid> Tokens { get; set; } = [];

    [BindProperty]
    public string? To { get; set; }

    [BindProperty]
    public string? Cc { get; set; }

    [BindProperty]
    public string? Subject { get; set; }

    [BindProperty]
    public string? Text { get; set; }

    public IReadOnlyList<Document> Documents { get; private set; } = [];

    public PaperMailWay Way => mail.Way;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        if (Documents.Count == 0)
        {
            return NotFound();
        }

        To = config.Mail?.TaxAdvisorEmail;
        Subject = Documents.Count == 1 ? Documents[0].Title : l["{0} documents", Documents.Count].Value;
        Text = $"{l["Hello,"]}\n\n{l["attached are the documents:"]}\n{string.Join("\n", Documents.Select(d => "- " + d.Title))}\n\n{l["Kind regards"]}\n{currentUser.DisplayName}";
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        if (Documents.Count == 0)
        {
            return NotFound();
        }

        var to = PaperMailAddresses.Split(To);
        var cc = PaperMailAddresses.Split(Cc);
        if (to.Count == 0)
        {
            ModelState.AddModelError(nameof(To), l["Enter at least one address."]);
        }

        foreach (var address in to.Concat(cc).Where(a => !PaperMailAddresses.IsValid(a)))
        {
            ModelState.AddModelError(to.Contains(address) ? nameof(To) : nameof(Cc), l["{0} is not a mail address.", address]);
        }

        if (string.IsNullOrWhiteSpace(Subject))
        {
            ModelState.AddModelError(nameof(Subject), l["The subject is missing."]);
        }

        if (Way == PaperMailWay.None)
        {
            ModelState.AddModelError(string.Empty, l["No mail goes out: connect MatCloud."]);
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var attachments = new List<PaperMailAttachment>();
        try
        {
            foreach (var document in Documents)
            {
                await using var stream = await storage.OpenDocumentReadAsync(document, ct);
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy, ct);
                attachments.Add(new PaperMailAttachment(document.OriginalFileName, DocumentContentType.FromFileName(document.OriginalFileName), copy.ToArray()));
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or IOException)
        {
            logger.LogWarning(ex, "A file of a mail could not be read.");
            ModelState.AddModelError(string.Empty, l["A file could not be read: {0}", ex.Message]);
            return Page();
        }

        var replyTo = currentUser.UserId is { } id ? await db.Users.Where(u => u.Id == id).Select(u => u.Email).FirstOrDefaultAsync(ct) : null;
        try
        {
            await mail.SendAsync(new PaperMail(to, cc, Subject!.Trim(), Text ?? string.Empty, attachments, replyTo), ct);
        }
        catch (PaperMailException ex)
        {
            ModelState.AddModelError(string.Empty, ex.Message);
            return Page();
        }

        logger.LogInformation("{Count} document(s) sent by mail to {Recipients} through {Way}.", Documents.Count, string.Join(", ", to), Way);
        this.Notify(l["Sent to {0}.", string.Join(", ", to)]);
        return Documents.Count == 1 ? Redirect($"/Documents/Edit?id={Documents[0].Id}") : Redirect("/Documents");
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var tokens = Tokens.Distinct().Take(50).ToList();
        Documents = await db.Documents.AsNoTracking()
            .Include(d => d.StorageLocation).ThenInclude(s => s!.Connection)
            .AccessibleTo(currentUser)
            .Where(d => tokens.Contains(d.Token) && d.UpdateState != UpdateState.Deleted)
            .OrderBy(d => d.Title)
            .ToListAsync(ct);
    }
}
