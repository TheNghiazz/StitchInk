using System.Text.Json;

namespace InkFlow.Storage.Settings;

public sealed record AppSettings(
    bool AutoSaveEnabled = true,
    int AutoSaveIntervalSeconds = 10,
    bool IsDarkMode = false);

public sealed class AppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public string SettingsPath { get; }

    public AppSettingsStore(string settingsPath)
    {
        SettingsPath = settingsPath;
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return new AppSettings();

            var json = File.ReadAllText(SettingsPath);
            var parsed = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (parsed is null)
                return new AppSettings();

            int clampedInterval = Math.Clamp(parsed.AutoSaveIntervalSeconds, 5, 300);
            return parsed with { AutoSaveIntervalSeconds = clampedInterval };
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        var dir = Path.GetDirectoryName(SettingsPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmp = SettingsPath + ".tmp";
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(tmp, json);
        File.Move(tmp, SettingsPath, overwrite: true);
    }
}
