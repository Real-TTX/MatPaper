using System.Globalization;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MatPaper;
using MatPaper.Api;
using MatPaper.Configuration;
using MatPaper.Data;
using MatPaper.Platform;
using MatPaper.Services;
using MatPaper.Services.Ai;
using MatPlatform;

var builder = WebApplication.CreateBuilder(args);

// Resolve data directory and ensure required subfolders exist.
var dataDir = Environment.GetEnvironmentVariable("MATPAPER_DATA") ?? "/data";
Directory.CreateDirectory(dataDir);
Directory.CreateDirectory(Path.Combine(dataDir, "config"));
Directory.CreateDirectory(Path.Combine(dataDir, "keys"));
Directory.CreateDirectory(Path.Combine(dataDir, "thumbnails"));
Directory.CreateDirectory(Path.Combine(dataDir, "tmp"));     // temporary local copies of remote (SMB) files

// Load application configuration (creates defaults on first run).
var appConfig = AppConfigLoader.Load(dataDir);

// Staging area for documents waiting in the review inbox (env MATPAPER_INBOX / config overrides).
Directory.CreateDirectory(appConfig.ResolveInboxPath(dataDir));

// App version for the footer; data directory for the settings page.
AppInfo.Version = Environment.GetEnvironmentVariable("APP_VERSION") ?? "local";
AppInfo.DataDir = dataDir;

// QuestPDF community licence (free below 1M USD annual revenue) — used for
// camera-scan-to-PDF and mail-body-to-PDF generation.
QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(appConfig.Database.ConnectionString));

builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDir, "keys")))
    .SetApplicationName("MatPaper");

// Authentication / session / authorization services.
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<PasswordHasher<User>>();
builder.Services.AddScoped<SignInService>();
builder.Services.AddScoped<CurrentUser>();
builder.Services.AddSingleton<SetupState>();
builder.Services.AddScoped<SessionCookieEvents>();
builder.Services.AddScoped<ExternalSignInService>();

// Document ingest + processing pipeline.
builder.Services.AddSingleton<DocumentProcessingQueue>();
builder.Services.AddSingleton<DocumentStorageService>();
builder.Services.AddSingleton<TesseractOcrRunner>();
builder.Services.AddSingleton<DocumentTextExtractor>();
builder.Services.AddSingleton<ThumbnailService>();
builder.Services.AddScoped<InboxService>();
builder.Services.AddScoped<DocumentIngestService>();
builder.Services.AddScoped<DocumentFilingService>();
builder.Services.AddScoped<DocumentActions>();
builder.Services.AddScoped<DocumentEdits>();
builder.Services.AddScoped<NameService>();
builder.Services.AddScoped<RecipientService>();
builder.Services.AddScoped<DocumentSidecarService>();
builder.Services.AddScoped<ArchiveNumberService>();
builder.Services.AddScoped<DocumentAlignService>();
builder.Services.AddScoped<StorageScanService>();
builder.Services.AddSingleton<InvoiceDataExtractor>();
builder.Services.AddSingleton<InvoicePdfRenderer>();
builder.Services.AddSingleton<LearnedSuggestions>();
builder.Services.AddScoped<DocumentAnalysisService>();
builder.Services.AddScoped<MatPaper.Services.Recognition.RecipientPresets>();
builder.Services.AddScoped<MatPaper.Services.Recognition.RecognitionJobs>();
builder.Services.AddScoped<MatPaper.Services.Recognition.DocumentRecognitionService>();
builder.Services.AddScoped<MatPaper.Services.Recognition.FieldReasons>();
builder.Services.AddScoped<DocumentExporter>();
builder.Services.AddHostedService<DocumentProcessingService>();

// What the recognition left open is asked of MatAi, when an administrator switched it on (System › App connections). The client follows no redirect (the key
// would go along) and logs nothing of its requests; each request has a timeout of its own.
builder.Services.AddHttpClient(ChatCompletionsClient.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) })
    .RemoveAllLoggers();
builder.Services.AddSingleton(sp => new AiKeyStore(sp.GetRequiredService<IDataProtectionProvider>(), dataDir));
builder.Services.AddSingleton<ChatCompletionsClient>();
builder.Services.AddSingleton<IAiGateway, MatAiGateway>();
builder.Services.AddSingleton<DocumentAiQueue>();
builder.Services.AddHostedService<DocumentAiService>();

// Import/export task scheduling + runners.
builder.Services.AddSingleton(appConfig);
builder.Services.AddSingleton<SecretProtector>();
builder.Services.AddSingleton<OAuthService>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<Fmt>();
builder.Services.AddScoped<ThemeService>();
builder.Services.AddScoped<MenuService>();
builder.Services.AddSingleton<PageRoutes>();
builder.Services.AddSingleton<MatPaper.Controls.Toolkit>();
builder.Services.AddSingleton<TaskTriggerQueue>();
builder.Services.AddScoped<ConnectionService>();
builder.Services.AddScoped<ImportRunner>();
builder.Services.AddScoped<ImportBrowser>();
builder.Services.AddScoped<ExportRunner>();
builder.Services.AddScoped<DocumentForwardService>();

