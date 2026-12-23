using System.Text;
using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Search;
using MailKit.Security;
using MatPaper.Data;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace MatPaper.Services;

/// <summary>
/// What a rule gives to every document it brings in, whatever it reads from: whose it is, whether it waits in the inbox, and what it is filed under.
/// <paramref name="StorageLocationId"/> is only a location chosen in the rule itself, not the default one: a choice counts as given, a default does not.
/// </summary>
public sealed record ImportTarget(
    long TaskId,
    long? OwnerId,
    bool SkipInbox,
    bool IsCommon,
    long? StorageLocationId,
    long? RecipientId,
    long? CorrespondentId,
    long? DocumentTypeId,
    long? ProjectId,
    IReadOnlyList<long> TagIds)
{
    public ReviewState ReviewState => SkipInbox ? ReviewState.Reviewed : ReviewState.Pending;
}

/// <summary>What became of a mail, from good to bad.</summary>
public enum MailOutcome
{
    /// <summary>Everything in it was dealt with: it can be marked, moved or deleted.</summary>
    Done,

    /// <summary>Something in it cannot be read (a damaged archive): it stays as it is for a person to look at, but trying again would not help.</summary>
    Unreadable,

    /// <summary>Something could not be stored: it stays as it is and is tried again.</summary>
    NotStored
}

/// <summary>
/// Executes an <see cref="ImportTask"/>: pulls documents from a watched folder or a
/// mailbox (IMAP/POP3) and feeds each file into <see cref="DocumentIngestService"/>.
/// </summary>
public sealed class ImportRunner
{
    private readonly AppDbContext _db;
    private readonly DocumentIngestService _ingest;
    private readonly HtmlToPdfConverter _htmlToPdf;
    private readonly ConnectionService _connections;
    private readonly ILogger<ImportRunner> _logger;

    public ImportRunner(
        AppDbContext db,
        DocumentIngestService ingest,
        HtmlToPdfConverter htmlToPdf,
        ConnectionService connections,
        ILogger<ImportRunner> logger)
    {
        _db = db;
        _ingest = ingest;
        _htmlToPdf = htmlToPdf;
        _connections = connections;
        _logger = logger;
    }

    private StringBuilder? _liveLog;

    /// <summary>The run's log so far, readable while the run is still going (null before it starts).</summary>
    public string? LogSoFar()
    {
        try { return _liveLog?.ToString(); }
        catch (ArgumentOutOfRangeException) { return null; } // read while the run appended: next poll gets it
    }

    private StringBuilder StartLog() => _liveLog = new StringBuilder();

    public async Task<RunReport> RunAsync(ImportTask task, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);

        var target = await ResolveTargetAsync(task, ct).ConfigureAwait(false);
        if (target.SkipInbox && !await _db.StorageLocations.AnyAsync(s => s.UpdateState != UpdateState.Deleted, ct).ConfigureAwait(false))
        {
            return new RunReport(false, 0, "No storage location configured (required when skipping the inbox)");
        }

