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
/// The administration part of the API (<c>/api/v1/tasks/…</c>): import rules and groups, export tasks, the task history, connections – admin only,
/// changes only with a key that may write, the checks and messages of the System pages, secrets never in an answer (the whole app, PostgreSQL).
/// </summary>
public sealed class TaskApiTests(PaperFactory site) : IClassFixture<PaperFactory>
{
    private sealed record Seeded(string AdminWrite, string AdminRead, string AliceWrite, long AdminId, long Tag, long Correspondent, long Location, long Recipient);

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
            var alice = await signIn.CreateUserAsync("alice", "Alice", null, "Alice-Passw0rd!", "User", isActive: true, actingUserId: null);
            var admin = await db.Users.SingleAsync(u => u.Username == PaperFactory.AdminUser);

            var now = DateTime.UtcNow;
            var tag = new Tag { Name = "Finanzamt", CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created };
            var correspondent = new Correspondent { Name = "Stadtwerke", CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created };
            var location = new StorageLocation
            {
                Name = "Archiv", Kind = StorageKind.Local, RootPath = Path.Combine(site.DataFolder, "archiv"), PathTemplate = "{Year}/{Title}",
                CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created,
            };
            var recipient = new Recipient { Name = "Firma A GmbH", CreateDate = now, UpdateDate = now, UpdateState = UpdateState.Created };
            db.AddRange(tag, correspondent, location, recipient);

            string Key(long userId, string name, bool write)
            {
                var (key, prefix, hash) = ApiKeyAuthentication.NewKey();
                db.ApiKeys.Add(new ApiKey { UserId = userId, Name = name, KeyPrefix = prefix, KeyHash = hash, CanWrite = write, CreateDate = now, UpdateDate = now });
                return key;
            }

            var adminWrite = Key(admin.Id, "ThixPaper", write: true);
            var adminRead = Key(admin.Id, "read", write: false);
            var aliceWrite = Key(alice.Id, "alice", write: true);
            await db.SaveChangesAsync();

