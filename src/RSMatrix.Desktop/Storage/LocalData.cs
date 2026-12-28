using System.Text.Json;
using System.Text.Json.Serialization;

namespace RSMatrix.Desktop.Storage;

/// <summary>
/// Files the app keeps between runs: login form defaults, RSMatrix's store with the sessions and encryption keys, and
/// avatar thumbnails.
/// </summary>
public sealed class LocalData
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _settingsPath;
    private readonly bool _verbose;
    private AppSettings? _settings;

    public LocalData(string directory, bool verbose = false)
    {
        Directory = directory;
        _verbose = verbose;
        _settingsPath = Path.Combine(directory, "settings.json");
    }

    public string Directory { get; }

    public string LogDirectory => Path.Combine(Directory, "logs");

    public bool IsDebugLoggingEnabled => _verbose || DebugLoggingStartsRemaining != null;

    internal int? DebugLoggingStartsRemaining { get; private set; }

    public event Action<bool>? DebugLoggingChanged;

    public void EnableDebugLogging()
    {
        var settings = LoadSettings();
        settings.DebugLoggingStartsRemaining = AppSettings.DebugLoggingExtraStarts;
        SaveSettings(settings);
    }

    public static string DefaultDirectory
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "rsmatrix");

    /// <summary>
    /// App startup and the main window share one copy so each run counts only once towards debug logging expiry.
    /// A file that can't be read gives defaults, and values this version can't use are replaced one by one.
    /// </summary>
    public AppSettings LoadSettings()
    {
        if (_settings != null)
            return _settings;

        AppSettings? settings = null;
        try
        {
            if (File.Exists(_settingsPath))
                settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsPath), JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
        }
        settings ??= new();
        settings.Accounts = settings.Accounts?.Where(account => Models.UserId.TryParse(account?.UserId, out _))
            .DistinctBy(account => account.UserId).ToList();
        settings.UserColors ??= [];
        settings.Appearance = settings.Appearance?.Normalized() ?? new();
        settings.Presence = settings.Presence?.Normalized() ?? new();
        settings.Filters = settings.Filters?.Normalized() ?? new();
        if (settings.RoomListWidth is not (> 0 and < 10000))
            settings.RoomListWidth = null;
        _settings = settings;
        if (settings.DebugLoggingStartsRemaining is > 0 and <= AppSettings.DebugLoggingExtraStarts + 1)
        {
            settings.DebugLoggingStartsRemaining--;
            try { SaveSettings(settings); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // If the countdown can't be saved, don't leave debug logging on indefinitely.
                settings.DebugLogging = false;
            }
        }
        else
            settings.DebugLoggingStartsRemaining = null;
        return settings;
    }

    /// <summary>On the first start with older settings, resume only the last user if their session still exists.</summary>
    internal IReadOnlyList<AccountSettings> LoadOrMigrateAccounts(AppSettings settings)
    {
        if (settings.Accounts != null)
            return settings.Accounts;

        var session = string.IsNullOrWhiteSpace(settings.LastUserId) ? null
            : MatrixClient.GetStoredSession(StoreDirectory, settings.LastUserId);
        settings.Accounts = [];
        if (session != null)
        {
            settings.Accounts.Add(new AccountSettings(session.UserId.Full)
            {
                Homeserver = settings.LastHomeserver,
                LastRoomId = settings.LastRoomId,
                PresenceMode = settings.Presence.Mode,
            });
            settings.LastHomeserver = null;
        }
        settings.LastRoomId = null;
        settings.Presence = settings.Presence with { Mode = PresenceMode.Online };
        if (settings.LastUserId != null)
            SaveSettings(settings);
        return settings.Accounts;
    }

    public void SaveSettings(AppSettings settings)
    {
        // Written next to the file and moved over it, so a crash leaves either the old or the new settings.
        var temporaryPath = $"{_settingsPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(temporaryPath, _settingsPath, overwrite: true);
        }
        catch
        {
            settings.DebugLoggingStartsRemaining = DebugLoggingStartsRemaining;
            try { File.Delete(temporaryPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
        _settings = settings;
        var wasEnabled = IsDebugLoggingEnabled;
        DebugLoggingStartsRemaining = settings.DebugLoggingStartsRemaining;
        if (wasEnabled != IsDebugLoggingEnabled)
            DebugLoggingChanged?.Invoke(IsDebugLoggingEnabled);
    }

    /// <summary>RSMatrix's store directory, with one session per account.</summary>
    public string StoreDirectory => Path.Combine(Directory, "store");

    /// <summary>Avatar thumbnails, see <see cref="AvatarCache"/>.</summary>
    public string AvatarCacheDirectory => Path.Combine(Directory, "avatars");
}

public sealed record AccountSettings(string UserId)
{
    public bool StayDisconnected { get; set; }
    public string? Homeserver { get; set; }
    public string? LastRoomId { get; set; }
    public PresenceMode PresenceMode { get; set; }
    public bool ShowSpacesAtTopLevel { get; set; }
    public bool IsCollapsed { get; set; }
    public IReadOnlyDictionary<string, bool>? CollapsedGroups { get; set; }
}

public sealed class AppSettings
{
    /// <summary>In sidebar order. Null means the single-account settings still need migration.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AccountSettings>? Accounts { get; set; }

    /// <summary>Selected account, or a sign-in hint when the list is empty.</summary>
    public string? LastUserId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastHomeserver { get; set; }

    /// <summary>Read from older single-account settings.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastRoomId { get; set; }

    public AppearanceSettings Appearance { get; set; } = new();

    [JsonConverter(typeof(UserColorsConverter))]
    public Dictionary<string, string> UserColors { get; set; } = [];

    public PresenceSettings Presence { get; set; } = new();

    public MessageFilterSettings Filters { get; set; } = new();

    /// <summary>Plays a sound for messages that notify.</summary>
    public bool PlaySound { get; set; } = true;

    /// <summary>Opens rooms at the "New" line instead of the newest message, when it's close enough.</summary>
    public bool OpenRoomsAtFirstUnread { get; set; }

    internal const int DebugLoggingExtraStarts = 2;

    // Older files stored a permanent switch. Count this launch as the first of three.
    [JsonInclude, JsonPropertyName("DebugLogging")]
    internal bool LegacyDebugLogging
    {
        init { if (value) DebugLoggingStartsRemaining = DebugLoggingExtraStarts + 1; }
    }

    /// <summary>Null when off. Zero keeps debug logging on for the rest of this run.</summary>
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal int? DebugLoggingStartsRemaining { get; set; }

    [JsonIgnore]
    public bool DebugLogging
    {
        get => DebugLoggingStartsRemaining != null;
        set => DebugLoggingStartsRemaining = value ? DebugLoggingStartsRemaining ?? DebugLoggingExtraStarts : null;
    }

    public bool IsMemberListOpen { get; set; }

    /// <summary>The room list's width the user picked by dragging its edge. Null uses the default.</summary>
    public double? RoomListWidth { get; set; }
}
