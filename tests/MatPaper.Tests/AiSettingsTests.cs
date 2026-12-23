using System.Net;
using MatPaper.Configuration;
using MatPaper.Services.Ai;
using MatPaper.Tests.Support;

namespace MatPaper.Tests;

/// <summary>The card MatAi of System › App connections: connected by hand, tested and disconnected, and the key nowhere but in its encrypted file.</summary>
public sealed class AiSettingsTests(MatAiFactory site) : IClassFixture<MatAiFactory>
{
    private const string Page = "/System/AppConnections";
    private const string Url = MatAiFactory.Url;
    private const string Key = MatAiFactory.Key;

    private string AppJson => File.ReadAllText(AppConfigLoader.ConfigPath(site.DataFolder));

    private async Task<Browser> AdminAsync()
    {
        var admin = new Browser(site);
        Assert.Equal(HttpStatusCode.Redirect, (await admin.SignInAsync("/Account/Login", PaperFactory.AdminUser, PaperFactory.AdminPassword)).StatusCode);
        return admin;
    }

    private static async Task<string> HtmlAsync(Browser browser) => WebUtility.HtmlDecode(await (await browser.GetAsync(Page)).Content.ReadAsStringAsync());

    private static async Task<(HttpStatusCode Status, string Html)> PostAsync(Browser browser, string handler, params (string Name, string Value)[] form)
    {
        var page = await (await browser.GetAsync(Page)).Content.ReadAsStringAsync();
        var fields = form.ToDictionary(f => f.Name, f => f.Value);
        fields["__RequestVerificationToken"] = Browser.Antiforgery(page);
        var response = await browser.PostAsync(Page + "?handler=" + handler, fields);
        return (response.StatusCode, WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    private void Disconnected()
    {
        site.Ai.Reset();
        site.Get<AiKeyStore>().Delete();
        site.Get<AppConfig>().Ai = new AiConfig();
        site.Get<IAiGateway>().Reset();
    }

    [DbFact]
    public async Task At_first_it_is_off_and_says_in_one_sentence_what_it_does()
    {
        Disconnected();
        var admin = await AdminAsync();
        admin.Set(".AspNetCore.Culture", "c=de-DE|uic=de-DE");
        var html = await HtmlAsync(admin);
        Assert.Contains("Eingeschaltet sendet MatPaper den Text neuer Dokumente an MatAi.", html, StringComparison.Ordinal);
        Assert.Contains("Was wird gesendet?", html, StringComparison.Ordinal);
        Assert.Contains("name=\"Ai.Key\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=AiRemove", html, StringComparison.Ordinal);
        Assert.DoesNotMatch("<input[^>]*id=\"Ai_Enabled\"[^>]*checked", html);

        admin.Set(".AspNetCore.Culture", "c=en-US|uic=en-US");
        Assert.Contains("When on, MatPaper sends the text of new documents to MatAi.", await HtmlAsync(admin), StringComparison.Ordinal);
        Assert.Empty(site.Ai.Calls);
    }

    [DbFact]
    public async Task The_key_is_kept_encrypted_and_shown_nowhere()
    {
        Disconnected();
        var admin = await AdminAsync();
        Assert.Equal(HttpStatusCode.Redirect, (await PostAsync(admin, "Ai", ("Ai.Enabled", "true"), ("Ai.Url", "ai.test/v1/"), ("Ai.Key", Key), ("Ai.Model", "house/llama"))).Status);

        var gateway = site.Get<IAiGateway>();
        Assert.True(gateway.IsAvailable);
        Assert.Equal(new AiConnection(AiConnectionSource.ByHand, Url, "house/llama", AiKeyState.Saved), gateway.Connection);
        var saved = AppConfigLoader.Load(site.DataFolder).Ai;
        Assert.Equal((true, Url, "house/llama"), (saved.Enabled, saved.Url, saved.Model));

        var html = await HtmlAsync(admin);
        Assert.Contains(Url, html, StringComparison.Ordinal);
        Assert.Contains("ai.test.", html, StringComparison.Ordinal);
        Assert.All(new[]
        {
            html, AppJson, await File.ReadAllTextAsync(Path.Combine(site.DataFolder, "secrets", "ai.key")), site.Log.Text,
            await site.Api().GetStringAsync("/api"), await site.Api().GetStringAsync("/api/connections"), await site.Api().GetStringAsync("/api/configure"), await site.Api().GetStringAsync("/api/state"),
        }, text => Assert.DoesNotContain(Key, text, StringComparison.Ordinal));

        // left blank it stays, and the switch alone can be turned off
        await PostAsync(admin, "Ai", ("Ai.Enabled", "false"), ("Ai.Url", Url), ("Ai.Key", ""), ("Ai.Model", "default"));
        Assert.Equal(Key, site.Get<AiKeyStore>().KeyFor(Url));
        Assert.False(gateway.IsAvailable);
        Assert.Null(site.Get<AppConfig>().Ai.Model);
        Assert.Empty(site.Ai.Calls);
    }

    [DbFact]
    public async Task Another_address_needs_its_key_again()
    {
        Disconnected();
        var admin = await AdminAsync();
        await PostAsync(admin, "Ai", ("Ai.Enabled", "true"), ("Ai.Url", Url), ("Ai.Key", Key));

        var (status, html) = await PostAsync(admin, "AiTest", ("Ai.Enabled", "true"), ("Ai.Url", "https://evil.test/v1"), ("Ai.Key", ""));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("href=\"#Ai_Key\"", html, StringComparison.Ordinal);
        Assert.Equal(Url, site.Get<AppConfig>().Ai.Url);
        Assert.Empty(site.Ai.Calls);
        Assert.DoesNotContain(Key, html, StringComparison.Ordinal);
    }

    [DbTheory]
    [InlineData("", "", "Ai_Url")]
    [InlineData("ftp://ai.test", "sk", "Ai_Url")]
    [InlineData("https://ai.test/v1?x=1", "sk", "Ai_Url")]
    [InlineData("https://ai.test/v1", "", "Ai_Key")]
    [InlineData("https://ai.test/v1", "two words", "Ai_Key")]
    [InlineData("https://ai.test/v1", "schlüssel", "Ai_Key")]
    public async Task What_cannot_work_is_not_saved(string url, string key, string field)
    {
        Disconnected();
        var (status, html) = await PostAsync(await AdminAsync(), "Ai", ("Ai.Enabled", "true"), ("Ai.Url", url), ("Ai.Key", key));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains($"href=\"#{field}\"", html, StringComparison.Ordinal);
        Assert.False(site.Get<AppConfig>().Ai.Enabled);
        Assert.Equal(AiKeyState.None, site.Get<AiKeyStore>().State);
    }

    [DbFact]
    public async Task The_test_saves_first_and_offers_the_models_of_the_server()
    {
        Disconnected();
        var admin = await AdminAsync();
        site.Ai.Say(new { ok = true });
        Assert.Equal(HttpStatusCode.Redirect, (await PostAsync(admin, "AiTest", ("Ai.Enabled", "false"), ("Ai.Url", Url), ("Ai.Key", Key), ("Ai.Model", ""))).Status);

        Assert.Equal([Url + "/models", Url + "/chat/completions"], site.Ai.Calls.Select(c => c.Url));
        Assert.All(site.Ai.Calls, call => Assert.Equal("Bearer " + Key, call.Authorization));
        var html = await HtmlAsync(admin);
        Assert.Matches("<select[^>]*id=\"Ai_Model\"", html);
        Assert.Contains("value=\"house/llama\"", html, StringComparison.Ordinal);
        Assert.Matches("<option selected=\"selected\" value=\"default\"", html);
    }

    [DbFact]
    public async Task A_failure_is_shown_with_its_time_until_the_settings_change()
    {
        Disconnected();
        var admin = await AdminAsync();
        admin.Set(".AspNetCore.Culture", "c=en-US|uic=en-US");
        site.Ai.Refuse(401, "invalid_api_key", "Unknown key " + Key);
        await PostAsync(admin, "AiTest", ("Ai.Enabled", "true"), ("Ai.Url", Url), ("Ai.Key", Key));

        var html = await HtmlAsync(admin);
        Assert.Contains("The key is refused. Enter a new one.", html, StringComparison.Ordinal);
        Assert.Contains("HTTP 401 · Unknown key ***", html, StringComparison.Ordinal);
        Assert.Contains("Next try: ", html, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, html, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, site.Log.Text, StringComparison.Ordinal);

        await PostAsync(admin, "Ai", ("Ai.Enabled", "true"), ("Ai.Url", Url), ("Ai.Key", Key));
        Assert.DoesNotContain("HTTP 401", await HtmlAsync(admin), StringComparison.Ordinal);
    }

    [DbFact]
    public async Task After_a_restore_the_page_asks_for_the_key()
    {
        site.Connect();
        site.Get<AiKeyStore>().Delete();        // no backup holds it
        var admin = await AdminAsync();
        admin.Set(".AspNetCore.Culture", "c=en-US|uic=en-US");
        Assert.Contains("Enter the key for this address.", await HtmlAsync(admin), StringComparison.Ordinal);
        Assert.False(site.Get<IAiGateway>().IsAvailable);
    }

    [DbFact]
    public async Task Disconnecting_deletes_the_key_and_switches_it_off()
    {
        site.Connect();
        var admin = await AdminAsync();
        Assert.Contains("handler=AiRemove", await HtmlAsync(admin), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, (await PostAsync(admin, "AiRemove")).Status);
        Assert.False(File.Exists(Path.Combine(site.DataFolder, "secrets", "ai.key")));
        var ai = AppConfigLoader.Load(site.DataFolder).Ai;
        Assert.Equal((false, null, null), (ai.Enabled, ai.Url, ai.Model));
        Assert.False(site.Get<IAiGateway>().IsAvailable);
    }

    [DbFact]
    public async Task An_error_in_one_form_leaves_the_others_filled()
    {
        site.Connect();
        site.Get<AppConfig>().Mail = new MailConfig { SenderName = "Kanzlei Beispiel" };
        var admin = await AdminAsync();

        var ai = (await PostAsync(admin, "Ai", ("Ai.Enabled", "true"), ("Ai.Url", "ftp://x"))).Html;
        Assert.Contains("value=\"Kanzlei Beispiel\"", ai, StringComparison.Ordinal);
        Assert.Contains("value=\"ftp://x\"", ai, StringComparison.Ordinal);

        var mail = (await PostAsync(admin, "Mail", ("Mail.TaxAdvisorEmail", "no address"))).Html;
        Assert.Contains($"value=\"{Url}\"", mail, StringComparison.Ordinal);
        Assert.Matches("<input[^>]*checked[^>]*id=\"Ai_Enabled\"|<input[^>]*id=\"Ai_Enabled\"[^>]*checked", mail);
    }
}

/// <summary>With <c>MATAI_*</c>, as Mattiverse sets them.</summary>
public sealed class MatAiVariablesFactory : MatAiFactory
{
    public MatAiVariablesFactory()
    {
        Environment.SetEnvironmentVariable("MATAI_URL", "https://matai.test/v1");
        Environment.SetEnvironmentVariable("MATAI_KEY", "key-from-variables");
        Environment.SetEnvironmentVariable("MATAI_MODEL", null);
    }
}

public sealed class AiVariablesTests(MatAiVariablesFactory site) : IClassFixture<MatAiVariablesFactory>
{
    private const string Page = "/System/AppConnections";

    [DbFact]
    public async Task The_variables_are_shown_read_only_and_only_the_switch_can_be_used()
    {
        Assert.False(site.Get<IAiGateway>().IsAvailable);

        var admin = new Browser(site);
        await admin.SignInAsync("/Account/Login", PaperFactory.AdminUser, PaperFactory.AdminPassword);
        var html = await (await admin.GetAsync(Page)).Content.ReadAsStringAsync();
        Assert.Contains("id=\"locked-ai-url\" type=\"text\" value=\"https://matai.test/v1\" disabled", html, StringComparison.Ordinal);
        Assert.Contains("id=\"locked-ai-model\" type=\"text\" value=\"default\" disabled", html, StringComparison.Ordinal);
        Assert.Contains("MATAI_URL", html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"Ai.Key\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=AiRemove", html, StringComparison.Ordinal);
        Assert.DoesNotContain("key-from-variables", html, StringComparison.Ordinal);

        // an address that is posted all the same is ignored
        await admin.PostAsync(Page + "?handler=Ai", new Dictionary<string, string>
        {
            ["Ai.Enabled"] = "true", ["Ai.Url"] = "https://evil.test/v1", ["Ai.Key"] = "x", ["__RequestVerificationToken"] = Browser.Antiforgery(html),
        });
        Assert.True(site.Get<IAiGateway>().IsAvailable);
        Assert.Null(site.Get<AppConfig>().Ai.Url);
        Assert.Equal(AiKeyState.None, site.Get<AiKeyStore>().State);
        Assert.Equal("https://matai.test/v1", site.Get<IAiGateway>().Connection.Url);
        Assert.DoesNotContain("key-from-variables", await site.Api().GetStringAsync("/api/connections"), StringComparison.Ordinal);
        Assert.DoesNotContain("matai.test", await File.ReadAllTextAsync(AppConfigLoader.ConfigPath(site.DataFolder)), StringComparison.Ordinal);
    }
}