            _seededFor = site.DatabaseName;
            return _seeded = new Seeded(adminWrite, adminRead, aliceWrite, admin.Id, tag.Id, correspondent.Id, location.Id, recipient.Id);
        }
        finally
        {
            Gate.Release();
        }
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
        Assert.True(response.StatusCode == expected, $"Expected {expected}, got {response.StatusCode}: {text}");
        Assert.True(response.Content.Headers.ContentType?.MediaType == "application/json", $"Not JSON ({response.StatusCode}): {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static Task<HttpResponseMessage> Patch(HttpClient client, string path, object body)
        => client.PatchAsync(path, JsonContent.Create(body));

    private static Dictionary<string, string> Errors(JsonElement answer)
        => answer.GetProperty("errors").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? string.Empty);

    private async Task<long> CreateFolderRuleAsync(HttpClient client, string name, string? folder = null, object? extra = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["type"] = "filesystem",
            ["filesystem"] = new { sourcePath = folder ?? Path.Combine(site.DataFolder, "watch-" + Guid.NewGuid().ToString("N")[..6]), pattern = "*.pdf" },
        };
        if (extra is Dictionary<string, object?> more)
        {
            foreach (var (k, v) in more) { body[k] = v; }
        }

        var created = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/imports", body), HttpStatusCode.Created);
        return created.GetProperty("id").GetInt64();
    }

    private T Service<T>(IServiceScope scope) where T : notnull => scope.ServiceProvider.GetRequiredService<T>();

    // ---------------------------------------------------------------- who may

    [DbFact]
    public async Task Everything_is_403_for_a_key_of_someone_who_is_no_administrator()
    {
        var s = await SeedAsync();
        var alice = Client(s.AliceWrite);
        string[] gets =
        [
            "/api/v1/tasks/imports", "/api/v1/tasks/imports/1", "/api/v1/tasks/import-groups", "/api/v1/tasks/exports", "/api/v1/tasks/runs",
            "/api/v1/tasks/runs/1", "/api/v1/tasks/connections", "/api/v1/tasks/storage-locations", "/api/v1/tasks/users", "/api/v1/tasks/imports/1/runs",
            "/api/v1/tasks/imports/1/documents",
        ];
        foreach (var path in gets)
        {
            var response = await alice.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, path + " → " + response.StatusCode);
            Assert.True(Errors(await JsonAsync(response, HttpStatusCode.Forbidden)).ContainsKey(string.Empty));
        }

        string[] posts =
        [
            "/api/v1/tasks/imports", "/api/v1/tasks/imports/1/run", "/api/v1/tasks/imports/1/reset", "/api/v1/tasks/imports/test", "/api/v1/tasks/imports/browse",
            "/api/v1/tasks/import-groups", "/api/v1/tasks/exports", "/api/v1/tasks/connections", "/api/v1/tasks/runs/cancel", "/api/v1/tasks/storage-locations/1/scan",
        ];
        foreach (var path in posts)
        {
            var response = await alice.PostAsJsonAsync(path, new { name = "x" });
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, path + " → " + response.StatusCode);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await Patch(alice, "/api/v1/tasks/connections/1", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.DeleteAsync("/api/v1/tasks/exports/1")).StatusCode);

        // nothing was made in her name
        using var scope = site.Services.CreateScope();
        Assert.False(await Service<AppDbContext>(scope).ImportTasks.AnyAsync(t => t.Name == "x"));
    }

    [DbFact]
    public async Task Me_lists_the_feature_tasks_only_for_an_administrator()
    {
        var s = await SeedAsync();
        var admin = await JsonAsync(await Client(s.AdminRead).GetAsync("/api/v1/me"));
        Assert.Contains("tasks", admin.GetProperty("features").EnumerateArray().Select(f => f.GetString()));
        Assert.Contains("filing", admin.GetProperty("features").EnumerateArray().Select(f => f.GetString()));

        var alice = await JsonAsync(await Client(s.AliceWrite).GetAsync("/api/v1/me"));
        Assert.DoesNotContain("tasks", alice.GetProperty("features").EnumerateArray().Select(f => f.GetString()));
    }

    [DbFact]
    public async Task A_read_key_of_an_administrator_reads_and_tests_but_changes_nothing()
    {
        var s = await SeedAsync();
        var writer = Client(s.AdminWrite);
        var reader = Client(s.AdminRead);
        var id = await CreateFolderRuleAsync(writer, "Lesetest");
        var export = (await JsonAsync(await writer.PostAsJsonAsync("/api/v1/tasks/exports",
            new { name = "Sicherung Lesetest", type = "backup", backup = new { targetPath = "/backup" } }), HttpStatusCode.Created)).GetProperty("id").GetInt64();

        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync($"/api/v1/tasks/imports/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/tasks/runs")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/tasks/users")).StatusCode);

        var refusals = new List<(string, HttpResponseMessage)>
        {
            ("create", await reader.PostAsJsonAsync("/api/v1/tasks/imports", new { name = "nope", type = "filesystem", filesystem = new { sourcePath = "/x" } })),
            ("patch", await Patch(reader, $"/api/v1/tasks/imports/{id}", new { name = "nope" })),
            ("delete", await reader.DeleteAsync($"/api/v1/tasks/imports/{id}")),
            ("run", await reader.PostAsync($"/api/v1/tasks/imports/{id}/run", null)),
            ("reset", await reader.PostAsync($"/api/v1/tasks/imports/{id}/reset", null)),
            ("export run", await reader.PostAsync($"/api/v1/tasks/exports/{export}/run", null)),
            ("group", await reader.PostAsJsonAsync("/api/v1/tasks/import-groups", new { name = "nope" })),
            ("connection", await reader.PostAsJsonAsync("/api/v1/tasks/connections", new { name = "nope" })),
            ("cancel", await reader.PostAsJsonAsync("/api/v1/tasks/runs/cancel", new { kind = "import", taskId = id })),
            ("scan", await reader.PostAsync($"/api/v1/tasks/storage-locations/{s.Location}/scan", null)),
        };
        foreach (var (what, response) in refusals)
        {
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, what + " → " + response.StatusCode);
            Assert.Equal("This key may only read. Make a key that may write.", Errors(await JsonAsync(response, HttpStatusCode.Forbidden))[string.Empty]);
        }

        // a test changes nothing: a read key may (a folder rule has no connection to test)
        var test = await JsonAsync(await reader.PostAsync($"/api/v1/tasks/imports/{id}/test", null));
        Assert.False(test.GetProperty("ok").GetBoolean());
        Assert.Equal("A filesystem import has no connection to test.", test.GetProperty("message").GetString());

        using var scope = site.Services.CreateScope();
        var db = Service<AppDbContext>(scope);
        Assert.Equal("Lesetest", (await db.ImportTasks.SingleAsync(t => t.Id == id)).Name);
        Assert.False(Service<TaskTriggerQueue>(scope).IsBusy(TaskRunKind.Import, id));
    }

    // ---------------------------------------------------------------- the checks of the forms

    [DbFact]
    public async Task An_import_rule_is_checked_as_the_wizard_checks_it_with_the_problem_at_its_field()
    {
        var s = await SeedAsync();
        var client = Client(s.AdminWrite);
        var response = await client.PostAsJsonAsync("/api/v1/tasks/imports", new
        {
            name = " ",
            type = "smb",
            cron = "every day",
            lookbackMode = "days",
            lookbackDays = 0,
            smb = new { host = "", share = "" },
        });
        var errors = Errors(await JsonAsync(response, HttpStatusCode.BadRequest));
        Assert.Equal("Name is required.", errors["name"]);
        Assert.Equal("The schedule is not a valid cron expression.", errors["cron"]);
        Assert.Equal("Enter a number of days of 1 or more.", errors["lookbackDays"]);
        Assert.Equal("Host is required.", errors["smb.host"]);
        Assert.Equal("Share name is required.", errors["smb.share"]);
        Assert.Equal("Username is required.", errors["smb.username"]);

        // mail and folder rules, wrong kinds of values, unknown ids
        var mail = Errors(await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/imports", new { name = "Post", type = "imap", mail = new { host = "" } }), HttpStatusCode.BadRequest));
        Assert.Equal("Host is required.", mail["mail.host"]);
        Assert.Equal("Username is required.", mail["mail.username"]);

        var folder = Errors(await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/imports", new
        {
            name = "Ordner", type = "filesystem", lookbackMode = "date", lookbackDate = "gestern",
            filesystem = new { sourcePath = "", postAction = "move" },
        }), HttpStatusCode.BadRequest));
        Assert.Equal("Source path is required.", folder["filesystem.sourcePath"]);
        Assert.Equal("A move target path is required for the move action.", folder["filesystem.moveToPath"]);
        Assert.Equal("Choose a date.", folder["lookbackDate"]);

        var kinds = Errors(await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/imports", new Dictionary<string, object?>
        {
            ["name"] = "Typen", ["type"] = "ftp", ["enabled"] = "ja", ["storageLocationId"] = 987654, ["tagIds"] = new[] { s.Tag, 987655 },
            ["mail"] = new Dictionary<string, object?> { ["port"] = "993" },
        }), HttpStatusCode.BadRequest));
        Assert.Equal("Use one of: filesystem, imap, pop3, smb.", kinds["type"]);
        Assert.Equal("Expected true or false.", kinds["enabled"]);
        Assert.Equal("Expected a whole number.", kinds["mail.port"]);
        Assert.Equal("There is no such entry (id 987654).", kinds["storageLocationId"]);
        Assert.Equal("There is no such entry (id 987655).", kinds["tagIds"]);

        // German, as the browser shows it
        var german = Errors(await JsonAsync(await Client(s.AdminWrite, "de-DE").PostAsJsonAsync("/api/v1/tasks/imports", new { name = "", type = "filesystem", filesystem = new { sourcePath = "/x" } }), HttpStatusCode.BadRequest));
        Assert.Equal("Name ist erforderlich.", german["name"]);

        // not JSON at all
        var broken = await client.PostAsync("/api/v1/tasks/imports", new StringContent("name=x", Encoding.UTF8, "application/x-www-form-urlencoded"));
        Assert.True(Errors(await JsonAsync(broken, HttpStatusCode.BadRequest)).ContainsKey(string.Empty));

        using var scope = site.Services.CreateScope();
        Assert.False(await Service<AppDbContext>(scope).ImportTasks.AnyAsync(t => t.Name == "Post" || t.Name == "Ordner" || t.Name == "Typen"));
    }

    [DbFact]
    public async Task A_forwarding_rule_is_made_read_and_changed_and_keeps_its_token_to_itself()
    {
        var s = await SeedAsync();
        var client = Client(s.AdminWrite);
        var wrong = Errors(await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/exports", new { name = "Hook", type = "webhook", webhook = new { url = "hook.test" } }), HttpStatusCode.BadRequest));
        Assert.Contains("webhook.url", wrong.Keys);
        Assert.Contains("mail.to", Errors(await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/exports", new { name = "Mail", type = "mail" }), HttpStatusCode.BadRequest)).Keys);

        var made = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/exports",
            new { name = "Hook", type = "webhook", cron = "0 3 * * *", webhook = new { url = "https://hook.test/in", token = "ganz-geheim" }, export = new { documentTypeId = 1 } }), HttpStatusCode.Created);
        Assert.DoesNotContain("ganz-geheim", made.GetRawText());
        Assert.Equal(("webhook", JsonValueKind.Null), (made.GetProperty("type").GetString(), made.GetProperty("cron").ValueKind));
        Assert.True(made.GetProperty("webhook").GetProperty("hasToken").GetBoolean());
        var url = $"/api/v1/tasks/exports/{made.GetProperty("id").GetInt64()}";

        var kept = await JsonAsync(await Patch(client, url, new { name = "Hook 2", webhook = new { withFile = false } }));
        Assert.True(kept.GetProperty("webhook").GetProperty("hasToken").GetBoolean());
        Assert.False(kept.GetProperty("webhook").GetProperty("withFile").GetBoolean());
        Assert.Equal(1, kept.GetProperty("export").GetProperty("documentType").GetProperty("id").GetInt64());
        var cleared = await JsonAsync(await Patch(client, url, new { webhook = new { token = (string?)null } }));
        Assert.False(cleared.GetProperty("webhook").GetProperty("hasToken").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(url)).StatusCode);
    }

    [DbFact]
    public async Task Groups_exports_and_connections_are_checked_as_their_pages_check_them()
    {
        var s = await SeedAsync();
        var client = Client(s.AdminWrite);

        await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/import-groups", new { name = "Belege" }), HttpStatusCode.Created);
        var group = Errors(await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/import-groups", new
        {
            name = "belege", cron = "61 * * * *", source = new { type = "smb", share = "" },
        }), HttpStatusCode.BadRequest));
        Assert.Equal("A group with that name already exists.", group["name"]);
        Assert.Equal("The schedule is not a valid cron expression.", group["cron"]);
        Assert.Equal("Choose a saved connection.", group["source.connectionId"]);
        Assert.Equal("Share name is required.", group["source.share"]);

        var export = Errors(await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/exports", new
        {
            name = "Kopie", type = "export", export = new { sourceLocationId = s.Location, targetLocationId = s.Location },
        }), HttpStatusCode.BadRequest));
        Assert.Equal("Choose a different target: the copies would land in the location the documents come from.", export["export.targetLocationId"]);
        var noTarget = Errors(await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/exports", new { name = "Kopie", type = "export" }), HttpStatusCode.BadRequest));
        Assert.Equal("A rule needs a target location.", noTarget["export.targetLocationId"]);
        var backup = Errors(await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/exports", new
        {
            name = "", type = "backup", backup = new { targetPath = " ", retention = 0 },
        }), HttpStatusCode.BadRequest));
        Assert.Equal("Name is required.", backup["name"]);
        Assert.Equal("Target path is required.", backup["backup.targetPath"]);
        Assert.Equal("Retention must be at least 1.", backup["backup.retention"]);

        var connection = Errors(await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/connections", new { name = "NAS", kind = "smb", host = "nas" }), HttpStatusCode.BadRequest));
        Assert.Equal("Host and share are required.", connection["host"]);
        Assert.Equal("Username is required.", connection["username"]);
        Assert.Equal("A password is required for a new connection.", connection["password"]);
        var cloud = Errors(await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/connections", new
        {
            name = "Drive", kind = "googledrive", authMode = "oauth2", provider = "microsoft", username = "anna@example.com",
        }), HttpStatusCode.BadRequest));
        Assert.Equal("Google Drive needs the Google provider.", cloud["provider"]);
        Assert.Equal("The client id is required.", cloud["oauthClientId"]);
        Assert.Equal("The client secret is required.", cloud["oauthClientSecret"]);
        var oneDrive = Errors(await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/connections", new
        {
            name = "OneDrive", kind = "onedrive", authMode = "password", driveId = "a/b",
        }), HttpStatusCode.BadRequest));
        Assert.Equal("Cloud drives require OAuth.", oneDrive["authMode"]);
        Assert.Equal("IDs may only contain letters, digits and ! - _ .", oneDrive["driveId"]);
    }

    // ---------------------------------------------------------------- secrets

    [DbFact]
    public async Task Secrets_are_only_ever_written_and_a_patch_without_them_keeps_them()
    {
        var s = await SeedAsync();
        var client = Client(s.AdminWrite);
        const string mailSecret = "Mail-Geheim-4711";
        const string smbSecret = "Smb-Geheim-4712";
        const string connectionSecret = "Verbindung-Geheim-4713";
        const string clientSecret = "Client-Geheim-4714";

        var mail = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/imports", new
        {
            name = "Postfach geheim", type = "imap",
            mail = new { host = "imap.example.com", username = "anna", password = mailSecret, fromFilter = "rechnung@", markSeen = true, flag = true, postAction = "move", moveToFolder = "Erledigt" },
        }), HttpStatusCode.Created);
        Assert.True(mail.GetProperty("mail").GetProperty("hasPassword").GetBoolean());
        Assert.Equal("rechnung@", mail.GetProperty("mail").GetProperty("fromFilter").GetString());
        Assert.Equal("move", mail.GetProperty("mail").GetProperty("postAction").GetString());
        Assert.True(mail.GetProperty("mail").GetProperty("flag").GetBoolean());
        Assert.Equal(JsonValueKind.Null, mail.GetProperty("smb").ValueKind);
        var mailId = mail.GetProperty("id").GetInt64();

        var smb = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/imports", new
        {
            name = "NAS geheim", type = "smb", smb = new { host = "nas", share = "scans", username = "scan", password = smbSecret },
        }), HttpStatusCode.Created);
        var smbId = smb.GetProperty("id").GetInt64();

        var connection = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/connections", new
        {
            name = "Postfach Anna", kind = "imap", host = "imap.example.com", port = 993, useSsl = true, username = "anna", password = connectionSecret,
        }), HttpStatusCode.Created);
        Assert.True(connection.GetProperty("hasPassword").GetBoolean());
        Assert.Equal(JsonValueKind.Null, connection.GetProperty("connectUrl").ValueKind);
        var connectionId = connection.GetProperty("id").GetInt64();

        var drive = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/connections", new
        {
            name = "Drive Anna", kind = "googledrive", authMode = "oauth2", provider = "google", username = "anna@example.com",
            oauthClientId = "client-1.apps.googleusercontent.com", oauthClientSecret = clientSecret,
        }), HttpStatusCode.Created);
        var driveId = drive.GetProperty("id").GetInt64();
        Assert.True(drive.GetProperty("hasClientSecret").GetBoolean());
        Assert.False(drive.GetProperty("isOAuthConnected").GetBoolean());
        Assert.EndsWith($"/System/Connections/Edit?id={driveId}", drive.GetProperty("connectUrl").GetString());

        // a patch without the secrets keeps them
        Assert.Equal(HttpStatusCode.OK, (await Patch(client, $"/api/v1/tasks/imports/{mailId}", new { name = "Postfach geheim 2", mail = new { folder = "Rechnungen" } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Patch(client, $"/api/v1/tasks/imports/{smbId}", new { smb = new { path = "2026" } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Patch(client, $"/api/v1/tasks/connections/{connectionId}", new { name = "Postfach Anna 2" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Patch(client, $"/api/v1/tasks/connections/{driveId}", new { rootFolderId = "0AbCd" })).StatusCode);

        string[] answers =
        [
            await (await client.GetAsync($"/api/v1/tasks/imports/{mailId}")).Content.ReadAsStringAsync(),
            await (await client.GetAsync($"/api/v1/tasks/imports/{smbId}")).Content.ReadAsStringAsync(),
            await (await client.GetAsync("/api/v1/tasks/imports")).Content.ReadAsStringAsync(),
            await (await client.GetAsync($"/api/v1/tasks/connections/{connectionId}")).Content.ReadAsStringAsync(),
            await (await client.GetAsync($"/api/v1/tasks/connections/{driveId}")).Content.ReadAsStringAsync(),
            await (await client.GetAsync("/api/v1/tasks/connections")).Content.ReadAsStringAsync(),
            mail.GetRawText(), smb.GetRawText(), connection.GetRawText(), drive.GetRawText(),
        ];

        using var scope = site.Services.CreateScope();
        var db = Service<AppDbContext>(scope);
        var secrets = Service<SecretProtector>(scope);
        var storedMail = TaskSettingsJson.Read<MailImportSettings>((await db.ImportTasks.SingleAsync(t => t.Id == mailId)).SettingsJson);
        var storedSmb = TaskSettingsJson.Read<SmbImportSettings>((await db.ImportTasks.SingleAsync(t => t.Id == smbId)).SettingsJson);
        var storedConnection = await db.Connections.SingleAsync(c => c.Id == connectionId);
        var storedDrive = await db.Connections.SingleAsync(c => c.Id == driveId);
        Assert.Equal(mailSecret, secrets.Unprotect(storedMail.ProtectedPassword));
        Assert.Equal("Rechnungen", storedMail.Folder);
        Assert.Equal(smbSecret, secrets.Unprotect(storedSmb.ProtectedPassword));
        Assert.Equal(connectionSecret, secrets.Unprotect(storedConnection.ProtectedPassword));
        Assert.Equal(clientSecret, secrets.Unprotect(storedDrive.ProtectedClientSecret));

        foreach (var answer in answers)
        {
            foreach (var secret in new[] { mailSecret, smbSecret, connectionSecret, clientSecret, storedMail.ProtectedPassword, storedSmb.ProtectedPassword,
                         storedConnection.ProtectedPassword, storedDrive.ProtectedClientSecret })
            {
                Assert.DoesNotContain(secret, answer, StringComparison.Ordinal);
            }

            Assert.DoesNotContain("protected", answer, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("refreshToken", answer, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("\"hasPassword\":true", answers[0], StringComparison.Ordinal);
        Assert.Contains("\"hasPassword\":true", answers[3], StringComparison.Ordinal);
        Assert.Contains("\"hasClientSecret\":true", answers[4], StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- reading and changing

    [DbFact]
    public async Task A_rule_answers_its_settings_with_names_its_schedule_and_a_patch_changes_only_what_it_sends()
    {
        var s = await SeedAsync();
        var client = Client(s.AdminWrite);
        var created = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/imports", new
        {
            name = "Scanner", type = "filesystem", cron = "0 8 * * *", storageLocationId = s.Location, recipientId = s.Recipient, correspondentId = s.Correspondent,
            tagIds = new[] { s.Tag }, ownerUserId = s.AdminId, skipInbox = true, lookbackMode = "date", lookbackDate = "2026-01-01", maxPerRun = 5,
            filesystem = new { sourcePath = "/scans", pattern = "*.pdf", recursive = true, postAction = "move", moveToPath = "/scans/done" },
        }), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetInt64();
        Assert.Equal("filesystem", created.GetProperty("type").GetString());
        Assert.True(created.GetProperty("enabled").GetBoolean());
        Assert.Equal("Archiv", created.GetProperty("storageLocation").GetProperty("name").GetString());
        Assert.Equal("Stadtwerke", created.GetProperty("correspondent").GetProperty("name").GetString());
        Assert.Equal("Firma A GmbH", created.GetProperty("recipient").GetProperty("name").GetString());
        Assert.Equal("Finanzamt", created.GetProperty("tags")[0].GetProperty("name").GetString());
        Assert.Equal("Administrator", created.GetProperty("owner").GetProperty("name").GetString());
        Assert.Equal("2026-01-01", created.GetProperty("lookbackDate").GetString());
        Assert.Equal("/scans/done", created.GetProperty("filesystem").GetProperty("moveToPath").GetString());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("mail").ValueKind);
        var next = created.GetProperty("nextRun").GetDateTime();
        Assert.True(next > DateTime.UtcNow && next < DateTime.UtcNow.AddDays(1).AddHours(1));
        Assert.Equal(JsonValueKind.Null, created.GetProperty("lastRun").ValueKind);

        var patched = await JsonAsync(await Patch(client, $"/api/v1/tasks/imports/{id}", new { enabled = false, correspondentId = (long?)null }));
        Assert.False(patched.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, patched.GetProperty("correspondent").ValueKind);
        Assert.Equal(s.Recipient, patched.GetProperty("recipient").GetProperty("id").GetInt64());
        Assert.True(Errors(await JsonAsync(await Patch(client, $"/api/v1/tasks/imports/{id}", new { recipientId = 999999 }), HttpStatusCode.BadRequest)).ContainsKey("recipientId"));
        Assert.Equal(JsonValueKind.Null, patched.GetProperty("nextRun").ValueKind);
        Assert.Equal("Scanner", patched.GetProperty("name").GetString());
        Assert.Equal("Archiv", patched.GetProperty("storageLocation").GetProperty("name").GetString());
        Assert.Equal(5, patched.GetProperty("maxPerRun").GetInt32());

        var list = await JsonAsync(await client.GetAsync("/api/v1/tasks/imports?type=filesystem&enabled=false&q=scann"));
        Assert.Contains(id, list.EnumerateArray().Select(r => r.GetProperty("id").GetInt64()));
        Assert.Equal(400, (int)(await client.GetAsync("/api/v1/tasks/imports?type=ftp")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/tasks/imports/{id}")).StatusCode);
        Assert.Equal("There is no such import rule.", Errors(await JsonAsync(await client.GetAsync($"/api/v1/tasks/imports/{id}"), HttpStatusCode.NotFound))["id"]);
    }

    // ---------------------------------------------------------------- run, reset, cancel

    [DbFact]
    public async Task Run_now_queues_once_and_cancel_drops_the_queued_run()
    {
        var s = await SeedAsync();
        var client = Client(s.AdminWrite);
        var id = await CreateFolderRuleAsync(client, "Warteschlange");

        var queued = await JsonAsync(await client.PostAsync($"/api/v1/tasks/imports/{id}/run", null), HttpStatusCode.Accepted);
        Assert.True(queued.GetProperty("ok").GetBoolean());
        Assert.Equal("Task queued", queued.GetProperty("message").GetString());
        Assert.True((await JsonAsync(await client.GetAsync($"/api/v1/tasks/imports/{id}"))).GetProperty("busy").GetBoolean());

        var twice = await client.PostAsync($"/api/v1/tasks/imports/{id}/run", null);
        Assert.Equal("The rule is already queued or running.", Errors(await JsonAsync(twice, HttpStatusCode.Conflict))[string.Empty]);

        // start over is refused while it waits
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/v1/tasks/imports/{id}/reset", null)).StatusCode);

        var cancel = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/runs/cancel", new { kind = "import", taskId = id }), HttpStatusCode.Accepted);
        Assert.True(cancel.GetProperty("ok").GetBoolean());
        using var scope = site.Services.CreateScope();
        var queue = Service<TaskTriggerQueue>(scope);
        Assert.True(queue.TakeQueuedCancel(TaskRunKind.Import, id));

        var nothing = await client.PostAsJsonAsync("/api/v1/tasks/runs/cancel", new { kind = "export", taskId = 987654 });
        Assert.Equal("Nothing is running there.", Errors(await JsonAsync(nothing, HttpStatusCode.Conflict))[string.Empty]);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/v1/tasks/imports/987654/run", null)).StatusCode);

        // groups and exports queue the same way
        var group = (await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/import-groups", new { name = "Warteschlange Gruppe" }), HttpStatusCode.Created)).GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsync($"/api/v1/tasks/import-groups/{group}/run", null)).StatusCode);
        Assert.Equal("This group is already running.", Errors(await JsonAsync(await client.PostAsync($"/api/v1/tasks/import-groups/{group}/run", null), HttpStatusCode.Conflict))[string.Empty]);
        var export = (await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/exports", new { name = "Warteschlange Export", type = "backup", backup = new { targetPath = "/b" } }), HttpStatusCode.Created)).GetProperty("id").GetInt64();
        var exportRun = await JsonAsync(await client.PostAsync($"/api/v1/tasks/exports/{export}/run", null), HttpStatusCode.Accepted);
        Assert.Equal("Export task \"Warteschlange Export\" queued to run now.", exportRun.GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/v1/tasks/exports/{export}/run", null)).StatusCode);
        Assert.True(queue.IsBusy(TaskRunKind.Export, export));
    }

    [DbFact]
    public async Task Cancel_by_run_id_stops_a_running_run()
    {
        var s = await SeedAsync();
        var client = Client(s.AdminWrite);
        var id = await CreateFolderRuleAsync(client, "Laufend");

        using var scope = site.Services.CreateScope();
        var db = Service<AppDbContext>(scope);
        var queue = Service<TaskTriggerQueue>(scope);
        var now = DateTime.UtcNow;
        var running = new TaskRun { Kind = TaskRunKind.Import, TaskId = id, StartedAt = now, State = TaskRunState.Running, CreateDate = now, UpdateDate = now };
        var finished = new TaskRun { Kind = TaskRunKind.Import, TaskId = id, StartedAt = now.AddHours(-1), FinishedAt = now.AddHours(-1).AddSeconds(3), State = TaskRunState.Success, ItemsProcessed = 2, Log = "2 imported", CreateDate = now, UpdateDate = now };
        db.TaskRuns.AddRange(running, finished);
        await db.SaveChangesAsync();
        using var cts = queue.BeginRun(TaskRunKind.Import, id, CancellationToken.None);
        try
        {
            var answer = await JsonAsync(await client.PostAsync($"/api/v1/tasks/runs/{running.Id}/cancel", null), HttpStatusCode.Accepted);
            Assert.Equal("Stopping … the run ends at its next checkpoint.", answer.GetProperty("message").GetString());
            Assert.True(cts.IsCancellationRequested);
        }
        finally
        {
            queue.EndRun(TaskRunKind.Import, id);
        }

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/v1/tasks/runs/{finished.Id}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/v1/tasks/runs/987654/cancel", null)).StatusCode);

        // the runs of the rule, newest first, and its last run in the list
        var runs = await JsonAsync(await client.GetAsync($"/api/v1/tasks/imports/{id}/runs"));
        Assert.Equal(running.Id, runs[0].GetProperty("id").GetInt64());
        Assert.Equal("success", runs[1].GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, runs[1].GetProperty("log").ValueKind);
        var rule = await JsonAsync(await client.GetAsync($"/api/v1/tasks/imports/{id}"));
        Assert.Equal(running.Id, rule.GetProperty("lastRun").GetProperty("id").GetInt64());
    }

    [DbFact]
    public async Task Start_over_clears_the_position_and_frees_the_deleted_documents_of_the_rule()
    {
        var s = await SeedAsync();
        var client = Client(s.AdminWrite);
        var id = await CreateFolderRuleAsync(client, "Neu anfangen", "/scans/neu");

        long deletedId;
        using (var scope = site.Services.CreateScope())
        {
            var db = Service<AppDbContext>(scope);
            var rule = await db.ImportTasks.SingleAsync(t => t.Id == id);
            rule.SyncState = "{\"Seen\":[\"AB12\"]}";
            var now = DateTime.UtcNow;
            var deleted = new Document
            {
                Token = Guid.NewGuid(), Title = "Weg", OwnerId = s.AdminId, RelativePath = "weg.pdf", OriginalFileName = "weg.pdf", ImportTaskId = id,
                ContentHash = "hash-of-weg", UpdateState = UpdateState.Deleted, CreateDate = now, UpdateDate = now, OcrState = OcrState.Done,
            };
            db.Documents.Add(deleted);
            await db.SaveChangesAsync();
            deletedId = deleted.Id;
        }

        Assert.True((await JsonAsync(await client.GetAsync($"/api/v1/tasks/imports/{id}"))).GetProperty("hasSyncState").GetBoolean());
        var reset = await JsonAsync(await client.PostAsync($"/api/v1/tasks/imports/{id}/reset", null));
        Assert.Equal("Started over: the position is forgotten and deleted documents of this rule can be imported again.", reset.GetProperty("message").GetString());

        using (var scope = site.Services.CreateScope())
        {
            var db = Service<AppDbContext>(scope);
            Assert.Null((await db.ImportTasks.AsNoTracking().SingleAsync(t => t.Id == id)).SyncState);
            Assert.Null((await db.Documents.AsNoTracking().SingleAsync(d => d.Id == deletedId)).ContentHash);

            // another folder makes a rule start over by itself, as in the wizard
            await db.ImportTasks.Where(t => t.Id == id).ExecuteUpdateAsync(u => u.SetProperty(t => t.SyncState, "{\"Seen\":[\"CD34\"]}"));
        }

        Assert.False((await JsonAsync(await Patch(client, $"/api/v1/tasks/imports/{id}", new { filesystem = new { sourcePath = "/scans/anders" } }))).GetProperty("hasSyncState").GetBoolean());
    }

    // ---------------------------------------------------------------- groups

    [DbFact]
    public async Task A_group_keeps_its_rules_in_order_and_moves_takes_and_releases_them()
    {
        var s = await SeedAsync();
        var client = Client(s.AdminWrite);
        var group = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/import-groups", new
        {
            name = "Reihenfolge", cron = "30 6 * * 1", storageLocationId = s.Location, recipientId = s.Recipient, tagIds = new[] { s.Tag },
            source = new { type = "filesystem", path = "/scans/gruppe" },
        }), HttpStatusCode.Created);
        var groupId = group.GetProperty("id").GetInt64();
        Assert.Equal("filesystem", group.GetProperty("source").GetProperty("type").GetString());
        Assert.Equal("/scans/gruppe", group.GetProperty("source").GetProperty("path").GetString());
        Assert.Equal("Firma A GmbH", group.GetProperty("recipient").GetProperty("name").GetString());
        Assert.False(group.GetProperty("nextRun").ValueKind == JsonValueKind.Null);

        // a rule in a group with a source needs no folder of its own; the group's target wins
        var inGroup = new Dictionary<string, object?> { ["groupId"] = groupId };
        var first = (await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/imports", new { name = "Erste", type = "filesystem", groupId, storageLocationId = s.Location }), HttpStatusCode.Created));
        Assert.Equal(JsonValueKind.Null, first.GetProperty("storageLocation").ValueKind);
        Assert.Equal(groupId, first.GetProperty("group").GetProperty("id").GetInt64());
        Assert.Equal(group.GetProperty("nextRun").GetDateTime(), first.GetProperty("nextRun").GetDateTime());
        var a = first.GetProperty("id").GetInt64();
        var b = await CreateFolderRuleAsync(client, "Zweite", extra: inGroup);
        var c = await CreateFolderRuleAsync(client, "Dritte", extra: inGroup);
        var single = await CreateFolderRuleAsync(client, "Einzeln");

        long[] Order(JsonElement g) => g.GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).ToArray();
        Assert.Equal([a, b, c], Order(await JsonAsync(await client.GetAsync($"/api/v1/tasks/import-groups/{groupId}"))));

        var moved = await JsonAsync(await client.PostAsJsonAsync($"/api/v1/tasks/import-groups/{groupId}/rules/{c}/move", new { direction = "up" }));
        Assert.Equal([a, c, b], Order(moved));
        Assert.Equal([0, 1, 2], moved.GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("priority").GetInt32()).ToArray());
        moved = await JsonAsync(await client.PostAsJsonAsync($"/api/v1/tasks/import-groups/{groupId}/rules/{a}/move", new { direction = "down" }));
        Assert.Equal([c, a, b], Order(moved));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/v1/tasks/import-groups/{groupId}/rules/{a}/move", new { direction = "left" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/v1/tasks/import-groups/{groupId}/rules/{single}/move", new { direction = "up" })).StatusCode);

        var removed = await JsonAsync(await client.DeleteAsync($"/api/v1/tasks/import-groups/{groupId}/rules/{a}"));
        Assert.Equal([c, b], Order(removed));
        var added = await JsonAsync(await client.PostAsJsonAsync($"/api/v1/tasks/import-groups/{groupId}/rules", new { ruleId = single }));
        Assert.Equal([c, b, single], Order(added));
        Assert.Equal("Choose a single rule (one that is in no group).",
            Errors(await JsonAsync(await client.PostAsJsonAsync($"/api/v1/tasks/import-groups/{groupId}/rules", new { ruleId = b }), HttpStatusCode.BadRequest))["ruleId"]);

        // the test of a folder source, and start over for every rule
        var test = await JsonAsync(await client.PostAsync($"/api/v1/tasks/import-groups/{groupId}/test", null));
        Assert.False(test.GetProperty("ok").GetBoolean());
        Assert.Equal("The folder does not exist.", test.GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/tasks/import-groups/{groupId}/reset", null)).StatusCode);

        // the source can go again; deleting the group leaves its rules as single rules
        var patched = await JsonAsync(await Patch(client, $"/api/v1/tasks/import-groups/{groupId}", new { source = (object?)null, name = "Reihenfolge 2" }));
        Assert.Equal(JsonValueKind.Null, patched.GetProperty("source").ValueKind);
        Assert.Equal("Reihenfolge 2", patched.GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/tasks/import-groups/{groupId}")).StatusCode);
        var singles = await JsonAsync(await client.GetAsync("/api/v1/tasks/imports?group=none"));
        var singleIds = singles.EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).ToList();
        Assert.Contains(b, singleIds);
        Assert.Contains(c, singleIds);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/tasks/import-groups/{groupId}")).StatusCode);
    }

    // ---------------------------------------------------------------- an import from a folder, end to end

    [DbFact]
    public async Task A_folder_rule_made_through_the_api_imports_a_file_and_lists_it()
    {
        var s = await SeedAsync();
        var client = Client(s.AdminWrite);
        var folder = Path.Combine(site.DataFolder, "eingang-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "rechnung.pdf"),
            "%PDF-1.4\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj\n"
            + "3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 200 200]>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n");

        var id = await CreateFolderRuleAsync(client, "Eingang", folder, new Dictionary<string, object?> { ["correspondentId"] = s.Correspondent });

        // the dry run sees the file, and so does the folder picker
        var preview = await JsonAsync(await client.PostAsJsonAsync($"/api/v1/tasks/imports/{id}/preview", new { window = 200 }));
        Assert.True(preview.GetProperty("ok").GetBoolean());
        Assert.Equal(1, preview.GetProperty("total").GetInt32());
        var browse = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/imports/browse", new { scope = "local-folders", path = site.DataFolder }));
        Assert.True(browse.GetProperty("ok").GetBoolean());
        Assert.Contains(Path.GetFileName(folder), browse.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("name").GetString()));

        // the scheduler is off in the tests: run the rule as it would
        using (var scope = site.Services.CreateScope())
        {
            var rule = await Service<AppDbContext>(scope).ImportTasks.AsNoTracking().SingleAsync(t => t.Id == id);
            var report = await Service<ImportRunner>(scope).RunAsync(rule, CancellationToken.None);
            Assert.True(report.Success, report.Log);
            Assert.Equal(1, report.ItemsProcessed);
        }

        var documents = await JsonAsync(await client.GetAsync($"/api/v1/tasks/imports/{id}/documents"));
        Assert.Equal(1, documents.GetProperty("total").GetInt32());
        Assert.Equal("rechnung", documents.GetProperty("items")[0].GetProperty("title").GetString()?.ToLowerInvariant().Replace(".pdf", string.Empty));
        var rule2 = await JsonAsync(await client.GetAsync($"/api/v1/tasks/imports/{id}"));
        Assert.Equal(1, rule2.GetProperty("documentCount").GetInt32());
        Assert.True(rule2.GetProperty("hasSyncState").GetBoolean());

        using (var scope = site.Services.CreateScope())
        {
            var document = await Service<AppDbContext>(scope).Documents.AsNoTracking().SingleAsync(d => d.ImportTaskId == id);
            Assert.Equal(s.Correspondent, document.CorrespondentId);
        }
    }

    // ---------------------------------------------------------------- exports, history, connections, lists

    [DbFact]
    public async Task Export_tasks_are_made_read_changed_and_deleted()
    {
        var s = await SeedAsync();
        var client = Client(s.AdminWrite);
        var created = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/exports", new
        {
            name = "Steuer-Kopie", type = "export", cron = "0 3 * * *",
            export = new { tagIds = new[] { s.Tag }, recipientId = s.Recipient, correspondentId = s.Correspondent, targetLocationId = s.Location, pathTemplate = "{Year}/{Correspondent}/{Title}{Ext}" },
        }), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetInt64();
        Assert.Equal("export", created.GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("backup").ValueKind);
        Assert.Equal("Archiv", created.GetProperty("export").GetProperty("targetLocation").GetProperty("name").GetString());
        Assert.Equal("Finanzamt", created.GetProperty("export").GetProperty("tags")[0].GetProperty("name").GetString());
        Assert.Equal("{Year}/{Correspondent}/{Title}{Ext}", created.GetProperty("export").GetProperty("pathTemplate").GetString());
        Assert.NotEqual(JsonValueKind.Null, created.GetProperty("nextRun").ValueKind);

        var patched = await JsonAsync(await Patch(client, $"/api/v1/tasks/exports/{id}", new { export = new { sourceFolder = "Steuer" }, cron = "" }));
        Assert.Equal("Steuer", patched.GetProperty("export").GetProperty("sourceFolder").GetString());
        Assert.Equal(JsonValueKind.Null, patched.GetProperty("cron").ValueKind);
        Assert.Equal(JsonValueKind.Null, patched.GetProperty("nextRun").ValueKind);
        Assert.Equal("Stadtwerke", patched.GetProperty("export").GetProperty("correspondent").GetProperty("name").GetString());
        Assert.Equal("Firma A GmbH", patched.GetProperty("export").GetProperty("recipient").GetProperty("name").GetString());

        var backup = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/exports", new
        {
            name = "Nachts sichern", type = "backup", backup = new { targetPath = "/backup", includeDocuments = true, retention = 3 },
        }), HttpStatusCode.Created);
        Assert.Equal(3, backup.GetProperty("backup").GetProperty("retention").GetInt32());
        Assert.True(backup.GetProperty("backup").GetProperty("includeConfig").GetBoolean());

        var list = await JsonAsync(await client.GetAsync("/api/v1/tasks/exports?type=backup"));
        Assert.Contains(backup.GetProperty("id").GetInt64(), list.EnumerateArray().Select(e => e.GetProperty("id").GetInt64()));
        Assert.DoesNotContain(id, list.EnumerateArray().Select(e => e.GetProperty("id").GetInt64()));
        Assert.Empty((await JsonAsync(await client.GetAsync($"/api/v1/tasks/exports/{id}/runs"))).EnumerateArray());

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/tasks/exports/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/tasks/exports/{id}")).StatusCode);
    }

    [DbFact]
    public async Task Runs_of_backups_older_than_seven_days_leave_the_task_history()
    {
        await SeedAsync();
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var backup = new ExportTask { Name = "Sicherung Alt", Type = ExportTaskType.Backup, SettingsJson = "{}", CreateDate = now, UpdateDate = now };
        var export = new ExportTask { Name = "Kopie Alt", Type = ExportTaskType.Export, SettingsJson = "{}", CreateDate = now, UpdateDate = now };
        db.ExportTasks.AddRange(backup, export);
        await db.SaveChangesAsync();

        TaskRun Run(TaskRunKind kind, long taskId, double daysAgo, TaskRunState state = TaskRunState.Success) => new()
        {
            Kind = kind, TaskId = taskId, StartedAt = now.AddDays(-daysAgo), FinishedAt = state == TaskRunState.Running ? null : now.AddDays(-daysAgo).AddSeconds(5),
            State = state, CreateDate = now, UpdateDate = now,
        };

        var oldBackup = Run(TaskRunKind.Export, backup.Id, 8);
        var oldFailedBackup = Run(TaskRunKind.Export, backup.Id, 30, TaskRunState.Failed);
        var stillRunning = Run(TaskRunKind.Export, backup.Id, 9, TaskRunState.Running);
        var recentBackup = Run(TaskRunKind.Export, backup.Id, 6);
        var oldExport = Run(TaskRunKind.Export, export.Id, 8);
        var oldImport = Run(TaskRunKind.Import, backup.Id, 8);
        db.TaskRuns.AddRange(oldBackup, oldFailedBackup, stillRunning, recentBackup, oldExport, oldImport);
        await db.SaveChangesAsync();

        Assert.Equal(7, TaskSchedulerService.DefaultBackupHistoryDays);
        Assert.Equal(2, await TaskSchedulerService.PruneBackupRunsAsync(db, now, TaskSchedulerService.DefaultBackupHistoryDays, CancellationToken.None));

        var left = await db.TaskRuns.AsNoTracking()
            .Where(r => r.Id == oldBackup.Id || r.Id == oldFailedBackup.Id || r.Id == stillRunning.Id || r.Id == recentBackup.Id || r.Id == oldExport.Id || r.Id == oldImport.Id)
            .Select(r => r.Id).ToListAsync();
        Assert.Equal(new[] { stillRunning.Id, recentBackup.Id, oldExport.Id, oldImport.Id }.Order(), left.Order());
        Assert.Equal(0, await TaskSchedulerService.PruneBackupRunsAsync(db, now, 7, CancellationToken.None));
    }

    [DbFact]
    public async Task The_task_history_filters_searches_pages_and_shows_the_log()
    {
        var s = await SeedAsync();
        var client = Client(s.AdminWrite);
        var id = await CreateFolderRuleAsync(client, "Historie Zebra");
        using (var scope = site.Services.CreateScope())
        {
            var db = Service<AppDbContext>(scope);
            var now = DateTime.UtcNow;
            for (var i = 0; i < 3; i++)
            {
                db.TaskRuns.Add(new TaskRun
                {
                    Kind = TaskRunKind.Import, TaskId = id, StartedAt = now.AddMinutes(-10 + i), FinishedAt = now.AddMinutes(-10 + i).AddSeconds(2),
                    State = i == 1 ? TaskRunState.Failed : TaskRunState.Success, ItemsProcessed = i, Log = "Lauf " + i, CreateDate = now, UpdateDate = now,
                });
            }

            db.TaskRuns.Add(new TaskRun { Kind = TaskRunKind.Scan, TaskId = s.Location, StartedAt = now, FinishedAt = now, State = TaskRunState.Success, CreateDate = now, UpdateDate = now });
            await db.SaveChangesAsync();
        }

        var zebra = await JsonAsync(await client.GetAsync("/api/v1/tasks/runs?q=zebra&pageSize=2"));
        Assert.Equal(3, zebra.GetProperty("total").GetInt32());
        Assert.Equal(2, zebra.GetProperty("items").GetArrayLength());
        Assert.Equal("Historie Zebra", zebra.GetProperty("items")[0].GetProperty("taskName").GetString());
        Assert.Equal(2, zebra.GetProperty("items")[0].GetProperty("itemsProcessed").GetInt32());
        Assert.Equal(2.0, zebra.GetProperty("items")[0].GetProperty("durationSeconds").GetDouble());

        var failed = await JsonAsync(await client.GetAsync("/api/v1/tasks/runs?q=zebra&state=failed"));
        Assert.Equal(1, failed.GetProperty("total").GetInt32());
        var oldest = await JsonAsync(await client.GetAsync("/api/v1/tasks/runs?q=zebra&sort=started_asc&page=1&pageSize=1"));
        var runId = oldest.GetProperty("items")[0].GetProperty("id").GetInt64();
        var run = await JsonAsync(await client.GetAsync($"/api/v1/tasks/runs/{runId}"));
        Assert.Equal("Lauf 0", run.GetProperty("log").GetString());
        Assert.Equal("import", run.GetProperty("kind").GetString());

        var scans = await JsonAsync(await client.GetAsync("/api/v1/tasks/runs?kind=scan"));
        Assert.Equal("Archiv", scans.GetProperty("items")[0].GetProperty("taskName").GetString());
        Assert.Equal("Use one of: import, export, scan, align, importgroup.", Errors(await JsonAsync(await client.GetAsync("/api/v1/tasks/runs?kind=backup"), HttpStatusCode.BadRequest))["kind"]);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/tasks/runs/987654")).StatusCode);
    }

    [DbFact]
    public async Task Connections_are_listed_changed_and_deleted_and_oauth_is_finished_in_the_browser()
    {
        var s = await SeedAsync();
        var client = Client(s.AdminWrite);
        var nas = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/connections", new
        {
            name = "NAS Keller", kind = "smb", host = "nas.local", share = "Dokumente/MatPaper", username = "scan", domain = "HOME", password = "x-1",
        }), HttpStatusCode.Created);
        Assert.Equal("Dokumente", nas.GetProperty("share").GetString());
        Assert.Equal("MatPaper", nas.GetProperty("path").GetString());
        Assert.Equal("HOME", nas.GetProperty("domain").GetString());
        Assert.Equal(JsonValueKind.Null, nas.GetProperty("port").ValueKind);
        var nasId = nas.GetProperty("id").GetInt64();

        var oneDrive = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/connections", new
        {
            name = "OneDrive Büro", kind = "onedrive", authMode = "oauth2", provider = "microsoft", username = "buero@example.com",
            oauthClientId = "abc", oauthClientSecret = "s3cret", rootItemId = "ABC%21123",
        }), HttpStatusCode.Created);
        Assert.Equal("ABC!123", oneDrive.GetProperty("rootItemId").GetString());
        Assert.Equal("oauth2", oneDrive.GetProperty("authMode").GetString());
        Assert.Equal("buero@example.com", oneDrive.GetProperty("username").GetString());
        Assert.StartsWith("http", oneDrive.GetProperty("connectUrl").GetString());

        var smbOnly = await JsonAsync(await client.GetAsync("/api/v1/tasks/connections?kind=smb"));
        Assert.All(smbOnly.EnumerateArray(), c => Assert.Equal("smb", c.GetProperty("kind").GetString()));
        Assert.Contains(nasId, smbOnly.EnumerateArray().Select(c => c.GetProperty("id").GetInt64()));

        // a smb rule can use it; a mailbox rule cannot
        var rule = await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/imports", new { name = "Vom NAS", type = "smb", smb = new { connectionId = nasId, share = "Dokumente" } }), HttpStatusCode.Created);
        Assert.Equal("NAS Keller", rule.GetProperty("smb").GetProperty("connection").GetProperty("name").GetString());
        var wrongKind = Errors(await JsonAsync(await client.PostAsJsonAsync("/api/v1/tasks/imports", new { name = "Falsch", type = "imap", mail = new { connectionId = nasId } }), HttpStatusCode.BadRequest));
        Assert.Equal($"There is no such entry (id {nasId}).", wrongKind["mail.connectionId"]);

        var renamed = await JsonAsync(await Patch(client, $"/api/v1/tasks/connections/{nasId}", new { name = "NAS Dachboden" }));
        Assert.Equal("NAS Dachboden", renamed.GetProperty("name").GetString());
        Assert.True(renamed.GetProperty("hasPassword").GetBoolean());
        Assert.Equal("A connection with that name already exists.",
            Errors(await JsonAsync(await Patch(client, $"/api/v1/tasks/connections/{nasId}", new { name = "onedrive büro" }), HttpStatusCode.BadRequest))["name"]);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/tasks/connections/{nasId}")).StatusCode);
        Assert.Equal("There is no such connection.", Errors(await JsonAsync(await client.GetAsync($"/api/v1/tasks/connections/{nasId}"), HttpStatusCode.NotFound))["id"]);
    }

    [DbFact]
    public async Task The_forms_get_storage_locations_and_users_and_search_now_queues_once()
    {
        var s = await SeedAsync();
        var client = Client(s.AdminWrite);
        var locations = await JsonAsync(await client.GetAsync("/api/v1/tasks/storage-locations"));
        var archive = locations.EnumerateArray().Single(l => l.GetProperty("id").GetInt64() == s.Location);
        Assert.Equal("Archiv", archive.GetProperty("name").GetString());
        Assert.Equal("local", archive.GetProperty("kind").GetString());

        var users = await JsonAsync(await client.GetAsync("/api/v1/tasks/users"));
        Assert.Contains(users.EnumerateArray(), u => u.GetProperty("id").GetInt64() == s.AdminId && u.GetProperty("name").GetString() == "Administrator");
        Assert.Contains(users.EnumerateArray(), u => u.GetProperty("name").GetString() == "Alice");

        var scan = await JsonAsync(await client.PostAsync($"/api/v1/tasks/storage-locations/{s.Location}/scan", null), HttpStatusCode.Accepted);
        Assert.Equal("Search started for \"Archiv\".", scan.GetProperty("message").GetString());
        Assert.Equal("A search for this location is already running.",
            Errors(await JsonAsync(await client.PostAsync($"/api/v1/tasks/storage-locations/{s.Location}/scan", null), HttpStatusCode.Conflict))[string.Empty]);
        Assert.True((await JsonAsync(await client.GetAsync("/api/v1/tasks/storage-locations"))).EnumerateArray().Single(l => l.GetProperty("id").GetInt64() == s.Location).GetProperty("busy").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/v1/tasks/storage-locations/987654/scan", null)).StatusCode);
    }

    [DbFact]
    public async Task The_description_lists_the_task_endpoints()
    {
        await SeedAsync();
        var anonymous = site.CreateClient();
        var doc = await JsonAsync(await anonymous.GetAsync("/api/v1/openapi.json"));
        var paths = doc.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();
        foreach (var path in new[]
                 {
                     "/api/v1/tasks/imports", "/api/v1/tasks/imports/{id}", "/api/v1/tasks/imports/{id}/run", "/api/v1/tasks/imports/{id}/reset",
                     "/api/v1/tasks/imports/test", "/api/v1/tasks/imports/{id}/browse", "/api/v1/tasks/imports/{id}/preview", "/api/v1/tasks/imports/{id}/documents",
                     "/api/v1/tasks/import-groups/{id}/rules/{ruleId}/move", "/api/v1/tasks/exports/{id}/run", "/api/v1/tasks/runs", "/api/v1/tasks/runs/cancel",
                     "/api/v1/tasks/connections/{id}", "/api/v1/tasks/storage-locations/{id}/scan", "/api/v1/tasks/users",
                 })
        {
            Assert.Contains(path, paths);
        }
    }

    // ---------------------------------------------------------------- the pages use the same services

    [DbFact]
    public async Task The_system_pages_still_check_and_save_through_the_shared_services()
    {
        var s = await SeedAsync();
        var browser = site.Browser();
        var login = await (await browser.GetAsync("/Account/Login")).Content.ReadAsStringAsync();
        var posted = await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Input.Username"] = PaperFactory.AdminUser, ["Input.Password"] = PaperFactory.AdminPassword, ["__RequestVerificationToken"] = Token(login),
        }));
        Assert.Equal(HttpStatusCode.Redirect, posted.StatusCode);

        var api = Client(s.AdminWrite);
        var rule = await CreateFolderRuleAsync(api, "Seite Regel");
        var group = (await JsonAsync(await api.PostAsJsonAsync("/api/v1/tasks/import-groups", new { name = "Seite Gruppe" }), HttpStatusCode.Created)).GetProperty("id").GetInt64();
        var export = (await JsonAsync(await api.PostAsJsonAsync("/api/v1/tasks/exports", new { name = "Seite Export", type = "backup", backup = new { targetPath = "/b" } }), HttpStatusCode.Created)).GetProperty("id").GetInt64();
        var connection = (await JsonAsync(await api.PostAsJsonAsync("/api/v1/tasks/connections", new { name = "Seite Postfach", kind = "pop3", host = "pop.example.com", port = 995, username = "a", password = "b" }), HttpStatusCode.Created)).GetProperty("id").GetInt64();

        foreach (var page in new[] { $"/System/ImportTasks/Edit?id={rule}", $"/System/ImportGroups/Edit?id={group}", $"/System/ExportTasks/Edit?id={export}", $"/System/Connections/Edit?id={connection}" })
        {
            var response = await browser.GetAsync(page);
            Assert.True(response.StatusCode == HttpStatusCode.OK, page + " → " + response.StatusCode);
        }

        var edit = await (await browser.GetAsync($"/System/ImportTasks/Edit?id={rule}")).Content.ReadAsStringAsync();
        Assert.Contains("value=\"Seite Regel\"", edit, StringComparison.Ordinal);

        // an empty name: the page shows the message of the service
        var invalid = await browser.PostAsync($"/System/ImportTasks/Edit?id={rule}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Input.Name"] = "", ["Input.Type"] = "2", ["Input.SourcePath"] = "/scans", ["__RequestVerificationToken"] = Token(edit),
        }));
        Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
        Assert.Contains("Name ist erforderlich.", await invalid.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var saved = await browser.PostAsync($"/System/ImportTasks/Edit?id={rule}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Input.Name"] = "Seite Regel neu", ["Input.Type"] = "2", ["Input.SourcePath"] = "/scans/seite", ["Input.IsEnabled"] = "true",
            ["Input.LookbackMode"] = "all", ["__RequestVerificationToken"] = Token(edit),
        }));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var after = await JsonAsync(await api.GetAsync($"/api/v1/tasks/imports/{rule}"));
        Assert.Equal("Seite Regel neu", after.GetProperty("name").GetString());
        Assert.Equal("/scans/seite", after.GetProperty("filesystem").GetProperty("sourcePath").GetString());

        // the group page moves rules through the service as well
        var b1 = await CreateFolderRuleAsync(api, "Seite B1", extra: new Dictionary<string, object?> { ["groupId"] = group });
        var b2 = await CreateFolderRuleAsync(api, "Seite B2", extra: new Dictionary<string, object?> { ["groupId"] = group });
        var groupPage = await (await browser.GetAsync($"/System/ImportGroups/Edit?id={group}")).Content.ReadAsStringAsync();
        var move = await browser.PostAsync($"/System/ImportGroups/Edit?id={group}&handler=Move", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["ruleId"] = b2.ToString(), ["delta"] = "-1", ["__RequestVerificationToken"] = Token(groupPage),
        }));
        Assert.Equal(HttpStatusCode.Redirect, move.StatusCode);
        var order = (await JsonAsync(await api.GetAsync($"/api/v1/tasks/import-groups/{group}"))).GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("id").GetInt64());
        Assert.Equal([b2, b1], order);
    }

    [DbFact]
    public async Task The_pages_of_rules_groups_and_exports_keep_the_recipient()
    {
        var s = await SeedAsync();
        long recipient;
        using (var scope = site.Services.CreateScope())
        {
            var db = Service<AppDbContext>(scope);
            var entry = new Recipient { Name = "Haushalt Mustermann", CreateDate = DateTime.UtcNow, UpdateDate = DateTime.UtcNow, UpdateState = UpdateState.Created };
            db.Add(entry);
            await db.SaveChangesAsync();
            recipient = entry.Id;
        }

        var browser = site.Browser();
        var login = await (await browser.GetAsync("/Account/Login")).Content.ReadAsStringAsync();
        await browser.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Input.Username"] = PaperFactory.AdminUser, ["Input.Password"] = PaperFactory.AdminPassword, ["__RequestVerificationToken"] = Token(login),
        }));

        foreach (var (page, fields) in new (string, Dictionary<string, string>)[]
        {
            ("ImportTasks", new() { ["Input.Type"] = "2", ["Input.SourcePath"] = "/scans", ["Input.LookbackMode"] = "all" }),
            ("ImportGroups", new()),
            ("ExportTasks", new() { ["Input.Type"] = "1", ["Input.TargetLocationId"] = s.Location.ToString(), ["Input.PathTemplate"] = "{Recipient}/{Title}{Ext}" }),
        })
        {
            var empty = await (await browser.GetAsync($"/System/{page}/Edit")).Content.ReadAsStringAsync();
            Assert.Contains("Input.RecipientId", empty, StringComparison.Ordinal);
            fields["Input.Name"] = "Fuer den Haushalt " + page;
            fields["Input.RecipientId"] = recipient.ToString();
            fields["__RequestVerificationToken"] = Token(empty);
            var saved = await browser.PostAsync($"/System/{page}/Edit", new FormUrlEncodedContent(fields));
            Assert.True(saved.StatusCode == HttpStatusCode.Redirect, page + ": " + (saved.StatusCode == HttpStatusCode.OK ? await saved.Content.ReadAsStringAsync() : saved.StatusCode));

            // the view names it, and the editor has it chosen (a new export leads back to the list, so its id comes from the database)
            var id = Regex.Match(saved.Headers.Location!.OriginalString, @"\d+$").Value;
            if (id.Length == 0)
            {
                using var scope = site.Services.CreateScope();
                id = (await Service<AppDbContext>(scope).ExportTasks.SingleAsync(t => t.Name == fields["Input.Name"])).Id.ToString();
            }

            Assert.Contains("Haushalt Mustermann", await (await browser.GetAsync($"/System/{page}/Details?id={id}")).Content.ReadAsStringAsync(), StringComparison.Ordinal);
            var edit = await (await browser.GetAsync($"/System/{page}/Edit?id={id}")).Content.ReadAsStringAsync();
            Assert.Contains($"name=\"Input.RecipientId\" value=\"{recipient}\"", edit, StringComparison.Ordinal);
        }
    }

    private static string Token(string page) => Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*?value=\"([^\"]+)\"").Groups[1].Value;
}
