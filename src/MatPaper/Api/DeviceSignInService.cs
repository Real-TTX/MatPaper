using System.Security.Cryptography;
using MatPaper.Configuration;
using MatPaper.Data;
using MatPaper.Services;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Api;

/// <summary>What a device gets when it starts its sign-in (the answer of <c>POST /api/v1/device/start</c>).</summary>
public sealed record DeviceStartAnswer(string DeviceCode, string UserCode, string VerificationUrl, int Interval, int ExpiresIn);

/// <summary>The body of <c>POST /api/v1/device/start</c>.</summary>
public sealed record DeviceStartInput(string? Client, string? DeviceName);

/// <summary>The body of <c>POST /api/v1/device/poll</c>.</summary>
public sealed record DevicePollInput(string? DeviceCode);

/// <summary>The answer of <c>POST /api/v1/device/poll</c> once the person allowed the device: its key (a normal <c>mp_…</c> key) and whose it is.</summary>
public sealed record DeviceTokenAnswer(string Token, string AccountName);

/// <summary>A sign-in that waits for its person, as the confirm page shows it.</summary>
public sealed record DeviceRequest(string UserCode, string Client, string AppName, string DeviceName, DateTime ExpiresDate);

/// <summary>An app a person connected (Account → Connected apps).</summary>
public sealed record ConnectedApp(long Id, string Client, string AppName, string DeviceName, DateTime Connected, DateTime? LastUsed);

/// <summary>What polling gives: still waiting, the key (once), or nothing more (denied, expired, unknown, fetched already).</summary>
public enum DevicePollState
{
    Waiting,
    Granted,
    Gone
}

public sealed record DevicePollResult(DevicePollState State, DeviceTokenAnswer? Answer = null);

/// <summary>What became of the decision on the confirm page.</summary>
public enum DeviceDecision
{
    Allowed,
    Denied,

    /// <summary>The code waits for nobody (unknown, expired, decided already).</summary>
    Unknown,

    /// <summary>The person has <see cref="DeviceSignInService.MaxDevices"/> connected apps already.</summary>
    TooMany
}

