using MatPaper.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Services;

/// <summary>
/// An import rule as its editor (the wizard under System → Import tasks) and the API edit it: one flat set of fields for every
/// type (folder, IMAP, POP3, SMB), of which the fields of the chosen type count. Passwords are only ever written: empty keeps the
/// stored one.
/// </summary>
public class ImportTaskForm
{
    public string Name { get; set; } = string.Empty;

    // Bound as int so the option values ("0"/"1"/"2") drive both selection and
    // the client-side show-when comparison.
    public int Type { get; set; } = (int)ImportTaskType.Filesystem;

    public bool IsEnabled { get; set; } = true;
    public string? CronExpression { get; set; }

    /// <summary>The group the rule belongs to (shared target and schedule), or null for a rule on its own.</summary>
    public long? GroupId { get; set; }

    // Filesystem.
    public string SourcePath { get; set; } = string.Empty;
    public string Pattern { get; set; } = "*";
    public bool Recursive { get; set; }
    public string PostAction { get; set; } = "none";
    public string? MoveToPath { get; set; }

    // Mail (IMAP / POP3).
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 993;
    public bool UseSsl { get; set; } = true;
    public string Username { get; set; } = string.Empty;
    public string? Password { get; set; }
    public string Folder { get; set; } = "INBOX";
    public string? FromFilter { get; set; }
    public string? ToFilter { get; set; }
    public string? SubjectFilter { get; set; }
    public string? SenderRegex { get; set; }
    public string? SubjectRegex { get; set; }
    public string MailFilterWhere { get; set; } = "server";

    /// <summary>IMAP: only mail that is still unread (asked on the server).</summary>
    public bool OnlyUnread { get; set; }
    public string AttachmentExtensions { get; set; } = ".pdf";
    public bool ImportBodyAsPdf { get; set; }
    public bool MailMarkSeen { get; set; } = true;
    public bool MailMarkFlagged { get; set; }

    /// <summary>What happens after the marks: none | move | delete.</summary>
    public string MailPostAction { get; set; } = "none";
    public string? MailMoveToFolder { get; set; }

    /// <summary>UI-only toggle: "all" imports everything, "filter" reveals (and keeps) the filter fields.</summary>
    public string MailFilterMode { get; set; } = "all";

    // SMB / CIFS network share.
    public string SmbHost { get; set; } = string.Empty;
    public string SmbShare { get; set; } = string.Empty;
    public string SmbPath { get; set; } = string.Empty;
    public string? SmbDomain { get; set; }
    public string SmbUsername { get; set; } = string.Empty;
    public string? SmbPassword { get; set; }
    public string SmbPattern { get; set; } = "*";
    public bool SmbRecursive { get; set; }
    public string SmbPostAction { get; set; } = "none";
    public string? SmbMoveToPath { get; set; }

    /// <summary>Which items a run considers: all | days | date.</summary>
    public string LookbackMode { get; set; } = "all";

    public int LookbackDays { get; set; } = 30;

    /// <summary>Import at most this many documents per run; 0 = no limit.</summary>
    public int MaxPerRun { get; set; }

    /// <summary>First day to consider, as yyyy-MM-dd (an HTML date input posts exactly that).</summary>
    public string? LookbackDate { get; set; }

    /// <summary>How many of the newest messages/files the preview looks at.</summary>
    public int PreviewWindow { get; set; } = 200;

    /// <summary>Saved connection for a mail task; when set, its endpoint and sign-in win.</summary>
    public long? MailConnectionId { get; set; }

    /// <summary>Saved connection for an SMB task; when set, its host and sign-in win (share/folder stay per task).</summary>
    public long? SmbConnectionId { get; set; }

    // Common metadata defaults.
    public long? StorageLocationId { get; set; }
    public long? RecipientId { get; set; }
    public long? CorrespondentId { get; set; }
    public long? DocumentTypeId { get; set; }
    public long? ProjectId { get; set; }

    /// <summary>Skip the review inbox: mark imported documents as reviewed immediately.</summary>
    public bool SkipInbox { get; set; }

    /// <summary>Whose review inbox imported documents land in. Null = the task creator.</summary>
    public long? OwnerUserId { get; set; }

    /// <summary>Put imported documents into the common area.</summary>
    public bool IsCommon { get; set; }
}

