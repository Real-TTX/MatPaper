using MatPaper.Api;
using MatPaper.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.Account;

/// <summary>
/// The confirm page of the sign-in of a device (the <c>verificationUrl</c> of <c>POST /api/v1/device/start</c>): behind the normal sign-in (also through
/// MatIdentity, the address with its code comes back after it), it shows the code the app shows and the name of the device and asks whether the app may
/// use MatPaper as the person. Without a code, or with one that waits for nobody, the person types the code (case and dash do not matter).
/// After the decision the person lands on Connected apps.
/// </summary>
[Authorize]
public class AppLinkModel(DeviceSignInService devices, CurrentUser currentUser, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string? Code { get; set; }

    /// <summary>The sign-in that waits under <see cref="Code"/>, null when there is none.</summary>
    public DeviceRequest? Device { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (currentUser.UserId is null)
        {
            return Challenge();
        }

        Device = await devices.FindAsync(Code, ct);
        if (Device is null && !string.IsNullOrWhiteSpace(Code))
        {
            ModelState.AddModelError(nameof(Code), l["This code is unknown or has expired. Check it, or start the sign-in in the app again."]);
        }

        return Page();
    }

    public Task<IActionResult> OnPostAllowAsync(CancellationToken ct) => DecideAsync(true, ct);

    public Task<IActionResult> OnPostDenyAsync(CancellationToken ct) => DecideAsync(false, ct);

    private async Task<IActionResult> DecideAsync(bool allow, CancellationToken ct)
    {
        if (currentUser.UserId is not long userId)
        {
            return Challenge();
        }

        var request = await devices.FindAsync(Code, ct);
        var decision = request is null ? DeviceDecision.Unknown : await devices.DecideAsync(userId, Code, allow, ct);
        switch (decision)
        {
            case DeviceDecision.Allowed:
                this.Notify(l["{0} on \"{1}\" is connected. You can go back to the app.", request!.AppName, request.DeviceName].Value);
                return RedirectToPage("/Account/Apps");

            case DeviceDecision.Denied:
                this.Notify(l["{0} on \"{1}\" was not connected.", request!.AppName, request.DeviceName].Value, NoticeKind.Info);
                return RedirectToPage("/Account/Apps");

            case DeviceDecision.TooMany:
                Device = request;
                ModelState.AddModelError(string.Empty, l["You have {0} connected apps already: disconnect one you no longer use.", DeviceSignInService.MaxDevices]);
                return Page();

            default:
                ModelState.AddModelError(nameof(Code), l["This code is unknown or has expired. Check it, or start the sign-in in the app again."]);
                return Page();
        }
    }
}
