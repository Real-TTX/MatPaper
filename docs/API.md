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

## Import, export and connections (administrators)

The imports, exports and connections of **System** in the browser, for a program such as ThixPaper that manages a MatPaper: import rules
and groups, export tasks, the task history, connections, and the storage locations and users the forms choose from. All of it is
**instance-wide and for administrators only**, exactly as `/System` in the browser:

- a key of someone who is no administrator gets `403` on every call below (`{"errors": {"": "Only an administrator may manage imports, exports and connections."}}`);
- a key that may only read gets the lists and details, and may call the tests, pickers and the dry run (they change nothing), but every other
  `POST`, `PATCH` and `DELETE` is a `403` (`"This key may only read. Make a key that may write."`);
- `/me` lists the feature **`tasks`** in `features` when the key belongs to an administrator (`["filing", "delete", "thumbnail", "tasks"]`).

The checks are those of the pages, with their messages (German or English, as `Accept-Language` or the instance asks), and several at once:
`400 {"errors": {"name": "Name is required.", "smb.host": "Host is required."}}`. A field of a nested object is named with a dot (`mail.port`,
`source.connectionId`, `export.targetLocationId`). A value of the wrong kind says so (`"Expected a whole number."`, `"Expected true or false."`,
`"Expected text."`, `"Expected a list of ids."`, `"Use one of: filesystem, imap, pop3, smb."`), and an id that does not exist (or a connection of the
wrong kind) is `"There is no such entry (id 99)."` at its field. Unknown fields are ignored. `404` names `id` (`"There is no such import rule."`).

**Secrets are only ever written.** Passwords, client secrets and OAuth tokens are never in an answer; `hasPassword`, `hasClientSecret` and
`isOAuthConnected` say whether there is one. A `PATCH` without `password` (or with an empty one) keeps the stored one.

**Changing** is `PATCH` with only the fields that change; `null` clears a field that may be empty (an id, a text), a field not sent stays as it is.
`POST` (create) takes the same body; what it leaves out gets the default of the browser's form. Both answer the whole object as `GET` does
(`201` with `Location` for `POST`). `DELETE` answers `204`.

**Schedules** are the five cron fields of the browser (`"0 8 * * *"`: daily at 08:00), in the time zone of the instance (System → Settings,
`MATPAPER_TZ`), checked as there (`"The schedule is not a valid cron expression."` at `cron`); `""` or `null` = only on demand. `nextRun` is the
next run as a UTC instant, worked out in that zone; `null` when disabled or only on demand. A rule in a group runs with its group, so its
`nextRun` is the group's.

**Run now** queues the task (`202 {"ok": true, "message": "Task queued"}`); the queue never holds the same task twice, so a second call while it
waits or runs is `409` (`busy` in the answers says so beforehand). The run itself (with its id) appears in the history once it starts.

### Endpoints

All under `/api/v1/tasks`.

