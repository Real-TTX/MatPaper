using System.Text.Json;
using System.Text.Json.Serialization;
using MatPaper.Services.Barcodes;

namespace MatPaper.Configuration;

public class DatabaseConfig
{
    public string Host { get; set; } = "db";
    public int Port { get; set; } = 5432;
    public string Database { get; set; } = "matpaper";
    public string Username { get; set; } = "postgres";
    public string Password { get; set; } = "matpaper";

    [JsonIgnore]
    public string ConnectionString =>
        $"Host={Host};Port={Port};Database={Database};Username={Username};Password={Password}";
}

public class StorageConfig
{
    /// <summary>
    /// Folder holding documents that wait in the review inbox (not filed yet). Must be a
    /// local path inside the container (a mounted NAS share is fine). Null = "{data}/inbox".
    /// The environment variable MATPAPER_INBOX overrides this value.
    /// </summary>
    public string? InboxPath { get; set; }
}

/// <summary>Mails of MatPaper (documents to the tax advisor): where they go by default, the sender name and the address replies go to. How they are sent is PaperMailService.</summary>
public class MailConfig
{
    /// <summary>The address of the tax advisor: the default recipient of "Per Mail senden".</summary>
    public string? TaxAdvisorEmail { get; set; }

    /// <summary>The name in From (null: "MatPaper").</summary>
    public string? SenderName { get; set; }

    /// <summary>Where replies go (null: the address of the person who sends).</summary>
    public string? ReplyTo { get; set; }
}

/// <summary>
/// MatAi, or another OpenAI-compatible server, that is asked what the recognition left open (System › App connections). Off until somebody switches it on, also
/// when the variables MATAI_* name one. The key is not in here: app.json is part of the backups (see AiKeyStore).
/// </summary>
public class AiConfig
{
    public const string DefaultModel = "default";

    public bool Enabled { get; set; }

    /// <summary>The address entered by hand, with <c>/v1</c> and without a slash at the end. MATAI_URL comes before it.</summary>
    public string? Url { get; set; }

    /// <summary>The model entered by hand (null: "default", the one an administrator of MatAi chose).</summary>
    public string? Model { get; set; }

    /// <summary>How long one answer may take, 10 to 300 seconds.</summary>
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>How much of the text of one document is sent at most, 2000 to 40000 characters.</summary>
    public int MaxCharacters { get; set; } = 12_000;

    /// <summary>How many documents are asked about on one day at most (0: no limit).</summary>
    public int DailyDocuments { get; set; } = 200;

    [JsonIgnore]
    public TimeSpan Timeout => TimeSpan.FromSeconds(Math.Clamp(TimeoutSeconds, 10, 300));

    [JsonIgnore]
    public int TextLimit => Math.Clamp(MaxCharacters, 2_000, 40_000);
}

public class DisplayConfig
{
    /// <summary>
    /// IANA time zone used for every date/time shown in the UI and for evaluating task
    /// schedules ("daily at 08:00" means 08:00 in this zone). Falls back to UTC when the
    /// system does not know the id. The environment variable MATPAPER_TZ overrides it.
    /// </summary>
    public string TimeZone { get; set; } = "Europe/Berlin";

    /// <summary>
    /// UI language used when the visitor has not picked one: "de-DE" or "en-US".
    /// Untranslated strings always fall back to their English original.
    /// </summary>
    public string Culture { get; set; } = "de-DE";

    /// <summary>Default theme mode for users who have not chosen one (and the sign-in page): system, light or dark.</summary>
    public string ThemeMode { get; set; } = "system";

    /// <summary>Default colour scheme: standard, paper, contrast or oled.</summary>
    public string ThemeScheme { get; set; } = "standard";

    /// <summary>Default accent colour: green, blue, violet, teal, amber, rose or graphite.</summary>
    public string ThemeAccent { get; set; } = "green";
}

