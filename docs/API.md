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
{ "id": 2, "username": "alice", "displayName": "Alice", "role": "User", "isAdmin": false, "canWrite": false, "keyName": "MatBill",
  "features": ["filing", "delete", "thumbnail", "inbox", "block", "trash", "names", "share", "upload-filing", "web-view"],
  "archiveNumbers": { "enabled": true, "format": "ASN 00000", "prefix": "ASN", "digits": 5 } }
```

`isAdmin` is true for an administrator (role `Admin`): the blocklist and the document types are theirs. `archiveNumbers` says whether the archive
numbers of the paper originals are on (System → Archive numbers) and how a number is written on a label: `prefix`, a space, the number with leading
zeros up to `digits` (`format` shows it with zeros). `features` says what this MatPaper can do through the API, so a program (ThixPaper) knows before
it asks; a client switches a function on only when its flag is there:

| Flag | What it promises |
|---|---|
| `filing` | PATCH of title, date, correspondent, type, project, archive number and review |
| `delete` | `DELETE /documents/{id}` |
| `thumbnail` | `GET /documents/{id}/thumbnail` |
| `web-view` | `view=web` of the lists (what the browser shows) and `GET /documents/removed` |
| `inbox` | review `ignored` (and back), `storageLocation` and `filingMode` on confirming, `GET /storage-locations`, `POST /documents/{id}/analyze`, `POST /documents/{id}/process`, `GET /documents/{id}/suggestions`, the new fields of a document (`processing`, `storageLocation`, `owner`, `isCommon`, `canEdit`, `isOwner`) |
| `block` | `DELETE /documents/{id}?block=true`, `GET /blocklist`, `DELETE /blocklist/{id}` |
| `trash` | `review=deleted` (the bin) and `POST /documents/{id}/restore` |
| `names` | correspondents, tags, document types and projects with all their fields: `GET`, `POST`, `PATCH`, `DELETE` |
| `share` | the public links of a document: `GET`/`POST /documents/{id}/share-links`, `DELETE /share-links/{id}` |
| `upload-filing` | `title`, `storageLocation`, `isCommon` and `createNames` of an upload |

- Only the header `Authorization: Bearer mp_…` counts. The cookie of a signed-in browser does **not** open the API (its endpoints take
  no anti-forgery token, so a page elsewhere must not be able to call them in someone's name).
- Refusals are JSON in the form of the platform: `{"errors": {"<field>": "<message>"}}` with `400` (a wrong value, an unknown
  name), `401` (no key, a wrong or revoked one), `403` (a read key tried to write – **every** change, also of names, links and the blocklist;
  the person may read the document but not change it; an action that is the owner's, such as deleting or sharing; an administrator's endpoint),
  `404` (no such document, or one the person may not see: the API does not tell the two apart), `409` (the amounts of an e-invoice, a name or an
  archive number in use, an action the state of the document does not allow), `502` (the storage location of a file cannot be reached). The
  field is `""` when the refusal is about the request as a whole. The messages of the newer endpoints follow the language of the request
  (`Accept-Language: de` or `en`, else the language of the instance); a program decides by status and field, never by the text.
- **The rules are those of the browser**, through the same code: what a person may see, change, delete or share on the pages, they may through
  the API, and nothing more.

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
GET /api/v1/documents?view=web&tag=Finanzamt&type=Rechnung&from=2025-01-01&to=2025-12-31&pageSize=200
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
      },
      "processing": "done",
      "storageLocation": { "id": 1, "name": "NAS Archiv" },
      "owner": { "id": 2, "name": "Alice" },
      "isCommon": false,
      "canEdit": true,
      "isOwner": true,
      "deleted": false
    }
  ],
  "total": 37, "page": 1, "pageSize": 200
}
```