| Endpoint | What |
|---|---|
| `GET /imports?q=&type=&enabled=&group=` | import rules by name (`q`: name contains; `type`: `filesystem`, `imap`, `pop3`, `smb`; `enabled`: `true`/`false`; `group`: `none` or a group id) |
| `POST /imports` | create a rule (`201`) |
| `GET /imports/{id}` | a rule with all its settings |
| `PATCH /imports/{id}` | change it |
| `DELETE /imports/{id}` | delete it (`204`) |
| `POST /imports/{id}/run` | run now (`202`; `409` while queued or running) |
| `POST /imports/{id}/reset` | start over (`200`; `409` while queued or running) |
| `POST /imports/test`, `POST /imports/{id}/test` | the connection test of the wizard (read keys too) |
| `POST /imports/browse`, `POST /imports/{id}/browse` | the pickers of the wizard: mail folders, shares, folders (read keys too) |
| `POST /imports/preview`, `POST /imports/{id}/preview` | the dry run: what would be picked up now (read keys too) |
| `GET /imports/{id}/runs?limit=8` | its latest runs, newest first (1–100) |
| `GET /imports/{id}/documents?limit=10` | what it brought in, newest first (1–100) |
| `GET /import-groups` | the groups with their rules in running order |
| `POST /import-groups`, `GET`/`PATCH`/`DELETE /import-groups/{id}` | create, read, change, delete (its rules stay as single rules) |
| `POST /import-groups/{id}/run`, `POST /import-groups/{id}/reset` | run the whole group now; start over with every rule |
| `POST /import-groups/test`, `/import-groups/{id}/test`, `/import-groups/browse`, `/import-groups/{id}/browse` | test and browse the group's source (read keys too) |
| `POST /import-groups/{id}/rules` | take a single rule into the group, at the end (`{"ruleId": 12}`) |
| `DELETE /import-groups/{id}/rules/{ruleId}` | put a rule on its own again |
| `POST /import-groups/{id}/rules/{ruleId}/move` | one place up or down (`{"direction": "up"}` or `"down"`) |
| `GET /import-groups/{id}/runs`, `GET /import-groups/{id}/documents` | as for a rule (the documents of all its rules) |
| `GET /exports?q=&type=&enabled=` | export tasks by name (`type`: `backup`, `export`) |
| `POST /exports`, `GET`/`PATCH`/`DELETE /exports/{id}` | create, read, change, delete |
| `POST /exports/{id}/run`, `GET /exports/{id}/runs` | run now; its latest runs |
| `GET /runs?kind=&state=&q=&sort=&page=1&pageSize=50` | the task history (System → Task history) |
| `GET /runs/{id}` | a run with its log |
| `POST /runs/{id}/cancel` | stop a running run (`202`; `409` when it is not running) |
| `POST /runs/cancel` | stop what runs or waits for a task, also a queued run without an id (`{"kind": "import", "taskId": 12}`) |
| `GET /connections?q=&kind=` | connections by name (`q`: name or account contains; `kind`: `smb`, `imap`, `pop3`, `googledrive`, `onedrive`) |
| `POST /connections`, `GET`/`PATCH`/`DELETE /connections/{id}` | create, read, change, delete |
| `GET /storage-locations` | the storage locations to choose as targets |
| `POST /storage-locations/{id}/scan` | "Search now" of a storage location (`202`; `409` while a search runs) |
| `GET /users` | the active users, for the owner fields |

The correspondents, document types, tags and projects for the forms come from `GET /api/v1/correspondents`, `/document-types`, `/tags`
and `/projects` (above).

### Import rules

```http
GET /api/v1/tasks/imports/12
```

```json
{
  "id": 12,
  "name": "Rechnungen Postfach",
  "type": "imap",
  "enabled": true,
  "cron": "*/15 * * * *",
  "group": null,
  "priority": 0,
  "busy": false,
  "lastRun": { "id": 881, "state": "success", "startedAt": "2026-12-06T09:45:00.12Z", "finishedAt": "2026-12-06T09:45:04.5Z", "itemsProcessed": 2 },
  "nextRun": "2026-12-06T10:00:00Z",
  "hasSyncState": true,
  "documentCount": 214,
  "storageLocation": { "id": 1, "name": "Archiv" },
  "correspondent": null,
  "documentType": { "id": 1, "name": "Rechnung" },
  "project": null,
  "tags": [ { "id": 3, "name": "Finanzamt" } ],
  "owner": { "id": 2, "name": "Anna Beispiel" },
  "skipInbox": false,
  "isCommon": false,
  "lookbackMode": "days",
  "lookbackDays": 30,
  "lookbackDate": null,
  "maxPerRun": 0,
  "filesystem": null,
  "mail": {
    "connection": { "id": 4, "name": "Postfach Anna" },
    "host": "", "port": 993, "useSsl": true, "username": "", "hasPassword": false,
    "folder": "INBOX", "onlyUnread": false,
    "fromFilter": "rechnung@, billing@", "toFilter": null, "subjectFilter": null, "senderRegex": null, "subjectRegex": null,
    "filterWhere": "auto",
    "attachmentExtensions": ".pdf,.png,.jpg,.jpeg,.tif,.tiff",
    "importBodyAsPdf": false,
    "markSeen": true, "flag": false, "postAction": "move", "moveToFolder": "Erledigt"
  },
  "smb": null
}
```

