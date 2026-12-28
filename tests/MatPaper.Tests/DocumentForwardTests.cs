using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Tests.Support;
using MatPlatform;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatPaper.Tests;

/// <summary>The other end of a webhook, in memory.</summary>
public sealed class FakeWebhook : HttpMessageHandler
{
    public sealed record Call(string Url, string? Authorization, string Delivery, string ContentType, Dictionary<string, string> Parts);

    public List<Call> Calls { get; } = [];
    public HttpStatusCode Answer { get; set; } = HttpStatusCode.OK;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var parts = new Dictionary<string, string>();
        if (request.Content is MultipartFormDataContent form)
        {
            foreach (var part in form)
            {
                parts[part.Headers.ContentDisposition!.Name!.Trim('"')] = await part.ReadAsStringAsync(ct);
            }
        }
        else
        {
            parts["body"] = await request.Content!.ReadAsStringAsync(ct);
        }

        Calls.Add(new Call(request.RequestUri!.ToString(), request.Headers.TryGetValues("Authorization", out var auth) ? auth.Single() : null,
            request.Headers.GetValues("X-MatPaper-Delivery").Single(), request.Content!.Headers.ContentType!.MediaType!, parts));
        return new HttpResponseMessage(Answer);
    }
}

public sealed class ForwardFactory : PaperFactory
{
    public FakeMatCloud Cloud { get; } = new();
    public FakeWebhook Webhook { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(MatCloudConnection.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Cloud);
            services.AddHttpClient(DocumentForwardService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Webhook);
        });
    }
}

/// <summary>Forwarding rules: a newly filed document goes out once, by mail or to a webhook.</summary>
public sealed class DocumentForwardTests(ForwardFactory site) : IClassFixture<ForwardFactory>, IAsyncLifetime
{
    private readonly string _folder = Path.Combine(site.DataFolder, "docs-" + Guid.NewGuid().ToString("N"));
    private long _location;

    public async Task InitializeAsync()
    {
        if (TestDatabase.AdminConnectionString is null)
        {
            return;
        }

        site.Webhook.Calls.Clear();
        site.Webhook.Answer = HttpStatusCode.OK;
        Directory.CreateDirectory(_folder);
        await InScopeAsync(async s =>
        {
            var db = s.GetRequiredService<AppDbContext>();
            await db.ExportTasks.ExecuteDeleteAsync();
            var now = DateTime.UtcNow;
            var location = new StorageLocation { Name = "Archiv", RootPath = _folder, PathTemplate = "{Title}{Ext}", CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created };
            db.StorageLocations.Add(location);
            await db.SaveChangesAsync();
            _location = location.Id;
            return 0;
        });
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        using var scope = site.Services.CreateScope();
        return await work(scope.ServiceProvider);
    }

    private async Task ConnectCloudAsync()
    {
        var cloud = site.Services.GetRequiredService<MatCloudConnection>();
        site.Cloud.Reset();
        if ((await cloud.GetStatusAsync()).State != MatCloudState.NotConnected)
        {
            await cloud.DisconnectAsync();
        }

        await cloud.ConnectAsync("https://cloud.test", pollInBackground: false);
        site.Cloud.Approve();
        Assert.Equal(MatCloudState.Connected, (await cloud.PollAsync()).State);
    }

    private Task<long> RuleAsync(ExportTaskForm form, long id = 0, params long[] tags) => InScopeAsync(async s =>
    {
        form.Name = form.Name.Length == 0 ? "Buchhaltung" : form.Name;
        var saved = await s.GetRequiredService<ExportTaskService>().SaveAsync(id, form, tags);
        Assert.Empty(saved.Errors);
        return saved.Entity!.Id;
    });

    private static ExportTaskForm Mail(long? type = 1) => new() { Type = ExportTaskType.Mail, MailTo = "belege@buchhaltung.test", MailSubject = "Beleg {Title}", DocumentTypeId = type };

    private static ExportTaskForm Hook(long? type = 1) => new() { Type = ExportTaskType.Webhook, WebhookUrl = "https://hook.test/in?key=geheim", WebhookToken = "abc123", DocumentTypeId = type };

