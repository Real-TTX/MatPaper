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
}

/// <summary>Everything the export task editor does, for the page and for the API alike: the checks and messages of the form, saving, delete, run now.</summary>
public sealed class ExportTaskService
{
    private readonly AppDbContext _db;
    private readonly TaskTriggerQueue _queue;
    private readonly CurrentUser _currentUser;
    private readonly IStringLocalizer<SharedResource> _l;

    public ExportTaskService(AppDbContext db, TaskTriggerQueue queue, CurrentUser currentUser, IStringLocalizer<SharedResource> l)
    {
        _db = db;
        _queue = queue;
        _currentUser = currentUser;
        _l = l;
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

        if (!CronSchedule.IsValid(input.CronExpression))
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
        var cron = string.IsNullOrWhiteSpace(input.CronExpression) ? null : input.CronExpression.Trim();
        var settingsJson = input.Type == ExportTaskType.Export
            ? TaskSettingsJson.Write(new DocumentExportSettings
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
                PathTemplate = string.IsNullOrWhiteSpace(input.PathTemplate) ? ExportTaskForm.DefaultPathTemplate : input.PathTemplate.Trim()
            })
            : TaskSettingsJson.Write(new BackupSettings
            {
                ToMatCloud = input.ToMatCloud,
                TargetPath = input.TargetPath?.Trim() ?? string.Empty,
                IncludeConfig = input.IncludeConfig,
                IncludeDocuments = input.IncludeDocuments,
                Retention = input.Retention
            });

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

        entity.Name = name;
        entity.Type = input.Type;
        entity.IsEnabled = input.IsEnabled;
        entity.CronExpression = cron;
        entity.SettingsJson = settingsJson;
        entity.UpdateDate = now;
        entity.UpdateUserId = _currentUser.UserId;

        await _db.SaveChangesAsync(ct);
        return new TaskSaveResult<ExportTask>(entity, new Dictionary<string, string>());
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

        return _queue.Enqueue(TaskRunKind.Export, id, _currentUser.UserId) ? TaskActionOutcome.Done : TaskActionOutcome.Busy;
    }
}