The list (`GET /imports`) has the first ten fields (`id` … `nextRun`) of every rule. Of `filesystem`, `mail` and `smb` only the one of the
rule's `type` is set (`mail` for `imap` and `pop3`). The answer shows the rule's **own** settings, as its editor does: in a group, an empty
storage location, owner or project comes from the group, and a group with a source decides type, connection and folder.

| Field | Meaning |
|---|---|
| `type` | `filesystem` (a watched folder of the server), `imap`, `pop3`, `smb` (a network share) |
| `cron` | the rule's own schedule (not used while it is in a group) |
| `group`, `priority` | the group (`{id, name}`) and the place in it (0 runs first); `groupId` in a body joins a group (at the end) or leaves it (`null`) |
| `busy` | queued or running now |
| `lastRun` | the latest run (`state`: `running`, `success`, `failed`, `cancelled`), `null` before the first |
| `hasSyncState` | it remembers where it stopped (an IMAP position or the handled files/messages); `reset` forgets it |
| `storageLocation` | `null` = the default location; in a group the group's target counts and the rule's `storageLocationId`, `ownerUserId`, `isCommon`, `skipInbox` are cleared on save |
| `correspondent`, `documentType`, `project`, `tags` | given to every imported document |
| `owner` | whose inbox the documents land in; `null` = whoever created the rule |
| `skipInbox` | file straight into the archive (needs a storage location) |
| `isCommon` | put the documents into the common area |
| `lookbackMode` | `all`, `days` (the last `lookbackDays`, 1 or more), `date` (from `lookbackDate`, `yyyy-MM-dd`) |
| `maxPerRun` | at most so many documents per run, 0 = no limit (the next run goes on) |
| `filesystem` | `sourcePath`, `pattern` (`*.pdf`), `recursive`, `postAction` (`none`, `delete`, `move`), `moveToPath` |
| `mail` | `connection` (a saved IMAP/POP3 connection; else `host`, `port`, `useSsl`, `username` and the password), `folder` (IMAP), `onlyUnread` (IMAP), the "contains" filters `fromFilter`, `toFilter`, `subjectFilter` (comma-separated, any matches), `senderRegex`, `subjectRegex`, `filterWhere` (`auto`, `server`, `local`), `attachmentExtensions`, `importBodyAsPdf`, after the import `markSeen` and `flag` (IMAP star) and `postAction` (`none`, `move` into `moveToFolder`, `delete`) |
| `smb` | `connection` (a saved SMB connection; else `host`, `domain`, `username` and the password), `share`, `path`, `pattern`, `recursive`, `postAction` (`none`, `delete`, `move`), `moveToPath` |

The body of `POST` and `PATCH` has the same names, with ids instead of `{id, name}`, and passwords:

```http
POST /api/v1/tasks/imports
Content-Type: application/json

{
  "name": "Rechnungen Postfach", "type": "imap", "enabled": true, "cron": "*/15 * * * *",
  "groupId": null, "storageLocationId": 1, "correspondentId": null, "documentTypeId": 1, "projectId": null, "tagIds": [3], "ownerUserId": 2,
  "skipInbox": false, "isCommon": false, "lookbackMode": "days", "lookbackDays": 30, "lookbackDate": null, "maxPerRun": 0,
  "mail": {
    "connectionId": null, "host": "imap.example.com", "port": 993, "useSsl": true, "username": "anna@example.com", "password": "app-password",
    "folder": "INBOX", "onlyUnread": false, "fromFilter": "rechnung@", "toFilter": null, "subjectFilter": null, "senderRegex": null, "subjectRegex": null,
    "filterWhere": "auto", "attachmentExtensions": ".pdf", "importBodyAsPdf": false, "markSeen": true, "flag": false,
    "postAction": "move", "moveToFolder": "Erledigt"
  }
}
```

```json
{ "filesystem": { "sourcePath": "/import/scanner", "pattern": "*.pdf", "recursive": false, "postAction": "delete", "moveToPath": null } }
{ "smb": { "connectionId": 5, "host": null, "share": "Scans", "path": "Eingang", "domain": null, "username": null, "password": null,
           "pattern": "*", "recursive": true, "postAction": "move", "moveToPath": "Eingang/erledigt" } }
```