    /// <summary>A document in the inbox, confirmed the way the pages do it unless <paramref name="confirm"/> is false.</summary>
    private Task<long> DocumentAsync(string title, long type = 1, bool confirm = true, OcrState ocr = OcrState.Done, string? xml = null) => InScopeAsync(async s =>
    {
        var db = s.GetRequiredService<AppDbContext>();
        var relative = Guid.NewGuid().ToString("N") + ".pdf";
        var path = s.GetRequiredService<DocumentStorageService>().GetStagedAbsolutePath(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "%PDF-1.4 " + title);
        if (xml is not null)
        {
            await File.WriteAllTextAsync(path + ".xml", xml);
        }

        var now = DateTime.UtcNow;
        var document = new Document
        {
            Token = Guid.NewGuid(), Title = title, DocumentTypeId = type, StorageLocationId = _location, RelativePath = relative, OriginalFileName = title + ".pdf", IsStaged = true,
            HasEInvoiceXml = xml is not null, IsEInvoice = xml is not null, GrossAmount = 119m, Currency = "EUR", InvoiceNumber = "R-7",
            CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created, OcrState = ocr, OcrText = "Text", ContentHash = Guid.NewGuid().ToString("N"),
        };
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        if (confirm)
        {
            Assert.True((await s.GetRequiredService<DocumentActions>().ConfirmAsync(document, _location, refile: false, CancellationToken.None)).Success);
        }

        return document.Id;
    });

    private Task<bool> IsDueAsync(long rule) => InScopeAsync(async s => (await s.GetRequiredService<DocumentForwardService>().DueRulesAsync(DateTime.UtcNow, CancellationToken.None)).Contains(rule));

    private Task<RunReport> RunAsync(long rule, bool retryAll = false) => InScopeAsync(async s =>
        await s.GetRequiredService<ExportRunner>().RunAsync((await s.GetRequiredService<ExportTaskService>().FindAsync(rule))!, CancellationToken.None, retryAll));

    private Task<List<DocumentForward>> RowsAsync(long rule) => InScopeAsync(s =>
        s.GetRequiredService<AppDbContext>().DocumentForwards.AsNoTracking().Where(f => f.ExportTaskId == rule).OrderBy(f => f.Id).ToListAsync());

    [DbFact]
    public async Task A_new_document_goes_out_by_mail_once_and_older_ones_stay()
    {
        await ConnectCloudAsync();
        await DocumentAsync("Alt");
        var rule = await RuleAsync(Mail());
        Assert.False(await IsDueAsync(rule));

        await DocumentAsync("Wartet", confirm: false);
        await DocumentAsync("Vertrag", type: 6);
        Assert.False(await IsDueAsync(rule));

        await DocumentAsync("Strom", xml: "<Invoice/>");
        Assert.True(await IsDueAsync(rule));
        var report = await RunAsync(rule);
        Assert.True(report.Success, report.Log);

        var mail = Assert.Single(site.Cloud.Mails);
        Assert.Equal("belege@buchhaltung.test", (string?)mail["to"]![0]);
        Assert.Equal("Beleg Strom", (string?)mail["subject"]);
        Assert.Equal(["Strom.pdf", "Strom.xml"], mail["attachments"]!.AsArray().Select(a => (string?)a!["fileName"]));

        Assert.False(await IsDueAsync(rule));
        await RunAsync(rule, retryAll: true);
        Assert.Single(site.Cloud.Mails);
        Assert.Equal(DocumentForwardState.Sent, Assert.Single(await RowsAsync(rule)).State);

        // the old one only when somebody asks for it
        Assert.Equal(1, await InScopeAsync(s => s.GetRequiredService<ExportTaskService>().SendExistingAsync(rule)));
        Assert.True((await RunAsync(rule)).Success);
        Assert.Equal(["Beleg Strom", "Beleg Alt"], site.Cloud.Mails.Select(m => (string?)m["subject"]));
    }

    [DbFact]
    public async Task Without_a_way_for_mail_the_documents_wait_and_lose_no_attempt()
    {
        site.Cloud.Reset();
        await site.Services.GetRequiredService<MatCloudConnection>().DisconnectAsync();
        var rule = await RuleAsync(Mail());
        await DocumentAsync("Gas");
        var report = await RunAsync(rule);
        Assert.False(report.Success);
        var row = Assert.Single(await RowsAsync(rule));
        Assert.Equal((DocumentForwardState.Waiting, 0), (row.State, row.Attempts));
        Assert.False(await IsDueAsync(rule));
    }

