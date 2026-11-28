using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpanWall.Models;

namespace SpanWall.Services;

/// <summary>
/// Manages atomic JSON configuration storage and local app cache directories.
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _sync = new();

    public string AppDataDirectory { get; }
    public string SettingsFilePath { get; }
    public string CacheDirectory { get; }
    public string ThumbnailsDirectory { get; }
    public string SamplesDirectory { get; }

    public SettingsService(string? appDataOverride = null, string? localAppDataOverride = null)
    {
        string roaming = appDataOverride
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpanWall");
        string local = localAppDataOverride
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpanWall");

        AppDataDirectory = roaming;
        SettingsFilePath = Path.Combine(roaming, "settings.json");
        CacheDirectory = Path.Combine(local, "cache");
        ThumbnailsDirectory = Path.Combine(local, "thumbs");
        SamplesDirectory = Path.Combine(local, "samples");

        Directory.CreateDirectory(AppDataDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(ThumbnailsDirectory);
        Directory.CreateDirectory(SamplesDirectory);
    }

    public AppSettings Load()
    {
        lock (_sync)
        {
            if (!File.Exists(SettingsFilePath))
            {
                return new AppSettings();
            }

            try
            {
                string json = File.ReadAllText(SettingsFilePath);
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is null)
                {
                    return new AppSettings();
                }

                // Ensure case-insensitive sets/dicts after JSON deserialization.
                loaded.FavoritePaths = new HashSet<string>(loaded.FavoritePaths, StringComparer.OrdinalIgnoreCase);
                loaded.ExcludedPaths = new HashSet<string>(loaded.ExcludedPaths, StringComparer.OrdinalIgnoreCase);
                loaded.MonitorVerticalOffsetsMm = new Dictionary<string, double>(
                    loaded.MonitorVerticalOffsetsMm, StringComparer.OrdinalIgnoreCase);
                loaded.Zoom = Math.Clamp(loaded.Zoom, 0.5, 2.0);
                loaded.VideoVolume = Math.Clamp(loaded.VideoVolume, 0.0, 1.0);
                loaded.BezelGapMm = Math.Clamp(loaded.BezelGapMm, 0.0, 120.0);
                loaded.GlobalHorizontalOffset = Math.Clamp(loaded.GlobalHorizontalOffset, -0.5, 0.5);
                loaded.GlobalVerticalOffset = Math.Clamp(loaded.GlobalVerticalOffset, -0.5, 0.5);
                loaded.IntervalValue = Math.Max(1, loaded.IntervalValue);
                return loaded;
            }
            catch
            {
                return new AppSettings();
            }
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_sync)
        {
            Directory.CreateDirectory(AppDataDirectory);
            string tempPath = SettingsFilePath + ".tmp";
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, SettingsFilePath, overwrite: true);
        }
    }
}
