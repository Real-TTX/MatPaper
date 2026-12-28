namespace MatPaper.Api;

// The answers and bodies of the administration part of the API (/api/v1/tasks/…, docs/API.md "Import, export and connections").
// Secrets are never in an answer: hasPassword, hasClientSecret and isOAuthConnected say whether there is one. The bodies (…Input) describe
// what POST and PATCH take; a PATCH changes only the fields it sends (null clears a field that can be empty).

/// <summary>A run of a task as lists show it.</summary>
public sealed record TaskRunSummary
{
    public long Id { get; init; }

    /// <summary>running, success, failed or cancelled.</summary>
    public string State { get; init; } = "running";

    public DateTime StartedAt { get; init; }
    public DateTime? FinishedAt { get; init; }
    public int ItemsProcessed { get; init; }
}

/// <summary>A run in the task history (System → Task history), with its log in <c>GET /tasks/runs/{id}</c>.</summary>
public sealed record TaskRunAnswer
{
    public long Id { get; init; }

    /// <summary>import, importgroup, export, scan (a storage search) or align (align a storage location to its template).</summary>
    public string Kind { get; init; } = "import";

    /// <summary>The import rule, group, export task or (scan, align) storage location.</summary>
    public long TaskId { get; init; }

    /// <summary>Its name, or "#12 (deleted)".</summary>
    public string TaskName { get; init; } = string.Empty;

    public string State { get; init; } = "running";
    public DateTime StartedAt { get; init; }
    public DateTime? FinishedAt { get; init; }
    public double? DurationSeconds { get; init; }
    public int ItemsProcessed { get; init; }

    /// <summary>The log (only in <c>GET /tasks/runs/{id}</c>; null in lists).</summary>
    public string? Log { get; init; }
}

/// <summary>A page of the task history.</summary>
public sealed record TaskRunPage(IReadOnlyList<TaskRunAnswer> Items, int Total, int Page, int PageSize);

/// <summary>A document an import brought in.</summary>
public sealed record ImportedDocument(long Id, string Title, DateTime Added);

/// <summary>The documents an import rule or group brought in, newest first.</summary>
public sealed record ImportedDocuments(int Total, IReadOnlyList<ImportedDocument> Items);

/// <summary>What "run now", "start over", "search now" or "cancel" did.</summary>
public sealed record TaskActionAnswer(bool Ok, string Message);

/// <summary>The outcome of a connection test.</summary>
public sealed record TaskTestAnswer(bool Ok, string Message);

/// <summary>What a picker of the wizard lists: a mail folder, a share or a folder (path to pass on, name to show, the files/messages in it).</summary>
public sealed record TaskBrowseEntry(string Path, string Name, int? Count, bool HasChildren);

/// <summary>A list of a picker; <c>ok: false</c> with <c>error</c> when the source cannot be reached.</summary>
public sealed record TaskBrowseAnswer(bool Ok, string? Error, IReadOnlyList<TaskBrowseEntry> Entries);

/// <summary>An item the dry run found.</summary>
public sealed record TaskPreviewItem(string Title, string? Detail, DateTime? Date, string? Extra);

/// <summary>What an import would pick up right now (nothing is changed): the matches among the newest <c>scanned</c> items.</summary>
public sealed record TaskPreviewAnswer(bool Ok, string? Error, int Total, int Scanned, bool Truncated, IReadOnlyList<TaskPreviewItem> Items);

// ---------------------------------------------------------------- import rules

/// <summary>An import rule in a list.</summary>
public record ImportTaskItem
{
    public long Id { get; init; }
    public string Name { get; init; } = string.Empty;

    /// <summary>filesystem, imap, pop3 or smb.</summary>
    public string Type { get; init; } = "filesystem";

    public bool Enabled { get; init; }

    /// <summary>Five cron fields in the time zone of the instance; null = only on demand (a rule in a group runs with its group).</summary>
    public string? Cron { get; init; }

    public NamedRef? Group { get; init; }

    /// <summary>Its place in the group, 0 first.</summary>
    public int Priority { get; init; }

    /// <summary>Queued or running right now.</summary>
    public bool Busy { get; init; }

    public TaskRunSummary? LastRun { get; init; }

    /// <summary>The next scheduled run (UTC): of the rule, or of its group for a rule in a group; null when disabled or only on demand.</summary>
    public DateTime? NextRun { get; init; }
}

