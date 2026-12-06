using System.Text.Json;
using System.Text.Json.Nodes;
using MatPaper.Services;
using Microsoft.Extensions.Localization;
using Microsoft.OpenApi;

namespace MatPaper.Api;

/// <summary>
/// The administration part of the API, <c>/api/v1/tasks/…</c> (docs/API.md, "Import, export and connections"): import rules and groups, export tasks,
/// the task history, connections, and the storage locations and users the forms choose from – instance-wide, as under System in the browser, so only for
/// a key of an administrator (403 otherwise), and changes only with a key that may write. A program such as ThixPaper manages the imports of a MatPaper
/// with it; <c>/me</c> lists the feature <c>tasks</c> for an administrator.
/// </summary>
public static class TaskApi
{
    /// <summary>The entry of <c>features</c> in <c>/me</c> for an administrator.</summary>
    public const string Feature = "tasks";

    /// <summary>The services of the System pages that the API shares (the checks and saving of the forms) and the API's own.</summary>
    public static IServiceCollection AddTaskApi(this IServiceCollection services)
    {
        services.AddScoped<ImportTaskService>();
        services.AddScoped<ImportGroupService>();
        services.AddScoped<ExportTaskService>();
        services.AddScoped<ConnectionEditService>();
        services.AddScoped<TaskApiService>();
        return services;
    }

    /// <summary>The features of <c>/me</c>, with <see cref="Feature"/> for an administrator.</summary>
    public static IReadOnlyList<string> Features(CurrentUser user, IReadOnlyList<string> features)
        => user.IsAdmin ? [.. features, Feature] : features;

    /// <summary>Marks a POST that changes nothing (a test, a picker, the dry run): a key that may only read may call it.</summary>
    private sealed class ReadsOnly;

