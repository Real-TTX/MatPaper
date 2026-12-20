using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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

/// <summary>Several number ranges for the archive numbers without a database: how a label is written and read, and an app.json of the time with one range.</summary>
public sealed class NumberRangeFormatTests
{
    private static readonly BarcodeOptions Two = new() { Ranges = [new("ASN"), new("RE", "Rechnungen", 4)] };

    [Theory]
    [InlineData("ASN00017", "ASN", 17)]
    [InlineData("asn 17", "ASN", 17)]
    [InlineData("RE0017", "RE", 17)]
    [InlineData(" re-17 ", "RE", 17)]
    [InlineData("RE_00118", "RE", 118)]
    public void A_label_says_its_range(string code, string prefix, long number)
        => Assert.Equal(new ArchiveNumber(prefix, number), Two.ParseAsn(code));

    [Theory]
    [InlineData("17")]
    [InlineData("KV00017")]
    [InlineData("RE0")]
    [InlineData("PATCHT")]
    [InlineData("https://example.com/RE17")]
    [InlineData(null)]
    public void Anything_else_is_no_label(string? code) => Assert.Null(Two.ParseAsn(code));

    [Fact]
    public void Looking_for_a_number_without_letters_means_every_range()
    {
        Assert.Equal(new ArchiveNumberSearch("RE", 17), Two.ParseAsnLoosely("re17"));
        Assert.Equal(new ArchiveNumberSearch(null, 17), Two.ParseAsnLoosely("00017"));
        Assert.Null(Two.ParseAsnLoosely("KV17"));

        // a label of the time before the letters were changed
        var renamed = new BarcodeOptions { Ranges = [new("AB")] };
        Assert.Equal(new ArchiveNumberSearch(null, 17), renamed.ParseAsnLoosely("ASN00017"));
    }

    [Fact]
    public void A_number_is_written_with_the_letters_and_digits_of_its_range()
    {
        Assert.Equal("ASN00017", Two.AsnText("ASN", 17));
        Assert.Equal("RE 0017", Two.AsnReadable("re", 17));
        Assert.Equal("ASN 00017", Two.AsnReadable(null, 17));
        Assert.Equal("KV 00017", Two.AsnReadable("KV", 17));

        // the letters go without saying as long as there is one range
        Assert.Equal("RE 0017", Two.AsnShort("RE", 17));
        Assert.Equal("17", new BarcodeOptions().AsnShort("ASN", 17));
    }

