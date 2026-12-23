using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace MatPaper.Services.Ai;

public enum AiKeyState
{
    None,
    Saved,

    /// <summary>There is a file, but the key ring that protected it is gone: the key has to be entered again.</summary>
    Unreadable,
}

/// <summary>
/// The key of MatAi that an administrator entered: one encrypted file, <c>{data}/secrets/ai.key</c>. Not in app.json and not in the database on purpose: both
/// go into the backups, and those may leave the house unencrypted. The address is kept with the key, so it is only ever handed out for the address it was
/// entered for, also when app.json says another one meanwhile.
/// </summary>
public sealed class AiKeyStore(IDataProtectionProvider protection, string dataDirectory)
{
    private readonly IDataProtector _protector = protection.CreateProtector("MatPaper.Ai.v1");
    private readonly string _path = Path.Combine(dataDirectory, "secrets", "ai.key");
    private readonly Lock _lock = new();

    private sealed record Entry(string Url, string Key);

    /// <summary>The key entered for <paramref name="url"/>, or null.</summary>
    public string? KeyFor(string? url) => Read(out _) is { } entry && url is not null && string.Equals(entry.Url, url, StringComparison.Ordinal) ? entry.Key : null;

    public AiKeyState State
    {
        get
        {
            Read(out var state);
            return state;
        }
    }

    public void Save(string url, string key)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, _protector.Protect(JsonSerializer.Serialize(new Entry(url, key))));
            File.Move(temp, _path, overwrite: true);
        }
    }

    public void Delete()
    {
        lock (_lock)
        {
            if (File.Exists(_path))
            {
                File.Delete(_path);
            }
        }
    }

    private Entry? Read(out AiKeyState state)
    {
        lock (_lock)
        {
            state = AiKeyState.None;
            if (!File.Exists(_path))
            {
                return null;
            }

            try
            {
                var entry = JsonSerializer.Deserialize<Entry>(_protector.Unprotect(File.ReadAllText(_path)));
                state = entry is null ? AiKeyState.Unreadable : AiKeyState.Saved;
                return entry;
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
            {
                state = AiKeyState.Unreadable;
                return null;
            }
        }
    }
}