The checks (field: message): `name` "Name is required."; `cron` "The schedule is not a valid cron expression."; `lookbackDays` "Enter a number of
days of 1 or more." (mode `days`); `lookbackDate` "Choose a date." (mode `date`); `filesystem.sourcePath` "Source path is required." (unless a group
gives the source); `filesystem.moveToPath` "A move target path is required for the move action."; `smb.host` "Host is required." and
`smb.username` "Username is required." (without a connection); `smb.share` "Share name is required."; `mail.host` "Host is required." and
`mail.username` "Username is required." (without a connection). A change of the folder, the filters or the period makes the rule start over, as in
the browser. The new defaults are those of the wizard: enabled, `pattern` `*`, `port` 993, `useSsl`, `folder` `INBOX`, `filterWhere` `server`,
`attachmentExtensions` `.pdf`, `markSeen`, `lookbackMode` `all`, `lookbackDays` 30.

**Run, start over:**

```http
POST /api/v1/tasks/imports/12/run       → 202 { "ok": true, "message": "Task queued" }
                                        → 409 { "errors": { "": "The rule is already queued or running." } }
POST /api/v1/tasks/imports/12/reset     → 200 { "ok": true, "message": "Started over: the position is forgotten and deleted documents of this rule can be imported again." }
                                        → 409 { "errors": { "": "The rule is running right now. Start over when it has finished." } }
```

*Start over* forgets the position (`hasSyncState` becomes `false`) **and** frees the documents of the rule that were deleted since, so they can
be imported again (a deleted document otherwise keeps a mailbox that keeps its mail from bringing it back).

**Test, browse, dry run** take the settings that are typed but not saved yet, under `settings` (the body of `POST /imports`); for
`…/{id}/…` they lie on top of the saved rule, and a password not sent is the saved one. Without a body the saved rule is tested as it is.

```http
POST /api/v1/tasks/imports/12/test
Content-Type: application/json

{ "settings": { "mail": { "host": "imap.example.com", "password": "new-app-password" } } }
```

```json
{ "ok": true, "message": "Connected and authenticated." }
```

`ok: false` with the reason when it fails; a folder rule has nothing to test (`{"ok": false, "message": "A filesystem import has no connection to test."}`).

```http
POST /api/v1/tasks/imports/browse
Content-Type: application/json

{ "scope": "smb-folders", "path": "Scans", "settings": { "type": "smb", "smb": { "connectionId": 5, "share": "Dokumente" } } }
```

```json
{ "ok": true, "error": null, "entries": [ { "path": "Scans/2026", "name": "2026", "count": 14, "hasChildren": true } ] }
```

`scope`: `mail-folders` (IMAP: folders with their message count), `smb-shares` (the shares of the host), `smb-folders` (folders of the share below
`path`, with the number of files that match the pattern), `local-folders` (folders of the server below `path`, `/` without one). An unreachable
source is `{"ok": false, "error": "…", "entries": []}`.

```http
POST /api/v1/tasks/imports/12/preview
Content-Type: application/json

{ "window": 500 }
```

```json
{ "ok": true, "error": null, "total": 3, "scanned": 500, "truncated": false,
  "items": [ { "title": "Ihre Rechnung 2026-117", "detail": "billing@stadtwerke.de", "date": "2026-12-01T07:14:00Z", "extra": "rechnung.pdf" } ] }
```

The dry run changes nothing: which of the newest `window` items (200, 500, 1000, 2000 or 5000; else a `400` at `window`) the rule would pick
up now (`total` matches among `scanned`).

**Runs and documents:**

```http
GET /api/v1/tasks/imports/12/runs?limit=2
```

```json
[
  { "id": 881, "kind": "import", "taskId": 12, "taskName": "Rechnungen Postfach", "state": "success",
    "startedAt": "2026-12-06T09:45:00.12Z", "finishedAt": "2026-12-06T09:45:04.5Z", "durationSeconds": 4.4, "itemsProcessed": 2, "log": null },
  { "id": 870, "kind": "import", "taskId": 12, "taskName": "Rechnungen Postfach", "state": "failed",
    "startedAt": "2026-12-06T09:30:00Z", "finishedAt": "2026-12-06T09:30:20Z", "durationSeconds": 20.0, "itemsProcessed": 0, "log": null }
]
```

