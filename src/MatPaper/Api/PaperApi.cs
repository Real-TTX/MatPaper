using System.Text.Json;
using System.Threading.RateLimiting;
using MatPaper.Data;
using MatPaper.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Primitives;
using Microsoft.OpenApi;

namespace MatPaper.Api;

/// <summary>The query of a list: the filter (<see cref="ApiFilter"/>) and the page.</summary>
public sealed class FilterQuery
{
    /// <summary>Full-text search (words of the text and the title; an archive number).</summary>
    [FromQuery(Name = "q")] public string? Q { get; set; }

    /// <summary>Correspondent by id or name; repeat for several, "none" for documents without one.</summary>
    [FromQuery(Name = "correspondent")] public StringValues? Correspondent { get; set; }

    /// <summary>Document type by id or name ("Rechnung").</summary>
    [FromQuery(Name = "type")] public StringValues? Type { get; set; }

    /// <summary>Tag by id or name ("Finanzamt").</summary>
    [FromQuery(Name = "tag")] public StringValues? Tag { get; set; }

    /// <summary>any (default): one of the tags is enough; all: every tag must be there.</summary>
    [FromQuery(Name = "tagMatch")] public string? TagMatch { get; set; }

    /// <summary>Project by id or name.</summary>
    [FromQuery(Name = "project")] public StringValues? Project { get; set; }

    /// <summary>From this day (the document date, else the day it was added), yyyy-MM-dd.</summary>
    [FromQuery(Name = "from")] public DateOnly? From { get; set; }

    /// <summary>Up to and including this day, yyyy-MM-dd.</summary>
    [FromQuery(Name = "to")] public DateOnly? To { get; set; }

    /// <summary>archive (default: not ignored, not deleted), pending (in the inbox), reviewed (confirmed), ignored, any.</summary>
    [FromQuery(Name = "review")] public string? Review { get; set; }

    /// <summary>with, without or all (default).</summary>
    [FromQuery(Name = "amount")] public string? Amount { get; set; }

    /// <summary>all (default), mine, shared, common.</summary>
    [FromQuery(Name = "scope")] public string? Scope { get; set; }

    /// <summary>Only documents changed or added after this moment (ISO 8601).</summary>
    [FromQuery(Name = "changedSince")] public DateTime? ChangedSince { get; set; }

    /// <summary>added (default), newest, oldest, title, amount, amount_desc.</summary>
    [FromQuery(Name = "sort")] public string? Sort { get; set; }

    public ApiFilter ToFilter() => new()
    {
        Q = Q,
        Correspondent = PaperApi.Values(Correspondent),
        Type = PaperApi.Values(Type),
        Tag = PaperApi.Values(Tag),
        TagMatch = TagMatch,
        Project = PaperApi.Values(Project),
        From = From,
        To = To,
        Review = Review,
        Amount = Amount,
        Scope = Scope,
        ChangedSince = ChangedSince,
        Sort = Sort,
    };

}

/// <summary>
/// The API of MatPaper, <c>/api/v1</c> (docs/API.md): documents with their invoice data, sums, export, upload, and the master data, for the
/// person a key belongs to. The description is served at <c>/api/v1/openapi.json</c>. Not to be confused with the platform's <c>/api</c>
/// (MatPlatform: the app's state for a shell, with MAT_API_KEY), which knows no person.
/// </summary>
public static class PaperApi
{
    public const string Version = "v1";

    /// <summary>The rate limit of <c>POST /api/v1/device/start</c> (anonymous): a few sign-ins a minute per caller address.</summary>
    public const string DeviceStartRateLimit = "matpaper-device-start";

    private const string DevicePath = "/api/" + Version + "/device";

