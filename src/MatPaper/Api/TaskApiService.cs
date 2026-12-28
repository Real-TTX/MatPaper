using System.Text.Json;
using System.Text.Json.Nodes;
using MatPaper.Configuration;
using MatPaper.Data;
using MatPaper.Services;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Api;

/// <summary>Problems with the fields of a body: <c>400 {"errors": {"field": "message", …}}</c> (several at once, unlike <see cref="ApiException"/>).</summary>
public sealed class TaskApiInvalid(IReadOnlyDictionary<string, string> errors) : Exception("The request has invalid fields.")
{
    public IReadOnlyDictionary<string, string> Errors { get; } = errors;
}

/// <summary>
/// The administration part of the API (<c>/api/v1/tasks/…</c>, docs/API.md): import rules and groups, export tasks, connections and the task history,
/// instance-wide as under System in the browser. The checks, the messages and saving are those of the pages (<see cref="ImportTaskService"/>,
/// <see cref="ImportGroupService"/>, <see cref="ExportTaskService"/>, <see cref="ConnectionEditService"/>); this class turns the JSON of the API into their
/// forms and their rows into answers. Secrets are only ever written.
/// </summary>
public sealed class TaskApiService
{
    public static readonly string[] ImportTypes = ["filesystem", "imap", "pop3", "smb"];
    public static readonly string[] ExportTypes = ["backup", "export", "mail", "webhook"];

    private static ExportTaskType ParseExportType(string name) => Enum.Parse<ExportTaskType>(name, ignoreCase: true);

    private static string ExportTypeName(ExportTaskType type) => type.ToString().ToLowerInvariant();
    public static readonly string[] ConnectionKinds = ["smb", "imap", "pop3", "googledrive", "onedrive"];
    public static readonly string[] RunKinds = ["import", "export", "scan", "align", "importgroup"];
    public static readonly string[] RunStates = ["running", "success", "failed", "cancelled"];

    private readonly AppDbContext _db;
    private readonly ImportTaskService _imports;
    private readonly ImportGroupService _groups;
    private readonly ExportTaskService _exports;
    private readonly ConnectionEditService _connections;
    private readonly TaskTriggerQueue _queue;
    private readonly CurrentUser _user;
    private readonly Fmt _fmt;
    private readonly OAuthService _oauth;
    private readonly AppConfig _config;
    private readonly MatPlatformSettings _platform;
    private readonly IHttpContextAccessor _http;
    private readonly IStringLocalizer<SharedResource> _l;

    public TaskApiService(AppDbContext db, ImportTaskService imports, ImportGroupService groups, ExportTaskService exports, ConnectionEditService connections,
        TaskTriggerQueue queue, CurrentUser user, Fmt fmt, OAuthService oauth, AppConfig config, MatPlatformSettings platform, IHttpContextAccessor http,
        IStringLocalizer<SharedResource> l)
    {
        _db = db;
        _imports = imports;
        _groups = groups;
        _exports = exports;
        _connections = connections;
        _queue = queue;
        _user = user;
        _fmt = fmt;
        _oauth = oauth;
        _config = config;
        _platform = platform;
        _http = http;
        _l = l;
    }

    // ================================================================ import rules

    public async Task<IReadOnlyList<ImportTaskItem>> ImportListAsync(string? q, string? type, bool? enabled, string? group, CancellationToken ct)
    {
        IQueryable<ImportTask> query = _db.ImportTasks.AsNoTracking().Where(t => t.UpdateState != UpdateState.Deleted);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = $"%{q.Trim()}%";
            query = query.Where(t => EF.Functions.ILike(t.Name, pattern));
        }

        if (!string.IsNullOrWhiteSpace(type))
        {
            var wanted = ParseImportType(Choice("type", type, ImportTypes));
            query = query.Where(t => t.Type == wanted);
        }

        if (enabled is bool on)
        {
            query = query.Where(t => t.IsEnabled == on);
        }

        if (!string.IsNullOrWhiteSpace(group))
        {
            if (string.Equals(group, "none", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(t => t.GroupId == null);
            }
            else if (long.TryParse(group, out var groupId))
            {
                query = query.Where(t => t.GroupId == groupId);
            }
            else
            {
                throw new ApiException(400, "group", _l["Use one of: {0}.", "none, <id>"].Value);
            }
        }

        var rules = await query.OrderBy(t => t.Name).ThenBy(t => t.Id).ToListAsync(ct);
        var context = await ImportContextAsync(rules, ct);
        return rules.Select(r => ImportItem(r, context)).ToList();
    }

    public async Task<ImportTaskAnswer> ImportGetAsync(long id, CancellationToken ct)
    {
        var rule = await _imports.FindAsync(id, ct) ?? throw NoImport();
        return await ImportAnswerAsync(rule, ct);
    }

    public async Task<ImportTaskAnswer> ImportSaveAsync(long id, JsonObject body, CancellationToken ct)
    {
        var (form, tags) = await ImportFormAsync(id, body, ct);
        var result = await _imports.SaveAsync(id, form, tags, ct);
        if (result.NotFound)
        {
            throw NoImport();
        }

        if (result.Entity is null)
        {
            throw new TaskApiInvalid(Rename(result.Errors, ImportFields));
        }

        return await ImportGetAsync(result.Entity.Id, ct);
    }

    public async Task ImportDeleteAsync(long id, CancellationToken ct)
    {
        if (!await _imports.DeleteAsync(id, ct))
        {
            throw NoImport();
        }
    }

    public async Task<TaskActionAnswer> ImportRunAsync(long id, CancellationToken ct) => await _imports.RunAsync(id, ct) switch
    {
        TaskActionOutcome.NotFound => throw NoImport(),
        TaskActionOutcome.Busy => throw new ApiException(409, string.Empty, _l["The rule is already queued or running."].Value),
        _ => new TaskActionAnswer(true, _l["Task queued"].Value),
    };

    public async Task<TaskActionAnswer> ImportResetAsync(long id, CancellationToken ct) => await _imports.ResetAsync(id, ct) switch
    {
        TaskActionOutcome.NotFound => throw NoImport(),
        TaskActionOutcome.Busy => throw new ApiException(409, string.Empty, _l["The rule is running right now. Start over when it has finished."].Value),
        _ => new TaskActionAnswer(true, _l["Started over: the position is forgotten and deleted documents of this rule can be imported again."].Value),
    };

    public async Task<TaskTestAnswer> ImportTestAsync(long id, JsonObject body, CancellationToken ct)
    {
        var form = await ImportProbeFormAsync(id, body, ct);
        var (ok, message) = await _imports.TestAsync(id, form, ct);
        return new TaskTestAnswer(ok ?? false, message);
    }

    public async Task<TaskBrowseAnswer> ImportBrowseAsync(long id, JsonObject body, CancellationToken ct)
    {
        var (scope, path) = BrowseScope(body);
        var form = await ImportProbeFormAsync(id, body, ct);
        return await BrowseAsync(() => _imports.BrowseAsync(id, form, scope, path, ct));
    }

    public async Task<TaskPreviewAnswer> ImportPreviewAsync(long id, JsonObject body, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>();
        var window = ImportTaskService.PreviewWindows[0];
        new BodyFields(body, string.Empty, errors, _l, []).Int("window", v => window = v);
        if (!ImportTaskService.PreviewWindows.Contains(window))
        {
            errors.TryAdd("window", _l["Use one of: {0}.", string.Join(", ", ImportTaskService.PreviewWindows)].Value);
        }

        ThrowIfAny(errors);
        var form = await ImportProbeFormAsync(id, body, ct);
        form.PreviewWindow = window;
        var result = await _imports.PreviewAsync(id, form, ct);
        return new TaskPreviewAnswer(result.Ok, result.Error, result.TotalMatches, result.Scanned, result.Truncated,
            result.Items.Select(i => new TaskPreviewItem(i.Title, i.Detail, i.Date, i.Extra)).ToList());
    }

    public async Task<IReadOnlyList<TaskRunAnswer>> ImportRunsAsync(long id, int limit, CancellationToken ct)
    {
        var rule = await _imports.FindAsync(id, ct) ?? throw NoImport();
        return await RunsOfAsync(TaskRunKind.Import, rule.Id, rule.Name, limit, ct);
    }

    public async Task<ImportedDocuments> ImportDocumentsAsync(long id, int limit, CancellationToken ct)
    {
        _ = await _imports.FindAsync(id, ct) ?? throw NoImport();
        return await DocumentsOfAsync([id], limit, ct);
    }

