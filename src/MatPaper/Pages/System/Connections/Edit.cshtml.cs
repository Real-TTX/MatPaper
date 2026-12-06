using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using MatPaper.Data;
using MatPaper.Services;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.System.Connections;

/// <summary>
/// Creates and edits a connection. A password connection needs a username and secret; an OAuth
/// connection needs the self-hoster's own client id and secret, then a one-off "Connect" that
/// runs the provider consent flow and stores a refresh token. Secrets are never rendered back.
/// Checks and saving live in <see cref="ConnectionEditService"/> (shared with the API).
/// </summary>
public class EditModel : PageModel
{
    private readonly AppDbContext _db;
    private readonly ConnectionEditService _connections;
    private readonly SecretProtector _secrets;
    private readonly OAuthService _oauth;
    private readonly CurrentUser _currentUser;
    private readonly IStringLocalizer<SharedResource> _l;

    public EditModel(AppDbContext db, ConnectionEditService connections, SecretProtector secrets, OAuthService oauth, CurrentUser currentUser, IStringLocalizer<SharedResource> l)
    {
        _db = db;
        _connections = connections;
        _secrets = secrets;
        _oauth = oauth;
        _currentUser = currentUser;
        _l = l;
    }

    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id != 0;

    /// <summary>Whether this saved connection already holds a refresh token.</summary>
    public bool IsConnected { get; private set; }
    public string? ConnectedAccount { get; private set; }
    public DateTime? ConnectedUtc { get; private set; }

    /// <summary>The redirect URI to register with the provider, or null when no public URL is set.</summary>
    public string? RedirectUri => _oauth.RedirectUri();

    /// <summary>The fields of the editor (<see cref="ConnectionForm"/>, shared with the API).</summary>
    public class InputModel : ConnectionForm
    {
    }

    public async Task<IActionResult> OnGetAsync()
    {
        SetBreadcrumb();

        if (IsEdit)
        {
            var entity = await _connections.FindAsync(Id);
            if (entity is null)
            {
                return NotFound();
            }

            Input = new InputModel();
            ConnectionEditService.Load(entity, Input);

            IsConnected = entity.IsOAuthConnected;
            ConnectedAccount = entity.Username;
            ConnectedUtc = entity.OAuthConnectedUtc;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        SetBreadcrumb();

        var entity = await ValidateAndBindAsync();
        if (entity is null)
        {
            await ReloadStatusAsync();
            return Page();
        }

        await _connections.CommitAsync();

        // OAuth connections need the consent flow next, so land back on the editor with the
        // Connect button instead of the list.
        if (entity.AuthMode == ConnectionAuthMode.OAuth2 && !entity.IsOAuthConnected)
        {
            this.Notify(_l["Saved. Now press Connect to authorize the account."].Value);
            return RedirectToPage("Edit", new { id = entity.Id });
        }

        return RedirectToPage("Index");
    }

    /// <summary>
    /// Creates a password connection (NAS share, mailbox) for the "New connection ..." dialog of other
    /// pages and answers with JSON, so the caller can select it without leaving its form. OAuth and
    /// cloud connections need the consent flow and stay on this page.
    /// </summary>
    public async Task<IActionResult> OnPostQuickAsync()
    {
        if (Input.AuthMode != (int)ConnectionAuthMode.Password
            || Input.Kind is (int)ConnectionKind.GoogleDrive or (int)ConnectionKind.OneDrive)
        {
            return new JsonResult(new { ok = false, errors = new[] { _l["Only password connections can be created here."].Value } });
        }

        var entity = await ValidateAndBindAsync();
        if (entity is null)
        {
            var errors = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).Where(m => !string.IsNullOrWhiteSpace(m)).Distinct().ToList();
            return new JsonResult(new { ok = false, errors });
        }

        await _connections.CommitAsync();
        return new JsonResult(new { ok = true, id = entity.Id, name = entity.Name, kind = (int)entity.Kind });
    }

    /// <summary>Saves the draft (if needed) and redirects to the provider's consent screen.</summary>
    public async Task<IActionResult> OnPostConnectAsync()
    {
        SetBreadcrumb();

        var entity = await ValidateAndBindAsync();
        if (entity is null)
        {
            await ReloadStatusAsync();
            return Page();
        }

        if (entity.AuthMode != ConnectionAuthMode.OAuth2)
        {
            ModelState.AddModelError(string.Empty, _l["Connecting only applies to OAuth connections."]);
            await ReloadStatusAsync();
            return Page();
        }

        await _connections.CommitAsync();

        var redirectUri = _oauth.RedirectUri();
        if (string.IsNullOrEmpty(redirectUri))
        {
            this.Notify(_l["Set the public address under System, Settings before connecting."].Value, NoticeKind.Danger);
            return RedirectToPage("Edit", new { id = entity.Id });
        }

        // State ties the callback to this connection, this admin and a short window, and carries
        // a nonce echoed via TempData so a forged callback cannot complete the flow.
        var nonce = Guid.NewGuid().ToString("N");
        var state = _secrets.Protect(JsonSerializer.Serialize(new OAuthState(
            entity.Id, nonce, _currentUser.UserId ?? 0, DateTime.UtcNow.AddMinutes(10))));
        TempData["OAuthNonce"] = nonce;

        return Redirect(_oauth.BuildAuthorizationUrl(entity, state, redirectUri));
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (!IsEdit)
        {
            return RedirectToPage("Index");
        }

        if (!await _connections.DeleteAsync(Id))
        {
            return NotFound();
        }

        return RedirectToPage("Index");
    }

    /// <summary>Validates the form and returns the tracked entity to save, or null on error.</summary>
    private async Task<Connection?> ValidateAndBindAsync()
    {
        var result = await _connections.BindAsync(Id, Input);
        if (result.NotFound)
        {
            throw new InvalidOperationException("Connection vanished.");
        }

        foreach (var (field, message) in result.Errors)
        {
            ModelState.AddModelError("Input." + field, message);
        }

        return result.Entity;
    }

    private async Task ReloadStatusAsync()
    {
        if (!IsEdit)
        {
            return;
        }

        var entity = await _db.Connections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == Id);
        IsConnected = entity?.IsOAuthConnected ?? false;
        ConnectedAccount = entity?.Username;
        ConnectedUtc = entity?.OAuthConnectedUtc;
    }

    private void SetBreadcrumb()
    {
        ViewData["Breadcrumb"] = IsEdit ? "System / Connections / Edit" : "System / Connections / New";
        ViewData["Title"] = IsEdit ? Input.Name : null;
    }

    public sealed record OAuthState(long ConnectionId, string Nonce, long UserId, DateTime ExpiresUtc);
}
