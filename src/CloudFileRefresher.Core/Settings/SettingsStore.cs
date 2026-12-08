using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudFileRefresher.Core.Settings;

/// <summary>Loads and saves <see cref="AppSettings"/> as JSON in the user's own AppData folder.</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public SettingsStore(string? filePath = null) => FilePath = filePath ?? DefaultFilePath;

    /// <summary>%APPDATA%\CloudFileRefresher\settings.json (per Windows user).</summary>
    public static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CloudFileRefresher", "settings.json");

    public string FilePath { get; }

    /// <summary>Returns the saved settings, or defaults if there are none or the file can't be read.</summary>
    public AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions);
                if (loaded is not null) return Upgrade(loaded).Normalize();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Corrupt or unreadable settings: fall back to defaults.
        }

        return new AppSettings().Normalize();
    }

    public void Save(AppSettings settings)
    {
        settings.SettingsVersion = AppSettings.CurrentSettingsVersion;
        string? folder = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

        // Write to a temp file first so a crash can't leave a half-written settings file.
        string temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temp, FilePath, overwrite: true);
    }

    private static AppSettings Upgrade(AppSettings settings)
    {
        // Version 1 searched only ".rvt" by default. Families are now included too, unless the user
        // had already changed the file types themselves.
        if (settings.SettingsVersion < 2 && string.Equals(settings.FileTypes?.Trim(), ".rvt", StringComparison.OrdinalIgnoreCase))
            settings.FileTypes = AppSettings.DefaultFileTypes;

        // Version 2 had one "files at a time" value for both steps. Keep it for downloads; freeing up space is
        // light, so the old default (4) becomes the new free-up default.
        if (settings.SettingsVersion < 3 && settings.LegacyMaxParallel is int old)
        {
            settings.DownloadParallel = old;
            settings.FreeUpParallel = old == 4 ? AppSettings.DefaultFreeUpParallel : old;
        }

        settings.LegacyMaxParallel = null;
        settings.SettingsVersion = AppSettings.CurrentSettingsVersion;
        return settings;
    }
}