// The webhooks of forwarding rules: no redirect (the token would go along) and no request in the log (an address can carry a secret).
builder.Services.AddHttpClient(DocumentForwardService.HttpClientName, client => client.Timeout = TimeSpan.FromMinutes(2))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) })
    .RemoveAllLoggers();
builder.Services.AddHostedService<TaskSchedulerService>();

// The Mat platform contract (MatDesign docs/PLATFORM.md, contract 2): /api, /api/health, /api/state, /api/configure, /api/connections with MAT_API_KEY or a
// token of MatIdentity, what MatPaper consumes (identity.oidc and ai.openai, set by the MATIDENTITY_* and MATAI_* variables) and what it adds to a shell
// (launcher, widgets). The package MatPlatform (a copy in MatPlatform/) serves the endpoints and the Connections area (System → App connections,
// administrators only; the bindings it keeps are in {data}/matplatform); PaperPlatform describes MatPaper and supplies the values through these services.
// MAT_PUBLIC_URL fixes the public address.
builder.Services.AddScoped<InstanceStatusService>();
builder.Services.AddScoped<InstanceSettingsService>();
var publicUrl = MatPlatformSettings.From(builder.Configuration, PaperPlatform.AppId).AppPublicUrl;
var platformSettings = builder.AddMatPlatform<PaperPlatform>(o => PaperPlatform.Describe(o, publicUrl), options =>
{
    options.DefaultLanguage = (appConfig.Display?.Culture ?? "de").StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "en" : "de";
    options.DataDirectory = dataDir;
    options.ConnectionsAccess = http => Task.FromResult(http.User.IsInRole(ExternalSignInService.AdminRole));
});

// MatCloud (MatDesign docs/CLOUD.md section 4, MatPlatform's MatCloudConnection): MatPaper connects to one account (System › App connections) and then sends
// documents by mail through it (when MatSMTP is not bound) and keeps its backups there (a backup task with "MatCloud" as its target).
builder.Services.AddMatCloudConnection(o =>
{
    o.App = "matpaper";
    o.AppName = "MatPaper";
    o.AppVersion = AppInfo.Version;
    o.DataDirectory = dataDir;
    o.PublicUrl = publicUrl;
});
builder.Services.AddSingleton(MatSmtpSettings.From(builder.Configuration));
builder.Services.AddScoped<PaperMailService>();

// The API of MatPaper (/api/v1, docs/API.md) and its MCP server (/mcp, docs/MCP.md): personal keys (Account → API) that act as their user.
builder.Services.AddPaperApi();
builder.Services.AddMcpServer(o => o.ServerInstructions = "MatPaper is a document archive (invoices, letters, contracts). Search with search_documents, "
        + "add up invoices with invoice_totals, read one with get_document. Amounts of credit notes are negative. A recipient is one of the "
        + "companies or persons of this archive a document is for, a correspondent the other side. Names of recipients, correspondents, types and tags must "
        + "match exactly: list them first when unsure.")
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<PaperMcpTools>();

// Phase 7: share links + PDF generation.
builder.Services.AddScoped<ShareLinkService>();
builder.Services.AddSingleton<ImageToPdfService>();
builder.Services.AddSingleton<HtmlToPdfConverter>();

// Allow large document uploads (multipart) — default limits are too small for PDFs.
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 512L * 1024 * 1024);
builder.Services.Configure<FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = 512L * 1024 * 1024;
    o.ValueLengthLimit = int.MaxValue;
});

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = "MatPaper.Session";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.IsEssential = true;
        o.LoginPath = "/Account/Login";
        o.LogoutPath = "/Account/Logout";
        o.AccessDeniedPath = "/Account/AccessDenied";
        o.SlidingExpiration = true;
        o.ExpireTimeSpan = TimeSpan.FromDays(14);
        o.EventsType = typeof(SessionCookieEvents);
    })
    // Sign-in through MatIdentity, only when MATIDENTITY_AUTHORITY is set (nothing changes without it).
    .AddMatIdentitySignIn<PaperIdentityUsers>(platformSettings, o =>
    {
        o.CookieScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        o.LoginPath = "/Account/Login";
        o.AccessDeniedPath = "/Account/AccessDenied";
    });

builder.Services.AddAuthentication()
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiKeyAuthentication>(ApiKeyAuthentication.SchemeName, null);

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", policy => policy.RequireRole("Admin"));
    // the API and the MCP server: only a personal key, never the cookie of the browser (their endpoints take no anti-forgery token)
    options.AddPolicy(ApiKeyAuthentication.Policy, policy => policy.AddAuthenticationSchemes(ApiKeyAuthentication.SchemeName).RequireAuthenticatedUser());
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

