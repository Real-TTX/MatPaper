namespace MatPaper.Data;

/// <summary>
/// A sign-in of a device that waits for its person (<c>POST /api/v1/device/start</c>, docs/API.md "Signing in a device"): the app (ThixPaper) shows
/// <see cref="UserCode"/>, the person opens the confirm page in the browser and allows or denies it; the app polls with its secret device code and gets a
/// personal key once (<see cref="DeviceLinkState.Done"/>). Only the SHA-256 of the device code is kept. A link lives ten minutes; expired ones are deleted
/// when the next sign-in starts.
/// </summary>
public class DeviceLink : BaseEntity
{
    /// <summary>The SHA-256 of the device code (the secret only the app knows), as lowercase hex.</summary>
    public string DeviceCodeHash { get; set; } = string.Empty;

    /// <summary>The code the person reads off the app and compares (<c>WXYZ-1234</c>).</summary>
    public string UserCode { get; set; } = string.Empty;

    /// <summary>Which app asks ("thixpaper").</summary>
    public string Client { get; set; } = string.Empty;

    /// <summary>The name of the computer the app runs on ("ANNA-PC").</summary>
    public string DeviceName { get; set; } = string.Empty;

    public DateTime ExpiresDate { get; set; }

    public DeviceLinkState State { get; set; }

    /// <summary>The person who allowed or denied it (null while it waits).</summary>
    public long? UserId { get; set; }
}
