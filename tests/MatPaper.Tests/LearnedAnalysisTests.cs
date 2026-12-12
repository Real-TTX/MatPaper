using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static MatPaper.Tests.LearnedSuggestionTests;

namespace MatPaper.Tests;

/// <summary>
/// The learning in the analysis of a new document, with the database: a correspondent whose name is nowhere in the letter (the
/// user called the phone company "Telefon") is still found, because the user gave earlier letters like it that correspondent -
/// and a letter the user takes over later is learned from at once.
/// </summary>
public sealed class LearnedAnalysisTests(PaperFactory site) : IClassFixture<PaperFactory>
{
    [DbFact]
    public async Task A_new_letter_gets_the_correspondent_and_type_the_user_gave_letters_like_it()
    {
        long phone, insurance, invoiceType;
        using (var scope = site.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            invoiceType = await db.DocumentTypes.Where(t => t.Name == "Rechnung").Select(t => t.Id).SingleAsync();
            phone = Correspondent(db, "Telefon");
            insurance = Correspondent(db, "Meine Police");

            AddDocument(db, "Telefon Januar", Telco(1, 44.95m, "1234567801"), ReviewState.Reviewed, phone, invoiceType);
            AddDocument(db, "Telefon Februar", Telco(2, 44.95m, "1234567802"), ReviewState.Reviewed, phone, invoiceType);
            AddDocument(db, "Strom Januar", Power(1, 120m, "S-1"), ReviewState.Reviewed, Correspondent(db, "Strom"), invoiceType);
            await db.SaveChangesAsync();
        }

        // the old rules alone would find nothing: neither "Telefon" nor "Meine Police" is in the letters
        var july = await AnalyzeNewAsync("Scan Juli", Telco(7, 52.95m, "1234567807"));
        Assert.Equal(phone, july.CorrespondentId);
        Assert.Equal(invoiceType, july.DocumentTypeId);

        // nothing learned about the insurance yet: no guess
        var first = await AnalyzeNewAsync("Scan Versicherung", Insurance(1, 98.40m, "B-1"));
        Assert.Null(first.CorrespondentId);

        // the user takes it over as "Meine Police" - the next one is learned from it right away
        using (var scope = site.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Documents.Where(d => d.Id == first.Id).ExecuteUpdateAsync(u => u
                .SetProperty(d => d.CorrespondentId, insurance)
                .SetProperty(d => d.ReviewState, ReviewState.Reviewed)
                .SetProperty(d => d.UpdateDate, DateTime.UtcNow));
        }

        var second = await AnalyzeNewAsync("Scan Versicherung 2", Insurance(2, 101.20m, "B-2"));
        Assert.Equal(insurance, second.CorrespondentId);
    }

    [DbFact]
    public async Task The_inbox_says_why_it_gives_a_correspondent()
    {
        long painter, pending, manual;
        using (var scope = site.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            painter = Correspondent(db, "Wohnung Maler");
            AddDocument(db, "Maler Küche", Handyman(1, 870m, "2026-001"), ReviewState.Reviewed, painter, null);
            AddDocument(db, "Maler Flur", Handyman(3, 410m, "2026-007"), ReviewState.Reviewed, painter, null);
            AddDocument(db, "Maler Bad", Handyman(5, 1450m, "2026-014"), ReviewState.Reviewed, painter, null);
            var next = AddDocument(db, "Scan Maler", Handyman(9, 320m, "2026-031"), ReviewState.Pending, null, null);
            // the user chose another correspondent for a letter the learning knows nothing of: no reason there
            var other = AddDocument(db, "Scan Autohaus", "Autohaus Blechle KG Inspektion und Reifenwechsel", ReviewState.Pending, painter, null);
            await db.SaveChangesAsync();
            pending = next.Id;
            manual = other.Id;
        }

        var browser = new Browser(site);
        await browser.SignInAsync("/Account/Login?local=1", PaperFactory.AdminUser, PaperFactory.AdminPassword);

        browser.Set(".AspNetCore.Culture", "c=de-DE|uic=de-DE");
        var german = Card(await (await browser.GetAsync("/Inbox?AllOwners=true")).Content.ReadAsStringAsync(), pending);
        Assert.Contains("data-learned-reason", german);
        Assert.Contains("Vorgeschlagen, weil es 3 bestätigten Dokumenten von <strong>Wohnung Maler</strong> ähnelt.", german);
        Assert.Matches(@"Am ähnlichsten: <a href=""/Documents/Edit\?id=\d+""[^>]*>Maler (Küche|Flur|Bad)</a> \(\d+ % ähnlich\)\.", german);
        Assert.Contains("Gleiche IBAN, Steuernummer.", german);

        var manualCard = Card(await (await browser.GetAsync("/Inbox?AllOwners=true")).Content.ReadAsStringAsync(), manual);
        Assert.DoesNotContain("data-learned-reason", manualCard);

        browser.Set(".AspNetCore.Culture", "c=en-US|uic=en-US");
        var english = Card(await (await browser.GetAsync("/Inbox?AllOwners=true")).Content.ReadAsStringAsync(), pending);
        Assert.Contains("Suggested because it is like 3 confirmed documents of <strong>Wohnung Maler</strong>.", english);
        Assert.Matches(@"Most alike: <a [^>]+>Maler (Küche|Flur|Bad)</a> \(\d+ % similar\)\.", english);
        Assert.Contains("Same IBAN, tax number.", english);
    }

    /// <summary>The card of one document in the inbox page, its text decoded.</summary>
    private static string Card(string html, long id)
    {
        var start = html.IndexOf($"data-doc-id=\"{id}\"", StringComparison.Ordinal);
        Assert.True(start >= 0, $"document {id} is not in the inbox");
        var end = html.IndexOf("</article>", start, StringComparison.Ordinal);
        return System.Net.WebUtility.HtmlDecode(html[start..end]);
    }

    private async Task<Document> AnalyzeNewAsync(string title, string text)
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var document = AddDocument(db, title, text, ReviewState.Pending, correspondentId: null, typeId: null);
        await db.SaveChangesAsync();

        await scope.ServiceProvider.GetRequiredService<DocumentAnalysisService>().AnalyzeAsync(document, new AnalysisOptions(), null, CancellationToken.None);
        await db.SaveChangesAsync();
        return document;
    }

    private static long Correspondent(AppDbContext db, string name)
    {
        var now = DateTime.UtcNow;
        var existing = db.Correspondents.Local.FirstOrDefault(c => c.Name == name) ?? db.Correspondents.FirstOrDefault(c => c.Name == name);
        if (existing is not null) { return existing.Id; }
        var c = new Correspondent { Name = name, UpdateState = UpdateState.Created, CreateDate = now, UpdateDate = now };
        db.Correspondents.Add(c);
        db.SaveChanges();
        return c.Id;
    }

    private static Document AddDocument(AppDbContext db, string title, string text, ReviewState review, long? correspondentId, long? typeId)
    {
        var now = DateTime.UtcNow;
        var d = new Document
        {
            Token = Guid.NewGuid(), Title = title, OriginalFileName = title + ".pdf", ReviewState = review,
            CorrespondentId = correspondentId, DocumentTypeId = typeId, OcrState = OcrState.Done, OcrText = text,
            CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created,
        };
        db.Documents.Add(d);
        return d;
    }
}
