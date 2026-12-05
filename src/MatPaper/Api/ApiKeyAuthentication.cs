using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MatPaper.Data;
using MatPaper.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MatPaper.Api;

/// <summary>
/// The personal keys of the API and the MCP server: <c>Authorization: Bearer mp_…</c>. A key acts as its user (the same claims as a
/// sign-in, so <see cref="CurrentUser"/> and <see cref="DocumentAccess"/> work unchanged), plus whether it may write. Only the SHA-256 of a
/// key is stored; the key is found by its first characters and then compared in constant time. A key of a deactivated user, or a revoked
/// one, does not work. Answers are JSON, also the refusals (the status code pages would otherwise turn them into HTML).
/// </summary>
public sealed class ApiKeyAuthentication : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "MatPaperApiKey";
    public const string Policy = "ApiKey";

    /// <summary>The start of every key: it tells a MatPaper key apart from other secrets (and from the platform's MAT_API_KEY).</summary>
    public const string KeyStart = "mp_";

    /// <summary>The claim that says the key may write ("true").</summary>
    public const string WriteClaim = "matpaper:api_write";

    /// <summary>The claim with the id of the key.</summary>
    public const string KeyIdClaim = "matpaper:api_key";

    /// <summary>The claim with the name of the key ("MatBill").</summary>
    public const string KeyNameClaim = "matpaper:api_key_name";

    private const int PrefixLength = 11; // "mp_" and 8 characters

    private readonly AppDbContext _db;

    public ApiKeyAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, AppDbContext db)
        : base(options, logger, encoder)
    {
        _db = db;
    }

    /// <summary>A new key: <c>mp_</c> and 43 characters (256 random bits, base64url), its prefix and its hash.</summary>
    public static (string Key, string Prefix, string Hash) NewKey()
    {
        var key = KeyStart + Base64Url(RandomNumberGenerator.GetBytes(32));
        return (key, key[..PrefixLength], Hash(key));
    }

    public static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>Whether the person behind the request came with a key that may write (false for a sign-in in the browser).</summary>
    public static bool CanWrite(CurrentUser user) => user.Claim(WriteClaim) == "true";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var key = header[7..].Trim();
        if (!key.StartsWith(KeyStart, StringComparison.Ordinal) || key.Length < PrefixLength + 8)
        {
            return AuthenticateResult.Fail("Not a MatPaper key.");
        }

        var prefix = key[..PrefixLength];
        var found = await _db.ApiKeys
            .Include(k => k.User).ThenInclude(u => u!.Role)
            .FirstOrDefaultAsync(k => k.KeyPrefix == prefix, Context.RequestAborted);

        if (found is null
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(found.KeyHash), Encoding.ASCII.GetBytes(Hash(key)))
            || found.RevokedDate is not null
            || found.User is not { IsActive: true } user)
        {
            return AuthenticateResult.Fail("The key is unknown, revoked or belongs to a deactivated user.");
        }

        // when it was last used, at most once a minute (a busy consumer would otherwise write on every call)
        var now = DateTime.UtcNow;
        if (found.LastUsedDate is null || found.LastUsedDate < now.AddMinutes(-1))
        {
            found.LastUsedDate = now;
            await _db.SaveChangesAsync(Context.RequestAborted);
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new(ClaimTypes.Name, user.Username),
            new(ClaimTypes.Role, user.Role?.Name ?? "User"),
            new(AppClaims.DisplayName, user.DisplayName),
            new(KeyIdClaim, found.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new(KeyNameClaim, found.Name),
            new(WriteClaim, found.CanWrite ? "true" : "false"),
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        await WriteErrorAsync("A personal key is required: Authorization: Bearer mp_… (made under Account → API).");
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        await WriteErrorAsync("This key may not do that.");
    }

    private Task WriteErrorAsync(string message)
        => Response.WriteAsJsonAsync(new { errors = new Dictionary<string, string> { [string.Empty] = message } }, JsonSerializerOptions.Web);

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