    /// <summary>The form of a rule: the saved one (or a new one) with the body on top, and the tags.</summary>
    private async Task<(ImportTaskForm Form, long[] Tags)> ImportFormAsync(long id, JsonObject body, CancellationToken ct)
    {
        var form = new ImportTaskForm();
        var tags = Array.Empty<long>();
        if (id != 0)
        {
            var rule = await _imports.FindAsync(id, ct) ?? throw NoImport();
            tags = ImportTaskService.Load(rule, form);
        }

        var errors = new Dictionary<string, string>();
        var references = new List<Reference>();
        var fields = new BodyFields(body, string.Empty, errors, _l, references);
        fields.Text("name", v => form.Name = v ?? string.Empty);
        fields.Choice("type", ImportTypes, v => form.Type = (int)ParseImportType(v));
        fields.Bool("enabled", v => form.IsEnabled = v);
        fields.Text("cron", v => form.CronExpression = v);
        fields.Id("groupId", RefKind.Group, v => form.GroupId = v);
        fields.Id("storageLocationId", RefKind.StorageLocation, v => form.StorageLocationId = v);
        fields.Id("recipientId", RefKind.Recipient, v => form.RecipientId = v);
        fields.Id("correspondentId", RefKind.Correspondent, v => form.CorrespondentId = v);
        fields.Id("documentTypeId", RefKind.DocumentType, v => form.DocumentTypeId = v);
        fields.Id("projectId", RefKind.Project, v => form.ProjectId = v);
        fields.Ids("tagIds", RefKind.Tag, v => tags = v);
        fields.Id("ownerUserId", RefKind.User, v => form.OwnerUserId = v);
        fields.Bool("skipInbox", v => form.SkipInbox = v);
        fields.Bool("isCommon", v => form.IsCommon = v);
        fields.Choice("lookbackMode", [ImportSync.ModeAll, ImportSync.ModeDays, ImportSync.ModeDate], v => form.LookbackMode = v);
        fields.Int("lookbackDays", v => form.LookbackDays = v);
        fields.Text("lookbackDate", v => form.LookbackDate = v);
        fields.Int("maxPerRun", v => form.MaxPerRun = v);

        if (fields.Object("filesystem") is { } fs)
        {
            fs.Text("sourcePath", v => form.SourcePath = v ?? string.Empty);
            fs.Text("pattern", v => form.Pattern = v ?? string.Empty);
            fs.Bool("recursive", v => form.Recursive = v);
            fs.Choice("postAction", ["none", "delete", "move"], v => form.PostAction = v);
            fs.Text("moveToPath", v => form.MoveToPath = v);
        }

        if (fields.Object("mail") is { } mail)
        {
            mail.Id("connectionId", RefKind.MailConnection, v => form.MailConnectionId = v);
            mail.Text("host", v => form.Host = v ?? string.Empty);
            mail.Int("port", v => form.Port = v);
            mail.Bool("useSsl", v => form.UseSsl = v);
            mail.Text("username", v => form.Username = v ?? string.Empty);
            mail.Text("password", v => form.Password = v);
            mail.Text("folder", v => form.Folder = v ?? string.Empty);
            mail.Bool("onlyUnread", v => form.OnlyUnread = v);
            mail.Text("fromFilter", v => form.FromFilter = v);
            mail.Text("toFilter", v => form.ToFilter = v);
            mail.Text("subjectFilter", v => form.SubjectFilter = v);
            mail.Text("senderRegex", v => form.SenderRegex = v);
            mail.Text("subjectRegex", v => form.SubjectRegex = v);
            mail.Choice("filterWhere", ["auto", "server", "local"], v => form.MailFilterWhere = v);
            mail.Text("attachmentExtensions", v => form.AttachmentExtensions = v ?? string.Empty);
            mail.Bool("importBodyAsPdf", v => form.ImportBodyAsPdf = v);
            mail.Bool("markSeen", v => form.MailMarkSeen = v);
            mail.Bool("flag", v => form.MailMarkFlagged = v);
            mail.Choice("postAction", ["none", "move", "delete"], v => form.MailPostAction = v);
            mail.Text("moveToFolder", v => form.MailMoveToFolder = v);
        }

        if (fields.Object("smb") is { } smb)
        {
            smb.Id("connectionId", RefKind.SmbConnection, v => form.SmbConnectionId = v);
            smb.Text("host", v => form.SmbHost = v ?? string.Empty);
            smb.Text("share", v => form.SmbShare = v ?? string.Empty);
            smb.Text("path", v => form.SmbPath = v ?? string.Empty);
            smb.Text("domain", v => form.SmbDomain = v);
            smb.Text("username", v => form.SmbUsername = v ?? string.Empty);
            smb.Text("password", v => form.SmbPassword = v);
            smb.Text("pattern", v => form.SmbPattern = v ?? string.Empty);
            smb.Bool("recursive", v => form.SmbRecursive = v);
            smb.Choice("postAction", ["none", "delete", "move"], v => form.SmbPostAction = v);
            smb.Text("moveToPath", v => form.SmbMoveToPath = v);
        }

        // The API sends the filters it wants kept (the page has a switch "all mail / filter" for that).
        form.MailFilterMode = "filter";

        await CheckReferencesAsync(references, errors, ct);
        ThrowIfAny(errors);
        return (form, tags);
    }

    /// <summary>The form for a test, browse or preview: <c>settings</c> of the body on top of the saved rule (or a new one).</summary>
    private async Task<ImportTaskForm> ImportProbeFormAsync(long id, JsonObject body, CancellationToken ct)
    {
        var settings = SettingsOf(body);
        return (await ImportFormAsync(id, settings, ct)).Form;
    }

    private static readonly IReadOnlyDictionary<string, string> ImportFields = new Dictionary<string, string>
    {
        [nameof(ImportTaskForm.Name)] = "name",
        [nameof(ImportTaskForm.CronExpression)] = "cron",
        [nameof(ImportTaskForm.LookbackDays)] = "lookbackDays",
        [nameof(ImportTaskForm.LookbackDate)] = "lookbackDate",
        [nameof(ImportTaskForm.SourcePath)] = "filesystem.sourcePath",
        [nameof(ImportTaskForm.MoveToPath)] = "filesystem.moveToPath",
        [nameof(ImportTaskForm.SmbHost)] = "smb.host",
        [nameof(ImportTaskForm.SmbShare)] = "smb.share",
        [nameof(ImportTaskForm.SmbUsername)] = "smb.username",
        [nameof(ImportTaskForm.Host)] = "mail.host",
        [nameof(ImportTaskForm.Username)] = "mail.username",
    };

    private sealed record ImportContext(
        Dictionary<long, ImportGroup> Groups,
        Dictionary<long, TaskRunSummary> LastRuns);

    private async Task<ImportContext> ImportContextAsync(IReadOnlyCollection<ImportTask> rules, CancellationToken ct)
    {
        var groupIds = rules.Where(r => r.GroupId != null).Select(r => r.GroupId!.Value).Distinct().ToList();
        var groups = await _db.ImportGroups.AsNoTracking()
            .Where(g => groupIds.Contains(g.Id) && g.UpdateState != UpdateState.Deleted)
            .ToDictionaryAsync(g => g.Id, ct);
        var lastRuns = await LastRunsAsync(TaskRunKind.Import, rules.Select(r => r.Id).ToList(), ct);
        return new ImportContext(groups, lastRuns);
    }

    private ImportTaskItem ImportItem(ImportTask rule, ImportContext context)
    {
        var group = rule.GroupId is long gid && context.Groups.TryGetValue(gid, out var g) ? g : null;
        return new ImportTaskItem
        {
            Id = rule.Id,
            Name = rule.Name,
            Type = ImportTypeName(rule.Type),
            Enabled = rule.IsEnabled,
            Cron = rule.CronExpression,
            Group = group is null ? null : new NamedRef(group.Id, group.Name),
            Priority = rule.Priority,
            Busy = _queue.IsBusy(TaskRunKind.Import, rule.Id),
            LastRun = context.LastRuns.GetValueOrDefault(rule.Id),
            // A rule in a group runs with its group (the scheduler skips its own schedule).
            NextRun = group is not null
                ? (rule.IsEnabled && group.IsEnabled ? NextRun(group.CronExpression) : null)
                : (rule.IsEnabled ? NextRun(rule.CronExpression) : null),
        };
    }

