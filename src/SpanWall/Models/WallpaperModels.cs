using System.IO;

namespace SpanWall.Models;

public enum LayoutMode
{
    SmartPhysicalSpan,
    PixelExactSpan,
    PerMonitorIndependent,
    MirrorDuplicate,
    AutoSmart
}

public enum FitMode
{
    FillCrop,
    FitBlurBackdrop,
    FitSolidColor
}

public enum SortOrder
{
    SmartShuffle,
    NameAscending,
    DateNewestFirst,
    DateOldestFirst
}

public enum IntervalUnit
{
    Seconds,
    Minutes,
    Hours
}

/// <summary>
/// Represents an image or video discovered in one of the user's wallpaper folders.
/// </summary>
public sealed class WallpaperItem
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".wmv", ".avi"
    };

    public required string FilePath { get; init; }
    public string FileName => Path.GetFileName(FilePath);
    public string FolderPath => Path.GetDirectoryName(FilePath) ?? string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
    public DateTime LastWriteUtc { get; init; }
    public bool IsFavorite { get; set; }
    public bool IsExcluded { get; set; }
    public bool IsVideo => IsVideoPath(FilePath);
    public string AspectLabel => IsVideo
        ? (Width > 0 && Height > 0 ? $"VIDEO · {ComputeAspectLabel(Width, Height)}" : "VIDEO")
        : ComputeAspectLabel(Width, Height);
    public string ResolutionLabel => Width > 0 && Height > 0
        ? $"{Width}×{Height}"
        : (IsVideo ? "GPU Video" : "Image");

    public static bool IsVideoPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return VideoExtensions.Contains(Path.GetExtension(path));
    }

    public static string ComputeAspectLabel(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return "Image";
        }

        double ratio = (double)width / height;
        if (ratio >= 3.2) return "32:9";
        if (ratio >= 2.55) return "28:9";
        if (ratio >= 2.15) return "21:9";
        if (ratio >= 1.70) return "16:9";
        if (ratio >= 1.52) return "16:10";
        if (ratio >= 1.25) return "4:3";
        if (ratio >= 0.92) return "1:1";
        return "Portrait";
    }
}

/// <summary>
/// Persistent application settings serialized to JSON.
/// </summary>
public sealed class AppSettings
{
    public List<string> Folders { get; set; } = new();
    public bool IncludeSubfolders { get; set; } = true;

    public LayoutMode LayoutMode { get; set; } = LayoutMode.PerMonitorIndependent;
    public FitMode FitMode { get; set; } = FitMode.FillCrop;
    public string SolidBackgroundHex { get; set; } = "#0F172A";

    public double BezelGapMm { get; set; } = 0.0;
    public double GlobalVerticalOffset { get; set; } = 0.0;
    public double GlobalHorizontalOffset { get; set; } = 0.0;
    public double Zoom { get; set; } = 1.0;

    public Dictionary<string, double> MonitorVerticalOffsetsMm { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool RotationEnabled { get; set; } = true;
    public int IntervalValue { get; set; } = 15;
    public IntervalUnit IntervalUnit { get; set; } = IntervalUnit.Minutes;
    public SortOrder SortOrder { get; set; } = SortOrder.SmartShuffle;

    public bool FavoritesOnly { get; set; } = false;
    public HashSet<string> FavoritePaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ExcludedPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> LastAppliedPaths { get; set; } = new();
    public bool ChangeOnStartup { get; set; } = false;

    // Video settings
    public bool MuteVideoAudio { get; set; } = true;
    public double VideoVolume { get; set; } = 0.35;

    // Windows Integration
    public bool StartWithWindows { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool PauseWhenFullscreen { get; set; } = true;
    public bool PauseWhenLocked { get; set; } = true;
    public bool PauseOnBattery { get; set; } = false;
    public bool EnableGlobalHotkeys { get; set; } = true;
    public bool ReapplyOnDisplayChange { get; set; } = true;

    public TimeSpan GetRotationInterval()
    {
        int clamped = Math.Max(1, IntervalValue);
        return IntervalUnit switch
        {
            IntervalUnit.Seconds => TimeSpan.FromSeconds(Math.Max(5, clamped)),
            IntervalUnit.Minutes => TimeSpan.FromMinutes(clamped),
            IntervalUnit.Hours => TimeSpan.FromHours(clamped),
            _ => TimeSpan.FromMinutes(15)
        };
    }

    public AppSettings Clone()
    {
        return new AppSettings
        {
            Folders = new List<string>(Folders),
            IncludeSubfolders = IncludeSubfolders,
            LayoutMode = LayoutMode,
            FitMode = FitMode,
            SolidBackgroundHex = SolidBackgroundHex,
            BezelGapMm = BezelGapMm,
            GlobalVerticalOffset = GlobalVerticalOffset,
            GlobalHorizontalOffset = GlobalHorizontalOffset,
            Zoom = Zoom,
            MonitorVerticalOffsetsMm = new Dictionary<string, double>(MonitorVerticalOffsetsMm, StringComparer.OrdinalIgnoreCase),
            RotationEnabled = RotationEnabled,
            IntervalValue = IntervalValue,
            IntervalUnit = IntervalUnit,
            SortOrder = SortOrder,
            FavoritesOnly = FavoritesOnly,
            FavoritePaths = new HashSet<string>(FavoritePaths, StringComparer.OrdinalIgnoreCase),
            ExcludedPaths = new HashSet<string>(ExcludedPaths, StringComparer.OrdinalIgnoreCase),
            LastAppliedPaths = new List<string>(LastAppliedPaths),
            ChangeOnStartup = ChangeOnStartup,
            MuteVideoAudio = MuteVideoAudio,
            VideoVolume = VideoVolume,
            StartWithWindows = StartWithWindows,
            MinimizeToTrayOnClose = MinimizeToTrayOnClose,
            PauseWhenFullscreen = PauseWhenFullscreen,
            PauseWhenLocked = PauseWhenLocked,
            PauseOnBattery = PauseOnBattery,
            EnableGlobalHotkeys = EnableGlobalHotkeys,
            ReapplyOnDisplayChange = ReapplyOnDisplayChange
        };
    }
}
