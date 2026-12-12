using MatPaper.Configuration;
using MatPaper.Services;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.System.AppConnections;

/// <summary>
/// The connections of MatPaper to other apps (the Mat app model, MatDesign docs/APP-MODEL.md): the Connections area of every Mat app (<c>&lt;mat-connections /&gt;</c>
/// of MatPlatform: what MatPaper uses, how each was set, what it adds to a home screen), and MatCloud (MatDesign docs/CLOUD.md section 4, MatPlatform's
/// <see cref="MatCloudConnection"/>): connect with a code that an account confirms in MatCloud, its backups, Trennen; and the mails of MatPaper (the tax advisor's
/// address, the sender name). Administrators only (the folder <c>/System</c>, and <c>MatPlatformOptions.ConnectionsAccess</c> for the forms of the area). Not to be
/// mixed up with <c>/System/Connections</c>: MatPaper's own connections to shares, mailboxes and cloud drives.
/// </summary>
public class IndexModel(MatCloudConnection cloud, PaperMailService mail, AppConfig config, IStringLocalizer<SharedResource> l, ILogger<IndexModel> logger) : PageModel
{
    [BindProperty]
    public string? Server { get; set; }

    [BindProperty]
    public MailInput Mail { get; set; } = new();

    public sealed class MailInput
    {
        public string? TaxAdvisorEmail { get; set; }

        public string? SenderName { get; set; }

        public string? ReplyTo { get; set; }
    }

    public MatCloudStatus Status { get; private set; } = new(MatCloudState.NotConnected);

    public MatCloudMailStatus? CloudMail { get; private set; }

    public MatCloudBackupList? Backups { get; private set; }

    public string? Problem { get; private set; }

    public PaperMailWay Way => mail.Way;

    public async Task OnGetAsync(CancellationToken ct)
    {
        var m = config.Mail ?? new MailConfig();
        Mail = new MailInput { TaxAdvisorEmail = m.TaxAdvisorEmail, SenderName = m.SenderName, ReplyTo = m.ReplyTo };
        await LoadAsync(ct);
    }

    public async Task<IActionResult> OnPostConnectAsync(CancellationToken ct)
    {
        if (MatCloudConnection.NormalizeServer(Server) is null)
        {
            ModelState.AddModelError(nameof(Server), l["Enter the address of the MatCloud, e.g. https://matcloud.info."]);
            await LoadAsync(ct);
            return Page();
        }

        try
        {
            await cloud.ConnectAsync(Server!, ct: ct);
        }
        catch (MatCloudException ex)
        {
            ModelState.AddModelError(nameof(Server), ex.Message);
            await LoadAsync(ct);
            return Page();
        }

        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostPollAsync(CancellationToken ct)
    {
        await cloud.PollAsync(ct);
        return RedirectToPage();
    }

    public IActionResult OnPostCancel()
    {
        cloud.CancelConnect();
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDisconnectAsync(CancellationToken ct)
    {
        await cloud.DisconnectAsync(ct);
        this.Notify(l["MatPaper is no longer connected with MatCloud."]);
        return RedirectToPage();
    }

    /// <summary>Downloads a backup of MatCloud (to restore it by hand: the archive holds the dump of the database and the files).</summary>
    public async Task<IActionResult> OnGetBackupAsync(string id, CancellationToken ct)
    {
        var item = (await cloud.ListBackupsAsync(ct)).Items.FirstOrDefault(b => b.Id == id);
        if (item is null)
        {
            return NotFound();
        }

        var temp = new FileStream(Path.Combine(Path.GetTempPath(), "mp-cloud-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        try
        {
            await cloud.DownloadBackupAsync(id, temp, ct);
        }
        catch
        {
            await temp.DisposeAsync();
            throw;
        }

        temp.Position = 0;
        return File(temp, "application/gzip", item.Name);
    }

    public async Task<IActionResult> OnPostMailAsync(CancellationToken ct)
    {
        string? Clean(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        foreach (var (key, value) in new[] { (nameof(MailInput.TaxAdvisorEmail), Mail.TaxAdvisorEmail), (nameof(MailInput.ReplyTo), Mail.ReplyTo) })
        {
            if (Clean(value) is { } address && !PaperMailAddresses.IsValid(address))
            {
                ModelState.AddModelError("Mail." + key, l["This is not a mail address."]);
            }
        }

        if (!ModelState.IsValid)
        {
            await LoadAsync(ct);
            return Page();
        }

        var updated = AppConfigLoader.Load(AppInfo.DataDir);
        updated.Mail = new MailConfig { TaxAdvisorEmail = Clean(Mail.TaxAdvisorEmail), SenderName = Clean(Mail.SenderName), ReplyTo = Clean(Mail.ReplyTo) };
        AppConfigLoader.Save(AppInfo.DataDir, updated);
        config.Mail = updated.Mail;
        this.Notify(l["Saved."]);
        return RedirectToPage();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Status = await cloud.GetStatusAsync(ct);
        Server ??= Status.Server?.TrimEnd('/') ?? MatCloudOptions.DefaultServer;
        if (!Status.IsConnected)
        {
            return;
        }

        try
        {
            CloudMail = await cloud.GetMailStatusAsync(ct);
            Backups = await cloud.ListBackupsAsync(ct);
        }
        catch (MatCloudException ex)
        {
            logger.LogInformation("MatCloud could not be asked: {Message}", ex.Message);
            Problem = ex.Message;
            Status = await cloud.GetStatusAsync(ct);
        }
    }
}