public class OAuthConfig
{
    /// <summary>
    /// The public base URL under which this instance is reachable, e.g.
    /// "https://papers.example.com". The OAuth redirect URI is this plus
    /// "/System/Connections/OAuthCallback" and must be registered verbatim with Google
    /// and Microsoft. Behind a reverse proxy the app cannot discover it reliably, so it
    /// is configured here. The environment variables MAT_PUBLIC_URL (set by a broker such as
    /// Mattiverse) and MATPAPER_PUBLIC_URL override it (InstanceSettingsService.PublicUrlOf).
    /// </summary>
    public string? PublicBaseUrl { get; set; }
}

/// <summary>A number range of the paper originals as app.json keeps it: <see cref="ArchiveNumberRange"/> and how far its labels were printed.</summary>
public class ArchiveNumberRangeConfig
{
    /// <summary>The letters in front of the number on a label. They are what a document remembers of its range.</summary>
    public string Prefix { get; set; } = ArchiveNumberRange.DefaultPrefix;

    /// <summary>What the range is for (Invoices); may be empty.</summary>
    public string Name { get; set; } = string.Empty;

    public int Digits { get; set; } = ArchiveNumberRange.DefaultDigits;

    /// <summary>
    /// The highest number that was printed on labels. The next sheet starts behind it, even when the
    /// labels are not on a document yet (they sit on paper, waiting to be scanned).
    /// </summary>
    public long LastPrinted { get; set; }

    public ArchiveNumberRange ToRange() => new(
        string.IsNullOrWhiteSpace(Prefix) ? ArchiveNumberRange.DefaultPrefix : Prefix.Trim(),
        (Name ?? string.Empty).Trim(),
        Math.Clamp(Digits, 1, ArchiveNumberRange.MaxDigits));
}

/// <summary>
/// Archive numbers and barcodes: what a sticker says, and whether incoming scans are searched for codes.
/// See <see cref="BarcodeOptions"/> for what the values mean.
/// </summary>
public class BarcodeConfig
{
    /// <summary>
    /// The archive number feature as a whole: the number on a document, labels and separator sheets, reading codes on
    /// everything that is added, scanning a label with the camera. Off until someone turns it on (System, Archive
    /// numbers); while it is off nothing of it shows in the app and no file is searched for codes.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>The number ranges of the paper originals; the first one is the default.</summary>
    public List<ArchiveNumberRangeConfig> Ranges { get; set; } = [new()];

    public bool SplitAtSeparators { get; set; } = true;
    public string SeparatorText { get; set; } = "PATCHT";
    public bool HighResolution { get; set; }

    // The one range an app.json had before there were several (until December 2026): read once, see TakeOverSingleRange, and never written again.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AsnPrefix { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AsnDigits { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? LastPrintedAsn { get; set; }

    /// <summary>An app.json of an older MatPaper: its letters, digits and last printed number become the first (and only) range.</summary>
    public void TakeOverSingleRange()
    {
        if (AsnPrefix is null && AsnDigits is null && LastPrintedAsn is null)
        {
            return;
        }

        Ranges =
        [
            new ArchiveNumberRangeConfig
            {
                Prefix = string.IsNullOrWhiteSpace(AsnPrefix) ? ArchiveNumberRange.DefaultPrefix : AsnPrefix.Trim(),
                Digits = AsnDigits ?? ArchiveNumberRange.DefaultDigits,
                LastPrinted = LastPrintedAsn ?? 0
            }
        ];
        (AsnPrefix, AsnDigits, LastPrintedAsn) = (null, null, null);
    }

    public BarcodeOptions ToOptions() => new()
    {
        Enabled = Enabled,
        Ranges = Ranges is { Count: > 0 } ranges ? ranges.Select(r => r.ToRange()).ToList() : [new ArchiveNumberRange(ArchiveNumberRange.DefaultPrefix)],
        SplitAtSeparators = SplitAtSeparators,
        SeparatorText = string.IsNullOrWhiteSpace(SeparatorText) ? "PATCHT" : SeparatorText.Trim(),
        HighResolution = HighResolution
    };
}