    [Fact]
    public void An_app_json_with_one_range_keeps_its_letters_digits_and_printed_labels()
    {
        var folder = Path.Combine(Path.GetTempPath(), "matpaper-config-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "config"));
            File.WriteAllText(AppConfigLoader.ConfigPath(folder),
                """{ "Barcodes": { "Enabled": true, "AsnPrefix": "DOC", "AsnDigits": 6, "LastPrintedAsn": 189, "SeparatorText": "PATCHT" } }""");

            var config = AppConfigLoader.Load(folder);
            var range = Assert.Single(config.Barcodes.Ranges);
            Assert.Equal(("DOC", 6, 189L), (range.Prefix, range.Digits, range.LastPrinted));
            Assert.Equal("DOC 000017", config.ResolveBarcodeOptions().AsnReadable(null, 17));

            // written back in the new form, and read again the same
            Assert.DoesNotContain("AsnPrefix", File.ReadAllText(AppConfigLoader.ConfigPath(folder)));
            config.Barcodes.Ranges.Add(new ArchiveNumberRangeConfig { Prefix = "RE" });
            AppConfigLoader.Save(folder, config);
            Assert.Equal(["DOC", "RE"], AppConfigLoader.Load(folder).Barcodes.Ranges.Select(r => r.Prefix));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

/// <summary>
/// Several number ranges in the running app: each counts for itself, a document keeps its range through the API, the search, the order and the metadata file;
/// the ranges are made, renamed and deleted by the page under System → Archive numbers.
/// </summary>
public sealed class NumberRangeTests(PaperFactory site) : IClassFixture<PaperFactory>, IDisposable
{
    private readonly BarcodeConfig _before = site.Services.GetRequiredService<AppConfig>().Barcodes;

    private AppConfig Config => site.Services.GetRequiredService<AppConfig>();

    public void Dispose() => Config.Barcodes = _before;

    /// <summary>Two ranges, nothing in them: every test starts with an archive of its own.</summary>
    private async Task<HttpClient> StartAsync()
    {
        Config.Barcodes = new BarcodeConfig { Enabled = true, Ranges = [new(), new() { Prefix = "RE", Name = "Rechnungen", Digits = 4 }] };
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Documents.ExecuteDeleteAsync();
        var admin = await db.Users.SingleAsync(u => u.Username == PaperFactory.AdminUser);
        var (key, prefix, hash) = ApiKeyAuthentication.NewKey();
        db.ApiKeys.Add(new ApiKey { UserId = admin.Id, Name = "test", KeyPrefix = prefix, KeyHash = hash, CanWrite = true, CreateDate = DateTime.UtcNow, UpdateDate = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var client = site.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    private async Task<long> DocAsync(string title, string? prefix = null, long? number = null, UpdateState state = UpdateState.Created)
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var admin = await db.Users.SingleAsync(u => u.Username == PaperFactory.AdminUser);
        var now = DateTime.UtcNow;
        var document = new Document
        {
            Token = Guid.NewGuid(), Title = title, OwnerId = admin.Id, RelativePath = title + ".pdf", OriginalFileName = title + ".pdf", ReviewState = ReviewState.Reviewed,
            ArchiveSerialNumber = number, ArchiveNumberPrefix = prefix, CreateDate = now, UpdateDate = now, UpdateState = state, OcrState = OcrState.Done,
            OcrText = "Text", ContentHash = Guid.NewGuid().ToString("N"),
        };
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        return document.Id;
    }

    private async Task<T> NumbersAsync<T>(Func<ArchiveNumberService, Task<T>> work)
    {
        using var scope = site.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<ArchiveNumberService>());
    }

    private async Task<ArchiveNumber?> NumberOfAsync(long id)
    {
        using var scope = site.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<AppDbContext>().Documents.AsNoTracking().SingleAsync(d => d.Id == id)).GetArchiveNumber();
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode} instead of {expected}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<List<string?>> TitlesAsync(HttpClient client, string query)
        => (await JsonAsync(await client.GetAsync("/api/v1/documents?" + query))).GetProperty("items").EnumerateArray().Select(d => d.GetProperty("title").GetString()).ToList();

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, long id, object body) => client.PatchAsync($"/api/v1/documents/{id}", JsonContent.Create(body));

    [DbFact]
    public async Task Every_range_counts_for_itself()
    {
        var client = await StartAsync();
        await DocAsync("Brief", "ASN", 41);
        await DocAsync("Im Papierkorb", "RE", 7, UpdateState.Deleted);

        var me = (await JsonAsync(await client.GetAsync("/api/v1/me"))).GetProperty("archiveNumbers");
        Assert.Equal("ASN", me.GetProperty("prefix").GetString());   // what an older client reads: the default range
        Assert.Equal(["ASN||5|ASN 00000", "RE|Rechnungen|4|RE 0000"], me.GetProperty("ranges").EnumerateArray()
            .Select(r => $"{r.GetProperty("prefix")}|{r.GetProperty("name")}|{r.GetProperty("digits")}|{r.GetProperty("format")}"));

        var standard = await JsonAsync(await client.GetAsync("/api/v1/archive-numbers/next"));
        Assert.Equal((42, "ASN 00042", "ASN"), (standard.GetProperty("number").GetInt64(), standard.GetProperty("text").GetString(), standard.GetProperty("prefix").GetString()));
        Assert.Equal("RE 0008", (await JsonAsync(await client.GetAsync("/api/v1/archive-numbers/next?prefix=re"))).GetProperty("text").GetString());
        var unknown = await JsonAsync(await client.GetAsync("/api/v1/archive-numbers/next?prefix=KV"), HttpStatusCode.BadRequest);
        Assert.True(unknown.GetProperty("errors").TryGetProperty("prefix", out _));

        // the labels printed for one range do not push the other one
        await NumbersAsync(numbers => { numbers.NotePrinted("RE", 189); return Task.FromResult(true); });
        Assert.Equal(new ArchiveNumber("RE", 190), await NumbersAsync(n => n.NextFreeAsync("RE", default)));
        Assert.Equal(new ArchiveNumber("ASN", 42), await NumbersAsync(n => n.NextFreeAsync(null, default)));
    }

    [DbFact]
    public async Task A_number_is_taken_only_in_its_range()
    {
        var client = await StartAsync();
        await DocAsync("Brief", "ASN", 17);
        var invoice = await DocAsync("Rechnung");

        // a client that knows no ranges means the default one
        var taken = await JsonAsync(await PatchAsync(client, invoice, new { archiveSerialNumber = 17 }), HttpStatusCode.Conflict);
        Assert.True(taken.GetProperty("errors").TryGetProperty("archiveSerialNumber", out _));

        var given = await JsonAsync(await PatchAsync(client, invoice, new { archiveSerialNumber = 17, archiveNumberPrefix = "re" }));
        Assert.Equal((17, "RE", "RE 0017"), (given.GetProperty("archiveSerialNumber").GetInt64(), given.GetProperty("archiveNumberPrefix").GetString(), given.GetProperty("archiveNumberText").GetString()));

        // and leaves a document in its range when it changes the number
        Assert.Equal("RE 0018", (await JsonAsync(await PatchAsync(client, invoice, new { archiveSerialNumber = 18 }))).GetProperty("archiveNumberText").GetString());

        // the letters alone move the number
        Assert.Equal("ASN 00018", (await JsonAsync(await PatchAsync(client, invoice, new { archiveNumberPrefix = "ASN" }))).GetProperty("archiveNumberText").GetString());

        await JsonAsync(await PatchAsync(client, invoice, new { archiveSerialNumber = 5, archiveNumberPrefix = "KV" }), HttpStatusCode.BadRequest);
        var cleared = await JsonAsync(await PatchAsync(client, invoice, new { archiveSerialNumber = (long?)null }));
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("archiveNumberPrefix").ValueKind);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("archiveNumberText").ValueKind);
    }