/// <summary>
/// The sign-in of a device in the browser (RFC 8628 in short, docs/API.md "Signing in a device"), so that an app such as ThixPaper never asks for a
/// password or a pasted key: the app starts it and shows a code, the person opens the confirm page (behind the normal sign-in, also through MatIdentity),
/// compares the code and allows it; the app, polling with its secret device code, then gets a personal key once. That key is a normal key of the API
/// (<see cref="ApiKeyAuthentication.NewKey"/>) that may write, marked with the app and the device (<see cref="ApiKey.Client"/>), so the person's own
/// rights still limit everything and the whole <c>/api/v1</c> works with it. Only the hashes of the device code and of the key are kept.
/// The person sees and disconnects the apps under Account → Connected apps.
/// </summary>
public sealed class DeviceSignInService(
    AppDbContext db,
    AppConfig config,
    MatPlatformSettings platform,
    IHttpContextAccessor http,
    IStringLocalizer<SharedResource> l,
    ILogger<DeviceSignInService> logger)
{
    /// <summary>Seconds the app waits between two polls.</summary>
    public const int Interval = 5;

    /// <summary>Seconds a sign-in waits for its person.</summary>
    public const int ExpiresInSeconds = 600;

    /// <summary>Apps (devices) one person may have connected at a time; the personal keys of the API page have their own limit.</summary>
    public const int MaxDevices = 20;

    // no 0/O, 1/I/L: what a person reads off a screen and types
    private const string Letters = "ABCDEFGHJKMNPQRSTUVWXYZ";

    /// <summary>The names of the apps MatPaper knows; any other client is shown as it calls itself.</summary>
    private static readonly Dictionary<string, string> AppNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["thixpaper"] = "ThixPaper",
        // the iPhone and iPad app (repository MatPaperMobile, ios/)
        ["matpaper-ios"] = "MatPaper (iOS)",
    };

    /// <summary>How an app is named on the pages ("thixpaper" is "ThixPaper").</summary>
    public static string AppName(string? client)
        => string.IsNullOrEmpty(client) ? string.Empty : AppNames.TryGetValue(client, out var name) ? name : client;

    /// <summary>A code as the person may type it (<c>wxyz1234</c>, <c>WXYZ 1234</c>) in its stored form <c>WXYZ-1234</c>.</summary>
    public static string NormalizeUserCode(string? code)
    {
        var clean = new string((code ?? string.Empty).Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return clean.Length == 8 ? $"{clean[..4]}-{clean[4..]}" : clean;
    }

    /// <summary>Starts the sign-in of a device; expired sign-ins of others are cleared away on the way.</summary>
    public async Task<DeviceStartAnswer> StartAsync(DeviceStartInput input, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        await db.DeviceLinks.Where(d => d.ExpiresDate < now).ExecuteDeleteAsync(ct);

        var deviceCode = Base64Url(RandomNumberGenerator.GetBytes(32));
        string userCode;
        do
        {
            var letters = new string(Enumerable.Range(0, 4).Select(_ => Letters[RandomNumberGenerator.GetInt32(Letters.Length)]).ToArray());
            userCode = $"{letters}-{RandomNumberGenerator.GetInt32(10000):D4}";
        }
        while (await db.DeviceLinks.AnyAsync(d => d.UserCode == userCode, ct));

        db.DeviceLinks.Add(new DeviceLink
        {
            DeviceCodeHash = ApiKeyAuthentication.Hash(deviceCode),
            UserCode = userCode,
            Client = Clean(input.Client, 40) is { Length: > 0 } client ? client : "app",
            DeviceName = Clean(input.DeviceName, 120) is { Length: > 0 } device ? device : l["unknown device"].Value,
            ExpiresDate = now.AddSeconds(ExpiresInSeconds),
            State = DeviceLinkState.Pending,
            CreateDate = now,
            UpdateDate = now,
        });
        await db.SaveChangesAsync(ct);

        var url = $"{PublicBaseUrl()}/Account/Apps/Link?code={Uri.EscapeDataString(userCode)}";
        return new DeviceStartAnswer(deviceCode, userCode, url, Interval, ExpiresInSeconds);
    }

    /// <summary>
    /// The app asks whether its person decided. Allowed: a key is made and given this once (the link is used up in the same step, so two polls at
    /// the same moment cannot both get one). An earlier key of the same app on the same device is revoked: signing in again replaces it.
    /// </summary>
    public async Task<DevicePollResult> PollAsync(string? deviceCode, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(deviceCode) || deviceCode.Length > 200)
        {
            return new DevicePollResult(DevicePollState.Gone);
        }

        var now = DateTime.UtcNow;
        var hash = ApiKeyAuthentication.Hash(deviceCode);
        var link = await db.DeviceLinks.AsNoTracking().FirstOrDefaultAsync(d => d.DeviceCodeHash == hash, ct);
        if (link is null || link.ExpiresDate <= now || link.State is DeviceLinkState.Denied or DeviceLinkState.Done)
        {
            return new DevicePollResult(DevicePollState.Gone);
        }

        if (link.State == DeviceLinkState.Pending)
        {
            return new DevicePollResult(DevicePollState.Waiting);
        }

        var claimed = await db.DeviceLinks.Where(d => d.Id == link.Id && d.State == DeviceLinkState.Approved)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, DeviceLinkState.Done).SetProperty(d => d.UpdateDate, now), ct);
        var user = claimed == 1 ? await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == link.UserId && u.IsActive, ct) : null;
        if (user is null)
        {
            return new DevicePollResult(DevicePollState.Gone);
        }

        await db.ApiKeys.Where(k => k.UserId == user.Id && k.Client == link.Client && k.DeviceName == link.DeviceName && k.RevokedDate == null)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.RevokedDate, now).SetProperty(k => k.UpdateDate, now).SetProperty(k => k.UpdateUserId, user.Id), ct);

        var (key, prefix, keyHash) = ApiKeyAuthentication.NewKey();
        var name = $"{AppName(link.Client)} · {link.DeviceName}";
        db.ApiKeys.Add(new ApiKey
        {
            UserId = user.Id,
            Name = name.Length > 100 ? name[..100] : name,
            KeyPrefix = prefix,
            KeyHash = keyHash,
            CanWrite = true,
            Client = link.Client,
            DeviceName = link.DeviceName,
            CreateDate = now,
            UpdateDate = now,
            CreateUserId = user.Id,
            UpdateUserId = user.Id,
        });
        await db.SaveChangesAsync(ct);

        logger.LogInformation("{App} on {Device} was connected to the account of user {UserId}", link.Client, link.DeviceName, user.Id);
        return new DevicePollResult(DevicePollState.Granted, new DeviceTokenAnswer(key, string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName));
    }

    /// <summary>The sign-in that waits for its person under this code (case and dash do not matter); null when there is none or it expired.</summary>
    public async Task<DeviceRequest?> FindAsync(string? userCode, CancellationToken ct = default)
    {
        var code = NormalizeUserCode(userCode);
        if (code.Length != 9)
        {
            return null;
        }

        var now = DateTime.UtcNow;
        var link = await db.DeviceLinks.AsNoTracking()
            .FirstOrDefaultAsync(d => d.UserCode == code && d.State == DeviceLinkState.Pending && d.ExpiresDate > now, ct);
        return link is null ? null : new DeviceRequest(link.UserCode, link.Client, AppName(link.Client), link.DeviceName, link.ExpiresDate);
    }

    /// <summary>The person allows (or denies) the device that shows this code.</summary>
    public async Task<DeviceDecision> DecideAsync(long userId, string? userCode, bool allow, CancellationToken ct = default)
    {
        var code = NormalizeUserCode(userCode);
        var now = DateTime.UtcNow;
        var link = code.Length != 9 ? null : await db.DeviceLinks
            .FirstOrDefaultAsync(d => d.UserCode == code && d.State == DeviceLinkState.Pending && d.ExpiresDate > now, ct);
        if (link is null)
        {
            return DeviceDecision.Unknown;
        }

        // the same app on the same device replaces its earlier key, so it does not count
        if (allow && await db.ApiKeys.CountAsync(k => k.UserId == userId && k.Client != null && k.RevokedDate == null
                && !(k.Client == link.Client && k.DeviceName == link.DeviceName), ct) >= MaxDevices)
        {
            return DeviceDecision.TooMany;
        }

        link.State = allow ? DeviceLinkState.Approved : DeviceLinkState.Denied;
        link.UserId = userId;
        link.UpdateDate = now;
        link.UpdateUserId = userId;
        await db.SaveChangesAsync(ct);
        return allow ? DeviceDecision.Allowed : DeviceDecision.Denied;
    }

    /// <summary>The apps the person connected and did not disconnect (newest first).</summary>
    public async Task<IReadOnlyList<ConnectedApp>> ListAsync(long userId, CancellationToken ct = default)
    {
        var keys = await db.ApiKeys.AsNoTracking()
            .Where(k => k.UserId == userId && k.Client != null && k.RevokedDate == null)
            .OrderByDescending(k => k.CreateDate)
            .Select(k => new { k.Id, k.Client, k.DeviceName, k.Name, k.CreateDate, k.LastUsedDate })
            .ToListAsync(ct);
        return keys.Select(k => new ConnectedApp(k.Id, k.Client!, AppName(k.Client), k.DeviceName ?? k.Name, k.CreateDate, k.LastUsedDate)).ToList();
    }

    /// <summary>Disconnects an app of the person: its key stops working at once. Answers the name of the device, null when it is not theirs.</summary>
    public async Task<string?> DisconnectAsync(long userId, long id, CancellationToken ct = default)
    {
        var key = await db.ApiKeys.FirstOrDefaultAsync(k => k.Id == id && k.UserId == userId && k.Client != null && k.RevokedDate == null, ct);
        if (key is null)
        {
            return null;
        }

        var now = DateTime.UtcNow;
        key.RevokedDate = now;
        key.UpdateDate = now;
        key.UpdateUserId = userId;
        await db.SaveChangesAsync(ct);
        logger.LogInformation("{App} on {Device} was disconnected by user {UserId}", key.Client, key.DeviceName, userId);
        return key.DeviceName ?? key.Name;
    }

    /// <summary>
    /// The address of MatPaper as the browser sees it: the public address in force (<c>MAT_PUBLIC_URL</c>, <c>MATPAPER_PUBLIC_URL</c>, System → Settings, as
    /// for the OAuth redirect), else the address of this request (behind Matcad its scheme comes from <c>X-Forwarded-Proto</c>).
    /// </summary>
    private string PublicBaseUrl()
    {
        if (InstanceSettingsService.PublicUrlOf(config, platform) is { } configured)
        {
            return configured.TrimEnd('/');
        }

        var request = http.HttpContext?.Request;
        return request is null ? string.Empty : $"{request.Scheme}://{request.Host}{request.PathBase}";
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Without control characters, trimmed and cut to <paramref name="max"/> characters.</summary>
    private static string Clean(string? text, int max)
    {
        var value = new string((text ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        return value.Length > max ? value[..max].TrimEnd() : value;
    }
}