/// <summary>The outcome of saving a task, a group or a connection: the saved row, or the problems per field of its form.</summary>
public sealed record TaskSaveResult<T>(T? Entity, IReadOnlyDictionary<string, string> Errors, bool NotFound = false)
    where T : class
{
    public static TaskSaveResult<T> Missing { get; } = new(null, new Dictionary<string, string>(), true);
}

/// <summary>What became of "run now", "start over" or "search now".</summary>
public enum TaskActionOutcome
{
    Done,
    NotFound,

    /// <summary>Queued or running already: nothing was started (or forgotten) twice.</summary>
    Busy,
}

/// <summary>
/// Everything the import rule editor does, for the page and for the API alike: the checks and messages of the form, saving (with
/// "a new folder or new filters start over"), delete, run now, start over, the connection test, the pickers of the wizard
/// (mail folders, shares, folders) and the dry run.
/// </summary>
public sealed class ImportTaskService
{
    public const string DefaultAttachmentExtensions = ".pdf,.png,.jpg,.jpeg,.tif,.tiff";

    /// <summary>How many of the newest messages/files a preview may look at.</summary>
    public static readonly int[] PreviewWindows = { 200, 500, 1000, 2000, 5000 };

    private readonly AppDbContext _db;
    private readonly SecretProtector _secrets;
    private readonly TaskTriggerQueue _queue;
    private readonly ImportRunner _runner;
    private readonly ImportBrowser _browser;
    private readonly CurrentUser _currentUser;
    private readonly IStringLocalizer<SharedResource> _l;

    public ImportTaskService(AppDbContext db, SecretProtector secrets, TaskTriggerQueue queue, ImportRunner runner, ImportBrowser browser,
        CurrentUser currentUser, IStringLocalizer<SharedResource> l)
    {
        _db = db;
        _secrets = secrets;
        _queue = queue;
        _runner = runner;
        _browser = browser;
        _currentUser = currentUser;
        _l = l;
    }