    public static void MapTaskApi(this RouteGroupBuilder api)
    {
        var tasks = api.MapGroup("/tasks").AddEndpointFilter(Guard).WithTags("Tasks");

        // ---------------------------------------------------------------- import rules
        var imports = tasks.MapGroup("/imports");
        imports.MapGet("/", async (TaskApiService s, CancellationToken ct, string? q = null, string? type = null, bool? enabled = null, string? group = null)
                => await s.ImportListAsync(q, type, enabled, group, ct))
            .Produces<IReadOnlyList<ImportTaskItem>>()
            .WithSummary("Import rules (q: name contains; type: filesystem|imap|pop3|smb; enabled; group: none or an id), by name.");
        imports.MapPost("/", async (HttpRequest r, TaskApiService s, IStringLocalizer<SharedResource> l, CancellationToken ct) =>
            {
                var created = await s.ImportSaveAsync(0, await BodyAsync(r, l, optional: false, ct), ct);
                return Results.Created($"/api/{PaperApi.Version}/tasks/imports/{created.Id}", created);
            })
            .AddOpenApiOperationTransformer(JsonBody<ImportTaskInput>)
            .Produces<ImportTaskAnswer>(StatusCodes.Status201Created)
            .WithSummary("Create an import rule (checked as the wizard checks it; 400 with the problems per field).");
        imports.MapGet("/{id:long}", async (long id, TaskApiService s, CancellationToken ct) => await s.ImportGetAsync(id, ct))
            .Produces<ImportTaskAnswer>()
            .WithSummary("An import rule with all its settings (passwords never: hasPassword).");
        imports.MapPatch("/{id:long}", async (long id, HttpRequest r, TaskApiService s, IStringLocalizer<SharedResource> l, CancellationToken ct)
                => await s.ImportSaveAsync(id, await BodyAsync(r, l, optional: false, ct), ct))
            .AddOpenApiOperationTransformer(JsonBody<ImportTaskInput>)
            .Produces<ImportTaskAnswer>()
            .WithSummary("Change an import rule: only the fields sent; a password not sent keeps the stored one. New folder, filters or period: it starts over.");
        imports.MapDelete("/{id:long}", async (long id, TaskApiService s, CancellationToken ct) =>
            {
                await s.ImportDeleteAsync(id, ct);
                return Results.NoContent();
            })
            .WithSummary("Delete an import rule.");
        imports.MapPost("/{id:long}/run", async (long id, TaskApiService s, CancellationToken ct) => Results.Json(await s.ImportRunAsync(id, ct), statusCode: StatusCodes.Status202Accepted))
            .Produces<TaskActionAnswer>(StatusCodes.Status202Accepted)
            .WithSummary("Queue a run now (202); 409 while it is queued or running. Its run appears in …/runs once it starts.");
        imports.MapPost("/{id:long}/reset", async (long id, TaskApiService s, CancellationToken ct) => await s.ImportResetAsync(id, ct))
            .Produces<TaskActionAnswer>()
            .WithSummary("Start over: forget the position and free the deleted documents of the rule for a new import; 409 while it runs.");
        MapProbes<ImportProbeInput>(imports, "/test", async (s, id, body, ct) => await s.ImportTestAsync(id, body, ct), typeof(TaskTestAnswer),
            "Test the connection of the rule (settings of the body on top of the saved ones; a folder has nothing to test).");
        MapProbes<ImportProbeInput>(imports, "/browse", async (s, id, body, ct) => await s.ImportBrowseAsync(id, body, ct), typeof(TaskBrowseAnswer),
            "List mail folders, shares or folders for the pickers (scope: mail-folders|smb-shares|smb-folders|local-folders; path).");
        MapProbes<ImportProbeInput>(imports, "/preview", async (s, id, body, ct) => await s.ImportPreviewAsync(id, body, ct), typeof(TaskPreviewAnswer),
            "Dry run: what the rule would pick up now among the newest window items (200, 500, 1000, 2000, 5000); nothing changes.");
        imports.MapGet("/{id:long}/runs", async (long id, TaskApiService s, CancellationToken ct, int limit = 8) => await s.ImportRunsAsync(id, limit, ct))
            .Produces<IReadOnlyList<TaskRunAnswer>>()
            .WithSummary("The latest runs of the rule, newest first (limit 1–100, default 8).");
        imports.MapGet("/{id:long}/documents", async (long id, TaskApiService s, CancellationToken ct, int limit = 10) => await s.ImportDocumentsAsync(id, limit, ct))
            .Produces<ImportedDocuments>()
            .WithSummary("What the rule brought in, newest first (limit 1–100, default 10), and how many in all.");

        // ---------------------------------------------------------------- import groups
        var groups = tasks.MapGroup("/import-groups");
        groups.MapGet("/", async (TaskApiService s, CancellationToken ct) => await s.GroupListAsync(ct))
            .Produces<IReadOnlyList<ImportGroupAnswer>>()
            .WithSummary("Import groups with their rules in running order, by name.");
        groups.MapPost("/", async (HttpRequest r, TaskApiService s, IStringLocalizer<SharedResource> l, CancellationToken ct) =>
            {
                var created = await s.GroupSaveAsync(0, await BodyAsync(r, l, optional: false, ct), ct);
                return Results.Created($"/api/{PaperApi.Version}/tasks/import-groups/{created.Id}", created);
            })
            .AddOpenApiOperationTransformer(JsonBody<ImportGroupInput>)
            .Produces<ImportGroupAnswer>(StatusCodes.Status201Created)
            .WithSummary("Create an import group.");
        groups.MapGet("/{id:long}", async (long id, TaskApiService s, CancellationToken ct) => await s.GroupGetAsync(id, ct))
            .Produces<ImportGroupAnswer>()
            .WithSummary("An import group.");
        groups.MapPatch("/{id:long}", async (long id, HttpRequest r, TaskApiService s, IStringLocalizer<SharedResource> l, CancellationToken ct)
                => await s.GroupSaveAsync(id, await BodyAsync(r, l, optional: false, ct), ct))
            .AddOpenApiOperationTransformer(JsonBody<ImportGroupInput>)
            .Produces<ImportGroupAnswer>()
            .WithSummary("Change an import group: only the fields sent; source null: each rule has its own source.");
        groups.MapDelete("/{id:long}", async (long id, TaskApiService s, CancellationToken ct) =>
            {
                await s.GroupDeleteAsync(id, ct);
                return Results.NoContent();
            })
            .WithSummary("Delete an import group; its rules stay as single rules.");
        groups.MapPost("/{id:long}/run", async (long id, TaskApiService s, CancellationToken ct) => Results.Json(await s.GroupRunAsync(id, ct), statusCode: StatusCodes.Status202Accepted))
            .Produces<TaskActionAnswer>(StatusCodes.Status202Accepted)
            .WithSummary("Queue a run of the whole group (202); 409 while it is queued or running.");
        groups.MapPost("/{id:long}/reset", async (long id, TaskApiService s, CancellationToken ct) => await s.GroupResetAsync(id, ct))
            .Produces<TaskActionAnswer>()
            .WithSummary("Start over with every rule of the group; 409 while the group or one of its rules runs.");
        MapProbes<ImportGroupProbeInput>(groups, "/test", async (s, id, body, ct) => await s.GroupTestAsync(id, body, ct), typeof(TaskTestAnswer),
            "Test the source of the group (settings of the body on top of the saved ones).");
        MapProbes<ImportGroupProbeInput>(groups, "/browse", async (s, id, body, ct) => await s.GroupBrowseAsync(id, body, ct), typeof(TaskBrowseAnswer),
            "List mail folders, shares or folders of the group's source (scope, path).");
        groups.MapPost("/{id:long}/rules", async (long id, HttpRequest r, TaskApiService s, IStringLocalizer<SharedResource> l, CancellationToken ct)
                => await s.GroupAddRuleAsync(id, await BodyAsync(r, l, optional: false, ct), ct))
            .AddOpenApiOperationTransformer(JsonBody<GroupRuleInput>)
            .Produces<ImportGroupAnswer>()
            .WithSummary("Take a single rule into the group, at the end of its order.");
        groups.MapDelete("/{id:long}/rules/{ruleId:long}", async (long id, long ruleId, TaskApiService s, CancellationToken ct) => await s.GroupRemoveRuleAsync(id, ruleId, ct))
            .Produces<ImportGroupAnswer>()
            .WithSummary("Put a rule of the group on its own again.");
        groups.MapPost("/{id:long}/rules/{ruleId:long}/move", async (long id, long ruleId, HttpRequest r, TaskApiService s, IStringLocalizer<SharedResource> l, CancellationToken ct)
                => await s.GroupMoveRuleAsync(id, ruleId, await BodyAsync(r, l, optional: false, ct), ct))
            .AddOpenApiOperationTransformer(JsonBody<GroupMoveInput>)
            .Produces<ImportGroupAnswer>()
            .WithSummary("Move a rule one place up or down in the order of the group.");
        groups.MapGet("/{id:long}/runs", async (long id, TaskApiService s, CancellationToken ct, int limit = 8) => await s.GroupRunsAsync(id, limit, ct))
            .Produces<IReadOnlyList<TaskRunAnswer>>()
            .WithSummary("The latest runs of the group (each rule records its own run as well).");
        groups.MapGet("/{id:long}/documents", async (long id, TaskApiService s, CancellationToken ct, int limit = 10) => await s.GroupDocumentsAsync(id, limit, ct))
            .Produces<ImportedDocuments>()
            .WithSummary("What the rules of the group brought in, newest first.");

        // ---------------------------------------------------------------- export tasks
        var exports = tasks.MapGroup("/exports");
        exports.MapGet("/", async (TaskApiService s, CancellationToken ct, string? q = null, string? type = null, bool? enabled = null)
                => await s.ExportListAsync(q, type, enabled, ct))
            .Produces<IReadOnlyList<ExportTaskItem>>()
            .WithSummary("Export tasks (q; type: backup|export; enabled), by name.");
        exports.MapPost("/", async (HttpRequest r, TaskApiService s, IStringLocalizer<SharedResource> l, CancellationToken ct) =>
            {
                var created = await s.ExportSaveAsync(0, await BodyAsync(r, l, optional: false, ct), ct);
                return Results.Created($"/api/{PaperApi.Version}/tasks/exports/{created.Id}", created);
            })
            .AddOpenApiOperationTransformer(JsonBody<ExportTaskInput>)
            .Produces<ExportTaskAnswer>(StatusCodes.Status201Created)
            .WithSummary("Create an export rule or a backup.");
        exports.MapGet("/{id:long}", async (long id, TaskApiService s, CancellationToken ct) => await s.ExportGetAsync(id, ct))
            .Produces<ExportTaskAnswer>()
            .WithSummary("An export task.");
        exports.MapPatch("/{id:long}", async (long id, HttpRequest r, TaskApiService s, IStringLocalizer<SharedResource> l, CancellationToken ct)
                => await s.ExportSaveAsync(id, await BodyAsync(r, l, optional: false, ct), ct))
            .AddOpenApiOperationTransformer(JsonBody<ExportTaskInput>)
            .Produces<ExportTaskAnswer>()
            .WithSummary("Change an export task: only the fields sent.");
        exports.MapDelete("/{id:long}", async (long id, TaskApiService s, CancellationToken ct) =>
            {
                await s.ExportDeleteAsync(id, ct);
                return Results.NoContent();
            })
            .WithSummary("Delete an export task.");
        exports.MapPost("/{id:long}/run", async (long id, TaskApiService s, CancellationToken ct) => Results.Json(await s.ExportRunAsync(id, ct), statusCode: StatusCodes.Status202Accepted))
            .Produces<TaskActionAnswer>(StatusCodes.Status202Accepted)
            .WithSummary("Queue a run now (202); 409 while it is queued or running.");
        exports.MapGet("/{id:long}/runs", async (long id, TaskApiService s, CancellationToken ct, int limit = 8) => await s.ExportRunsAsync(id, limit, ct))
            .Produces<IReadOnlyList<TaskRunAnswer>>()
            .WithSummary("The latest runs of the export task.");

        // ---------------------------------------------------------------- task history
        var runs = tasks.MapGroup("/runs");
        runs.MapGet("/", async (TaskApiService s, CancellationToken ct, string? kind = null, string? state = null, string? q = null, string? sort = null, int page = 1, int pageSize = 50)
                => await s.RunListAsync(kind, state, q, sort, page, pageSize, ct))
            .Produces<TaskRunPage>()
            .WithSummary("The task history (kind: import|importgroup|export|scan|align; state: running|success|failed|cancelled; q: name of the task; sort: started_desc|started_asc; page; pageSize 1–500, default 50).");
        runs.MapGet("/{id:long}", async (long id, TaskApiService s, CancellationToken ct) => await s.RunGetAsync(id, ct))
            .Produces<TaskRunAnswer>()
            .WithSummary("A run with its log.");
        runs.MapPost("/{id:long}/cancel", async (long id, TaskApiService s, CancellationToken ct) => Results.Json(await s.RunCancelAsync(id, ct), statusCode: StatusCodes.Status202Accepted))
            .Produces<TaskActionAnswer>(StatusCodes.Status202Accepted)
            .WithSummary("Stop a running run: it ends (cancelled) at its next checkpoint; 409 when it is not running.");
        runs.MapPost("/cancel", async (HttpRequest r, TaskApiService s, IStringLocalizer<SharedResource> l, CancellationToken ct)
                => Results.Json(s.CancelTask(await BodyAsync(r, l, optional: false, ct)), statusCode: StatusCodes.Status202Accepted))
            .AddOpenApiOperationTransformer(JsonBody<TaskCancelInput>)
            .Produces<TaskActionAnswer>(StatusCodes.Status202Accepted)
            .WithSummary("Stop what runs or waits in the queue for a task (kind, taskId): a queued run is dropped before it starts; 409 when nothing is there.");

        // ---------------------------------------------------------------- connections
        var connections = tasks.MapGroup("/connections");
        connections.MapGet("/", async (TaskApiService s, CancellationToken ct, string? q = null, string? kind = null) => await s.ConnectionListAsync(q, kind, ct))
            .Produces<IReadOnlyList<ConnectionAnswer>>()
            .WithSummary("Connections (q: name or account contains; kind: smb|imap|pop3|googledrive|onedrive), by name. Secrets never: hasPassword, hasClientSecret, isOAuthConnected.");
        connections.MapPost("/", async (HttpRequest r, TaskApiService s, IStringLocalizer<SharedResource> l, CancellationToken ct) =>
            {
                var created = await s.ConnectionSaveAsync(0, await BodyAsync(r, l, optional: false, ct), ct);
                return Results.Created($"/api/{PaperApi.Version}/tasks/connections/{created.Id}", created);
            })
            .AddOpenApiOperationTransformer(JsonBody<ConnectionInput>)
            .Produces<ConnectionAnswer>(StatusCodes.Status201Created)
            .WithSummary("Create a connection. An OAuth one is connected in the browser afterwards: connectUrl.");
        connections.MapGet("/{id:long}", async (long id, TaskApiService s, CancellationToken ct) => await s.ConnectionGetAsync(id, ct))
            .Produces<ConnectionAnswer>()
            .WithSummary("A connection.");
        connections.MapPatch("/{id:long}", async (long id, HttpRequest r, TaskApiService s, IStringLocalizer<SharedResource> l, CancellationToken ct)
                => await s.ConnectionSaveAsync(id, await BodyAsync(r, l, optional: false, ct), ct))
            .AddOpenApiOperationTransformer(JsonBody<ConnectionInput>)
            .Produces<ConnectionAnswer>()
            .WithSummary("Change a connection: only the fields sent; password and client secret not sent keep the stored ones. Another provider or client id drops the OAuth token.");
        connections.MapDelete("/{id:long}", async (long id, TaskApiService s, CancellationToken ct) =>
            {
                await s.ConnectionDeleteAsync(id, ct);
                return Results.NoContent();
            })
            .WithSummary("Delete a connection.");

        // ---------------------------------------------------------------- what the forms choose from
        tasks.MapGet("/storage-locations", async (TaskApiService s, CancellationToken ct) => await s.StorageLocationsAsync(ct))
            .Produces<IReadOnlyList<TaskStorageLocation>>()
            .WithSummary("The storage locations to choose as targets (kind: local|smb|cloud; busy: a search is queued or running).");
        tasks.MapPost("/storage-locations/{id:long}/scan", async (long id, TaskApiService s, CancellationToken ct) => Results.Json(await s.ScanAsync(id, ct), statusCode: StatusCodes.Status202Accepted))
            .Produces<TaskActionAnswer>(StatusCodes.Status202Accepted)
            .WithSummary("Search now: look for files in the storage location that MatPaper does not know yet (202); 409 while a search runs.");
        tasks.MapGet("/users", async (TaskApiService s, CancellationToken ct) => await s.UsersAsync(ct))
            .Produces<IReadOnlyList<NamedRef>>()
            .WithSummary("The active users, for the owner fields.");
    }