    [DbFact]
    public async Task The_search_and_the_order_know_the_ranges()
    {
        var client = await StartAsync();
        await DocAsync("Brief 17", "ASN", 17);
        await DocAsync("Rechnung 17", "RE", 17);
        await DocAsync("Rechnung 3", "RE", 3);
        await DocAsync("Ohne");

        Assert.Equal(["Rechnung 17"], await TitlesAsync(client, "q=RE%2017"));
        Assert.Equal(["Brief 17"], await TitlesAsync(client, "q=asn17"));
        Assert.Equal(["Brief 17", "Rechnung 17"], (await TitlesAsync(client, "q=17")).Order());
        Assert.Equal(["Brief 17", "Rechnung 3", "Rechnung 17", "Ohne"], await TitlesAsync(client, "sort=asn"));
        Assert.Equal(["Brief 17", "Rechnung 17", "Rechnung 3", "Ohne"], await TitlesAsync(client, "sort=asn_desc"));
    }

    [DbFact]
    public async Task New_letters_go_into_the_documents_and_a_range_in_use_stays()
    {
        await StartAsync();
        var invoice = await DocAsync("Rechnung", "RE", 17);
        var letter = await DocAsync("Brief", "ASN", 17);

        Assert.Null(await NumbersAsync(n => n.SaveRangeAsync("RE", new ArchiveNumberRangeInput("INV", "Invoices", 5, IsDefault: true), default)));
        Assert.Equal(new ArchiveNumber("INV", 17), await NumberOfAsync(invoice));
        Assert.Equal(new ArchiveNumber("ASN", 17), await NumberOfAsync(letter));
        Assert.Equal(["INV", "ASN"], Config.ResolveBarcodeOptions().Ranges.Select(r => r.Prefix));
        Assert.Contains("\"INV\"", File.ReadAllText(AppConfigLoader.ConfigPath(site.DataFolder)));

        Assert.Equal("Prefix", (await NumbersAsync(n => n.SaveRangeAsync(null, new ArchiveNumberRangeInput("inv", "", 5, false), default)))!.Field);
        Assert.Equal("Prefix", (await NumbersAsync(n => n.SaveRangeAsync(null, new ArchiveNumberRangeInput("R2", "", 5, false), default)))!.Field);
        Assert.Equal("Digits", (await NumbersAsync(n => n.SaveRangeAsync(null, new ArchiveNumberRangeInput("KV", "", 13, false), default)))!.Field);

        Assert.NotNull(await NumbersAsync(n => n.DeleteRangeAsync("ASN", default)));
        Assert.Null(await NumbersAsync(n => n.SaveRangeAsync(null, new ArchiveNumberRangeInput("KV", "Verein", 5, false), default)));
        Assert.Null(await NumbersAsync(n => n.DeleteRangeAsync("KV", default)));
        Assert.Equal(["INV", "ASN"], Config.ResolveBarcodeOptions().Ranges.Select(r => r.Prefix));
    }