    private async Task<ImportTaskAnswer> ImportAnswerAsync(ImportTask rule, CancellationToken ct)
    {
        var item = ImportItem(rule, await ImportContextAsync([rule], ct));
        var form = new ImportTaskForm();
        var tagIds = ImportTaskService.Load(rule, form);
        var names = await NamesAsync(ct, (RefKind.StorageLocation, [form.StorageLocationId]), (RefKind.Recipient, [form.RecipientId]), (RefKind.Correspondent, [form.CorrespondentId]),
            (RefKind.DocumentType, [form.DocumentTypeId]), (RefKind.Project, [form.ProjectId]), (RefKind.User, [form.OwnerUserId]),
            (RefKind.Tag, tagIds.Select(t => (long?)t).ToArray()), (RefKind.Connection, [form.MailConnectionId, form.SmbConnectionId]));

        FilesystemImportAnswer? filesystem = null;
        MailImportAnswer? mail = null;
        SmbImportAnswer? smb = null;
        switch (rule.Type)
        {
            case ImportTaskType.Filesystem:
                filesystem = new FilesystemImportAnswer
                {
                    SourcePath = form.SourcePath, Pattern = form.Pattern, Recursive = form.Recursive, PostAction = form.PostAction, MoveToPath = form.MoveToPath,
                };
                break;
            case ImportTaskType.Smb:
                var smbSettings = TaskSettingsJson.Read<SmbImportSettings>(rule.SettingsJson);
                smb = new SmbImportAnswer
                {
                    Connection = names.Ref(RefKind.Connection, form.SmbConnectionId),
                    Host = form.SmbHost, Share = form.SmbShare, Path = form.SmbPath, Domain = form.SmbDomain, Username = form.SmbUsername,
                    HasPassword = !string.IsNullOrEmpty(smbSettings.ProtectedPassword),
                    Pattern = form.SmbPattern, Recursive = form.SmbRecursive, PostAction = form.SmbPostAction, MoveToPath = form.SmbMoveToPath,
                };
                break;
            default:
                var mailSettings = TaskSettingsJson.Read<MailImportSettings>(rule.SettingsJson);
                mail = new MailImportAnswer
                {
                    Connection = names.Ref(RefKind.Connection, form.MailConnectionId),
                    Host = form.Host, Port = form.Port, UseSsl = form.UseSsl, Username = form.Username,
                    HasPassword = !string.IsNullOrEmpty(mailSettings.ProtectedPassword),
                    Folder = form.Folder, OnlyUnread = form.OnlyUnread,
                    FromFilter = form.FromFilter, ToFilter = form.ToFilter, SubjectFilter = form.SubjectFilter,
                    SenderRegex = form.SenderRegex, SubjectRegex = form.SubjectRegex,
                    FilterWhere = form.MailFilterWhere is "server" or "local" ? form.MailFilterWhere : "auto",
                    AttachmentExtensions = form.AttachmentExtensions, ImportBodyAsPdf = form.ImportBodyAsPdf,
                    MarkSeen = form.MailMarkSeen, Flag = form.MailMarkFlagged, PostAction = form.MailPostAction, MoveToFolder = form.MailMoveToFolder,
                };
                break;
        }

        return new ImportTaskAnswer
        {
            Id = item.Id,
            Name = item.Name,
            Type = item.Type,
            Enabled = item.Enabled,
            Cron = item.Cron,
            Group = item.Group,
            Priority = item.Priority,
            Busy = item.Busy,
            LastRun = item.LastRun,
            NextRun = item.NextRun,
            HasSyncState = !string.IsNullOrWhiteSpace(rule.SyncState),
            DocumentCount = await _db.Documents.CountAsync(d => d.ImportTaskId == rule.Id && d.UpdateState != UpdateState.Deleted, ct),
            StorageLocation = names.Ref(RefKind.StorageLocation, form.StorageLocationId),
            Recipient = names.Ref(RefKind.Recipient, form.RecipientId),
            Correspondent = names.Ref(RefKind.Correspondent, form.CorrespondentId),
            DocumentType = names.Ref(RefKind.DocumentType, form.DocumentTypeId),
            Project = names.Ref(RefKind.Project, form.ProjectId),
            Tags = tagIds.Select(t => names.Ref(RefKind.Tag, t)).OfType<NamedRef>().ToList(),
            Owner = names.Ref(RefKind.User, form.OwnerUserId),
            SkipInbox = form.SkipInbox,
            IsCommon = form.IsCommon,
            LookbackMode = form.LookbackMode,
            LookbackDays = form.LookbackDays,
            LookbackDate = ImportTaskService.ParseDay(form.LookbackDate) is { } day ? DateOnly.FromDateTime(day) : null,
            MaxPerRun = form.MaxPerRun,
            Filesystem = filesystem,
            Mail = mail,
            Smb = smb,
        };
    }

    private ApiException NoImport() => new(404, "id", _l["There is no such import rule."].Value);

    // ================================================================ import groups

    public async Task<IReadOnlyList<ImportGroupAnswer>> GroupListAsync(CancellationToken ct)
    {
        var groups = await _db.ImportGroups.AsNoTracking().Where(g => g.UpdateState != UpdateState.Deleted).OrderBy(g => g.Name).ToListAsync(ct);
        var answers = new List<ImportGroupAnswer>();
        foreach (var group in groups)
        {
            answers.Add(await GroupAnswerAsync(group, ct));
        }

        return answers;
    }

    public async Task<ImportGroupAnswer> GroupGetAsync(long id, CancellationToken ct)
        => await GroupAnswerAsync(await _groups.FindAsync(id, ct) ?? throw NoGroup(), ct);

    public async Task<ImportGroupAnswer> GroupSaveAsync(long id, JsonObject body, CancellationToken ct)
    {
        var (form, tags) = await GroupFormAsync(id, body, ct);
        var result = await _groups.SaveAsync(id, form, tags, ct);
        if (result.NotFound)
        {
            throw NoGroup();
        }

        if (result.Entity is null)
        {
            throw new TaskApiInvalid(Rename(result.Errors, GroupFields));
        }

        return await GroupGetAsync(result.Entity.Id, ct);
    }

    public async Task GroupDeleteAsync(long id, CancellationToken ct)
    {
        if (!await _groups.DeleteAsync(id, ct))
        {
            throw NoGroup();
        }
    }

    public async Task<TaskActionAnswer> GroupRunAsync(long id, CancellationToken ct) => await _groups.RunAsync(id, ct) switch
    {
        TaskActionOutcome.NotFound => throw NoGroup(),
        TaskActionOutcome.Busy => throw new ApiException(409, string.Empty, _l["This group is already running."].Value),
        _ => new TaskActionAnswer(true, _l["Group queued"].Value),
    };

    public async Task<TaskActionAnswer> GroupResetAsync(long id, CancellationToken ct) => await _groups.ResetAsync(id, ct) switch
    {
        TaskActionOutcome.NotFound => throw NoGroup(),
        TaskActionOutcome.Busy => throw new ApiException(409, string.Empty, _l["The group is running right now. Start over when it has finished."].Value),
        _ => new TaskActionAnswer(true, _l["Started over: the position is forgotten and deleted documents of this rule can be imported again."].Value),
    };

    public async Task<TaskTestAnswer> GroupTestAsync(long id, JsonObject body, CancellationToken ct)
    {
        var (form, _) = await GroupFormAsync(id, SettingsOf(body), ct);
        var (ok, message) = await _groups.TestAsync(form, ct);
        return new TaskTestAnswer(ok, message);
    }

    public async Task<TaskBrowseAnswer> GroupBrowseAsync(long id, JsonObject body, CancellationToken ct)
    {
        var (scope, path) = BrowseScope(body);
        var (form, _) = await GroupFormAsync(id, SettingsOf(body), ct);
        return await BrowseAsync(() => _groups.BrowseAsync(form, scope, path, ct));
    }

    public async Task<ImportGroupAnswer> GroupAddRuleAsync(long id, JsonObject body, CancellationToken ct)
    {
        _ = await _groups.FindAsync(id, ct) ?? throw NoGroup();
        var errors = new Dictionary<string, string>();
        long? ruleId = null;
        new BodyFields(body, string.Empty, errors, _l, []).Id("ruleId", RefKind.None, v => ruleId = v);
        if (ruleId is null)
        {
            errors.TryAdd("ruleId", _l["Choose a single rule (one that is in no group)."].Value);
        }

        ThrowIfAny(errors);
        if (!await _groups.AddRuleAsync(id, ruleId!.Value, ct))
        {
            throw new ApiException(400, "ruleId", _l["Choose a single rule (one that is in no group)."].Value);
        }

        return await GroupGetAsync(id, ct);
    }

    public async Task<ImportGroupAnswer> GroupRemoveRuleAsync(long id, long ruleId, CancellationToken ct)
    {
        _ = await _groups.FindAsync(id, ct) ?? throw NoGroup();
        if (!await _groups.RemoveRuleAsync(id, ruleId, ct))
        {
            throw new ApiException(404, "ruleId", _l["The rule is not in this group."].Value);
        }

        return await GroupGetAsync(id, ct);
    }

    public async Task<ImportGroupAnswer> GroupMoveRuleAsync(long id, long ruleId, JsonObject body, CancellationToken ct)
    {
        _ = await _groups.FindAsync(id, ct) ?? throw NoGroup();
        var errors = new Dictionary<string, string>();
        string? direction = null;
        new BodyFields(body, string.Empty, errors, _l, []).Choice("direction", ["up", "down"], v => direction = v);
        if (direction is null)
        {
            errors.TryAdd("direction", _l["Use one of: {0}.", "up, down"].Value);
        }

        ThrowIfAny(errors);
        if (!await _groups.MoveAsync(id, ruleId, direction == "up" ? -1 : 1, ct))
        {
            throw new ApiException(404, "ruleId", _l["The rule is not in this group."].Value);
        }

        return await GroupGetAsync(id, ct);
    }

    public async Task<IReadOnlyList<TaskRunAnswer>> GroupRunsAsync(long id, int limit, CancellationToken ct)
    {
        var group = await _groups.FindAsync(id, ct) ?? throw NoGroup();
        return await RunsOfAsync(TaskRunKind.ImportGroup, group.Id, group.Name, limit, ct);
    }

    public async Task<ImportedDocuments> GroupDocumentsAsync(long id, int limit, CancellationToken ct)
    {
        _ = await _groups.FindAsync(id, ct) ?? throw NoGroup();
        var ids = await _db.ImportTasks.AsNoTracking().Where(t => t.GroupId == id && t.UpdateState != UpdateState.Deleted).Select(t => t.Id).ToListAsync(ct);
        return await DocumentsOfAsync(ids, limit, ct);
    }