    /// <summary>A test, picker or dry run on unsaved settings (<c>…/test</c>) and on a saved task (<c>…/{id}/test</c>); a read key may call them.</summary>
    private static void MapProbes<TBody>(RouteGroupBuilder group, string path,
        Func<TaskApiService, long, JsonObject, CancellationToken, Task<object>> probe, Type answer, string summary)
    {
        group.MapPost(path, async (HttpRequest r, TaskApiService s, IStringLocalizer<SharedResource> l, CancellationToken ct)
                => await probe(s, 0, await BodyAsync(r, l, optional: true, ct), ct))
            .WithMetadata(new ReadsOnly())
            .AddOpenApiOperationTransformer(OptionalJsonBody<TBody>)
            .Produces(StatusCodes.Status200OK, answer)
            .WithSummary(summary);
        group.MapPost("/{id:long}" + path, async (long id, HttpRequest r, TaskApiService s, IStringLocalizer<SharedResource> l, CancellationToken ct)
                => await probe(s, id, await BodyAsync(r, l, optional: true, ct), ct))
            .WithMetadata(new ReadsOnly())
            .AddOpenApiOperationTransformer(OptionalJsonBody<TBody>)
            .Produces(StatusCodes.Status200OK, answer)
            .WithSummary(summary);
    }

