using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MatPaper.Api;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatPaper.Tests;

/// <summary>
/// What a desktop program (ThixPaper) needs to keep a MatPaper library in step through the API: the features of <c>/me</c>, a PATCH of title, date,
/// correspondent, type, project, archive number and review (names made only when asked), DELETE as the browser deletes, and the thumbnail.
/// </summary>
public sealed class PaperApiFilingTests(PaperFactory site) : IClassFixture<PaperFactory>
{
    private sealed record Seeded(string AliceWrite, string AliceRead, string BobWrite, long Letter, long Pending, long Numbered, long Shared, long Project);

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
            var alice = await signIn.CreateUserAsync("alice2", "Alice", null, "Alice-Passw0rd!", "User", isActive: true, actingUserId: null);
            var bob = await signIn.CreateUserAsync("bob2", "Bob", null, "Bob-Passw0rd!", "User", isActive: true, actingUserId: null);
            var now = DateTime.UtcNow;
            db.Add(new Correspondent { Name = "Stadtwerke", CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created });
            db.Add(new DocumentType { Name = "Rechnung", CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created });
            var project = new Project { Name = "Renovierung", OwnerId = alice.Id, CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created };
            db.Add(project);
            await db.SaveChangesAsync();

            Document Doc(string title, long owner, ReviewState review, long? asn = null, string? thumbnail = null)
            {
                var d = new Document
                {
                    Token = Guid.NewGuid(), Title = title, OwnerId = owner, RelativePath = title + ".pdf", OriginalFileName = title + ".pdf",
                    ReviewState = review, ArchiveSerialNumber = asn, ArchiveNumberPrefix = asn is null ? null : "ASN", ThumbnailPath = thumbnail, CreateDate = now, UpdateDate = now,
                    UpdateState = UpdateState.Created, OcrState = OcrState.Done, OcrText = "Text",
                };
                db.Documents.Add(d);
                return d;
            }

            Directory.CreateDirectory(Path.Combine(site.DataFolder, "thumbnails"));
            await File.WriteAllBytesAsync(Path.Combine(site.DataFolder, "thumbnails", "letter.webp"), [0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4]);
            var letter = Doc("Brief", alice.Id, ReviewState.Reviewed, thumbnail: "letter.webp");
            var pending = Doc("Scan", alice.Id, ReviewState.Pending);
            var numbered = Doc("Mit Nummer", alice.Id, ReviewState.Reviewed, asn: 17);
            var shared = Doc("Gemeinsam", bob.Id, ReviewState.Reviewed);
            await db.SaveChangesAsync();
            db.DocumentShares.Add(new DocumentShare { DocumentId = shared.Id, UserId = alice.Id, CanEdit = true, CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created });

            string Key(long userId, bool write)
            {
                var (key, prefix, hash) = ApiKeyAuthentication.NewKey();
                db.ApiKeys.Add(new ApiKey { UserId = userId, Name = "test", KeyPrefix = prefix, KeyHash = hash, CanWrite = write, CreateDate = now, UpdateDate = now });
                return key;
            }