// Localization: resource keys are the English source strings, so untranslated text still
// renders in English. The visible default culture comes from the config (German).
builder.Services.AddLocalization(o => o.ResourcesPath = "Resources");

builder.Services.AddRazorPages(options =>
{
    options.Conventions.AllowAnonymousToPage("/Error");
    options.Conventions.AllowAnonymousToFolder("/Account");
    options.Conventions.AllowAnonymousToFolder("/Share");
    options.Conventions.AuthorizeFolder("/System", "AdminOnly");
})
    .AddViewLocalization()
    .AddDataAnnotationsLocalization(o =>
        o.DataAnnotationLocalizerProvider = (_, factory) => factory.Create(typeof(SharedResource)));

// ASP.NET adds an implicit [Required] for non-nullable reference types whose message is
// framework-supplied and therefore never reaches our resource file. The PageModels do
// their own (localized) required checks, so turn the implicit one off.
builder.Services.Configure<MvcOptions>(o =>
{
    o.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true;
    // The toolkit's multiple picker posts its keys joined by a comma; a list of numbers takes that as well as the usual repeated values.
    o.ModelBinderProviders.Insert(0, new CommaSeparatedBinderProvider());
});

builder.Services.Configure<RequestLocalizationOptions>(o =>
{
    var languages = new[] { new CultureInfo("de-DE"), new CultureInfo("en-US") };
    var configured = languages.FirstOrDefault(c =>
        string.Equals(c.Name, appConfig.Display?.Culture, StringComparison.OrdinalIgnoreCase)) ?? languages[0];

    // The neutral parents ("de", "en") are listed as well: ASP.NET only falls back from a regional
    // culture to its parent (de-AT → de), never from "de" to "de-DE". Without them a browser asking
    // for just "de" (Firefox does) or "de-AT" would get the default language instead of German.
    var matchable = languages.Concat(languages.Select(c => c.Parent)).ToList();

    o.DefaultRequestCulture = new RequestCulture(configured);
    o.SupportedCultures = matchable;
    o.SupportedUICultures = matchable;

    // A cookie set by the language switch wins over the browser's Accept-Language.
    o.RequestCultureProviders.Insert(0, new CookieRequestCultureProvider());
});

var app = builder.Build();

// The icon sprites are read at startup: a page body renders before its layout does, and its icons need to know which sprite they live in.
app.Services.GetRequiredService<MatPaper.Controls.Toolkit>();

// Startup migration with retry to tolerate Postgres warmup.
const int maxAttempts = 10;
for (var attempt = 1; attempt <= maxAttempts; attempt++)
{
    try
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        app.Logger.LogInformation("Applying database migrations (attempt {Attempt}/{MaxAttempts}).", attempt, maxAttempts);
        db.Database.Migrate();
        scope.ServiceProvider.GetRequiredService<ArchiveNumberService>().AdoptAsync(CancellationToken.None).GetAwaiter().GetResult();
        app.Logger.LogInformation("Database migrations applied successfully.");

        // A headless install (MATPAPER_ADMIN_PASSWORD): the first administrator is seeded, so there is no setup page.
        if (scope.ServiceProvider.GetRequiredService<SignInService>()
            .SeedAdministratorAsync(Environment.GetEnvironmentVariable(SignInService.AdminPasswordVariable)).GetAwaiter().GetResult())
        {
            app.Logger.LogInformation("Administrator '{Username}' seeded from {Variable}.", SignInService.SeededAdminUsername, SignInService.AdminPasswordVariable);
        }

        break;
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "Migration attempt {Attempt}/{MaxAttempts} failed.", attempt, maxAttempts);
        if (attempt == maxAttempts)
        {
            throw;
        }

        Thread.Sleep(3000);
    }
}

app.UseRequestLocalization(app.Services.GetRequiredService<IOptions<RequestLocalizationOptions>>().Value);
// Errors get a readable page instead of a blank browser 404 / 500. Re-execute keeps the
// original status code, so a 404 stays a 404 for the browser and for monitoring.
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Error");
}

app.UseStatusCodePagesWithReExecute("/Error", "?code={0}");

// The API and the MCP server answer JSON, also when they refuse: no HTML error page in place of their answers.
app.Use((context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/v1") || context.Request.Path.StartsWithSegments("/mcp"))
    {
        if (context.Features.Get<Microsoft.AspNetCore.Diagnostics.IStatusCodePagesFeature>() is { } pages)
        {
            pages.Enabled = false;
        }
    }

    return next();
});

app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<SetupRedirectMiddleware>();
app.UseAuthorization();
app.MapRazorPages();
app.MapMatPlatform();
app.MapPaperApi();
app.MapMcp("/mcp").RequireAuthorization(ApiKeyAuthentication.Policy);

app.Run();