    [DbFact]
    public async Task A_webhook_gets_the_facts_the_file_and_the_token()
    {
        var rule = await RuleAsync(Hook());
        await DocumentAsync("Müll {Id}", xml: "<Invoice/>");
        var report = await RunAsync(rule);
        Assert.True(report.Success, report.Log);

        var call = Assert.Single(site.Webhook.Calls);
        Assert.Equal(("https://hook.test/in?key=geheim", "Bearer abc123", "multipart/form-data"), (call.Url, call.Authorization, call.ContentType));
        Assert.Equal("%PDF-1.4 Müll {Id}", call.Parts["file"]);
        Assert.Equal("<Invoice/>", call.Parts["xml"]);
        var facts = JsonNode.Parse(call.Parts["document"])!;
        Assert.Equal(("document.filed", "Müll {Id}", "Rechnung", "R-7", 119m), ((string?)facts["event"], (string?)facts["document"]!["title"],
            (string?)facts["document"]!["documentType"]!["name"], (string?)facts["document"]!["invoice"]!["number"], (decimal)facts["document"]!["invoice"]!["gross"]!));
        Assert.Equal(call.Delivery, (string?)facts["deliveryId"]);
        Assert.DoesNotContain("geheim", report.Log);

        // without the file: plain JSON; an empty token keeps the stored one
        var form = Hook();
        (form.WebhookToken, form.WebhookWithFile) = (null, false);
        await RuleAsync(form, rule);
        await DocumentAsync("Wasser");
        await RunAsync(rule);
        Assert.Equal(("application/json", "Bearer abc123"), (site.Webhook.Calls[1].ContentType, site.Webhook.Calls[1].Authorization));
    }

    [DbFact]
    public async Task A_failed_webhook_is_tried_again_with_the_same_delivery_id()
    {
        var rule = await RuleAsync(Hook());
        await DocumentAsync("Telefon");
        site.Webhook.Answer = HttpStatusCode.InternalServerError;
        var report = await RunAsync(rule);
        Assert.False(report.Success);
        Assert.Contains("hook.test answered 500", report.Log);
        var row = Assert.Single(await RowsAsync(rule));
        Assert.Equal((DocumentForwardState.Waiting, 1), (row.State, row.Attempts));
        Assert.True(row.NextAttemptAt > DateTime.UtcNow.AddMinutes(3));
        Assert.False(await IsDueAsync(rule));

        // the last attempt gives up; "Run now" starts over
        await InScopeAsync(s => s.GetRequiredService<AppDbContext>().DocumentForwards.Where(f => f.Id == row.Id).ExecuteUpdateAsync(u => u.SetProperty(f => f.Attempts, 5).SetProperty(f => f.NextAttemptAt, DateTime.UtcNow.AddMinutes(-1))));
        await RunAsync(rule);
        Assert.Equal(DocumentForwardState.Failed, Assert.Single(await RowsAsync(rule)).State);
        Assert.False(await IsDueAsync(rule));

        site.Webhook.Answer = HttpStatusCode.NoContent;
        Assert.True((await RunAsync(rule, retryAll: true)).Success);
        Assert.Equal(DocumentForwardState.Sent, Assert.Single(await RowsAsync(rule)).State);
        Assert.Single(site.Webhook.Calls.Select(c => c.Delivery).Distinct());
    }

    [DbFact]
    public async Task A_dead_webhook_stops_the_run_after_three_documents()
    {
        var rule = await RuleAsync(Hook());
        for (var i = 0; i < 5; i++)
        {
            await DocumentAsync("Reihe " + i);
        }

        site.Webhook.Answer = HttpStatusCode.BadGateway;
        await RunAsync(rule);
        Assert.Equal(3, site.Webhook.Calls.Count);
        Assert.Equal([1, 1, 1, 0, 0], (await RowsAsync(rule)).Select(r => r.Attempts));
        Assert.False(await IsDueAsync(rule));
    }

    [DbFact]
    public async Task A_document_being_read_waits_and_one_that_no_longer_matches_is_dropped()
    {
        var rule = await RuleAsync(Hook());
        var reading = await DocumentAsync("Liest", ocr: OcrState.Pending);
        Assert.False(await IsDueAsync(rule));
        await InScopeAsync(s => s.GetRequiredService<AppDbContext>().Documents.Where(d => d.Id == reading).ExecuteUpdateAsync(u => u.SetProperty(d => d.OcrState, OcrState.Done)));
        Assert.True(await IsDueAsync(rule));

        site.Webhook.Answer = HttpStatusCode.BadGateway;
        await RunAsync(rule);
        await InScopeAsync(s => s.GetRequiredService<AppDbContext>().Documents.Where(d => d.Id == reading).ExecuteUpdateAsync(u => u.SetProperty(d => d.DocumentTypeId, 6L)));
        await RunAsync(rule, retryAll: true);
        Assert.Empty(await RowsAsync(rule));
        Assert.Single(site.Webhook.Calls);
    }

