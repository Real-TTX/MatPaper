using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MatPaper.Api;
using MatPaper.Configuration;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Barcodes;
using MatPaper.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatPaper.Tests;

/// <summary>
/// What a full client (ThixPaper) does through the API, with the rules of the pages: the lists as the browser shows them and what left them, the inbox
/// (ignore, restore, confirm into a location, analyse, process, suggestions), delete and block, the bin, the names, the public links, the upload with its
/// filing, the archive numbers – and the refusals (a read key, someone else's document, a non-administrator on an administrator's endpoint).
/// </summary>
public sealed class PaperApiClientTests(PaperFactory site) : IClassFixture<PaperFactory>
{
    private const string Password = "Client-Passw0rd!";

    private sealed record Seeded(
        long Alice, long Bob, long Admin, string AliceWrite, string AliceRead, string BobWrite, string AdminWrite, long Location, long Stadtwerke, string LocationRoot);

    private static Seeded? _seeded;
    private static string? _seededFor;
    private static readonly SemaphoreSlim Gate = new(1, 1);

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
            var alice = await signIn.CreateUserAsync("alice3", "Alice", null, Password, "User", isActive: true, actingUserId: null);
            var bob = await signIn.CreateUserAsync("bob3", "Bob", null, Password, "User", isActive: true, actingUserId: null);
            var admin = await db.Users.SingleAsync(u => u.Username == PaperFactory.AdminUser);
            var now = DateTime.UtcNow;

            // inside the data folder of the factory, which goes with it
            var root = Path.Combine(site.DataFolder, "locations", "archiv");
            Directory.CreateDirectory(root);
            var location = new StorageLocation
            {
                Name = "Archiv", Kind = StorageKind.Local, RootPath = root, PathTemplate = "{Year}/{Title}", IsDefault = true,
                CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created,
            };
            var spare = new StorageLocation
            {
                Name = "Keller", Kind = StorageKind.Local, RootPath = root + "-keller", PathTemplate = "{Title}", CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created,
            };
            var stadtwerke = new Correspondent { Name = "Stadtwerke Köln", CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created };
            db.AddRange(location, spare, stadtwerke);
            await db.SaveChangesAsync();

            string Key(long userId, bool write)
            {
                var (key, prefix, hash) = ApiKeyAuthentication.NewKey();
                db.ApiKeys.Add(new ApiKey { UserId = userId, Name = "client", KeyPrefix = prefix, KeyHash = hash, CanWrite = write, CreateDate = now, UpdateDate = now });
                return key;
            }

