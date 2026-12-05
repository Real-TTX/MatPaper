using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MatPaper.Api;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatPaper.Tests;

/// <summary>
/// The API of MatPaper (<c>/api/v1</c>) and its MCP server (<c>/mcp</c>) with personal keys: who sees what, filters by name, sums,
/// changes, refusals as JSON (the whole app, PostgreSQL).
/// </summary>
public sealed class PaperApiTests(PaperFactory site) : IClassFixture<PaperFactory>
{
    private sealed record Seeded(long Alice, long Bob, string AliceRead, string AliceWrite, string BobRead, long Finanzamt, long Stadtwerke,
        long Invoice1, long Invoice2, long Credit, long BobsDocument, long EInvoice, long Ignored);

    private static Seeded? _seeded;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Two people, a tag, a correspondent and documents: Alice owns five, Bob one (which Alice must never see).</summary>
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

            var now = DateTime.UtcNow;
            var tag = new Tag { Name = "Finanzamt", CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created };
            var other = new Tag { Name = "Privat", CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created };
            var stadtwerke = new Correspondent { Name = "Stadtwerke", CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created };
            var year = new Tag { Name = "2026", CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created };
            var person = new Correspondent { Name = "Müller, Hans", CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created };
            db.AddRange(tag, other, stadtwerke, year, person);
            await db.SaveChangesAsync();

            Document Doc(string title, long owner, DateTime date, decimal? gross, decimal? net = null, decimal? tax = null, bool eInvoice = false,
                ReviewState review = ReviewState.Reviewed, params Tag[] tags)
            {
                var d = new Document
                {
                    Token = Guid.NewGuid(), Title = title, DocumentDate = DateTime.SpecifyKind(date, DateTimeKind.Utc), OwnerId = owner,
                    CorrespondentId = stadtwerke.Id, RelativePath = title + ".pdf", OriginalFileName = title + ".pdf", ReviewState = review,
                    GrossAmount = gross, NetAmount = net, TaxAmount = tax, Currency = gross is null ? null : "EUR", IsEInvoice = eInvoice,
                    CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created, OcrState = OcrState.Done, OcrText = "Text von " + title,
                };
                foreach (var t in tags)
                {
                    d.DocumentTags.Add(new DocumentTag { TagId = t.Id, CreateDate = now, UpdateDate = now });
                }

                db.Documents.Add(d);
                return d;
            }

            var invoice1 = Doc("Abschlag Januar", alice.Id, new DateTime(2025, 1, 15), 119m, 100m, 19m, tags: [tag, year]);
            var invoice2 = Doc("Abschlag Februar", alice.Id, new DateTime(2025, 2, 15), 59.5m, tags: tag);
            var credit = Doc("Gutschrift Jahresabrechnung", alice.Id, new DateTime(2025, 12, 20), -30m, -25.21m, -4.79m, tags: [tag, other]);
            var noAmount = Doc("Brief ohne Betrag", alice.Id, new DateTime(2025, 3, 1), null, tags: tag);
            var eInvoice = Doc("E-Rechnung", alice.Id, new DateTime(2024, 6, 1), 238m, 200m, 38m, eInvoice: true);
            var ignored = Doc("Ignoriert", alice.Id, new DateTime(2025, 5, 1), 1000m, review: ReviewState.Ignored, tags: tag);
            var bobs = Doc("Bobs Rechnung", bob.Id, new DateTime(2025, 4, 1), 500m, tags: tag);
            _ = noAmount;
            await db.SaveChangesAsync();

            string Key(long userId, string name, bool write)
            {
                var (key, prefix, hash) = ApiKeyAuthentication.NewKey();
                db.ApiKeys.Add(new ApiKey { UserId = userId, Name = name, KeyPrefix = prefix, KeyHash = hash, CanWrite = write, CreateDate = now, UpdateDate = now });
                return key;
            }

