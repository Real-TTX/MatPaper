using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatPaper.Api;
using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatPaper.Tests;

/// <summary>
/// The sign-in of a device in the browser (<c>/api/v1/device/start</c>, <c>/poll</c>, the confirm page <c>/Account/Apps/Link</c>) and the page Connected
/// apps: the key an app gets is a normal key of the API, given once, listed and disconnected apart from the personal keys (the whole app, PostgreSQL).
/// </summary>
public sealed partial class DeviceSignInTests(PaperFactory site) : IClassFixture<PaperFactory>
{
    private const string Password = "Device-Passw0rd!";

    [DbFact]
    public async Task Start_answers_the_codes_and_the_address_of_the_confirm_page_and_keeps_only_a_hash()
    {
        var start = await StartAsync("thixpaper", "ANNA-PC\u0007\n" + new string('x', 200));
        var deviceCode = start.GetProperty("deviceCode").GetString()!;
        var userCode = start.GetProperty("userCode").GetString()!;

        Assert.Equal(43, deviceCode.Length);
        Assert.Matches(UserCodePattern(), userCode);
        Assert.Equal("http://localhost/Account/Apps/Link?code=" + userCode, start.GetProperty("verificationUrl").GetString());
        Assert.Equal(5, start.GetProperty("interval").GetInt32());
        Assert.Equal(600, start.GetProperty("expiresIn").GetInt32());

        using var scope = site.Services.CreateScope();
        var link = await scope.ServiceProvider.GetRequiredService<AppDbContext>().DeviceLinks.AsNoTracking().SingleAsync(d => d.UserCode == userCode);
        Assert.Equal(ApiKeyAuthentication.Hash(deviceCode), link.DeviceCodeHash);
        Assert.Equal("thixpaper", link.Client);
        Assert.Equal(120, link.DeviceName.Length);
        Assert.StartsWith("ANNA-PCxxx", link.DeviceName);
        Assert.Equal(DeviceLinkState.Pending, link.State);

        // nothing said: an app and an unknown device
        var anonymous = await StartAsync("", "  ");
        using var scope2 = site.Services.CreateScope();
        var other = await scope2.ServiceProvider.GetRequiredService<AppDbContext>().DeviceLinks.AsNoTracking()
            .SingleAsync(d => d.UserCode == anonymous.GetProperty("userCode").GetString());
        Assert.Equal("app", other.Client);
        Assert.False(string.IsNullOrWhiteSpace(other.DeviceName));
    }

    [Fact]
    public void The_apps_MatPaper_knows_have_their_names_any_other_client_its_own()
    {
        Assert.Equal("ThixPaper", DeviceSignInService.AppName("thixpaper"));
        Assert.Equal("MatPaper (iOS)", DeviceSignInService.AppName("matpaper-ios"));
        Assert.Equal("MatPaper (iOS)", DeviceSignInService.AppName("MatPaper-iOS"));
        Assert.Equal("some-script", DeviceSignInService.AppName("some-script"));
        Assert.Equal(string.Empty, DeviceSignInService.AppName(null));
    }

    [DbFact]
    public async Task The_confirm_page_names_the_iPhone_app()
    {
        var browser = await SignedInAsync("ios-anna", "Anna iPhone");
        var start = await StartAsync("matpaper-ios", "iPhone von Anna");
        var html = await (await browser.GetAsync("/Account/Apps/Link?code=" + start.GetProperty("userCode").GetString())).Content.ReadAsStringAsync();
        Assert.Contains("MatPaper (iOS)", html);
        Assert.Contains("iPhone von Anna", html);
        Assert.DoesNotContain("matpaper-ios", html);
    }