    public Task<ImportTask?> FindAsync(long id, CancellationToken ct = default)
        => _db.ImportTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id && t.UpdateState != UpdateState.Deleted, ct);

    /// <summary>
    /// Checks and saves a rule (<paramref name="id"/> 0: a new one). A group with a source decides the type; in a group the target
    /// (location, inbox owner, switches) is the group's. Another folder, other filters or a different period make the rule start over.
    /// The form is changed in place where the save decides something (type, cleared target), as the page shows it again.
    /// </summary>
    public async Task<TaskSaveResult<ImportTask>> SaveAsync(long id, ImportTaskForm input, IReadOnlyCollection<long> tagIds, CancellationToken ct = default)
    {
        // A group with a source decides where the rule reads from; the rule is only checked for what it adds.
        var sourceGroup = input.GroupId is long sg
            ? await _db.ImportGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == sg && g.UpdateState != UpdateState.Deleted && g.SourceType != null, ct)
            : null;
        if (sourceGroup?.SourceType is ImportTaskType groupSourceType)
        {
            input.Type = (int)groupSourceType;
        }

        var errors = Validate(input, sourceGroup is not null);
        if (errors.Count > 0)
        {
            return new TaskSaveResult<ImportTask>(null, errors);
        }

        var now = DateTime.UtcNow;

        ImportTask entity;
        string? previousSignature = null;
        if (id != 0)
        {
            var existing = await _db.ImportTasks.FirstOrDefaultAsync(t => t.Id == id && t.UpdateState != UpdateState.Deleted, ct);
            if (existing == null)
            {
                return TaskSaveResult<ImportTask>.Missing;
            }
            entity = existing;
            entity.UpdateState = UpdateState.Updated;
            previousSignature = ImportSync.Signature(existing.Type, existing.SettingsJson);
        }
        else
        {
            entity = new ImportTask
            {
                UpdateState = UpdateState.Created,
                CreateDate = now,
                CreateUserId = _currentUser.UserId
            };
            _db.ImportTasks.Add(entity);
        }

        entity.Name = input.Name.Trim();
        entity.Type = (ImportTaskType)input.Type;
        entity.IsEnabled = input.IsEnabled;
        entity.CronExpression = string.IsNullOrWhiteSpace(input.CronExpression) ? null : input.CronExpression.Trim();

        var groupId = input.GroupId is long gid && await _db.ImportGroups.AnyAsync(g => g.Id == gid && g.UpdateState != UpdateState.Deleted, ct) ? input.GroupId : null;
        if (groupId is long typedGroup)
        {
            // A group has one kind of source: what its first rule is, the others are too.
            var groupType = await _db.ImportTasks
                .Where(t => t.GroupId == typedGroup && t.Id != entity.Id && t.UpdateState != UpdateState.Deleted)
                .OrderBy(t => t.Priority).ThenBy(t => t.Id)
                .Select(t => (ImportTaskType?)t.Type).FirstOrDefaultAsync(ct);
            if (groupType is ImportTaskType fixedType && sourceGroup is null)
            {
                input.Type = (int)fixedType;
                entity.Type = fixedType;
            }
            else if (sourceGroup?.SourceType is ImportTaskType declared)
            {
                entity.Type = declared;
            }
        }
        if (groupId != entity.GroupId)
        {
            // joining a group puts the rule at the end of its order
            entity.Priority = groupId is long joined
                ? (await _db.ImportTasks.Where(t => t.GroupId == joined).MaxAsync(t => (int?)t.Priority, ct) ?? -1) + 1
                : 0;
            entity.GroupId = groupId;
        }

        // In a group the target (location, inbox owner, switches) is the group's, not the rule's.
        if (groupId is not null)
        {
            input.StorageLocationId = null;
            input.OwnerUserId = null;
            input.IsCommon = false;
            input.SkipInbox = false;
        }
        entity.SettingsJson = BuildSettingsJson(input, tagIds, entity.SettingsJson);

        // Another folder, other filters or a different period: the remembered position no longer fits.
        if (previousSignature is not null && previousSignature != ImportSync.Signature(entity.Type, entity.SettingsJson))
        {
            entity.SyncState = null;
        }
        entity.UpdateDate = now;
        entity.UpdateUserId = _currentUser.UserId;

        await _db.SaveChangesAsync(ct);
        return new TaskSaveResult<ImportTask>(entity, new Dictionary<string, string>());
    }

    /// <summary>Deletes a rule (it stays as a tombstone, as everywhere). False when there is no such rule.</summary>
    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        var entity = await _db.ImportTasks.FirstOrDefaultAsync(t => t.Id == id && t.UpdateState != UpdateState.Deleted, ct);
        if (entity == null)
        {
            return false;
        }

        entity.UpdateState = UpdateState.Deleted;
        entity.UpdateDate = DateTime.UtcNow;
        entity.UpdateUserId = _currentUser.UserId;
        await _db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Queues a run now; the queue never holds the same rule twice.</summary>
    public async Task<TaskActionOutcome> RunAsync(long id, CancellationToken ct = default)
    {
        if (!await _db.ImportTasks.AnyAsync(t => t.Id == id && t.UpdateState != UpdateState.Deleted, ct))
        {
            return TaskActionOutcome.NotFound;
        }

        return _queue.Enqueue(TaskRunKind.Import, id, _currentUser.UserId) ? TaskActionOutcome.Done : TaskActionOutcome.Busy;
    }

    /// <summary>"Start over": forgets the position and frees the deleted documents of the rule (not while it runs).</summary>
    public async Task<TaskActionOutcome> ResetAsync(long id, CancellationToken ct = default)
    {
        if (!await _db.ImportTasks.AnyAsync(t => t.Id == id && t.UpdateState != UpdateState.Deleted, ct))
        {
            return TaskActionOutcome.NotFound;
        }

        if (_queue.IsBusy(TaskRunKind.Import, id))
        {
            return TaskActionOutcome.Busy;
        }

        await ImportSync.ResetAsync(_db, id);
        return TaskActionOutcome.Done;
    }

    /// <summary>
    /// The connection test of the wizard on what is typed (a saved rule's password is used when none is typed). Ok is null when
    /// there is nothing to test (a folder).
    /// </summary>
    public async Task<(bool? Ok, string Message)> TestAsync(long id, ImportTaskForm input, CancellationToken ct = default)
    {
        if (input.Type == (int)ImportTaskType.Filesystem)
        {
            return (null, _l["A filesystem import has no connection to test."].Value);
        }

        if (input.Type == (int)ImportTaskType.Smb)
        {
            var smbSettings = BuildSmbSettings(input, Array.Empty<long>(), await StoredSmbPasswordAsync(id, input, ct));
            var smbOverride = string.IsNullOrEmpty(input.SmbPassword) ? null : input.SmbPassword;
            var (smbOk, smbMessage) = await _runner.TestSmbConnectionAsync(smbSettings, smbOverride, ct);
            return (smbOk, smbMessage);
        }

        // When editing and no new password was typed, fall back to the stored (protected)
        // password so the test uses the real credential instead of an empty one.
        var settings = BuildMailSettings(input, Array.Empty<long>(), await StoredMailPasswordAsync(id, input, ct));
        var isPop3 = input.Type == (int)ImportTaskType.Pop3;
        var plaintextOverride = string.IsNullOrEmpty(input.Password) ? null : input.Password;
        var (ok, message) = await _runner.TestMailConnectionAsync(settings, isPop3, plaintextOverride, ct);
        return (ok, message);
    }

    /// <summary>The browse scopes of the wizard's pickers.</summary>
    public static readonly string[] BrowseScopes = { "mail-folders", "smb-shares", "smb-folders", "local-folders" };

    /// <summary>
    /// Lists what the chosen source offers (mail folders, SMB shares/folders, local subfolders) so the wizard can show a picker
    /// instead of a blank text box. Reads only, never changes the source; an unreachable source throws.
    /// </summary>
    public async Task<IReadOnlyList<BrowseEntry>> BrowseAsync(long id, ImportTaskForm input, string scope, string? path, CancellationToken ct = default)
        => scope switch
        {
            "mail-folders" => await _browser.ListMailFoldersAsync(
                BuildMailSettings(input, Array.Empty<long>(), await StoredMailPasswordAsync(id, input, ct)), PlaintextOrNull(input.Password), ct),
            "smb-shares" => await _browser.ListSmbSharesAsync(
                BuildSmbSettings(input, Array.Empty<long>(), await StoredSmbPasswordAsync(id, input, ct)), PlaintextOrNull(input.SmbPassword), ct),
            "smb-folders" => await _browser.ListSmbFoldersAsync(
                BuildSmbSettings(input, Array.Empty<long>(), await StoredSmbPasswordAsync(id, input, ct)), PlaintextOrNull(input.SmbPassword), path, ct),
            "local-folders" => await _browser.ListLocalFoldersAsync(path, input.Pattern, ct),
            _ => Array.Empty<BrowseEntry>()
        };

    /// <summary>Shows which items the import would pick up right now (read-only dry run).</summary>
    public async Task<PreviewResult> PreviewAsync(long id, ImportTaskForm input, CancellationToken ct = default)
    {
        var window = PreviewWindowSize(input.PreviewWindow);
        return input.Type switch
        {
            (int)ImportTaskType.Filesystem => await _browser.PreviewLocalAsync(BuildFilesystemSettings(input, Array.Empty<long>()), window, ct),
            (int)ImportTaskType.Smb => await _browser.PreviewSmbAsync(
                BuildSmbSettings(input, Array.Empty<long>(), await StoredSmbPasswordAsync(id, input, ct)), PlaintextOrNull(input.SmbPassword), window, ct),
            _ => await _browser.PreviewMailAsync(
                BuildMailSettings(input, Array.Empty<long>(), await StoredMailPasswordAsync(id, input, ct)),
                input.Type == (int)ImportTaskType.Pop3,
                PlaintextOrNull(input.Password),
                window,
                ct)
        };
    }

    public static int PreviewWindowSize(int requested) => PreviewWindows.Contains(requested) ? requested : PreviewWindows[0];

    /// <summary>The checks of the form; the keys are the names of <see cref="ImportTaskForm"/>.</summary>
    public Dictionary<string, string> Validate(ImportTaskForm input, bool sourceFromGroup = false)
    {
        var errors = new Dictionary<string, string>();
        void Add(string field, string message) => errors.TryAdd(field, message);

        if (string.IsNullOrWhiteSpace(input.Name))
        {
            Add(nameof(ImportTaskForm.Name), _l["Name is required."]);
        }

        if (!CronSchedule.IsValid(input.CronExpression))
        {
            Add(nameof(ImportTaskForm.CronExpression), _l["The schedule is not a valid cron expression."]);
        }

        if (input.LookbackMode == ImportSync.ModeDays && input.LookbackDays < 1)
        {
            Add(nameof(ImportTaskForm.LookbackDays), _l["Enter a number of days of 1 or more."]);
        }
        if (input.LookbackMode == ImportSync.ModeDate && ParseDay(input.LookbackDate) is null)
        {
            Add(nameof(ImportTaskForm.LookbackDate), _l["Choose a date."]);
        }

        if (input.Type == (int)ImportTaskType.Filesystem)
        {
            if (!sourceFromGroup && string.IsNullOrWhiteSpace(input.SourcePath))
            {
                Add(nameof(ImportTaskForm.SourcePath), _l["Source path is required."]);
            }
            if (input.PostAction == "move" && string.IsNullOrWhiteSpace(input.MoveToPath))
            {
                Add(nameof(ImportTaskForm.MoveToPath), _l["A move target path is required for the move action."]);
            }
        }
        else if (sourceFromGroup)
        {
            // connection, sign-in and folder come from the group
        }
        else if (input.Type == (int)ImportTaskType.Smb)
        {
            if (input.SmbConnectionId is null && string.IsNullOrWhiteSpace(input.SmbHost))
            {
                Add(nameof(ImportTaskForm.SmbHost), _l["Host is required."]);
            }
            if (string.IsNullOrWhiteSpace(input.SmbShare))
            {
                Add(nameof(ImportTaskForm.SmbShare), _l["Share name is required."]);
            }
            // A saved connection supplies user/password, so the manual fields stay empty.
            if (input.SmbConnectionId is null && string.IsNullOrWhiteSpace(input.SmbUsername))
            {
                Add(nameof(ImportTaskForm.SmbUsername), _l["Username is required."]);
            }
        }
        else
        {
            if (input.MailConnectionId is null && string.IsNullOrWhiteSpace(input.Host))
            {
                Add(nameof(ImportTaskForm.Host), _l["Host is required."]);
            }
            if (input.MailConnectionId is null && string.IsNullOrWhiteSpace(input.Username))
            {
                Add(nameof(ImportTaskForm.Username), _l["Username is required."]);
            }
        }

        return errors;
    }

    /// <summary>Fills the form with a stored rule and answers its tags. Passwords stay empty: they are never shown.</summary>
    public static long[] Load(ImportTask entity, ImportTaskForm input)
    {
        input.Name = entity.Name;
        input.Type = (int)entity.Type;
        input.IsEnabled = entity.IsEnabled;
        input.CronExpression = entity.CronExpression;
        input.GroupId = entity.GroupId;
        long[] tagIds;

        if (entity.Type == ImportTaskType.Filesystem)
        {
            var fs = TaskSettingsJson.Read<FilesystemImportSettings>(entity.SettingsJson);
            input.SourcePath = fs.SourcePath;
            input.Pattern = string.IsNullOrWhiteSpace(fs.Pattern) ? "*" : fs.Pattern;
            input.Recursive = fs.Recursive;
            input.PostAction = fs.PostAction;
            input.MoveToPath = fs.MoveToPath;
            input.StorageLocationId = fs.StorageLocationId;
            input.RecipientId = fs.RecipientId;
            input.CorrespondentId = fs.CorrespondentId;
            input.DocumentTypeId = fs.DocumentTypeId;
            input.ProjectId = fs.ProjectId;
            input.SkipInbox = fs.SkipInbox;
            input.OwnerUserId = fs.OwnerUserId;
            input.IsCommon = fs.IsCommon;
            LoadLookback(input, fs.LookbackMode, fs.LookbackDays, fs.LookbackDate);
            input.MaxPerRun = fs.MaxPerRun;
            tagIds = fs.TagIds.ToArray();
        }
        else if (entity.Type == ImportTaskType.Smb)
        {
            var smb = TaskSettingsJson.Read<SmbImportSettings>(entity.SettingsJson);
            input.SmbHost = smb.Host;
            input.SmbShare = smb.Share;
            input.SmbPath = smb.Path;
            input.SmbDomain = smb.Domain;
            input.SmbUsername = smb.Username;
            input.SmbPassword = null;
            input.SmbConnectionId = smb.ConnectionId;
            input.SmbPattern = string.IsNullOrWhiteSpace(smb.Pattern) ? "*" : smb.Pattern;
            input.SmbRecursive = smb.Recursive;
            input.SmbPostAction = smb.PostAction;
            input.SmbMoveToPath = smb.MoveToPath;
            input.StorageLocationId = smb.StorageLocationId;
            input.RecipientId = smb.RecipientId;
            input.CorrespondentId = smb.CorrespondentId;
            input.DocumentTypeId = smb.DocumentTypeId;
            input.ProjectId = smb.ProjectId;
            input.SkipInbox = smb.SkipInbox;
            input.OwnerUserId = smb.OwnerUserId;
            input.IsCommon = smb.IsCommon;
            LoadLookback(input, smb.LookbackMode, smb.LookbackDays, smb.LookbackDate);
            input.MaxPerRun = smb.MaxPerRun;
            tagIds = smb.TagIds.ToArray();
        }
        else
        {
            var mail = TaskSettingsJson.Read<MailImportSettings>(entity.SettingsJson);
            input.Host = mail.Host;
            input.Port = mail.Port;
            input.UseSsl = mail.UseSsl;
            input.Username = mail.Username;
            // Never surface the stored password.
            input.Password = null;
            input.MailConnectionId = mail.ConnectionId;
            input.Folder = string.IsNullOrWhiteSpace(mail.Folder) ? "INBOX" : mail.Folder;
            input.FromFilter = mail.FromFilter;
            input.ToFilter = mail.ToFilter;
            input.SubjectFilter = mail.SubjectFilter;
            input.SenderRegex = mail.SenderRegex;
            input.SubjectRegex = mail.SubjectRegex;
            input.MailFilterMode =
                (!string.IsNullOrWhiteSpace(mail.FromFilter) || !string.IsNullOrWhiteSpace(mail.ToFilter)
                 || !string.IsNullOrWhiteSpace(mail.SubjectFilter) || !string.IsNullOrWhiteSpace(mail.SenderRegex)
                 || !string.IsNullOrWhiteSpace(mail.SubjectRegex)) ? "filter" : "all";
            input.AttachmentExtensions = string.IsNullOrWhiteSpace(mail.AttachmentExtensions)
                ? DefaultAttachmentExtensions
                : mail.AttachmentExtensions;
            input.ImportBodyAsPdf = mail.ImportBodyAsPdf;
            input.MailFilterWhere = mail.FilterWhere;
            input.OnlyUnread = mail.OnlyUnread;
            var post = MailPostActions.Parse(mail.PostAction);
            input.MailMarkSeen = post.MarkSeen;
            input.MailMarkFlagged = post.Flag;
            input.MailPostAction = post.Delete ? "delete" : post.Move ? "move" : "none";
            input.MailMoveToFolder = mail.MoveToFolder;
            input.StorageLocationId = mail.StorageLocationId;
            input.RecipientId = mail.RecipientId;
            input.CorrespondentId = mail.CorrespondentId;
            input.DocumentTypeId = mail.DocumentTypeId;
            input.ProjectId = mail.ProjectId;
            input.SkipInbox = mail.SkipInbox;
            input.OwnerUserId = mail.OwnerUserId;
            input.IsCommon = mail.IsCommon;
            LoadLookback(input, mail.LookbackMode, mail.LookbackDays, mail.LookbackDate);
            input.MaxPerRun = mail.MaxPerRun;
            tagIds = mail.TagIds.ToArray();
        }

        return tagIds;
    }

    private static void LoadLookback(ImportTaskForm input, string? mode, int days, DateTime? date)
    {
        input.LookbackMode = ImportSync.IsMode(mode) ? mode! : ImportSync.ModeAll;
        input.LookbackDays = days > 0 ? days : 30;
        input.LookbackDate = date?.ToString("yyyy-MM-dd");
    }

    public static DateTime? ParseDay(string? value)
        => DateTime.TryParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day) ? day : null;

    private static string? PlaintextOrNull(string? typed) => string.IsNullOrEmpty(typed) ? null : typed;

    /// <summary>The stored (protected) mail password of a saved rule, so a test/browse works without retyping it.</summary>
    private async Task<string> StoredMailPasswordAsync(long id, ImportTaskForm input, CancellationToken ct)
    {
        if (id == 0 || !string.IsNullOrEmpty(input.Password))
        {
            return string.Empty;
        }

        var stored = await FindAsync(id, ct);
        return stored != null && stored.Type != ImportTaskType.Filesystem && stored.Type != ImportTaskType.Smb
            ? TaskSettingsJson.Read<MailImportSettings>(stored.SettingsJson).ProtectedPassword
            : string.Empty;
    }

    /// <summary>The stored (protected) SMB password of a saved rule, so a test/browse works without retyping it.</summary>
    private async Task<string> StoredSmbPasswordAsync(long id, ImportTaskForm input, CancellationToken ct)
    {
        if (id == 0 || !string.IsNullOrEmpty(input.SmbPassword))
        {
            return string.Empty;
        }

        var stored = await FindAsync(id, ct);
        return stored != null && stored.Type == ImportTaskType.Smb
            ? TaskSettingsJson.Read<SmbImportSettings>(stored.SettingsJson).ProtectedPassword
            : string.Empty;
    }

    private string BuildSettingsJson(ImportTaskForm input, IReadOnlyCollection<long> tagIds, string? existingJson)
    {
        if (input.Type == (int)ImportTaskType.Filesystem)
        {
            return TaskSettingsJson.Write(BuildFilesystemSettings(input, tagIds));
        }

        if (input.Type == (int)ImportTaskType.Smb)
        {
            var existingSmb = TaskSettingsJson.Read<SmbImportSettings>(existingJson);
            var smbPassword = string.IsNullOrEmpty(input.SmbPassword)
                ? existingSmb.ProtectedPassword
                : _secrets.Protect(input.SmbPassword);
            return TaskSettingsJson.Write(BuildSmbSettings(input, tagIds, smbPassword));
        }

        // Mail: keep the stored password unless a new one was entered.
        var existing = TaskSettingsJson.Read<MailImportSettings>(existingJson);
        var protectedPassword = string.IsNullOrEmpty(input.Password)
            ? existing.ProtectedPassword
            : _secrets.Protect(input.Password);
        return TaskSettingsJson.Write(BuildMailSettings(input, tagIds, protectedPassword));
    }

    public static FilesystemImportSettings BuildFilesystemSettings(ImportTaskForm input, IReadOnlyCollection<long> tagIds) => new()
    {
        SourcePath = (input.SourcePath ?? string.Empty).Trim(),
        Pattern = string.IsNullOrWhiteSpace(input.Pattern) ? "*" : input.Pattern.Trim(),
        Recursive = input.Recursive,
        PostAction = input.PostAction,
        MoveToPath = string.IsNullOrWhiteSpace(input.MoveToPath) ? null : input.MoveToPath.Trim(),
        StorageLocationId = input.StorageLocationId,
        RecipientId = input.RecipientId,
        CorrespondentId = input.CorrespondentId,
        DocumentTypeId = input.DocumentTypeId,
        ProjectId = input.ProjectId,
        TagIds = tagIds.ToList(),
        SkipInbox = input.SkipInbox,
        OwnerUserId = input.OwnerUserId,
        LookbackMode = ImportSync.IsMode(input.LookbackMode) ? input.LookbackMode : ImportSync.ModeAll,
        LookbackDays = input.LookbackDays > 0 ? input.LookbackDays : 30,
        MaxPerRun = input.MaxPerRun > 0 ? input.MaxPerRun : 0,
        LookbackDate = ParseDay(input.LookbackDate),
        IsCommon = input.IsCommon
    };

    public static SmbImportSettings BuildSmbSettings(ImportTaskForm input, IReadOnlyCollection<long> tagIds, string protectedPassword) => new()
    {
        Host = (input.SmbHost ?? string.Empty).Trim(),
        Share = (input.SmbShare ?? string.Empty).Trim(),
        Path = (input.SmbPath ?? string.Empty).Trim(),
        Domain = string.IsNullOrWhiteSpace(input.SmbDomain) ? null : input.SmbDomain.Trim(),
        Username = (input.SmbUsername ?? string.Empty).Trim(),
        ProtectedPassword = protectedPassword,
        ConnectionId = input.SmbConnectionId,
        Pattern = string.IsNullOrWhiteSpace(input.SmbPattern) ? "*" : input.SmbPattern.Trim(),
        Recursive = input.SmbRecursive,
        PostAction = input.SmbPostAction,
        MoveToPath = string.IsNullOrWhiteSpace(input.SmbMoveToPath) ? null : input.SmbMoveToPath.Trim(),
        StorageLocationId = input.StorageLocationId,
        RecipientId = input.RecipientId,
        CorrespondentId = input.CorrespondentId,
        DocumentTypeId = input.DocumentTypeId,
        ProjectId = input.ProjectId,
        TagIds = tagIds.ToList(),
        SkipInbox = input.SkipInbox,
        OwnerUserId = input.OwnerUserId,
        LookbackMode = ImportSync.IsMode(input.LookbackMode) ? input.LookbackMode : ImportSync.ModeAll,
        LookbackDays = input.LookbackDays > 0 ? input.LookbackDays : 30,
        MaxPerRun = input.MaxPerRun > 0 ? input.MaxPerRun : 0,
        LookbackDate = ParseDay(input.LookbackDate),
        IsCommon = input.IsCommon
    };

    public static MailImportSettings BuildMailSettings(ImportTaskForm input, IReadOnlyCollection<long> tagIds, string protectedPassword)
    {
        var useFilters = input.MailFilterMode == "filter";
        return new MailImportSettings
        {
            Host = (input.Host ?? string.Empty).Trim(),
            Port = input.Port,
            UseSsl = input.UseSsl,
            Username = (input.Username ?? string.Empty).Trim(),
            ProtectedPassword = protectedPassword,
            ConnectionId = input.MailConnectionId,
            Folder = string.IsNullOrWhiteSpace(input.Folder) ? "INBOX" : input.Folder.Trim(),
            FromFilter = !useFilters || string.IsNullOrWhiteSpace(input.FromFilter) ? null : input.FromFilter.Trim(),
            ToFilter = !useFilters || string.IsNullOrWhiteSpace(input.ToFilter) ? null : input.ToFilter.Trim(),
            SubjectFilter = !useFilters || string.IsNullOrWhiteSpace(input.SubjectFilter) ? null : input.SubjectFilter.Trim(),
            SenderRegex = !useFilters || string.IsNullOrWhiteSpace(input.SenderRegex) ? null : input.SenderRegex.Trim(),
            SubjectRegex = !useFilters || string.IsNullOrWhiteSpace(input.SubjectRegex) ? null : input.SubjectRegex.Trim(),
            AttachmentExtensions = string.IsNullOrWhiteSpace(input.AttachmentExtensions)
                ? DefaultAttachmentExtensions
                : input.AttachmentExtensions.Trim(),
            ImportBodyAsPdf = input.ImportBodyAsPdf,
            FilterWhere = input.MailFilterWhere is "server" or "local" ? input.MailFilterWhere : "auto",
            OnlyUnread = input.Type == (int)ImportTaskType.Imap && input.OnlyUnread,
            PostAction = new MailPostActions(
                input.MailMarkSeen, input.MailMarkFlagged,
                input.MailPostAction == "move", input.MailPostAction == "delete").Format(),
            MoveToFolder = string.IsNullOrWhiteSpace(input.MailMoveToFolder) ? null : input.MailMoveToFolder.Trim(),
            StorageLocationId = input.StorageLocationId,
            RecipientId = input.RecipientId,
            CorrespondentId = input.CorrespondentId,
            DocumentTypeId = input.DocumentTypeId,
            ProjectId = input.ProjectId,
            TagIds = tagIds.ToList(),
            SkipInbox = input.SkipInbox,
            OwnerUserId = input.OwnerUserId,
            LookbackMode = ImportSync.IsMode(input.LookbackMode) ? input.LookbackMode : ImportSync.ModeAll,
            LookbackDays = input.LookbackDays > 0 ? input.LookbackDays : 30,
            MaxPerRun = input.MaxPerRun > 0 ? input.MaxPerRun : 0,
            LookbackDate = ParseDay(input.LookbackDate),
            IsCommon = input.IsCommon
        };
    }
}
