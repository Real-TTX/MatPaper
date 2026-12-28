using MatPaper.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Services;

/// <summary>An export rule or a backup as its editor and the API edit it (System → Export tasks).</summary>
public class ExportTaskForm
{
    public const string DefaultPathTemplate = "{Year}/{Title}{Ext}";

    public string Name { get; set; } = string.Empty;
    public ExportTaskType Type { get; set; } = ExportTaskType.Export;
    public bool IsEnabled { get; set; } = true;
    public string? CronExpression { get; set; }

    // BackupSettings
    public bool ToMatCloud { get; set; }
    public string TargetPath { get; set; } = string.Empty;
    public bool IncludeConfig { get; set; } = true;
    public bool IncludeDocuments { get; set; }
    public int Retention { get; set; } = 7;

    // DocumentExportSettings
    public long? RecipientId { get; set; }
    public long? CorrespondentId { get; set; }
    public long? DocumentTypeId { get; set; }
    public long? ProjectId { get; set; }
    public long? OwnerUserId { get; set; }
    public long? SourceLocationId { get; set; }
    public string? SourceFolder { get; set; }
    public long? TargetLocationId { get; set; }
    public string PathTemplate { get; set; } = DefaultPathTemplate;

    // forwarding by mail
    public string? MailTo { get; set; }
    public string? MailSubject { get; set; } = DocumentExportSettings.DefaultMailSubject;
    public string? MailText { get; set; }

    // forwarding to a webhook
    public string? WebhookUrl { get; set; }

    /// <summary>A new token; empty keeps the stored one, which is never shown (<see cref="HasWebhookToken"/>).</summary>
    public string? WebhookToken { get; set; }
    public bool ClearWebhookToken { get; set; }
    public bool HasWebhookToken { get; set; }
    public bool WebhookWithFile { get; set; } = true;

    /// <summary>Forwards new documents by itself; such a rule has no schedule.</summary>
    public bool IsForward => Type is ExportTaskType.Mail or ExportTaskType.Webhook;
}

/// <summary>Everything the export task editor does, for the page and for the API alike: the checks and messages of the form, saving, delete, run now.</summary>
public sealed class ExportTaskService
{
    /// <summary>The option of a run somebody asked for: a forwarding rule also tries again what waits or has failed.</summary>
    public const string RetryAll = "retry-all";

    private readonly AppDbContext _db;
    private readonly TaskTriggerQueue _queue;
    private readonly CurrentUser _currentUser;
    private readonly IStringLocalizer<SharedResource> _l;
    private readonly SecretProtector _secrets;
    private readonly DocumentForwardService _forwards;

    public ExportTaskService(AppDbContext db, TaskTriggerQueue queue, CurrentUser currentUser, IStringLocalizer<SharedResource> l,
        SecretProtector secrets, DocumentForwardService forwards)
    {
        _db = db;
        _queue = queue;
        _currentUser = currentUser;
        _l = l;
        _secrets = secrets;
        _forwards = forwards;
    }