    private async Task<(ImportGroupForm Form, long[] Tags)> GroupFormAsync(long id, JsonObject body, CancellationToken ct)
    {
        var form = new ImportGroupForm();
        var tags = Array.Empty<long>();
        if (id != 0)
        {
            var group = await _groups.FindAsync(id, ct) ?? throw NoGroup();
            tags = ImportGroupService.Load(group, form);
        }

        var errors = new Dictionary<string, string>();
        var references = new List<Reference>();
        var fields = new BodyFields(body, string.Empty, errors, _l, references);
        fields.Text("name", v => form.Name = v ?? string.Empty);
        fields.Bool("enabled", v => form.IsEnabled = v);
        fields.Text("cron", v => form.CronExpression = v);
        fields.Id("storageLocationId", RefKind.StorageLocation, v => form.StorageLocationId = v);
        fields.Id("ownerUserId", RefKind.User, v => form.OwnerUserId = v);
        fields.Bool("isCommon", v => form.IsCommon = v);
        fields.Bool("skipInbox", v => form.SkipInbox = v);
        fields.Id("recipientId", RefKind.Recipient, v => form.RecipientId = v);
        fields.Id("projectId", RefKind.Project, v => form.ProjectId = v);
        fields.Ids("tagIds", RefKind.Tag, v => tags = v);

        if (fields.IsNull("source"))
        {
            form.SourceType = null;
            form.MailConnectionId = form.SmbConnectionId = null;
            form.SourceShare = form.SourcePath = form.MailFolder = null;
        }
        else if (fields.Object("source") is { } source)
        {
            // what the group reads from now; a field not sent keeps what the group had
            var type = form.SourceType is int t ? (ImportTaskType?)t : null;
            var connectionId = type is ImportTaskType.Imap or ImportTaskType.Pop3 ? form.MailConnectionId : form.SmbConnectionId;
            var path = type == ImportTaskType.Imap ? form.MailFolder : form.SourcePath;
            source.Choice("type", ImportTypes, v => type = ParseImportType(v));
            source.Id("connectionId", type is ImportTaskType.Smb ? RefKind.SmbConnection : RefKind.MailConnection, v => connectionId = v);
            source.Text("share", v => form.SourceShare = v);
            source.Text("path", v => path = v);
            if (type is null && !errors.ContainsKey("source.type"))
            {
                errors.TryAdd("source.type", _l["Use one of: {0}.", string.Join(", ", ImportTypes)].Value);
            }

            form.SourceType = type is ImportTaskType chosen ? (int)chosen : null;
            form.MailConnectionId = type is ImportTaskType.Imap or ImportTaskType.Pop3 ? connectionId : null;
            form.SmbConnectionId = type == ImportTaskType.Smb ? connectionId : null;
            form.MailFolder = type == ImportTaskType.Imap ? path : null;
            form.SourcePath = type == ImportTaskType.Imap ? null : path;
        }

        await CheckReferencesAsync(references, errors, ct);
        ThrowIfAny(errors);
        return (form, tags);
    }

    private static readonly IReadOnlyDictionary<string, string> GroupFields = new Dictionary<string, string>
    {
        [nameof(ImportGroupForm.Name)] = "name",
        [nameof(ImportGroupForm.CronExpression)] = "cron",
        [nameof(ImportGroupForm.MailConnectionId)] = "source.connectionId",
        [nameof(ImportGroupForm.SmbConnectionId)] = "source.connectionId",
        [nameof(ImportGroupForm.SourceShare)] = "source.share",
        [nameof(ImportGroupForm.SourcePath)] = "source.path",
    };

    private async Task<ImportGroupAnswer> GroupAnswerAsync(ImportGroup group, CancellationToken ct)
    {
        var rules = await _db.ImportTasks.AsNoTracking()
            .Where(t => t.GroupId == group.Id && t.UpdateState != UpdateState.Deleted)
            .OrderBy(t => t.Priority).ThenBy(t => t.Id)
            .ToListAsync(ct);
        var ruleRuns = await LastRunsAsync(TaskRunKind.Import, rules.Select(r => r.Id).ToList(), ct);
        var groupRuns = await LastRunsAsync(TaskRunKind.ImportGroup, [group.Id], ct);
        var tagIds = ImportGroupDefaults.ParseTagIds(group.TagIds);
        var names = await NamesAsync(ct, (RefKind.StorageLocation, [group.StorageLocationId]), (RefKind.User, [group.OwnerUserId]),
            (RefKind.Recipient, [group.RecipientId]), (RefKind.Project, [group.ProjectId]), (RefKind.Tag, tagIds.Select(t => (long?)t).ToArray()), (RefKind.Connection, [group.SourceConnectionId]));

        return new ImportGroupAnswer
        {
            Id = group.Id,
            Name = group.Name,
            Enabled = group.IsEnabled,
            Cron = group.CronExpression,
            Busy = _queue.IsBusy(TaskRunKind.ImportGroup, group.Id),
            LastRun = groupRuns.GetValueOrDefault(group.Id),
            NextRun = group.IsEnabled ? NextRun(group.CronExpression) : null,
            Source = group.SourceType is ImportTaskType type
                ? new ImportGroupSource
                {
                    Type = ImportTypeName(type),
                    Connection = names.Ref(RefKind.Connection, group.SourceConnectionId),
                    Share = group.SourceShare,
                    Path = group.SourcePath,
                }
                : null,
            StorageLocation = names.Ref(RefKind.StorageLocation, group.StorageLocationId),
            Owner = names.Ref(RefKind.User, group.OwnerUserId),
            IsCommon = group.IsCommon,
            SkipInbox = group.SkipInbox,
            Recipient = names.Ref(RefKind.Recipient, group.RecipientId),
            Project = names.Ref(RefKind.Project, group.ProjectId),
            Tags = tagIds.Select(t => names.Ref(RefKind.Tag, t)).OfType<NamedRef>().ToList(),
            Rules = rules.Select(r => new ImportGroupRule(r.Id, r.Name, ImportTypeName(r.Type), r.IsEnabled, r.Priority, ruleRuns.GetValueOrDefault(r.Id))).ToList(),
        };
    }

    private ApiException NoGroup() => new(404, "id", _l["There is no such import group."].Value);

    // ================================================================ export tasks

    public async Task<IReadOnlyList<ExportTaskItem>> ExportListAsync(string? q, string? type, bool? enabled, CancellationToken ct)
    {
        IQueryable<ExportTask> query = _db.ExportTasks.AsNoTracking().Where(t => t.UpdateState != UpdateState.Deleted);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = $"%{q.Trim()}%";
            query = query.Where(t => EF.Functions.ILike(t.Name, pattern));
        }

        if (!string.IsNullOrWhiteSpace(type))
        {
            var wanted = ParseExportType(Choice("type", type, ExportTypes));
            query = query.Where(t => t.Type == wanted);
        }

        if (enabled is bool on)
        {
            query = query.Where(t => t.IsEnabled == on);
        }