    public static IServiceCollection AddPaperApi(this IServiceCollection services)
    {
        services.AddTaskApi();
        services.AddScoped<DocumentApiService>();
        services.AddScoped<DeviceSignInService>();
        services.AddRateLimiter(limiter => limiter.AddPolicy(DeviceStartRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })));
        services.AddOpenApi(Version, options =>
        {
            options.ShouldInclude = description => description.GroupName == Version;
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info = new OpenApiInfo
                {
                    Title = "MatPaper API",
                    Version = Version,
                    Description = "Documents, their invoice data, sums and export for the person a key belongs to. Send a personal key "
                        + "(Account → API) as `Authorization: Bearer mp_…`, or let an app get one through the sign-in of a device (device/start, device/poll). "
                        + "Read docs/API.md for the filters and a sync recipe.",
                };
                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
                document.Components.SecuritySchemes["bearer"] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    Description = "A personal key of MatPaper (mp_…), made under Account → API.",
                };
                document.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("bearer", document)] = [] }];

                // the sign-in of a device comes before there is a key
                foreach (var (path, item) in document.Paths ?? [])
                {
                    if (path.StartsWith(DevicePath + "/", StringComparison.Ordinal) && item.Operations is { } operations)
                    {
                        foreach (var operation in operations.Values)
                        {
                            operation.Security = [new OpenApiSecurityRequirement()];
                        }
                    }
                }

                return Task.CompletedTask;
            });
        });
        return services;
    }

    public static void MapPaperApi(this WebApplication app)
    {
        app.MapOpenApi("/api/{documentName}/openapi.json").AllowAnonymous();

        // The sign-in of a device in the browser (docs/API.md, "Signing in a device"): before there is a key, so anonymous.
        var device = app.MapGroup(DevicePath)
            .WithGroupName(Version)
            .AllowAnonymous()
            .DisableAntiforgery()
            .AddEndpointFilter(Refusals);

        device.MapPost("/start", async (HttpRequest request, DeviceSignInService devices, IStringLocalizer<SharedResource> l, CancellationToken ct) =>
                await devices.StartAsync(await BodyAsync<DeviceStartInput>(request, l, ct), ct))
            .RequireRateLimiting(DeviceStartRateLimit)
            .AddOpenApiOperationTransformer(JsonBody<DeviceStartInput>)
            .Produces<DeviceStartAnswer>()
            .WithSummary("Start the sign-in of a device (no key): show userCode, open verificationUrl, then poll with deviceCode every interval seconds.");

        device.MapPost("/poll", async (HttpRequest request, DeviceSignInService devices, IStringLocalizer<SharedResource> l, CancellationToken ct) =>
            {
                var result = await devices.PollAsync((await BodyAsync<DevicePollInput>(request, l, ct)).DeviceCode, ct);
                return result.State switch
                {
                    DevicePollState.Granted => Results.Ok(result.Answer),
                    DevicePollState.Waiting => throw new ApiException(StatusCodes.Status428PreconditionRequired, string.Empty,
                        l["The device is not allowed yet: the person has to confirm it in the browser."].Value),
                    _ => throw new ApiException(StatusCodes.Status400BadRequest, string.Empty,
                        l["The sign-in was denied, has expired or is finished already. Start it again."].Value),
                };
            })
            .AddOpenApiOperationTransformer(JsonBody<DevicePollInput>)
            .Produces<DeviceTokenAnswer>()
            .WithSummary("Ask whether the person allowed the device: 428 while waiting, 200 with the key once, 400 when denied, expired, unknown or fetched already.");

        var api = app.MapGroup("/api/" + Version)
            .WithGroupName(Version)
            .RequireAuthorization(ApiKeyAuthentication.Policy)
            .DisableAntiforgery()
            .AddEndpointFilter(Refusals);

        api.MapTaskApi();

        api.MapGet("/me", (CurrentUser user) => new MeAnswer(
                user.UserId ?? 0, user.Username ?? string.Empty, user.DisplayName ?? string.Empty, user.Role ?? string.Empty,
                ApiKeyAuthentication.CanWrite(user), user.Claim(ApiKeyAuthentication.KeyNameClaim) ?? string.Empty, TaskApi.Features(user, MeAnswer.AllFeatures)))
            .WithSummary("Who the key belongs to, whether it may write and what this MatPaper can do (features: filing, delete, thumbnail).");

        api.MapGet("/documents", async ([AsParameters] FilterQuery query, DocumentApiService documents, CancellationToken ct, int page = 1, int pageSize = 50) =>
                await documents.SearchAsync(await documents.ResolveAsync(query.ToFilter(), ct), page, pageSize, ct))
            .WithSummary("Documents of a filter, a page at a time (pageSize up to 500).");

        api.MapGet("/documents/totals", async ([AsParameters] FilterQuery query, DocumentApiService documents, CancellationToken ct) =>
                await documents.TotalsAsync(await documents.ResolveAsync(query.ToFilter(), ct), ct))
            .WithSummary("The sums of a filter per currency (gross; net and tax when every document has them).");

        api.MapGet("/documents/export", async ([AsParameters] FilterQuery query, DocumentApiService documents, DocumentExporter exporter, CancellationToken ct, string format = "zip") =>
            {
                var filter = await documents.ResolveAsync(query.ToFilter(), ct);
                var sorted = documents.Sorted(documents.Filtered(filter), filter with { Sort = query.Sort is null ? "oldest" : filter.Sort });
                var stamp = DateTime.UtcNow.ToString("yyyy-MM-dd-HHmm", System.Globalization.CultureInfo.InvariantCulture);
                if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
                {
                    return Results.File(await exporter.WriteCsvAsync(sorted, ct), "text/csv; charset=utf-8", $"MatPaper-{stamp}.csv");
                }

                if (!string.Equals(format, "zip", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ApiException(400, "format", "format is zip or csv.");
                }

                if (await documents.Filtered(filter).CountAsync(ct) > DocumentExporter.MaxDocuments)
                {
                    throw new ApiException(400, string.Empty, $"At most {DocumentExporter.MaxDocuments} documents fit in one ZIP: narrow the filter.");
                }

                return Results.File(await exporter.WriteZipAsync(sorted, ct), "application/zip", $"MatPaper-{stamp}.zip");
            })
            .WithSummary("The documents of a filter as a ZIP (files, e-invoice XML, a table) or as a CSV table.");

        api.MapGet("/documents/{id:long}", async (long id, DocumentApiService documents, CancellationToken ct) => await documents.GetAsync(id, ct))
            .WithSummary("One document.");

        api.MapGet("/documents/{id:long}/text", async (long id, DocumentApiService documents, CancellationToken ct) =>
                Results.Text(await documents.GetTextAsync(id, ct), "text/plain; charset=utf-8"))
            .WithSummary("The recognised text of a document.");

        api.MapGet("/documents/{id:long}/file", async (long id, DocumentApiService documents, DocumentStorageService storage, CancellationToken ct) =>
            {
                var document = await documents.FindForFileAsync(id, ct);
                var type = DocumentContentType.FromFileName(document.OriginalFileName);
                Stream stream;
                try
                {
                    stream = await storage.OpenDocumentReadAsync(document, ct);
                }
                catch (FileNotFoundException)
                {
                    throw new ApiException(404, "file", "The file of the document is missing in its storage location.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not ApiException)
                {
                    throw new ApiException(502, "file", "The storage location is not reachable.");
                }

                return Results.File(stream, type, document.OriginalFileName, enableRangeProcessing: true);
            })
            .WithSummary("The file of a document, as it was added.");

        api.MapGet("/documents/{id:long}/xml", async (long id, DocumentApiService documents, DocumentExporter exporter, CancellationToken ct) =>
            {
                var document = await documents.FindForFileAsync(id, ct);
                var xml = document.HasEInvoiceXml ? await exporter.ReadXmlAsync(document, ct) : null;
                return xml is null
                    ? throw new ApiException(404, "xml", "The document has no e-invoice XML kept next to it.")
                    : Results.File(xml, "application/xml", Path.GetFileNameWithoutExtension(document.OriginalFileName) + ".xml");
            })
            .WithSummary("The original XML of an imported XRechnung.");

        api.MapPatch("/documents/{id:long}", async (long id, DocumentChange change, DocumentApiService documents, CancellationToken ct) =>
                await documents.ChangeAsync(id, change, ct))
            .WithSummary("Change title, date, correspondent, type, project, archive number, review, amounts, invoice number, due date and tags (a key that may write). A filed file follows the template of its location.");

        api.MapDelete("/documents/{id:long}", async (long id, DocumentApiService documents, CancellationToken ct) =>
            {
                await documents.DeleteAsync(id, ct);
                return Results.NoContent();
            })
            .WithSummary("Delete a document as the browser does (its owner or an administrator, a key that may write). A filed file stays in its storage location.");

        api.MapGet("/documents/{id:long}/thumbnail", async (long id, DocumentApiService documents, CancellationToken ct) =>
                await documents.ThumbnailPathAsync(id, ct) is { } path ? Results.File(path, "image/webp") : Results.NotFound())
            .WithSummary("The picture of the first page (WebP), 404 while there is none.");

        api.MapPost("/documents", async (HttpRequest request, DocumentApiService documents, DocumentIngestService ingest, CurrentUser user, CancellationToken ct) =>
            {
                if (!documents.CanWrite)
                {
                    throw new ApiException(403, string.Empty, "This key may only read. Make a key that may write.");
                }

                if (!request.HasFormContentType)
                {
                    throw new ApiException(400, "file", "Send the file as multipart/form-data in the field \"file\".");
                }

                var form = await request.ReadFormAsync(ct);
                var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault()
                    ?? throw new ApiException(400, "file", "Send the file as multipart/form-data in the field \"file\".");

                var filter = await documents.ResolveAsync(new ApiFilter
                {
                    Correspondent = Values(form["correspondent"]),
                    Type = Values(form["type"]),
                    Tag = Values(form["tag"]),
                    Project = Values(form["project"]),
                }, ct);

                await using var content = file.OpenReadStream();
                var batch = await ingest.IngestFileAsync(content, Path.GetFileName(file.FileName), null,
                    filter.CorrespondentIds.FirstOrDefault(i => i != 0) is var c and > 0 ? c : (long?)null,
                    filter.DocumentTypeIds.FirstOrDefault(i => i != 0) is var t and > 0 ? t : (long?)null,
                    filter.ProjectIds.FirstOrDefault(i => i != 0) is var p and > 0 ? p : (long?)null,
                    filter.TagIds.Where(i => i != 0).ToList(), user.UserId, ct);

                var answer = new UploadAnswer(
                    batch.Items.Select(i => new UploadedDocument(i.Label, i.Result.Status.ToString().ToLowerInvariant(),
                        i.Result.Status is IngestStatus.Created or IngestStatus.Duplicate ? i.Result.DocumentId : null)).ToList(),
                    batch.Failed.Select(f => $"{f.Label}: {f.Reason}").ToList());
                return Results.Json(answer, statusCode: batch.Created > 0 ? StatusCodes.Status201Created : StatusCodes.Status200OK);
            })
            .DisableAntiforgery()
            .WithSummary("Add a document (multipart: file; optional correspondent, type, tag, project by id or name). It lands in the inbox.");

        api.MapGet("/correspondents", async (DocumentApiService documents, CancellationToken ct) => await documents.CorrespondentsAsync(ct));
        api.MapGet("/document-types", async (DocumentApiService documents, CancellationToken ct) => await documents.DocumentTypesAsync(ct));
        api.MapGet("/tags", async (DocumentApiService documents, CancellationToken ct) => await documents.TagsAsync(ct));
        api.MapGet("/projects", async (DocumentApiService documents, CancellationToken ct) => await documents.ProjectsAsync(ct));
    }

    /// <summary>The JSON body of a request; a missing or broken one is a 400 in the form of the API.</summary>
    private static async Task<T> BodyAsync<T>(HttpRequest request, IStringLocalizer<SharedResource> l, CancellationToken ct)
        where T : class
    {
        try
        {
            if (request.HasJsonContentType() && await request.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, ct) is { } body)
            {
                return body;
            }
        }
        catch (JsonException)
        {
        }

        throw new ApiException(StatusCodes.Status400BadRequest, string.Empty, l["Send the request as JSON (Content-Type: application/json)."].Value);
    }

    /// <summary>
    /// Describes the JSON body that <see cref="BodyAsync{T}"/> reads (not <c>Accepts</c>: that one makes routing answer another content type with a 415
    /// that has no endpoint of its own, so it would end at the sign-in page instead of a 400 of the API).
    /// </summary>
    private static async Task JsonBody<T>(OpenApiOperation operation, Microsoft.AspNetCore.OpenApi.OpenApiOperationTransformerContext context, CancellationToken ct)
        => operation.RequestBody = new OpenApiRequestBody
        {
            Required = true,
            Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = await context.GetOrCreateSchemaAsync(typeof(T), null, ct) } },
        };

    /// <summary>The values of a repeated field, without empty ones.</summary>
    internal static string[] Values(StringValues? values) => (values ?? StringValues.Empty).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).ToArray();

    /// <summary>An <see cref="ApiException"/> becomes <c>{"errors": {field: message}}</c> with its status code.</summary>
    private static async ValueTask<object?> Refusals(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (ApiException ex)
        {
            return Results.Json(new { errors = new Dictionary<string, string> { [ex.Field] = ex.Message } }, statusCode: ex.Status);
        }
    }
}
