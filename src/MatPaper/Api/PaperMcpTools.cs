using System.ComponentModel;
using ModelContextProtocol.Server;

namespace MatPaper.Api;

/// <summary>
/// The tools of the MCP server (<c>/mcp</c>, docs/MCP.md): an assistant finds documents, reads them, adds up invoices and, with a key that
/// may write, sets amounts and tags. Everything goes through <see cref="DocumentApiService"/>, so it sees exactly what the person of the key
/// sees. A refusal comes back as the tool's error text.
/// </summary>
[McpServerToolType]
public sealed class PaperMcpTools(DocumentApiService documents)
{
    private const int MaxText = 20000;

    [McpServerTool(Name = "search_documents", Title = "Search documents", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Finds documents in MatPaper. All filters are optional and combine. Names of correspondents, recipients, types, tags and "
        + "projects are matched exactly (case does not matter); call list_correspondents, list_recipients, list_document_types, list_tags first when unsure. "
        + "Returns id, title, date, correspondent, recipient, type, tags and invoice data (amounts, currency, invoice number; credit notes are negative).")]
    public async Task<DocumentPage> SearchDocuments(
        [Description("Full-text search over the text and the title (German stemming), e.g. 'Stromabrechnung 2025'.")] string? query = null,
        [Description("Correspondent names or ids: the other side (who wrote it or whom it was written to).")] string[]? correspondent = null,
        [Description("Recipient names or ids: for whom the document is (list_recipients).")] string[]? recipient = null,
        [Description("Document type names or ids, e.g. 'Rechnung', 'Angebot'.")] string[]? documentType = null,
        [Description("Tag names or ids.")] string[]? tag = null,
        [Description("'any' (default): one of the tags; 'all': every tag.")] string? tagMatch = null,
        [Description("Project names or ids.")] string[]? project = null,
        [Description("From this day (yyyy-MM-dd), by document date.")] DateOnly? dateFrom = null,
        [Description("Up to and including this day (yyyy-MM-dd).")] DateOnly? dateTo = null,
        [Description("'archive' (default: everything not ignored), 'pending' (still in the inbox), 'reviewed', 'ignored', 'any'.")] string? review = null,
        [Description("'with' (only documents with an amount), 'without', 'all' (default).")] string? amount = null,
        [Description("'added' (default, newest first), 'newest' / 'oldest' (by document date), 'title', 'amount', 'amount_desc'.")] string? sort = null,
        [Description("Page, from 1.")] int page = 1,
        [Description("Documents per page, 1 to 100 (default 20).")] int pageSize = 20,
        CancellationToken ct = default)
    {
        var filter = await documents.ResolveAsync(new ApiFilter
        {
            Q = query,
            Correspondent = correspondent ?? [],
            Recipient = recipient ?? [],
            Type = documentType ?? [],
            Tag = tag ?? [],
            TagMatch = tagMatch,
            Project = project ?? [],
            From = dateFrom,
            To = dateTo,
            Review = review,
            Amount = amount,
            Sort = sort,
        }, ct);
        return await documents.SearchAsync(filter, page, Math.Clamp(pageSize, 1, 100), ct);
    }