        var tasks = await query.OrderBy(t => t.Name).ThenBy(t => t.Id).ToListAsync(ct);
        var lastRuns = await LastRunsAsync(TaskRunKind.Export, tasks.Select(t => t.Id).ToList(), ct);
        return tasks.Select(t => ExportItem(t, lastRuns)).ToList();
    }

    public async Task<ExportTaskAnswer> ExportGetAsync(long id, CancellationToken ct)
    {
        var task = await _exports.FindAsync(id, ct) ?? throw NoExport();
        var item = ExportItem(task, await LastRunsAsync(TaskRunKind.Export, [task.Id], ct));
        var form = new ExportTaskForm();
        var tagIds = ExportTaskService.Load(task, form);
        BackupAnswer? backup = null;
        DocumentExportAnswer? export = null;
        if (task.Type == ExportTaskType.Backup)
        {
            backup = new BackupAnswer(form.TargetPath, form.IncludeConfig, form.IncludeDocuments, form.Retention);
        }
        else
        {
            var names = await NamesAsync(ct, (RefKind.Tag, tagIds.Select(t => (long?)t).ToArray()), (RefKind.Recipient, [form.RecipientId]), (RefKind.Correspondent, [form.CorrespondentId]),
                (RefKind.DocumentType, [form.DocumentTypeId]), (RefKind.Project, [form.ProjectId]), (RefKind.User, [form.OwnerUserId]),
                (RefKind.StorageLocation, [form.SourceLocationId, form.TargetLocationId]));
            export = new DocumentExportAnswer
            {
                Tags = tagIds.Select(t => names.Ref(RefKind.Tag, t)).OfType<NamedRef>().ToList(),
                Recipient = names.Ref(RefKind.Recipient, form.RecipientId),
                Correspondent = names.Ref(RefKind.Correspondent, form.CorrespondentId),
                DocumentType = names.Ref(RefKind.DocumentType, form.DocumentTypeId),
                Project = names.Ref(RefKind.Project, form.ProjectId),
                Owner = names.Ref(RefKind.User, form.OwnerUserId),
                SourceLocation = names.Ref(RefKind.StorageLocation, form.SourceLocationId),
                SourceFolder = form.SourceFolder,
                TargetLocation = names.Ref(RefKind.StorageLocation, form.TargetLocationId),
                PathTemplate = form.PathTemplate,
            };
        }

        return new ExportTaskAnswer
        {
            Id = item.Id, Name = item.Name, Type = item.Type, Enabled = item.Enabled, Cron = item.Cron, Busy = item.Busy,
            LastRun = item.LastRun, NextRun = item.NextRun, Backup = backup, Export = export,
            Mail = task.Type == ExportTaskType.Mail ? new ForwardMailAnswer(form.MailTo ?? string.Empty, form.MailSubject ?? string.Empty, form.MailText) : null,
            Webhook = task.Type == ExportTaskType.Webhook ? new ForwardWebhookAnswer(form.WebhookUrl ?? string.Empty, form.HasWebhookToken, form.WebhookWithFile) : null,
        };
    }

    public async Task<ExportTaskAnswer> ExportSaveAsync(long id, JsonObject body, CancellationToken ct)
    {
        var form = new ExportTaskForm();
        var tags = Array.Empty<long>();
        if (id != 0)
        {
            var task = await _exports.FindAsync(id, ct) ?? throw NoExport();
            tags = ExportTaskService.Load(task, form);
        }

        var errors = new Dictionary<string, string>();
        var references = new List<Reference>();
        var fields = new BodyFields(body, string.Empty, errors, _l, references);
        fields.Text("name", v => form.Name = v ?? string.Empty);
        fields.Choice("type", ExportTypes, v => form.Type = ParseExportType(v));
        fields.Bool("enabled", v => form.IsEnabled = v);
        fields.Text("cron", v => form.CronExpression = v);
        if (fields.Object("backup") is { } backup)
        {
            backup.Text("targetPath", v => form.TargetPath = v ?? string.Empty);
            backup.Bool("includeConfig", v => form.IncludeConfig = v);
            backup.Bool("includeDocuments", v => form.IncludeDocuments = v);
            backup.Int("retention", v => form.Retention = v);
        }

        if (fields.Object("export") is { } export)
        {
            export.Ids("tagIds", RefKind.Tag, v => tags = v);
            export.Id("recipientId", RefKind.Recipient, v => form.RecipientId = v);
            export.Id("correspondentId", RefKind.Correspondent, v => form.CorrespondentId = v);
            export.Id("documentTypeId", RefKind.DocumentType, v => form.DocumentTypeId = v);
            export.Id("projectId", RefKind.Project, v => form.ProjectId = v);
            export.Id("ownerUserId", RefKind.User, v => form.OwnerUserId = v);
            export.Id("sourceLocationId", RefKind.StorageLocation, v => form.SourceLocationId = v);
            export.Text("sourceFolder", v => form.SourceFolder = v);
            export.Id("targetLocationId", RefKind.StorageLocation, v => form.TargetLocationId = v);
            export.Text("pathTemplate", v => form.PathTemplate = v ?? string.Empty);
        }

        if (fields.Object("mail") is { } mail)
        {
            mail.Text("to", v => form.MailTo = v);
            mail.Text("subject", v => form.MailSubject = v);
            mail.Text("text", v => form.MailText = v);
        }

        if (fields.Object("webhook") is { } webhook)
        {
            webhook.Text("url", v => form.WebhookUrl = v);
            webhook.Text("token", v => form.WebhookToken = v);
            form.ClearWebhookToken = webhook.IsNull("token");
            webhook.Bool("withFile", v => form.WebhookWithFile = v);
        }

        await CheckReferencesAsync(references, errors, ct);
        ThrowIfAny(errors);

        var result = await _exports.SaveAsync(id, form, tags, ct);
        if (result.NotFound)
        {
            throw NoExport();
        }

        if (result.Entity is null)
        {
            throw new TaskApiInvalid(Rename(result.Errors, ExportFields));
        }

        return await ExportGetAsync(result.Entity.Id, ct);
    }

    public async Task ExportDeleteAsync(long id, CancellationToken ct)
    {
        if (!await _exports.DeleteAsync(id, ct))
        {
            throw NoExport();
        }
    }

    public async Task<TaskActionAnswer> ExportRunAsync(long id, CancellationToken ct)
    {
        var task = await _exports.FindAsync(id, ct) ?? throw NoExport();
        return await _exports.RunAsync(id, ct) switch
        {
            TaskActionOutcome.NotFound => throw NoExport(),
            TaskActionOutcome.Busy => throw new ApiException(409, string.Empty, _l["The export task is already queued or running."].Value),
            _ => new TaskActionAnswer(true, _l["Export task \"{0}\" queued to run now.", task.Name].Value),
        };
    }

    public async Task<IReadOnlyList<TaskRunAnswer>> ExportRunsAsync(long id, int limit, CancellationToken ct)
    {
        var task = await _exports.FindAsync(id, ct) ?? throw NoExport();
        return await RunsOfAsync(TaskRunKind.Export, task.Id, task.Name, limit, ct);
    }

    private static readonly IReadOnlyDictionary<string, string> ExportFields = new Dictionary<string, string>
    {
        [nameof(ExportTaskForm.Name)] = "name",
        [nameof(ExportTaskForm.CronExpression)] = "cron",
        [nameof(ExportTaskForm.TargetLocationId)] = "export.targetLocationId",
        [nameof(ExportTaskForm.TargetPath)] = "backup.targetPath",
        [nameof(ExportTaskForm.Retention)] = "backup.retention",
        [nameof(ExportTaskForm.MailTo)] = "mail.to",
        [nameof(ExportTaskForm.WebhookUrl)] = "webhook.url",
        [nameof(ExportTaskForm.WebhookToken)] = "webhook.token",
    };

    private ExportTaskItem ExportItem(ExportTask task, Dictionary<long, TaskRunSummary> lastRuns) => new()
    {
        Id = task.Id,
        Name = task.Name,
        Type = ExportTypeName(task.Type),
        Enabled = task.IsEnabled,
        Cron = task.CronExpression,
        Busy = _queue.IsBusy(TaskRunKind.Export, task.Id),
        LastRun = lastRuns.GetValueOrDefault(task.Id),
        NextRun = task.IsEnabled ? NextRun(task.CronExpression) : null,
    };

    private ApiException NoExport() => new(404, "id", _l["There is no such export task."].Value);

    // ================================================================ task history

    public async Task<TaskRunPage> RunListAsync(string? kind, string? state, string? q, string? sort, int page, int pageSize, CancellationToken ct)
    {
        IQueryable<TaskRun> query = _db.TaskRuns.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(kind))
        {
            var wanted = ParseRunKind(Choice("kind", kind, RunKinds));
            query = query.Where(r => r.Kind == wanted);
        }

        if (!string.IsNullOrWhiteSpace(state))
        {
            var wanted = Enum.Parse<TaskRunState>(Choice("state", state, RunStates), ignoreCase: true);
            query = query.Where(r => r.State == wanted);
        }

        if (!string.IsNullOrWhiteSpace(q))
        {
            // A run only knows the id of its task; the names live in four tables, one per kind.
            var pattern = $"%{q.Trim()}%";
            var matchImport = await _db.ImportTasks.AsNoTracking().Where(t => EF.Functions.ILike(t.Name, pattern)).Select(t => t.Id).ToListAsync(ct);
            var matchExport = await _db.ExportTasks.AsNoTracking().Where(t => EF.Functions.ILike(t.Name, pattern)).Select(t => t.Id).ToListAsync(ct);
            var matchLocation = await _db.StorageLocations.AsNoTracking().Where(t => EF.Functions.ILike(t.Name, pattern)).Select(t => t.Id).ToListAsync(ct);
            var matchGroup = await _db.ImportGroups.AsNoTracking().Where(t => EF.Functions.ILike(t.Name, pattern)).Select(t => t.Id).ToListAsync(ct);
            query = query.Where(r =>
                (r.Kind == TaskRunKind.Import && matchImport.Contains(r.TaskId))
                || (r.Kind == TaskRunKind.Export && matchExport.Contains(r.TaskId))
                || ((r.Kind == TaskRunKind.Scan || r.Kind == TaskRunKind.Align) && matchLocation.Contains(r.TaskId))
                || (r.Kind == TaskRunKind.ImportGroup && matchGroup.Contains(r.TaskId)));
        }

        if (!string.IsNullOrWhiteSpace(sort))
        {
            Choice("sort", sort, ["started_desc", "started_asc"]);
        }

        query = string.Equals(sort, "started_asc", StringComparison.OrdinalIgnoreCase)
            ? query.OrderBy(r => r.StartedAt).ThenBy(r => r.Id)
            : query.OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id);

        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 500);
        var total = await query.CountAsync(ct);
        var runs = await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var names = await TaskNamesAsync(runs, ct);
        return new TaskRunPage(runs.Select(r => RunAnswer(r, names, withLog: false)).ToList(), total, page, pageSize);
    }

    public async Task<TaskRunAnswer> RunGetAsync(long id, CancellationToken ct)
    {
        var run = await _db.TaskRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw NoRun();
        return RunAnswer(run, await TaskNamesAsync([run], ct), withLog: true);
    }

    /// <summary>Stops a run that is running now (by its id).</summary>
    public async Task<TaskActionAnswer> RunCancelAsync(long id, CancellationToken ct)
    {
        var run = await _db.TaskRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw NoRun();
        if (run.State != TaskRunState.Running || !_queue.Cancel(run.Kind, run.TaskId))
        {
            throw new ApiException(409, string.Empty, _l["Nothing is running there."].Value);
        }

        return new TaskActionAnswer(true, _l["Stopping … the run ends at its next checkpoint."].Value);
    }

    /// <summary>Stops what runs or waits in the queue for a task (a queued run has no id yet), as the web's "Stop".</summary>
    public TaskActionAnswer CancelTask(JsonObject body)
    {
        var errors = new Dictionary<string, string>();
        var fields = new BodyFields(body, string.Empty, errors, _l, []);
        string? kind = null;
        long? taskId = null;
        fields.Choice("kind", RunKinds, v => kind = v);
        fields.Id("taskId", RefKind.None, v => taskId = v);
        if (kind is null)
        {
            errors.TryAdd("kind", _l["Use one of: {0}.", string.Join(", ", RunKinds)].Value);
        }

        if (taskId is null)
        {
            errors.TryAdd("taskId", _l["Expected a whole number."].Value);
        }

        ThrowIfAny(errors);
        if (!_queue.Cancel(ParseRunKind(kind!), taskId!.Value))
        {
            throw new ApiException(409, string.Empty, _l["Nothing is running there."].Value);
        }

        return new TaskActionAnswer(true, _l["Stopping … the run ends at its next checkpoint."].Value);
    }

    private ApiException NoRun() => new(404, "id", _l["There is no such run."].Value);

    private async Task<IReadOnlyList<TaskRunAnswer>> RunsOfAsync(TaskRunKind kind, long taskId, string name, int limit, CancellationToken ct)
    {
        var runs = await _db.TaskRuns.AsNoTracking()
            .Where(r => r.Kind == kind && r.TaskId == taskId)
            .OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id)
            .Take(Math.Clamp(limit, 1, 100))
            .ToListAsync(ct);
        var names = new Dictionary<(TaskRunKind, long), string> { [(kind, taskId)] = name };
        return runs.Select(r => RunAnswer(r, names, withLog: false)).ToList();
    }

    private async Task<Dictionary<(TaskRunKind, long), string>> TaskNamesAsync(IReadOnlyCollection<TaskRun> runs, CancellationToken ct)
    {
        List<long> Ids(params TaskRunKind[] kinds) => runs.Where(r => kinds.Contains(r.Kind)).Select(r => r.TaskId).Distinct().ToList();
        var importIds = Ids(TaskRunKind.Import);
        var exportIds = Ids(TaskRunKind.Export);
        var groupIds = Ids(TaskRunKind.ImportGroup);
        var locationIds = Ids(TaskRunKind.Scan, TaskRunKind.Align);
        var names = new Dictionary<(TaskRunKind, long), string>();
        foreach (var t in await _db.ImportTasks.AsNoTracking().Where(t => importIds.Contains(t.Id)).Select(t => new { t.Id, t.Name }).ToListAsync(ct))
        {
            names[(TaskRunKind.Import, t.Id)] = t.Name;
        }

        foreach (var t in await _db.ExportTasks.AsNoTracking().Where(t => exportIds.Contains(t.Id)).Select(t => new { t.Id, t.Name }).ToListAsync(ct))
        {
            names[(TaskRunKind.Export, t.Id)] = t.Name;
        }

        foreach (var t in await _db.ImportGroups.AsNoTracking().Where(t => groupIds.Contains(t.Id)).Select(t => new { t.Id, t.Name }).ToListAsync(ct))
        {
            names[(TaskRunKind.ImportGroup, t.Id)] = t.Name;
        }

        foreach (var t in await _db.StorageLocations.AsNoTracking().Where(t => locationIds.Contains(t.Id)).Select(t => new { t.Id, t.Name }).ToListAsync(ct))
        {
            names[(TaskRunKind.Scan, t.Id)] = t.Name;
            names[(TaskRunKind.Align, t.Id)] = t.Name;
        }

        return names;
    }

    private static TaskRunAnswer RunAnswer(TaskRun run, Dictionary<(TaskRunKind, long), string> names, bool withLog) => new()
    {
        Id = run.Id,
        Kind = RunKindName(run.Kind),
        TaskId = run.TaskId,
        TaskName = names.TryGetValue((run.Kind, run.TaskId), out var name) ? name : $"#{run.TaskId} (deleted)",
        State = run.State.ToString().ToLowerInvariant(),
        StartedAt = run.StartedAt,
        FinishedAt = run.FinishedAt,
        DurationSeconds = run.FinishedAt is { } finished ? Math.Round((finished - run.StartedAt).TotalSeconds, 1) : null,
        ItemsProcessed = run.ItemsProcessed,
        Log = withLog ? run.Log ?? string.Empty : null,
    };

    private async Task<Dictionary<long, TaskRunSummary>> LastRunsAsync(TaskRunKind kind, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<long, TaskRunSummary>();
        }

        // the latest by start, as the pages show it
        var latest = await _db.TaskRuns.AsNoTracking()
            .Where(r => r.Kind == kind && ids.Contains(r.TaskId))
            .GroupBy(r => r.TaskId)
            .Select(g => g.OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id).First())
            .ToListAsync(ct);
        return latest.ToDictionary(r => r.TaskId, r => new TaskRunSummary
        {
            Id = r.Id, State = r.State.ToString().ToLowerInvariant(), StartedAt = r.StartedAt, FinishedAt = r.FinishedAt, ItemsProcessed = r.ItemsProcessed,
        });
    }

    private async Task<ImportedDocuments> DocumentsOfAsync(IReadOnlyCollection<long> ruleIds, int limit, CancellationToken ct)
    {
        var docs = _db.Documents.AsNoTracking()
            .Where(d => d.ImportTaskId != null && ruleIds.Contains(d.ImportTaskId.Value) && d.UpdateState != UpdateState.Deleted);
        var items = await docs
            .OrderByDescending(d => d.CreateDate).ThenByDescending(d => d.Id)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(d => new ImportedDocument(d.Id, d.Title, d.CreateDate))
            .ToListAsync(ct);
        return new ImportedDocuments(await docs.CountAsync(ct), items);
    }

    // ================================================================ connections

    public async Task<IReadOnlyList<ConnectionAnswer>> ConnectionListAsync(string? q, string? kind, CancellationToken ct)
    {
        IQueryable<Connection> query = _db.Connections.AsNoTracking().Where(c => c.UpdateState != UpdateState.Deleted);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = $"%{q.Trim()}%";
            query = query.Where(c => EF.Functions.ILike(c.Name, pattern) || (c.Username != null && EF.Functions.ILike(c.Username, pattern)));
        }

        if (!string.IsNullOrWhiteSpace(kind))
        {
            var wanted = (ConnectionKind)Array.IndexOf(ConnectionKinds, Choice("kind", kind, ConnectionKinds));
            query = query.Where(c => c.Kind == wanted);
        }

        return (await query.OrderBy(c => c.Name).ThenBy(c => c.Id).ToListAsync(ct)).Select(ConnectionAnswerOf).ToList();
    }

    public async Task<ConnectionAnswer> ConnectionGetAsync(long id, CancellationToken ct)
        => ConnectionAnswerOf(await _connections.FindAsync(id, ct) ?? throw NoConnection());

    public async Task<ConnectionAnswer> ConnectionSaveAsync(long id, JsonObject body, CancellationToken ct)
    {
        var form = new ConnectionForm();
        if (id != 0)
        {
            ConnectionEditService.Load(await _connections.FindAsync(id, ct) ?? throw NoConnection(), form);
        }

        var errors = new Dictionary<string, string>();
        var fields = new BodyFields(body, string.Empty, errors, _l, []);
        fields.Text("name", v => form.Name = v ?? string.Empty);
        fields.Choice("kind", ConnectionKinds, v => form.Kind = Array.IndexOf(ConnectionKinds, v));
        fields.Choice("authMode", ["password", "oauth2"], v => form.AuthMode = v == "oauth2" ? (int)ConnectionAuthMode.OAuth2 : (int)ConnectionAuthMode.Password);
        fields.Choice("provider", ["none", "google", "microsoft"], v => form.Provider = v switch
        {
            "google" => (int)OAuthProvider.Google,
            "microsoft" => (int)OAuthProvider.Microsoft,
            _ => (int)OAuthProvider.None,
        });

        // one account field in the API: the login, or the e-mail address of an OAuth account
        string? account = form.OAuthEmail ?? form.Username;
        fields.Text("username", v => account = v);
        if (form.AuthMode == (int)ConnectionAuthMode.OAuth2)
        {
            form.OAuthEmail = account;
        }
        else
        {
            form.Username = account;
        }

        fields.Text("password", v => form.Password = v);
        fields.Text("domain", v => form.Domain = v);
        fields.Text("host", v => form.Host = v);
        fields.Int("port", v => form.Port = v);
        fields.Bool("useSsl", v => form.UseSsl = v);
        fields.Text("share", v => form.Share = v);
        fields.Text("path", v => form.SmbPath = v);
        fields.Text("rootFolderId", v => form.RootFolderId = v);
        fields.Text("driveId", v => form.OneDriveDriveId = v);
        fields.Text("rootItemId", v => form.OneDriveRootItemId = v);
        fields.Text("oauthClientId", v => form.OAuthClientId = v);
        fields.Text("oauthClientSecret", v => form.OAuthClientSecret = v);
        ThrowIfAny(errors);

        var result = await _connections.SaveAsync(id, form, ct);
        if (result.NotFound)
        {
            throw NoConnection();
        }

        if (result.Entity is null)
        {
            throw new TaskApiInvalid(Rename(result.Errors, ConnectionFields));
        }

        return ConnectionAnswerOf(result.Entity);
    }

    public async Task ConnectionDeleteAsync(long id, CancellationToken ct)
    {
        if (!await _connections.DeleteAsync(id, ct))
        {
            throw NoConnection();
        }
    }

    private static readonly IReadOnlyDictionary<string, string> ConnectionFields = new Dictionary<string, string>
    {
        [nameof(ConnectionForm.Name)] = "name",
        [nameof(ConnectionForm.AuthMode)] = "authMode",
        [nameof(ConnectionForm.Provider)] = "provider",
        [nameof(ConnectionForm.Username)] = "username",
        [nameof(ConnectionForm.OAuthEmail)] = "username",
        [nameof(ConnectionForm.Host)] = "host",
        [nameof(ConnectionForm.Password)] = "password",
        [nameof(ConnectionForm.OAuthClientId)] = "oauthClientId",
        [nameof(ConnectionForm.OAuthClientSecret)] = "oauthClientSecret",
        [nameof(ConnectionForm.OneDriveDriveId)] = "driveId",
        [nameof(ConnectionForm.OneDriveRootItemId)] = "rootItemId",
    };

    private ConnectionAnswer ConnectionAnswerOf(Connection c)
    {
        var form = new ConnectionForm();
        ConnectionEditService.Load(c, form);
        var isOAuth = c.AuthMode == ConnectionAuthMode.OAuth2;
        var isMail = c.Kind is ConnectionKind.Imap or ConnectionKind.Pop3;
        return new ConnectionAnswer
        {
            Id = c.Id,
            Name = c.Name,
            Kind = ConnectionKinds[(int)c.Kind],
            AuthMode = isOAuth ? "oauth2" : "password",
            Provider = c.Provider.ToString().ToLowerInvariant(),
            Username = c.Username,
            Domain = c.Kind == ConnectionKind.Smb ? c.Domain : null,
            Host = c.Kind is ConnectionKind.Smb || isMail ? form.Host : null,
            Port = isMail ? form.Port : null,
            UseSsl = isMail ? form.UseSsl : null,
            Share = c.Kind == ConnectionKind.Smb ? form.Share : null,
            Path = c.Kind == ConnectionKind.Smb ? form.SmbPath : null,
            RootFolderId = c.Kind == ConnectionKind.GoogleDrive ? form.RootFolderId : null,
            DriveId = c.Kind == ConnectionKind.OneDrive ? form.OneDriveDriveId : null,
            RootItemId = c.Kind == ConnectionKind.OneDrive ? form.OneDriveRootItemId : null,
            HasPassword = !string.IsNullOrEmpty(c.ProtectedPassword),
            OAuthClientId = c.OAuthClientId,
            HasClientSecret = !string.IsNullOrEmpty(c.ProtectedClientSecret),
            IsOAuthConnected = c.IsOAuthConnected,
            OAuthConnectedAt = c.OAuthConnectedUtc,
            ConnectUrl = isOAuth ? $"{PublicBaseUrl()}/System/Connections/Edit?id={c.Id}" : null,
            RedirectUri = isOAuth ? _oauth.RedirectUri() : null,
        };
    }

    private ApiException NoConnection() => new(404, "id", _l["There is no such connection."].Value);

    /// <summary>The address of MatPaper as the browser sees it (the public address in force, else the address of this request).</summary>
    private string PublicBaseUrl()
    {
        if (InstanceSettingsService.PublicUrlOf(_config, _platform) is { } configured)
        {
            return configured.TrimEnd('/');
        }

        var request = _http.HttpContext?.Request;
        return request is null ? string.Empty : $"{request.Scheme}://{request.Host}{request.PathBase}";
    }

    // ================================================================ storage locations and users

    public async Task<IReadOnlyList<TaskStorageLocation>> StorageLocationsAsync(CancellationToken ct)
        => (await _db.StorageLocations.AsNoTracking()
                .Where(s => s.UpdateState != UpdateState.Deleted)
                .OrderBy(s => s.Name).ThenBy(s => s.Id)
                .Select(s => new { s.Id, s.Name, s.Kind, s.IsDefault })
                .ToListAsync(ct))
            .Select(s => new TaskStorageLocation(s.Id, s.Name, s.Kind.ToString().ToLowerInvariant(), s.IsDefault, _queue.IsBusy(TaskRunKind.Scan, s.Id)))
            .ToList();

    /// <summary>"Search now" of a storage location (System → Storage locations).</summary>
    public async Task<TaskActionAnswer> ScanAsync(long id, CancellationToken ct)
    {
        var location = await _db.StorageLocations.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id && s.UpdateState != UpdateState.Deleted, ct)
            ?? throw new ApiException(404, "id", _l["Storage location not found."].Value);
        if (!_queue.Enqueue(TaskRunKind.Scan, location.Id, _user.UserId))
        {
            throw new ApiException(409, string.Empty, _l["A search for this location is already running."].Value);
        }

        return new TaskActionAnswer(true, _l["Search started for \"{0}\".", location.Name].Value);
    }

    /// <summary>The active users, for the owner fields.</summary>
    public async Task<IReadOnlyList<NamedRef>> UsersAsync(CancellationToken ct)
        => (await _db.Users.AsNoTracking()
                .Where(u => u.IsActive)
                .Select(u => new { u.Id, u.DisplayName, u.Username })
                .ToListAsync(ct))
            .Select(u => new NamedRef(u.Id, string.IsNullOrWhiteSpace(u.DisplayName) ? u.Username : u.DisplayName))
            .OrderBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    // ================================================================ helpers

    private DateTime? NextRun(string? cron)
        => string.IsNullOrWhiteSpace(cron) ? null : CronSchedule.Describe(cron, _fmt.TimeZone).NextUtc;

    public static string ImportTypeName(ImportTaskType type) => type switch
    {
        ImportTaskType.Imap => "imap",
        ImportTaskType.Pop3 => "pop3",
        ImportTaskType.Smb => "smb",
        _ => "filesystem",
    };

    private static ImportTaskType ParseImportType(string name) => name switch
    {
        "imap" => ImportTaskType.Imap,
        "pop3" => ImportTaskType.Pop3,
        "smb" => ImportTaskType.Smb,
        _ => ImportTaskType.Filesystem,
    };

    private static string RunKindName(TaskRunKind kind) => kind switch
    {
        TaskRunKind.Export => "export",
        TaskRunKind.Scan => "scan",
        TaskRunKind.Align => "align",
        TaskRunKind.ImportGroup => "importgroup",
        _ => "import",
    };

    private static TaskRunKind ParseRunKind(string name) => name switch
    {
        "export" => TaskRunKind.Export,
        "scan" => TaskRunKind.Scan,
        "align" => TaskRunKind.Align,
        "importgroup" => TaskRunKind.ImportGroup,
        _ => TaskRunKind.Import,
    };

    /// <summary>A value of a query that must be one of <paramref name="allowed"/> (case does not matter), else a 400 at its field.</summary>
    private string Choice(string field, string value, IReadOnlyList<string> allowed)
        => allowed.FirstOrDefault(a => string.Equals(a, value.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiException(400, field, _l["Use one of: {0}.", string.Join(", ", allowed)].Value);

    /// <summary>The <c>settings</c> of a test, browse or preview body (empty: the saved settings as they are).</summary>
    private JsonObject SettingsOf(JsonObject body)
    {
        if (!TryGet(body, "settings", out var node) || node is null)
        {
            return new JsonObject();
        }

        return node as JsonObject ?? throw new TaskApiInvalid(new Dictionary<string, string> { ["settings"] = _l["Expected an object."].Value });
    }

    private (string Scope, string? Path) BrowseScope(JsonObject body)
    {
        var errors = new Dictionary<string, string>();
        var fields = new BodyFields(body, string.Empty, errors, _l, []);
        string? scope = null;
        string? path = null;
        fields.Choice("scope", ImportTaskService.BrowseScopes, v => scope = v);
        fields.Text("path", v => path = v);
        if (scope is null)
        {
            errors.TryAdd("scope", _l["Use one of: {0}.", string.Join(", ", ImportTaskService.BrowseScopes)].Value);
        }

        ThrowIfAny(errors);
        return (scope!, path);
    }

    private static async Task<TaskBrowseAnswer> BrowseAsync(Func<Task<IReadOnlyList<BrowseEntry>>> list)
    {
        try
        {
            var entries = await list();
            return new TaskBrowseAnswer(true, null, entries.Select(e => new TaskBrowseEntry(e.Path, e.Name, e.ItemCount, e.HasChildren)).ToList());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not ApiException and not TaskApiInvalid)
        {
            return new TaskBrowseAnswer(false, ex.Message, []);
        }
    }

    internal static bool TryGet(JsonObject obj, string key, out JsonNode? node)
    {
        foreach (var (name, value) in obj)
        {
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                node = value;
                return true;
            }
        }

        node = null;
        return false;
    }

    private static void ThrowIfAny(Dictionary<string, string> errors)
    {
        if (errors.Count > 0)
        {
            throw new TaskApiInvalid(errors);
        }
    }

    /// <summary>The errors of a form under the names of the API (a field the API does not know keeps the form's name, camelCased).</summary>
    private static Dictionary<string, string> Rename(IReadOnlyDictionary<string, string> errors, IReadOnlyDictionary<string, string> names)
    {
        var renamed = new Dictionary<string, string>();
        foreach (var (field, message) in errors)
        {
            var name = names.TryGetValue(field, out var known) ? known : JsonNamingPolicy.CamelCase.ConvertName(field);
            renamed.TryAdd(name, message);
        }

        return renamed;
    }

    /// <summary>Ids the body named must exist (a typo never turns into "no correspondent"), and a connection must be of the right kind.</summary>
    private async Task CheckReferencesAsync(IReadOnlyCollection<Reference> references, Dictionary<string, string> errors, CancellationToken ct)
    {
        foreach (var reference in references)
        {
            var id = reference.Id;
            var exists = reference.Kind switch
            {
                RefKind.Group => await _db.ImportGroups.AnyAsync(x => x.Id == id && x.UpdateState != UpdateState.Deleted, ct),
                RefKind.StorageLocation => await _db.StorageLocations.AnyAsync(x => x.Id == id && x.UpdateState != UpdateState.Deleted, ct),
                RefKind.Recipient => await _db.Recipients.AnyAsync(x => x.Id == id && x.UpdateState != UpdateState.Deleted, ct),
                RefKind.Correspondent => await _db.Correspondents.AnyAsync(x => x.Id == id && x.UpdateState != UpdateState.Deleted, ct),
                RefKind.DocumentType => await _db.DocumentTypes.AnyAsync(x => x.Id == id && x.UpdateState != UpdateState.Deleted, ct),
                RefKind.Project => await _db.Projects.AnyAsync(x => x.Id == id && x.UpdateState != UpdateState.Deleted, ct),
                RefKind.Tag => await _db.Tags.AnyAsync(x => x.Id == id && x.UpdateState != UpdateState.Deleted, ct),
                RefKind.User => await _db.Users.AnyAsync(x => x.Id == id && x.IsActive, ct),
                RefKind.MailConnection => await _db.Connections.AnyAsync(x => x.Id == id && x.UpdateState != UpdateState.Deleted
                    && (x.Kind == ConnectionKind.Imap || x.Kind == ConnectionKind.Pop3), ct),
                RefKind.SmbConnection => await _db.Connections.AnyAsync(x => x.Id == id && x.UpdateState != UpdateState.Deleted && x.Kind == ConnectionKind.Smb, ct),
                RefKind.Connection => await _db.Connections.AnyAsync(x => x.Id == id && x.UpdateState != UpdateState.Deleted, ct),
                _ => true,
            };
            if (!exists)
            {
                errors.TryAdd(reference.Field, _l["There is no such entry (id {0}).", id].Value);
            }
        }
    }

    /// <summary>The names of the ids an answer shows (deleted ones too: a rule still points at them).</summary>
    private async Task<Names> NamesAsync(CancellationToken ct, params (RefKind Kind, long?[] Ids)[] wanted)
    {
        var names = new Names();
        foreach (var (kind, raw) in wanted)
        {
            var ids = raw.Where(i => i is > 0).Select(i => i!.Value).Distinct().ToList();
            if (ids.Count == 0)
            {
                continue;
            }

            IEnumerable<(long Id, string Name)> rows = kind switch
            {
                RefKind.StorageLocation => (await _db.StorageLocations.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, x.Name }).ToListAsync(ct)).Select(x => (x.Id, x.Name)),
                RefKind.Recipient => (await _db.Recipients.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, x.Name }).ToListAsync(ct)).Select(x => (x.Id, x.Name)),
                RefKind.Correspondent => (await _db.Correspondents.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, x.Name }).ToListAsync(ct)).Select(x => (x.Id, x.Name)),
                RefKind.DocumentType => (await _db.DocumentTypes.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, x.Name }).ToListAsync(ct)).Select(x => (x.Id, x.Name)),
                RefKind.Project => (await _db.Projects.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, x.Name }).ToListAsync(ct)).Select(x => (x.Id, x.Name)),
                RefKind.Tag => (await _db.Tags.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, x.Name }).ToListAsync(ct)).Select(x => (x.Id, x.Name)),
                RefKind.User => (await _db.Users.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, x.DisplayName, x.Username }).ToListAsync(ct))
                    .Select(x => (x.Id, string.IsNullOrWhiteSpace(x.DisplayName) ? x.Username : x.DisplayName)),
                RefKind.Connection => (await _db.Connections.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, x.Name }).ToListAsync(ct)).Select(x => (x.Id, x.Name)),
                _ => [],
            };
            foreach (var (id, name) in rows)
            {
                names.Add(kind, id, name);
            }
        }

        return names;
    }

    private sealed class Names
    {
        private readonly Dictionary<(RefKind, long), string> _names = new();

        public void Add(RefKind kind, long id, string name) => _names[(kind, id)] = name;

        /// <summary>The id with its name; an id whose row is gone entirely shows as "#id".</summary>
        public NamedRef? Ref(RefKind kind, long? id)
            => id is long value and > 0 ? new NamedRef(value, _names.TryGetValue((kind, value), out var name) ? name : $"#{value}") : null;
    }
}