```http
GET /api/v1/tasks/imports/12/documents?limit=10
```

```json
{ "total": 214, "items": [ { "id": 913, "title": "Stadtwerke Rechnung 2026-117", "added": "2026-12-06T09:45:03Z" } ] }
```

### Import groups

A group shares a target and a schedule among several rules and runs them in order (the top one first gets its mail before a catch-all
rule sees it). What a rule leaves empty (storage location, owner, project) it takes from the group; `isCommon`, `skipInbox` and the tags of the
group apply on top. A group may also fix the **source** (one mailbox, share or folder for all its rules).

```http
GET /api/v1/tasks/import-groups/3
```

```json
{
  "id": 3, "name": "Postfach Anna", "enabled": true, "cron": "*/15 * * * *", "busy": false,
  "lastRun": { "id": 880, "state": "success", "startedAt": "2026-12-06T09:45:00Z", "finishedAt": "2026-12-06T09:45:09Z", "itemsProcessed": 3 },
  "nextRun": "2026-12-06T10:00:00Z",
  "source": { "type": "imap", "connection": { "id": 4, "name": "Postfach Anna" }, "share": null, "path": "INBOX" },
  "storageLocation": { "id": 1, "name": "Archiv" }, "owner": { "id": 2, "name": "Anna Beispiel" },
  "isCommon": false, "skipInbox": false, "project": null, "tags": [ { "id": 3, "name": "Finanzamt" } ],
  "rules": [
    { "id": 12, "name": "Stadtwerke", "type": "imap", "enabled": true, "priority": 0, "lastRun": null },
    { "id": 13, "name": "Alles mit Rechnung", "type": "imap", "enabled": true, "priority": 1, "lastRun": null }
  ]
}
```

`source` is `null` when each rule has its own source; `path` is the watched folder (`filesystem`), the folder in the share (`smb`) or the mailbox
folder (`imap`); `share` only for `smb`. `GET /import-groups` answers a list of these.

```http
POST /api/v1/tasks/import-groups
Content-Type: application/json

{ "name": "Postfach Anna", "enabled": true, "cron": "*/15 * * * *",
  "source": { "type": "imap", "connectionId": 4, "share": null, "path": "INBOX" },
  "storageLocationId": 1, "ownerUserId": 2, "isCommon": false, "skipInbox": false, "projectId": null, "tagIds": [3] }
```

`"source": null` takes the source away again. Checks: `name` "Name is required." / "A group with that name already exists."; `cron` "The schedule is
not a valid cron expression."; `source.connectionId` "Choose a saved connection." (imap, pop3, smb); `source.share` "Share name is required." (smb);
`source.path` "Source path is required." (filesystem); `source.type` "Use one of: filesystem, imap, pop3, smb.".

```http
POST /api/v1/tasks/import-groups/3/run      → 202 { "ok": true, "message": "Group queued" }  |  409 "This group is already running."
POST /api/v1/tasks/import-groups/3/reset    → 200 { "ok": true, "message": "Started over: …" }  |  409 "The group is running right now. Start over when it has finished."
POST /api/v1/tasks/import-groups/3/test     → 200 { "ok": false, "message": "The folder does not exist." }
POST /api/v1/tasks/import-groups/3/browse   { "scope": "mail-folders", "settings": { … } }  → as for rules
POST /api/v1/tasks/import-groups/3/rules    { "ruleId": 14 }  → 200 the group  |  400 at ruleId: "Choose a single rule (one that is in no group)."
DELETE /api/v1/tasks/import-groups/3/rules/14                → 200 the group  |  404 at ruleId: "The rule is not in this group."
POST /api/v1/tasks/import-groups/3/rules/13/move  { "direction": "up" }  → 200 the group with the new order (priority 0, 1, 2 …)
```

