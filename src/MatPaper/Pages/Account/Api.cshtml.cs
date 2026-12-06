using MatPaper.Api;
using MatPaper.Data;
using MatPaper.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.Account;

/// <summary>
/// The person's own keys for the API and the MCP server (docs/API.md, docs/MCP.md): make one (shown once, then only its start is kept in
/// view), see when each was last used, revoke it. A key sees and may do exactly what its person sees and may do; "may write" adds changing
/// amounts and tags and adding documents. The keys apps got through the sign-in of a device (<see cref="ApiKey.Client"/>) are under Connected apps
/// and count against a limit of their own.
/// </summary>
[Authorize]
public class ApiModel : PageModel
{
    private const int MaxKeys = 20;

    private readonly AppDbContext _db;
    private readonly CurrentUser _currentUser;
    private readonly IStringLocalizer<SharedResource> _l;

    public ApiModel(AppDbContext db, CurrentUser currentUser, IStringLocalizer<SharedResource> l)
    {
        _db = db;
        _currentUser = currentUser;
        _l = l;
    }

    public sealed record KeyRow(long Id, string Name, string Prefix, bool CanWrite, DateTime Created, DateTime? LastUsed, DateTime? Revoked);

    public IReadOnlyList<KeyRow> Keys { get; private set; } = [];

    [BindProperty]
    public string? Name { get; set; }

    [BindProperty]
    public bool CanWrite { get; set; }

    /// <summary>The key that was just made: shown this once.</summary>
    public string? NewKey { get; private set; }

    /// <summary>The address of this MatPaper as the browser sees it, for the examples.</summary>
    public string BaseUrl => $"{Request.Scheme}://{Request.Host}{Request.PathBase}";

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (_currentUser.UserId is null)
        {
            return Challenge();
        }

        await LoadAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostCreateAsync(CancellationToken ct)
    {
        if (_currentUser.UserId is not long userId)
        {
            return Challenge();
        }

        var name = Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            ModelState.AddModelError(nameof(Name), _l["Give the key a name, for example the program that uses it."]);
        }
        else if (name.Length > 100)
        {
            ModelState.AddModelError(nameof(Name), _l["At most 100 characters."]);
        }

        if (await _db.ApiKeys.CountAsync(k => k.UserId == userId && k.Client == null && k.RevokedDate == null, ct) >= MaxKeys)
        {
            ModelState.AddModelError(nameof(Name), _l["You have {0} keys already: revoke one you no longer use.", MaxKeys]);
        }

        if (!ModelState.IsValid)
        {
            await LoadAsync(ct);
            return Page();
        }

        var (key, prefix, hash) = ApiKeyAuthentication.NewKey();
        var now = DateTime.UtcNow;
        _db.ApiKeys.Add(new ApiKey
        {
            UserId = userId,
            Name = name,
            KeyPrefix = prefix,
            KeyHash = hash,
            CanWrite = CanWrite,
            CreateDate = now,
            UpdateDate = now,
            CreateUserId = userId,
            UpdateUserId = userId,
        });
        await _db.SaveChangesAsync(ct);

        // shown in this answer only: never in a redirect, a cookie or a log
        NewKey = key;
        Name = null;
        CanWrite = false;
        ModelState.Clear();
        await LoadAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostRevokeAsync(long id, CancellationToken ct)
    {
        if (_currentUser.UserId is not long userId)
        {
            return Challenge();
        }

        var key = await _db.ApiKeys.FirstOrDefaultAsync(k => k.Id == id && k.UserId == userId && k.Client == null && k.RevokedDate == null, ct);
        if (key is not null)
        {
            key.RevokedDate = DateTime.UtcNow;
            key.UpdateDate = key.RevokedDate.Value;
            key.UpdateUserId = userId;
            await _db.SaveChangesAsync(ct);
            this.Notify(_l["The key \"{0}\" was revoked: it no longer works.", key.Name].Value);
        }

        return RedirectToPage();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var userId = _currentUser.UserId;
        Keys = await _db.ApiKeys.AsNoTracking()
            .Where(k => k.UserId == userId && k.Client == null)
            .OrderBy(k => k.RevokedDate != null)
            .ThenByDescending(k => k.CreateDate)
            .Select(k => new KeyRow(k.Id, k.Name, k.KeyPrefix, k.CanWrite, k.CreateDate, k.LastUsedDate, k.RevokedDate))
            .ToListAsync(ct);
    }
}