/// <summary>What an id in a body points at.</summary>
internal enum RefKind
{
    None,
    Group,
    StorageLocation,
    Recipient,
    Correspondent,
    DocumentType,
    Project,
    Tag,
    User,
    Connection,
    MailConnection,
    SmbConnection,
}

/// <summary>An id a body named, at its field.</summary>
internal sealed record Reference(string Field, RefKind Kind, long Id);

/// <summary>
/// Reads the fields of a JSON body onto a form: only what is sent changes (a PATCH), <c>null</c> clears what can be empty, a value of the wrong
/// kind is an error at its field ("mail.port"). Names do not depend on case.
/// </summary>
internal sealed class BodyFields
{
    private readonly JsonObject _body;
    private readonly string _prefix;
    private readonly Dictionary<string, string> _errors;
    private readonly IStringLocalizer _l;
    private readonly List<Reference> _references;

    public BodyFields(JsonObject body, string prefix, Dictionary<string, string> errors, IStringLocalizer l, List<Reference> references)
    {
        _body = body;
        _prefix = prefix;
        _errors = errors;
        _l = l;
        _references = references;
    }

    private void Error(string key, string message) => _errors.TryAdd(_prefix + key, message);

    private bool TryGet(string key, out JsonNode? node) => TaskApiService.TryGet(_body, key, out node);