    public Task<ExportTask?> FindAsync(long id, CancellationToken ct = default)
        => _db.ExportTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id && t.UpdateState != UpdateState.Deleted, ct);

    /// <summary>Fills the form with a stored task and answers the tags of its filter.</summary>
    public static long[] Load(ExportTask entity, ExportTaskForm input)
    {
        var settings = TaskSettingsJson.Read<BackupSettings>(entity.SettingsJson);
        var export = TaskSettingsJson.Read<DocumentExportSettings>(entity.SettingsJson);

        input.Name = entity.Name;
        input.Type = entity.Type;
        input.IsEnabled = entity.IsEnabled;
        input.CronExpression = entity.CronExpression;
        input.ToMatCloud = settings.ToMatCloud;
        input.TargetPath = settings.TargetPath;
        input.IncludeConfig = settings.IncludeConfig;
        input.IncludeDocuments = settings.IncludeDocuments;
        input.Retention = settings.Retention;
        input.RecipientId = export.RecipientId;
        input.CorrespondentId = export.CorrespondentId;
        input.DocumentTypeId = export.DocumentTypeId;
        input.ProjectId = export.ProjectId;
        input.OwnerUserId = export.OwnerUserId;
        input.SourceLocationId = export.SourceLocationId;
        input.SourceFolder = export.SourceFolder;
        input.TargetLocationId = export.TargetLocationId;
        input.PathTemplate = string.IsNullOrWhiteSpace(export.PathTemplate) ? ExportTaskForm.DefaultPathTemplate : export.PathTemplate;
        input.MailTo = export.MailTo;
        input.MailSubject = string.IsNullOrWhiteSpace(export.MailSubject) ? DocumentExportSettings.DefaultMailSubject : export.MailSubject;
        input.MailText = export.MailText;
        input.WebhookUrl = export.WebhookUrl;
        input.HasWebhookToken = !string.IsNullOrEmpty(export.ProtectedWebhookToken);
        input.WebhookWithFile = export.WebhookWithFile;
        return export.TagIds.ToArray();
    }

    /// <summary>The checks of the form; the keys are the names of <see cref="ExportTaskForm"/>.</summary>
    public Dictionary<string, string> Validate(ExportTaskForm input)
    {
        var errors = new Dictionary<string, string>();
        void Add(string field, string message) => errors.TryAdd(field, message);

        if (string.IsNullOrWhiteSpace(input.Name))
        {
            Add(nameof(ExportTaskForm.Name), _l["Name is required."]);
        }

        if (input.Type == ExportTaskType.Export)
        {
            if (input.TargetLocationId is null)
            {
                Add(nameof(ExportTaskForm.TargetLocationId), _l["A rule needs a target location."]);
            }
            else if (input.TargetLocationId == input.SourceLocationId)
            {
                Add(nameof(ExportTaskForm.TargetLocationId), _l["Choose a different target: the copies would land in the location the documents come from."]);
            }
        }
        else if (input.Type == ExportTaskType.Mail)
        {
            var to = PaperMailAddresses.Split(input.MailTo);
            if (to.Count == 0)
            {
                Add(nameof(ExportTaskForm.MailTo), _l["Enter at least one address."]);
            }
            else if (to.FirstOrDefault(a => !PaperMailAddresses.IsValid(a)) is { } wrong)
            {
                Add(nameof(ExportTaskForm.MailTo), _l["{0} is not a mail address.", wrong]);
            }
        }
        else if (input.Type == ExportTaskType.Webhook)
        {
            if (!Uri.TryCreate(input.WebhookUrl?.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.UserInfo.Length > 0)
            {
                Add(nameof(ExportTaskForm.WebhookUrl), _l["Enter an address that starts with https:// or http://."]);
            }
            if (input.WebhookToken?.Trim().Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c > 126) == true)
            {
                Add(nameof(ExportTaskForm.WebhookToken), _l["The token must not contain spaces or special characters."]);
            }
        }
        else
        {
            if (!input.ToMatCloud && string.IsNullOrWhiteSpace(input.TargetPath))
            {
                Add(nameof(ExportTaskForm.TargetPath), _l["Target path is required."]);
            }
            if (input.Retention < 1)
            {
                Add(nameof(ExportTaskForm.Retention), _l["Retention must be at least 1."]);
            }
        }

        if (!input.IsForward && !CronSchedule.IsValid(input.CronExpression))
        {
            Add(nameof(ExportTaskForm.CronExpression), _l["The schedule is not a valid cron expression."]);
        }

        return errors;
    }

    /// <summary>Checks and saves an export task (<paramref name="id"/> 0: a new one).</summary>
    public async Task<TaskSaveResult<ExportTask>> SaveAsync(long id, ExportTaskForm input, IReadOnlyCollection<long> tagIds, CancellationToken ct = default)
    {
        var errors = Validate(input);
        if (errors.Count > 0)
        {
            return new TaskSaveResult<ExportTask>(null, errors);
        }

        var name = input.Name.Trim();
        var cron = input.IsForward || string.IsNullOrWhiteSpace(input.CronExpression) ? null : input.CronExpression.Trim();
        var export = input.Type == ExportTaskType.Backup
            ? null
            : new DocumentExportSettings
            {
                TagIds = tagIds.Distinct().ToList(),
                RecipientId = input.RecipientId,
                CorrespondentId = input.CorrespondentId,
                DocumentTypeId = input.DocumentTypeId,
                ProjectId = input.ProjectId,
                OwnerUserId = input.OwnerUserId,
                SourceLocationId = input.SourceLocationId,
                SourceFolder = string.IsNullOrWhiteSpace(input.SourceFolder) ? null : input.SourceFolder.Trim(),
                TargetLocationId = input.TargetLocationId,
                PathTemplate = string.IsNullOrWhiteSpace(input.PathTemplate) ? ExportTaskForm.DefaultPathTemplate : input.PathTemplate.Trim(),
                MailTo = input.Type == ExportTaskType.Mail ? string.Join(", ", PaperMailAddresses.Split(input.MailTo)) : null,
                MailSubject = input.Type == ExportTaskType.Mail ? Trimmed(input.MailSubject) : null,
                MailText = input.Type == ExportTaskType.Mail ? Trimmed(input.MailText) : null,
                WebhookUrl = input.Type == ExportTaskType.Webhook ? Trimmed(input.WebhookUrl) : null,
                WebhookWithFile = input.WebhookWithFile,
            };

        var now = DateTime.UtcNow;
        ExportTask entity;
        if (id != 0)
        {
            var existing = await _db.ExportTasks.FirstOrDefaultAsync(t => t.Id == id && t.UpdateState != UpdateState.Deleted, ct);
            if (existing == null)
            {
                return TaskSaveResult<ExportTask>.Missing;
            }

            entity = existing;
            entity.UpdateState = UpdateState.Updated;
        }
        else
        {
            entity = new ExportTask
            {
                UpdateState = UpdateState.Created,
                CreateDate = now,
                CreateUserId = _currentUser.UserId
            };
            _db.ExportTasks.Add(entity);
        }

        if (export is not null && input.IsForward)
        {
            var before = id == 0 ? null : TaskSettingsJson.Read<DocumentExportSettings>(entity.SettingsJson);

            // What was filed while the rule was off or asked for something else is not new to it: only "Send existing documents" takes that up.
            export.ActiveFrom = before?.ActiveFrom is { } since && entity.IsEnabled && entity.Type == input.Type && FiltersOf(before) == FiltersOf(export) ? since : now;
            if (input.Type == ExportTaskType.Webhook)
            {
                export.ProtectedWebhookToken = Trimmed(input.WebhookToken) is { } token ? _secrets.Protect(token)
                    : input.ClearWebhookToken ? null
                    : before?.ProtectedWebhookToken;
            }
        }

        entity.Name = name;
        entity.Type = input.Type;
        entity.IsEnabled = input.IsEnabled;
        entity.CronExpression = cron;
        entity.SettingsJson = export is not null
            ? TaskSettingsJson.Write(export)
            : TaskSettingsJson.Write(new BackupSettings
            {
                ToMatCloud = input.ToMatCloud,
                TargetPath = input.TargetPath?.Trim() ?? string.Empty,
                IncludeConfig = input.IncludeConfig,
                IncludeDocuments = input.IncludeDocuments,
                Retention = input.Retention
            });
        entity.UpdateDate = now;
        entity.UpdateUserId = _currentUser.UserId;

        await _db.SaveChangesAsync(ct);
        return new TaskSaveResult<ExportTask>(entity, new Dictionary<string, string>());
    }

    public static bool HasToken(ExportTask task) => !string.IsNullOrEmpty(TaskSettingsJson.Read<DocumentExportSettings>(task.SettingsJson).ProtectedWebhookToken);

    /// <summary>The text (a resource key) for the type of a task.</summary>
    public static string TypeLabel(ExportTaskType type) => type switch
    {
        ExportTaskType.Backup => "Full backup",
        ExportTaskType.Mail => "Forward by mail",
        ExportTaskType.Webhook => "Forward to a webhook",
        _ => "Export documents",
    };

    private static string? Trimmed(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string FiltersOf(DocumentExportSettings s)
        => string.Join('|', string.Join(',', s.TagIds.Order()), s.RecipientId, s.CorrespondentId, s.DocumentTypeId, s.ProjectId, s.OwnerUserId, s.SourceLocationId, s.SourceFolder);

    /// <summary>Lets a forwarding rule also send the documents that are in the archive already. Null when there is no such rule, else how many.</summary>
    public async Task<int?> SendExistingAsync(long id, CancellationToken ct = default)
    {
        if (await FindAsync(id, ct) is not { Type: ExportTaskType.Mail or ExportTaskType.Webhook } rule)
        {
            return null;
        }

        var count = await _forwards.QueueExistingAsync(rule, _currentUser.UserId, ct);
        _queue.Enqueue(TaskRunKind.Export, id, _currentUser.UserId);
        return count;
    }

    /// <summary>Deletes an export task. False when there is no such task.</summary>
    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        var entity = await _db.ExportTasks.FirstOrDefaultAsync(t => t.Id == id && t.UpdateState != UpdateState.Deleted, ct);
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

    /// <summary>Queues a run now; never twice.</summary>
    public async Task<TaskActionOutcome> RunAsync(long id, CancellationToken ct = default)
    {
        if (!await _db.ExportTasks.AnyAsync(t => t.Id == id && t.UpdateState != UpdateState.Deleted, ct))
        {
            return TaskActionOutcome.NotFound;
        }

        return _queue.Enqueue(TaskRunKind.Export, id, _currentUser.UserId, RetryAll) ? TaskActionOutcome.Done : TaskActionOutcome.Busy;
    }
}