    [DbFact]
    public async Task Allowed_in_the_browser_the_device_gets_a_working_key_exactly_once()
    {
        var browser = await SignedInAsync("anna", "Anna Beispiel");
        var start = await StartAsync("thixpaper", "ANNA-PC");
        var deviceCode = start.GetProperty("deviceCode").GetString()!;
        var userCode = start.GetProperty("userCode").GetString()!;

        var waiting = await PollAsync(deviceCode);
        Assert.Equal((HttpStatusCode)428, waiting.StatusCode);
        Assert.False(string.IsNullOrEmpty((await JsonAsync(waiting)).GetProperty("errors").GetProperty("").GetString()));

        // the confirm page shows the code and the device
        var page = await browser.GetAsync("/Account/Apps/Link?code=" + userCode);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains(userCode, html);
        Assert.Contains("ANNA-PC", html);
        Assert.Contains("ThixPaper", html);

        var allowed = await DecideAsync(browser, userCode, "Allow");
        Assert.Equal(HttpStatusCode.Redirect, allowed.StatusCode);
        Assert.Equal("/Account/Apps", Browser.PathOf(allowed.Headers.Location!));

        var granted = await PollAsync(deviceCode);
        Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        var answer = await JsonAsync(granted);
        var token = answer.GetProperty("token").GetString()!;
        Assert.StartsWith("mp_", token);
        Assert.Equal("Anna Beispiel", answer.GetProperty("accountName").GetString());

        var me = await JsonAsync(await Client(token).GetAsync("/api/v1/me"));
        Assert.Equal("anna", me.GetProperty("username").GetString());
        Assert.True(me.GetProperty("canWrite").GetBoolean());
        Assert.Equal("ThixPaper · ANNA-PC", me.GetProperty("keyName").GetString());
        Assert.Contains("filing", me.GetProperty("features").EnumerateArray().Select(f => f.GetString()));

        // only the hash of the key is kept, marked with the app and the device
        using (var scope = site.Services.CreateScope())
        {
            var key = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ApiKeys.AsNoTracking().SingleAsync(k => k.KeyHash == ApiKeyAuthentication.Hash(token));
            Assert.Equal("thixpaper", key.Client);
            Assert.Equal("ANNA-PC", key.DeviceName);
            Assert.True(key.CanWrite);
        }

        var again = await PollAsync(deviceCode);
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.False(string.IsNullOrEmpty((await JsonAsync(again)).GetProperty("errors").GetProperty("").GetString()));

        // the code is used up: the confirm page asks for one
        var used = await (await browser.GetAsync("/Account/Apps/Link?code=" + userCode)).Content.ReadAsStringAsync();
        Assert.Contains("name=\"Code\"", used);
        Assert.DoesNotContain("handler=Allow", used);
    }

