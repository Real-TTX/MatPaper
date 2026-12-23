using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Recognition;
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
        Document[] earlier;
        using (var scope = site.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            invoiceType = await db.DocumentTypes.Where(t => t.Name == "Rechnung").Select(t => t.Id).SingleAsync();
            phone = Correspondent(db, "Telefon");
            insurance = Correspondent(db, "Meine Police");

            earlier =
            [
                AddDocument(db, "Telefon Januar", Telco(1, 44.95m, "1234567801"), ReviewState.Reviewed, phone, invoiceType),
                AddDocument(db, "Telefon Februar", Telco(2, 44.95m, "1234567802"), ReviewState.Reviewed, phone, invoiceType),
            ];
            AddDocument(db, "Strom Januar", Power(1, 120m, "S-1"), ReviewState.Reviewed, Correspondent(db, "Strom"), invoiceType);
            await db.SaveChangesAsync();
        }

        // the old rules alone would find nothing: neither "Telefon" nor "Meine Police" is in the letters
        var july = await AnalyzeNewAsync("Scan Juli", Telco(7, 52.95m, "1234567807"));
        Assert.Equal(phone, july.CorrespondentId);
        Assert.Equal(invoiceType, july.DocumentTypeId);

        // the document keeps why, for the inbox to say
        var why = RecognitionNotes.Of(july)[RecognitionField.Correspondent]!;
        Assert.Equal((RecognitionSource.Learned, ReasonKind.Similar, 2, false, false), (why.Source, why.Kind, why.Count, why.Unsure, why.Confirmed));
        Assert.InRange(why.Percent!.Value, 60, 100);
        Assert.Contains("vat", why.Identifiers!);
        Assert.Contains((why.DocumentId, RecognitionSource.Learned), earlier.Select(d => ((long?)d.Id, RecognitionNotes.Of(july)[RecognitionField.Type]!.Source)));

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
