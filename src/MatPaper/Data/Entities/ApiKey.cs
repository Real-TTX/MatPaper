namespace MatPaper.Data;

/// <summary>
/// A personal key for the API (<c>/api/v1</c>) and the MCP server (<c>/mcp</c>): it acts as its user, with the user's rights, and sees exactly
/// what the user sees. Only the SHA-256 of the key is kept; <see cref="KeyPrefix"/> is the start of the key, so the user can tell keys apart.
/// A key with a <see cref="Client"/> was made by the sign-in of a device (an app such as ThixPaper, <see cref="DeviceLink"/>): it is listed under
/// Account → Connected apps, not under Account → API.
/// </summary>
public class ApiKey : BaseEntity
{
    public long UserId { get; set; }

    /// <summary>What the key is for, as the user named it ("MatBill", "Claude").</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The first characters of the key (<c>mp_AbCd1234</c>), shown in the list and used to find the key.</summary>
    public string KeyPrefix { get; set; } = string.Empty;

    /// <summary>The SHA-256 of the whole key, as lowercase hex.</summary>
    public string KeyHash { get; set; } = string.Empty;

    /// <summary>The key may change documents (amounts, tags) and add new ones; without it the key only reads.</summary>
    public bool CanWrite { get; set; }

    public DateTime? LastUsedDate { get; set; }

    /// <summary>The app whose device sign-in made the key ("thixpaper"); null for a personal key made on the API page.</summary>
    public string? Client { get; set; }

    /// <summary>The name of the device the app runs on ("ANNA-PC"), set with <see cref="Client"/>.</summary>
    public string? DeviceName { get; set; }

    /// <summary>Set when the key was revoked: it no longer works, but stays in the list as a record.</summary>
    public DateTime? RevokedDate { get; set; }

    public User? User { get; set; }
}
