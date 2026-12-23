using MatPaper.Data;
using MatPaper.Services;
using MatPaper.Services.Barcodes;
using MatPaper.Services.Recognition;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;

namespace MatPaper.Api;

/// <summary>
/// What a client such as ThixPaper needs besides the filing (docs/API.md): what left a list, the inbox's actions (storage locations, analyse, process,
/// suggestions), the bin, the upload with its filing, the public links, the blocklist and the archive numbers – each with the rule of its page.
/// </summary>
public sealed partial class DocumentApiService
{
    private const int MaxTitle = 250;

    /// <summary>
    /// The ids that are gone from the view of <paramref name="filter"/> since <paramref name="since"/>: documents the person sees that changed since then and
    /// are not in the view any more (into the bin, out of the inbox, ignored, without the tag of the filter …), and documents the person may have lost sight of
    /// since then (<see cref="DocumentTombstone"/>: common area off, another project, a share revoked …) and does not see in the view now. It may name
    /// documents the client never had (they changed, but were never in its view): a client ignores ids it does not know.
    /// </summary>
    public async Task<RemovedAnswer> RemovedAsync(DocumentFilter filter, DateTime? since, CancellationToken ct)
    {
        if (since is not DateTime from)
        {
            throw new ApiException(400, "since", L("Send since: the moment of the last call (ISO 8601)."));
        }

        var until = DateTime.UtcNow;
        var after = DateTime.SpecifyKind(from.ToUniversalTime(), DateTimeKind.Utc);
        var view = filter with { ChangedSince = null };
        var inView = Filtered(view).Select(d => d.Id);

        var gone = await _db.Documents.AsNoTracking()
            .AccessibleTo(_user)
            .Where(d => d.UpdateDate > after && !inView.Contains(d.Id))
            .Select(d => d.Id)
            .ToListAsync(ct);

        if (_user.UserId is long userId)
        {
            var noted = await _db.DocumentTombstones.AsNoTracking()
                .Where(t => t.UserId == userId && t.Date > after)
                .Select(t => t.DocumentId)
                .Distinct()
                .ToListAsync(ct);
            if (noted.Count > 0)
            {
                var still = await Filtered(view).Where(d => noted.Contains(d.Id)).Select(d => d.Id).ToListAsync(ct);
                gone.AddRange(noted.Except(still));
            }
        }

        return new RemovedAnswer(gone.Distinct().Order().ToList(), until);
    }

    /// <summary>The storage locations a document can be filed into: all of them, the default first (the inbox offers every one to everybody).</summary>
    public async Task<List<StorageLocationItem>> StorageLocationsAsync(CancellationToken ct)
        => (await _db.StorageLocations.AsNoTracking()
                .Where(s => s.UpdateState != UpdateState.Deleted)
                .OrderByDescending(s => s.IsDefault)
                .ThenBy(s => s.Name)
                .Select(s => new { s.Id, s.Name, s.IsDefault, s.Kind })
                .ToListAsync(ct))
            .Select(s => new StorageLocationItem(s.Id, s.Name, s.IsDefault, s.Kind.ToString().ToLowerInvariant()))
            .ToList();

    /// <summary>The document page's "Reanalyze": type, correspondent, date and invoice number from the e-invoice data or the text (a person who may edit it).</summary>
    public async Task<DocumentItem> AnalyzeAsync(long id, bool overwrite, CancellationToken ct)
    {
        var document = await EditableAsync(id, ct);
        await _db.Entry(document).Reference(d => d.StorageLocation).Query().Include(s => s.Connection).LoadAsync(ct);
        await _actions.ReanalyzeAsync(document, overwrite, ct);
        return await GetAsync(id, ct);
    }

    /// <summary>The inbox's "Analyze": starts the text recognition of a found file nobody started yet (<c>processing: deferred</c>); any other is a 409.</summary>
    public async Task<DocumentItem> ProcessAsync(long id, CancellationToken ct)
    {
        var document = await EditableAsync(id, ct);
        if (!await _actions.StartRecognitionAsync(document, ct))
        {
            throw new ApiException(409, "processing", L("The text recognition of this document is not waiting to be started: only a found file that was never read is."));
        }

        return await GetAsync(id, ct);
    }

