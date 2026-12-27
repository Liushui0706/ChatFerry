using System.Text.Json;
using ChatFerry.Core.Serialization;

namespace ChatFerry.Core.Settings;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as JSON.
/// </summary>
/// <remarks>
/// The data directory is <c>%CHATFERRY_DATA_DIR%</c> when that variable is set (useful for
/// portable installs and for tests), otherwise <c>%APPDATA%\ChatFerry</c>.
/// </remarks>
public sealed class SettingsStore
{
    /// <summary>Indented, camelCase, enum-by-name, with readable Chinese text.</summary>
    private static readonly JsonSerializerOptions JsonOptions = JsonDefaults.Pretty;

    public SettingsStore(string? dataDirectory = null)
    {
        DataDirectory = dataDirectory ?? ResolveDefaultDirectory();
        SettingsPath = Path.Combine(DataDirectory, "settings.json");
    }

    public string DataDirectory { get; }

    public string SettingsPath { get; }

    /// <summary>
    /// <c>%CHATFERRY_DATA_DIR%</c> if set, else <c>%APPDATA%\ChatFerry</c>, else the directory
    /// next to the executable as a last resort for locked-down profiles.
    /// </summary>
    public static string ResolveDefaultDirectory()
    {
        var overrideDir = Environment.GetEnvironmentVariable("CHATFERRY_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            return overrideDir!;
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            return Path.Combine(appData, "ChatFerry");
        }

        return Path.Combine(AppContext.BaseDirectory, "data");
    }

    /// <summary>
    /// Reads the settings file. Missing, unreadable or corrupt files yield defaults — the app must
    /// still start with a broken config rather than refusing to run.
    /// </summary>
    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                return new AppSettings();
            }

            var json = File.ReadAllText(SettingsPath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new AppSettings();
            }

            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            settings.Normalize();
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LastError = ex.Message;
            return new AppSettings();
        }
    }

    /// <summary>Saves atomically so a crash mid-write cannot leave a truncated settings file.</summary>
    public bool Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            settings.Normalize();
            Directory.CreateDirectory(DataDirectory);

            var json = JsonSerializer.Serialize(settings, JsonOptions);
            var tempPath = SettingsPath + ".tmp";
            File.WriteAllText(tempPath, json);

            // File.Move with overwrite is atomic enough for a single small config file.
            File.Move(tempPath, SettingsPath, overwrite: true);
            LastError = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LastError = ex.Message;
            return false;
        }
    }

    /// <summary>The message from the most recent failed load or save, empty when it succeeded.</summary>
    public string LastError { get; private set; } = "";
}