| Field | Meaning |
|---|---|
| `review` | `pending` (in the inbox), `reviewed` (confirmed) or `ignored` |
| `processing` | the text recognition: `done`, `queued` (waiting for its turn), `running` (right now), `deferred` (a file a storage search found and nobody started yet: `POST /documents/{id}/process`), `failed` |
| `storageLocation` | where it is filed; for a document whose file still waits in the staging area of the inbox: the location it is meant for; `null` when none |
| `owner` | whose it is (`name` is the display name); `null` when nobody's |
| `isCommon` | it lies in the common area: everybody sees it and may edit it |
| `canEdit` | the person of the key may change it (its owner, the common area, a share with edit rights, an edit right on its project, an administrator) – the rule of the document page |
| `isOwner` | the person is its owner **or an administrator**: deleting, blocking, restoring and public links are allowed (the owner's actions of the browser) |
| `deleted` | it is in the bin (only `review=deleted` lists such documents) |

### The filter

The same for `GET /documents`, `/documents/totals`, `/documents/export` and `/documents/removed`; all parameters are optional and combine.

| Parameter | Meaning |
|---|---|
| `view` | `web`: the lists as the browser shows them (below) – **what new clients send**; `api` (default, for older programs): everything the person may see |
| `q` | full-text search over text and title (German stemming); a number is also looked up as an archive number |
| `correspondent` | by **name or id** (exact, case does not matter; a name wins, so a tag "2026" is the tag of that name); repeat it for several (commas separate too, unless the whole value is a name such as "Müller, Hans"); `none` = without one |
| `type` | document type by id or name (`Rechnung`, `Angebot`) |
| `tag` | tag by id or name; with `tagMatch=all` every tag must be there, else (`any`) one is enough |
| `project` | project by id or name (only the projects the person may see) |
| `from`, `to` | days (`yyyy-MM-dd`, both included), by document date, else by the day the document was added |
| `review` | `archive` (default: confirmed and still in the inbox, not ignored, no file a storage search merely found), `pending` (in the inbox), `reviewed` (confirmed), `ignored`, `deleted` (the bin), `any` |
| `allOwners` | with `view=web` and `review=pending` or `ignored`: an administrator's inbox of every owner (ignored for everybody else, as in the browser) |
| `amount` | `with`, `without`, `all` (default) |
| `scope` | `all` (default), `mine`, `shared` (shared with me by others), `common` |
| `changedSince` | only documents added or changed after this moment (ISO 8601) |
| `sort` | `added` (default, newest first), `newest` / `oldest` (by document date), `title`, `amount`, `amount_desc`, `asn`, `asn_desc` |
| `page`, `pageSize` | from 1; `pageSize` 1–500, default 50 (lists only) |

An unknown name is a `400` that names it (`{"errors": {"tag": "There is no tag \"Steuerberater\"."}}`): a typo never turns into
"no documents".

### The lists of the browser (`view=web`)

With `view=web` a list is exactly what the person sees in the browser:

| Request | The page |
|---|---|
| `view=web` (or `review=archive`) | the document list: every document the person may see that is confirmed or waits in the inbox – not the ignored ones and not the files a storage search merely found and nobody took over |
| `view=web&review=pending` | the inbox: the person's own documents and those of the common area that wait (not documents of others that are merely shared with them); an administrator adds every owner's with `allOwners=true` |
| `view=web&review=ignored` | the ignored documents of the inbox, scoped like the inbox |
| `view=web&review=deleted` | the bin: every document the person may see that was deleted |
| `view=web&review=reviewed` | the confirmed documents the person may see |

Without `view` (or with `view=api`) `pending` and `ignored` are every such document the person may see, as before. `changedSince` and every
other filter work with both.

### What left a list

```http
GET /api/v1/documents/removed?since=2026-12-06T08:00:00Z&view=web&review=pending
```

```json
{ "ids": [412, 977], "until": "2026-12-06T09:14:03.512Z" }
```

The ids of documents that are **gone from the view** of the filter (the same parameters as `GET /documents`; `changedSince` is not used) since
`since` – deleted into the bin, confirmed out of the inbox, ignored, a tag of the filter removed, or no longer visible to the person at all (a
share revoked, the common area or a project share ended, another project, the project deleted). `until` is the moment of the answer: send it as
the next `since` – and as the next `changedSince` of the list – so nothing falls between two calls. `since` is required (`400` without).

How it works and its limits:

- A document the person still sees counts when it changed after `since` and is not in the view now. A document a change took out of the person's
  sight is found through a note MatPaper writes when it happens (one per person who saw it just before: the common area switched off, another or
  no project, a share of the document or of its project revoked, the project out of the common area, deleted or given to another owner). Deleting
  needs no note: the bin keeps the document.
- The answer may name documents the client never had (they changed, but were never in its view): ignore unknown ids.
- A document that comes back (restored, shared again) is in the list again with a newer `modified`: `changedSince` finds it.
- Administrators see everything: for them only the bin and the filter take documents out of a view.
- The notes are kept; `since` may lie far back. A client that is unsure does a full pass (step 4 of the recipe below).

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
| `GET /documents/{id}` | one document (as in the list; not one in the bin) |
| `GET /documents/{id}/text` | its recognised text (`text/plain`) |
| `GET /documents/{id}/file` | its file as it was added (range requests work) |
| `GET /documents/{id}/xml` | the original XML of an imported XRechnung (`hasXml: true`) |
| `GET /documents/{id}/thumbnail` | the picture of its first page (WebP); `404` while there is none |
| `GET /documents/totals?…` | the sums of a filter, see below |
| `GET /documents/export?…&format=zip` | the documents of a filter as a ZIP: the files (named `2025-03-14 Stadtwerke - Stromabrechnung.pdf`), the e-invoice XMLs and `Overview.csv`; at most 2000 documents |
| `GET /documents/export?…&format=csv` | the table alone |
| `GET /documents/removed?since=…` | the ids that left the view of a filter (above) |
| `PATCH /documents/{id}` | change title, date, correspondent, type, project, archive number, review, amounts, invoice number, due date, tags (a key that may write) |
| `DELETE /documents/{id}` | delete it into the bin as the browser does (its owner or an administrator, a key that may write); `?block=true` blocks its content first; `204` |
| `POST /documents/{id}/restore` | take it out of the bin |
| `POST /documents` | add a document (a key that may write) |
| `POST /documents/{id}/analyze` | analyse it again ("Reanalyze") |
| `POST /documents/{id}/process` | start the text recognition of a found file ("Analyze" of the inbox) |
| `GET /documents/{id}/suggestions` | what its text suggests for the correspondent and the archive number |
| `GET /storage-locations` | where a document can be filed |
| `GET`, `POST /documents/{id}/share-links`, `DELETE /share-links/{id}` | its public links |
| `GET /blocklist`, `DELETE /blocklist/{id}` | the blocklist (administrators) |
| `GET /archive-numbers/next` | the next free archive number |
| `GET`, `POST /correspondents`, `/tags`, `/document-types`, `/projects`; `PATCH`, `DELETE …/{id}` | the names with all their fields |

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
`clearAmounts: true` removes amounts, currency and due date. Tags are named by id or name and must exist (unless `createNames: true` makes the
missing ones of `addTags`). The amounts of an e-invoice are a `409`. The person needs the right to edit the document (`canEdit`: owner, common
area, shared to edit, an edit right on its project, administrator); the answer is the document as it is now.

The filing of a document changes the same way (`features` has `filing`):

```http
PATCH /api/v1/documents/412
Content-Type: application/json

{ "title": "Stromabrechnung 2025", "date": "2025-03-14", "correspondent": "Stadtwerke", "type": "Rechnung", "project": null,
  "archiveSerialNumber": 117, "review": "reviewed", "storageLocation": 1, "filingMode": "keep", "createNames": true }
```

| Field | Meaning |
|---|---|
| `title` | not empty |
| `date` | `yyyy-MM-dd`; `null` or `""` removes it (the day it was added counts then) |
| `correspondent` | by name or id; `null` or `""` removes it; an unknown name is a `400` unless `createNames: true` makes it |
| `type` | by name or id; `null` or `""` removes it; an unknown name is a `400` – with `createNames: true` an administrator makes it, anybody else gets a `403` (document types are the administrators', System → Document types) |
| `project` | by name or id, one the person may see; never made; `null` removes it |
| `archiveSerialNumber` | a whole number from 1, `null` removes it; a number another document has is a `409` |
| `review` | `reviewed` confirms it (below), `pending` puts a confirmed or an ignored document back into the inbox, `ignored` waves a document of the inbox away |
| `storageLocation` | with `review: reviewed`: the id of the location it is filed into (else the one it is meant for, else the default); without it, only while its file waits in the staging area: the location it is meant for (`null` removes that); anything else is a `400`, an unknown id too |
| `filingMode` | with `review: reviewed`, for a file a storage search found: `keep` (default, it stays where it lies) or `refile` (it moves where the template of its location puts it); without `review: reviewed` a `400` |
| `createNames` | make the correspondents, tags and (administrators) types that do not exist; projects never |

A field that is not sent stays as it is (`null` is a value here). When title, date, correspondent, type or archive number change, a filed file
moves where the template of its storage location now puts it – exactly as a change in the browser does; a file MatPaper found where it lay keeps
its place.

## The inbox (`features`: `inbox`)

**Confirming** (`review: reviewed`) is the inbox's "Confirm": an upload, a scan or an import moves out of the staging area into `storageLocation`
(or the location it is meant for, or the default), a found file stays where it lies (`filingMode: keep`) or moves by the template (`refile`), and
the document is confirmed. A found file nobody has read yet (`processing: deferred`) gets its text recognition right then. Only a document that
waits in the inbox can be confirmed (an ignored one: `409`, put it back first); `409` while its text is still being read (`processing: queued` or
`running`), or when it cannot be filed (no storage location, the storage is not reachable – the message says why). Already confirmed: nothing
happens.

**Ignoring** (`review: ignored`) waves a document of the inbox away, as the inbox does with a file a storage search found: the file is never
touched, and the next search does not offer it again. A document whose file still waits in the staging area cannot be ignored (`409`: confirm it
or delete it), nor a confirmed one (`409`). `review: pending` brings an ignored document back into the inbox. Both need the right to edit it.

```http
GET /api/v1/storage-locations
```

```json
[ { "id": 1, "name": "NAS Archiv", "isDefault": true, "kind": "smb" },
  { "id": 3, "name": "Google Drive", "isDefault": false, "kind": "cloud" } ]
```

The storage locations a document can be filed into, the default first (`kind`: `local`, `smb` or `cloud`). As in the inbox, everybody may file
into every location; administrators set them up (System → Storage locations).

```http
POST /api/v1/documents/412/analyze
Content-Type: application/json

{ "overwrite": false }
```

"Reanalyze" of the document page: type, correspondent (made from the seller of an e-invoice when none matches), date and invoice number from the
e-invoice data or the recognised text – only the empty fields, all of them with `overwrite: true`. The body may be left out (`overwrite: false`).
A change moves a filed file where the template puts it. The answer is the document. A key that may write and the right to edit it.

```http
POST /api/v1/documents/977/process
```

"Analyze" of the inbox: starts the text recognition of a file a storage search found and nobody started (`processing: deferred`); the answer is
the document (`processing: queued`). Any other document is a `409` (field `processing`). A key that may write and the right to edit it.

```http
GET /api/v1/documents/412/suggestions
```

```json
{ "correspondents": ["Muster Energie GmbH"], "existingCorrespondent": { "id": 7, "name": "Stadtwerke Köln" }, "archiveSerialNumber": 117 }
```

What the picker of the browser suggests, nothing is saved: `correspondents` are names for a correspondent that does not exist yet (from the
letterhead, the return address, a web or mail domain); `existingCorrespondent` is the first existing one the text names (the same name, legal form
and punctuation aside), else `null`. `archiveSerialNumber` is the number on a label on the first page, read from the file like "Read number" of the
document page – only while archive numbers are on, for a PDF or an image, and for a person who may edit the document; else (or when the file
cannot be read or has no label) `null`. Any key of a person who sees the document.

## Deleting, blocking and the bin (`features`: `block`, `trash`)

`DELETE /documents/{id}` moves a document into the bin, as the browser does: its owner or an administrator (`403` for everybody else, also in
the common area), a key that may write. A filed file stays in its storage location; a file that still waited in the staging area is deleted with
it. With **`?block=true`** it is the browser's "Delete and block": the content (its SHA-256) goes on the blocklist of the owner first, so an import
or a storage search **skips** it when it turns up again. A person who uploads the same file on purpose (browser or `POST /documents`) still adds it,
as in the browser.

```http
GET /api/v1/blocklist
```

```json
[ { "id": 5, "name": "Werbung", "originalFileName": "Werbung.pdf", "contentHash": "3b1f…", "owner": { "id": 2, "name": "Alice" },
    "created": "2026-12-06T09:20:11Z" } ]
```

The blocklist of System → Blocklist, newest first: **administrators only** (`403` for everybody else). `owner` is whose imports skip it (`null`:
everybody's). `DELETE /blocklist/{id}` takes an entry off (administrators, a key that may write; `204`, `404` when there is none): the content
may come in again.

**The bin** is `GET /documents?review=deleted` (with `view=web` or without): every document the person may see that was deleted, with
`deleted: true`. `POST /documents/{id}/restore` takes one out, as the bin of the document list does: its owner or an administrator (`403`), a key
that may write; `404` when it is not in the bin (or the person may not see it). A document whose file went with it (it was still in the staging
area) cannot come back (`409`). When its archive number was given to another document meanwhile, it comes back **without** a number. The answer
is the document. There is no deleting for good and no emptying of the bin – the browser has neither.

## Adding a document

```bash
curl -H "Authorization: Bearer mp_…" -F file=@scan0001.pdf -F title="Kaufvertrag Auto" -F correspondent="Autohaus Süd" \
     -F tag=Auto -F tag=Vertrag -F storageLocation=1 -F isCommon=true -F createNames=true \
     https://paper.example.com/api/v1/documents
```

`multipart/form-data` with `file` (PDF, image, XRechnung XML, or a ZIP of them) and optionally:

| Field | Meaning |
|---|---|
| `correspondent`, `type`, `project` | by id or name (a project the person may see) |
| `tag` | by id or name, repeatable |
| `title` | the title of the new document (only when the file gives exactly one, as in the browser) |
| `storageLocation` | the id of the location it is meant for: confirming files it there (an unknown id is a `400`) |
| `isCommon` | `true`: into the common area (everybody sees it, also in their inbox) |
| `createNames` | `true`: unknown correspondents and tags are made, types by an administrator (anybody else: `403`), projects never; without it an unknown name is a `400` |

The document lands in the person's **inbox**, exactly like an upload in the browser (text recognition, analysis, separator sheets); there is no
skipping of the inbox, the browser's upload has none. `201` with one entry per document that came of the file (`200` when none was new):
`{"documents": [{"name": "rechnung.pdf", "status": "created", "id": 913}], "failed": []}`; `status` is `created`, `duplicate` (the same file is
already there: `id` names it), `blocked` or `nostorage`.

## Names (`features`: `names`)

```http
GET /api/v1/correspondents
```

```json
[ { "id": 7, "name": "Stadtwerke Köln", "matchPattern": "Stadtwerke", "email": "info@stadtwerke.de", "phone": null, "address": null,
    "notes": null, "documentCount": 14 } ]
```

| List | An entry |
|---|---|
| `GET /correspondents` | `id`, `name`, `matchPattern`, `email`, `phone`, `address`, `notes`, `documentCount` |
| `GET /tags` | `id`, `name`, `color`, `documentCount` |
| `GET /document-types` | `id`, `name`, `matchPattern`, `documentCount` |
| `GET /projects` | `id`, `name`, `color`, `isCommon`, `owner` (`{id, name}` or `null`), `canEdit`, `documentCount` – only the projects the person sees (own, common, shared with them) |

`documentCount` counts the documents of the archive the person sees (as the lists of the pages). For a project, `canEdit` means the person may
rename it, delete it and move it into the common area (its owner or an administrator).

`POST` makes one (`201` with the entry), `PATCH /{id}` changes it (the entry), `DELETE /{id}` deletes it (`204`); a key that may write:

```http
POST /api/v1/correspondents
Content-Type: application/json

{ "name": "Hausverwaltung Nord", "email": "info@hv-nord.de" }
```

| Body | Fields |
|---|---|
| correspondent | `name`, `matchPattern`, `email`, `phone`, `address`, `notes` |
| tag | `name`, `color` (`#rrggbb`; none or `""`: grey `#808080`) |
| document type | `name`, `matchPattern` |
| project | `name`, `color`, `isCommon` |

A field that is not sent (or `null`) stays as it is; `""` removes an optional one. The name is required (`400`) and unique, case aside (`409`) –
for projects per owner. **A rename keeps the documents**: they point at the entry, so they show the new name at once (a filed file is not moved).
The rules are the pages': correspondents and tags are anybody's; **document types are the administrators'** (`403` for everybody else); a project
is made for the person, and only its owner or an administrator changes or deletes it (`403`; a project the person does not see is a `404`).
Deleting is the soft delete of the pages: documents keep the id of a deleted entry.

## Public links (`features`: `share`)

```http
POST /api/v1/documents/412/share-links
Content-Type: application/json

{ "expires": "2026-12-31T23:00:00Z" }
```

```json
{ "id": 21, "url": "https://paper.example.com/Share/4f0c5b8e-6a8e-4d55-9a7c-2b1f6c0d9e11", "expires": "2026-12-31T23:00:00Z",
  "created": "2026-12-06T09:30:00Z" }
```

The public links of the document page: anybody with `url` sees and downloads the document without signing in, until `expires` (left out or
`null`: for good; a moment in the past is a `400`). The body may be left out. `url` is built from the public address of MatPaper (`MAT_PUBLIC_URL`,
`MATPAPER_PUBLIC_URL` or System → Settings), else from the address of the request, as the document page does. `GET /documents/{id}/share-links`
lists them (`[{id, url, expires, created}]`, newest first, expired ones too); `DELETE /share-links/{id}` revokes one (`204`). Sharing is the
owner's: its owner or an administrator (`403` for everybody else who sees the document), a key that may write for `POST` and `DELETE`.

## Archive numbers

`/me` says whether they are on (`archiveNumbers.enabled`) and how they look. `GET /archive-numbers/next` gives the next free number, as the
"Next free number" of the document page – one behind the highest number ever given (deleted documents included) and behind the labels printed:

```json
{ "number": 118, "text": "ASN 00118" }
```

`409` (field `archiveNumbers`) while archive numbers are off. A number is set with `PATCH … {"archiveSerialNumber": 118}`.

## Keeping a copy in step (a sync recipe)

A client that mirrors what a person sees (ThixPaper):

1. Once: ask for **all** documents of each view it shows (`view=web`, and `view=web&review=pending` for the inbox …), page by page
   (`pageSize=500`), and remember the moment of the first request.
2. Then, every so often, per view: `GET /documents?view=web&…&changedSince=<moment>` for what is new or changed, and
   `GET /documents/removed?view=web&…&since=<moment>` for what left the view; take `until` of the second answer as the next moment.
3. A document in the first answer: take it over (`modified` tells whether it changed). An id in `ids`: remove it from that view (it may be in
   another view now, or gone).
4. Now and then, or when unsure, a full pass as in step 1: it corrects anything a step missed.

A program that keeps its own copy of some documents, as MatBill keeps the expenses tagged *Finanzamt*:

1. Ask for **all** documents of its filter, page by page (`pageSize=500`), and note `id` and `modified` of each.
2. A **new id**: take it over (`GET /documents/{id}/file` for the receipt, the `invoice` facts for the amounts). Keep the id
   as the reference, so a second run adds nothing twice.
3. A **known id with a newer `modified`**: something changed (amounts, tags, title). Take it over as far as the copy is still open.
4. A **known id that is missing** from the answer (or named by `/documents/removed`): the document no longer matches (the tag was removed, it
   was ignored, deleted or is no longer shared). Do not delete the copy blindly: what was booked stays booked. Mark it for a person to look at.

`changedSince` and `/documents/removed` save work; a full pass notices everything, and with a few hundred documents it is a handful of requests.