    /// <summary>
    /// What the picker of the browser suggests for a document: names for a new correspondent from its text, the existing correspondent the text names, and –
    /// like "Read number" of the document page, for a person who may edit it – the archive number on a label on its first page. For whom the document is and
    /// why its fields have their values was found in the background and only read here. Nothing is saved.
    /// </summary>
    public async Task<SuggestionsAnswer> SuggestionsAsync(long id, CancellationToken ct)
    {
        var document = await _db.Documents.AsNoTracking()
            .Include(d => d.StorageLocation).ThenInclude(s => s!.Connection)
            .Include(d => d.DocumentTags)
            .Include(d => d.Recipient)
            .AccessibleTo(_user)
            .FirstOrDefaultAsync(d => d.Id == id && d.UpdateState != UpdateState.Deleted, ct) ?? throw NotFound();

        // the names of the recipient stand in every letter to it: no correspondent for this one
        IReadOnlyList<string> own = document.Recipient is { } recipient ? [recipient.Name, .. RecipientProfile.Lines(recipient.OtherNames)] : [];

        var known = await _db.Correspondents.AsNoTracking()
            .Where(c => c.UpdateState != UpdateState.Deleted)
            .Select(c => new NamedRef(c.Id, c.Name))
            .ToListAsync(ct);
        var proposed = new List<string>();
        NamedRef? existing = null;
        foreach (var name in CorrespondentSuggester.Suggest(document.OcrText).Where(n => !own.Any(o => CorrespondentSuggester.SameName(o, n))))
        {
            if (known.FirstOrDefault(k => CorrespondentSuggester.SameName(k.Name, name)) is { } hit)
            {
                existing ??= hit;
            }
            else
            {
                proposed.Add(name);
            }
        }

        // no name in the text: the correspondent of the documents like it the user took over before
        if (existing is null && await _learned.MatchAsync(_db, document, ct) is { } learned)
        {
            existing = known.FirstOrDefault(k => k.Id == learned.CorrespondentId);
        }

        ArchiveNumber? number = null;
        var extension = Path.GetExtension(document.OriginalFileName);
        if (_config.ArchiveNumbersEnabled && BarcodeReader.Supports(extension)
            && await DocumentAccess.CanEditAsync(_db, document, _user.UserId, _user.IsAdmin, ct))
        {
            try
            {
                await using var stream = await _storage.OpenDocumentReadAsync(document, ct);
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy, ct);
                var bytes = copy.ToArray();

                // only the label matters here: no need to look for separator sheets
                var options = _barcodes with { Enabled = true, SplitAtSeparators = false };
                number = (await Task.Run(() => BarcodeReader.Scan(bytes, extension, options, ct), ct))?.AsnOn([1]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // the file cannot be read (missing, storage offline): there is no number to suggest
            }
        }

        return new SuggestionsAnswer(proposed, existing, number?.Number, number?.Prefix,
            document.Recipient is { } of ? new NamedRef(of.Id, of.Name) : null, await ReasonsAsync(document, ct));
    }

    /// <summary>What the fields of <paramref name="document"/> were recognised by; a document it was learned from is only named to a person who may see it.</summary>
    private async Task<List<ReasonItem>> ReasonsAsync(Document document, CancellationToken ct)
    {
        // a note about a tag the document does not have says that somebody took it off: that explains nothing
        var tags = document.DocumentTags.Select(t => RecognitionField.Tag(t.TagId)).ToHashSet();
        var notes = RecognitionNotes.Of(document).All.Where(n => !n.Key.StartsWith("tag:", StringComparison.Ordinal) || tags.Contains(n.Key)).ToList();

        var alike = notes.Where(n => n.Value.DocumentId != null).Select(n => n.Value.DocumentId!.Value).Distinct().ToList();
        var similar = alike.Count == 0 ? [] : await _db.Documents.AsNoTracking().AccessibleTo(_user)
            .Where(d => alike.Contains(d.Id) && d.UpdateState != UpdateState.Deleted)
            .Select(d => new NamedRef(d.Id, d.Title))
            .ToDictionaryAsync(d => d.Id, ct);
        var givers = notes.Where(n => n.Value.RecipientId != null).Select(n => n.Value.RecipientId!.Value).Distinct().ToList();
        var recipients = givers.Count == 0 ? [] : await _db.Recipients.AsNoTracking()
            .Where(r => givers.Contains(r.Id))
            .Select(r => new NamedRef(r.Id, r.Name))
            .ToDictionaryAsync(r => r.Id, ct);

        return notes.Select(n => new ReasonItem
        {
            Field = n.Key,
            Source = n.Value.Source,
            Kind = n.Value.Kind,
            Value = n.Value.Value,
            Unsure = n.Value.Unsure,
            Confirmed = n.Value.Confirmed,
            Count = n.Value.Count,
            Percent = n.Value.Percent,
            Identifiers = n.Value.Identifiers,
            SimilarDocument = n.Value.DocumentId is long like ? similar.GetValueOrDefault(like) : null,
            Recipient = n.Value.RecipientId is long giver ? recipients.GetValueOrDefault(giver) : null,
        }).ToList();
    }

