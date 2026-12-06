using System.Text.RegularExpressions;
using MatPaper.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Services;

/// <summary>A connection as its editor and the API edit it (System → Connections). Secrets are only ever written: empty keeps the stored one.</summary>
public class ConnectionForm
{
    public string Name { get; set; } = string.Empty;

    /// <summary>0 SMB, 1 IMAP, 2 POP3, 3 Google Drive, 4 OneDrive (int for plain select binding).</summary>
    public int Kind { get; set; } = 1;

    /// <summary>0 Password, 1 OAuth2.</summary>
    public int AuthMode { get; set; }

    /// <summary>0 None, 1 Google, 2 Microsoft.</summary>
    public int Provider { get; set; }

    public string? Host { get; set; }
    public int Port { get; set; } = 993;
    public bool UseSsl { get; set; } = true;
    public string? Share { get; set; }
    public string? SmbPath { get; set; }
    public string? Domain { get; set; }

    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>The account e-mail for an OAuth connection. Separate from <see cref="Username"/>
    /// so the password-mode and OAuth-mode identity fields never collide on one posted name.</summary>
    public string? OAuthEmail { get; set; }

    public string? OAuthClientId { get; set; }
    public string? OAuthClientSecret { get; set; }

    /// <summary>Optional Drive folder id that anchors the connection; empty means My Drive.</summary>
    public string? RootFolderId { get; set; }

    /// <summary>Optional OneDrive drive id (another drive, e.g. a SharePoint library); empty means the account's own OneDrive.</summary>
    /// <remarks>Separate from <see cref="RootFolderId"/> so the Drive and OneDrive fields never share a posted name.</remarks>
    public string? OneDriveDriveId { get; set; }

    /// <summary>Optional OneDrive folder id that anchors the connection; empty means the drive's root.</summary>
    public string? OneDriveRootItemId { get; set; }
}

/// <summary>
/// Creating, changing and deleting connections, for the page and for the API alike: the checks and messages of the form, and what a
/// save means for the secrets (kept unless new ones are typed; a new provider or client drops the token). The OAuth consent itself
/// stays in the browser (System → Connections → Connect).
/// </summary>
public sealed class ConnectionEditService
{
    private static readonly Regex GraphIdPattern = new("^[A-Za-z0-9!_.-]+$", RegexOptions.Compiled);

    private readonly AppDbContext _db;
    private readonly SecretProtector _secrets;
    private readonly OAuthService _oauth;
    private readonly CurrentUser _currentUser;
    private readonly IStringLocalizer<SharedResource> _l;

    public ConnectionEditService(AppDbContext db, SecretProtector secrets, OAuthService oauth, CurrentUser currentUser, IStringLocalizer<SharedResource> l)
    {
        _db = db;
        _secrets = secrets;
        _oauth = oauth;
        _currentUser = currentUser;
        _l = l;
    }

