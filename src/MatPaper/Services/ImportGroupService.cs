using MatPaper.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Services;

/// <summary>An import group as its editor and the API edit it (System → Import tasks → group).</summary>
public class ImportGroupForm
{
    public string Name { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public string? CronExpression { get; set; }
    public long? StorageLocationId { get; set; }
    public long? OwnerUserId { get; set; }
    public bool IsCommon { get; set; }
    public bool SkipInbox { get; set; }
    public long? RecipientId { get; set; }
    public long? ProjectId { get; set; }

    /// <summary>What every rule reads from (an <see cref="ImportTaskType"/>), or null: each rule has its own source.</summary>
    public int? SourceType { get; set; }
    public long? MailConnectionId { get; set; }
    public long? SmbConnectionId { get; set; }
    public string? SourceShare { get; set; }
    public string? SourcePath { get; set; }
    public string? MailFolder { get; set; }
}

/// <summary>
/// Everything the import group editor does, for the page and for the API alike: the checks and messages of the form, saving,
/// delete (its rules stay as single rules), run now, start over, the source test and pickers, and the order of the rules.
/// </summary>
public sealed class ImportGroupService
{
    private readonly AppDbContext _db;
    private readonly TaskTriggerQueue _queue;
    private readonly CurrentUser _currentUser;
    private readonly IStringLocalizer<SharedResource> _l;
    private readonly ImportBrowser _browser;
    private readonly ImportRunner _runner;

    public ImportGroupService(AppDbContext db, TaskTriggerQueue queue, CurrentUser currentUser, IStringLocalizer<SharedResource> l,
        ImportBrowser browser, ImportRunner runner)
    {
        _db = db;
        _queue = queue;
        _currentUser = currentUser;
        _l = l;
        _browser = browser;
        _runner = runner;
    }

    public Task<ImportGroup?> FindAsync(long id, CancellationToken ct = default)
        => _db.ImportGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id && g.UpdateState != UpdateState.Deleted, ct);

    /// <summary>Fills the form with a stored group and answers its tags.</summary>
    public static long[] Load(ImportGroup group, ImportGroupForm input)
    {
        input.Name = group.Name;
        input.IsEnabled = group.IsEnabled;
        input.CronExpression = group.CronExpression;
        input.StorageLocationId = group.StorageLocationId;
        input.OwnerUserId = group.OwnerUserId;
        input.IsCommon = group.IsCommon;
        input.SkipInbox = group.SkipInbox;
        input.RecipientId = group.RecipientId;
        input.ProjectId = group.ProjectId;
        input.SourceType = group.SourceType is ImportTaskType st ? (int)st : null;
        input.MailConnectionId = group.SourceType is ImportTaskType.Imap or ImportTaskType.Pop3 ? group.SourceConnectionId : null;
        input.SmbConnectionId = group.SourceType == ImportTaskType.Smb ? group.SourceConnectionId : null;
        input.SourceShare = group.SourceShare;
        input.SourcePath = group.SourceType == ImportTaskType.Imap ? null : group.SourcePath;
        input.MailFolder = group.SourceType == ImportTaskType.Imap ? group.SourcePath : null;
        return ImportGroupDefaults.ParseTagIds(group.TagIds).ToArray();
    }

    /// <summary>The checks of the form; the keys are the names of <see cref="ImportGroupForm"/>.</summary>
    public async Task<Dictionary<string, string>> ValidateAsync(long id, ImportGroupForm input, CancellationToken ct = default)
    {
        var errors = new Dictionary<string, string>();
        void Add(string field, string message) => errors.TryAdd(field, message);

        var name = input.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            Add(nameof(ImportGroupForm.Name), _l["Name is required."]);
        }
        else if (await _db.ImportGroups.AnyAsync(g => g.Id != id && g.UpdateState != UpdateState.Deleted && g.Name.ToLower() == name.ToLower(), ct))
        {
            Add(nameof(ImportGroupForm.Name), _l["A group with that name already exists."]);
        }

        if (!CronSchedule.IsValid(input.CronExpression))
        {
            Add(nameof(ImportGroupForm.CronExpression), _l["The schedule is not a valid cron expression."]);
        }

        if (input.SourceType is int typeValue)
        {
            var type = (ImportTaskType)typeValue;
            if (type is ImportTaskType.Imap or ImportTaskType.Pop3 && input.MailConnectionId is null)
            {
                Add(nameof(ImportGroupForm.MailConnectionId), _l["Choose a saved connection."]);
            }
            else if (type == ImportTaskType.Smb)
            {
                if (input.SmbConnectionId is null) { Add(nameof(ImportGroupForm.SmbConnectionId), _l["Choose a saved connection."]); }
                if (string.IsNullOrWhiteSpace(input.SourceShare)) { Add(nameof(ImportGroupForm.SourceShare), _l["Share name is required."]); }
            }
            else if (type == ImportTaskType.Filesystem && string.IsNullOrWhiteSpace(input.SourcePath))
            {
                Add(nameof(ImportGroupForm.SourcePath), _l["Source path is required."]);
            }
        }

