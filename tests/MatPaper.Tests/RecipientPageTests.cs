using System.Net;
using System.Text.RegularExpressions;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatPaper.Tests;

/// <summary>The pages of the recipients: a list for everybody, the form with its tabs for administrators, and the archive assigned on request.</summary>
public sealed class RecipientPageTests(PaperFactory site) : IClassFixture<PaperFactory>
{
    private const string Password = "Page-Passw0rd!";

    private async Task<T> DbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        using var scope = site.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task<long> AddAsync<T>(T entity)
        where T : BaseEntity
        => DbAsync(async db =>
        {
            entity.CreateDate = entity.UpdateDate = DateTime.UtcNow;
            typeof(T).GetProperty(nameof(Document.UpdateState))?.SetValue(entity, UpdateState.Created);
            db.Add(entity);
            await db.SaveChangesAsync();
            return entity.Id;
        });

    private Task<long> DocAsync(string title, long? recipientId, ReviewState review = ReviewState.Reviewed, OcrState ocr = OcrState.Done) => DbAsync(async db =>
    {
        var admin = await db.Users.SingleAsync(u => u.Username == PaperFactory.AdminUser);
        return await AddAsync(new Document
        {
            Token = Guid.NewGuid(), Title = title, OwnerId = admin.Id, RelativePath = title + ".pdf", OriginalFileName = title + ".pdf", ReviewState = review,
            RecipientId = recipientId, OcrState = ocr, OcrText = "Text", ContentHash = Guid.NewGuid().ToString("N"),
        });
    });

    private async Task<Browser> AdminAsync()
    {
        var browser = new Browser(site);
        await browser.SignInAsync("/Account/Login", PaperFactory.AdminUser, PaperFactory.AdminPassword);
        return browser;
    }

    private static async Task<string> PageAsync(Browser browser, string path)
    {
        var response = await browser.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }

    private static Dictionary<string, string> Form(string page, params (string Field, string Value)[] fields)
    {
        var form = fields.ToDictionary(f => "Input." + f.Field, f => f.Value);
        form["__RequestVerificationToken"] = Browser.Antiforgery(page);
        return form;
    }

    [DbFact]
    public async Task An_administrator_makes_a_recipient_and_a_wrong_value_is_said_at_its_field()
    {
        var tag = await AddAsync(new Tag { Name = "Firma A" });
        var project = await AddAsync(new Project { Name = "Buchhaltung" });
        var location = await AddAsync(new StorageLocation { Name = "Firmenarchiv", RootPath = "/firma", PathTemplate = "{Title}" });
        await AddAsync(new Recipient { Name = "Firma C GmbH", VatIds = "DE999999999" });
        var browser = await AdminAsync();
        var form = await PageAsync(browser, "/Recipients/Edit");
        Assert.Contains("href=\"/Recipients\"", form);
        Assert.Contains("#mat-il-building", form);

        // the tab with the error opens by the field in it: the message has to stand there, with what was typed
        (string, string)[] typed =
        [
            ("Name", "Firma A GmbH"), ("Kind", "Company"), ("Address", "Hauptstraße 1\r\n50667 Köln"), ("VatIds", "DE 999 999 999"), ("OtherNames", "Firma A\r\nFirma A Handel"),
            ("TagIds", tag.ToString()), ("ProjectId", project.ToString()), ("StorageLocationId", location.ToString()),
        ];
        var refused = await browser.PostAsync("/Recipients/Edit", Form(form, typed));
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        var again = WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync());
        var panel = again[again.IndexOf("id=\"rec-panel-recognition\"", StringComparison.Ordinal)..again.IndexOf("id=\"rec-panel-presets\"", StringComparison.Ordinal)];
        Assert.Matches("is-invalid[^>]*>\\s*<label[^>]*for=\"Input_VatIds\"", panel);
        Assert.Contains("DE 999 999 999 gehört schon zu Firma C GmbH.", panel);
        Assert.Contains("Firma A Handel", panel);
        Assert.Contains("data-value=\"" + project + "\"", again);

        typed[3] = ("VatIds", "DE123456789");
        Assert.Equal(HttpStatusCode.Redirect, (await browser.PostAsync("/Recipients/Edit", Form(form, typed))).StatusCode);
        var saved = await DbAsync(db => db.Recipients.AsNoTracking().SingleAsync(r => r.Name == "Firma A GmbH"));
        Assert.Equal(("Hauptstraße 1\n50667 Köln", "DE123456789", "Firma A\nFirma A Handel"), (saved.Address, saved.VatIds, saved.OtherNames));
        Assert.Equal((tag.ToString(), project, location), (saved.TagIds, saved.ProjectId, saved.StorageLocationId));