    public Task<Connection?> FindAsync(long id, CancellationToken ct = default)
        => _db.Connections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.UpdateState != UpdateState.Deleted, ct);

    /// <summary>Fills the form with a stored connection. Password and client secret stay empty.</summary>
    public static void Load(Connection entity, ConnectionForm input)
    {
        input.Name = entity.Name;
        input.Kind = (int)entity.Kind;
        input.AuthMode = (int)entity.AuthMode;
        input.Provider = (int)entity.Provider;
        input.Username = entity.AuthMode == ConnectionAuthMode.OAuth2 ? null : entity.Username;
        input.OAuthEmail = entity.AuthMode == ConnectionAuthMode.OAuth2 ? entity.Username : null;
        input.Domain = entity.Domain;
        input.OAuthClientId = entity.OAuthClientId;
        input.Password = null;
        input.OAuthClientSecret = null;

        switch (entity.Kind)
        {
            case ConnectionKind.Smb:
                var smb = TaskSettingsJson.Read<SmbEndpoint>(entity.SettingsJson);
                input.Host = smb.Host;
                input.Share = smb.Share;
                input.SmbPath = smb.Path;
                break;
            case ConnectionKind.GoogleDrive:
                var drive = TaskSettingsJson.Read<GoogleDriveEndpoint>(entity.SettingsJson);
                input.RootFolderId = drive.RootFolderId;
                break;
            case ConnectionKind.OneDrive:
                var oneDrive = TaskSettingsJson.Read<OneDriveEndpoint>(entity.SettingsJson);
                input.OneDriveDriveId = oneDrive.DriveId;
                input.OneDriveRootItemId = oneDrive.RootItemId;
                break;
            default:
                var mail = TaskSettingsJson.Read<MailEndpoint>(entity.SettingsJson);
                input.Host = mail.Host;
                input.Port = mail.Port == 0 ? 993 : mail.Port;
                input.UseSsl = mail.UseSsl;
                break;
        }
    }

    /// <summary>Checks and saves a connection (<paramref name="id"/> 0: a new one).</summary>
    public async Task<TaskSaveResult<Connection>> SaveAsync(long id, ConnectionForm input, CancellationToken ct = default)
    {
        var result = await BindAsync(id, input, ct);
        if (result.Entity is not null)
        {
            await CommitAsync(ct);
        }

        return result;
    }

    /// <summary>Writes what <see cref="BindAsync"/> applied.</summary>
    public Task CommitAsync(CancellationToken ct = default) => _db.SaveChangesAsync(ct);

    /// <summary>
    /// Checks the form and applies it to the tracked connection (a new one is added), without saving: <see cref="CommitAsync"/>
    /// writes it. The errors are keyed by the names of <see cref="ConnectionForm"/>.
    /// </summary>
    public async Task<TaskSaveResult<Connection>> BindAsync(long id, ConnectionForm input, CancellationToken ct = default)
    {
        var errors = new Dictionary<string, string>();
        void Add(string field, string message) => errors.TryAdd(field, message);

        Connection? existing = null;
        if (id != 0)
        {
            existing = await _db.Connections.FirstOrDefaultAsync(c => c.Id == id && c.UpdateState != UpdateState.Deleted, ct);
            if (existing is null)
            {
                return TaskSaveResult<Connection>.Missing;
            }
        }

        var name = input.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            Add(nameof(ConnectionForm.Name), _l["Name is required."]);
        }
        else
        {
            var taken = await _db.Connections.AnyAsync(c =>
                c.Id != id && c.UpdateState != UpdateState.Deleted && c.Name.ToLower() == name.ToLower(), ct);
            if (taken)
            {
                Add(nameof(ConnectionForm.Name), _l["A connection with that name already exists."]);
            }
        }

        var kind = (ConnectionKind)input.Kind;
        var authMode = (ConnectionAuthMode)input.AuthMode;
        var provider = authMode == ConnectionAuthMode.OAuth2 ? (OAuthProvider)input.Provider : OAuthProvider.None;

        if (kind == ConnectionKind.Smb && authMode == ConnectionAuthMode.OAuth2)
        {
            Add(nameof(ConnectionForm.AuthMode), _l["SMB does not support OAuth."]);
        }

        var isCloud = kind is ConnectionKind.GoogleDrive or ConnectionKind.OneDrive;
        if (isCloud && authMode != ConnectionAuthMode.OAuth2)
        {
            Add(nameof(ConnectionForm.AuthMode), _l["Cloud drives require OAuth."]);
        }

        if (kind == ConnectionKind.GoogleDrive && authMode == ConnectionAuthMode.OAuth2 && provider != OAuthProvider.Google)
        {
            Add(nameof(ConnectionForm.Provider), _l["Google Drive needs the Google provider."]);
        }
        if (kind == ConnectionKind.OneDrive && authMode == ConnectionAuthMode.OAuth2 && provider != OAuthProvider.Microsoft)
        {
            Add(nameof(ConnectionForm.Provider), _l["OneDrive needs the Microsoft provider."]);
        }

        if (authMode == ConnectionAuthMode.OAuth2 && provider == OAuthProvider.None)
        {
            Add(nameof(ConnectionForm.Provider), _l["Choose a provider."]);
        }

        // The account identity comes from a different field per mode, so the two never collide on
        // one posted name (an OAuth email and a password username are separate inputs).
        var accountName = (authMode == ConnectionAuthMode.OAuth2 ? input.OAuthEmail : input.Username)?.Trim();
        if (string.IsNullOrWhiteSpace(accountName))
        {
            Add(
                authMode == ConnectionAuthMode.OAuth2 ? nameof(ConnectionForm.OAuthEmail) : nameof(ConnectionForm.Username),
                authMode == ConnectionAuthMode.OAuth2
                    ? _l["The account e-mail address is required."]
                    : _l["Username is required."]);
        }

        string settingsJson;
        switch (kind)
        {
            case ConnectionKind.Smb:
                if (string.IsNullOrWhiteSpace(input.Host) || string.IsNullOrWhiteSpace(input.Share))
                {
                    Add(nameof(ConnectionForm.Host), _l["Host and share are required."]);
                }
                // "Documents/MatPaper" in the share field means share Documents, folder MatPaper.
                var split = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
                var shareParts = (input.Share ?? string.Empty).Replace('\\', '/').Split('/', split);
                var folderParts = shareParts.Skip(1)
                    .Concat((input.SmbPath ?? string.Empty).Replace('\\', '/').Split('/', split))
                    .ToList();
                settingsJson = TaskSettingsJson.Write(new SmbEndpoint
                {
                    Host = input.Host?.Trim() ?? string.Empty,
                    Share = shareParts.FirstOrDefault() ?? string.Empty,
                    Path = folderParts.Count > 0 ? string.Join("/", folderParts) : null
                });
                break;

            case ConnectionKind.GoogleDrive:
                settingsJson = TaskSettingsJson.Write(new GoogleDriveEndpoint
                {
                    RootFolderId = string.IsNullOrWhiteSpace(input.RootFolderId) ? null : input.RootFolderId.Trim()
                });
                break;

            case ConnectionKind.OneDrive:
                settingsJson = TaskSettingsJson.Write(new OneDriveEndpoint
                {
                    DriveId = NormalizeGraphId(input.OneDriveDriveId, nameof(ConnectionForm.OneDriveDriveId), errors),
                    RootItemId = NormalizeGraphId(input.OneDriveRootItemId, nameof(ConnectionForm.OneDriveRootItemId), errors)
                });
                break;

            default:
                if (string.IsNullOrWhiteSpace(input.Host))
                {
                    Add(nameof(ConnectionForm.Host), _l["Host is required."]);
                }
                settingsJson = TaskSettingsJson.Write(new MailEndpoint
                {
                    Host = input.Host?.Trim() ?? string.Empty,
                    Port = input.Port <= 0 ? 993 : input.Port,
                    UseSsl = input.UseSsl
                });
                break;
        }

        if (authMode == ConnectionAuthMode.Password && id == 0 && string.IsNullOrEmpty(input.Password))
        {
            Add(nameof(ConnectionForm.Password), _l["A password is required for a new connection."]);
        }

        if (authMode == ConnectionAuthMode.OAuth2)
        {
            if (string.IsNullOrWhiteSpace(input.OAuthClientId))
            {
                Add(nameof(ConnectionForm.OAuthClientId), _l["The client id is required."]);
            }
            if (id == 0 && string.IsNullOrEmpty(input.OAuthClientSecret))
            {
                Add(nameof(ConnectionForm.OAuthClientSecret), _l["The client secret is required."]);
            }
        }

        if (errors.Count > 0)
        {
            return new TaskSaveResult<Connection>(null, errors);
        }

        var now = DateTime.UtcNow;
        Connection entity;
        if (existing is not null)
        {
            entity = existing;
        }
        else
        {
            entity = new Connection { CreateDate = now, CreateUserId = _currentUser.UserId, UpdateState = UpdateState.Created };
            _db.Connections.Add(entity);
        }

        // Changing provider or client invalidates any stored token.
        if (entity.AuthMode == ConnectionAuthMode.OAuth2
            && (entity.Provider != provider || (input.OAuthClientId?.Trim() ?? string.Empty) != (entity.OAuthClientId ?? string.Empty)))
        {
            entity.ProtectedRefreshToken = string.Empty;
            entity.OAuthConnectedUtc = null;
            _oauth.Forget(entity.Id);
        }

        entity.Name = name;
        entity.Kind = kind;
        entity.AuthMode = authMode;
        entity.Provider = provider;
        entity.SettingsJson = settingsJson;
        entity.Username = accountName;
        entity.Domain = kind == ConnectionKind.Smb ? (string.IsNullOrWhiteSpace(input.Domain) ? null : input.Domain.Trim()) : null;

        if (authMode == ConnectionAuthMode.Password)
        {
            if (!string.IsNullOrEmpty(input.Password))
            {
                entity.ProtectedPassword = _secrets.Protect(input.Password);
            }
            entity.OAuthClientId = null;
            entity.ProtectedClientSecret = string.Empty;
            entity.ProtectedRefreshToken = string.Empty;
        }
        else
        {
            entity.OAuthClientId = input.OAuthClientId?.Trim();
            if (!string.IsNullOrEmpty(input.OAuthClientSecret))
            {
                entity.ProtectedClientSecret = _secrets.Protect(input.OAuthClientSecret);
            }
            entity.ProtectedPassword = string.Empty;
        }

        if (existing is not null)
        {
            entity.UpdateState = UpdateState.Updated;
        }
        entity.UpdateDate = now;
        entity.UpdateUserId = _currentUser.UserId;

        return new TaskSaveResult<Connection>(entity, errors);
    }

    /// <summary>Deletes a connection and forgets its cached token. False when there is no such connection.</summary>
    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        var entity = await _db.Connections.FirstOrDefaultAsync(c => c.Id == id && c.UpdateState != UpdateState.Deleted, ct);
        if (entity is null)
        {
            return false;
        }

        entity.UpdateState = UpdateState.Deleted;
        entity.UpdateDate = DateTime.UtcNow;
        entity.UpdateUserId = _currentUser.UserId;
        await _db.SaveChangesAsync(ct);
        _oauth.Forget(entity.Id);
        return true;
    }

    /// <summary>
    /// Cleans an optional Microsoft Graph drive/item id: decodes a value copied URL-encoded from
    /// the OneDrive address bar (<c>%21</c> → <c>!</c>) and trims it. The id ends up in Graph URL
    /// paths unescaped, so anything beyond Graph's id alphabet is rejected on the field.
    /// </summary>
    private string? NormalizeGraphId(string? value, string field, Dictionary<string, string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string id;
        try
        {
            id = Uri.UnescapeDataString(value.Trim()).Trim();
        }
        catch (UriFormatException)
        {
            id = value.Trim();
        }

        if (id.Length > 256 || !GraphIdPattern.IsMatch(id))
        {
            errors.TryAdd(field, _l["IDs may only contain letters, digits and ! - _ ."]);
        }

        return id;
    }
}