    /// <summary>Sent as <c>null</c>.</summary>
    public bool IsNull(string key) => TryGet(key, out var node) && node is null;

    /// <summary>A nested object ("mail"), or null when it is not sent (or is null).</summary>
    public BodyFields? Object(string key)
    {
        if (!TryGet(key, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonObject inner)
        {
            return new BodyFields(inner, _prefix + key + ".", _errors, _l, _references);
        }

        Error(key, _l["Expected an object."].Value);
        return null;
    }

    public void Text(string key, Action<string?> set)
    {
        if (!TryGet(key, out var node))
        {
            return;
        }

        if (node is null)
        {
            set(null);
        }
        else if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String)
        {
            set(value.GetValue<string>());
        }
        else
        {
            Error(key, _l["Expected text."].Value);
        }
    }

    public void Bool(string key, Action<bool> set)
    {
        if (!TryGet(key, out var node))
        {
            return;
        }

        if (node is JsonValue value && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
        {
            set(value.GetValue<bool>());
        }
        else
        {
            Error(key, _l["Expected true or false."].Value);
        }
    }

    public void Int(string key, Action<int> set)
    {
        if (!TryGet(key, out var node))
        {
            return;
        }

        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<int>(out var number))
        {
            set(number);
        }
        else
        {
            Error(key, _l["Expected a whole number."].Value);
        }
    }

