using System.Net;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatPaper.Tests;

/// <summary>"Read amounts" below the list of documents without one: which documents of the archive are queued, and for whom the button is.</summary>
public sealed class AmountPageTests(PaperFactory site) : IClassFixture<PaperFactory>
{
    private const string Password = "Page-Passw0rd!";

    private async Task<long> DocAsync(string title, string? type = null, Action<Document>? change = null)
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var document = new Document
        {
            Token = Guid.NewGuid(), Title = title, OwnerId = (await db.Users.SingleAsync(u => u.Username == PaperFactory.AdminUser)).Id, RelativePath = title + ".pdf",
            OriginalFileName = title + ".pdf", ReviewState = ReviewState.Reviewed, OcrState = OcrState.Done, OcrText = "Text", ContentHash = Guid.NewGuid().ToString("N"),
            DocumentTypeId = type is null ? null : (await db.DocumentTypes.FirstAsync(t => t.Name == type)).Id, UpdateState = UpdateState.Created, CreateDate = now, UpdateDate = now,
        };
        change?.Invoke(document);
        db.Add(document);
        await db.SaveChangesAsync();
        return document.Id;
    }

    private static async Task<string> PageAsync(Browser browser, string path)
    {
        var response = await browser.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }

    [DbFact]
    public async Task The_amounts_of_the_archive_are_read_on_request()
    {
        long[] asked =
        [
            await DocAsync("Rechnung ohne", "Rechnung"), await DocAsync("Ohne Typ"),
            await DocAsync("Rechnung von früher", "Rechnung", d => d.GrossAmount = 19m), // no note: may be the tax
        ];
        await DocAsync("Vertrag", "Vertrag");
        await DocAsync("Im Eingang", "Rechnung", d => d.ReviewState = ReviewState.Pending);
        await DocAsync("E-Rechnung", "Rechnung", d => d.IsEInvoice = true);
        await DocAsync("Geleert", "Rechnung", d => d.Recognition = """{"amount":{"s":"user","c":true}}""");

        var browser = new Browser(site);
        await browser.SignInAsync("/Account/Login", PaperFactory.AdminUser, PaperFactory.AdminPassword);
        Assert.DoesNotContain("handler=ReadAmounts", await PageAsync(browser, "/Documents"));
        var list = await PageAsync(browser, "/Documents?Amount=without");
        Assert.Contains("2 Dokumente im Archiv haben keinen Betrag.", list);

        var queue = site.Services.GetRequiredService<DocumentProcessingQueue>();
        while (queue.RecognitionReader.TryRead(out _))
        {
        }

        var token = new Dictionary<string, string> { ["__RequestVerificationToken"] = Browser.Antiforgery(list) };
        Assert.Equal(HttpStatusCode.Redirect, (await browser.PostAsync("/Documents?handler=ReadAmounts", token)).StatusCode);
        var queued = new List<long>();
        while (queue.RecognitionReader.TryRead(out var id))
        {
            queued.Add(id);
            Assert.Equal(ArchiveWork.Amounts, queue.TakeArchive(id));
        }

        Assert.Equal(asked, queued.Order());

        using (var scope = site.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<SignInService>().CreateUserAsync("bob", "Bob", null, Password, "User", isActive: true, actingUserId: null);
        }

        var bob = new Browser(site);
        await bob.SignInAsync("/Account/Login", "bob", Password);
        Assert.DoesNotContain("handler=ReadAmounts", await PageAsync(bob, "/Documents?Amount=without"));
        token = new Dictionary<string, string> { ["__RequestVerificationToken"] = Browser.Antiforgery(await PageAsync(bob, "/Account")) };
        Assert.StartsWith("/Account/AccessDenied", Browser.PathOf((await bob.PostAsync("/Documents?handler=ReadAmounts", token)).Headers.Location!));
        Assert.False(queue.RecognitionReader.TryRead(out _));
    }
}