    /// <summary>
    /// Only an administrator, and changes only with a key that may write; a body with wrong fields becomes <c>400 {"errors": {…}}</c>. An
    /// <see cref="ApiException"/> goes on to the refusals of <see cref="PaperApi"/>.
    /// </summary>
    private static async ValueTask<object?> Guard(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var user = http.RequestServices.GetRequiredService<CurrentUser>();
        var l = http.RequestServices.GetRequiredService<IStringLocalizer<SharedResource>>();
        if (!user.IsAdmin)
        {
            return Refusal(StatusCodes.Status403Forbidden, l["Only an administrator may manage imports, exports and connections."].Value);
        }

        if (!HttpMethods.IsGet(http.Request.Method) && http.GetEndpoint()?.Metadata.GetMetadata<ReadsOnly>() is null && !ApiKeyAuthentication.CanWrite(user))
        {
            return Refusal(StatusCodes.Status403Forbidden, l["This key may only read. Make a key that may write."].Value);
        }

        try
        {
            return await next(context);
        }
        catch (TaskApiInvalid ex)
        {
            return Results.Json(new { errors = ex.Errors }, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static IResult Refusal(int status, string message)
        => Results.Json(new { errors = new Dictionary<string, string> { [string.Empty] = message } }, statusCode: status);

    /// <summary>The JSON object of a request; an optional body may be missing (empty: nothing changes). A broken one is a 400 in the form of the API.</summary>
    private static async Task<JsonObject> BodyAsync(HttpRequest request, IStringLocalizer<SharedResource> l, bool optional, CancellationToken ct)
    {
        if (optional && (request.ContentLength == 0 || (request.ContentLength is null && string.IsNullOrEmpty(request.ContentType))))
        {
            return new JsonObject();
        }

        try
        {
            if (request.HasJsonContentType() && await JsonNode.ParseAsync(request.Body, cancellationToken: ct) is JsonObject body)
            {
                return body;
            }
        }
        catch (JsonException)
        {
        }

        throw new ApiException(StatusCodes.Status400BadRequest, string.Empty, l["Send the request as JSON (Content-Type: application/json)."].Value);
    }

    /// <summary>Describes the JSON body of an endpoint that reads it itself (as <c>PaperApi</c> does).</summary>
    private static async Task JsonBody<T>(OpenApiOperation operation, Microsoft.AspNetCore.OpenApi.OpenApiOperationTransformerContext context, CancellationToken ct)
        => operation.RequestBody = new OpenApiRequestBody
        {
            Required = true,
            Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = await context.GetOrCreateSchemaAsync(typeof(T), null, ct) } },
        };

    /// <summary>Describes a JSON body that may be left out.</summary>
    private static async Task OptionalJsonBody<T>(OpenApiOperation operation, Microsoft.AspNetCore.OpenApi.OpenApiOperationTransformerContext context, CancellationToken ct)
    {
        await JsonBody<T>(operation, context, ct);
        if (operation.RequestBody is OpenApiRequestBody body)
        {
            body.Required = false;
        }
    }
}