    [DbFact]
    public async Task Numbers_of_before_belong_to_the_default_range_and_unknown_letters_become_a_range()
    {
        await StartAsync();
        var old = await DocAsync("Alt", null, 12);
        await DocAsync("Verein", "KV", 3);

        await NumbersAsync(async n => { await n.AdoptAsync(default); return true; });
        Assert.Equal(new ArchiveNumber("ASN", 12), await NumberOfAsync(old));
        Assert.Equal(["ASN", "RE", "KV"], Config.ResolveBarcodeOptions().Ranges.Select(r => r.Prefix));
    }

    [DbFact]
    public async Task The_metadata_file_carries_the_range()
    {
        await StartAsync();
        await DocAsync("Brief", "ASN", 17);

        using var scope = site.Services.CreateScope();
        var sidecars = scope.ServiceProvider.GetRequiredService<DocumentSidecarService>();
        async Task<ArchiveNumber?> AppliedAsync(string json)
        {
            var document = new Document();
            await sidecars.ApplyAsync(document, DocumentSidecar.TryParse(System.Text.Encoding.UTF8.GetBytes(json))!, null, default);
            return document.GetArchiveNumber();
        }

        Assert.Null(await AppliedAsync("""{ "archiveSerialNumber": 17 }"""));   // a file of before: the default range, where it is taken
        Assert.Equal(new ArchiveNumber("ASN", 18), await AppliedAsync("""{ "archiveSerialNumber": 18 }"""));
        Assert.Equal(new ArchiveNumber("RE", 17), await AppliedAsync("""{ "archiveSerialNumber": 17, "archiveNumberPrefix": "re" }"""));
        Assert.Equal(new ArchiveNumber("KV", 17), await AppliedAsync("""{ "archiveSerialNumber": 17, "archiveNumberPrefix": "KV" }"""));
        Assert.NotNull(Config.ResolveBarcodeOptions().FindRange("KV"));

        var written = await sidecars.BuildAsync(new Document { ArchiveSerialNumber = 17, ArchiveNumberPrefix = "RE" }, default);
        Assert.Contains("\"archiveNumberPrefix\": \"RE\"", System.Text.Encoding.UTF8.GetString(written.ToJson()));
    }