/// <summary>An import rule with all its settings (<c>GET /tasks/imports/{id}</c>): the common ones and those of its type.</summary>
public sealed record ImportTaskAnswer : ImportTaskItem
{
    /// <summary>The rule remembers where it stopped (start over with <c>POST …/reset</c>).</summary>
    public bool HasSyncState { get; init; }

    /// <summary>Documents it brought in (not deleted).</summary>
    public int DocumentCount { get; init; }

    /// <summary>null = the default location (in a group: the group's).</summary>
    public NamedRef? StorageLocation { get; init; }
    public NamedRef? Recipient { get; init; }
    public NamedRef? Correspondent { get; init; }
    public NamedRef? DocumentType { get; init; }
    public NamedRef? Project { get; init; }
    public IReadOnlyList<NamedRef> Tags { get; init; } = [];

    /// <summary>Whose inbox the documents land in; null = whoever created the rule.</summary>
    public NamedRef? Owner { get; init; }

    public bool SkipInbox { get; init; }
    public bool IsCommon { get; init; }

    /// <summary>all, days (the last lookbackDays days) or date (from lookbackDate on).</summary>
    public string LookbackMode { get; init; } = "all";
    public int LookbackDays { get; init; } = 30;
    public DateOnly? LookbackDate { get; init; }

    /// <summary>At most this many documents per run; 0 = no limit.</summary>
    public int MaxPerRun { get; init; }

    /// <summary>The settings of a folder rule (type filesystem), else null.</summary>
    public FilesystemImportAnswer? Filesystem { get; init; }

    /// <summary>The settings of a mailbox rule (imap, pop3), else null.</summary>
    public MailImportAnswer? Mail { get; init; }

    /// <summary>The settings of a network share rule (smb), else null.</summary>
    public SmbImportAnswer? Smb { get; init; }
}

public sealed record FilesystemImportAnswer
{
    public string SourcePath { get; init; } = string.Empty;
    public string Pattern { get; init; } = "*";
    public bool Recursive { get; init; }

    /// <summary>none, delete or move (into moveToPath).</summary>
    public string PostAction { get; init; } = "none";
    public string? MoveToPath { get; init; }
}

public sealed record MailImportAnswer
{
    /// <summary>The saved connection that gives host and sign-in; null = host, port, useSsl, username and the password below.</summary>
    public NamedRef? Connection { get; init; }
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; }
    public bool UseSsl { get; init; }
    public string Username { get; init; } = string.Empty;
    public bool HasPassword { get; init; }
    public string Folder { get; init; } = "INBOX";
    public bool OnlyUnread { get; init; }
    public string? FromFilter { get; init; }
    public string? ToFilter { get; init; }
    public string? SubjectFilter { get; init; }
    public string? SenderRegex { get; init; }
    public string? SubjectRegex { get; init; }

    /// <summary>auto, server or local.</summary>
    public string FilterWhere { get; init; } = "auto";
    public string AttachmentExtensions { get; init; } = string.Empty;
    public bool ImportBodyAsPdf { get; init; }
    public bool MarkSeen { get; init; }
    public bool Flag { get; init; }

    /// <summary>none, move (into moveToFolder) or delete.</summary>
    public string PostAction { get; init; } = "none";
    public string? MoveToFolder { get; init; }
}

public sealed record SmbImportAnswer
{
    /// <summary>The saved connection that gives host and sign-in; null = host, domain, username and the password below.</summary>
    public NamedRef? Connection { get; init; }
    public string Host { get; init; } = string.Empty;
    public string Share { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string? Domain { get; init; }
    public string Username { get; init; } = string.Empty;
    public bool HasPassword { get; init; }
    public string Pattern { get; init; } = "*";
    public bool Recursive { get; init; }

    /// <summary>none, delete or move (into moveToPath on the share).</summary>
    public string PostAction { get; init; } = "none";
    public string? MoveToPath { get; init; }
}

/// <summary>The body of <c>POST /tasks/imports</c> and <c>PATCH /tasks/imports/{id}</c>.</summary>
public sealed record ImportTaskInput
{
    public string? Name { get; init; }

    /// <summary>filesystem, imap, pop3 or smb (a group with a source decides it).</summary>
    public string? Type { get; init; }