    /// <summary>
    /// Takes a document out of the bin, as the bin of the document list does: its owner or an administrator; a staged document whose file went with it cannot
    /// come back (409); an archive number another document holds now is dropped.
    /// </summary>
    public async Task<DocumentItem> RestoreAsync(long id, CancellationToken ct)
    {
        RequireWrite();
        var document = await _db.Documents.AccessibleTo(_user)
            .FirstOrDefaultAsync(d => d.Id == id && d.UpdateState == UpdateState.Deleted, ct)
            ?? throw new ApiException(404, "id", L("There is no such document in the bin (or you may not see it)."));
        if (!DocumentAccess.IsOwnerOrAdmin(document, _user.UserId, _user.IsAdmin))
        {
            throw new ApiException(403, string.Empty, L("Only the owner of a document (or an administrator) may restore it."));
        }

        if (!(await _actions.RestoreAsync(document, ct)).Restored)
        {
            throw new ApiException(409, "id", L("The document cannot be restored: its file was deleted with it."));
        }

        return await GetAsync(id, ct);
    }

    /// <summary>
    /// Adds the file of an upload as the browser's upload does (into the person's inbox): correspondent, recipient, type, project and tags by id or name (with
    /// <c>createNames</c> the missing correspondents, tags – and types, by an administrator – are made; a recipient has to exist), a title for a single new document, the storage location
    /// it is meant for and the common area.
    /// </summary>
    public async Task<(UploadAnswer Answer, bool Created)> UploadAsync(IFormCollection form, IFormFile file, CancellationToken ct)
    {
        RequireWrite();
        var createNames = Flag(form["createNames"]);
        var isCommon = Flag(form["isCommon"]);

        long? correspondentId, typeId;
        List<long> tagIds;
        if (createNames)
        {
            correspondentId = await CorrespondentIdAsync("correspondent", Element(form["correspondent"]), create: true, ct);
            typeId = await TypeIdAsync("type", Element(form["type"]), create: true, ct);
            var all = await _db.Tags.Where(t => t.UpdateState != UpdateState.Deleted).Select(t => new NamedRef(t.Id, t.Name)).ToListAsync(ct);
            tagIds = [];
            foreach (var name in PaperApi.Values(form["tag"]).Select(t => t.Trim()))
            {
                tagIds.Add(Find(name, all) is long found and > 0 ? found : await MakeTagAsync(name, ct));
            }
        }
        else
        {
            var filter = await ResolveAsync(new ApiFilter
            {
                Correspondent = PaperApi.Values(form["correspondent"]),
                Type = PaperApi.Values(form["type"]),
                Tag = PaperApi.Values(form["tag"]),
            }, ct);
            correspondentId = filter.CorrespondentIds.FirstOrDefault(i => i != 0) is var c and > 0 ? c : null;
            typeId = filter.DocumentTypeIds.FirstOrDefault(i => i != 0) is var t and > 0 ? t : null;
            tagIds = filter.TagIds.Where(i => i != 0).ToList();
        }

        var recipientId = await RecipientIdAsync("recipient", Element(form["recipient"]), ct);
        var projectId = await ProjectIdAsync("project", Element(form["project"]), ct);
        var location = await LocationAsync(Element(form["storageLocation"]), ct);
        var title = PaperApi.Values(form["title"]).FirstOrDefault()?.Trim() is { Length: > 0 } text ? (text.Length > MaxTitle ? text[..MaxTitle] : text) : null;

        await using var content = file.OpenReadStream();
        var batch = await _ingest.IngestFileAsync(content, Path.GetFileName(file.FileName), location.Id, correspondentId, typeId, projectId, tagIds, _user.UserId, ct,
            isCommon: isCommon, recipientId: recipientId);

        // a title only makes sense for a single new document (as in the browser)
        if (title is not null && batch.Created == 1 && batch.Items.FirstOrDefault(i => i.Result.Status == IngestStatus.Created) is { } created)
        {
            var document = await _db.Documents.FirstAsync(d => d.Id == created.Result.DocumentId, ct);
            var notes = RecognitionNotes.Of(document);
            notes.Set(RecognitionField.Title, RecognitionNote.ByUser);
            notes.SaveTo(document);
            document.Title = title;
            document.UpdateDate = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
        }

        var answer = new UploadAnswer(
            batch.Items.Select(i => new UploadedDocument(i.Label, i.Result.Status.ToString().ToLowerInvariant(),
                i.Result.Status is IngestStatus.Created or IngestStatus.Duplicate ? i.Result.DocumentId : null)).ToList(),
            batch.Failed.Select(f => $"{f.Label}: {f.Reason}").ToList());
        return (answer, batch.Created > 0);
    }