public class AppConfig
{
    public DatabaseConfig Database { get; set; } = new();
    public StorageConfig Storage { get; set; } = new();
    public DisplayConfig Display { get; set; } = new();
    public OAuthConfig OAuth { get; set; } = new();
    public BarcodeConfig Barcodes { get; set; } = new();
    public MailConfig Mail { get; set; } = new();
    public AiConfig Ai { get; set => field = value ?? new(); } = new();

    /// <summary>True while the archive number feature is switched on.</summary>
    [JsonIgnore]
    public bool ArchiveNumbersEnabled => Barcodes?.Enabled ?? false;

    /// <summary>The barcode settings as the engine takes them (the defaults when app.json has none).</summary>
    public BarcodeOptions ResolveBarcodeOptions() => (Barcodes ?? new BarcodeConfig()).ToOptions();

    /// <summary>
    /// Public base URL of MatPaper's own settings: env MATPAPER_PUBLIC_URL → config → null. MAT_PUBLIC_URL of the platform comes before both
    /// (the address in force is InstanceSettingsService.PublicUrlOf).
    /// </summary>
    public string? ResolvePublicBaseUrl()
    {
        var fromEnv = Environment.GetEnvironmentVariable("MATPAPER_PUBLIC_URL");
        var value = !string.IsNullOrWhiteSpace(fromEnv) ? fromEnv : OAuth?.PublicBaseUrl;
        return string.IsNullOrWhiteSpace(value) ? null : value.TrimEnd('/');
    }

    /// <summary>Effective inbox staging folder: env MATPAPER_INBOX → config → {dataDir}/inbox.</summary>
    public string ResolveInboxPath(string dataDir)
    {
        var fromEnv = Environment.GetEnvironmentVariable("MATPAPER_INBOX");
        var path = !string.IsNullOrWhiteSpace(fromEnv) ? fromEnv
            : !string.IsNullOrWhiteSpace(Storage?.InboxPath) ? Storage!.InboxPath!
            : Path.Combine(dataDir, "inbox");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
}

public static class AppConfigLoader
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private static readonly object SaveLock = new();

    /// <summary>Full path of the config file inside <paramref name="dataDir"/>.</summary>
    public static string ConfigPath(string dataDir) => Path.Combine(dataDir, "config", "app.json");

    /// <summary>
    /// Writes <paramref name="config"/> to app.json in the same format <see cref="Load"/> produces.
    /// The file is replaced atomically (temp file + move), so a crash never leaves a half-written
    /// config. Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when the
    /// config folder is not writable (e.g. a read-only mount).
    /// </summary>
    public static void Save(string dataDir, AppConfig config)
    {
        var configPath = ConfigPath(dataDir);
        var json = JsonSerializer.Serialize(config, SerializerOptions);

        lock (SaveLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            var temp = configPath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, configPath, overwrite: true);
        }
    }

    /// <summary>A detached deep copy, so changes can be validated and saved before the live config is touched.</summary>
    public static AppConfig Clone(AppConfig config)
        => JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(config, SerializerOptions)) ?? new AppConfig();

    public static AppConfig Load(string dataDir)
    {
        var configDir = Path.Combine(dataDir, "config");
        Directory.CreateDirectory(configDir);

        var configPath = ConfigPath(dataDir);

        if (!File.Exists(configPath))
        {
            var defaults = new AppConfig();
            var json = JsonSerializer.Serialize(defaults, SerializerOptions);
            File.WriteAllText(configPath, json);
            return defaults;
        }

        var existing = File.ReadAllText(configPath);
        var config = JsonSerializer.Deserialize<AppConfig>(existing) ?? new AppConfig();
        config.Barcodes?.TakeOverSingleRange();

        // Write the file back so sections added by a newer version show up with their
        // defaults and can be edited instead of staying invisible.
        var normalized = JsonSerializer.Serialize(config, SerializerOptions);
        if (!string.Equals(normalized, existing.Trim(), StringComparison.Ordinal))
        {
            try
            {
                File.WriteAllText(configPath, normalized);
            }
            catch (IOException)
            {
                // read-only config mount: keep running with the values we loaded
            }
        }

        return config;
    }
}
