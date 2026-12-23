using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MatPaper.Api;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Recognition;
using MatPaper.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatPaper.Tests;

/// <summary>
/// For whom a document is, through the API and the MCP server: the recipients themselves (administrators manage them, everybody sees them), the recipient of a
/// document in the lists, the filter, the table and a change, its presets in the inbox, and the reasons of the recognition.
/// </summary>
public sealed class RecipientApiTests(PaperFactory site) : IClassFixture<PaperFactory>
{
    private sealed record Seeded(
        long Alice, long Bob, string AdminWrite, string AliceWrite, string AliceRead, string BobWrite, long Company, long Family,
        long CompanyTag, long FamilyTag, long Household, long Cellar);

    private static Seeded? _seeded;
    private static string? _seededFor;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>A company with a tag, and a family with a tag, a project and a storage location as presets.</summary>
    private async Task<Seeded> SeedAsync()
    {
        await Gate.WaitAsync();
        try
        {
            if (_seeded is not null && _seededFor == site.DatabaseName)
            {
                return _seeded;
            }

            using var scope = site.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var signIn = scope.ServiceProvider.GetRequiredService<SignInService>();
            var alice = await signIn.CreateUserAsync("alice", "Alice", null, "Alice-Passw0rd!", "User", isActive: true, actingUserId: null);
            var bob = await signIn.CreateUserAsync("bob", "Bob", null, "Bob-Passw0rd!", "User", isActive: true, actingUserId: null);
            var admin = await db.Users.SingleAsync(u => u.Username == PaperFactory.AdminUser);
            var companyTag = Stamped(new Tag { Name = "Firma A" });
            var familyTag = Stamped(new Tag { Name = "Privat" });
            var household = Stamped(new Project { Name = "Haushalt", OwnerId = alice.Id });
            var cellar = Stamped(new StorageLocation { Name = "Keller", RootPath = Path.Combine(site.DataFolder, "keller"), PathTemplate = "{Recipient}/{Title}" });
            db.AddRange(companyTag, familyTag, household, cellar);
            await db.SaveChangesAsync();
            var company = Stamped(new Recipient { Name = "Firma A GmbH", VatIds = "DE123456789", TagIds = companyTag.Id.ToString() });
            var family = Stamped(new Recipient
            {
                Name = "Familie Mustermann", Kind = RecipientKind.Person, OtherNames = "Max Mustermann\nErika Mustermann",
                TagIds = familyTag.Id.ToString(), ProjectId = household.Id, StorageLocationId = cellar.Id,
            });
            db.AddRange(company, family);

            string Key(long userId, bool write)
            {
                var (key, prefix, hash) = ApiKeyAuthentication.NewKey();
                db.ApiKeys.Add(new ApiKey { UserId = userId, Name = "test", KeyPrefix = prefix, KeyHash = hash, CanWrite = write, CreateDate = DateTime.UtcNow, UpdateDate = DateTime.UtcNow });
                return key;
            }

            var keys = (Admin: Key(admin.Id, true), Alice: Key(alice.Id, true), Read: Key(alice.Id, false), Bob: Key(bob.Id, true));
            await db.SaveChangesAsync();
            _seededFor = site.DatabaseName;
            return _seeded = new Seeded(alice.Id, bob.Id, keys.Admin, keys.Alice, keys.Read, keys.Bob, company.Id, family.Id, companyTag.Id, familyTag.Id, household.Id, cellar.Id);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static T Stamped<T>(T entity)
        where T : BaseEntity
    {
        entity.CreateDate = entity.UpdateDate = DateTime.UtcNow;
        typeof(T).GetProperty(nameof(Document.UpdateState))?.SetValue(entity, UpdateState.Created);
        return entity;
    }

    private HttpClient Client(string key, string language = "en-US")
    {
        var client = site.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);
        return client;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode} instead of {expected}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<string> RefusedAsync(HttpResponseMessage response, HttpStatusCode status, string field)
        => (await JsonAsync(response, status)).GetProperty("errors").GetProperty(field).GetString()!;

    private static async Task<List<string?>> TitlesAsync(HttpClient client, string query)
        => (await JsonAsync(await client.GetAsync("/api/v1/documents?" + query))).GetProperty("items").EnumerateArray().Select(d => d.GetProperty("title").GetString()).Order().ToList();

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, long id, object body) => client.PatchAsync($"/api/v1/documents/{id}", JsonContent.Create(body));