        return task.Type switch
        {
            ImportTaskType.Filesystem => await RunFilesystemAsync(task, target, ct).ConfigureAwait(false),
            ImportTaskType.Smb => await RunSmbAsync(task, target, ct).ConfigureAwait(false),
            ImportTaskType.Imap => await RunMailAsync(task, isPop3: false, target, ct).ConfigureAwait(false),
            ImportTaskType.Pop3 => await RunMailAsync(task, isPop3: true, target, ct).ConfigureAwait(false),
            _ => new RunReport(false, 0, $"Unsupported import type '{task.Type}'.")
        };
    }

    /// <summary>
    /// Reads out of the task what its documents get. Imported documents are owned by the user picked on the task, else by whoever created it, falling back
    /// to the first active administrator so they never end up ownerless. What was deleted since the rule was made is not given to anything.
    /// </summary>
    public async Task<ImportTarget> ResolveTargetAsync(ImportTask task, CancellationToken ct)
    {
        var settings = TaskSettingsJson.Read<CommonImportSettings>(task.SettingsJson);
        async Task<long?> StillThereAsync(long? id, IQueryable<long> ids)
            => id is long wanted && await ids.ContainsAsync(wanted, ct).ConfigureAwait(false) ? wanted : null;

        var tagIds = settings.TagIds ?? [];
        return new ImportTarget(
            task.Id,
            await ResolveOwnerIdAsync(task, settings.OwnerUserId, ct).ConfigureAwait(false),
            settings.SkipInbox,
            settings.IsCommon,
            await StillThereAsync(settings.StorageLocationId, _db.StorageLocations.Where(x => x.UpdateState != UpdateState.Deleted).Select(x => x.Id)).ConfigureAwait(false),
            await StillThereAsync(settings.RecipientId, _db.Recipients.Where(x => x.UpdateState != UpdateState.Deleted).Select(x => x.Id)).ConfigureAwait(false),
            await StillThereAsync(settings.CorrespondentId, _db.Correspondents.Where(x => x.UpdateState != UpdateState.Deleted).Select(x => x.Id)).ConfigureAwait(false),
            await StillThereAsync(settings.DocumentTypeId, _db.DocumentTypes.Where(x => x.UpdateState != UpdateState.Deleted).Select(x => x.Id)).ConfigureAwait(false),
            await StillThereAsync(settings.ProjectId, _db.Projects.Where(x => x.UpdateState != UpdateState.Deleted).Select(x => x.Id)).ConfigureAwait(false),
            await _db.Tags.Where(t => tagIds.Contains(t.Id) && t.UpdateState != UpdateState.Deleted).Select(t => t.Id).ToListAsync(ct).ConfigureAwait(false));
    }

    /// <summary>Hands one file to the ingest with everything the rule gives.</summary>
    private Task<IngestBatch> IngestAsync(
        Stream content, string fileName, ImportTarget target, DocumentOrigin origin, DocumentSource? source, CancellationToken ct,
        DocumentSidecar? sidecar = null, IReadOnlyCollection<string>? archiveExtensions = null)
        => _ingest.IngestFileAsync(
            content, fileName, target.StorageLocationId, target.CorrespondentId, target.DocumentTypeId, target.ProjectId, target.TagIds, target.OwnerId, ct,
            target.ReviewState, target.IsCommon, origin, target.TaskId, sidecar, archiveExtensions, target.RecipientId, source);

    /// <summary>The folder of a file below the watched one ("Firma A/2025"); null for a file that lies in the watched folder itself.</summary>
    private static DocumentSource? FolderSource(string pathBelow)
    {
        var path = pathBelow.Replace('\\', '/').Trim('/');
        var end = path.LastIndexOf('/');
        return end < 0 ? null : new DocumentSource(Path: path[..end]);
    }

    // ----- SMB / CIFS network share ----------------------------------------

    private async Task<RunReport> RunSmbAsync(ImportTask task, ImportTarget target, CancellationToken ct)
    {
        var settings = TaskSettingsJson.Read<SmbImportSettings>(task.SettingsJson);
        var share = await _connections.ResolveSmbAsync(settings, null, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(share.Host) || string.IsNullOrWhiteSpace(share.Share))
        {
            return new RunReport(false, 0, "SMB host or share not configured");
        }

        var log = StartLog();
        var count = 0;

        SmbSession session;
        try
        {
            session = SmbSession.Connect(share);
        }
        catch (Exception ex)
        {
            return new RunReport(false, 0, "SMB connection failed: " + ex.Message);
        }

        using (session)
        {
            IReadOnlyList<SmbEntry> files;
            try
            {
                files = session.ListEntries(settings.Path, settings.Pattern, settings.Recursive);
            }
            catch (Exception ex)
            {
                return new RunReport(false, 0, "SMB listing failed: " + ex.Message);
            }

            var cutoff = ImportSync.Cutoff(settings.LookbackMode, settings.LookbackDays, settings.LookbackDate, DateTime.UtcNow);
            var state = ImportSync.Load(task);
            var known = new HashSet<string>(state.Seen, StringComparer.Ordinal);
            var keep = new HashSet<string>(StringComparer.Ordinal);
            var skipped = 0;
            var leavesFile = string.IsNullOrWhiteSpace(settings.PostAction) || settings.PostAction.Equals("none", StringComparison.OrdinalIgnoreCase);
            var root = (settings.Path ?? string.Empty).Replace('/', '\\').Trim('\\') + "\\";

            foreach (var entry in files)
            {
                ct.ThrowIfCancellationRequested();

                var file = entry.Path;
                var fileName = file.Contains('\\') ? file[(file.LastIndexOf('\\') + 1)..] : file;

                // Metadata files and the XML of an XRechnung PDF belong to the file they are named after.
                if (file.EndsWith(DocumentStorageService.MetadataCompanion, StringComparison.OrdinalIgnoreCase)
                    || (file.EndsWith(DocumentStorageService.XmlCompanion, StringComparison.OrdinalIgnoreCase)
                        && session.FileExists(file[..^DocumentStorageService.XmlCompanion.Length])))
                {
                    continue;
                }

                if (cutoff is DateTime since && entry.ModifiedUtc < since)
                {
                    skipped++;
                    continue;
                }

                var fingerprint = ImportSync.Fingerprint(file, entry.Size, entry.ModifiedUtc);
                if (known.Contains(fingerprint))
                {
                    keep.Add(fingerprint);
                    skipped++;
                    continue;
                }

                try
                {
                    var bytes = session.ReadAllBytes(file);
                    var sidecar = session.FileExists(file + DocumentStorageService.MetadataCompanion)
                        ? DocumentSidecar.TryParse(session.ReadAllBytes(file + DocumentStorageService.MetadataCompanion))
                        : null;
                    await using var stream = new MemoryStream(bytes);
                    var below = file.TrimStart('\\');
                    var source = FolderSource(below.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? below[root.Length..] : below);
                    var batch = await IngestAsync(stream, fileName, target, DocumentOrigin.ImportFolder, source, ct, sidecar).ConfigureAwait(false);

                    count += batch.Created;
                    LogBatch(log, batch, "Imported", "Skipped");
                    if (batch.Outcome == IngestOutcome.Done)
                    {
                        ApplySmbPostAction(session, settings, file, log);
                    }

                    // What could not be stored or read is tried again next time; a file with nothing to import in it (an archive
                    // without documents, a scan of separator sheets only) is remembered even when files are removed, but never removed.
                    if ((leavesFile && batch.Outcome != IngestOutcome.Incomplete) || batch.Outcome == IngestOutcome.NothingToImport) { keep.Add(fingerprint); }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to import SMB file '{File}'.", file);
                    log.AppendLine($"Error ({fileName}): {ex.Message}");
                }

                if (LimitReached(count, settings.MaxPerRun, log)) { break; }
            }

            state.Seen = keep.ToList();
            await ImportSync.SaveAsync(_db, task.Id, state).ConfigureAwait(false);
            if (skipped > 0)
            {
                log.AppendLine($"{skipped} file(s) skipped (unchanged since an earlier run or older than the chosen period).");
            }
        }

        log.AppendLine($"Done. {count} document(s) imported.");
        return new RunReport(true, count, log.ToString());
    }

    private static void ApplySmbPostAction(SmbSession session, SmbImportSettings settings, string file, StringBuilder log)
    {
        // The companions of a file (metadata, XRechnung XML) follow it.
        foreach (var suffix in new[] { DocumentStorageService.MetadataCompanion, DocumentStorageService.XmlCompanion })
        {
            if (settings.PostAction is not ("delete" or "move") || !session.FileExists(file + suffix))
            {
                continue;
            }

            if (settings.PostAction == "delete")
            {
                session.TryDelete(file + suffix);
            }
            else if (!string.IsNullOrWhiteSpace(settings.MoveToPath))
            {
                session.TryMove(file + suffix, settings.MoveToPath!, out _);
            }
        }

        if (settings.PostAction == "delete")
        {
            if (!session.TryDelete(file))
            {
                log.AppendLine($"Could not delete on the share: {file}");
            }
        }
        else if (settings.PostAction == "move" && !string.IsNullOrWhiteSpace(settings.MoveToPath))
        {
            // A file left behind would be picked up (and skipped as a duplicate) on every
            // following run, so report it instead of failing silently.
            if (!session.TryMove(file, settings.MoveToPath!, out var error))
            {
                log.AppendLine($"Could not move on the share: {file} ({error})");
            }
        }
    }

    public async Task<(bool Ok, string Message)> TestSmbConnectionAsync(
        SmbImportSettings settings, string? plaintextPasswordOverride, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            var share = await _connections.ResolveSmbAsync(settings, plaintextPasswordOverride, ct).ConfigureAwait(false);
            using var session = SmbSession.Connect(share);
            return (true, "Connected to the share.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private async Task<long?> ResolveOwnerIdAsync(ImportTask task, long? preferredUserId, CancellationToken ct)
    {
        if (preferredUserId is { } preferred)
        {
            var preferredActive = await _db.Users
                .AsNoTracking()
                .AnyAsync(u => u.Id == preferred && u.IsActive, ct)
                .ConfigureAwait(false);
            if (preferredActive)
            {
                return preferred;
            }
        }

        if (task.CreateUserId is { } creator)
        {
            var stillActive = await _db.Users
                .AsNoTracking()
                .AnyAsync(u => u.Id == creator && u.IsActive, ct)
                .ConfigureAwait(false);
            if (stillActive)
            {
                return creator;
            }
        }

        return await _db.Users
            .AsNoTracking()
            .Where(u => u.IsActive && u.Role != null && u.Role.Name == "Admin")
            .OrderBy(u => u.Id)
            .Select(u => (long?)u.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    // ----- Filesystem -------------------------------------------------------

    private async Task<RunReport> RunFilesystemAsync(ImportTask task, ImportTarget target, CancellationToken ct)
    {
        var settings = TaskSettingsJson.Read<FilesystemImportSettings>(task.SettingsJson);

        if (string.IsNullOrWhiteSpace(settings.SourcePath) || !Directory.Exists(settings.SourcePath))
        {
            return new RunReport(false, 0, "Source folder not found");
        }

        var log = StartLog();
        var count = 0;

        var searchOption = settings.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var pattern = string.IsNullOrWhiteSpace(settings.Pattern) ? "*" : settings.Pattern;

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(settings.SourcePath, pattern, searchOption);
        }
        catch (Exception ex)
        {
            return new RunReport(false, 0, $"Could not enumerate source folder: {ex.Message}");
        }

        var cutoff = ImportSync.Cutoff(settings.LookbackMode, settings.LookbackDays, settings.LookbackDate, DateTime.UtcNow);
        var state = ImportSync.Load(task);
        var known = new HashSet<string>(state.Seen, StringComparer.Ordinal);
        var keep = new HashSet<string>(StringComparer.Ordinal);
        var skipped = 0;
        var leavesFile = string.IsNullOrWhiteSpace(settings.PostAction) || settings.PostAction.Equals("none", StringComparison.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();

            var fileName = Path.GetFileName(file);
            if (file.EndsWith(DocumentStorageService.MetadataCompanion, StringComparison.OrdinalIgnoreCase)
                || (file.EndsWith(DocumentStorageService.XmlCompanion, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(file[..^DocumentStorageService.XmlCompanion.Length])))
            {
                continue; // belongs to the file it is named after
            }

            try
            {
                // Unchanged since a run that handled it: skip without reading it again.
                var info = new FileInfo(file);
                if (cutoff is DateTime since && info.LastWriteTimeUtc < since)
                {
                    skipped++;
                    continue;
                }

                var fingerprint = ImportSync.Fingerprint(file, info.Length, info.LastWriteTimeUtc);
                if (known.Contains(fingerprint))
                {
                    keep.Add(fingerprint);
                    skipped++;
                    continue;
                }

                var sidecarFile = file + DocumentStorageService.MetadataCompanion;
                var sidecar = File.Exists(sidecarFile) ? DocumentSidecar.TryParse(await File.ReadAllBytesAsync(sidecarFile, ct).ConfigureAwait(false)) : null;

                IngestBatch batch;
                await using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var source = FolderSource(Path.GetRelativePath(settings.SourcePath, file));
                    batch = await IngestAsync(stream, fileName, target, DocumentOrigin.ImportFolder, source, ct, sidecar).ConfigureAwait(false);
                }

                count += batch.Created;
                LogBatch(log, batch, "Imported", "Skipped");
                if (batch.Outcome == IngestOutcome.Done)
                {
                    ApplyFilesystemPostAction(settings, file, log);
                }

                // What could not be stored or read is tried again next time; a file with nothing to import in it (an archive
                // without documents, a scan of separator sheets only) is remembered even when files are removed, but never removed.
                if ((leavesFile && batch.Outcome != IngestOutcome.Incomplete) || batch.Outcome == IngestOutcome.NothingToImport) { keep.Add(fingerprint); }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to import file '{File}'.", file);
                log.AppendLine($"Error ({fileName}): {ex.Message}");
            }

            if (LimitReached(count, settings.MaxPerRun, log)) { break; }
        }

        state.Seen = keep.ToList();
        await ImportSync.SaveAsync(_db, task.Id, state).ConfigureAwait(false);
        if (skipped > 0)
        {
            log.AppendLine($"{skipped} file(s) skipped (unchanged since an earlier run or older than the chosen period).");
        }

        log.AppendLine($"Done. {count} document(s) imported.");
        return new RunReport(true, count, log.ToString());
    }

    private void ApplyFilesystemPostAction(FilesystemImportSettings settings, string file, StringBuilder log)
    {
        try
        {
            // The companions of a file (metadata, XRechnung XML) follow it.
            foreach (var suffix in new[] { DocumentStorageService.MetadataCompanion, DocumentStorageService.XmlCompanion })
            {
                if (!File.Exists(file + suffix))
                {
                    continue;
                }

                switch (settings.PostAction?.ToLowerInvariant())
                {
                    case "delete":
                        File.Delete(file + suffix);
                        break;
                    case "move" when !string.IsNullOrWhiteSpace(settings.MoveToPath):
                        MoveFile(file + suffix, settings.MoveToPath, log);
                        break;
                }
            }

            switch (settings.PostAction?.ToLowerInvariant())
            {
                case "delete":
                    File.Delete(file);
                    break;
                case "move":
                    MoveFile(file, settings.MoveToPath, log);
                    break;
                default:
                    // "none" (or unknown) -> leave the file in place.
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Post action '{Action}' failed for '{File}'.", settings.PostAction, file);
            log.AppendLine($"Post-action failed ({Path.GetFileName(file)}): {ex.Message}");
        }
    }

    private static void MoveFile(string file, string? moveToPath, StringBuilder log)
    {
        if (string.IsNullOrWhiteSpace(moveToPath))
        {
            log.AppendLine($"Move skipped (no target) for {Path.GetFileName(file)}.");
            return;
        }

        Directory.CreateDirectory(moveToPath);

        var fileName = Path.GetFileName(file);
        var destination = Path.Combine(moveToPath, fileName);

        if (File.Exists(destination))
        {
            var stem = Path.GetFileNameWithoutExtension(fileName);
            var ext = Path.GetExtension(fileName);
            var suffix = 1;
            do
            {
                destination = Path.Combine(moveToPath, $"{stem}_{suffix}{ext}");
                suffix++;
            }
            while (File.Exists(destination));
        }

        File.Move(file, destination);
    }

    // ----- Mail (IMAP / POP3) ----------------------------------------------

    /// <summary>
    /// A mailbox connection that a group run opens once and hands to every rule of the group: one connect and one
    /// sign-in instead of one per rule. Each rule still filters on the server with its own search.
    /// </summary>
    public sealed class SharedImapSession : IAsyncDisposable
    {
        internal SharedImapSession(ImapClient client) => Client = client;

        internal ImapClient Client { get; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (Client.IsConnected)
                {
                    await Client.DisconnectAsync(true).ConfigureAwait(false);
                }
            }
            catch
            {
                // closing is best effort
            }

            Client.Dispose();
        }
    }

    /// <summary>When set, IMAP rules use this connection instead of opening their own.</summary>
    public SharedImapSession? SharedImap { get; set; }

    /// <summary>Connects and signs in once for the mailbox the given (group) rule reads from.</summary>
    public async Task<SharedImapSession> OpenSharedImapAsync(ImportTask rule, CancellationToken ct)
    {
        var settings = TaskSettingsJson.Read<MailImportSettings>(rule.SettingsJson);
        var mail = await _connections.ResolveMailAsync(settings, ct).ConfigureAwait(false);
        var client = new ImapClient();
        try
        {
            await client.ConnectAsync(mail.Host, mail.Port, SecureOption(mail.UseSsl), ct).ConfigureAwait(false);
            await _connections.AuthenticateAsync(client, mail, ct).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }

        return new SharedImapSession(client);
    }

    /// <summary>After this many new messages in a row that could not be stored a run gives up for now.</summary>
    private const int MaxFailedInARow = 5;

    /// <summary>True (and says so in the log) once a run has imported as many documents as the rule allows.</summary>
    private static bool LimitReached(int count, int max, StringBuilder log)
    {
        if (max <= 0 || count < max) { return false; }
        log.AppendLine($"Limit reached: {count} document(s) imported (at most {max} per run). The next run continues from here.");
        return true;
    }

    private async Task<RunReport> RunMailAsync(ImportTask task, bool isPop3, ImportTarget target, CancellationToken ct)
    {
        var settings = TaskSettingsJson.Read<MailImportSettings>(task.SettingsJson);

        var mail = await _connections.ResolveMailAsync(settings, ct).ConfigureAwait(false);
        var senderRegex = CompileRegex(settings.SenderRegex);
        var subjectRegex = CompileRegex(settings.SubjectRegex);

        var log = StartLog();
        var count = 0;

        try
        {
            count = isPop3
                ? await RunPop3Async(task, settings, mail, senderRegex, subjectRegex, target, log, ct).ConfigureAwait(false)
                : await RunImapAsync(task, settings, mail, senderRegex, subjectRegex, target, log, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Mail import for task {TaskId} failed.", task.Id);
            return new RunReport(false, count, "Mail import failed: " + ex.Message);
        }

        log.AppendLine($"Done. {count} attachment(s) imported.");
        return new RunReport(true, count, log.ToString());
    }

    private async Task<int> RunImapAsync(
        ImportTask task,
        MailImportSettings settings,
        ResolvedMail mail,
        Regex? senderRegex,
        Regex? subjectRegex,
        ImportTarget target,
        StringBuilder log,
        CancellationToken ct)
    {
        var count = 0;
        // Inside a group run the connection is shared (and closed by the group); alone the rule opens its own.
        var ownClient = SharedImap is null ? new ImapClient() : null;
        var client = SharedImap?.Client ?? ownClient!;
        try
        {
            if (ownClient is not null)
            {
                await client.ConnectAsync(mail.Host, mail.Port, SecureOption(mail.UseSsl), ct).ConfigureAwait(false);
                await _connections.AuthenticateAsync(client, mail, ct).ConfigureAwait(false);
            }

            var folderName = string.IsNullOrWhiteSpace(settings.Folder) ? "INBOX" : settings.Folder;
            var folder = string.Equals(folderName, "INBOX", StringComparison.OrdinalIgnoreCase)
                ? client.Inbox
                : await client.GetFolderAsync(folderName, ct).ConfigureAwait(false);

            await folder.OpenAsync(FolderAccess.ReadWrite, ct).ConfigureAwait(false);

            var cutoff = ImportSync.Cutoff(settings.LookbackMode, settings.LookbackDays, settings.LookbackDate, DateTime.UtcNow);
            var state = ImportSync.Load(task);
            var resume = state.UidValidity == folder.UidValidity && state.LastUid > 0;
            var retry = resume ? state.Retry.ToHashSet() : [];

            // Only what is new: UIDs above the last one handled (and those that could not be stored then), and not older than the lookback.
            var query = ServerFilter(settings, client);
            if (cutoff is DateTime since)
            {
                query = query.And(SearchQuery.DeliveredAfter(since.Date));
            }
            if (resume)
            {
                SearchQuery open = SearchQuery.Uids(new UniqueIdRange(new UniqueId((uint)(state.LastUid + 1)), UniqueId.MaxValue));
                query = query.And(retry.Count == 0 ? open : open.Or(SearchQuery.Uids(retry.Select(id => new UniqueId(id)).ToList())));
            }

            // "UID n:*" with n above the highest UID still returns the LAST message (RFC 3501 treats
            // the range as n:max in either order), so anything not above the stored UID is dropped.
            log.AppendLine("Searching the mailbox ...");
            var found = await folder.SearchAsync(query, ct).ConfigureAwait(false);
            IList<UniqueId> uids = resume ? found.Where(u => u.Id > state.LastUid || retry.Contains(u.Id)).ToList() : found;
            retry.IntersectWith(uids.Select(u => u.Id)); // one that is gone, or read by now, is not waited for
            log.AppendLine(resume
                ? $"Continuing after message {state.LastUid}: {uids.Count - retry.Count} new message(s)" + (retry.Count > 0 ? $", {retry.Count} to try again." : ".")
                : $"No earlier position stored: {uids.Count} message(s) to check.");

            // Headers first (envelope only, no body): a mailbox with thousands of mails should not
            // be downloaded just to find the few that match. They are read a chunk at a time, only as far
            // as the run gets: with a limit per run the rest of the mailbox is not looked at at all.
            var wanted = new HashSet<uint>();
            var headersRead = 0;
            var headerChunk = settings.MaxPerRun > 0 ? Math.Clamp(settings.MaxPerRun * 3, 10, 200) : 200;

            async Task ReadHeadersUpToAsync(int index)
            {
                while (headersRead <= index && headersRead < uids.Count)
                {
                    ct.ThrowIfCancellationRequested();
                    var chunk = uids.Skip(headersRead).Take(headerChunk).ToList();
                    var summaries = await folder.FetchAsync(chunk, MessageSummaryItems.Envelope, ct).ConfigureAwait(false);
                    foreach (var summary in summaries)
                    {
                        var env = summary.Envelope;
                        if (HeadersMatch(env?.From?.ToString() ?? string.Empty, env?.To?.ToString() ?? string.Empty,
                            env?.Subject ?? string.Empty, settings, senderRegex, subjectRegex))
                        {
                            wanted.Add(summary.UniqueId.Id);
                        }
                    }

                    headersRead += chunk.Count;
                    log.AppendLine($"Read headers of {headersRead} of {uids.Count} message(s): {wanted.Count} match.");
                }
            }

            var post = MailPostActions.Parse(settings.PostAction);
            var moveDest = post.Move ? GetOrCreateFolder(client, settings.MoveToFolder) : null;

            // The position only advances past messages that were looked at to the end, and what could not
            // be stored of those is noted to be tried again; both are saved even when the run is cut short.
            long lastDone = resume ? state.LastUid : 0;
            var failedInARow = 0;
            try
            {
                var checkedCount = 0;
                for (var uidIndex = 0; uidIndex < uids.Count; uidIndex++)
                {
                    var uid = uids[uidIndex];
                    ct.ThrowIfCancellationRequested();
                    await ReadHeadersUpToAsync(uidIndex).ConfigureAwait(false);
                    if (++checkedCount % 25 == 0)
                    {
                        log.AppendLine($"Checked {checkedCount} of {uids.Count} message(s) ...");
                    }

                    if (!wanted.Contains(uid.Id))
                    {
                        retry.Remove(uid.Id);
                        lastDone = Math.Max(lastDone, uid.Id);
                        continue;
                    }

                    var message = await folder.GetMessageAsync(uid, ct).ConfigureAwait(false);
                    if (!MessageMatches(message, settings, senderRegex, subjectRegex))
                    {
                        retry.Remove(uid.Id);
                        lastDone = Math.Max(lastDone, uid.Id);
                        continue;
                    }

                    var (created, outcome) = await ImportMessageAsync(message, settings, target, mail.Username, log, ct).ConfigureAwait(false);
                    count += created;
                    if (outcome != MailOutcome.Done)
                    {
                        if (outcome == MailOutcome.NotStored)
                        {
                            // Nothing can be stored at the moment (the disk is full, the share is away): there is no point in reading the whole mailbox.
                            retry.Add(uid.Id);
                            failedInARow += uid.Id > lastDone ? 1 : 0;
                        }
                        else
                        {
                            retry.Remove(uid.Id);
                        }

                        lastDone = Math.Max(lastDone, uid.Id);
                        if (failedInARow >= MaxFailedInARow)
                        {
                            log.AppendLine($"{failedInARow} messages in a row could not be stored, so the run stops here. The next one tries them again.");
                            break;
                        }

                        if (LimitReached(count, settings.MaxPerRun, log)) { break; }
                        continue;
                    }

                    failedInARow = 0;
                    var flags = MessageFlags.None;
                    if (post.MarkSeen) { flags |= MessageFlags.Seen; }
                    if (post.Flag) { flags |= MessageFlags.Flagged; }
                    if (post.Delete) { flags |= MessageFlags.Deleted; }
                    if (flags != MessageFlags.None)
                    {
                        await folder.AddFlagsAsync(uid, flags, silent: true, ct).ConfigureAwait(false);
                    }

                    if (moveDest is not null)
                    {
                        await folder.MoveToAsync(uid, moveDest, ct).ConfigureAwait(false);
                    }

                    retry.Remove(uid.Id);
                    lastDone = Math.Max(lastDone, uid.Id);
                    if (LimitReached(count, settings.MaxPerRun, log)) { break; }
                }
            }
            finally
            {
                if (lastDone > 0)
                {
                    state.UidValidity = folder.UidValidity;
                    state.LastUid = lastDone;
                    state.Retry = retry.Order().ToList();
                    await ImportSync.SaveAsync(_db, task.Id, state).ConfigureAwait(false);
                }
            }

            if (post.Delete)
            {
                await folder.ExpungeAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (ownClient is not null)
            {
                if (ownClient.IsConnected)
                {
                    await ownClient.DisconnectAsync(true, ct).ConfigureAwait(false);
                }

                ownClient.Dispose();
            }
        }

        return count;
    }

    private async Task<int> RunPop3Async(
        ImportTask task,
        MailImportSettings settings,
        ResolvedMail mail,
        Regex? senderRegex,
        Regex? subjectRegex,
        ImportTarget target,
        StringBuilder log,
        CancellationToken ct)
    {
        var count = 0;
        using var client = new Pop3Client();
        try
        {
            await client.ConnectAsync(mail.Host, mail.Port, SecureOption(mail.UseSsl), ct).ConfigureAwait(false);
            await _connections.AuthenticateAsync(client, mail, ct).ConfigureAwait(false);

            var post = MailPostActions.Parse(settings.PostAction);
            var total = client.Count;

            // POP3 has no folder positions, but every message has a stable UIDL: remember the
            // ones already handled and skip them. Only UIDLs still on the server are kept.
            var cutoff = ImportSync.Cutoff(settings.LookbackMode, settings.LookbackDays, settings.LookbackDate, DateTime.UtcNow);
            var state = ImportSync.Load(task);
            var known = new HashSet<string>(state.Seen, StringComparer.Ordinal);
            var handled = new HashSet<string>(StringComparer.Ordinal);
            var uidls = total > 0 ? await client.GetMessageUidsAsync(ct).ConfigureAwait(false) : new List<string>();
            var skipped = 0;

            try
            {
                for (var index = 0; index < total; index++)
                {
                    ct.ThrowIfCancellationRequested();

                    var id = index < uidls.Count ? uidls[index] : null;
                    if (id is not null && known.Contains(id))
                    {
                        handled.Add(id);
                        skipped++;
                        continue;
                    }

                    if (cutoff is DateTime since)
                    {
                        // The headers alone are enough to see how old a message is.
                        var headers = await client.GetMessageHeadersAsync(index, ct).ConfigureAwait(false);
                        var dateText = headers[HeaderId.Date];
                        if (dateText is not null && MimeKit.Utils.DateUtils.TryParse(dateText, out var sent) && sent.UtcDateTime < since)
                        {
                            if (id is not null) { handled.Add(id); }
                            skipped++;
                            continue;
                        }
                    }

                    var message = await client.GetMessageAsync(index, ct).ConfigureAwait(false);
                    if (!MessageMatches(message, settings, senderRegex, subjectRegex))
                    {
                        if (id is not null) { handled.Add(id); }
                        continue;
                    }

                    var (created, outcome) = await ImportMessageAsync(message, settings, target, mail.Username, log, ct).ConfigureAwait(false);
                    count += created;
                    if (post.Delete && outcome == MailOutcome.Done)
                    {
                        await client.DeleteMessageAsync(index, ct).ConfigureAwait(false);
                    }

                    if (id is not null && outcome != MailOutcome.NotStored) { handled.Add(id); } // else it is tried again
                    if (LimitReached(count, settings.MaxPerRun, log)) { break; }
                }
            }
            finally
            {
                handled.UnionWith(known.Intersect(uidls)); // the limit can end a run before it came by them
                state.Seen = handled.ToList();
                await ImportSync.SaveAsync(_db, task.Id, state).ConfigureAwait(false);
                if (skipped > 0)
                {
                    log.AppendLine($"{skipped} message(s) skipped (already handled or older than the chosen period).");
                }
            }
        }
        finally
        {
            if (client.IsConnected)
            {
                await client.DisconnectAsync(true, ct).ConfigureAwait(false);
            }
        }

        return count;
    }

    /// <summary>
    /// Imports the files of one message (its own and those of the mails attached to it) and, when the rule says so, its text as a PDF. Nothing is thrown for
    /// a file that fails: the outcome tells whether the message is dealt with.
    /// </summary>
    /// <param name="mailbox">The sign-in of the mailbox: the address a blind copy or a mailing list went to.</param>
    public async Task<(int Created, MailOutcome Outcome)> ImportMessageAsync(
        MimeMessage message, MailImportSettings settings, ImportTarget target, string? mailbox, StringBuilder log, CancellationToken ct)
    {
        var count = 0;
        var outcome = MailOutcome.Done;
        void Worst(MailOutcome other) => outcome = (MailOutcome)Math.Max((int)outcome, (int)other);

        var extensions = ParseExtensions(settings.AttachmentExtensions);
        foreach (var file in MailReader.Files(message, extensions))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var buffer = new MemoryStream();
                if (file.Part is MessagePart { Message: { } attached })
                {
                    await attached.WriteToAsync(buffer, ct).ConfigureAwait(false);
                }
                else if (file.Part is MimePart { Content: { } content })
                {
                    await content.DecodeToAsync(buffer, ct).ConfigureAwait(false);
                }
                else
                {
                    continue;
                }

                buffer.Position = 0;

                // A .zip attachment (when the rule lists ".zip") is opened; the files in it count as documents
                // when their type is in the same list.
                var batch = await IngestAsync(
                    buffer, file.Name, target, DocumentOrigin.Mail, MailReader.SourceOf(file.Message, message, mailbox), ct, archiveExtensions: extensions).ConfigureAwait(false);

                count += batch.Created;
                LogBatch(log, batch, "Imported attachment", "Skipped attachment");
                if (batch.Outcome == IngestOutcome.Incomplete)
                {
                    Worst(batch.NoStorage == 0 && batch.Failed.All(f => DocumentArchive.IsProblem(f.Reason)) ? MailOutcome.Unreadable : MailOutcome.NotStored);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to import attachment '{FileName}'.", file.Name);
                log.AppendLine($"Error ({file.Name}): {ex.Message}");
                Worst(MailOutcome.NotStored);
            }
        }

        if (settings.ImportBodyAsPdf)
        {
            foreach (var inner in MailReader.Messages(message))
            {
                ct.ThrowIfCancellationRequested();
                var (created, bodyOutcome) = await ImportBodyAsPdfAsync(inner, message, target, mailbox, log, ct).ConfigureAwait(false);
                count += created ? 1 : 0;
                Worst(bodyOutcome);
            }
        }

        if (outcome != MailOutcome.Done)
        {
            log.AppendLine($"The message stays in the mailbox as it is{(outcome == MailOutcome.NotStored ? " and is tried again" : string.Empty)}: {message.Subject}");
        }

        return (count, outcome);
    }

    private async Task<(bool Created, MailOutcome Outcome)> ImportBodyAsPdfAsync(
        MimeMessage message, MimeMessage mail, ImportTarget target, string? mailbox, StringBuilder log, CancellationToken ct)
    {
        var body = message.HtmlBody ?? message.TextBody ?? string.Empty;
        if (string.IsNullOrWhiteSpace(body) && message.BodyParts.OfType<MessagePart>().Any())
        {
            return (false, MailOutcome.Done); // forwarded without a word: what it says is in the mail attached to it
        }

        var subject = string.IsNullOrWhiteSpace(message.Subject) ? "E-Mail" : message.Subject;
        byte[] pdf;
        try
        {
            pdf = _htmlToPdf.Convert(body, subject, message.From.ToString(), message.To.ToString(), message.Date);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The text of a message could not be made a PDF.");
            log.AppendLine("Mail body -> PDF failed: " + ex.Message);
            return (false, MailOutcome.Unreadable);
        }

        try
        {
            var fileName = MailReader.SafeFileName(subject) + ".pdf";
            await using var stream = new MemoryStream(pdf);
            var result = await _ingest.IngestAsync(
                stream, fileName, target.StorageLocationId, target.CorrespondentId, target.DocumentTypeId, target.ProjectId, target.TagIds, target.OwnerId, ct,
                target.ReviewState, target.IsCommon, DocumentOrigin.Mail, target.TaskId,
                knownContentHash: MailReader.ContentHash(message, body),
                recipientId: target.RecipientId, source: MailReader.SourceOf(message, mail, mailbox)).ConfigureAwait(false);

            if (result.Status == IngestStatus.Created)
            {
                log.AppendLine("Imported mail body as PDF: " + fileName);
            }
            else if (result.IsTagged)
            {
                log.AppendLine("Skipped (duplicate, got the tags of the rule): " + fileName);
            }

            return (result.Status == IngestStatus.Created, result.Status == IngestStatus.NoStorage ? MailOutcome.NotStored : MailOutcome.Done);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The text of a message could not be stored.");
            log.AppendLine("Mail body -> PDF failed: " + ex.Message);
            return (false, MailOutcome.NotStored);
        }
    }

    /// <summary>
    /// The log lines of one file: what became of it, or - for an archive - of each document in it, then what could not
    /// be read and how many entries were no documents.
    /// </summary>
    private static void LogBatch(StringBuilder log, IngestBatch batch, string imported, string skipped)
    {
        foreach (var item in batch.Items)
        {
            switch (item.Result.Status)
            {
                case IngestStatus.Created:
                    log.AppendLine($"{imported}: {item.Label}{NumberNote(item.Result)}");
                    break;
                case IngestStatus.Blocked:
                    log.AppendLine($"{skipped} (on the blocklist): {item.Label}");
                    break;
                case IngestStatus.Duplicate:
                    log.AppendLine($"{skipped} (duplicate{(item.Result.IsTagged ? ", got the tags of the rule" : string.Empty)}): {item.Label}");
                    break;
                case IngestStatus.NoStorage:
                    log.AppendLine($"{skipped} (no storage): {item.Label}");
                    break;
            }
        }

        foreach (var (label, reason) in batch.Failed)
        {
            log.AppendLine($"Error ({label}): {reason}");
        }

        if (batch.FromArchive && batch.Skipped.Count > 0)
        {
            log.AppendLine($"{batch.Skipped.Count} file(s) in the archive are no documents and were left out.");
        }
        else
        {
            // a file that is no archive: why nothing was made of it (e.g. nothing but separator sheets)
            foreach (var (label, reason) in batch.Skipped)
            {
                log.AppendLine($"{skipped} ({reason}): {label}");
            }
        }
    }

    /// <summary>What the log says about the archive number of an imported document: the one it got, or why it did not get the one on its paper.</summary>
    private static string NumberNote(IngestResult result)
        => result.RefusedNumber is { } refused ? $" (archive number {refused} belongs to another document - filed without a number)"
            : result.ArchiveNumber is { } number ? $" (archive number {number})"
            : string.Empty;

    // ----- Connection test --------------------------------------------------

    public async Task<(bool Ok, string Message)> TestMailConnectionAsync(
        MailImportSettings settings,
        bool isPop3,
        string? plaintextPasswordOverride,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var mail = await _connections.ResolveMailAsync(settings, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(plaintextPasswordOverride) && mail.Connection is null)
        {
            mail = mail with { Password = plaintextPasswordOverride };
        }

        if (isPop3)
        {
            using var client = new Pop3Client();
            try
            {
                await client.ConnectAsync(mail.Host, mail.Port, SecureOption(mail.UseSsl), ct).ConfigureAwait(false);
                await _connections.AuthenticateAsync(client, mail, ct).ConfigureAwait(false);
                return (true, "Connected and authenticated.");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
            finally
            {
                if (client.IsConnected)
                {
                    await client.DisconnectAsync(true, ct).ConfigureAwait(false);
                }
            }
        }

        using var imap = new ImapClient();
        try
        {
            await imap.ConnectAsync(mail.Host, mail.Port, SecureOption(mail.UseSsl), ct).ConfigureAwait(false);
            await _connections.AuthenticateAsync(imap, mail, ct).ConfigureAwait(false);
            return (true, "Connected and authenticated.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            if (imap.IsConnected)
            {
                await imap.DisconnectAsync(true, ct).ConfigureAwait(false);
            }
        }
    }

    // ----- Helpers ----------------------------------------------------------

    internal static SecureSocketOptions SecureOption(bool useSsl)
        => useSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable;

    /// <summary>Compiles a user-supplied filter pattern. The timeout keeps a pathological
    /// expression from pinning a thread (the wizard preview runs these in a request).</summary>
    internal static Regex? CompileRegex(string? pattern)
        => string.IsNullOrWhiteSpace(pattern)
            ? null
            : new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static bool MessageMatches(MimeMessage message, MailImportSettings settings, Regex? senderRegex, Regex? subjectRegex)
        => HeadersMatch(
            message.From?.ToString() ?? string.Empty,
            message.To?.ToString() ?? string.Empty,
            message.Subject ?? string.Empty,
            settings, senderRegex, subjectRegex);

    /// <summary>
    /// The From/To/Subject "contains" filters as an IMAP SEARCH, so the server returns only the
    /// candidates instead of every message in the folder. Several words in one filter are
    /// alternatives (OR), the filters themselves must all hold (AND) - the same rule
    /// <see cref="HeadersMatch"/> applies afterwards as the safety net. Regex filters stay local.
    /// </summary>
    internal static SearchQuery ServerFilter(MailImportSettings settings, ImapClient client)
    {
        // Unread is a flag the server keeps, so it is asked on the server whatever the other filters do.
        var query = settings.OnlyUnread ? SearchQuery.NotSeen : SearchQuery.All;

        // Gmail matches whole words only ("Rechnung" misses "Rechnungen", "vodafone" misses
        // "x@kunde.vodafone.de"), so a server filter would drop mails the local check keeps.
        var where = settings.FilterWhere?.ToLowerInvariant();
        if (where == "local" || (where != "server" && client.Capabilities.HasFlag(ImapCapabilities.GMailExt1)))
        {
            return query;
        }

        query = AndAny(query, settings.FromFilter, SearchQuery.FromContains);
        query = AndAny(query, settings.ToFilter, SearchQuery.ToContains);
        query = AndAny(query, settings.SubjectFilter, SearchQuery.SubjectContains);
        return query;
    }

    private static SearchQuery AndAny(SearchQuery query, string? filter, Func<string, SearchQuery> contains)
    {
        SearchQuery? any = null;
        foreach (var word in (filter ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            any = any is null ? contains(word) : any.Or(contains(word));
        }
        return any is null ? query : query.And(any);
    }

    /// <summary>
    /// The filter rules on their own, so the wizard preview can judge an IMAP summary
    /// (envelope only, no body download) exactly like the runner judges a full message.
    /// </summary>
    internal static bool HeadersMatch(
        string from, string to, string subject,
        MailImportSettings settings, Regex? senderRegex, Regex? subjectRegex)
    {
        // Friendly "contains any of" filters (comma-separated).
        if (!ContainsAny(from, settings.FromFilter))
        {
            return false;
        }
        if (!ContainsAny(to, settings.ToFilter))
        {
            return false;
        }
        if (!ContainsAny(subject, settings.SubjectFilter))
        {
            return false;
        }

        // Optional advanced regex filters. A pattern that runs into its timeout counts
        // as "no match" instead of failing the whole run.
        try
        {
            if (senderRegex is not null && !senderRegex.IsMatch(from))
            {
                return false;
            }
            if (subjectRegex is not null && !subjectRegex.IsMatch(subject))
            {
                return false;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }

        return true;
    }

    /// <summary>True when <paramref name="csv"/> is empty, or the text contains any comma-separated term.</summary>
    private static bool ContainsAny(string text, string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return true;
        }

        foreach (var term in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (text.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Resolves an IMAP folder by path, creating it under the personal namespace when missing.</summary>
    private static IMailFolder? GetOrCreateFolder(ImapClient client, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return client.GetFolder(path);
        }
        catch
        {
            try
            {
                var root = client.GetFolder(client.PersonalNamespaces[0]);
                return root.Create(path, true);
            }
            catch
            {
                return null;
            }
        }
    }

    internal static IReadOnlyCollection<string> ParseExtensions(string? raw)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return set;
        }

        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var ext = part.StartsWith('.') ? part : "." + part;
            set.Add(ext.ToLowerInvariant());
        }

        return set;
    }
}