        return errors;
    }

    /// <summary>Checks and saves a group (<paramref name="id"/> 0: a new one).</summary>
    public async Task<TaskSaveResult<ImportGroup>> SaveAsync(long id, ImportGroupForm input, IReadOnlyCollection<long> tagIds, CancellationToken ct = default)
    {
        var errors = await ValidateAsync(id, input, ct);
        if (errors.Count > 0)
        {
            return new TaskSaveResult<ImportGroup>(null, errors);
        }

        ImportGroup group;
        var now = DateTime.UtcNow;
        if (id != 0)
        {
            var existing = await _db.ImportGroups.FirstOrDefaultAsync(g => g.Id == id && g.UpdateState != UpdateState.Deleted, ct);
            if (existing is null)
            {
                return TaskSaveResult<ImportGroup>.Missing;
            }

            group = existing;
            group.UpdateState = UpdateState.Updated;
        }
        else
        {
            group = new ImportGroup { CreateDate = now, CreateUserId = _currentUser.UserId, UpdateState = UpdateState.Created };
            _db.ImportGroups.Add(group);
        }

        group.Name = input.Name!.Trim();
        group.IsEnabled = input.IsEnabled;
        group.CronExpression = string.IsNullOrWhiteSpace(input.CronExpression) ? null : input.CronExpression.Trim();
        group.StorageLocationId = input.StorageLocationId;
        group.OwnerUserId = input.OwnerUserId;
        group.IsCommon = input.IsCommon;
        group.SkipInbox = input.SkipInbox;
        group.RecipientId = input.RecipientId;
        group.ProjectId = input.ProjectId;
        group.SourceType = input.SourceType is int sourceValue ? (ImportTaskType)sourceValue : null;
        group.SourceConnectionId = group.SourceType switch
        {
            ImportTaskType.Imap or ImportTaskType.Pop3 => input.MailConnectionId,
            ImportTaskType.Smb => input.SmbConnectionId,
            _ => null
        };
        group.SourceShare = group.SourceType == ImportTaskType.Smb ? input.SourceShare?.Trim() : null;
        group.SourcePath = group.SourceType switch
        {
            null => null,
            ImportTaskType.Imap => input.MailFolder?.Trim(),
            _ => input.SourcePath?.Trim()
        };
        group.TagIds = tagIds.Count == 0 ? null : string.Join(",", tagIds.Distinct());
        group.UpdateDate = now;
        group.UpdateUserId = _currentUser.UserId;
        await _db.SaveChangesAsync(ct);
        return new TaskSaveResult<ImportGroup>(group, new Dictionary<string, string>());
    }

    /// <summary>Deletes a group; its rules stay, on their own again (with the schedule they had before). False when there is no such group.</summary>
    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        var group = await _db.ImportGroups.FirstOrDefaultAsync(g => g.Id == id && g.UpdateState != UpdateState.Deleted, ct);
        if (group is null)
        {
            return false;
        }

        var members = await _db.ImportTasks.Where(t => t.GroupId == id).ToListAsync(ct);
        foreach (var rule in members) { rule.GroupId = null; rule.Priority = 0; }

        group.UpdateState = UpdateState.Deleted;
        group.UpdateDate = DateTime.UtcNow;
        group.UpdateUserId = _currentUser.UserId;
        await _db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Queues a run of the whole group now; never twice.</summary>
    public async Task<TaskActionOutcome> RunAsync(long id, CancellationToken ct = default)
    {
        if (!await _db.ImportGroups.AnyAsync(g => g.Id == id && g.UpdateState != UpdateState.Deleted, ct))
        {
            return TaskActionOutcome.NotFound;
        }

        return _queue.Enqueue(TaskRunKind.ImportGroup, id, _currentUser.UserId) ? TaskActionOutcome.Done : TaskActionOutcome.Busy;
    }

    /// <summary>"Start over" for every rule of the group (not while the group or one of its rules runs).</summary>
    public async Task<TaskActionOutcome> ResetAsync(long id, CancellationToken ct = default)
    {
        if (!await _db.ImportGroups.AnyAsync(g => g.Id == id && g.UpdateState != UpdateState.Deleted, ct))
        {
            return TaskActionOutcome.NotFound;
        }

        var ids = await _db.ImportTasks.Where(t => t.GroupId == id && t.UpdateState != UpdateState.Deleted).Select(t => t.Id).ToListAsync(ct);
        if (ids.Any(rule => _queue.IsBusy(TaskRunKind.Import, rule)) || _queue.IsBusy(TaskRunKind.ImportGroup, id))
        {
            return TaskActionOutcome.Busy;
        }

        foreach (var rule in ids) { await ImportSync.ResetAsync(_db, rule); }
        return TaskActionOutcome.Done;
    }

    private static MailImportSettings MailSource(ImportGroupForm input) => new()
    {
        ConnectionId = input.MailConnectionId,
        Folder = string.IsNullOrWhiteSpace(input.MailFolder) ? "INBOX" : input.MailFolder.Trim()
    };

    private static SmbImportSettings SmbSource(ImportGroupForm input) => new()
    {
        ConnectionId = input.SmbConnectionId,
        Share = input.SourceShare?.Trim() ?? string.Empty,
        Path = input.SourcePath?.Trim() ?? string.Empty
    };

    /// <summary>Lists mail folders, shares or folders of the source that is typed in the form. An unreachable source throws.</summary>
    public async Task<IReadOnlyList<BrowseEntry>> BrowseAsync(ImportGroupForm input, string scope, string? path, CancellationToken ct = default)
        => scope switch
        {
            "mail-folders" => await _browser.ListMailFoldersAsync(MailSource(input), null, ct),
            "smb-shares" => await _browser.ListSmbSharesAsync(SmbSource(input), null, ct),
            "smb-folders" => await _browser.ListSmbFoldersAsync(SmbSource(input), null, path, ct),
            "local-folders" => await _browser.ListLocalFoldersAsync(path, "*", ct),
            _ => Array.Empty<BrowseEntry>()
        };

    /// <summary>Tests the source that is typed in the form: signs in to the mailbox or share, or looks for the folder.</summary>
    public async Task<(bool Ok, string Message)> TestAsync(ImportGroupForm input, CancellationToken ct = default)
    {
        switch (input.SourceType is int t ? (ImportTaskType)t : (ImportTaskType?)null)
        {
            case ImportTaskType.Imap:
            case ImportTaskType.Pop3:
                return await _runner.TestMailConnectionAsync(MailSource(input), input.SourceType == (int)ImportTaskType.Pop3, null, ct);
            case ImportTaskType.Smb:
                return await _runner.TestSmbConnectionAsync(SmbSource(input), null, ct);
            case ImportTaskType.Filesystem:
                var exists = !string.IsNullOrWhiteSpace(input.SourcePath) && Directory.Exists(input.SourcePath.Trim());
                return (exists, exists ? _l["The folder exists."].Value : _l["The folder does not exist."].Value);
            default:
                return (false, _l["Choose what the group imports from first."].Value);
        }
    }

    /// <summary>The rules of a group in the order they run (top first), tracked.</summary>
    private Task<List<ImportTask>> MembersAsync(long id, CancellationToken ct)
        => _db.ImportTasks
            .Where(t => t.GroupId == id && t.UpdateState != UpdateState.Deleted)
            .OrderBy(t => t.Priority).ThenBy(t => t.Id)
            .ToListAsync(ct);

    /// <summary>Moves a rule one place up (negative) or down (positive); the order is renumbered so it stays gap-free. False when the rule is not in the group.</summary>
    public async Task<bool> MoveAsync(long id, long ruleId, int delta, CancellationToken ct = default)
    {
        var members = await MembersAsync(id, ct);
        var index = members.FindIndex(t => t.Id == ruleId);
        var target = index + Math.Sign(delta);
        if (index >= 0 && target >= 0 && target < members.Count)
        {
            (members[index], members[target]) = (members[target], members[index]);
        }

        for (var i = 0; i < members.Count; i++) { members[i].Priority = i; }
        await _db.SaveChangesAsync(ct);
        return index >= 0;
    }

    /// <summary>Takes a single rule into the group, at the end of its order. False when there is no such single rule.</summary>
    public async Task<bool> AddRuleAsync(long id, long ruleId, CancellationToken ct = default)
    {
        var rule = await _db.ImportTasks.FirstOrDefaultAsync(t => t.Id == ruleId && t.GroupId == null && t.UpdateState != UpdateState.Deleted, ct);
        if (rule is null)
        {
            return false;
        }

        var last = await _db.ImportTasks.Where(t => t.GroupId == id).MaxAsync(t => (int?)t.Priority, ct) ?? -1;
        rule.GroupId = id;
        rule.Priority = last + 1;
        await _db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Puts a rule of the group on its own again. False when it is not in the group.</summary>
    public async Task<bool> RemoveRuleAsync(long id, long ruleId, CancellationToken ct = default)
    {
        var rule = await _db.ImportTasks.FirstOrDefaultAsync(t => t.Id == ruleId && t.GroupId == id, ct);
        if (rule is null)
        {
            return false;
        }

        rule.GroupId = null;
        rule.Priority = 0;
        await _db.SaveChangesAsync(ct);
        return true;
    }
}