    /// <summary>The public links of a document (its owner or an administrator, as on the document page).</summary>
    public async Task<List<ShareLinkItem>> ShareLinksAsync(long id, CancellationToken ct)
    {
        await SharedByOwnerAsync(id, ct);
        return (await _shareLinks.ListForDocumentAsync(id, ct)).Select(ShareItem).ToList();
    }

    /// <summary>A new public link of a document, until <see cref="ShareLinkInput.Expires"/> or for good.</summary>
    public async Task<ShareLinkItem> CreateShareLinkAsync(long id, ShareLinkInput? input, CancellationToken ct)
    {
        RequireWrite();
        await SharedByOwnerAsync(id, ct);
        var expires = input?.Expires is DateTime wanted ? DateTime.SpecifyKind(wanted.ToUniversalTime(), DateTimeKind.Utc) : (DateTime?)null;
        if (expires <= DateTime.UtcNow)
        {
            throw new ApiException(400, "expires", L("The link would have expired already: expires lies in the past."));
        }

        return ShareItem(await _shareLinks.CreateAsync(id, expires, ct));
    }

    /// <summary>Revokes a public link (the owner of its document or an administrator).</summary>
    public async Task RevokeShareLinkAsync(long linkId, CancellationToken ct)
    {
        RequireWrite();
        var link = await _db.ShareLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Id == linkId && l.UpdateState != UpdateState.Deleted, ct)
            ?? throw new ApiException(404, "id", L("There is no such share link (or you may not see it)."));
        await SharedByOwnerAsync(link.DocumentId, ct);
        await _shareLinks.RevokeAsync(linkId, ct);
    }

    /// <summary>The blocklist (administrators, as System → Blocklist): newest first.</summary>
    public async Task<List<BlockedItem>> BlocklistAsync(CancellationToken ct)
    {
        RequireAdmin();
        var entries = await _db.BlockedDocuments.AsNoTracking().OrderByDescending(b => b.CreateDate).ThenByDescending(b => b.Id).ToListAsync(ct);
        var ownerIds = entries.Where(b => b.OwnerId != null).Select(b => b.OwnerId!.Value).Distinct().ToList();
        var owners = await _db.Users.AsNoTracking().Where(u => ownerIds.Contains(u.Id))
            .Select(u => new NamedRef(u.Id, u.DisplayName != "" ? u.DisplayName : u.Username))
            .ToDictionaryAsync(u => u.Id, ct);
        return entries.Select(b => new BlockedItem(b.Id, b.Name, b.OriginalFileName, b.ContentHash,
            b.OwnerId is long owner && owners.TryGetValue(owner, out var named) ? named : null,
            DateTime.SpecifyKind(b.CreateDate, DateTimeKind.Utc))).ToList();
    }

    /// <summary>Takes an entry off the blocklist: the content may come in again (administrators).</summary>
    public async Task ReleaseAsync(long id, CancellationToken ct)
    {
        RequireAdmin();
        RequireWrite();
        var entry = await _db.BlockedDocuments.FirstOrDefaultAsync(b => b.Id == id, ct)
            ?? throw new ApiException(404, "id", L("There is no such entry on the blocklist."));
        _db.BlockedDocuments.Remove(entry);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Whether archive numbers are on and how they are written.</summary>
    public ArchiveNumbersInfo ArchiveNumbers()
    {
        var ranges = _barcodes.Ranges.Select(r => new NumberRangeInfo(r.Prefix, r.Name, r.Digits, r.Readable(0))).ToList();
        var standard = _barcodes.DefaultRange;
        return new ArchiveNumbersInfo(_config.ArchiveNumbersEnabled, standard.Readable(0), standard.Prefix, standard.Digits, ranges);
    }

    /// <summary>The next free archive number of a range (the default one without letters), as the document page offers it; a 409 while archive numbers are off.</summary>
    public async Task<NextArchiveNumber> NextArchiveNumberAsync(string? prefix, CancellationToken ct)
    {
        if (!_config.ArchiveNumbersEnabled)
        {
            throw new ApiException(409, "archiveNumbers", L("Archive numbers are switched off (System → Archive numbers)."));
        }

        var next = await _numbers.NextFreeAsync(RangePrefix("prefix", prefix), ct);
        return new NextArchiveNumber(next.Number, _barcodes.AsnReadable(next.Prefix, next.Number), next.Prefix);
    }

    /// <summary>The letters of a range as it writes them; null for none, a 400 at <paramref name="field"/> for letters no range has.</summary>
    private string? RangePrefix(string field, string? prefix)
        => string.IsNullOrWhiteSpace(prefix) ? null
            : _barcodes.FindRange(prefix)?.Prefix ?? throw new ApiException(400, field, L("There is no number range with the letters {0}.", prefix.Trim()));

    /// <summary>A document the person sees (404) and owns or administers (403): sharing it with the public is the owner's.</summary>
    private async Task SharedByOwnerAsync(long id, CancellationToken ct)
    {
        var document = await _db.Documents.AsNoTracking().AccessibleTo(_user)
            .FirstOrDefaultAsync(d => d.Id == id && d.UpdateState != UpdateState.Deleted, ct) ?? throw NotFound();
        if (!DocumentAccess.IsOwnerOrAdmin(document, _user.UserId, _user.IsAdmin))
        {
            throw new ApiException(403, string.Empty, L("Only the owner of a document (or an administrator) may share it."));
        }
    }

    private void RequireAdmin()
    {
        if (!_user.IsAdmin)
        {
            throw new ApiException(403, string.Empty, L("Only an administrator may do this."));
        }
    }

    private ShareLinkItem ShareItem(ShareLink link) => new(
        link.Id,
        $"{PublicBaseUrl()}/Share/{link.Token}",
        link.ExpiresAt is DateTime expires ? DateTime.SpecifyKind(expires, DateTimeKind.Utc) : null,
        DateTime.SpecifyKind(link.CreateDate, DateTimeKind.Utc));

    /// <summary>
    /// The address of MatPaper as a browser sees it: the public address in force (<c>MAT_PUBLIC_URL</c>, <c>MATPAPER_PUBLIC_URL</c>, System → Settings), else
    /// the address of this request – the document page builds its links from the address it was opened at.
    /// </summary>
    private string PublicBaseUrl()
    {
        if (InstanceSettingsService.PublicUrlOf(_config, _platform) is { } configured)
        {
            return configured.TrimEnd('/');
        }

        var request = _http.HttpContext?.Request;
        return request is null ? string.Empty : $"{request.Scheme}://{request.Host}{request.PathBase}";
    }

    /// <summary>The first value of a form field as a JSON string (null when empty, <c>none</c> or <c>0</c>: without one).</summary>
    private static System.Text.Json.JsonElement Element(StringValues values)
    {
        var value = PaperApi.Values(values).FirstOrDefault()?.Trim();
        return System.Text.Json.JsonSerializer.SerializeToElement(value is null or "0" || string.Equals(value, "none", StringComparison.OrdinalIgnoreCase) ? null : value);
    }

    private static bool Flag(StringValues values)
        => PaperApi.Values(values).FirstOrDefault()?.Trim().ToLowerInvariant() is "true" or "1" or "on" or "yes";
}