A rule joins a group also with `"groupId": 3` in its own `PATCH` (at the end); a new rule in a group whose rules already have a type gets that type.

### Export tasks

```http
GET /api/v1/tasks/exports/7
```

```json
{
  "id": 7, "name": "Steuer-Kopie", "type": "export", "enabled": true, "cron": "0 3 * * *", "busy": false, "lastRun": null,
  "nextRun": "2026-12-07T02:00:00Z",
  "backup": null,
  "export": {
    "tags": [ { "id": 3, "name": "Finanzamt" } ], "correspondent": null, "documentType": { "id": 1, "name": "Rechnung" }, "project": null,
    "owner": null, "sourceLocation": null, "sourceFolder": null, "targetLocation": { "id": 2, "name": "Steuerberater" },
    "pathTemplate": "{Year}/{Correspondent}/{Title}{Ext}"
  }
}
```

A backup has `"type": "backup"`, `"export": null` and `"backup": { "targetPath": "/backup", "includeConfig": true, "includeDocuments": false, "retention": 7 }`.
The list (`GET /exports`) has `id` … `nextRun`.

```http
POST /api/v1/tasks/exports
Content-Type: application/json

{ "name": "Steuer-Kopie", "type": "export", "enabled": true, "cron": "0 3 * * *",
  "export": { "tagIds": [3], "correspondentId": null, "documentTypeId": 1, "projectId": null, "ownerUserId": null,
              "sourceLocationId": null, "sourceFolder": null, "targetLocationId": 2, "pathTemplate": "{Year}/{Correspondent}/{Title}{Ext}" } }
```

```json
{ "name": "Nachts sichern", "type": "backup", "backup": { "targetPath": "/backup", "includeConfig": true, "includeDocuments": true, "retention": 7 } }
```

Checks: `name` "Name is required."; `export.targetLocationId` "A rule needs a target location." / "Choose a different target: the copies would land
in the location the documents come from."; `backup.targetPath` "Target path is required."; `backup.retention` "Retention must be at least 1.";
`cron` as above. The filters of an export combine; `pathTemplate` has the placeholders of a storage location (`{Year}/{Title}{Ext}` when empty).

```http
POST /api/v1/tasks/exports/7/run   → 202 { "ok": true, "message": "Export task \"Steuer-Kopie\" queued to run now." }
                                   → 409 { "errors": { "": "The export task is already queued or running." } }
GET  /api/v1/tasks/exports/7/runs?limit=8   → the runs, as for an import rule
```

### The task history

```http
GET /api/v1/tasks/runs?kind=import&state=failed&q=Postfach&sort=started_desc&page=1&pageSize=50
```

```json
{
  "items": [
    { "id": 870, "kind": "import", "taskId": 12, "taskName": "Rechnungen Postfach", "state": "failed",
      "startedAt": "2026-12-06T09:30:00Z", "finishedAt": "2026-12-06T09:30:20Z", "durationSeconds": 20.0, "itemsProcessed": 0, "log": null }
  ],
  "total": 1, "page": 1, "pageSize": 50
}
```

`kind`: `import` (a rule), `importgroup` (a group; each rule records its own run too), `export`, `scan` (a storage search, `taskId` is the
storage location), `align` (aligning a storage location to its template). `state`: `running`, `success`, `failed`, `cancelled`. `q` searches the
name of the task, group or storage location. `sort`: `started_desc` (default) or `started_asc`. `pageSize` 1–500. A task that is gone is named
`"#12 (deleted)"`. `durationSeconds` is `null` while it runs. `GET /runs/{id}` is the same object with `log` (text, possibly empty).

```http
POST /api/v1/tasks/runs/870/cancel                       → 202 { "ok": true, "message": "Stopping … the run ends at its next checkpoint." }
POST /api/v1/tasks/runs/cancel  { "kind": "import", "taskId": 12 }   → 202 (also drops a run that waits in the queue)
                                                          → 409 { "errors": { "": "Nothing is running there." } }
```

A stopped run ends as `cancelled` at its next checkpoint; a queued one is recorded as cancelled before it starts.

### Connections

```http
GET /api/v1/tasks/connections/4
```

