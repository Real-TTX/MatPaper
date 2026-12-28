namespace MatPaper.Data;

public enum UpdateState
{
    Deleted = 0,
    Created = 1,
    Updated = 2
}

public enum OcrState
{
    Pending = 0,
    Done = 1,
    Failed = 2,

    /// <summary>
    /// Never queued for analysis. Files discovered by a storage search start here so a
    /// search over thousands of files costs nothing; the user starts OCR explicitly.
    /// </summary>
    Deferred = 3
}

/// <summary>
/// Whether a document still needs a human to review the auto-suggested
/// metadata (type, correspondent, date, tags) in the inbox, or has been
/// confirmed ("gelesen"/erledigt).
/// </summary>
public enum ReviewState
{
    Pending = 0,
    Reviewed = 1,

    /// <summary>
    /// A known file that is deliberately not managed by MatPaper. Used for files a storage
    /// search discovered and the user waved away; the file itself is never touched, and the
    /// row keeps the next search from offering it again.
    /// </summary>
    Ignored = 2
}

/// <summary>How a document entered MatPaper. Shown as a badge in the inbox.</summary>
public enum DocumentOrigin
{
    Upload = 0,
    Mail = 1,
    ImportFolder = 2,
    CameraScan = 3,

    /// <summary>Found by a storage search; the file already lay inside the storage location.</summary>
    StorageScan = 4
}

/// <summary>Where a <see cref="StorageLocation"/> keeps its files.</summary>
public enum StorageKind
{
    /// <summary>A folder on the local filesystem (or a mount inside the container).</summary>
    Local = 0,

    /// <summary>An SMB/CIFS network share reached directly over the network.</summary>
    Smb = 1,

    /// <summary>A cloud drive (Google Drive, OneDrive) reached through a saved <see cref="Connection"/>.</summary>
    Cloud = 2
}

/// <summary>Which protocol or service a <see cref="Connection"/> speaks.</summary>
public enum ConnectionKind
{
    Smb = 0,
    Imap = 1,
    Pop3 = 2,
    GoogleDrive = 3,
    OneDrive = 4
}

/// <summary>How a <see cref="Connection"/> signs in.</summary>
public enum ConnectionAuthMode
{
    Password = 0,
    OAuth2 = 1
}

/// <summary>The OAuth identity provider behind an OAuth2 connection.</summary>
public enum OAuthProvider
{
    None = 0,
    Google = 1,
    Microsoft = 2
}

public enum ImportTaskType
{
    Imap = 0,
    Pop3 = 1,
    Filesystem = 2,
    Smb = 3
}

public enum ExportTaskType
{
    Backup = 0,

    /// <summary>Copies documents into another storage location.</summary>
    Export = 1,

    /// <summary>Forwards every newly filed document by mail.</summary>
    Mail = 2,

    /// <summary>Forwards every newly filed document to a webhook.</summary>
    Webhook = 3
}

/// <summary>Where a <see cref="DocumentForward"/> stands.</summary>
public enum DocumentForwardState
{
    /// <summary>Goes out with the next run after <see cref="DocumentForward.NextAttemptAt"/>.</summary>
    Waiting = 0,
    Sending = 1,
    Sent = 2,

    /// <summary>Given up; "Run now" tries again.</summary>
    Failed = 3
}

public enum TaskRunKind
{
    Import = 0,
    Export = 1,

    /// <summary>A storage search. <c>TaskRun.TaskId</c> is then the storage location id.</summary>
    Scan = 2,

    /// <summary>"Align to template" of a storage location. <c>TaskRun.TaskId</c> is the storage location id.</summary>
    Align = 3,

    /// <summary>A run of a whole import group. <c>TaskRun.TaskId</c> is the group id; every rule inside also records its own run.</summary>
    ImportGroup = 4
}

public enum TaskRunState
{
    Running = 0,
    Success = 1,
    Failed = 2,

    /// <summary>Stopped by a user while it was running (or before it started).</summary>
    Cancelled = 3
}

/// <summary>Where the sign-in of a device stands (<see cref="DeviceLink"/>).</summary>
public enum DeviceLinkState
{
    /// <summary>Waits for the person in the browser.</summary>
    Pending = 0,

    /// <summary>Allowed: the next poll of the app gets its key.</summary>
    Approved = 1,

    /// <summary>The person said no.</summary>
    Denied = 2,

    /// <summary>The app fetched its key; the link is used up.</summary>
    Done = 3
}