    [DbFact]
    public async Task The_camera_finds_the_paper_of_a_range()
    {
        await StartAsync();
        await DocAsync("Brief", "ASN", 17);
        var invoice = await DocAsync("Rechnung", "RE", 17);
        await DocAsync("Rechnung 5", "RE", 5);
        var client = site.Browser();
        var login = await client.GetStringAsync("/Account/Login");
        await client.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Browser.Antiforgery(login), ["Input.Username"] = PaperFactory.AdminUser, ["Input.Password"] = PaperFactory.AdminPassword,
        }));
        var token = Browser.Antiforgery(await client.GetStringAsync($"/Documents/Edit?id={invoice}"));

        async Task<(string? Title, string? Text, string? Range)> ScanAsync(string code, string? range = null)
        {
            var form = new MultipartFormDataContent { { new StringContent(token), "__RequestVerificationToken" }, { new ByteArrayContent(QrPicture(code)), "image", "label.png" } };
            if (range is not null)
            {
                form.Add(new StringContent(range), "range");
            }

            var found = await JsonAsync(await client.PostAsync("/Documents/ScanCode", form));
            return (found.GetProperty("title").GetString(), found.GetProperty("text").GetString(), found.GetProperty("range").GetString());
        }

        Assert.Equal(("Rechnung", "RE 0017", "RE"), await ScanAsync("RE0017"));
        Assert.Equal(("Brief", "ASN 00017", "ASN"), await ScanAsync("ASN00017"));
        Assert.Equal(("Brief", "ASN 00017", "ASN"), await ScanAsync("17"));          // in both: the first range
        Assert.Equal(("Rechnung 5", "RE 0005", "RE"), await ScanAsync("5"));         // only in the second one
        Assert.Equal(("Rechnung", "RE 0017", "RE"), await ScanAsync("17", "RE"));    // the range chosen on the document page
        Assert.Equal((null, "ASN 00005", "ASN"), await ScanAsync("5", "ASN"));
    }

    private static byte[] QrPicture(string text)
    {
        var matrix = new ZXing.QrCode.QRCodeWriter().encode(text, ZXing.BarcodeFormat.QR_CODE, 300, 300);
        using var bitmap = new SkiaSharp.SKBitmap(300, 300);
        for (var y = 0; y < 300; y++)
        {
            for (var x = 0; x < 300; x++)
            {
                bitmap.SetPixel(x, y, matrix[x, y] ? SkiaSharp.SKColors.Black : SkiaSharp.SKColors.White);
            }
        }

        using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [DbFact]
    public async Task The_pages_show_the_ranges_and_print_labels_of_one()
    {
        await StartAsync();
        var invoice = await DocAsync("Rechnung", "RE", 17);
        var browser = new Browser(site);
        await browser.SignInAsync("/Account/Login", PaperFactory.AdminUser, PaperFactory.AdminPassword);

        var settings = await (await browser.GetAsync("/System/ArchiveNumbers")).Content.ReadAsStringAsync();
        Assert.Contains("RE 0001", settings);
        Assert.Contains("data-next=\"18\"", settings);

        var document = await (await browser.GetAsync($"/Documents/Edit?id={invoice}")).Content.ReadAsStringAsync();
        Assert.Contains("name=\"Input.ArchiveNumberPrefix\"", document);
        Assert.Contains("RE 0017", document);
        Assert.Contains("RE 0017", await (await browser.GetAsync("/Documents?AsnRange=RE&View=list")).Content.ReadAsStringAsync());
        Assert.DoesNotContain("RE 0017", await (await browser.GetAsync("/Documents?AsnRange=ASN&View=list")).Content.ReadAsStringAsync());

        var labels = await browser.PostAsync("/System/ArchiveNumbers?handler=Labels", new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Browser.Antiforgery(settings),
            ["Input.Range"] = "RE", ["Input.Format"] = "avery-l7160", ["Input.Start"] = "18", ["Input.Count"] = "2", ["Input.Kind"] = "Qr", ["Input.ShowText"] = "true",
        });
        Assert.Equal(HttpStatusCode.OK, labels.StatusCode);
        Assert.Equal("application/pdf", labels.Content.Headers.ContentType?.MediaType);
        var codes = BarcodeReader.Scan(await labels.Content.ReadAsByteArrayAsync(), ".pdf", Config.ResolveBarcodeOptions());
        Assert.Equal(new ArchiveNumber("RE", 18), codes!.AsnOn([1]));
        Assert.Equal(new ArchiveNumber("RE", 20), await NumbersAsync(n => n.NextFreeAsync("RE", default)));

        // a new range by its form, a wrong one is said at its field
        var form = await (await browser.GetAsync("/System/ArchiveNumbers/Range")).Content.ReadAsStringAsync();
        Dictionary<string, string> Range(string prefix) => new()
        {
            ["__RequestVerificationToken"] = Browser.Antiforgery(form), ["Input.Name"] = "Verein", ["Input.Prefix"] = prefix, ["Input.Digits"] = "5", ["Input.IsDefault"] = "false",
        };
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsync("/System/ArchiveNumbers/Range", Range("RE"))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.PostAsync("/System/ArchiveNumbers/Range", Range("KV"))).StatusCode);
        Assert.Equal("Verein", Config.ResolveBarcodeOptions().FindRange("KV")?.Name);
    }

    [DbFact]
    public async Task The_labels_offer_a_new_range_and_choose_it_when_it_is_saved()
    {
        await StartAsync();
        Config.Barcodes!.Ranges = [new()];
        var browser = new Browser(site);
        await browser.SignInAsync("/Account/Login", PaperFactory.AdminUser, PaperFactory.AdminPassword);

        // one range: it shows all the same, with the way to a second one
        var settings = await (await browser.GetAsync("/System/ArchiveNumbers")).Content.ReadAsStringAsync();
        Assert.Contains("name=\"Input.Range\"", settings);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(settings, "<option value=\"ASN\""));
        Assert.Contains("href=\"/System/ArchiveNumbers/Range?back=labels\"", settings);

        var form = await (await browser.GetAsync("/System/ArchiveNumbers/Range?back=labels")).Content.ReadAsStringAsync();
        Assert.Contains("href=\"/System/ArchiveNumbers#an-panel-labels\"", form);
        var saved = await browser.PostAsync("/System/ArchiveNumbers/Range", new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Browser.Antiforgery(form), ["Back"] = "labels",
            ["Input.Name"] = "Verein", ["Input.Prefix"] = "KV", ["Input.Digits"] = "5", ["Input.IsDefault"] = "false",
        });
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal("/System/ArchiveNumbers?range=KV#an-panel-labels", saved.Headers.Location!.OriginalString);

        var back = await (await browser.GetAsync("/System/ArchiveNumbers?range=KV")).Content.ReadAsStringAsync();
        Assert.Matches("<option value=\"KV\"[^>]*selected", back);
        Assert.Contains("data-labels-next>1<", back);
    }
}