            var aliceWrite = Key(alice.Id, write: true);
            var aliceRead = Key(alice.Id, write: false);
            var bobWrite = Key(bob.Id, write: true);
            await db.SaveChangesAsync();
            _seededFor = site.DatabaseName;
            return _seeded = new Seeded(aliceWrite, aliceRead, bobWrite, letter.Id, pending.Id, numbered.Id, shared.Id, project.Id);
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

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, long id, object body) =>
        client.PatchAsync($"/api/v1/documents/{id}", JsonContent.Create(body));

    [DbFact]
    public async Task Me_tells_what_this_matpaper_can_do()
    {
        var s = await SeedAsync();
        var me = await JsonAsync(await Client(s.AliceRead).GetAsync("/api/v1/me"));
        Assert.Equal(["filing", "delete", "thumbnail", "inbox", "block", "trash", "names", "share", "upload-filing", "web-view", "mail", "number-ranges", "recipients", "reasons", "forwarding"],
            me.GetProperty("features").EnumerateArray().Select(f => f.GetString()).ToList());
        Assert.False(me.GetProperty("canWrite").GetBoolean());
    }

    [DbFact]
    public async Task Title_date_correspondent_type_and_project_change_and_names_are_made_only_when_asked()
    {
        var s = await SeedAsync();
        var client = Client(s.AliceWrite);

        var changed = await JsonAsync(await PatchAsync(client, s.Letter, new
        {
            title = "Stromabrechnung 2025", date = "2025-03-14", correspondent = "Stadtwerke", type = "Rechnung", project = "Renovierung", tags = (string[]?)null,
        }));
        Assert.Equal("Stromabrechnung 2025", changed.GetProperty("title").GetString());
        Assert.Equal("2025-03-14", changed.GetProperty("date").GetString());
        Assert.Equal("Stadtwerke", changed.GetProperty("correspondent").GetProperty("name").GetString());
        Assert.Equal("Rechnung", changed.GetProperty("documentType").GetProperty("name").GetString());
        Assert.Equal(s.Project, changed.GetProperty("project").GetProperty("id").GetInt64());

        // an unknown correspondent is a 400 at its field – unless the change asks to make it
        var unknown = await PatchAsync(client, s.Letter, new { correspondent = "Telefonica Nord" });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.True((await JsonAsync(unknown)).GetProperty("errors").TryGetProperty("correspondent", out _));
        var made = await JsonAsync(await PatchAsync(client, s.Letter, new { correspondent = "Telefonica Nord", addTags = new[] { "Neu" }, createNames = true }));
        Assert.Equal("Telefonica Nord", made.GetProperty("correspondent").GetProperty("name").GetString());
        Assert.Equal("Rechnung", made.GetProperty("documentType").GetProperty("name").GetString());
        Assert.Contains(made.GetProperty("tags").EnumerateArray(), tag => tag.GetProperty("name").GetString() == "Neu");

        // document types are the administrators' (System): createNames does not make one for Alice, as the browser does not
        var typeRefused = await PatchAsync(client, s.Letter, new { type = "Nebenkostenabrechnung", createNames = true });
        Assert.Equal(HttpStatusCode.Forbidden, typeRefused.StatusCode);
        Assert.True((await JsonAsync(typeRefused)).GetProperty("errors").TryGetProperty("type", out _));

        // a project is never made, null removes
        Assert.Equal(HttpStatusCode.BadRequest, (await PatchAsync(client, s.Letter, new { project = "Umzug", createNames = true })).StatusCode);
        var cleared = await JsonAsync(await PatchAsync(client, s.Letter, new { date = (string?)null, project = (string?)null, correspondent = "" }));
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("date").ValueKind);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("project").ValueKind);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("correspondent").ValueKind);

        // what is not sent stays
        Assert.Equal("Rechnung", cleared.GetProperty("documentType").GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await PatchAsync(client, s.Letter, new { title = "  " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PatchAsync(client, s.Letter, new { date = "14.03.2025" })).StatusCode);
    }

    [DbFact]
    public async Task The_archive_number_of_another_document_is_a_409()
    {
        var s = await SeedAsync();
        var client = Client(s.AliceWrite);
        var taken = await PatchAsync(client, s.Pending, new { archiveSerialNumber = 17 });
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.True((await JsonAsync(taken)).GetProperty("errors").TryGetProperty("archiveSerialNumber", out _));
        var own = await JsonAsync(await PatchAsync(client, s.Numbered, new { archiveSerialNumber = 18 }));
        Assert.Equal(18, own.GetProperty("archiveSerialNumber").GetInt64());
        Assert.Equal(HttpStatusCode.BadRequest, (await PatchAsync(client, s.Numbered, new { archiveSerialNumber = 0 })).StatusCode);
    }

    [DbFact]
    public async Task Review_takes_a_document_out_of_the_inbox_and_puts_it_back()
    {
        var s = await SeedAsync();
        var client = Client(s.AliceWrite);
        var reviewed = await JsonAsync(await PatchAsync(client, s.Pending, new { review = "reviewed" }));
        Assert.Equal("reviewed", reviewed.GetProperty("review").GetString());
        var pending = await JsonAsync(await PatchAsync(client, s.Pending, new { review = "pending" }));
        Assert.Equal("pending", pending.GetProperty("review").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await PatchAsync(client, s.Pending, new { review = "done" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PatchAsync(Client(s.AliceRead), s.Pending, new { review = "reviewed" })).StatusCode);
    }

    [DbFact]
    public async Task Delete_is_for_the_owner_with_a_write_key_as_in_the_browser()
    {
        var s = await SeedAsync();

        // Alice may edit Bob's shared document, but deleting it is Bob's
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(s.AliceWrite).DeleteAsync($"/api/v1/documents/{s.Shared}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(s.AliceRead).DeleteAsync($"/api/v1/documents/{s.Numbered}")).StatusCode);

        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var spare = new Document
        {
            Token = Guid.NewGuid(), Title = "Weg damit", OwnerId = (await db.Users.SingleAsync(u => u.Username == "alice2")).Id, RelativePath = "weg.pdf",
            OriginalFileName = "weg.pdf", ReviewState = ReviewState.Reviewed, CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created, OcrState = OcrState.Done,
        };
        db.Documents.Add(spare);
        await db.SaveChangesAsync();

        var client = Client(s.AliceWrite);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/documents/{spare.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/documents/{spare.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/documents/{spare.Id}")).StatusCode);
    }

    [DbFact]
    public async Task The_thumbnail_is_its_picture_or_a_404()
    {
        var s = await SeedAsync();
        var client = Client(s.AliceRead);
        var picture = await client.GetAsync($"/api/v1/documents/{s.Letter}/thumbnail");
        Assert.Equal(HttpStatusCode.OK, picture.StatusCode);
        Assert.Equal("image/webp", picture.Content.Headers.ContentType?.MediaType);
        Assert.Equal(8, (await picture.Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/documents/{s.Pending}/thumbnail")).StatusCode);

        // Bob's document is not Alice's to see, shared or not decides
        Assert.Equal(HttpStatusCode.NotFound, (await Client(s.BobWrite).GetAsync($"/api/v1/documents/{s.Letter}/thumbnail")).StatusCode);
    }
}