    public bool? Enabled { get; init; }
    public string? Cron { get; init; }
    public long? GroupId { get; init; }
    public long? StorageLocationId { get; init; }
    public long? RecipientId { get; init; }
    public long? CorrespondentId { get; init; }
    public long? DocumentTypeId { get; init; }
    public long? ProjectId { get; init; }
    public IReadOnlyList<long>? TagIds { get; init; }
    public long? OwnerUserId { get; init; }
    public bool? SkipInbox { get; init; }
    public bool? IsCommon { get; init; }
    public string? LookbackMode { get; init; }
    public int? LookbackDays { get; init; }

    /// <summary>yyyy-MM-dd.</summary>
    public string? LookbackDate { get; init; }
    public int? MaxPerRun { get; init; }
    public FilesystemImportInput? Filesystem { get; init; }
    public MailImportInput? Mail { get; init; }
    public SmbImportInput? Smb { get; init; }
}

public sealed record FilesystemImportInput(string? SourcePath, string? Pattern, bool? Recursive, string? PostAction, string? MoveToPath);

public sealed record MailImportInput
{
    public long? ConnectionId { get; init; }
    public string? Host { get; init; }
    public int? Port { get; init; }
    public bool? UseSsl { get; init; }
    public string? Username { get; init; }

    /// <summary>Write-only; not sent or empty keeps the stored one.</summary>
    public string? Password { get; init; }
    public string? Folder { get; init; }
    public bool? OnlyUnread { get; init; }
    public string? FromFilter { get; init; }
    public string? ToFilter { get; init; }
    public string? SubjectFilter { get; init; }
    public string? SenderRegex { get; init; }
    public string? SubjectRegex { get; init; }
    public string? FilterWhere { get; init; }
    public string? AttachmentExtensions { get; init; }
    public bool? ImportBodyAsPdf { get; init; }
    public bool? MarkSeen { get; init; }
    public bool? Flag { get; init; }
    public string? PostAction { get; init; }
    public string? MoveToFolder { get; init; }
}

public sealed record SmbImportInput
{
    public long? ConnectionId { get; init; }
    public string? Host { get; init; }
    public string? Share { get; init; }
    public string? Path { get; init; }
    public string? Domain { get; init; }
    public string? Username { get; init; }

    /// <summary>Write-only; not sent or empty keeps the stored one.</summary>
    public string? Password { get; init; }
    public string? Pattern { get; init; }
    public bool? Recursive { get; init; }
    public string? PostAction { get; init; }
    public string? MoveToPath { get; init; }
}

/// <summary>The body of the test, browse and preview calls of import rules: the (unsaved) settings, on top of the saved rule for <c>…/{id}/…</c>.</summary>
public sealed record ImportProbeInput
{
    public ImportTaskInput? Settings { get; init; }

    /// <summary>browse: mail-folders, smb-shares, smb-folders or local-folders.</summary>
    public string? Scope { get; init; }

    /// <summary>browse: the folder to list (smb-folders, local-folders).</summary>
    public string? Path { get; init; }

    /// <summary>preview: how many of the newest items to look at: 200, 500, 1000, 2000 or 5000.</summary>
    public int? Window { get; init; }
}

// ---------------------------------------------------------------- import groups

/// <summary>A rule of a group, in running order.</summary>
public sealed record ImportGroupRule(long Id, string Name, string Type, bool Enabled, int Priority, TaskRunSummary? LastRun);

/// <summary>What every rule of a group reads from.</summary>
public sealed record ImportGroupSource
{
    /// <summary>filesystem, imap, pop3 or smb.</summary>
    public string Type { get; init; } = "filesystem";
    public NamedRef? Connection { get; init; }

    /// <summary>smb: the share.</summary>
    public string? Share { get; init; }

    /// <summary>filesystem: the watched folder; smb: the folder in the share; imap: the mailbox folder.</summary>
    public string? Path { get; init; }
}

/// <summary>An import group with its target, its source and its rules in running order.</summary>
public sealed record ImportGroupAnswer
{
    public long Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public bool Enabled { get; init; }
    public string? Cron { get; init; }
    public bool Busy { get; init; }
    public TaskRunSummary? LastRun { get; init; }
    public DateTime? NextRun { get; init; }