    [McpServerTool(Name = "get_document", Title = "Read a document", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("One document with all its metadata and invoice data; with includeText also its recognised text (up to 20,000 characters).")]
    public async Task<object> GetDocument(
        [Description("The id of the document.")] long id,
        [Description("Also return the recognised text.")] bool includeText = false,
        CancellationToken ct = default)
    {
        var item = await documents.GetAsync(id, ct);
        if (!includeText)
        {
            return item;
        }

        var text = await documents.GetTextAsync(id, ct);
        return new { document = item, text = text.Length > MaxText ? text[..MaxText] + " […]" : text, textLength = text.Length };
    }

    [McpServerTool(Name = "invoice_totals", Title = "Add up amounts", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Adds up the amounts of the documents of a filter, per currency: e.g. everything of one correspondent in 2025. Says how many documents "
        + "have no amount, so a total is never mistaken for complete. Net and tax are only given when every document with a gross amount has them.")]
    public async Task<TotalsAnswer> InvoiceTotals(
        [Description("Correspondent names or ids: the other side (who wrote it or whom it was written to).")] string[]? correspondent = null,
        [Description("Recipient names or ids: for whom the document is (list_recipients).")] string[]? recipient = null,
        [Description("Document type names or ids, e.g. 'Rechnung'.")] string[]? documentType = null,
        [Description("Tag names or ids.")] string[]? tag = null,
        [Description("'any' (default) or 'all'.")] string? tagMatch = null,
        [Description("Project names or ids.")] string[]? project = null,
        [Description("From this day (yyyy-MM-dd).")] DateOnly? dateFrom = null,
        [Description("Up to and including this day (yyyy-MM-dd).")] DateOnly? dateTo = null,
        [Description("Full-text search to narrow it further.")] string? query = null,
        [Description("'archive' (default), 'pending', 'reviewed', 'any'.")] string? review = null,
        CancellationToken ct = default)
    {
        var filter = await documents.ResolveAsync(new ApiFilter
        {
            Q = query,
            Correspondent = correspondent ?? [],
            Recipient = recipient ?? [],
            Type = documentType ?? [],
            Tag = tag ?? [],
            TagMatch = tagMatch,
            Project = project ?? [],
            From = dateFrom,
            To = dateTo,
            Review = review,
        }, ct);
        return await documents.TotalsAsync(filter, ct);
    }

    [McpServerTool(Name = "list_correspondents", Title = "Correspondents", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("All correspondents with their ids: the other side of the documents (suppliers, authorities, customers). For whom a document is says list_recipients.")]
    public Task<List<NamedRef>> ListCorrespondents(CancellationToken ct = default) => documents.CorrespondentsAsync(ct);

    [McpServerTool(Name = "list_recipients", Title = "Recipients", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("The recipients with their ids: the companies and persons of this archive, for whom the documents are.")]
    public Task<List<NamedRef>> ListRecipients(CancellationToken ct = default) => documents.RecipientsAsync(ct);

    [McpServerTool(Name = "list_document_types", Title = "Document types", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("All document types (Rechnung, Angebot, Vertrag ...) with their ids.")]
    public Task<List<NamedRef>> ListDocumentTypes(CancellationToken ct = default) => documents.DocumentTypesAsync(ct);

    [McpServerTool(Name = "list_tags", Title = "Tags", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("All tags with their ids.")]
    public Task<List<TagRef>> ListTags(CancellationToken ct = default) => documents.TagsAsync(ct);

    [McpServerTool(Name = "list_projects", Title = "Projects", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("The projects the person may see, with their ids.")]
    public Task<List<NamedRef>> ListProjects(CancellationToken ct = default) => documents.ProjectsAsync(ct);

    [McpServerTool(Name = "set_invoice_amounts", Title = "Set amounts", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Sets the amounts of a document that has no e-invoice data (needs a key that may write). Give gross, or two of gross, net and tax "
        + "(the third is worked out). Credit notes are negative. Only what is given changes.")]
    public Task<DocumentItem> SetInvoiceAmounts(
        [Description("The id of the document.")] long id,
        [Description("Gross amount (total), e.g. 119.00.")] decimal? gross = null,
        [Description("Net amount.")] decimal? net = null,
        [Description("Tax (VAT) amount.")] decimal? tax = null,
        [Description("Three-letter currency, default EUR.")] string? currency = null,
        [Description("Due date, yyyy-MM-dd.")] DateOnly? dueDate = null,
        [Description("The invoice number.")] string? invoiceNumber = null,
        CancellationToken ct = default)
        => documents.ChangeAsync(id, new DocumentChange
        {
            Gross = gross,
            Net = net,
            Tax = tax,
            Currency = currency,
            DueDate = dueDate,
            InvoiceNumber = invoiceNumber,
        }, ct);

    [McpServerTool(Name = "tag_document", Title = "Add or remove tags", Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Adds and removes tags of a document (needs a key that may write). Tags are named by name or id and must exist (list_tags).")]
    public Task<DocumentItem> TagDocument(
        [Description("The id of the document.")] long id,
        [Description("Tags to add.")] string[]? add = null,
        [Description("Tags to remove.")] string[]? remove = null,
        CancellationToken ct = default)
        => documents.ChangeAsync(id, new DocumentChange { AddTags = add ?? [], RemoveTags = remove ?? [] }, ct);
}
