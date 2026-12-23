# MatPaper as an MCP server (`/mcp`)

An AI assistant (Claude Code, Claude Desktop, any client of the Model Context Protocol) works with the archive in words: "What did
the Stadtwerke charge us in 2025?", "Which invoices tagged Finanzamt have no amount yet?", "Tag the three invoices of the
plumber with Finanzamt". MatPaper answers at **`/mcp`** (Streamable HTTP, stateless) with the same personal keys as the [API](API.md):
the assistant sees exactly what the person of the key sees, and changes nothing without a key that **may write**.

## Connecting

Make a key under **Account → API** (read only is enough to ask questions). Then, in Claude Code:

```bash
claude mcp add --transport http matpaper https://paper.example.com/mcp --header "Authorization: Bearer mp_…"
```

Any other client: the server address `https://paper.example.com/mcp`, transport *Streamable HTTP*, the header
`Authorization: Bearer mp_…`. Inside a local network use the address the client can reach (`http://nas:4994/mcp`).

## Tools

| Tool | What it does | Writes |
|---|---|---|
| `search_documents` | finds documents: full text, correspondent, recipient, type, tags (any / all), project, date range, review state, with or without amount, sorted, paged | no |
| `get_document` | one document with all metadata and invoice data; with `includeText` its recognised text (up to 20,000 characters) | no |
| `invoice_totals` | adds up the amounts of a filter per currency and says how many documents have no amount | no |
| `list_correspondents` | the other side of the documents: suppliers, authorities, customers | no |
| `list_recipients` | for whom the documents are: the companies and persons of this archive | no |
| `list_document_types`, `list_tags`, `list_projects` | the names for the other filters | no |
| `set_invoice_amounts` | sets gross (and net, tax, currency, due date, invoice number) of a document without e-invoice data; two of gross, net and tax give the third | yes |
| `tag_document` | adds and removes tags (they must exist) | yes |

The tools take names as in the document list ("Stadtwerke", "Firma A GmbH", "Rechnung", "Finanzamt"); an unknown name comes back as an error that
names it, so the assistant can look the right one up instead of reporting "nothing found". Credit notes are negative. A refusal (a read
key that tries to write, an e-invoice whose amounts are fixed, someone else's document) comes back as the tool's error text.

## What it is not

- It does not move, rename or delete documents and does not change title, date, correspondent, recipient or type: those decide where the file
  lies, which stays the job of the document page.
- It uses no session state: every request stands alone (several MatPaper containers behind one address work).
- The key is the boundary. Give an assistant a read key unless it should change amounts and tags.