        // opened again it shows everything, and what is emptied is gone
        var edit = await PageAsync(browser, $"/Recipients/Edit?id={saved.Id}");
        Assert.Matches("name=\"Input.TagIds\" value=\"" + tag + "\"", edit);
        Assert.Matches("value=\"Company\" checked", edit);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.PostAsync($"/Recipients/Edit?id={saved.Id}",
            Form(edit, ("Name", "Firma A GmbH"), ("Kind", "Person"), ("VatIds", ""), ("TagIds", ""), ("ProjectId", "")))).StatusCode);
        saved = await DbAsync(db => db.Recipients.AsNoTracking().SingleAsync(r => r.Id == saved.Id));
        Assert.Equal((RecipientKind.Person, null, null, null), (saved.Kind, saved.VatIds, saved.TagIds, saved.ProjectId));

        Assert.Equal(HttpStatusCode.Redirect, (await browser.PostAsync($"/Recipients/Edit?id={saved.Id}&handler=Delete", Form(edit))).StatusCode);
        Assert.Equal(UpdateState.Deleted, await DbAsync(db => db.Recipients.Where(r => r.Id == saved.Id).Select(r => r.UpdateState).SingleAsync()));
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/Recipients/Edit?id={saved.Id}")).StatusCode);
    }

    [DbFact]
    public async Task The_archive_is_assigned_on_request_and_others_only_read_the_list()
    {
        var family = await AddAsync(new Recipient { Name = "Familie Mustermann", Kind = RecipientKind.Person });
        await DocAsync("Ältere Post", family);
        var latest = await DocAsync("Neueste Post", family);
        await DocAsync("Weggelegt", family, ReviewState.Ignored);   // the list of documents behind the link does not show it either
        long[] without = [await DocAsync("Ohne 1", null), await DocAsync("Ohne 2", null)];
        await DocAsync("Ohne Text", null, ocr: OcrState.Failed);
        await DocAsync("Ohne, im Eingang", null, ReviewState.Pending);

        var browser = await AdminAsync();
        var list = await PageAsync(browser, "/Recipients?Search=Mustermann");
        Assert.Matches($"<a href=\"/Documents\\?RecipientIds={family}\">2</a>", list);
        Assert.Contains($"href=\"/Documents/Edit?id={latest}\">Neueste Post</a>", list);
        Assert.Contains($"/Recipients/Edit?id={family}", list);
        Assert.Contains("2 Dokumente im Archiv haben keinen Empfänger.", list);

        var queue = site.Services.GetRequiredService<DocumentProcessingQueue>().RecognitionReader;
        while (queue.TryRead(out _))
        {
        }

        Assert.Equal(HttpStatusCode.Redirect, (await browser.PostAsync("/Recipients?handler=Assign", Form(list))).StatusCode);
        var queued = new List<long>();
        while (queue.TryRead(out var id))
        {
            queued.Add(id);
        }

        Assert.Equal(without, queued.Order());
        Assert.Contains("2 Dokumente werden geprüft.", await PageAsync(browser, "/Recipients"));

        // anybody else reads the list: no form, no button, no way around them
        using (var scope = site.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<SignInService>().CreateUserAsync("alice", "Alice", null, Password, "User", isActive: true, actingUserId: null);
        }

        var alice = new Browser(site);
        await alice.SignInAsync("/Account/Login", "alice", Password);
        var seen = await PageAsync(alice, "/Recipients");
        Assert.Contains("Familie Mustermann", seen);
        Assert.DoesNotContain("/Recipients/Edit", seen);
        Assert.DoesNotContain("handler=Assign", seen);
        Assert.DoesNotContain("href=\"/Recipients\"", await PageAsync(alice, "/Documents"));   // it belongs to the administration
        Assert.Contains("href=\"/Recipients\"", await PageAsync(browser, "/System"));
        Assert.DoesNotContain("Neueste Post", seen);   // the administrator's own document
        await DbAsync(db => db.Recipients.Where(r => r.Id == family).ExecuteUpdateAsync(s => s.SetProperty(r => r.Notes, "Kündigung droht")));
        Assert.Contains("/Recipients/Edit?id=" + family, await PageAsync(browser, "/Recipients?Search=droht"));
        Assert.DoesNotContain("Familie Mustermann", await PageAsync(alice, "/Recipients?Search=droht"));   // nor do the notes tell by being found
        Assert.StartsWith("/Account/AccessDenied", Browser.PathOf((await alice.GetAsync($"/Recipients/Edit?id={family}")).Headers.Location!));
        var token = Form(await PageAsync(alice, "/Account"));
        Assert.StartsWith("/Account/AccessDenied", Browser.PathOf((await alice.PostAsync("/Recipients?handler=Assign", token)).Headers.Location!));
        Assert.False(queue.TryRead(out _));
    }
}