    [DbFact]
    public async Task Denied_or_expired_the_poll_is_a_400()
    {
        var browser = await SignedInAsync("bert", "Bert");
        var denied = await StartAsync("thixpaper", "BERT-PC");
        var deny = await DecideAsync(browser, denied.GetProperty("userCode").GetString()!, "Deny");
        Assert.Equal(HttpStatusCode.Redirect, deny.StatusCode);
        Assert.Equal("/Account/Apps", Browser.PathOf(deny.Headers.Location!));
        var poll = await PollAsync(denied.GetProperty("deviceCode").GetString()!);
        Assert.Equal(HttpStatusCode.BadRequest, poll.StatusCode);
        Assert.True((await JsonAsync(poll)).GetProperty("errors").TryGetProperty("", out _));

        var expired = await StartAsync("thixpaper", "BERT-LAPTOP");
        var userCode = expired.GetProperty("userCode").GetString()!;
        using (var scope = site.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().DeviceLinks.Where(d => d.UserCode == userCode)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.ExpiresDate, DateTime.UtcNow.AddSeconds(-1)));
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await PollAsync(expired.GetProperty("deviceCode").GetString()!)).StatusCode);

        // an expired code cannot be allowed any more
        var late = await DecideAsync(browser, userCode, "Allow", expectForm: false);
        Assert.Equal(HttpStatusCode.OK, late.StatusCode);
        Assert.Contains("name=\"Code\"", await late.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await PollAsync(expired.GetProperty("deviceCode").GetString()!)).StatusCode);
    }

    [DbFact]
    public async Task An_unknown_device_code_or_a_broken_body_is_a_400_as_json()
    {
        var unknown = await PollAsync("this-is-not-a-device-code");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.True((await JsonAsync(unknown)).GetProperty("errors").TryGetProperty("", out _));

        var broken = await Client(null).PostAsync("/api/v1/device/poll", new StringContent("{nope", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, broken.StatusCode);
        Assert.True((await JsonAsync(broken)).GetProperty("errors").TryGetProperty("", out _));

        var form = await Client(null).PostAsync("/api/v1/device/start", new FormUrlEncodedContent(new Dictionary<string, string> { ["client"] = "x" }));
        Assert.Equal(HttpStatusCode.BadRequest, form.StatusCode);
    }

    [DbFact]
    public async Task The_confirm_page_asks_for_the_code_when_it_is_missing_or_unknown_and_takes_it_in_any_case()
    {
        var browser = await SignedInAsync("cora", "Cora");

        var empty = await browser.GetAsync("/Account/Apps/Link");
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        var emptyHtml = await empty.Content.ReadAsStringAsync();
        Assert.Contains("name=\"Code\"", emptyHtml);
        Assert.DoesNotContain("href=\"#Code\"", emptyHtml);

        var unknown = await (await browser.GetAsync("/Account/Apps/Link?code=ZZZZ-0000")).Content.ReadAsStringAsync();
        Assert.Contains("name=\"Code\"", unknown);
        Assert.Contains("href=\"#Code\"", unknown);
        Assert.DoesNotContain("handler=Allow", unknown);

        // typed by hand: small letters, no dash
        var start = await StartAsync("thixpaper", "CORA-PC");
        var userCode = start.GetProperty("userCode").GetString()!;
        var typed = await (await browser.GetAsync("/Account/Apps/Link?Code=" + userCode.Replace("-", string.Empty).ToLowerInvariant())).Content.ReadAsStringAsync();
        Assert.Contains("handler=Allow", typed);
        Assert.Contains("CORA-PC", typed);
    }

    [DbFact]
    public async Task Without_a_session_the_confirm_page_signs_in_first_and_comes_back_with_the_code()
    {
        await CreateUserAsync("dora", "Dora");
        var userCode = (await StartAsync("thixpaper", "DORA-PC")).GetProperty("userCode").GetString()!;
        var browser = new Browser(site);

        var first = await browser.GetAsync("/Account/Apps/Link?code=" + userCode);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        var login = Browser.PathOf(first.Headers.Location!);
        Assert.StartsWith("/Account/Login", login);

        var signedIn = await browser.SignInAsync(login, "dora", Password);
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        Assert.Equal("/Account/Apps/Link?code=" + userCode, Browser.PathOf(signedIn.Headers.Location!));

        var html = await (await browser.GetAsync(Browser.PathOf(signedIn.Headers.Location!))).Content.ReadAsStringAsync();
        Assert.Contains("DORA-PC", html);
        Assert.Contains("handler=Allow", html);
    }

    [DbFact]
    public async Task Connected_apps_lists_the_device_and_disconnects_it_and_the_api_page_shows_only_personal_keys()
    {
        var browser = await SignedInAsync("emil", "Emil");
        var token = await ConnectAsync(browser, "EMIL-PC");
        await browser.GetAsync("/Account/Apps"); // where the decision leads: it shows the notice

        using (var scope = site.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var emil = await db.Users.AsNoTracking().SingleAsync(u => u.Username == "emil");
            var (key, prefix, hash) = ApiKeyAuthentication.NewKey();
            db.ApiKeys.Add(new ApiKey { UserId = emil.Id, Name = "Mein Skript", KeyPrefix = prefix, KeyHash = hash, CreateDate = DateTime.UtcNow, UpdateDate = DateTime.UtcNow });
            await db.SaveChangesAsync();
            _ = key;
        }

        var api = await (await browser.GetAsync("/Account/Api")).Content.ReadAsStringAsync();
        Assert.Contains("Mein Skript", api);
        Assert.DoesNotContain("EMIL-PC", api);
        Assert.Contains("href=\"/Account/Apps\"", api);

        var apps = await browser.GetAsync("/Account/Apps");
        Assert.Equal(HttpStatusCode.OK, apps.StatusCode);
        var html = await apps.Content.ReadAsStringAsync();
        Assert.Contains("EMIL-PC", html);
        Assert.Contains("ThixPaper", html);
        Assert.DoesNotContain("Mein Skript", html);

        var id = Regex.Match(html, "name=\"id\" value=\"(\\d+)\"").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(id));
        var disconnected = await browser.PostAsync("/Account/Apps?handler=Disconnect", new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Browser.Antiforgery(html),
            ["id"] = id,
        });
        Assert.Equal(HttpStatusCode.Redirect, disconnected.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(token).GetAsync("/api/v1/me")).StatusCode);
        Assert.DoesNotContain("EMIL-PC</strong>", await (await browser.GetAsync("/Account/Apps")).Content.ReadAsStringAsync());

        // someone else's app cannot be disconnected from here
        var otherBrowser = await SignedInAsync("fritz", "Fritz");
        var otherToken = await ConnectAsync(otherBrowser, "FRITZ-PC");
        string otherId;
        using (var scope = site.Services.CreateScope())
        {
            otherId = (await scope.ServiceProvider.GetRequiredService<AppDbContext>().ApiKeys.AsNoTracking()
                .SingleAsync(k => k.KeyHash == ApiKeyAuthentication.Hash(otherToken))).Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var page = await (await browser.GetAsync("/Account/Apps")).Content.ReadAsStringAsync();
        await browser.PostAsync("/Account/Apps?handler=Disconnect", new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Browser.Antiforgery(page),
            ["id"] = otherId,
        });
        Assert.Equal(HttpStatusCode.OK, (await Client(otherToken).GetAsync("/api/v1/me")).StatusCode);
    }

    [DbFact]
    public async Task Signing_in_again_on_the_same_device_replaces_its_key()
    {
        var browser = await SignedInAsync("gina", "Gina");
        var first = await ConnectAsync(browser, "GINA-PC");
        var second = await ConnectAsync(browser, "GINA-PC");

        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(first).GetAsync("/api/v1/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Client(second).GetAsync("/api/v1/me")).StatusCode);
        Assert.Single(Regex.Matches(await (await browser.GetAsync("/Account/Apps")).Content.ReadAsStringAsync(), "GINA-PC</strong>"));
    }

    [DbFact]
    public async Task The_description_of_the_api_names_the_device_endpoints_without_a_key()
    {
        var doc = await JsonAsync(await Client(null).GetAsync("/api/v1/openapi.json"));
        var paths = doc.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/api/v1/device/start", out var start));
        Assert.True(paths.TryGetProperty("/api/v1/device/poll", out _));
        Assert.Empty(start.GetProperty("post").GetProperty("security")[0].EnumerateObject());
        Assert.True(start.GetProperty("post").TryGetProperty("requestBody", out _));
    }

    private async Task<string> ConnectAsync(Browser browser, string device)
    {
        var start = await StartAsync("thixpaper", device);
        Assert.Equal(HttpStatusCode.Redirect, (await DecideAsync(browser, start.GetProperty("userCode").GetString()!, "Allow")).StatusCode);
        var granted = await PollAsync(start.GetProperty("deviceCode").GetString()!);
        Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        return (await JsonAsync(granted)).GetProperty("token").GetString()!;
    }

    private async Task<JsonElement> StartAsync(string client, string deviceName)
    {
        var response = await Client(null).PostAsJsonAsync("/api/v1/device/start", new { client, deviceName });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await JsonAsync(response);
    }

    private Task<HttpResponseMessage> PollAsync(string deviceCode) => Client(null).PostAsJsonAsync("/api/v1/device/poll", new { deviceCode });

    /// <summary>Allow or Deny on the confirm page; <paramref name="expectForm"/>: the page shows the device (else it asks for the code and has no token of its own).</summary>
    private static async Task<HttpResponseMessage> DecideAsync(Browser browser, string userCode, string handler, bool expectForm = true)
    {
        var html = await (await browser.GetAsync("/Account/Apps/Link?code=" + Uri.EscapeDataString(userCode))).Content.ReadAsStringAsync();
        if (expectForm)
        {
            Assert.Contains("handler=" + handler, html);
        }

        return await browser.PostAsync("/Account/Apps/Link?handler=" + handler, new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Browser.Antiforgery(html),
            ["Code"] = userCode,
        });
    }

    private async Task CreateUserAsync(string username, string displayName)
    {
        using var scope = site.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SignInService>()
            .CreateUserAsync(username, displayName, null, Password, "User", isActive: true, actingUserId: null);
    }

    private async Task<Browser> SignedInAsync(string username, string displayName)
    {
        await CreateUserAsync(username, displayName);
        var browser = new Browser(site);
        var signedIn = await browser.SignInAsync("/Account/Login", username, Password);
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        return browser;
    }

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

    [GeneratedRegex("^[ABCDEFGHJKMNPQRSTUVWXYZ]{4}-[0-9]{4}$")]
    private static partial Regex UserCodePattern();
}

