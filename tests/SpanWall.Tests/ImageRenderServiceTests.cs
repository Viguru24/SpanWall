using System.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SpanWall.Models;
using SpanWall.Services;
using Xunit;

namespace SpanWall.Tests;

public sealed class ImageRenderServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _srcWidePath;
    private readonly string _srcSquarePath;

    public ImageRenderServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "SpanWall_RenderTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        _srcWidePath = Path.Combine(_tempDir, "wide.png");
        _srcSquarePath = Path.Combine(_tempDir, "square.png");

        using (var img = new Image<Rgba32>(3840, 1080, new Rgba32(16, 185, 129, 255)))
        {
            img.SaveAsPng(_srcWidePath);
        }

        using (var img2 = new Image<Rgba32>(1200, 1200, new Rgba32(245, 158, 11, 255)))
        {
            img2.SaveAsPng(_srcSquarePath);
        }
    }

    private static List<MonitorInfo> CreateTestMonitors() =>
    [
        new MonitorInfo
        {
            DevicePath = @"\\?\DISPLAY#M0",
            FriendlyName = "M0",
            Index = 0,
            IsPrimary = true,
            Left = 0,
            Top = 0,
            Width = 2560,
            Height = 1440,
            PhysicalWidthCm = 60,
            PhysicalHeightCm = 34
        },
        new MonitorInfo
        {
            DevicePath = @"\\?\DISPLAY#M1",
            FriendlyName = "M1",
            Index = 1,
            IsPrimary = false,
            Left = 2560,
            Top = 104,
            Width = 1920,
            Height = 1080,
            PhysicalWidthCm = 60,
            PhysicalHeightCm = 34
        }
    ];

    [Theory]
    [InlineData(LayoutMode.SmartPhysicalSpan, FitMode.FillCrop)]
    [InlineData(LayoutMode.SmartPhysicalSpan, FitMode.FitBlurBackdrop)]
    [InlineData(LayoutMode.SmartPhysicalSpan, FitMode.FitSolidColor)]
    [InlineData(LayoutMode.PerMonitorIndependent, FitMode.FillCrop)]
    [InlineData(LayoutMode.MirrorDuplicate, FitMode.FitBlurBackdrop)]
    public async Task RenderWallpapersAsync_ProducesExactNativeMonitorResolutions(LayoutMode layout, FitMode fit)
    {
        var service = new ImageRenderService();
        string outDir = Path.Combine(_tempDir, $"out_{layout}_{fit}");
        List<MonitorInfo> monitors = CreateTestMonitors();

        var request = new RenderRequest(
            monitors,
            [_srcWidePath, _srcSquarePath],
            layout,
            fit,
            "#09090B",
            BezelGapMm: 10,
            GlobalHorizontalOffset: 0,
            GlobalVerticalOffset: 0,
            Zoom: 1.0,
            MonitorVerticalOffsetsMm: null,
            OutputDirectory: outDir);

        IReadOnlyDictionary<string, string> results = await service.RenderWallpapersAsync(request);
        Assert.Equal(2, results.Count);

        ImageInfo leftInfo = Image.Identify(results[monitors[0].DevicePath]);
        ImageInfo rightInfo = Image.Identify(results[monitors[1].DevicePath]);

        Assert.Equal(2560, leftInfo.Width);
        Assert.Equal(1440, leftInfo.Height);
        Assert.Equal(1920, rightInfo.Width);
        Assert.Equal(1080, rightInfo.Height);
    }

    [Fact]
    public async Task RenderWallpapersAsync_UsesUniqueIncrementingFilenamesAndCleansOldRevisions()
    {
        var service = new ImageRenderService();
        string outDir = Path.Combine(_tempDir, "revs");
        List<MonitorInfo> monitors = CreateTestMonitors();

        var req = new RenderRequest(
            monitors,
            [_srcWidePath],
            LayoutMode.SmartPhysicalSpan,
            FitMode.FillCrop,
            "#09090B",
            0, 0, 0, 1.0,
            null,
            outDir);

        IReadOnlyDictionary<string, string> first = await service.RenderWallpapersAsync(req);
        IReadOnlyDictionary<string, string> second = await service.RenderWallpapersAsync(req);

        Assert.NotEqual(first[monitors[0].DevicePath], second[monitors[0].DevicePath]);
        Assert.False(File.Exists(first[monitors[0].DevicePath]));
        Assert.True(File.Exists(second[monitors[0].DevicePath]));
    }

    [Fact]
    public async Task GenerateSamplePanoramasAsync_CreatesThree32By9Wallpapers()
    {
        string sampleDir = Path.Combine(_tempDir, "samples");
        IReadOnlyList<string> paths = await ImageRenderService.GenerateSamplePanoramasAsync(sampleDir);

        Assert.Equal(3, paths.Count);
        foreach (string p in paths)
        {
            Assert.True(File.Exists(p));
            ImageInfo info = Image.Identify(p);
            Assert.Equal(3840, info.Width);
            Assert.Equal(1080, info.Height);
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
