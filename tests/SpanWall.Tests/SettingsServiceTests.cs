using System.IO;
using SpanWall.Models;
using SpanWall.Services;
using Xunit;

namespace SpanWall.Tests;

public sealed class SettingsServiceTests : IDisposable
{
    private readonly string _tempDir;

    public SettingsServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "SpanWall_SettingsTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsAllSettingsAccurately()
    {
        var service = new SettingsService(_tempDir, Path.Combine(_tempDir, "local"));

        var input = new AppSettings
        {
            Folders = [@"C:\Photos\Wallpapers", @"D:\Panoramas"],
            IncludeSubfolders = false,
            LayoutMode = LayoutMode.PixelExactSpan,
            FitMode = FitMode.FitBlurBackdrop,
            SolidBackgroundHex = "#121215",
            BezelGapMm = 24,
            GlobalHorizontalOffset = -0.15,
            GlobalVerticalOffset = 0.2,
            Zoom = 1.35,
            MonitorVerticalOffsetsMm = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                [@"\\?\DISPLAY#AOCB405"] = -8.0
            },
            RotationEnabled = false,
            IntervalValue = 45,
            IntervalUnit = IntervalUnit.Seconds,
            SortOrder = SortOrder.DateNewestFirst,
            FavoritesOnly = true,
            FavoritePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Photos\Wallpapers\a.png" },
            ExcludedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Photos\Wallpapers\b.png" },
            LastAppliedPaths = [@"C:\Photos\Wallpapers\a.png"],
            ChangeOnStartup = true,
            StartWithWindows = true,
            MinimizeToTrayOnClose = false,
            PauseWhenFullscreen = false,
            PauseWhenLocked = true,
            PauseOnBattery = true,
            EnableGlobalHotkeys = false,
            ReapplyOnDisplayChange = false
        };

        service.Save(input);
        AppSettings loaded = service.Load();

        Assert.Equal(input.Folders, loaded.Folders);
        Assert.False(loaded.IncludeSubfolders);
        Assert.Equal(LayoutMode.PixelExactSpan, loaded.LayoutMode);
        Assert.Equal(FitMode.FitBlurBackdrop, loaded.FitMode);
        Assert.Equal(24, loaded.BezelGapMm);
        Assert.Equal(-0.15, loaded.GlobalHorizontalOffset, 3);
        Assert.Equal(0.2, loaded.GlobalVerticalOffset, 3);
        Assert.Equal(1.35, loaded.Zoom, 3);
        Assert.Equal(-8.0, loaded.MonitorVerticalOffsetsMm[@"\\?\DISPLAY#AOCB405"]);
        Assert.False(loaded.RotationEnabled);
        Assert.Equal(45, loaded.IntervalValue);
        Assert.Equal(IntervalUnit.Seconds, loaded.IntervalUnit);
        Assert.Equal(SortOrder.DateNewestFirst, loaded.SortOrder);
        Assert.True(loaded.FavoritesOnly);
        Assert.Contains(@"c:\photos\wallpapers\a.png", loaded.FavoritePaths);
        Assert.Contains(@"C:\PHOTOS\WALLPAPERS\b.png", loaded.ExcludedPaths);
        Assert.True(loaded.ChangeOnStartup);
        Assert.True(loaded.StartWithWindows);
        Assert.False(loaded.MinimizeToTrayOnClose);
        Assert.False(loaded.PauseWhenFullscreen);
        Assert.True(loaded.PauseOnBattery);
        Assert.False(loaded.EnableGlobalHotkeys);
        Assert.False(loaded.ReapplyOnDisplayChange);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
