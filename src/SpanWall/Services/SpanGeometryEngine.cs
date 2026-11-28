using SpanWall.Models;

namespace SpanWall.Services;

public readonly record struct RectF(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

public sealed record MonitorCanvasRect(MonitorInfo Monitor, RectF CanvasRect);

public sealed record VirtualLayout(IReadOnlyList<MonitorCanvasRect> Monitors, RectF TotalCanvas);

/// <summary>
/// Pure mathematical layout & crop calculator for multi-monitor spanning.
/// Supports physical-size-compensated spanning (equalizes mismatched PPI monitors),
/// pixel-exact spanning, bezel gap compensation, zoom, and pan offsets.
/// </summary>
public static class SpanGeometryEngine
{
    public static VirtualLayout ComputeVirtualLayout(
        IReadOnlyList<MonitorInfo> monitors,
        LayoutMode mode,
        double bezelGapMm = 0.0,
        IReadOnlyDictionary<string, double>? perMonitorVerticalOffsetsMm = null)
    {
        if (monitors.Count == 0)
        {
            return new VirtualLayout(Array.Empty<MonitorCanvasRect>(), new RectF(0, 0, 1, 1));
        }

        List<MonitorInfo> sorted = monitors
            .OrderBy(m => m.Left)
            .ThenBy(m => m.Top)
            .ToList();

        var rawRects = new List<(MonitorInfo Monitor, RectF Rect)>(sorted.Count);

        if (mode == LayoutMode.PixelExactSpan)
        {
            foreach (MonitorInfo m in sorted)
            {
                double offsetPx = 0;
                if (perMonitorVerticalOffsetsMm is not null &&
                    perMonitorVerticalOffsetsMm.TryGetValue(m.DevicePath, out double mm))
                {
                    double pxPerMm = m.PhysicalHeightCm > 0 ? m.Height / (m.PhysicalHeightCm * 10.0) : 96.0 / 25.4;
                    offsetPx = mm * pxPerMm;
                }
                else
                {
                    offsetPx = m.UserVerticalOffsetPx;
                }

                rawRects.Add((m, new RectF(
                    m.Left,
                    m.Top + offsetPx,
                    Math.Max(1, m.Width),
                    Math.Max(1, m.Height))));
            }
        }
        else
        {
            // SmartPhysicalSpan (also used as virtual metric if needed):
            // Lay monitors side-by-side in physical cm space, centered vertically and adjusted for bezel gap.
            double gapCm = Math.Clamp(bezelGapMm, 0.0, 200.0) / 10.0;
            double cursorX = 0.0;

            for (int i = 0; i < sorted.Count; i++)
            {
                MonitorInfo m = sorted[i];
                double physW = m.PhysicalWidthCm > 1.0 ? m.PhysicalWidthCm : Math.Max(1.0, m.Width / 96.0 * 2.54);
                double physH = m.PhysicalHeightCm > 1.0 ? m.PhysicalHeightCm : Math.Max(1.0, m.Height / 96.0 * 2.54);

                double verticalOffsetCm = 0.0;
                if (perMonitorVerticalOffsetsMm is not null &&
                    perMonitorVerticalOffsetsMm.TryGetValue(m.DevicePath, out double mm))
                {
                    verticalOffsetCm = mm / 10.0;
                }

                double y = (-physH / 2.0) + verticalOffsetCm;
                rawRects.Add((m, new RectF(cursorX, y, physW, physH)));

                cursorX += physW + gapCm;
            }
        }

        double minX = rawRects.Min(r => r.Rect.X);
        double minY = rawRects.Min(r => r.Rect.Y);
        double maxRight = rawRects.Max(r => r.Rect.Right);
        double maxBottom = rawRects.Max(r => r.Rect.Bottom);

        var normalized = new List<MonitorCanvasRect>(rawRects.Count);
        foreach ((MonitorInfo m, RectF rect) in rawRects)
        {
            normalized.Add(new MonitorCanvasRect(
                m,
                new RectF(rect.X - minX, rect.Y - minY, rect.Width, rect.Height)));
        }

        var totalCanvas = new RectF(
            0,
            0,
            Math.Max(0.001, maxRight - minX),
            Math.Max(0.001, maxBottom - minY));

        return new VirtualLayout(normalized, totalCanvas);
    }

    /// <summary>
    /// Computes the exact source image crop rectangle for a given monitor slice under Cover/Fill mode.
    /// </summary>
    public static RectF ComputeCoverSourceRect(
        int sourceWidth,
        int sourceHeight,
        RectF totalCanvas,
        RectF monitorCanvas,
        double zoom = 1.0,
        double horizontalOffset = 0.0,
        double verticalOffset = 0.0)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || totalCanvas.IsEmpty || monitorCanvas.IsEmpty)
        {
            return new RectF(0, 0, Math.Max(1, sourceWidth), Math.Max(1, sourceHeight));
        }

        double canvasAspect = totalCanvas.Width / totalCanvas.Height;
        double sourceAspect = (double)sourceWidth / sourceHeight;

        double baseCropW;
        double baseCropH;
        if (sourceAspect > canvasAspect)
        {
            baseCropH = sourceHeight;
            baseCropW = sourceHeight * canvasAspect;
        }
        else
        {
            baseCropW = sourceWidth;
            baseCropH = sourceWidth / canvasAspect;
        }

        double clampedZoom = Math.Clamp(zoom, 1.0, 4.0);
        double cropW = baseCropW / clampedZoom;
        double cropH = baseCropH / clampedZoom;

        double hFactor = 0.5 + Math.Clamp(horizontalOffset, -0.5, 0.5);
        double vFactor = 0.5 + Math.Clamp(verticalOffset, -0.5, 0.5);

        double maxOriginX = Math.Max(0.0, sourceWidth - cropW);
        double maxOriginY = Math.Max(0.0, sourceHeight - cropH);

        double originX = Math.Clamp(maxOriginX * hFactor, 0.0, maxOriginX);
        double originY = Math.Clamp(maxOriginY * vFactor, 0.0, maxOriginY);

        double relX = (monitorCanvas.X - totalCanvas.X) / totalCanvas.Width;
        double relY = (monitorCanvas.Y - totalCanvas.Y) / totalCanvas.Height;
        double relW = monitorCanvas.Width / totalCanvas.Width;
        double relH = monitorCanvas.Height / totalCanvas.Height;

        double sx = Math.Clamp(originX + (relX * cropW), 0.0, Math.Max(0.0, sourceWidth - 1));
        double sy = Math.Clamp(originY + (relY * cropH), 0.0, Math.Max(0.0, sourceHeight - 1));
        double sw = Math.Clamp(relW * cropW, 1.0, sourceWidth - sx);
        double sh = Math.Clamp(relH * cropH, 1.0, sourceHeight - sy);

        return new RectF(sx, sy, sw, sh);
    }

    /// <summary>
    /// Computes the centered aspect-preserving target rectangle on the canvas for Fit modes.
    /// </summary>
    public static RectF ComputeFitPlacement(
        int sourceWidth,
        int sourceHeight,
        double canvasWidth,
        double canvasHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || canvasWidth <= 0 || canvasHeight <= 0)
        {
            return new RectF(0, 0, Math.Max(1, canvasWidth), Math.Max(1, canvasHeight));
        }

        double sourceAspect = (double)sourceWidth / sourceHeight;
        double canvasAspect = canvasWidth / canvasHeight;

        double targetW;
        double targetH;
        if (sourceAspect > canvasAspect)
        {
            targetW = canvasWidth;
            targetH = canvasWidth / sourceAspect;
        }
        else
        {
            targetH = canvasHeight;
            targetW = canvasHeight * sourceAspect;
        }

        double targetX = (canvasWidth - targetW) * 0.5;
        double targetY = (canvasHeight - targetH) * 0.5;

        return new RectF(targetX, targetY, targetW, targetH);
    }
}
