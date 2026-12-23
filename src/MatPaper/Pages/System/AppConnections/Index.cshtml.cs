using MatPaper.Configuration;
using MatPaper.Services;
using MatPaper.Services.Ai;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.System.AppConnections;

/// <summary>
/// The connections of MatPaper to other apps (the Mat app model, MatDesign docs/APP-MODEL.md): the Connections area of every Mat app (<c>&lt;mat-connections /&gt;</c>
/// of MatPlatform: what MatPaper uses, how each was set, what it adds to a home screen), and MatCloud (MatDesign docs/CLOUD.md section 4, MatPlatform's
/// <see cref="MatCloudConnection"/>): connect with a code that an account confirms in MatCloud, its backups, Trennen; and the mails of MatPaper (the tax advisor's
/// address, the sender name); and MatAi (<see cref="IAiGateway"/>), which is off until somebody switches it on here, also when its variables are set. Administrators only (the folder <c>/System</c>, and <c>MatPlatformOptions.ConnectionsAccess</c> for the forms of the area). Not to be
/// mixed up with <c>/System/Connections</c>: MatPaper's own connections to shares, mailboxes and cloud drives.
/// </summary>
public class IndexModel(
    MatCloudConnection cloud,
    PaperMailService mail,
    AppConfig config,
    IAiGateway gateway,
    AiKeyStore aiKeys,
    DocumentAiQueue aiQueue,
    IStringLocalizer<SharedResource> l,
    ILogger<IndexModel> logger) : PageModel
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

    [BindProperty]
    public AiInput Ai { get; set; } = new();

    public sealed class AiInput
    {
        public bool Enabled { get; set; }

        public string? Url { get; set; }

        /// <summary>Only ever comes in: the page says that there is one, never which.</summary>
        public string? Key { get; set; }

        public string? Model { get; set; }
    }

    public AiConnection AiConnection => gateway.Connection;

    public AiGatewayStatus AiStatus => gateway.Status;

    /// <summary>Switched on without its key: after a backup was restored, which holds none.</summary>
    public bool AiKeyIsMissing => config.Ai.Enabled && !gateway.Connection.IsComplete;

    /// <summary>The models to choose from, with the current one; empty when the server has not been asked, then the name is typed.</summary>
    public IReadOnlyList<SelectListItem> AiModels => gateway.Models is { Count: > 0 } models
        ? models.Append(AiConfig.DefaultModel).Append(config.Ai.Model ?? AiConfig.DefaultModel).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase)
            .Select(name => new SelectListItem(name, name)).ToList()
        : [];

    public int AiAskedToday => aiQueue.AskedToday;

    public int AiDailyDocuments => config.Ai.DailyDocuments;

    public int AiTextLimit => config.Ai.TextLimit;

    public MatCloudStatus Status { get; private set; } = new(MatCloudState.NotConnected);

    public MatCloudMailStatus? CloudMail { get; private set; }

    public MatCloudBackupList? Backups { get; private set; }

    public string? Problem { get; private set; }

    public PaperMailWay Way => mail.Way;

    public async Task OnGetAsync(CancellationToken ct)
    {
        FillMail();
        FillAi();
        await LoadAsync(ct);
    }

    public async Task<IActionResult> OnPostConnectAsync(CancellationToken ct)
    {
        FillMail();
        FillAi();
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
            FillAi();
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

    public async Task<IActionResult> OnPostAiAsync(CancellationToken ct)
    {
        if (!SaveAi())
        {
            FillMail();
            await LoadAsync(ct);
            return Page();
        }

        this.Notify(l["Saved."]);
        return RedirectToPage(null, null, null, "matai");
    }

    /// <summary>Saves and tries what was saved: the key cannot be tried from the page, for the page does not know it. Works switched off as well.</summary>
    public async Task<IActionResult> OnPostAiTestAsync(CancellationToken ct)
    {
        if (!SaveAi())
        {
            FillMail();
            await LoadAsync(ct);
            return Page();
        }

        var response = await gateway.TestAsync(ct);
        if (response.Ok)
        {
            this.Notify(l["Saved. MatAi answers."]);
        }
        else
        {
            this.Notify(response.Failure == AiFailure.Off ? l["Enter the address and the key of MatAi first."] : l["Saved, but there was no answer: {0}", AiReason(response.Failure)], NoticeKind.Danger);
        }

        return RedirectToPage(null, null, null, "matai");
    }

    public IActionResult OnPostAiRemove()
    {
        var updated = AppConfigLoader.Load(AppInfo.DataDir);
        (updated.Ai.Enabled, updated.Ai.Url, updated.Ai.Model) = (false, null, null);
        AppConfigLoader.Save(AppInfo.DataDir, updated);
        config.Ai = updated.Ai;
        aiKeys.Delete();
        gateway.Reset();
        this.Notify(l["MatPaper is no longer connected with MatAi."]);
        return RedirectToPage(null, null, null, "matai");
    }

    /// <summary>What went wrong, and what to do about it.</summary>
    public string AiReason(AiFailure failure) => failure switch
    {
        AiFailure.KeyRefused => l["The key is refused. Enter a new one."],
        AiFailure.Forbidden => l["This key may not use the model. Choose another one."],
        AiFailure.NotFound => l["The address or the model does not exist there."],
        AiFailure.NotConfigured => l["This model has no provider in MatAi yet."],
        AiFailure.Quota => l["The budget of the key is used up."],
        AiFailure.RateLimited => l["Too many questions at once."],
        AiFailure.Timeout => l["The answer took too long."],
        AiFailure.TooLong => l["The text is too long for this model."],
        AiFailure.Unusable => l["The model gave no usable answer. Choose another one."],
        AiFailure.Refused => l["The question was refused."],
        _ => l["The server cannot be reached."],
    };

    /// <summary>
    /// Checks and saves the settings of MatAi. With the variables MATAI_* only the switch is there to be saved. A key is kept for its address: another address
    /// needs its key again, so nobody can have the saved one sent somewhere else.
    /// </summary>
    private bool SaveAi()
    {
        var fromVariables = gateway.Connection.Source == AiConnectionSource.Variables;
        var url = MatAiGateway.NormalizeUrl(Ai.Url);
        var key = string.IsNullOrWhiteSpace(Ai.Key) ? null : Ai.Key.Trim();
        var model = string.IsNullOrWhiteSpace(Ai.Model) || Ai.Model.Trim() == AiConfig.DefaultModel ? null : Ai.Model.Trim();

        if (!fromVariables)
        {
            var isEmpty = string.IsNullOrWhiteSpace(Ai.Url) && key is null;
            if (url is null && (Ai.Enabled || !isEmpty))
            {
                ModelState.AddModelError("Ai.Url", l["Enter the address of MatAi, e.g. https://ai.example.com/v1."]);
            }
            else if (url is not null && key is null && aiKeys.KeyFor(url) is null)
            {
                ModelState.AddModelError("Ai.Key", l["Enter the key for this address."]);
            }

            if (key is not null && (key.Length > 500 || key.Any(c => c is < '!' or > '~')))
            {
                ModelState.AddModelError("Ai.Key", l["This is not a key."]);
            }

            if (model is { Length: > 200 })
            {
                ModelState.AddModelError("Ai.Model", l["Enter at most {0} characters.", 200]);
            }
        }

        if (!ModelState.IsValid)
        {
            return false;
        }

        var updated = AppConfigLoader.Load(AppInfo.DataDir);
        updated.Ai.Enabled = Ai.Enabled;
        if (!fromVariables)
        {
            (updated.Ai.Url, updated.Ai.Model) = (url, model);
        }

        try
        {
            AppConfigLoader.Save(AppInfo.DataDir, updated);
            if (!fromVariables && url is null)
            {
                aiKeys.Delete();
            }
            else if (!fromVariables && key is not null)
            {
                aiKeys.Save(url!, key);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The settings of MatAi could not be written to {DataDirectory}", AppInfo.DataDir);
            ModelState.AddModelError("Ai.Enabled", l["The settings could not be saved: {0} is not writable.", AppInfo.DataDir]);
            return false;
        }

        config.Ai = updated.Ai;
        gateway.Reset();
        return true;
    }

    private void FillMail()
    {
        var m = config.Mail ?? new MailConfig();
        Mail = new MailInput { TaxAdvisorEmail = m.TaxAdvisorEmail, SenderName = m.SenderName, ReplyTo = m.ReplyTo };
    }

    private void FillAi() => Ai = new AiInput { Enabled = config.Ai.Enabled, Url = config.Ai.Url, Model = config.Ai.Model ?? AiConfig.DefaultModel };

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