            var seeded = new Seeded(alice.Id, bob.Id, admin.Id, Key(alice.Id, true), Key(alice.Id, false), Key(bob.Id, true), Key(admin.Id, true), location.Id, stadtwerke.Id, root);
            await db.SaveChangesAsync();
            _seededFor = site.DatabaseName;
            return _seeded = seeded;
        }
        finally
        {
            Gate.Release();
        }
    }

    private HttpClient Client(string key)
    {
        var client = site.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.Content.Headers.ContentType?.MediaType == "application/json", $"Not JSON ({response.StatusCode}): {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<JsonElement> OkAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var json = await JsonAsync(response);
        Assert.True(response.StatusCode == expected, $"{response.StatusCode} instead of {expected}: {json}");
        return json;
    }

    private static async Task<List<long>> IdsAsync(HttpClient client, string url)
    {
        var page = await OkAsync(await client.GetAsync(url));
        return page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()).ToList();
    }

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, long id, object body) => client.PatchAsync($"/api/v1/documents/{id}", JsonContent.Create(body));

    private static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string? field = null)
    {
        Assert.Equal(status, response.StatusCode);
        var errors = (await JsonAsync(response)).GetProperty("errors");
        if (field is not null)
        {
            Assert.True(errors.TryGetProperty(field, out _), $"No error at {field}: {errors}");
        }
    }

    /// <summary>A document of <paramref name="owner"/>: confirmed, read, with a hash of its own, unless <paramref name="set"/> says otherwise.</summary>
    private async Task<long> DocAsync(long owner, string title, Action<Document>? set = null)
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var document = new Document
        {
            Token = Guid.NewGuid(), Title = title, OwnerId = owner, RelativePath = title + ".pdf", OriginalFileName = title + ".pdf", ReviewState = ReviewState.Reviewed,
            CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created, OcrState = OcrState.Done, OcrText = "Text", ContentHash = Guid.NewGuid().ToString("N"),
        };
        set?.Invoke(document);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        return document.Id;
    }

    private async Task DbAsync(Func<AppDbContext, Task> work)
    {
        using var scope = site.Services.CreateScope();
        await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private async Task<T> DbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        using var scope = site.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task ShareAsync(long documentId, long userId, bool canEdit) => DbAsync(async db =>
    {
        var now = DateTime.UtcNow;
        db.DocumentShares.Add(new DocumentShare { DocumentId = documentId, UserId = userId, CanEdit = canEdit, CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created });
        await db.SaveChangesAsync();
    });

    private static MultipartFormDataContent Upload(byte[] content, string name, params (string Field, string Value)[] fields)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(content), "file", name } };
        foreach (var (field, value) in fields)
        {
            form.Add(new StringContent(value), field);
        }

        return form;
    }

    [DbFact]
    public async Task A_document_tells_its_processing_owner_location_and_what_the_person_may_do()
    {
        var s = await SeedAsync();
        var own = await DocAsync(s.Alice, "Eigenes", d => d.StorageLocationId = s.Location);
        var deferred = await DocAsync(s.Alice, "Gefunden", d => { d.OcrState = OcrState.Deferred; d.ReviewState = ReviewState.Pending; d.Origin = DocumentOrigin.StorageScan; });
        var queued = await DocAsync(s.Alice, "Wartet", d => d.OcrState = OcrState.Pending);
        var bobs = await DocAsync(s.Bob, "Bobs Brief");
        await ShareAsync(bobs, s.Alice, canEdit: false);

        var client = Client(s.AliceRead);
        var item = await OkAsync(await client.GetAsync($"/api/v1/documents/{own}"));
        Assert.Equal("done", item.GetProperty("processing").GetString());
        Assert.Equal(s.Location, item.GetProperty("storageLocation").GetProperty("id").GetInt64());
        Assert.Equal("Archiv", item.GetProperty("storageLocation").GetProperty("name").GetString());
        Assert.Equal("Alice", item.GetProperty("owner").GetProperty("name").GetString());
        Assert.True(item.GetProperty("canEdit").GetBoolean());
        Assert.True(item.GetProperty("isOwner").GetBoolean());
        Assert.False(item.GetProperty("isCommon").GetBoolean());
        Assert.False(item.GetProperty("deleted").GetBoolean());

        Assert.Equal("deferred", (await OkAsync(await client.GetAsync($"/api/v1/documents/{deferred}"))).GetProperty("processing").GetString());
        Assert.Equal("queued", (await OkAsync(await client.GetAsync($"/api/v1/documents/{queued}"))).GetProperty("processing").GetString());

        // Bob's document, shared to read: Alice sees it, may not change it, is not its owner
        var shared = await OkAsync(await client.GetAsync($"/api/v1/documents/{bobs}"));
        Assert.False(shared.GetProperty("canEdit").GetBoolean());
        Assert.False(shared.GetProperty("isOwner").GetBoolean());
        Assert.Equal(JsonValueKind.Null, shared.GetProperty("storageLocation").ValueKind);

        // the list says the same, per document
        var listed = (await OkAsync(await client.GetAsync("/api/v1/documents?pageSize=500"))).GetProperty("items").EnumerateArray().ToList();
        Assert.False(listed.Single(i => i.GetProperty("id").GetInt64() == bobs).GetProperty("canEdit").GetBoolean());
        Assert.True(listed.Single(i => i.GetProperty("id").GetInt64() == own).GetProperty("canEdit").GetBoolean());

        // an administrator may do everything
        var asAdmin = await OkAsync(await Client(s.AdminWrite).GetAsync($"/api/v1/documents/{bobs}"));
        Assert.True(asAdmin.GetProperty("canEdit").GetBoolean());
        Assert.True(asAdmin.GetProperty("isOwner").GetBoolean());
    }

    [DbFact]
    public async Task The_web_view_lists_the_inbox_as_the_inbox_page_does()
    {
        var s = await SeedAsync();
        var mine = await DocAsync(s.Alice, "Mein Eingang", d => d.ReviewState = ReviewState.Pending);
        var found = await DocAsync(s.Alice, "Gefundene Datei", d => { d.ReviewState = ReviewState.Pending; d.Origin = DocumentOrigin.StorageScan; d.IsStaged = false; });
        var common = await DocAsync(s.Bob, "Gemeinsamer Eingang", d => { d.ReviewState = ReviewState.Pending; d.IsCommon = true; });
        var sharedPending = await DocAsync(s.Bob, "Geteilt und offen", d => d.ReviewState = ReviewState.Pending);
        await ShareAsync(sharedPending, s.Alice, canEdit: true);
        var bobsOwn = await DocAsync(s.Bob, "Bobs Eingang", d => d.ReviewState = ReviewState.Pending);

        var alice = Client(s.AliceRead);
        var inbox = await IdsAsync(alice, "/api/v1/documents?view=web&review=pending&pageSize=500");
        Assert.Contains(mine, inbox);
        Assert.Contains(found, inbox);
        Assert.Contains(common, inbox);
        Assert.DoesNotContain(sharedPending, inbox);  // shared, not hers: the inbox page does not list it
        Assert.DoesNotContain(bobsOwn, inbox);

        // without view=web: everything pending she may see (as before)
        var old = await IdsAsync(alice, "/api/v1/documents?review=pending&pageSize=500");
        Assert.Contains(sharedPending, old);

        // the archive of the web hides files a storage search merely found
        var archive = await IdsAsync(alice, "/api/v1/documents?view=web&pageSize=500");
        Assert.DoesNotContain(found, archive);
        Assert.Contains(mine, archive);

        // allOwners is an administrator's: ignored for Alice, every owner's inbox for the administrator
        Assert.DoesNotContain(bobsOwn, await IdsAsync(alice, "/api/v1/documents?view=web&review=pending&allOwners=true&pageSize=500"));
        var admin = Client(s.AdminWrite);
        var adminInbox = await IdsAsync(admin, "/api/v1/documents?view=web&review=pending&pageSize=500");
        Assert.Contains(common, adminInbox);
        Assert.DoesNotContain(bobsOwn, adminInbox);
        var everyOwner = await IdsAsync(admin, "/api/v1/documents?view=web&review=pending&allOwners=true&pageSize=500");
        Assert.Contains(bobsOwn, everyOwner);
        Assert.Contains(mine, everyOwner);

        await AssertRefusedAsync(await alice.GetAsync("/api/v1/documents?view=browser"), HttpStatusCode.BadRequest, "view");
    }

    [DbFact]
    public async Task Ignore_and_restore_as_in_the_inbox()
    {
        var s = await SeedAsync();
        var found = await DocAsync(s.Alice, "Wegwinken", d => { d.ReviewState = ReviewState.Pending; d.Origin = DocumentOrigin.StorageScan; });
        var staged = await DocAsync(s.Alice, "Im Zwischenspeicher", d => { d.ReviewState = ReviewState.Pending; d.IsStaged = true; });
        var reviewed = await DocAsync(s.Alice, "Bestätigt");
        var bobs = await DocAsync(s.Bob, "Bobs Fund", d => { d.ReviewState = ReviewState.Pending; d.Origin = DocumentOrigin.StorageScan; });
        var client = Client(s.AliceWrite);

        Assert.Equal(HttpStatusCode.Forbidden, (await PatchAsync(Client(s.AliceRead), found, new { review = "ignored" })).StatusCode);
        var ignored = await OkAsync(await PatchAsync(client, found, new { review = "ignored" }));
        Assert.Equal("ignored", ignored.GetProperty("review").GetString());
        Assert.False(ignored.GetProperty("isStaged").GetBoolean(), "a found file is not staged: it may be ignored");
        Assert.Contains(found, await IdsAsync(client, "/api/v1/documents?view=web&review=ignored"));
        Assert.DoesNotContain(found, await IdsAsync(client, "/api/v1/documents?view=web&review=pending&pageSize=500"));

        // an ignored one is not confirmed before it is back
        await AssertRefusedAsync(await PatchAsync(client, found, new { review = "reviewed" }), HttpStatusCode.Conflict, "review");
        var back = await OkAsync(await PatchAsync(client, found, new { review = "pending" }));
        Assert.Equal("pending", back.GetProperty("review").GetString());

        // a staged file cannot be ignored (it would stay in the staging area forever), nor a confirmed document
        Assert.True((await OkAsync(await client.GetAsync($"/api/v1/documents/{staged}"))).GetProperty("isStaged").GetBoolean(), "the client knows beforehand");
        await AssertRefusedAsync(await PatchAsync(client, staged, new { review = "ignored" }), HttpStatusCode.Conflict, "review");
        await AssertRefusedAsync(await PatchAsync(client, reviewed, new { review = "ignored" }), HttpStatusCode.Conflict, "review");
        Assert.Equal(HttpStatusCode.NotFound, (await PatchAsync(client, bobs, new { review = "ignored" })).StatusCode);
        await AssertRefusedAsync(await PatchAsync(client, found, new { review = "gone" }), HttpStatusCode.BadRequest, "review");
    }

    [DbFact]
    public async Task Confirming_files_into_the_chosen_location_and_reads_a_found_file()
    {
        var s = await SeedAsync();
        var client = Client(s.AliceWrite);

        // an upload waits in the staging area; confirmed, it lands in the location that was chosen
        var uploaded = await OkAsync(await client.PostAsync("/api/v1/documents", Upload(Encoding.UTF8.GetBytes("%PDF-1.4 " + Guid.NewGuid()), "Bestaetigen.pdf")),
            HttpStatusCode.Created);
        var id = uploaded.GetProperty("documents")[0].GetProperty("id").GetInt64();
        await DbAsync(async db => await db.Documents.Where(d => d.Id == id).ExecuteUpdateAsync(u => u.SetProperty(d => d.OcrState, OcrState.Done)));
        var spare = await DbAsync(db => db.StorageLocations.Where(l => l.Name == "Keller").Select(l => l.Id).SingleAsync());

        await AssertRefusedAsync(await PatchAsync(client, id, new { review = "reviewed", storageLocation = 999999 }), HttpStatusCode.BadRequest, "storageLocation");
        await AssertRefusedAsync(await PatchAsync(client, id, new { review = "reviewed", filingMode = "move" }), HttpStatusCode.BadRequest, "filingMode");
        await AssertRefusedAsync(await PatchAsync(client, id, new { filingMode = "refile" }), HttpStatusCode.BadRequest, "filingMode");

        var filed = await OkAsync(await PatchAsync(client, id, new { review = "reviewed", storageLocation = spare }));
        Assert.Equal("reviewed", filed.GetProperty("review").GetString());
        Assert.Equal(spare, filed.GetProperty("storageLocation").GetProperty("id").GetInt64());
        var stored = await DbAsync(db => db.Documents.AsNoTracking().SingleAsync(d => d.Id == id));
        Assert.False(stored.IsStaged);
        Assert.True(File.Exists(Path.Combine(s.LocationRoot + "-keller", stored.RelativePath)), stored.RelativePath);

        // a storage location without confirming is only for a file in the staging area
        await AssertRefusedAsync(await PatchAsync(client, id, new { storageLocation = s.Location }), HttpStatusCode.BadRequest, "storageLocation");

        // a found file nobody has read is kept where it lies and read now
        var found = await DocAsync(s.Alice, "Fund im Archiv", d =>
        {
            d.ReviewState = ReviewState.Pending; d.Origin = DocumentOrigin.StorageScan; d.OcrState = OcrState.Deferred; d.StorageLocationId = s.Location; d.RelativePath = "alt/fund.pdf";
        });
        var kept = await OkAsync(await PatchAsync(client, found, new { review = "reviewed", filingMode = "keep" }));
        Assert.Equal("reviewed", kept.GetProperty("review").GetString());
        Assert.Equal("queued", kept.GetProperty("processing").GetString());
        Assert.Equal("alt/fund.pdf", (await DbAsync(db => db.Documents.AsNoTracking().SingleAsync(d => d.Id == found))).RelativePath);
    }

    [DbFact]
    public async Task Storage_locations_list_the_default_first()
    {
        var s = await SeedAsync();
        var locations = await OkAsync(await Client(s.AliceRead).GetAsync("/api/v1/storage-locations"));
        var first = locations[0];
        Assert.Equal(s.Location, first.GetProperty("id").GetInt64());
        Assert.True(first.GetProperty("isDefault").GetBoolean());
        Assert.Equal("local", first.GetProperty("kind").GetString());
        Assert.Contains(locations.EnumerateArray(), l => l.GetProperty("name").GetString() == "Keller");
    }

    [DbFact]
    public async Task Process_analyze_and_suggestions_follow_the_inbox_and_the_document_page()
    {
        var s = await SeedAsync();
        var deferred = await DocAsync(s.Alice, "Noch nicht gelesen", d => { d.OcrState = OcrState.Deferred; d.ReviewState = ReviewState.Pending; d.Origin = DocumentOrigin.StorageScan; });
        var client = Client(s.AliceWrite);

        Assert.Equal(HttpStatusCode.Forbidden, (await Client(s.AliceRead).PostAsync($"/api/v1/documents/{deferred}/process", null)).StatusCode);
        var started = await OkAsync(await client.PostAsync($"/api/v1/documents/{deferred}/process", null));
        Assert.Equal("queued", started.GetProperty("processing").GetString());
        await AssertRefusedAsync(await client.PostAsync($"/api/v1/documents/{deferred}/process", null), HttpStatusCode.Conflict, "processing");

        // the text names the Stadtwerke Köln (a correspondent that exists) and a company that does not exist yet
        var letter = await DocAsync(s.Alice, "Abrechnung", d => d.OcrText = "Muster Energie GmbH · Hauptstraße 1 · 50667 Köln\nStadtwerke Köln GmbH\nRechnung vom 14.03.2025");
        var suggestions = await OkAsync(await Client(s.AliceRead).GetAsync($"/api/v1/documents/{letter}/suggestions"));
        Assert.Equal(s.Stadtwerke, suggestions.GetProperty("existingCorrespondent").GetProperty("id").GetInt64());
        Assert.Contains(suggestions.GetProperty("correspondents").EnumerateArray(), n => n.GetString() == "Muster Energie GmbH");
        Assert.DoesNotContain(suggestions.GetProperty("correspondents").EnumerateArray(), n => n.GetString()!.StartsWith("Stadtwerke", StringComparison.Ordinal));
        Assert.Equal(JsonValueKind.Null, suggestions.GetProperty("archiveSerialNumber").ValueKind);   // archive numbers are off
        Assert.Equal(HttpStatusCode.NotFound, (await Client(s.BobWrite).GetAsync($"/api/v1/documents/{letter}/suggestions")).StatusCode);

        // "Reanalyze": the empty fields are filled from the text
        var analyzed = await OkAsync(await client.PostAsync($"/api/v1/documents/{letter}/analyze", JsonContent.Create(new { overwrite = false })));
        Assert.Equal(s.Stadtwerke, analyzed.GetProperty("correspondent").GetProperty("id").GetInt64());
        Assert.Equal("2025-03-14", analyzed.GetProperty("date").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/documents/{letter}/analyze", null)).StatusCode);   // the body may be left out
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(s.AliceRead).PostAsync($"/api/v1/documents/{letter}/analyze", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client(s.BobWrite).PostAsync($"/api/v1/documents/{letter}/analyze", null)).StatusCode);
    }

    [DbFact]
    public async Task Delete_and_block_puts_the_content_on_the_blocklist_of_the_administrators()
    {
        var s = await SeedAsync();
        var alice = Client(s.AliceWrite);
        var content = Encoding.UTF8.GetBytes("%PDF-1.4 blocked " + Guid.NewGuid());
        var created = await OkAsync(await alice.PostAsync("/api/v1/documents", Upload(content, "Werbung.pdf")), HttpStatusCode.Created);
        var id = created.GetProperty("documents")[0].GetProperty("id").GetInt64();

        // only the owner (or an administrator) deletes, with a key that may write
        Assert.Equal(HttpStatusCode.NotFound, (await Client(s.BobWrite).DeleteAsync($"/api/v1/documents/{id}?block=true")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(s.AliceRead).DeleteAsync($"/api/v1/documents/{id}?block=true")).StatusCode);
        var bobsShared = await DocAsync(s.Bob, "Bob teilt");
        await ShareAsync(bobsShared, s.Alice, canEdit: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.DeleteAsync($"/api/v1/documents/{bobsShared}?block=true")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync($"/api/v1/documents/{id}?block=true")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.GetAsync($"/api/v1/documents/{id}")).StatusCode);

        // the blocklist is the administrators' (System)
        await AssertRefusedAsync(await Client(s.AliceRead).GetAsync("/api/v1/blocklist"), HttpStatusCode.Forbidden);
        var admin = Client(s.AdminWrite);
        var hash = await DbAsync(db => db.Documents.Where(d => d.Id == id).Select(d => d.ContentHash).SingleAsync());
        var entry = (await OkAsync(await admin.GetAsync("/api/v1/blocklist"))).EnumerateArray().Single(b => b.GetProperty("contentHash").GetString() == hash);
        Assert.Equal("Werbung", entry.GetProperty("name").GetString());
        Assert.Equal("Werbung.pdf", entry.GetProperty("originalFileName").GetString());
        Assert.Equal(s.Alice, entry.GetProperty("owner").GetProperty("id").GetInt64());

        // an import skips the content now; a person uploading it again means it, as in the browser
        using (var scope = site.Services.CreateScope())
        {
            var ingest = scope.ServiceProvider.GetRequiredService<DocumentIngestService>();
            var imported = await ingest.IngestFileAsync(new MemoryStream(content), "Werbung.pdf", null, null, null, null, [], s.Alice, CancellationToken.None,
                origin: DocumentOrigin.ImportFolder);
            Assert.Equal(IngestStatus.Blocked, imported.Items.Single().Result.Status);
        }

        var again = await OkAsync(await alice.PostAsync("/api/v1/documents", Upload(content, "Werbung.pdf")), HttpStatusCode.Created);
        Assert.Equal("created", again.GetProperty("documents")[0].GetProperty("status").GetString());

        // released by an administrator: an import takes it again
        var entryId = entry.GetProperty("id").GetInt64();
        await AssertRefusedAsync(await Client(s.BobWrite).DeleteAsync($"/api/v1/blocklist/{entryId}"), HttpStatusCode.Forbidden);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/blocklist/{entryId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/v1/blocklist/{entryId}")).StatusCode);
    }

    [DbFact]
    public async Task The_bin_lists_and_restores_as_the_web_bin_does()
    {
        var s = await SeedAsync();
        var alice = Client(s.AliceWrite);
        var numbered = await DocAsync(s.Alice, "Mit Nummer im Papierkorb", d => d.SetArchiveNumber(new ArchiveNumber("ASN", 4711)));
        var stagedGone = await DocAsync(s.Alice, "Hochgeladen und gelöscht", d => { d.IsStaged = true; d.ReviewState = ReviewState.Pending; });
        var bobsShared = await DocAsync(s.Bob, "Bobs Papierkorb");
        await ShareAsync(bobsShared, s.Alice, canEdit: true);

        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync($"/api/v1/documents/{numbered}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync($"/api/v1/documents/{stagedGone}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Client(s.BobWrite).DeleteAsync($"/api/v1/documents/{bobsShared}")).StatusCode);

        // the bin shows what the person sees, deleted
        var bin = (await OkAsync(await alice.GetAsync("/api/v1/documents?review=deleted&pageSize=500"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(bin, i => i.GetProperty("id").GetInt64() == numbered && i.GetProperty("deleted").GetBoolean());
        Assert.Contains(bin, i => i.GetProperty("id").GetInt64() == bobsShared);
        Assert.DoesNotContain(numbered, await IdsAsync(alice, "/api/v1/documents?pageSize=500"));

        // meanwhile its number went to another document
        await DocAsync(s.Alice, "Hat die Nummer jetzt", d => d.SetArchiveNumber(new ArchiveNumber("ASN", 4711)));

        Assert.Equal(HttpStatusCode.Forbidden, (await Client(s.AliceRead).PostAsync($"/api/v1/documents/{numbered}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client(s.BobWrite).PostAsync($"/api/v1/documents/{numbered}/restore", null)).StatusCode);
        await AssertRefusedAsync(await alice.PostAsync($"/api/v1/documents/{bobsShared}/restore", null), HttpStatusCode.Forbidden);   // Bob's to restore

        var restored = await OkAsync(await alice.PostAsync($"/api/v1/documents/{numbered}/restore", null));
        Assert.False(restored.GetProperty("deleted").GetBoolean());
        Assert.Equal(JsonValueKind.Null, restored.GetProperty("archiveSerialNumber").ValueKind);
        Assert.Equal(HttpStatusCode.OK, (await alice.GetAsync($"/api/v1/documents/{numbered}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.PostAsync($"/api/v1/documents/{numbered}/restore", null)).StatusCode);   // not in the bin any more

        // a staged document lost its file with it
        await AssertRefusedAsync(await alice.PostAsync($"/api/v1/documents/{stagedGone}/restore", null), HttpStatusCode.Conflict, "id");
    }

    [DbFact]
    public async Task Removed_names_the_documents_that_left_the_view()
    {
        var s = await SeedAsync();
        var alice = Client(s.AliceRead);
        var deleted = await DocAsync(s.Alice, "Wird gelöscht");
        var shared = await DocAsync(s.Bob, "Freigabe endet");
        await ShareAsync(shared, s.Alice, canEdit: false);
        var common = await DocAsync(s.Bob, "Gemeinsam bis jetzt", d => d.IsCommon = true);
        var project = await DbAsync(async db =>
        {
            var now = DateTime.UtcNow;
            var p = new Project { Name = "Bobs Projekt", OwnerId = s.Bob, CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created };
            db.Projects.Add(p);
            await db.SaveChangesAsync();
            db.ProjectShares.Add(new ProjectShare { ProjectId = p.Id, UserId = s.Alice, CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created });
            await db.SaveChangesAsync();
            return p.Id;
        });
        var inProject = await DocAsync(s.Bob, "Im Projekt", d => d.ProjectId = project);
        var leavesInbox = await DocAsync(s.Alice, "Fund wird ignoriert", d => { d.ReviewState = ReviewState.Pending; d.Origin = DocumentOrigin.StorageScan; });
        var stays = await DocAsync(s.Alice, "Bleibt");

        var visible = await IdsAsync(alice, "/api/v1/documents?pageSize=500");
        Assert.Contains(shared, visible);
        Assert.Contains(common, visible);
        Assert.Contains(inProject, visible);

        await Task.Delay(50);
        var since = DateTime.UtcNow;
        await Task.Delay(50);

        Assert.Equal(HttpStatusCode.NoContent, (await Client(s.AliceWrite).DeleteAsync($"/api/v1/documents/{deleted}")).StatusCode);
        Assert.Equal("ignored", (await OkAsync(await PatchAsync(Client(s.AliceWrite), leavesInbox, new { review = "ignored" }))).GetProperty("review").GetString());
        await DbAsync(async db =>
        {
            // Bob ends the share, takes his document out of the common area and ends the share of his project, as on his pages
            var share = await db.DocumentShares.SingleAsync(x => x.DocumentId == shared && x.UserId == s.Alice);
            share.UpdateState = UpdateState.Deleted;
            share.UpdateDate = DateTime.UtcNow;
            (await db.Documents.SingleAsync(d => d.Id == common)).IsCommon = false;
            var projectShare = await db.ProjectShares.SingleAsync(x => x.ProjectId == project && x.UserId == s.Alice);
            projectShare.UpdateState = UpdateState.Deleted;
            await db.SaveChangesAsync();
        });

        var stamp = Uri.EscapeDataString(since.ToString("O"));
        var removed = await OkAsync(await alice.GetAsync($"/api/v1/documents/removed?since={stamp}"));
        var ids = removed.GetProperty("ids").EnumerateArray().Select(i => i.GetInt64()).ToList();
        Assert.Contains(deleted, ids);       // into the bin
        Assert.Contains(shared, ids);        // the share ended
        Assert.Contains(common, ids);        // out of the common area
        Assert.Contains(inProject, ids);     // the share of the project ended
        Assert.Contains(leavesInbox, ids);   // ignored: not in the archive any more
        Assert.DoesNotContain(stays, ids);
        Assert.True(removed.GetProperty("until").GetDateTime() >= since);

        // the inbox of the web view: the ignored file left it
        var inbox = await OkAsync(await alice.GetAsync($"/api/v1/documents/removed?since={stamp}&view=web&review=pending"));
        Assert.Contains(inbox.GetProperty("ids").EnumerateArray(), i => i.GetInt64() == leavesInbox);

        // Bob saw none of it go
        var bob = await OkAsync(await Client(s.BobWrite).GetAsync($"/api/v1/documents/removed?since={stamp}"));
        Assert.DoesNotContain(bob.GetProperty("ids").EnumerateArray(), i => i.GetInt64() == shared || i.GetInt64() == common);

        await AssertRefusedAsync(await alice.GetAsync("/api/v1/documents/removed"), HttpStatusCode.BadRequest, "since");
    }

    [DbFact]
    public async Task Names_are_made_changed_and_deleted_with_the_rules_of_their_pages()
    {
        var s = await SeedAsync();
        var alice = Client(s.AliceWrite);

        // correspondents: anybody with a key that may write; the name is unique
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(s.AliceRead).PostAsJsonAsync("/api/v1/correspondents", new { name = "Lesend" })).StatusCode);
        var made = await OkAsync(await alice.PostAsJsonAsync("/api/v1/correspondents", new { name = "Hausverwaltung Nord", email = "info@hv-nord.de", notes = "Miete" }),
            HttpStatusCode.Created);
        var correspondent = made.GetProperty("id").GetInt64();
        Assert.Equal("info@hv-nord.de", made.GetProperty("email").GetString());
        Assert.Equal(0, made.GetProperty("documentCount").GetInt32());
        await AssertRefusedAsync(await alice.PostAsJsonAsync("/api/v1/correspondents", new { name = "hausverwaltung nord" }), HttpStatusCode.Conflict, "name");
        await AssertRefusedAsync(await alice.PostAsJsonAsync("/api/v1/correspondents", new { name = " " }), HttpStatusCode.BadRequest, "name");

        // a rename keeps the documents: they show the new name
        var letter = await DocAsync(s.Alice, "Mieterhöhung", d => d.CorrespondentId = correspondent);
        var renamed = await OkAsync(await alice.PatchAsJsonAsync($"/api/v1/correspondents/{correspondent}", new { name = "HV Nord", email = "" }));
        Assert.Equal("HV Nord", renamed.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, renamed.GetProperty("email").ValueKind);
        Assert.Equal("Miete", renamed.GetProperty("notes").GetString());   // not sent: unchanged
        Assert.Equal(1, renamed.GetProperty("documentCount").GetInt32());
        Assert.Equal("HV Nord", (await OkAsync(await alice.GetAsync($"/api/v1/documents/{letter}"))).GetProperty("correspondent").GetProperty("name").GetString());
        var listed = (await OkAsync(await alice.GetAsync("/api/v1/correspondents"))).EnumerateArray().Single(c => c.GetProperty("id").GetInt64() == correspondent);
        Assert.Equal("HV Nord", listed.GetProperty("name").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync($"/api/v1/correspondents/{correspondent}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.DeleteAsync($"/api/v1/correspondents/{correspondent}")).StatusCode);
        Assert.DoesNotContain((await OkAsync(await alice.GetAsync("/api/v1/correspondents"))).EnumerateArray(), c => c.GetProperty("id").GetInt64() == correspondent);

        // tags: with their colour
        var tag = await OkAsync(await alice.PostAsJsonAsync("/api/v1/tags", new { name = "Steuer 2026" }), HttpStatusCode.Created);
        Assert.Equal("#808080", tag.GetProperty("color").GetString());
        var tagged = await DocAsync(s.Alice, "Steuerbeleg");
        await OkAsync(await PatchAsync(alice, tagged, new { addTags = new[] { "Steuer 2026" } }));
        var recoloured = await OkAsync(await alice.PatchAsJsonAsync($"/api/v1/tags/{tag.GetProperty("id").GetInt64()}", new { name = "Steuer-2026", color = "#c0392b" }));
        Assert.Equal("#c0392b", recoloured.GetProperty("color").GetString());
        Assert.Equal(1, recoloured.GetProperty("documentCount").GetInt32());
        Assert.Contains((await OkAsync(await alice.GetAsync($"/api/v1/documents/{tagged}"))).GetProperty("tags").EnumerateArray(),
            t => t.GetProperty("name").GetString() == "Steuer-2026");
        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync($"/api/v1/tags/{tag.GetProperty("id").GetInt64()}")).StatusCode);

        // document types: administrators only, as System → Document types
        await AssertRefusedAsync(await alice.PostAsJsonAsync("/api/v1/document-types", new { name = "Gutachten" }), HttpStatusCode.Forbidden);
        var admin = Client(s.AdminWrite);
        var type = await OkAsync(await admin.PostAsJsonAsync("/api/v1/document-types", new { name = "Gutachten", matchPattern = "Gutachten" }), HttpStatusCode.Created);
        var typeId = type.GetProperty("id").GetInt64();
        Assert.Equal("Gutachten", type.GetProperty("matchPattern").GetString());
        Assert.Contains((await OkAsync(await alice.GetAsync("/api/v1/document-types"))).EnumerateArray(), t => t.GetProperty("id").GetInt64() == typeId);
        await AssertRefusedAsync(await alice.PatchAsJsonAsync($"/api/v1/document-types/{typeId}", new { name = "Expertise" }), HttpStatusCode.Forbidden);
        await AssertRefusedAsync(await alice.DeleteAsync($"/api/v1/document-types/{typeId}"), HttpStatusCode.Forbidden);
        Assert.Equal("Expertise", (await OkAsync(await admin.PatchAsJsonAsync($"/api/v1/document-types/{typeId}", new { name = "Expertise" }))).GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/document-types/{typeId}")).StatusCode);

        // projects: the owner's (and the administrators'); others see them only when shared or common
        var project = await OkAsync(await alice.PostAsJsonAsync("/api/v1/projects", new { name = "Umzug", color = "#2e86de" }), HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetInt64();
        Assert.Equal(s.Alice, project.GetProperty("owner").GetProperty("id").GetInt64());
        Assert.True(project.GetProperty("canEdit").GetBoolean());
        Assert.False(project.GetProperty("isCommon").GetBoolean());
        var bob = Client(s.BobWrite);
        Assert.DoesNotContain((await OkAsync(await bob.GetAsync("/api/v1/projects"))).EnumerateArray(), p => p.GetProperty("id").GetInt64() == projectId);
        await AssertRefusedAsync(await bob.PatchAsJsonAsync($"/api/v1/projects/{projectId}", new { name = "Meins" }), HttpStatusCode.NotFound);

        var opened = await OkAsync(await alice.PatchAsJsonAsync($"/api/v1/projects/{projectId}", new { isCommon = true }));
        Assert.True(opened.GetProperty("isCommon").GetBoolean());
        Assert.Equal("Umzug", opened.GetProperty("name").GetString());
        var seenByBob = (await OkAsync(await bob.GetAsync("/api/v1/projects"))).EnumerateArray().Single(p => p.GetProperty("id").GetInt64() == projectId);
        Assert.False(seenByBob.GetProperty("canEdit").GetBoolean());
        await AssertRefusedAsync(await bob.PatchAsJsonAsync($"/api/v1/projects/{projectId}", new { name = "Meins" }), HttpStatusCode.Forbidden);
        await AssertRefusedAsync(await bob.DeleteAsync($"/api/v1/projects/{projectId}"), HttpStatusCode.Forbidden);
        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync($"/api/v1/projects/{projectId}")).StatusCode);
    }

    [DbFact]
    public async Task Share_links_are_the_owners_and_have_a_public_address()
    {
        var s = await SeedAsync();
        var own = await DocAsync(s.Alice, "Zum Teilen");
        var bobs = await DocAsync(s.Bob, "Bob teilt es mit Alice");
        await ShareAsync(bobs, s.Alice, canEdit: true);
        var alice = Client(s.AliceWrite);

        Assert.Equal(HttpStatusCode.Forbidden, (await Client(s.AliceRead).PostAsJsonAsync($"/api/v1/documents/{own}/share-links", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client(s.BobWrite).PostAsJsonAsync($"/api/v1/documents/{own}/share-links", new { })).StatusCode);
        await AssertRefusedAsync(await alice.PostAsJsonAsync($"/api/v1/documents/{bobs}/share-links", new { }), HttpStatusCode.Forbidden);   // Bob's to share
        await AssertRefusedAsync(await alice.GetAsync($"/api/v1/documents/{bobs}/share-links"), HttpStatusCode.Forbidden);
        await AssertRefusedAsync(await alice.PostAsJsonAsync($"/api/v1/documents/{own}/share-links", new { expires = DateTime.UtcNow.AddDays(-1) }),
            HttpStatusCode.BadRequest, "expires");

        var forever = await OkAsync(await alice.PostAsync($"/api/v1/documents/{own}/share-links", null), HttpStatusCode.Created);
        Assert.Equal(JsonValueKind.Null, forever.GetProperty("expires").ValueKind);
        var url = forever.GetProperty("url").GetString()!;
        Assert.Matches("^https?://[^/]+/Share/[0-9a-f-]{36}$", url);

        var week = await OkAsync(await alice.PostAsJsonAsync($"/api/v1/documents/{own}/share-links", new { expires = DateTime.UtcNow.AddDays(7) }), HttpStatusCode.Created);
        Assert.True(week.GetProperty("expires").GetDateTime() > DateTime.UtcNow.AddDays(6));

        // the link opens the document for anybody
        var anonymous = site.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        Assert.NotEqual(HttpStatusCode.NotFound, (await anonymous.GetAsync(new Uri(url).PathAndQuery)).StatusCode);

        var links = await OkAsync(await alice.GetAsync($"/api/v1/documents/{own}/share-links"));
        Assert.Equal(2, links.GetArrayLength());

        var linkId = forever.GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.NotFound, (await Client(s.BobWrite).DeleteAsync($"/api/v1/share-links/{linkId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync($"/api/v1/share-links/{linkId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.DeleteAsync($"/api/v1/share-links/{linkId}")).StatusCode);
        Assert.Equal(1, (await OkAsync(await alice.GetAsync($"/api/v1/documents/{own}/share-links"))).GetArrayLength());
    }

    [DbFact]
    public async Task An_upload_takes_title_location_common_area_and_new_names()
    {
        var s = await SeedAsync();
        var alice = Client(s.AliceWrite);
        var uploaded = await OkAsync(await alice.PostAsync("/api/v1/documents", Upload(Encoding.UTF8.GetBytes("%PDF-1.4 " + Guid.NewGuid()), "scan0001.pdf",
            ("title", "Kaufvertrag Auto"), ("storageLocation", s.Location.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("isCommon", "true"),
            ("correspondent", "Autohaus Süd"), ("tag", "Auto"), ("tag", "Vertrag"), ("createNames", "true"))), HttpStatusCode.Created);
        var id = uploaded.GetProperty("documents")[0].GetProperty("id").GetInt64();

        var document = await OkAsync(await alice.GetAsync($"/api/v1/documents/{id}"));
        Assert.Equal("Kaufvertrag Auto", document.GetProperty("title").GetString());
        Assert.Equal("pending", document.GetProperty("review").GetString());
        Assert.True(document.GetProperty("isCommon").GetBoolean());
        Assert.Equal(s.Location, document.GetProperty("storageLocation").GetProperty("id").GetInt64());
        Assert.Equal("Autohaus Süd", document.GetProperty("correspondent").GetProperty("name").GetString());
        Assert.Equal(["Auto", "Vertrag"], document.GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Order().ToList());

        // in the common area: Bob sees it in his inbox
        Assert.Contains(id, await IdsAsync(Client(s.BobWrite), "/api/v1/documents?view=web&review=pending&pageSize=500"));

        // without createNames an unknown name is a 400; a type is only made by an administrator
        await AssertRefusedAsync(await alice.PostAsync("/api/v1/documents", Upload([1, 2, 3], "x.pdf", ("correspondent", "Gibt es nicht"))), HttpStatusCode.BadRequest, "correspondent");
        await AssertRefusedAsync(await alice.PostAsync("/api/v1/documents", Upload([1, 2, 4], "x.pdf", ("type", "Neuer Typ"), ("createNames", "true"))), HttpStatusCode.Forbidden, "type");
        await AssertRefusedAsync(await alice.PostAsync("/api/v1/documents", Upload([1, 2, 5], "x.pdf", ("storageLocation", "999999"))), HttpStatusCode.BadRequest, "storageLocation");
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(s.AliceRead).PostAsync("/api/v1/documents", Upload([1, 2, 6], "x.pdf"))).StatusCode);
    }

    [DbFact]
    public async Task Me_tells_about_the_administrator_and_the_archive_numbers()
    {
        var s = await SeedAsync();
        var alice = await OkAsync(await Client(s.AliceRead).GetAsync("/api/v1/me"));
        Assert.False(alice.GetProperty("isAdmin").GetBoolean());
        Assert.False(alice.GetProperty("archiveNumbers").GetProperty("enabled").GetBoolean());
        Assert.True((await OkAsync(await Client(s.AdminWrite).GetAsync("/api/v1/me"))).GetProperty("isAdmin").GetBoolean());
        await AssertRefusedAsync(await Client(s.AliceRead).GetAsync("/api/v1/archive-numbers/next"), HttpStatusCode.Conflict, "archiveNumbers");

        // switched on (System → Archive numbers): the next number behind the highest one ever given
        var config = site.Services.GetRequiredService<AppConfig>();
        var before = config.Barcodes;
        config.Barcodes = new BarcodeConfig { Enabled = true, Ranges = [new(), new() { Prefix = "RE", Name = "Rechnungen", Digits = 4 }] };
        try
        {
            await DocAsync(s.Alice, "Höchste Nummer", d => d.SetArchiveNumber(new ArchiveNumber("ASN", 90000)));
            var numbers = (await OkAsync(await Client(s.AliceRead).GetAsync("/api/v1/me"))).GetProperty("archiveNumbers");
            Assert.True(numbers.GetProperty("enabled").GetBoolean());
            Assert.Equal("ASN 00000", numbers.GetProperty("format").GetString());
            Assert.Equal("ASN", numbers.GetProperty("prefix").GetString());
            Assert.Equal(5, numbers.GetProperty("digits").GetInt32());

            var next = await OkAsync(await Client(s.AliceRead).GetAsync("/api/v1/archive-numbers/next"));
            Assert.True(next.GetProperty("number").GetInt64() > 90000);
            Assert.Equal($"ASN {next.GetProperty("number").GetInt64():00000}", next.GetProperty("text").GetString());
        }
        finally
        {
            config.Barcodes = before;
        }
    }

    [DbFact]
    public async Task The_openapi_description_names_the_new_endpoints()
    {
        await SeedAsync();
        var text = await site.CreateClient().GetStringAsync("/api/v1/openapi.json");
        foreach (var path in new[]
                 {
                     "/api/v1/documents/removed", "/api/v1/documents/{id}/analyze", "/api/v1/documents/{id}/process", "/api/v1/documents/{id}/suggestions",
                     "/api/v1/documents/{id}/restore", "/api/v1/documents/{id}/share-links", "/api/v1/share-links/{id}", "/api/v1/storage-locations",
                     "/api/v1/blocklist", "/api/v1/blocklist/{id}", "/api/v1/archive-numbers/next", "/api/v1/correspondents/{id}", "/api/v1/tags/{id}",
                     "/api/v1/document-types/{id}", "/api/v1/projects/{id}", "/api/v1/recipients", "/api/v1/recipients/{id}",
                 })
        {
            Assert.Contains($"\"{path}\"", text);
        }

        Assert.Contains("\"storageLocation\"", text);
        Assert.Contains("\"processing\"", text);
    }

    [DbFact]
    public async Task The_pages_still_ignore_restore_and_refuse_a_taken_name()
    {
        var s = await SeedAsync();
        var found = await DocAsync(s.Alice, "Fund für die Seite", d => { d.ReviewState = ReviewState.Pending; d.Origin = DocumentOrigin.StorageScan; });
        var binned = await DocAsync(s.Alice, "Seite stellt wieder her", d => d.UpdateState = UpdateState.Deleted);
        var browser = new Browser(site);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.SignInAsync("/Account/Login", "alice3", Password)).StatusCode);

        var inbox = await (await browser.GetAsync("/Inbox")).Content.ReadAsStringAsync();
        var ignored = await browser.PostAsync("/Inbox?handler=Ignore", new Dictionary<string, string> { ["id"] = found.ToString(), ["__RequestVerificationToken"] = Browser.Antiforgery(inbox) });
        Assert.Equal(HttpStatusCode.Redirect, ignored.StatusCode);
        Assert.Equal(ReviewState.Ignored, await DbAsync(db => db.Documents.Where(d => d.Id == found).Select(d => d.ReviewState).SingleAsync()));

        var list = await (await browser.GetAsync("/Documents?Review=deleted")).Content.ReadAsStringAsync();
        var restored = await browser.PostAsync("/Documents?handler=Restore&Review=deleted",
            new Dictionary<string, string> { ["id"] = binned.ToString(), ["__RequestVerificationToken"] = Browser.Antiforgery(list) });
        Assert.Equal(HttpStatusCode.Redirect, restored.StatusCode);
        Assert.Equal(UpdateState.Updated, await DbAsync(db => db.Documents.Where(d => d.Id == binned).Select(d => d.UpdateState).SingleAsync()));

        var form = await (await browser.GetAsync("/Tags/Edit")).Content.ReadAsStringAsync();
        var token = Browser.Antiforgery(form);
        var first = await browser.PostAsync("/Tags/Edit", new Dictionary<string, string> { ["Input.Name"] = "Seitentag", ["Input.Color"] = "#123456", ["__RequestVerificationToken"] = token });
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        var taken = await browser.PostAsync("/Tags/Edit", new Dictionary<string, string> { ["Input.Name"] = "seitentag", ["Input.Color"] = "", ["__RequestVerificationToken"] = token });
        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        Assert.Equal(1, await DbAsync(db => db.Tags.CountAsync(t => t.Name.ToLower() == "seitentag" && t.UpdateState != UpdateState.Deleted)));
    }
}
