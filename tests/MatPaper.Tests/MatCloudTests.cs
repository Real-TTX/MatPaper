using System.Net;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Tests.Support;
using MatPlatform;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace MatPaper.Tests;

/// <summary>The app with its MatCloud in memory: MatPlatform's MatCloudConnection reaches <see cref="Cloud"/> through its named HttpClient.</summary>
public sealed class MatCloudFactory : PaperFactory
{
    public FakeMatCloud Cloud { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services => services.AddHttpClient(MatCloudConnection.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Cloud));
    }
}

/// <summary>
/// MatPaper with MatCloud (MatDesign docs/CLOUD.md section 4): connected as the app <c>matpaper</c> on a <c>server</c> under System › App connections, documents by
/// mail to the tax advisor through MatCloud (the file attached, replies to the person), and a backup task with "Back up to MatCloud".
/// </summary>
public sealed class MatCloudTests(MatCloudFactory site) : IClassFixture<MatCloudFactory>
{
    private const string Page = "/System/AppConnections";

    private MatCloudConnection Cloud => site.Services.GetRequiredService<MatCloudConnection>();

    private async Task ConnectAsync()
    {
        site.Cloud.Reset();
        if ((await Cloud.GetStatusAsync()).State != MatCloudState.NotConnected)
        {
            await Cloud.DisconnectAsync();
        }

        await Cloud.ConnectAsync("https://cloud.test", pollInBackground: false);
        site.Cloud.Approve();
        Assert.Equal(MatCloudState.Connected, (await Cloud.PollAsync()).State);
    }

    private async Task<Browser> AdminAsync()
    {
        var admin = new Browser(site);
        Assert.Equal(HttpStatusCode.Redirect, (await admin.SignInAsync("/Account/Login", PaperFactory.AdminUser, PaperFactory.AdminPassword)).StatusCode);
        return admin;
    }