/// <summary>Through MatIdentity the address of the confirm page with its code survives the sign-in too.</summary>
public sealed class DeviceSignInIdentityTests(IdentityFactory site) : IClassFixture<IdentityFactory>
{
    [DbFact]
    public async Task The_confirm_page_goes_to_matidentity_and_the_way_back_keeps_the_code()
    {
        var browser = site.Browser();
        var first = await browser.GetAsync("/Account/Apps/Link?code=WXYZ-1234");
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        var login = Browser.PathOf(first.Headers.Location!);
        Assert.StartsWith("/Account/Login", login);
        Assert.Contains(Uri.EscapeDataString("/Account/Apps/Link?code=WXYZ-1234"), login);

        var second = await browser.GetAsync(login);
        Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
        Assert.StartsWith(IdentityFactory.Authority, second.Headers.Location!.OriginalString);

        using var scope = site.Services.CreateScope();
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Scheme = "http";
        http.Request.Host = new Microsoft.AspNetCore.Http.HostString("localhost");
        var person = new MatPlatform.MatIdentityPerson("sub-device", "device.person@example.com", "Device Person", "deviceperson", "user", "id-token",
            new System.Security.Claims.ClaimsPrincipal());
        Assert.Equal("/Account/Apps/Link?code=WXYZ-1234", await MatPlatform.MatIdentitySignIn.CompleteSignInAsync(http, person, "/Account/Apps/Link?code=WXYZ-1234"));
    }
}
