using SpanWall.Models;
using SpanWall.Services;
using Xunit;

namespace SpanWall.Tests;

public sealed class SpanGeometryEngineTests
{
    private static List<MonitorInfo> CreateDualMismatchedMonitors() =>
    [
        new MonitorInfo
        {
            DevicePath = @"\\?\DISPLAY#LEN68C7#1",
            FriendlyName = "LEN68C7",
            Index = 0,
            IsPrimary = true,
            Left = 0,
            Top = 0,
            Width = 2560,
            Height = 1440,
            PhysicalWidthCm = 60,
            PhysicalHeightCm = 34,
            HasRealPhysicalSize = true
        },
        new MonitorInfo
        {
            DevicePath = @"\\?\DISPLAY#AOCB405#2",
            FriendlyName = "AOCB405",
            Index = 1,
            IsPrimary = false,
            Left = 2560,
            Top = 104,
            Width = 1920,
            Height = 1080,
            PhysicalWidthCm = 60,
            PhysicalHeightCm = 34,
            HasRealPhysicalSize = true
        }
    ];

    [Fact]
    public void SmartPhysicalSpan_EqualPhysicalMonitors_SplitsHorizonEvenlyWithZeroJump()
    {
        List<MonitorInfo> monitors = CreateDualMismatchedMonitors();
        VirtualLayout layout = SpanGeometryEngine.ComputeVirtualLayout(monitors, LayoutMode.SmartPhysicalSpan);

        Assert.Equal(2, layout.Monitors.Count);
        RectF left = layout.Monitors[0].CanvasRect;
        RectF right = layout.Monitors[1].CanvasRect;

        Assert.Equal(0, left.Y, 3);
        Assert.Equal(0, right.Y, 3);
        Assert.Equal(left.Height, right.Height, 3);
        Assert.Equal(60, left.Width, 3);
        Assert.Equal(60, right.X, 3);
        Assert.Equal(120, layout.TotalCanvas.Width, 3);

        RectF leftCrop = SpanGeometryEngine.ComputeCoverSourceRect(3840, 1080, layout.TotalCanvas, left);
        RectF rightCrop = SpanGeometryEngine.ComputeCoverSourceRect(3840, 1080, layout.TotalCanvas, right);

        // Identical Y and Height across 1440p and 1080p screens -> zero horizon jump
        Assert.Equal(leftCrop.Y, rightCrop.Y, 3);
        Assert.Equal(leftCrop.Height, rightCrop.Height, 3);
        Assert.Equal(leftCrop.Width, rightCrop.Width, 3);
        // Right slice starts precisely where left slice ends
        Assert.Equal(leftCrop.Right, rightCrop.X, 3);
        Assert.Equal(1920.0, rightCrop.X, 2);
    }

    [Fact]
    public void SmartPhysicalSpan_WithBezelGap_SkipsCenterStripProportionally()
    {
        List<MonitorInfo> monitors = CreateDualMismatchedMonitors();
        VirtualLayout layout = SpanGeometryEngine.ComputeVirtualLayout(
            monitors,
            LayoutMode.SmartPhysicalSpan,
            bezelGapMm: 20.0);

        Assert.Equal(122.0, layout.TotalCanvas.Width, 3);
        RectF left = layout.Monitors[0].CanvasRect;
        RectF right = layout.Monitors[1].CanvasRect;
        Assert.Equal(62.0, right.X, 3);

        RectF leftCrop = SpanGeometryEngine.ComputeCoverSourceRect(3840, 1080, layout.TotalCanvas, left);
        RectF rightCrop = SpanGeometryEngine.ComputeCoverSourceRect(3840, 1080, layout.TotalCanvas, right);

        Assert.True(rightCrop.X > leftCrop.Right + 40.0);
    }

    [Fact]
    public void PixelExactSpan_RespectsMonitorPixelTopOffset()
    {
        List<MonitorInfo> monitors = CreateDualMismatchedMonitors();
        VirtualLayout layout = SpanGeometryEngine.ComputeVirtualLayout(monitors, LayoutMode.PixelExactSpan);

        RectF left = layout.Monitors[0].CanvasRect;
        RectF right = layout.Monitors[1].CanvasRect;

        Assert.Equal(0, left.X, 3);
        Assert.Equal(0, left.Y, 3);
        Assert.Equal(2560, right.X, 3);
        Assert.Equal(104, right.Y, 3);
        Assert.Equal(4480, layout.TotalCanvas.Width, 3);
        Assert.Equal(1440, layout.TotalCanvas.Height, 3);

        RectF leftCrop = SpanGeometryEngine.ComputeCoverSourceRect(4480, 1440, layout.TotalCanvas, left);
        RectF rightCrop = SpanGeometryEngine.ComputeCoverSourceRect(4480, 1440, layout.TotalCanvas, right);

        Assert.Equal(0, leftCrop.X, 2);
        Assert.Equal(0, leftCrop.Y, 2);
        Assert.Equal(2560, rightCrop.X, 2);
        Assert.Equal(104, rightCrop.Y, 2);
    }

    [Fact]
    public void ComputeCoverSourceRect_ZoomAndNegativeCoordinates_StayWithinImageBounds()
    {
        List<MonitorInfo> monitors =
        [
            new MonitorInfo
            {
                DevicePath = "LEFT",
                FriendlyName = "Left",
                Left = -1920,
                Top = 0,
                Width = 1920,
                Height = 1080,
                PhysicalWidthCm = 53,
                PhysicalHeightCm = 30
            },
            new MonitorInfo
            {
                DevicePath = "PRIMARY",
                FriendlyName = "Primary",
                Left = 0,
                Top = 0,
                Width = 2560,
                Height = 1440,
                PhysicalWidthCm = 60,
                PhysicalHeightCm = 34
            }
        ];

        VirtualLayout layout = SpanGeometryEngine.ComputeVirtualLayout(monitors, LayoutMode.PixelExactSpan);
        Assert.Equal(0, layout.Monitors[0].CanvasRect.X, 3);
        Assert.Equal(1920, layout.Monitors[1].CanvasRect.X, 3);

        foreach (MonitorCanvasRect mc in layout.Monitors)
        {
            RectF crop = SpanGeometryEngine.ComputeCoverSourceRect(
                3840,
                2160,
                layout.TotalCanvas,
                mc.CanvasRect,
                zoom: 1.5,
                horizontalOffset: 0.5,
                verticalOffset: -0.5);

            Assert.True(crop.X >= 0);
            Assert.True(crop.Y >= 0);
            Assert.True(crop.Right <= 3840.001);
            Assert.True(crop.Bottom <= 2160.001);
        }
    }

    [Fact]
    public void ComputeFitPlacement_CentersAspectPreservingTarget()
    {
        RectF fit = SpanGeometryEngine.ComputeFitPlacement(1600, 1200, 3840, 1080);
        Assert.Equal(1080, fit.Height, 2);
        Assert.Equal(1440, fit.Width, 2);
        Assert.Equal((3840 - 1440) * 0.5, fit.X, 2);
        Assert.Equal(0, fit.Y, 2);
    }
}