            var aliceRead = Key(alice.Id, "read", write: false);
            var aliceWrite = Key(alice.Id, "write", write: true);
            var bobRead = Key(bob.Id, "bob", write: false);
            await db.SaveChangesAsync();

            _seededFor = site.DatabaseName;
            return _seeded = new Seeded(alice.Id, bob.Id, aliceRead, aliceWrite, bobRead, tag.Id, stadtwerke.Id,
                invoice1.Id, invoice2.Id, credit.Id, bobs.Id, eInvoice.Id, ignored.Id);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static string? _seededFor;

    private HttpClient Client(string? key)
    {
        var client = site.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (key is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        return client;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.Content.Headers.ContentType?.MediaType == "application/json", $"Not JSON ({response.StatusCode}): {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [DbFact]
    public async Task Without_a_key_or_with_a_wrong_one_the_answer_is_401_as_json()
    {
        await SeedAsync();
        var none = await Client(null).GetAsync("/api/v1/documents");
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.True((await JsonAsync(none)).TryGetProperty("errors", out _));

        var wrong = await Client("mp_AAAAAAAAthis-is-not-a-key-at-all-000000000").GetAsync("/api/v1/documents");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

        // the platform's key is not a person
        var platform = Client(null);
        platform.DefaultRequestHeaders.Add("X-Api-Key", PaperFactory.ApiKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await platform.GetAsync("/api/v1/documents")).StatusCode);
    }

    [DbFact]
    public async Task The_cookie_of_a_browser_does_not_open_the_api()
    {
        await SeedAsync();
        var browser = site.Browser();
        var login = await browser.GetAsync("/Account/Login");
        var page = await login.Content.ReadAsStringAsync();
        var token = System.Text.RegularExpressions.Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*?value=\"([^\"]+)\"").Groups[1].Value;
        var posted = await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Input.Username"] = "alice", ["Input.Password"] = "Alice-Passw0rd!", ["__RequestVerificationToken"] = token,
        }));
        Assert.Equal(HttpStatusCode.Redirect, posted.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/v1/me")).StatusCode);
    }

    [DbFact]
    public async Task Me_names_the_person_and_the_rights_of_the_key()
    {
        var s = await SeedAsync();
        var me = await JsonAsync(await Client(s.AliceRead).GetAsync("/api/v1/me"));
        Assert.Equal("alice", me.GetProperty("username").GetString());
        Assert.False(me.GetProperty("canWrite").GetBoolean());
        Assert.Equal("read", me.GetProperty("keyName").GetString());

        var write = await JsonAsync(await Client(s.AliceWrite).GetAsync("/api/v1/me"));
        Assert.True(write.GetProperty("canWrite").GetBoolean());
    }

    [DbFact]
    public async Task A_tag_by_name_finds_the_own_documents_and_never_those_of_others()
    {
        var s = await SeedAsync();
        var page = await JsonAsync(await Client(s.AliceRead).GetAsync("/api/v1/documents?tag=finanzamt&sort=oldest"));
        var ids = page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()).ToList();

        Assert.Contains(s.Invoice1, ids);
        Assert.Contains(s.Credit, ids);
        Assert.DoesNotContain(s.BobsDocument, ids);   // Bob's
        Assert.DoesNotContain(s.Ignored, ids);        // ignored is not in the archive
        Assert.DoesNotContain(s.EInvoice, ids);       // no tag
        Assert.Equal(4, page.GetProperty("total").GetInt32());

        var first = page.GetProperty("items")[0];
        Assert.Equal("2025-01-15", first.GetProperty("date").GetString());
        Assert.Equal("Stadtwerke", first.GetProperty("correspondent").GetProperty("name").GetString());
        Assert.Equal(119m, first.GetProperty("invoice").GetProperty("gross").GetDecimal());

        // Bob sees his own only, and Alice's document does not exist for him
        var bob = await JsonAsync(await Client(s.BobRead).GetAsync("/api/v1/documents?tag=Finanzamt"));
        Assert.Equal(1, bob.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await Client(s.BobRead).GetAsync($"/api/v1/documents/{s.Invoice1}")).StatusCode);
    }

    [DbFact]
    public async Task An_unknown_name_is_a_400_with_the_field()
    {
        var s = await SeedAsync();
        var response = await Client(s.AliceRead).GetAsync("/api/v1/documents?tag=Steuerberater");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Steuerberater", (await JsonAsync(response)).GetProperty("errors").GetProperty("tag").GetString());
    }

    [DbFact]
    public async Task A_name_wins_over_an_id_and_a_name_may_hold_a_comma()
    {
        var s = await SeedAsync();
        // a tag named "2026" is that tag, not the one with the id 2026 (there is none)
        var year = await JsonAsync(await Client(s.AliceRead).GetAsync("/api/v1/documents?tag=2026"));
        Assert.Equal([s.Invoice1], year.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()).ToList());

        // "Müller, Hans" is one correspondent, not two names
        var person = await Client(s.AliceRead).GetAsync("/api/v1/documents?correspondent=" + Uri.EscapeDataString("Müller, Hans"));
        Assert.Equal(HttpStatusCode.OK, person.StatusCode);
        Assert.Equal(0, (await JsonAsync(person)).GetProperty("total").GetInt32());

        // several in one value, by name and by id
        var both = await JsonAsync(await Client(s.AliceRead).GetAsync($"/api/v1/documents?correspondent=Stadtwerke,{s.Stadtwerke}"));
        Assert.Equal(5, both.GetProperty("total").GetInt32());   // all of Alice's archive is from the Stadtwerke
    }

    [DbFact]
    public async Task Totals_add_up_per_currency_and_count_what_has_no_amount()
    {
        var s = await SeedAsync();
        var totals = await JsonAsync(await Client(s.AliceRead).GetAsync("/api/v1/documents/totals?tag=Finanzamt&from=2025-01-01&to=2025-12-31"));
        Assert.Equal(4, totals.GetProperty("count").GetInt32());
        Assert.Equal(3, totals.GetProperty("withAmount").GetInt32());
        Assert.Equal(1, totals.GetProperty("withoutAmount").GetInt32());

        var eur = totals.GetProperty("currencies")[0];
        Assert.Equal("EUR", eur.GetProperty("currency").GetString());
        Assert.Equal(119m + 59.5m - 30m, eur.GetProperty("gross").GetDecimal());
        // the February invoice has no net amount: net and tax are not given
        Assert.Equal(JsonValueKind.Null, eur.GetProperty("net").ValueKind);

        var january = await JsonAsync(await Client(s.AliceRead).GetAsync("/api/v1/documents/totals?tag=Finanzamt&to=2025-01-31"));
        Assert.Equal(100m, january.GetProperty("currencies")[0].GetProperty("net").GetDecimal());
    }

    [DbFact]
    public async Task A_read_key_may_not_change_and_a_write_key_sets_amounts_and_tags()
    {
        var s = await SeedAsync();
        var change = new { gross = 59.5m, net = 50m, addTags = new[] { "Privat" } };

        var refused = await Client(s.AliceRead).PatchAsJsonAsync($"/api/v1/documents/{s.Invoice2}", change);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        var changed = await Client(s.AliceWrite).PatchAsJsonAsync($"/api/v1/documents/{s.Invoice2}", change);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var document = await JsonAsync(changed);
        Assert.Equal(9.5m, document.GetProperty("invoice").GetProperty("tax").GetDecimal());
        Assert.Contains(document.GetProperty("tags").EnumerateArray(), t => t.GetProperty("name").GetString() == "Privat");

        // amounts that do not add up, an e-invoice, an unknown tag, someone else's document
        Assert.Equal(HttpStatusCode.BadRequest, (await Client(s.AliceWrite).PatchAsJsonAsync($"/api/v1/documents/{s.Invoice2}", new { gross = 100m, net = 50m, tax = 1m })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Client(s.AliceWrite).PatchAsJsonAsync($"/api/v1/documents/{s.EInvoice}", new { gross = 1m })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Client(s.AliceWrite).PatchAsJsonAsync($"/api/v1/documents/{s.Invoice2}", new { addTags = new[] { "Gibtsnicht" } })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Client(s.AliceWrite).PatchAsJsonAsync($"/api/v1/documents/{s.BobsDocument}", new { gross = 1m })).StatusCode);

        // put it back for the other tests
        await Client(s.AliceWrite).PatchAsJsonAsync($"/api/v1/documents/{s.Invoice2}", new { clearAmounts = true, gross = 59.5m, removeTags = new[] { "Privat" } });
    }

    [DbFact]
    public async Task The_export_table_lists_the_documents_and_the_sum()
    {
        var s = await SeedAsync();
        var response = await Client(s.AliceRead).GetAsync("/api/v1/documents/export?format=csv&tag=Finanzamt&to=2025-01-31");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var csv = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync());
        Assert.Contains("Abschlag Januar", csv);
        Assert.DoesNotContain("Bobs Rechnung", csv);
        Assert.Contains("119", csv);
    }

    [DbFact]
    public async Task A_revoked_key_no_longer_works()
    {
        var s = await SeedAsync();
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (key, prefix, hash) = ApiKeyAuthentication.NewKey();
        var now = DateTime.UtcNow;
        db.ApiKeys.Add(new ApiKey { UserId = s.Alice, Name = "short-lived", KeyPrefix = prefix, KeyHash = hash, CreateDate = now, UpdateDate = now });
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.OK, (await Client(key).GetAsync("/api/v1/me")).StatusCode);

        var stored = await db.ApiKeys.FirstAsync(k => k.KeyPrefix == prefix);
        stored.RevokedDate = DateTime.UtcNow;
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(key).GetAsync("/api/v1/me")).StatusCode);
        Assert.NotNull((await db.ApiKeys.AsNoTracking().FirstAsync(k => k.KeyPrefix == prefix)).LastUsedDate);
    }

    [DbFact]
    public async Task The_openapi_description_is_served_without_a_key()
    {
        var response = await Client(null).GetAsync("/api/v1/openapi.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("/api/v1/documents/totals", text);
        Assert.DoesNotContain("/api/state", text);   // the platform's endpoints are not part of it
    }

    [DbFact]
    public async Task The_mcp_server_lists_its_tools_and_adds_up_invoices()
    {
        var s = await SeedAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await McpAsync(null, "tools/list", new { })).Status);

        var tools = await McpAsync(s.AliceRead, "tools/list", new { });
        Assert.Equal(HttpStatusCode.OK, tools.Status);
        var names = tools.Body.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("search_documents", names);
        Assert.Contains("invoice_totals", names);

        var call = await McpAsync(s.AliceRead, "tools/call", new
        {
            name = "invoice_totals",
            arguments = new { tag = new[] { "Finanzamt" }, dateFrom = "2025-01-01", dateTo = "2025-12-31" },
        });
        var text = call.Body.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        using var totals = JsonDocument.Parse(text);
        Assert.Equal(148.5m, totals.RootElement.GetProperty("currencies")[0].GetProperty("gross").GetDecimal());

        // a read key may not set amounts: the tool says why
        var refused = await McpAsync(s.AliceRead, "tools/call", new { name = "set_invoice_amounts", arguments = new { id = s.Invoice2, gross = 1 } });
        var result = refused.Body.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("only read", result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> McpAsync(string? key, string method, object parameters)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = parameters }),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
        if (key is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        var response = await Client(null).SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return (response.StatusCode, default);
        }

        // a stream of server-sent events, or plain JSON
        var json = text.TrimStart().StartsWith('{')
            ? text
            : string.Join("\n", text.Split('\n').Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l[5..].Trim()));
        return (response.StatusCode, JsonDocument.Parse(json).RootElement.Clone());
    }
}
