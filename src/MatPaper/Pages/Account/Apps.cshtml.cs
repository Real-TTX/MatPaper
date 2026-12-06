using MatPaper.Api;
using MatPaper.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.Account;

/// <summary>
/// The apps the person connected through the sign-in of a device (ThixPaper on a computer, <see cref="DeviceSignInService"/>): which device, since when,
/// when it was last used. "Disconnect" revokes its key at once; the app has to be signed in again. The personal keys stay on the API page.
/// </summary>
[Authorize]
public class AppsModel(DeviceSignInService devices, CurrentUser currentUser, IStringLocalizer<SharedResource> l) : PageModel
{
    public IReadOnlyList<ConnectedApp> Items { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (currentUser.UserId is not long userId)
        {
            return Challenge();
        }

        Items = await devices.ListAsync(userId, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostDisconnectAsync(long id, CancellationToken ct)
    {
        if (currentUser.UserId is not long userId)
        {
            return Challenge();
        }

        if (await devices.DisconnectAsync(userId, id, ct) is { } device)
        {
            this.Notify(l["\"{0}\" was disconnected: the app no longer has access.", device].Value);
        }

        return RedirectToPage();
    }
}