```json
{
  "id": 4, "name": "Postfach Anna", "kind": "imap", "authMode": "password", "provider": "none",
  "username": "anna@example.com", "domain": null, "host": "imap.example.com", "port": 993, "useSsl": true,
  "share": null, "path": null, "rootFolderId": null, "driveId": null, "rootItemId": null,
  "hasPassword": true, "oauthClientId": null, "hasClientSecret": false, "isOAuthConnected": false, "oauthConnectedAt": null,
  "connectUrl": null, "redirectUri": null
}
```

| Field | Meaning |
|---|---|
| `kind` | `smb`, `imap`, `pop3`, `googledrive`, `onedrive` |
| `authMode`, `provider` | `password` (SMB, IMAP, POP3) or `oauth2` with `google` or `microsoft` (Gmail, Outlook, Google Drive, OneDrive) |
| `username` | the login, or the e-mail address of the OAuth account |
| `host`, `port`, `useSsl` | IMAP/POP3 (`port` and `useSsl` `null` for other kinds); `host` also for SMB |
| `share`, `path`, `domain` | SMB: the share, a folder in it, the Windows domain |
| `rootFolderId` | Google Drive: the folder that anchors the connection (`null`: My Drive) |
| `driveId`, `rootItemId` | OneDrive: another drive (a SharePoint library) and the anchoring folder (`null`: the own OneDrive, its root) |
| `hasPassword`, `hasClientSecret`, `isOAuthConnected` | whether a password, a client secret, an OAuth token is stored – never the secrets |
| `connectUrl` | OAuth: where an administrator connects the account **in the browser** (`https://…/System/Connections/Edit?id=4`, the button *Connect*); `null` for password connections |
| `redirectUri` | OAuth: the redirect URI to register with Google or Microsoft; `null` while no public address is set (System → Settings) |

```http
POST /api/v1/tasks/connections
Content-Type: application/json

{ "name": "NAS", "kind": "smb", "host": "nas.local", "share": "Dokumente/MatPaper", "username": "scan", "password": "…", "domain": null }
```

```json
{ "name": "Drive Anna", "kind": "googledrive", "authMode": "oauth2", "provider": "google", "username": "anna@example.com",
  "oauthClientId": "123-abc.apps.googleusercontent.com", "oauthClientSecret": "…", "rootFolderId": null }
```

`"Dokumente/MatPaper"` as share is the share `Dokumente` with the folder `MatPaper` (as in the browser). An OAuth connection is made with its
client id and secret; connecting the account (the consent of Google or Microsoft) happens in the browser at `connectUrl` – the API does not do
OAuth. Another `provider` or `oauthClientId` drops the stored token (`isOAuthConnected` becomes `false`).

Checks: `name` "Name is required." / "A connection with that name already exists."; `authMode` "SMB does not support OAuth." / "Cloud drives
require OAuth."; `provider` "Google Drive needs the Google provider." / "OneDrive needs the Microsoft provider." / "Choose a provider.";
`username` "Username is required." / "The account e-mail address is required." (OAuth); `host` "Host is required." / "Host and share are
required." (SMB); `password` "A password is required for a new connection."; `oauthClientId` "The client id is required.";
`oauthClientSecret` "The client secret is required." (new); `driveId`, `rootItemId` "IDs may only contain letters, digits and ! - _ ." (a value
copied URL-encoded from the address bar, `%21`, is decoded).

### Storage locations and users

```http
GET /api/v1/tasks/storage-locations
```

```json
[ { "id": 1, "name": "Archiv", "kind": "local", "isDefault": true, "busy": false } ]
```

`kind`: `local`, `smb`, `cloud`; `busy`: a search is queued or running. `POST /tasks/storage-locations/{id}/scan` is *Search now*:
`202 {"ok": true, "message": "Search started for \"Archiv\"."}`, `409` "A search for this location is already running.", `404` "Storage location
not found.".

```http
GET /api/v1/tasks/users
```

```json
[ { "id": 1, "name": "Administrator" }, { "id": 2, "name": "Anna Beispiel" } ]
```

The active users (display name, else the username), for `ownerUserId`.