    /// <summary>A document in the inbox with a file of its own.</summary>
    private async Task<Document> StagedDocumentAsync(string title)
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<DocumentStorageService>();
        var relative = Guid.NewGuid().ToString("N") + ".pdf";
        var path = storage.GetStagedAbsolutePath(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "%PDF-1.4 " + title);
        var owner = db.Users.Single(u => u.Username == PaperFactory.AdminUser);
        var now = DateTime.UtcNow;
        var document = new Document
        {
            Token = Guid.NewGuid(), Title = title, OwnerId = owner.Id, RelativePath = relative, OriginalFileName = title + ".pdf", IsStaged = true,
            CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created, OcrState = OcrState.Done, OcrText = "Text", ContentHash = Guid.NewGuid().ToString("N"),
        };
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        return document;
    }

    [DbFact]
    public async Task The_page_connects_with_a_code_and_shows_the_connection()
    {
        site.Cloud.Reset();
        if ((await Cloud.GetStatusAsync()).State != MatCloudState.NotConnected)
        {
            await Cloud.DisconnectAsync();
        }

        var admin = await AdminAsync();
        var page = await (await admin.GetAsync(Page)).Content.ReadAsStringAsync();
        var connect = await admin.PostAsync(Page + "?handler=Connect", new Dictionary<string, string> { ["Server"] = "https://cloud.test", ["__RequestVerificationToken"] = Browser.Antiforgery(page) });
        Assert.Equal(HttpStatusCode.Redirect, connect.StatusCode);
        Assert.Equal(("matpaper", "server"), (site.Cloud.App, site.Cloud.Platform));

        var pending = WebUtility.HtmlDecode(await (await admin.GetAsync(Page)).Content.ReadAsStringAsync());
        Assert.Contains("WXYZ-1234", pending);
        Assert.Contains("data-reload-after", pending);

        site.Cloud.Approve();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await Cloud.IsConnectedAsync() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        var connected = WebUtility.HtmlDecode(await (await admin.GetAsync(Page)).Content.ReadAsStringAsync());
        Assert.Contains("Muster GmbH (firma)", connected);
        Assert.Contains("MatCloud", connected);
    }

    [DbFact]
    public async Task A_document_goes_to_the_tax_advisor_through_MatCloud()
    {
        await ConnectAsync();
        var admin = await AdminAsync();
        var page = await (await admin.GetAsync(Page)).Content.ReadAsStringAsync();
        var saved = await admin.PostAsync(Page + "?handler=Mail", new Dictionary<string, string>
        {
            ["Mail.TaxAdvisorEmail"] = "kanzlei@steuer.test", ["Mail.SenderName"] = "Familie Muster", ["__RequestVerificationToken"] = Browser.Antiforgery(page),
        });
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);

        var document = await StagedDocumentAsync("Lohnsteuerbescheinigung");
        var form = WebUtility.HtmlDecode(await (await admin.GetAsync("/Documents/Mail?t=" + document.Token)).Content.ReadAsStringAsync());
        Assert.Contains("kanzlei@steuer.test", form);
        Assert.Contains("Lohnsteuerbescheinigung.pdf", form);

        var sent = await admin.PostAsync("/Documents/Mail", new Dictionary<string, string>
        {
            ["t"] = document.Token.ToString(), ["To"] = "kanzlei@steuer.test", ["Subject"] = "Unterlagen 2026", ["Text"] = "Guten Tag",
            ["__RequestVerificationToken"] = Browser.Antiforgery(form),
        });
        Assert.Equal(HttpStatusCode.Redirect, sent.StatusCode);
        var mail = Assert.Single(site.Cloud.Mails);
        Assert.Equal("kanzlei@steuer.test", (string?)mail["to"]![0]);
        Assert.Equal("Familie Muster", (string?)mail["senderName"]);
        Assert.Equal("Unterlagen 2026", (string?)mail["subject"]);
        var attachment = mail["attachments"]![0]!;
        Assert.Equal("Lohnsteuerbescheinigung.pdf", (string?)attachment["fileName"]);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(Convert.FromBase64String((string)attachment["content"]!)));

        // A wrong address stays on the page, nothing goes out.
        var wrong = await admin.PostAsync("/Documents/Mail", new Dictionary<string, string>
        {
            ["t"] = document.Token.ToString(), ["To"] = "keine-adresse", ["Subject"] = "x", ["__RequestVerificationToken"] = Browser.Antiforgery(form),
        });
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        Assert.Single(site.Cloud.Mails);
    }

    [DbFact]
    public async Task Without_MatCloud_no_mail_goes_out_and_a_backup_to_it_says_why()
    {
        site.Cloud.Reset();
        await Cloud.DisconnectAsync();
        using var scope = site.Services.CreateScope();
        Assert.Equal(PaperMailWay.None, scope.ServiceProvider.GetRequiredService<PaperMailService>().Way);
        var report = await scope.ServiceProvider.GetRequiredService<ExportRunner>().RunAsync(
            new ExportTask { Name = "Cloud", Type = ExportTaskType.Backup, SettingsJson = TaskSettingsJson.Write(new BackupSettings { ToMatCloud = true }) }, CancellationToken.None);
        Assert.False(report.Success);
        Assert.Contains("not connected with MatCloud", report.Log);
    }

    /// <summary>The whole backup needs <c>pg_dump</c> of the server's version: <c>MATPAPER_TEST_PG_DUMP=1</c> says it is there.</summary>
    [DbFact]
    public async Task A_backup_task_puts_its_archive_into_MatCloud()
    {
        if (Environment.GetEnvironmentVariable("MATPAPER_TEST_PG_DUMP") != "1")
        {
            return;
        }

        await ConnectAsync();
        using var scope = site.Services.CreateScope();
        var report = await scope.ServiceProvider.GetRequiredService<ExportRunner>().RunAsync(
            new ExportTask { Name = "Cloud", Type = ExportTaskType.Backup, SettingsJson = TaskSettingsJson.Write(new BackupSettings { ToMatCloud = true, Retention = 3 }) }, CancellationToken.None);
        Assert.True(report.Success, report.Log);
        Assert.Equal(1, site.Cloud.BackupCount);
        var item = Assert.Single((await Cloud.ListBackupsAsync()).Items);
        Assert.StartsWith("matpaper-backup-", item.Name);
    }
}
