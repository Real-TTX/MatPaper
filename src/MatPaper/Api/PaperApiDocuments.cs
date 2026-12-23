using System.Text.Json;
using Microsoft.Extensions.Localization;

namespace MatPaper.Api;

/// <summary>
/// The endpoints a full client (ThixPaper) needs besides reading and filing (docs/API.md): what left a list, the inbox's actions, the bin, the upload with its
/// filing, the public links, the blocklist, the archive numbers and the names with all their fields. They stay thin: the rules are those of the pages, in
/// <see cref="DocumentApiService"/>, <see cref="NameApiService"/> and the services behind them.
/// </summary>
public static class PaperApiDocuments
{
    public static void MapDocumentApi(this RouteGroupBuilder api)
    {
        api.MapGet("/documents/removed", async ([AsParameters] FilterQuery query, DocumentApiService documents, CancellationToken ct, DateTime? since) =>
                await documents.RemovedAsync(await documents.ResolveAsync(query.ToFilter() with { ChangedSince = null }, ct), since, ct))
            .WithSummary("The ids that left the view of a filter (the same parameters as GET /documents) since a moment: into the bin, out of the inbox, access lost …; send until as the next since.");

        api.MapPost("/documents", async (HttpRequest request, DocumentApiService documents, CancellationToken ct) =>
            {
                documents.RequireWrite();
                if (!request.HasFormContentType)
                {
                    throw new ApiException(400, "file", "Send the file as multipart/form-data in the field \"file\".");
                }

                var form = await request.ReadFormAsync(ct);
                var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault()
                    ?? throw new ApiException(400, "file", "Send the file as multipart/form-data in the field \"file\".");
                var (answer, created) = await documents.UploadAsync(form, file, ct);
                return Results.Json(answer, statusCode: created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
            })
            .DisableAntiforgery()
            .AddOpenApiOperationTransformer(UploadBody)
            .Produces<UploadAnswer>(StatusCodes.Status201Created)
            .Produces<UploadAnswer>()
            .WithSummary("Add a document (multipart: file; optional title, correspondent, recipient, type, tag, project by id or name, storageLocation, isCommon, createNames). It lands in the inbox.");

        api.MapPost("/documents/{id:long}/analyze", async (long id, HttpRequest request, DocumentApiService documents, CancellationToken ct) =>
                await documents.AnalyzeAsync(id, (await OptionalBodyAsync<AnalyzeInput>(request, ct))?.Overwrite ?? false, ct))
            .AddOpenApiOperationTransformer(OptionalJsonBody<AnalyzeInput>)
            .Produces<DocumentItem>()
            .WithSummary("Analyse a document again, as \"Reanalyze\" of the document page (overwrite: also fields that are set); the answer is the document.");

        api.MapPost("/documents/{id:long}/process", async (long id, DocumentApiService documents, CancellationToken ct) => await documents.ProcessAsync(id, ct))
            .WithSummary("Start the text recognition of a found file nobody started yet (processing: deferred), as the inbox's \"Analyze\"; the answer is the document.");

        api.MapGet("/documents/{id:long}/suggestions", async (long id, DocumentApiService documents, CancellationToken ct) => await documents.SuggestionsAsync(id, ct))
            .WithSummary("What the text suggests: names of new correspondents, the existing correspondent it names, the archive number on a label, for whom the document is and what its fields were recognised by (nothing is saved).");

        api.MapPost("/documents/{id:long}/restore", async (long id, DocumentApiService documents, CancellationToken ct) => await documents.RestoreAsync(id, ct))
            .WithSummary("Take a document out of the bin (its owner or an administrator); an archive number another document holds now is dropped. The answer is the document.");

        api.MapGet("/documents/{id:long}/share-links", async (long id, DocumentApiService documents, CancellationToken ct) => await documents.ShareLinksAsync(id, ct))
            .WithSummary("The public links of a document (its owner or an administrator).");

        api.MapPost("/documents/{id:long}/share-links", async (long id, HttpRequest request, DocumentApiService documents, CancellationToken ct) =>
                Results.Json(await documents.CreateShareLinkAsync(id, await OptionalBodyAsync<ShareLinkInput>(request, ct), ct), statusCode: StatusCodes.Status201Created))
            .AddOpenApiOperationTransformer(OptionalJsonBody<ShareLinkInput>)
            .Produces<ShareLinkItem>(StatusCodes.Status201Created)
            .WithSummary("A new public link of a document (its owner or an administrator): anybody with the url sees it without signing in, until expires (none: for good).");

        api.MapDelete("/share-links/{id:long}", async (long id, DocumentApiService documents, CancellationToken ct) =>
            {
                await documents.RevokeShareLinkAsync(id, ct);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithSummary("Revoke a public link (the owner of its document or an administrator).");

        api.MapGet("/storage-locations", async (DocumentApiService documents, CancellationToken ct) => await documents.StorageLocationsAsync(ct))
            .WithSummary("The storage locations a document can be filed into, the default first.");

        api.MapGet("/blocklist", async (DocumentApiService documents, CancellationToken ct) => await documents.BlocklistAsync(ct))
            .WithSummary("The blocklist: content an import or a storage search skips (administrators).");

        api.MapDelete("/blocklist/{id:long}", async (long id, DocumentApiService documents, CancellationToken ct) =>
            {
                await documents.ReleaseAsync(id, ct);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithSummary("Take an entry off the blocklist (administrators).");

        api.MapGet("/archive-numbers/next", async (DocumentApiService documents, CancellationToken ct, string? prefix = null) =>
                await documents.NextArchiveNumberAsync(prefix, ct))
            .WithSummary("The next free archive number of a number range (prefix: its letters; without: the default range); 409 while archive numbers are off.");

        MapNames(api);
    }

    /// <summary>Correspondents, recipients, tags, document types and projects: listed with every field, made (201), changed and deleted (204).</summary>
    private static void MapNames(RouteGroupBuilder api)
    {
        api.MapGet("/correspondents", async (NameApiService names, CancellationToken ct) => await names.CorrespondentsAsync(null, ct))
            .WithSummary("The correspondents with all their fields and how many documents of the archive the person sees carry each.");
        api.MapPost("/correspondents", async (CorrespondentChange change, NameApiService names, CancellationToken ct) =>
                Results.Json(await names.SaveCorrespondentAsync(null, change, ct), statusCode: StatusCodes.Status201Created))
            .Produces<CorrespondentItem>(StatusCodes.Status201Created)
            .WithSummary("Make a correspondent (a key that may write; the name is unique).");
        api.MapPatch("/correspondents/{id:long}", async (long id, CorrespondentChange change, NameApiService names, CancellationToken ct) =>
                await names.SaveCorrespondentAsync(id, change, ct))
            .WithSummary("Change a correspondent: what is sent changes, \"\" removes an optional field; the documents keep it.");
        api.MapDelete("/correspondents/{id:long}", async (long id, NameApiService names, CancellationToken ct) =>
            {
                await names.DeleteCorrespondentAsync(id, ct);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithSummary("Delete a correspondent.");

        api.MapGet("/recipients", async (NameApiService names, CancellationToken ct) => await names.RecipientsAsync(null, ct))
            .WithSummary("The recipients (for whom documents are) and how many documents of the archive the person sees are for each; an administrator also gets what they are recognised by and their presets.");
        api.MapPost("/recipients", async (RecipientChange change, NameApiService names, CancellationToken ct) =>
                Results.Json(await names.SaveRecipientAsync(null, change, ct), statusCode: StatusCodes.Status201Created))
            .Produces<RecipientItem>(StatusCodes.Status201Created)
            .WithSummary("Make a recipient (administrators, a key that may write; the name is unique, and so is every VAT ID, tax number, IBAN and mail address).");
        api.MapPatch("/recipients/{id:long}", async (long id, RecipientChange change, NameApiService names, CancellationToken ct) =>
                await names.SaveRecipientAsync(id, change, ct))
            .WithSummary("Change a recipient (administrators): what is sent changes, a list replaces the one before; the documents keep it.");
        api.MapDelete("/recipients/{id:long}", async (long id, NameApiService names, CancellationToken ct) =>
            {
                await names.DeleteRecipientAsync(id, ct);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithSummary("Delete a recipient (administrators).");

        api.MapGet("/tags", async (NameApiService names, CancellationToken ct) => await names.TagsAsync(null, ct))
            .WithSummary("The tags with their colour and how many documents of the archive the person sees carry each.");
        api.MapPost("/tags", async (TagChange change, NameApiService names, CancellationToken ct) =>
                Results.Json(await names.SaveTagAsync(null, change, ct), statusCode: StatusCodes.Status201Created))
            .Produces<TagItem>(StatusCodes.Status201Created)
            .WithSummary("Make a tag (a key that may write; the name is unique).");
        api.MapPatch("/tags/{id:long}", async (long id, TagChange change, NameApiService names, CancellationToken ct) => await names.SaveTagAsync(id, change, ct))
            .WithSummary("Rename a tag or change its colour; the documents keep it.");
        api.MapDelete("/tags/{id:long}", async (long id, NameApiService names, CancellationToken ct) =>
            {
                await names.DeleteTagAsync(id, ct);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithSummary("Delete a tag.");

        api.MapGet("/document-types", async (NameApiService names, CancellationToken ct) => await names.DocumentTypesAsync(null, ct))
            .WithSummary("The document types with their match pattern and how many documents of the archive the person sees carry each.");
        api.MapPost("/document-types", async (DocumentTypeChange change, NameApiService names, CancellationToken ct) =>
                Results.Json(await names.SaveDocumentTypeAsync(null, change, ct), statusCode: StatusCodes.Status201Created))
            .Produces<DocumentTypeItem>(StatusCodes.Status201Created)
            .WithSummary("Make a document type (administrators, a key that may write).");
        api.MapPatch("/document-types/{id:long}", async (long id, DocumentTypeChange change, NameApiService names, CancellationToken ct) =>
                await names.SaveDocumentTypeAsync(id, change, ct))
            .WithSummary("Change a document type (administrators); the documents keep it.");
        api.MapDelete("/document-types/{id:long}", async (long id, NameApiService names, CancellationToken ct) =>
            {
                await names.DeleteDocumentTypeAsync(id, ct);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithSummary("Delete a document type (administrators).");

        api.MapGet("/projects", async (NameApiService names, CancellationToken ct) => await names.ProjectsAsync(null, ct))
            .WithSummary("The projects the person sees (own, common, shared), with owner, whether the person may change them, and their documents.");
        api.MapPost("/projects", async (ProjectChange change, NameApiService names, CancellationToken ct) =>
                Results.Json(await names.SaveProjectAsync(null, change, ct), statusCode: StatusCodes.Status201Created))
            .Produces<ProjectItem>(StatusCodes.Status201Created)
            .WithSummary("Make a project of the person (a key that may write; the name is unique per owner).");
        api.MapPatch("/projects/{id:long}", async (long id, ProjectChange change, NameApiService names, CancellationToken ct) =>
                await names.SaveProjectAsync(id, change, ct))
            .WithSummary("Rename a project, change its colour or move it into the common area (its owner or an administrator); the documents keep it.");
        api.MapDelete("/projects/{id:long}", async (long id, NameApiService names, CancellationToken ct) =>
            {
                await names.DeleteProjectAsync(id, ct);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithSummary("Delete a project (its owner or an administrator).");
    }

    /// <summary>A JSON body that may be left out (null then); a broken one is a 400 in the form of the API.</summary>
    private static async Task<T?> OptionalBodyAsync<T>(HttpRequest request, CancellationToken ct)
        where T : class
    {
        if (request.ContentLength is 0 || (request.ContentLength is null && !request.HasJsonContentType()))
        {
            return null;
        }

        try
        {
            if (request.HasJsonContentType())
            {
                return await request.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, ct);
            }
        }
        catch (JsonException)
        {
        }

        var l = request.HttpContext.RequestServices.GetRequiredService<IStringLocalizer<SharedResource>>();
        throw new ApiException(StatusCodes.Status400BadRequest, string.Empty, l["Send the request as JSON (Content-Type: application/json)."].Value);
    }

    /// <summary>Describes the form of an upload (read by hand, so the description has to say what it takes).</summary>
    private static Task UploadBody(Microsoft.OpenApi.OpenApiOperation operation, Microsoft.AspNetCore.OpenApi.OpenApiOperationTransformerContext context, CancellationToken ct)
    {
        static Microsoft.OpenApi.OpenApiSchema Text(string description) => new() { Type = Microsoft.OpenApi.JsonSchemaType.String, Description = description };
        operation.RequestBody = new Microsoft.OpenApi.OpenApiRequestBody
        {
            Required = true,
            Content = new Dictionary<string, Microsoft.OpenApi.OpenApiMediaType>
            {
                ["multipart/form-data"] = new()
                {
                    Schema = new Microsoft.OpenApi.OpenApiSchema
                    {
                        Type = Microsoft.OpenApi.JsonSchemaType.Object,
                        Required = new HashSet<string> { "file" },
                        Properties = new Dictionary<string, Microsoft.OpenApi.IOpenApiSchema>
                        {
                            ["file"] = new Microsoft.OpenApi.OpenApiSchema { Type = Microsoft.OpenApi.JsonSchemaType.String, Format = "binary", Description = "A PDF, an image, an XRechnung XML or a ZIP of them." },
                            ["title"] = Text("The title of a single new document."),
                            ["correspondent"] = Text("By name or id."),
                            ["recipient"] = Text("For whom the document is, by name or id (never made)."),
                            ["type"] = Text("The document type by name or id."),
                            ["tag"] = new Microsoft.OpenApi.OpenApiSchema
                            {
                                Type = Microsoft.OpenApi.JsonSchemaType.Array, Items = Text("A tag by name or id."), Description = "Repeat the field for several tags.",
                            },
                            ["project"] = Text("By name or id (one the person may see; never made)."),
                            ["storageLocation"] = Text("The id of the storage location the document is meant for (it is filed there when it is confirmed)."),
                            ["isCommon"] = Text("true: into the common area."),
                            ["createNames"] = Text("true: correspondents, tags and (administrators) types that do not exist are made."),
                        },
                    },
                },
            },
        };
        return Task.CompletedTask;
    }

    /// <summary>Describes the JSON body that <see cref="OptionalBodyAsync{T}"/> reads (it may be left out).</summary>
    private static async Task OptionalJsonBody<T>(Microsoft.OpenApi.OpenApiOperation operation, Microsoft.AspNetCore.OpenApi.OpenApiOperationTransformerContext context, CancellationToken ct)
    {
        await PaperApi.JsonBody<T>(operation, context, ct);
        if (operation.RequestBody is Microsoft.OpenApi.OpenApiRequestBody body)
        {
            body.Required = false;
        }
    }
}