    /// <summary>null: each rule has its own source.</summary>
    public ImportGroupSource? Source { get; init; }
    public NamedRef? StorageLocation { get; init; }
    public NamedRef? Owner { get; init; }
    public bool IsCommon { get; init; }
    public bool SkipInbox { get; init; }
    public NamedRef? Recipient { get; init; }
    public NamedRef? Project { get; init; }
    public IReadOnlyList<NamedRef> Tags { get; init; } = [];
    public IReadOnlyList<ImportGroupRule> Rules { get; init; } = [];
}

/// <summary>The body of <c>POST /tasks/import-groups</c> and <c>PATCH /tasks/import-groups/{id}</c>.</summary>
public sealed record ImportGroupInput
{
    public string? Name { get; init; }
    public bool? Enabled { get; init; }
    public string? Cron { get; init; }

    /// <summary>null: each rule has its own source.</summary>
    public ImportGroupSourceInput? Source { get; init; }
    public long? StorageLocationId { get; init; }
    public long? OwnerUserId { get; init; }
    public bool? IsCommon { get; init; }
    public bool? SkipInbox { get; init; }
    public long? RecipientId { get; init; }
    public long? ProjectId { get; init; }
    public IReadOnlyList<long>? TagIds { get; init; }
}

public sealed record ImportGroupSourceInput(string? Type, long? ConnectionId, string? Share, string? Path);

/// <summary>The body of the test and browse calls of groups.</summary>
public sealed record ImportGroupProbeInput
{
    public ImportGroupInput? Settings { get; init; }
    public string? Scope { get; init; }
    public string? Path { get; init; }
}

/// <summary>The body of <c>POST /tasks/import-groups/{id}/rules</c>.</summary>
public sealed record GroupRuleInput(long RuleId);

/// <summary>The body of <c>POST /tasks/import-groups/{id}/rules/{ruleId}/move</c>: up or down.</summary>
public sealed record GroupMoveInput(string Direction);

// ---------------------------------------------------------------- export tasks

/// <summary>An export task in a list.</summary>
public record ExportTaskItem
{
    public long Id { get; init; }
    public string Name { get; init; } = string.Empty;

    /// <summary>backup, export (copies into a storage location), mail or webhook (both forward every newly filed document).</summary>
    public string Type { get; init; } = "export";
    public bool Enabled { get; init; }
    public string? Cron { get; init; }
    public bool Busy { get; init; }
    public TaskRunSummary? LastRun { get; init; }
    public DateTime? NextRun { get; init; }
}

/// <summary>
/// An export task with its settings: <c>backup</c>, or <c>export</c> (which documents, and where copies go) with <c>mail</c> or <c>webhook</c> for a
/// forwarding rule; the others are null.
/// </summary>
public sealed record ExportTaskAnswer : ExportTaskItem
{
    public BackupAnswer? Backup { get; init; }
    public DocumentExportAnswer? Export { get; init; }
    public ForwardMailAnswer? Mail { get; init; }
    public ForwardWebhookAnswer? Webhook { get; init; }
}

public sealed record ForwardMailAnswer(string To, string Subject, string? Text);

/// <summary>The token is never shown.</summary>
public sealed record ForwardWebhookAnswer(string Url, bool HasToken, bool WithFile);

public sealed record BackupAnswer(string TargetPath, bool IncludeConfig, bool IncludeDocuments, int Retention);

public sealed record DocumentExportAnswer
{
    public IReadOnlyList<NamedRef> Tags { get; init; } = [];
    public NamedRef? Recipient { get; init; }
    public NamedRef? Correspondent { get; init; }
    public NamedRef? DocumentType { get; init; }
    public NamedRef? Project { get; init; }
    public NamedRef? Owner { get; init; }
    public NamedRef? SourceLocation { get; init; }
    public string? SourceFolder { get; init; }
    public NamedRef? TargetLocation { get; init; }
    public string PathTemplate { get; init; } = "{Year}/{Title}{Ext}";
}

/// <summary>The body of <c>POST /tasks/exports</c> and <c>PATCH /tasks/exports/{id}</c>.</summary>
public sealed record ExportTaskInput
{
    public string? Name { get; init; }

