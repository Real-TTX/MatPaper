# The MatPaper API (`/api/v1`)

Programs (MatBill, a script, a spreadsheet, an AI assistant through [MCP](MCP.md)) read documents with their invoice data, add
amounts up, export them and add new ones. Every call acts as **one person**: a key belongs to a user and sees exactly what that user sees
in the browser (own documents, the common area, what is shared with them; administrators see everything), with the same filters as the
document list.

> Not the platform's `/api` (README, "Platform API"): that one describes the app to a shell, uses `MAT_API_KEY` and knows no person.
> `/api/v1` does not take `MAT_API_KEY`, and `/api` does not take personal keys.

The machine-readable description is served without a key at **`/api/v1/openapi.json`** (OpenAPI 3.1).

## Keys

**Account → API** makes a key: a name ("MatBill") and whether it **may write**. The key (`mp_` and 43 characters) is shown once;
MatPaper keeps only its SHA-256, so a lost key is replaced, not shown again. The list shows when each key was last used; *Revoke*
ends it at once. A key of a deactivated user stops working. Up to 20 active keys per person. An app such as ThixPaper does not need a
pasted key: it signs its device in through the browser (below) and gets a key of its own.

```http
GET /api/v1/me
Authorization: Bearer mp_…
```

```json
{ "id": 2, "username": "alice", "displayName": "Alice", "role": "User", "canWrite": false, "keyName": "MatBill",
  "features": ["filing", "delete", "thumbnail"] }
```

`features` says what this MatPaper can do through the API, so a program (ThixPaper) knows before it asks: `filing` – PATCH of title, date,
correspondent, type, project, archive number and review; `delete` – DELETE of a document; `thumbnail` – the picture of the first page.

- Only the header `Authorization: Bearer mp_…` counts. The cookie of a signed-in browser does **not** open the API (its endpoints take
  no anti-forgery token, so a page elsewhere must not be able to call them in someone's name).
- Refusals are JSON in the form of the platform: `{"errors": {"<field>": "<message>"}}` with `400` (a wrong value, an unknown
  name), `401` (no key, a wrong or revoked one), `403` (a read key tried to write; the person may read the document but not change it),
  `404` (no such document, or one the person may not see: the API does not tell the two apart), `409` (the amounts of an e-invoice),
  `502` (the storage location of a file cannot be reached).

## Signing in a device

A desktop app (ThixPaper) gets its key without a password or a pasted key, in the way of RFC 8628. The two calls take no key.

1. The app calls `POST /api/v1/device/start` and shows the `userCode`; it opens `verificationUrl` in the browser.

   ```http
   POST /api/v1/device/start
   Content-Type: application/json

   { "client": "thixpaper", "deviceName": "ANNA-PC" }
   ```

   ```json
   { "deviceCode": "Qm9…43 characters", "userCode": "WXYZ-1234",
     "verificationUrl": "https://matpaper.example.com/Account/Apps/Link?code=WXYZ-1234", "interval": 5, "expiresIn": 600 }
   ```

   `client` is cut to 40 characters, `deviceName` to 120 (control characters removed); empty, they are `app` and "unknown device".
   `deviceCode` (32 random bytes, base64url) is the app's secret. `verificationUrl` is at the public address of MatPaper (`MAT_PUBLIC_URL`,
   `MATPAPER_PUBLIC_URL` or System → Settings, as for the OAuth redirect; without one, the address of the request). The call is rate limited
   (20 a minute per caller address, then `429`).
2. The person signs in as always (also through MatIdentity; the address with the code comes back after it), sees the code and the name of the
   device and chooses **Erlauben** or **Ablehnen**. Without a code, or with an unknown or expired one, the page asks for the code (case and the dash
   do not matter). The decision leads to **Account → Verbundene Apps**.
3. The app polls every `interval` seconds:

   ```http
   POST /api/v1/device/poll
   Content-Type: application/json

   { "deviceCode": "Qm9…" }
   ```

   - **428** `{"errors": {"": "…"}}` while the person has not decided;
   - **200** `{ "token": "mp_…", "accountName": "Anna Beispiel" }` exactly once after *Erlauben*;
   - **400** `{"errors": {"": "…"}}` when it was denied, has expired (10 minutes), is unknown or the token was fetched already.

The token **is** a personal key of the API (`mp_…`) that may write, named "ThixPaper · ANNA-PC" (`keyName` of `/me`): everything above works
with it unchanged, and the person's own rights limit it as for every key. Only the SHA-256 of the device code and of the key are kept.
**Account → Verbundene Apps** (`/Account/Apps`) lists the connected devices (app, device, connected since, last used) and disconnects them at once
(the key is revoked); they do not appear under Account → API and do not count against its 20 keys (up to 20 connected apps of their own). Signing
in again with the same app on the same device replaces its earlier key.