    private static string? Name(JsonElement item, string property) => item.GetProperty(property) is { ValueKind: JsonValueKind.Object } o ? o.GetProperty("name").GetString() : null;

    private static List<string?> Tags(JsonElement document) => document.GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();

    private async Task<long> DocAsync(long owner, string title, ReviewState review, Action<Document, RecognitionNotes>? set = null)
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var document = Stamped(new Document
        {
            Token = Guid.NewGuid(), Title = title, OwnerId = owner, RelativePath = title + ".pdf", OriginalFileName = title + ".pdf", ReviewState = review,
            OcrState = OcrState.Done, OcrText = "Text", ContentHash = Guid.NewGuid().ToString("N"),
        });
        var notes = new RecognitionNotes();
        set?.Invoke(document, notes);
        notes.SaveTo(document);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        return document.Id;
    }

    private async Task<(Document Document, RecognitionNotes Notes)> StoredAsync(long id)
    {
        using var scope = site.Services.CreateScope();
        var document = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Documents.AsNoTracking().Include(d => d.DocumentTags).SingleAsync(d => d.Id == id);
        return (document, RecognitionNotes.Of(document));
    }

    private static RecognitionNote Found(string source, string? kind = null) => new() { Source = source, Kind = kind };

    [DbFact]
    public async Task Administrators_manage_the_recipients_and_everybody_sees_their_names()
    {
        var s = await SeedAsync();
        var admin = Client(s.AdminWrite);
        var made = await JsonAsync(await admin.PostAsJsonAsync("/api/v1/recipients", new
        {
            name = "Firma B GmbH", otherNames = new[] { "Firma B", "Firma B Handel" }, address = "Hauptstraße 1\n50667 Köln", vatIds = new[] { "DE 987 654 321" },
            ibans = new[] { "DE02120300000000202051" }, emails = new[] { "@firma-b.example" }, tagIds = new[] { s.CompanyTag }, projectId = s.Household, storageLocationId = s.Cellar,
        }), HttpStatusCode.Created);
        var id = made.GetProperty("id").GetInt64();
        Assert.Equal("company", made.GetProperty("kind").GetString());
        Assert.Equal(["Firma B", "Firma B Handel"], made.GetProperty("otherNames").EnumerateArray().Select(n => n.GetString()));
        Assert.Equal("Hauptstraße 1\n50667 Köln", made.GetProperty("address").GetString());
        Assert.Equal(["Firma A"], Tags(made));
        Assert.Equal("Haushalt", Name(made, "project"));
        Assert.Equal("Keller", Name(made, "storageLocation"));

        // only what is sent changes; an empty list and a 0 remove
        var changed = await JsonAsync(await admin.PatchAsync($"/api/v1/recipients/{id}", JsonContent.Create(new { kind = "person", ibans = Array.Empty<string>(), projectId = 0 })));
        Assert.Equal("person", changed.GetProperty("kind").GetString());
        Assert.Empty(changed.GetProperty("ibans").EnumerateArray());
        Assert.Null(Name(changed, "project"));
        Assert.Equal("Keller", Name(changed, "storageLocation"));
        Assert.Equal(1, changed.GetProperty("vatIds").GetArrayLength());

        // a mark tells one recipient only, whatever its spelling; a typo is no empty preset
        Assert.Equal("DE123456789 already belongs to Firma A GmbH.", await RefusedAsync(
            await admin.PatchAsync($"/api/v1/recipients/{id}", JsonContent.Create(new { vatIds = new[] { "DE123456789" } })), HttpStatusCode.Conflict, "vatIds"));
        await RefusedAsync(await admin.PostAsJsonAsync("/api/v1/recipients", new { name = "firma a gmbh" }), HttpStatusCode.Conflict, "name");
        await RefusedAsync(await admin.PostAsJsonAsync("/api/v1/recipients", new { kind = "person" }), HttpStatusCode.BadRequest, "name");
        await RefusedAsync(await admin.PostAsJsonAsync("/api/v1/recipients", new { name = "Verein", kind = "club" }), HttpStatusCode.BadRequest, "kind");
        await RefusedAsync(await admin.PatchAsync($"/api/v1/recipients/{id}", JsonContent.Create(new { tagIds = new[] { 999999 } })), HttpStatusCode.BadRequest, "tagIds");

        // everybody else sees who there is, not the bank accounts, and changes nothing
        var alice = Client(s.AliceWrite);
        var seen = (await JsonAsync(await alice.GetAsync("/api/v1/recipients"))).EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == id);
        Assert.Equal("Firma B GmbH", seen.GetProperty("name").GetString());
        foreach (var secret in new[] { "vatIds", "taxNumbers", "ibans", "customerNumbers", "emails", "address", "notes", "tags", "storageLocation" })
        {
            Assert.Equal(JsonValueKind.Null, seen.GetProperty(secret).ValueKind);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync("/api/v1/recipients", new { name = "Alices Firma" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PatchAsync($"/api/v1/recipients/{id}", JsonContent.Create(new { name = "Meine" }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.DeleteAsync($"/api/v1/recipients/{id}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/recipients/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/v1/recipients/{id}")).StatusCode);
        Assert.DoesNotContain((await JsonAsync(await admin.GetAsync("/api/v1/recipients"))).EnumerateArray(), r => r.GetProperty("id").GetInt64() == id);
    }

    [DbFact]
    public async Task Lists_sums_and_the_table_go_by_recipient()
    {
        var s = await SeedAsync();
        var day = new DateTime(2019, 3, 1, 0, 0, 0, DateTimeKind.Utc);   // a year of their own: the other tests leave documents in the same database
        const string Year = "from=2019-01-01&to=2019-12-31";
        await DocAsync(s.Bob, "Telefon Firma", ReviewState.Reviewed, (d, _) => (d.DocumentDate, d.RecipientId, d.GrossAmount, d.Currency) = (day, s.Company, 59.50m, "EUR"));
        await DocAsync(s.Bob, "Telefon privat", ReviewState.Reviewed, (d, _) => (d.DocumentDate, d.RecipientId, d.GrossAmount, d.Currency) = (day, s.Family, 20m, "EUR"));
        await DocAsync(s.Bob, "Werbung", ReviewState.Reviewed, (d, _) => d.DocumentDate = day);
        var bob = Client(s.BobWrite);

        Assert.Equal(["Telefon Firma"], await TitlesAsync(bob, "recipient=Firma%20A%20GmbH&" + Year));
        Assert.Equal(["Telefon privat", "Werbung"], await TitlesAsync(bob, $"recipient={s.Family}&recipient=none&{Year}"));
        await RefusedAsync(await bob.GetAsync("/api/v1/documents?recipient=Firma%20Z"), HttpStatusCode.BadRequest, "recipient");
        var item = (await JsonAsync(await bob.GetAsync("/api/v1/documents?recipient=Firma%20A%20GmbH&" + Year))).GetProperty("items")[0];
        Assert.Equal("Firma A GmbH", Name(item, "recipient"));

        var totals = await JsonAsync(await bob.GetAsync("/api/v1/documents/totals?recipient=Familie%20Mustermann&" + Year));
        Assert.Equal(20m, totals.GetProperty("currencies")[0].GetProperty("gross").GetDecimal());

        var lines = Encoding.UTF8.GetString(await (await bob.GetAsync("/api/v1/documents/export?format=csv&sort=title&" + Year)).Content.ReadAsByteArrayAsync()).TrimStart('\uFEFF').Split("\r\n");
        var column = lines[0].Split(',').ToList().IndexOf("Recipient");
        Assert.Equal("Archive no.", lines[0].Split(',')[column - 1]);
        Assert.Equal(["Firma A GmbH", "Familie Mustermann", ""], lines[1..4].Select(l => l.Split(',')[column]));
        Assert.Equal("79.50", lines[5].Split(',')[7]);   // the sum still stands under Gross
        Assert.Equal("Gross", lines[0].Split(',')[7]);
    }

    [DbFact]
    public async Task Another_recipient_brings_its_presets_and_takes_back_those_of_the_one_before()
    {
        var s = await SeedAsync();
        var alice = Client(s.AliceWrite);
        await JsonAsync(await alice.PostAsJsonAsync("/api/v1/tags", new { name = "Wichtig" }), HttpStatusCode.Created);
        var id = await DocAsync(s.Alice, "Brief im Eingang", ReviewState.Pending, (d, notes) =>
        {
            d.IsStaged = true;
            d.RecipientId = s.Company;
            d.DocumentTags.Add(Stamped(new DocumentTag { TagId = s.CompanyTag }));
            notes.Set(RecognitionField.Recipient, Found(RecognitionSource.Marks, ReasonKind.Vat));
            notes.Set(RecognitionField.Tag(s.CompanyTag), Found(RecognitionSource.Preset) with { RecipientId = s.Company });
        });

        // the tag a person adds is theirs and stays through every change
        var family = await JsonAsync(await PatchAsync(alice, id, new { recipient = "Familie Mustermann", addTags = new[] { "Wichtig" } }));
        Assert.Equal("Familie Mustermann", Name(family, "recipient"));
        Assert.Equal(["Privat", "Wichtig"], Tags(family));
        Assert.Equal("Haushalt", Name(family, "project"));
        Assert.Equal("Keller", Name(family, "storageLocation"));
        var (_, notes) = await StoredAsync(id);
        Assert.Equal(RecognitionSource.User, notes[RecognitionField.Recipient]!.Source);
        Assert.Equal((RecognitionSource.Preset, s.Family), (notes[RecognitionField.Project]!.Source, notes[RecognitionField.Project]!.RecipientId));

        var nobody = await JsonAsync(await PatchAsync(alice, id, new { recipient = (string?)null }));
        Assert.Null(Name(nobody, "recipient"));
        Assert.Equal(["Wichtig"], Tags(nobody));
        Assert.Null(Name(nobody, "project"));
        Assert.Null(Name(nobody, "storageLocation"));

        // what the same request says itself wins over the presets
        var own = await JsonAsync(await PatchAsync(alice, id, new { recipient = s.Family, project = "", removeTags = new[] { "Privat" } }));
        Assert.Equal(["Wichtig"], Tags(own));
        Assert.Null(Name(own, "project"));
        Assert.Equal("Keller", Name(own, "storageLocation"));

        await RefusedAsync(await PatchAsync(alice, id, new { recipient = "Gibt es nicht", createNames = true }), HttpStatusCode.BadRequest, "recipient");

        // in the archive a recipient is only the recipient
        var filed = await DocAsync(s.Alice, "Brief im Archiv", ReviewState.Reviewed);
        var changed = await JsonAsync(await PatchAsync(alice, filed, new { recipient = "Familie Mustermann" }));
        Assert.Equal("Familie Mustermann", Name(changed, "recipient"));
        Assert.Empty(Tags(changed));
        Assert.Null(Name(changed, "project"));
    }

    [DbFact]
    public async Task What_a_person_changes_is_theirs_and_confirming_confirms_what_they_were_shown()
    {
        var s = await SeedAsync();
        var alice = Client(s.AliceWrite);
        void Recognised(Document d, RecognitionNotes notes)
        {
            (d.RecipientId, d.DocumentDate, d.InvoiceNumber, d.GrossAmount, d.Currency, d.IsAutoFiled) = (s.Company, new DateTime(2026, 6, 5, 0, 0, 0, DateTimeKind.Utc), "4711", 119m, "EUR", true);
            foreach (var field in new[] { RecognitionField.Recipient, RecognitionField.Date, RecognitionField.Number, RecognitionField.Amount })
            {
                notes.Set(field, Found(RecognitionSource.Text));
            }
        }

        // an older client sends the date it shows, another title and an amount, and does not know recipients
        var id = await DocAsync(s.Alice, "scan0001", ReviewState.Pending, Recognised);
        await JsonAsync(await PatchAsync(alice, id, new { title = "Rechnung Juni", date = "2026-06-05", gross = 120 }));
        var (stored, notes) = await StoredAsync(id);
        Assert.False(stored.IsAutoFiled);
        Assert.Equal((RecognitionSource.User, true), (notes[RecognitionField.Title]!.Source, notes[RecognitionField.Title]!.Confirmed));
        Assert.Equal(RecognitionSource.User, notes[RecognitionField.Amount]!.Source);
        Assert.Equal((RecognitionSource.Text, false), (notes[RecognitionField.Date]!.Source, notes[RecognitionField.Date]!.Confirmed));

        Assert.Equal("reviewed", (await JsonAsync(await PatchAsync(alice, id, new { review = "reviewed" }))).GetProperty("review").GetString());
        (_, notes) = await StoredAsync(id);
        Assert.Equal((RecognitionSource.Text, true), (notes[RecognitionField.Date]!.Source, notes[RecognitionField.Date]!.Confirmed));
        Assert.True(notes[RecognitionField.Number]!.Confirmed);
        Assert.False(notes[RecognitionField.Recipient]!.Confirmed);   // nobody was shown it

        // a client that names the recipient it shows confirms it
        var named = await DocAsync(s.Alice, "scan0002", ReviewState.Pending, Recognised);
        await JsonAsync(await PatchAsync(alice, named, new { recipient = s.Company, review = "reviewed" }));
        (_, notes) = await StoredAsync(named);
        Assert.Equal((RecognitionSource.Text, true), (notes[RecognitionField.Recipient]!.Source, notes[RecognitionField.Recipient]!.Confirmed));

        // a program that only keeps a tag on a document (paid) has not looked at what it is
        var paid = await DocAsync(s.Alice, "scan0003", ReviewState.Reviewed, Recognised);
        await JsonAsync(await PatchAsync(alice, paid, new { addTags = new[] { "Privat" } }));
        Assert.True((await StoredAsync(paid)).Document.IsAutoFiled);
    }

    [DbFact]
    public async Task The_suggestions_give_the_reasons_and_no_title_the_person_may_not_see()
    {
        var s = await SeedAsync();
        var bobs = await DocAsync(s.Bob, "Bobs Kündigung", ReviewState.Reviewed);
        var own = await DocAsync(s.Alice, "Rechnung Mai", ReviewState.Reviewed);
        Task<long> Like(long similar) => DocAsync(s.Alice, "Rechnung wie " + similar, ReviewState.Pending, (d, notes) =>
        {
            d.OcrText = "Muster Energie GmbH · Hauptstraße 1 · 50667 Köln\nFirma A GmbH\nRechnung vom 14.03.2026";
            d.RecipientId = s.Company;
            d.DocumentTags.Add(Stamped(new DocumentTag { TagId = s.CompanyTag }));
            notes.Set(RecognitionField.Recipient, new RecognitionNote { Source = RecognitionSource.Marks, Kind = ReasonKind.Vat, Value = "DE123456789" });
            notes.Set(RecognitionField.Type, new RecognitionNote
            {
                Source = RecognitionSource.Learned, Kind = ReasonKind.Similar, DocumentId = similar, Count = 4, Percent = 82, Identifiers = ["iban"], Unsure = true,
            });
            notes.Set(RecognitionField.Tag(s.CompanyTag), Found(RecognitionSource.Preset) with { RecipientId = s.Company });
            notes.Set(RecognitionField.Tag(s.FamilyTag), RecognitionNote.ByUser);   // taken off by hand: explains nothing
        });

        var answer = await JsonAsync(await Client(s.AliceRead).GetAsync($"/api/v1/documents/{await Like(bobs)}/suggestions"));
        Assert.Equal("Firma A GmbH", Name(answer, "recipient"));
        Assert.Equal(["Muster Energie GmbH"], answer.GetProperty("correspondents").EnumerateArray().Select(n => n.GetString()));   // not the company the letter is for
        var reasons = answer.GetProperty("reasons").EnumerateArray().ToDictionary(r => r.GetProperty("field").GetString()!);
        Assert.Equal(["recipient", "tag:" + s.CompanyTag, "type"], reasons.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(("marks", "vat", "DE123456789", false),
            (reasons["recipient"].GetProperty("source").GetString(), reasons["recipient"].GetProperty("kind").GetString(), reasons["recipient"].GetProperty("value").GetString(), reasons["recipient"].GetProperty("unsure").GetBoolean()));
        Assert.True(reasons["type"].GetProperty("unsure").GetBoolean());
        Assert.False(reasons["type"].GetProperty("confirmed").GetBoolean());
        Assert.Equal(82, reasons["type"].GetProperty("percent").GetInt32());
        Assert.Null(Name(reasons["type"], "similarDocument"));
        Assert.DoesNotContain("Kündigung", answer.ToString());
        Assert.Equal("Firma A GmbH", Name(reasons["tag:" + s.CompanyTag], "recipient"));

        var open = await JsonAsync(await Client(s.AliceRead).GetAsync($"/api/v1/documents/{await Like(own)}/suggestions"));
        Assert.Equal("Rechnung Mai", Name(open.GetProperty("reasons").EnumerateArray().Single(r => r.GetProperty("field").GetString() == "type"), "similarDocument"));
    }

    [DbFact]
    public async Task An_upload_says_for_whom_it_is()
    {
        var s = await SeedAsync();
        var alice = Client(s.AliceWrite);
        MultipartFormDataContent Upload(string recipient) => new()
        {
            { new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.4 " + Guid.NewGuid())), "file", "scan0001.pdf" },
            { new StringContent(recipient), "recipient" }, { new StringContent("Mietvertrag"), "title" }, { new StringContent("true"), "createNames" },
        };

        var uploaded = await JsonAsync(await alice.PostAsync("/api/v1/documents", Upload("Familie Mustermann")), HttpStatusCode.Created);
        var id = uploaded.GetProperty("documents")[0].GetProperty("id").GetInt64();
        Assert.Equal("Familie Mustermann", Name(await JsonAsync(await alice.GetAsync($"/api/v1/documents/{id}")), "recipient"));
        var (_, notes) = await StoredAsync(id);
        Assert.Equal(RecognitionSource.User, notes[RecognitionField.Recipient]!.Source);
        Assert.Equal(RecognitionSource.User, notes[RecognitionField.Title]!.Source);

        await RefusedAsync(await alice.PostAsync("/api/v1/documents", Upload("Neue Firma")), HttpStatusCode.BadRequest, "recipient");
    }

    [DbFact]
    public async Task An_assistant_lists_the_recipients_and_searches_by_them()
    {
        var s = await SeedAsync();
        await DocAsync(s.Alice, "Versicherung der Firma", ReviewState.Reviewed, (d, _) => d.RecipientId = s.Company);

        async Task<string> CallAsync(string tool, object arguments)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } }),
            };
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
            var text = await (await Client(s.AliceRead).SendAsync(request)).Content.ReadAsStringAsync();
            var json = text.TrimStart().StartsWith('{') ? text : string.Join("\n", text.Split('\n').Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l[5..]));
            return JsonDocument.Parse(json).RootElement.GetProperty("result").GetProperty("content").EnumerateArray().Aggregate(string.Empty, (all, c) => all + c.GetProperty("text").GetString());
        }

        Assert.Contains("Familie Mustermann", await CallAsync("list_recipients", new { }));
        var found = JsonDocument.Parse(await CallAsync("search_documents", new { recipient = new[] { "Firma A GmbH" }, query = "Versicherung" })).RootElement;
        Assert.Equal(1, found.GetProperty("total").GetInt32());
        Assert.Contains("There is no recipient", await CallAsync("invoice_totals", new { recipient = new[] { "Firma Z" } }));
    }
}