    [DbFact]
    public async Task What_was_filed_while_the_rule_was_off_or_asked_for_something_else_is_not_new()
    {
        var rule = await RuleAsync(Hook(type: 1));
        await DocumentAsync("Vertrag A", type: 6);
        await RuleAsync(Hook(type: null), rule);
        Assert.False(await IsDueAsync(rule));

        var off = Hook(type: null);
        off.IsEnabled = false;
        await RuleAsync(off, rule);
        await DocumentAsync("Vertrag B", type: 6);
        await RuleAsync(Hook(type: null), rule);
        Assert.False(await IsDueAsync(rule));

        await DocumentAsync("Vertrag C", type: 6);
        // a new address changes nothing about what is new
        var moved = Hook(type: null);
        moved.WebhookUrl = "https://neu.test/in";
        await RuleAsync(moved, rule);
        Assert.True(await IsDueAsync(rule));
    }

    [DbFact]
    public async Task A_delivery_cut_off_is_repeated_for_a_webhook_but_not_for_a_mail()
    {
        await ConnectCloudAsync();
        foreach (var (form, expected) in new[] { (Hook(), DocumentForwardState.Sent), (Mail(), DocumentForwardState.Failed) })
        {
            var rule = await RuleAsync(form);
            var document = await DocumentAsync("Abbruch " + form.Type);
            await InScopeAsync(async s =>
            {
                var db = s.GetRequiredService<AppDbContext>();
                var now = DateTime.UtcNow;
                db.DocumentForwards.Add(new DocumentForward { ExportTaskId = rule, DocumentId = document, DeliveryId = Guid.NewGuid(), State = DocumentForwardState.Sending, Attempts = 1, NextAttemptAt = now, CreateDate = now, UpdateDate = now });
                return await db.SaveChangesAsync();
            });
            Assert.True(await IsDueAsync(rule));
            await RunAsync(rule);
            Assert.Equal(expected, (await RowsAsync(rule)).Single(r => r.DocumentId == document).State);
            Assert.False(await IsDueAsync(rule));
        }

        Assert.Empty(site.Cloud.Mails);
    }

    [DbFact]
    public async Task The_pages_make_a_rule_show_what_went_out_and_never_the_token()
    {
        var admin = new Browser(site);
        await admin.SignInAsync("/Account/Login", PaperFactory.AdminUser, PaperFactory.AdminPassword);
        var form = await (await admin.GetAsync("/System/ExportTasks/Edit")).Content.ReadAsStringAsync();
        Dictionary<string, string> Fields(string url) => new()
        {
            ["Input.Name"] = "An die Buchhaltung", ["Input.Type"] = "3", ["Input.IsEnabled"] = "true", ["Input.WebhookUrl"] = url, ["Input.WebhookToken"] = "sehr-geheim",
            ["Input.WebhookWithFile"] = "true", ["Input.DocumentTypeId"] = "1", ["__RequestVerificationToken"] = Browser.Antiforgery(form),
        };
        var refused = WebUtility.HtmlDecode(await (await admin.PostAsync("/System/ExportTasks/Edit", Fields("ftp://hook.test"))).Content.ReadAsStringAsync());
        Assert.Contains("https:// oder http://", refused);
        Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync("/System/ExportTasks/Edit", Fields("https://hook.test/x"))).StatusCode);

        var rule = await InScopeAsync(s => s.GetRequiredService<AppDbContext>().ExportTasks.Where(t => t.Name == "An die Buchhaltung").Select(t => t.Id).SingleAsync());
        var document = await DocumentAsync("Miete");
        await RunAsync(rule);

        var details = WebUtility.HtmlDecode(await (await admin.GetAsync($"/System/ExportTasks/Details?id={rule}")).Content.ReadAsStringAsync());
        Assert.Contains("Miete", details);
        Assert.Contains("Gesendet", details);
        var edit = await (await admin.GetAsync($"/System/ExportTasks/Edit?id={rule}")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("sehr-geheim", details + edit);
        Assert.Contains("Input.ClearWebhookToken", edit);
        Assert.Contains("Weitergeleitet", WebUtility.HtmlDecode(await (await admin.GetAsync($"/Documents/Edit?id={document}")).Content.ReadAsStringAsync()));
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/System/ExportTasks?Type=webhook")).StatusCode);
    }

    [Fact]
    public void The_placeholders_of_a_mail_are_filled_in_one_pass()
    {
        var document = new Document { Id = 7, Title = "{Id} {Correspondent}", DocumentDate = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc), Correspondent = new Correspondent { Name = "Stadtwerke" } };
        Assert.Equal("2026-12-03 Stadtwerke {Id} {Correspondent} 7 {Unknown}", DocumentForwardService.Fill("{Date} {correspondent} {Title} {Id} {Unknown}", document));
    }
}