## Documents

```http
GET /api/v1/documents?tag=Finanzamt&type=Rechnung&from=2025-01-01&to=2025-12-31&pageSize=200
```

```json
{
  "items": [
    {
      "id": 412,
      "title": "Stromabrechnung 2025",
      "date": "2025-03-14",
      "added": "2025-03-16T08:12:44Z",
      "modified": "2025-03-17T19:02:10Z",
      "correspondent": { "id": 7, "name": "Stadtwerke" },
      "documentType": { "id": 1, "name": "Rechnung" },
      "project": null,
      "tags": [ { "id": 3, "name": "Finanzamt", "color": "#c0392b" } ],
      "review": "reviewed",
      "archiveSerialNumber": 117,
      "fileName": "stadtwerke-2025.pdf",
      "contentType": "application/pdf",
      "fileSize": 182231,
      "pageCount": 2,
      "contentHash": "9f2c…",
      "invoice": {
        "number": "2025-0815", "net": 100.00, "tax": 19.00, "gross": 119.00, "currency": "EUR", "dueDate": "2025-03-28",
        "fromEInvoice": true, "hasXml": false, "sellerVatId": "DE123456789", "sellerIban": "DE02…", "buyerName": null, "buyerReference": null
      }
    }
  ],
  "total": 37, "page": 1, "pageSize": 200
}
```

### The filter

The same for `GET /documents`, `/documents/totals` and `/documents/export`; all parameters are optional and combine.

| Parameter | Meaning |
|---|---|
| `q` | full-text search over text and title (German stemming); a number is also looked up as an archive number |
| `correspondent` | by **name or id** (exact, case does not matter; a name wins, so a tag "2026" is the tag of that name); repeat it for several (commas separate too, unless the whole value is a name such as "Müller, Hans"); `none` = without one |
| `type` | document type by id or name (`Rechnung`, `Angebot`) |
| `tag` | tag by id or name; with `tagMatch=all` every tag must be there, else (`any`) one is enough |
| `project` | project by id or name (only the projects the person may see) |
| `from`, `to` | days (`yyyy-MM-dd`, both included), by document date, else by the day the document was added |
| `review` | `archive` (default: confirmed and still in the inbox, not ignored), `pending` (in the inbox), `reviewed` (confirmed), `ignored`, `any` |
| `amount` | `with`, `without`, `all` (default) |
| `scope` | `all` (default), `mine`, `shared` (shared with me by others), `common` |
| `changedSince` | only documents added or changed after this moment (ISO 8601) |
| `sort` | `added` (default, newest first), `newest` / `oldest` (by document date), `title`, `amount`, `amount_desc` |
| `page`, `pageSize` | from 1; `pageSize` 1–500, default 50 (lists only) |

An unknown name is a `400` that names it (`{"errors": {"tag": "There is no tag \"Steuerberater\"."}}`): a typo never turns into
"no documents".

### Amounts

`invoice` is there when a document has an amount, an invoice number or e-invoice data. The amounts come from:

1. **e-invoice data** (XRechnung, ZUGFeRD, Factur-X: `fromEInvoice: true`): the supplier's own; they cannot be changed;
2. **the recognised text** of an invoice, quote or receipt without such data (the line with "Gesamtbetrag", "Rechnungsbetrag",
   "zu zahlen", "Total" …; net and tax only when they add up to the total), a suggestion the person confirms in the inbox;
3. **a person** on the document page (*Amount*) or through `PATCH` below.

**Credit notes are negative**, so a sum over invoices and credit notes is right. Money is a JSON number with two decimals; the
currency is a three-letter code (`EUR`).

### Other endpoints

| Endpoint | What |
|---|---|
| `GET /documents/{id}` | one document (as in the list) |
| `GET /documents/{id}/text` | its recognised text (`text/plain`) |
| `GET /documents/{id}/file` | its file as it was added (range requests work) |
| `GET /documents/{id}/xml` | the original XML of an imported XRechnung (`hasXml: true`) |
| `GET /documents/{id}/thumbnail` | the picture of its first page (WebP); `404` while there is none |
| `GET /documents/totals?…` | the sums of a filter, see below |
| `GET /documents/export?…&format=zip` | the documents of a filter as a ZIP: the files (named `2025-03-14 Stadtwerke - Stromabrechnung.pdf`), the e-invoice XMLs and `Overview.csv`; at most 2000 documents |
| `GET /documents/export?…&format=csv` | the table alone |
| `PATCH /documents/{id}` | change title, date, correspondent, type, project, archive number, review, amounts, invoice number, due date, tags (a key that may write) |
| `DELETE /documents/{id}` | delete it as the browser does (its owner or an administrator, a key that may write); `204` |
| `POST /documents` | add a document (a key that may write) |
| `GET /correspondents`, `/document-types`, `/tags`, `/projects` | the names and ids for the filters |

