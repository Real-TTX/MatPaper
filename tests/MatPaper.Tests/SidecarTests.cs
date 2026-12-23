using System.Text;
using System.Text.Json;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatPaper.Tests;

/// <summary>The metadata file next to a document (<c>{file}.matpaper.json</c>): what it gives back, and what it keeps of others.</summary>
public sealed class SidecarTests(PaperFactory site) : IClassFixture<PaperFactory>
{
    private static T Stamped<T>(T entity)
        where T : BaseEntity
    {
        entity.CreateDate = entity.UpdateDate = DateTime.UtcNow;
        typeof(T).GetProperty(nameof(Document.UpdateState))?.SetValue(entity, UpdateState.Created);
        return entity;
    }

    [DbFact]
    public async Task Recipient_and_amounts_come_back_and_no_recipient_is_made()
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sidecars = scope.ServiceProvider.GetRequiredService<DocumentSidecarService>();
        var company = Stamped(new Recipient { Name = "Firma A GmbH" });
        db.Add(company);
        await db.SaveChangesAsync();

        // an ordinary invoice, its amount read from the text
        var due = new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc);
        var json = (await sidecars.BuildAsync(new Document
        {
            Title = "Rechnung", RecipientId = company.Id, GrossAmount = 119m, NetAmount = 100m, TaxAmount = 19m, Currency = "EUR", DueDate = due, InvoiceNumber = "4711",
        }, default)).ToJson();
        Assert.Contains("\"recipient\": \"Firma A GmbH\"", Encoding.UTF8.GetString(json));

        var restored = new Document();
        await sidecars.ApplyAsync(restored, DocumentSidecar.TryParse(json)!, null, default);
        Assert.Equal(company.Id, restored.RecipientId);
        Assert.Equal((119m, 100m, 19m, "EUR"), (restored.GrossAmount, restored.NetAmount, restored.TaxAmount, restored.Currency));
        Assert.Equal(due, restored.DueDate);
        Assert.False(restored.IsEInvoice);

        // a file that says nothing about them takes nothing away, and an unknown recipient is not made
        await sidecars.ApplyAsync(restored, DocumentSidecar.TryParse("""{ "recipient": "Firma Z", "title": "Rechnung" }"""u8.ToArray())!, null, default);
        Assert.Equal((company.Id, 119m, due), (restored.RecipientId, restored.GrossAmount, restored.DueDate));
        Assert.Equal(1, await db.Recipients.CountAsync());
        await sidecars.ApplyAsync(restored, DocumentSidecar.TryParse("""{ "recipient": "firma a gmbh" }"""u8.ToArray())!, null, default);
        Assert.Equal(company.Id, restored.RecipientId);
    }

    [DbFact]
    public async Task What_another_program_wrote_into_the_file_stays()
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var root = Path.Combine(site.DataFolder, "archiv");
        Directory.CreateDirectory(root);
        var location = Stamped(new StorageLocation { Name = "Archiv", RootPath = root, PathTemplate = "{Title}", WriteMetadataFiles = true });
        db.Add(location);
        await db.SaveChangesAsync();
        var file = Path.Combine(root, "Brief.pdf.matpaper.json");
        await File.WriteAllTextAsync(file, """{ "version": 1, "title": "Alt", "correspondent": "Vorher", "scanner": { "dpi": 300 }, "rating": 5 }""");

        var document = new Document { Title = "Neu", RelativePath = "Brief.pdf", OriginalFileName = "Brief.pdf", StorageLocationId = location.Id };
        Assert.True(await scope.ServiceProvider.GetRequiredService<DocumentSidecarService>().WriteAsync(document, default));

        using var written = JsonDocument.Parse(await File.ReadAllTextAsync(file));
        Assert.Equal("Neu", written.RootElement.GetProperty("title").GetString());
        Assert.False(written.RootElement.TryGetProperty("correspondent", out _));   // MatPaper's own field: it has none now
        Assert.Equal(300, written.RootElement.GetProperty("scanner").GetProperty("dpi").GetInt32());
        Assert.Equal(5, written.RootElement.GetProperty("rating").GetInt32());
    }
}