    /// <summary>An id; <c>null</c> or 0 clears it.</summary>
    public void Id(string key, RefKind kind, Action<long?> set)
    {
        if (!TryGet(key, out var node))
        {
            return;
        }

        if (node is null)
        {
            set(null);
        }
        else if (node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<long>(out var id) && id >= 0)
        {
            if (id > 0 && kind != RefKind.None)
            {
                _references.Add(new Reference(_prefix + key, kind, id));
            }

            set(id == 0 ? null : id);
        }
        else
        {
            Error(key, _l["Expected a whole number."].Value);
        }
    }

    /// <summary>A list of ids; <c>null</c> clears it.</summary>
    public void Ids(string key, RefKind kind, Action<long[]> set)
    {
        if (!TryGet(key, out var node))
        {
            return;
        }

        if (node is null)
        {
            set([]);
            return;
        }

        var ids = new List<long>();
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<long>(out var id) && id > 0)
                {
                    ids.Add(id);
                    continue;
                }

                Error(key, _l["Expected a list of ids."].Value);
                return;
            }

            foreach (var id in ids.Distinct())
            {
                _references.Add(new Reference(_prefix + key, kind, id));
            }

            set(ids.Distinct().ToArray());
            return;
        }

        Error(key, _l["Expected a list of ids."].Value);
    }

    /// <summary>One of <paramref name="allowed"/> (case does not matter), handed on as written there.</summary>
    public void Choice(string key, IReadOnlyList<string> allowed, Action<string> set)
    {
        if (!TryGet(key, out var node))
        {
            return;
        }

        var text = node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>().Trim() : null;
        var match = text is null ? null : allowed.FirstOrDefault(a => string.Equals(a, text, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            Error(key, _l["Use one of: {0}.", string.Join(", ", allowed)].Value);
            return;
        }

        set(match);
    }
}