### Sums

```http
GET /api/v1/documents/totals?correspondent=Stadtwerke&from=2025-01-01&to=2025-12-31
```

```json
{
  "count": 14, "withAmount": 13, "withoutAmount": 1,
  "currencies": [ { "currency": "EUR", "count": 13, "gross": 1424.50, "net": 1197.06, "tax": 227.44 } ]
}
```

One row per currency. `net` and `tax` are `null` unless every document with a gross amount has them too (else net + tax would not be the
gross). `withoutAmount` says what the sum leaves out: a total is never mistaken for complete. The document list shows the same above
the list, with a link to the documents without an amount.

### Changing a document

```http
PATCH /api/v1/documents/412
Content-Type: application/json

{ "gross": 119.00, "net": 100.00, "currency": "EUR", "dueDate": "2025-03-28", "invoiceNumber": "2025-0815",
  "addTags": ["Finanzamt"], "removeTags": ["Privat"] }
```

Only what is sent changes. Two of `gross`, `net` and `tax` give the third; three that do not add up (a cent either way) are a `400`.
`clearAmounts: true` removes amounts, currency and due date. Tags are named by id or name and must exist. The amounts of an e-invoice
are a `409`. The person needs the right to edit the document (owner, common area, shared to edit, administrator); the answer is the
document as it is now.

The filing of a document changes the same way (`features` has `filing`):

```http
PATCH /api/v1/documents/412
Content-Type: application/json

{ "title": "Stromabrechnung 2025", "date": "2025-03-14", "correspondent": "Stadtwerke", "type": "Rechnung", "project": null,
  "archiveSerialNumber": 117, "review": "reviewed", "createNames": true }
```

| Field | Meaning |
|---|---|
| `title` | not empty |
| `date` | `yyyy-MM-dd`; `null` or `""` removes it (the day it was added counts then) |
| `correspondent`, `type` | by name or id; `null` or `""` removes it; an unknown name is a `400` unless `createNames: true` makes it (tags of `addTags` too) |
| `project` | by name or id, one the person may see; never made; `null` removes it |
| `archiveSerialNumber` | a whole number from 1, `null` removes it; a number another document has is a `409` |
| `review` | `reviewed` takes the document out of the inbox and files it (the browser's "Confirm"; `409` while its text is still being read), `pending` puts it back |

A field that is not sent stays as it is (`null` is a value here). When title, date, correspondent, type or archive number change, a filed file
moves where the template of its storage location now puts it – exactly as a change in the browser does; a file MatPaper found where it lay keeps
its place.

### Adding a document

```bash
curl -H "Authorization: Bearer mp_…" -F file=@rechnung.pdf -F tag=Finanzamt -F correspondent=Stadtwerke \
     https://paper.example.com/api/v1/documents
```

`multipart/form-data` with `file` (PDF, image, XRechnung XML, or a ZIP of them) and optionally `correspondent`, `type`, `tag`
(repeatable), `project` by id or name. The document lands in the person's **inbox**, exactly like an upload in the browser (text
recognition, analysis, separator sheets). `201` with one entry per document that came of the file:
`{"documents": [{"name": "rechnung.pdf", "status": "created", "id": 913}], "failed": []}`; `duplicate` names the document that is already
there.

## Keeping a copy in step (a sync recipe)

A program that keeps its own copy of some documents, as MatBill keeps the expenses tagged *Finanzamt*:

1. Ask for **all** documents of its filter, page by page (`pageSize=500`), and note `id` and `modified` of each.
2. A **new id**: take it over (`GET /documents/{id}/file` for the receipt, the `invoice` facts for the amounts). Keep the id
   as the reference, so a second run adds nothing twice.
3. A **known id with a newer `modified`**: something changed (amounts, tags, title). Take it over as far as the copy is still open.
4. A **known id that is missing** from the answer: the document no longer matches (the tag was removed, it was ignored, deleted or
   is no longer shared). Do not delete the copy blindly: what was booked stays booked. Mark it for a person to look at.

`changedSince` saves work for programs that do not need step 4; a full pass is what notices removals, and with a few hundred documents it
is a handful of requests.
