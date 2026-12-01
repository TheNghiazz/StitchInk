using System.Text.Json;
using System.Text.Json.Serialization;

namespace InkFlow.Storage.Settings;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SaveLocationKind
{
    LocalAppFolder = 0,
    DocumentsFolder = 1,
    CustomFolder = 2
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WritingAreaMode
{
    Full = 0,
    Bottom = 1,
    BottomWithPalmGuard = 2,
    TopWithPalmGuard = 3
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CanvasInputMode
{
    DigitizerPen = 0,
    PenAndTouch = 1,
    PenOnly = 2,
    TouchPassiveStylus = 3
}

public sealed record AppSettings(
    bool AutoSaveEnabled = true,
    int AutoSaveIntervalSeconds = 10,
    bool IsDarkMode = false,
    string PageSizeStandard = "A4",
    SaveLocationKind SaveLocation = SaveLocationKind.LocalAppFolder,
    string? CustomSaveFolder = null,
    bool DefaultQuality = false,
    bool TitleBoxEnabled = true,
    bool PdfImportHighQuality = true,
    bool BackToPenAfterErase = true,
    bool DoubleTapZoomEnabled = true,
    WritingAreaMode WritingArea = WritingAreaMode.Full,
    bool AutoScrollLeftToRight = false,
    CanvasInputMode InputMode = CanvasInputMode.DigitizerPen);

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