    /// <summary>backup, export, mail or webhook.</summary>
    public string? Type { get; init; }
    public bool? Enabled { get; init; }
    public string? Cron { get; init; }
    public BackupInput? Backup { get; init; }
    public DocumentExportInput? Export { get; init; }
    public ForwardMailInput? Mail { get; init; }
    public ForwardWebhookInput? Webhook { get; init; }
}

public sealed record ForwardMailInput(string? To, string? Subject, string? Text);

/// <summary>An empty token keeps the stored one, null takes it away.</summary>
public sealed record ForwardWebhookInput(string? Url, string? Token, bool? WithFile);

public sealed record BackupInput(string? TargetPath, bool? IncludeConfig, bool? IncludeDocuments, int? Retention);

public sealed record DocumentExportInput
{
    public IReadOnlyList<long>? TagIds { get; init; }
    public long? RecipientId { get; init; }
    public long? CorrespondentId { get; init; }
    public long? DocumentTypeId { get; init; }
    public long? ProjectId { get; init; }
    public long? OwnerUserId { get; init; }
    public long? SourceLocationId { get; init; }
    public string? SourceFolder { get; init; }
    public long? TargetLocationId { get; init; }
    public string? PathTemplate { get; init; }
}

// ---------------------------------------------------------------- connections

/// <summary>A connection (System → Connections). Secrets are never shown: hasPassword, hasClientSecret, isOAuthConnected.</summary>
public sealed record ConnectionAnswer
{
    public long Id { get; init; }
    public string Name { get; init; } = string.Empty;

    /// <summary>smb, imap, pop3, googledrive or onedrive.</summary>
    public string Kind { get; init; } = "imap";

    /// <summary>password or oauth2.</summary>
    public string AuthMode { get; init; } = "password";

    /// <summary>none, google or microsoft.</summary>
    public string Provider { get; init; } = "none";

    /// <summary>The login (password) or the account's e-mail address (oauth2).</summary>
    public string? Username { get; init; }

    /// <summary>smb: the Windows domain.</summary>
    public string? Domain { get; init; }

    /// <summary>smb, imap, pop3.</summary>
    public string? Host { get; init; }

    /// <summary>imap, pop3.</summary>
    public int? Port { get; init; }
    public bool? UseSsl { get; init; }

    /// <summary>smb: the share and the folder in it.</summary>
    public string? Share { get; init; }
    public string? Path { get; init; }

    /// <summary>googledrive: the folder id that anchors the connection (null: My Drive).</summary>
    public string? RootFolderId { get; init; }

    /// <summary>onedrive: another drive and the folder id that anchors the connection (null: the own OneDrive, its root).</summary>
    public string? DriveId { get; init; }
    public string? RootItemId { get; init; }

    public bool HasPassword { get; init; }
    public string? OAuthClientId { get; init; }
    public bool HasClientSecret { get; init; }
    public bool IsOAuthConnected { get; init; }
    public DateTime? OAuthConnectedAt { get; init; }

    /// <summary>oauth2: where an administrator connects the account in the browser (System → Connections → Connect); null for password connections.</summary>
    public string? ConnectUrl { get; init; }

    /// <summary>oauth2: the redirect URI to register with the provider; null without a public address (System → Settings).</summary>
    public string? RedirectUri { get; init; }
}

/// <summary>The body of <c>POST /tasks/connections</c> and <c>PATCH /tasks/connections/{id}</c>.</summary>
public sealed record ConnectionInput
{
    public string? Name { get; init; }
    public string? Kind { get; init; }
    public string? AuthMode { get; init; }
    public string? Provider { get; init; }
    public string? Username { get; init; }

    /// <summary>Write-only; not sent or empty keeps the stored one.</summary>
    public string? Password { get; init; }
    public string? Domain { get; init; }
    public string? Host { get; init; }
    public int? Port { get; init; }
    public bool? UseSsl { get; init; }
    public string? Share { get; init; }
    public string? Path { get; init; }
    public string? RootFolderId { get; init; }
    public string? DriveId { get; init; }
    public string? RootItemId { get; init; }
    public string? OAuthClientId { get; init; }

    /// <summary>Write-only; not sent or empty keeps the stored one.</summary>
    public string? OAuthClientSecret { get; init; }
}

// ---------------------------------------------------------------- lists for the forms

/// <summary>A storage location to choose as a target.</summary>
public sealed record TaskStorageLocation(long Id, string Name, string Kind, bool IsDefault, bool Busy);

/// <summary>The body of <c>POST /tasks/runs/cancel</c>: what to stop (also a queued run, which has no id yet).</summary>
public sealed record TaskCancelInput(string Kind, long TaskId);
