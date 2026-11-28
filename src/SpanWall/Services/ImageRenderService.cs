using System.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SpanWall.Models;

namespace SpanWall.Services;

public sealed record RenderRequest(
    IReadOnlyList<MonitorInfo> Monitors,
    IReadOnlyList<string> SourceImagePaths,
    LayoutMode LayoutMode,
    FitMode FitMode,
    string SolidBackgroundHex,
    double BezelGapMm,
    double GlobalHorizontalOffset,
    double GlobalVerticalOffset,
    double Zoom,
    IReadOnlyDictionary<string, double>? MonitorVerticalOffsetsMm,
    string OutputDirectory);

public sealed class ImageRenderService
{
    private long _revision;

    public async Task<IReadOnlyDictionary<string, string>> RenderWallpapersAsync(
        RenderRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Monitors.Count == 0 || request.SourceImagePaths.Count == 0)
        {
            return new Dictionary<string, string>();
        }

        Directory.CreateDirectory(request.OutputDirectory);
        long rev = Interlocked.Increment(ref _revision);

        return await Task.Run(() =>
        {
            IReadOnlyDictionary<string, string> rendered = RenderCore(request, rev, maxPreviewWidth: null, cancellationToken);
            CleanupOldCacheFiles(request.OutputDirectory, rendered.Values);
            return rendered;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, byte[]>> RenderPreviewSlicesAsync(
        RenderRequest request,
        int maxMonitorPreviewWidth = 640,
        CancellationToken cancellationToken = default)
    {
        if (request.Monitors.Count == 0 || request.SourceImagePaths.Count == 0)
        {
            return new Dictionary<string, byte[]>();
        }

        return await Task.Run(() =>
        {
            var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

            if (request.LayoutMode is LayoutMode.PerMonitorIndependent or LayoutMode.MirrorDuplicate)
            {
                for (int i = 0; i < request.Monitors.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    MonitorInfo m = request.Monitors[i];
                    string srcPath = request.LayoutMode == LayoutMode.MirrorDuplicate
                        ? request.SourceImagePaths[0]
                        : request.SourceImagePaths[i % request.SourceImagePaths.Count];
                    if (!File.Exists(srcPath)) continue;

                    (int pw, int ph) = ScaleMonitorDimensions(m.Width, m.Height, maxMonitorPreviewWidth);
                    using Image<Rgba32> src = LoadOriented(srcPath);
                    using Image<Rgba32> slice = RenderSingleMonitorImage(src, pw, ph, request);
                    result[m.DevicePath] = EncodeToPngBytes(slice);
                }
                return (IReadOnlyDictionary<string, byte[]>)result;
            }

            string primaryPath = request.SourceImagePaths[0];
            if (!File.Exists(primaryPath))
            {
                return result;
            }

            using Image<Rgba32> spanSource = LoadOriented(primaryPath);
            VirtualLayout layout = SpanGeometryEngine.ComputeVirtualLayout(
                request.Monitors,
                request.LayoutMode,
                request.BezelGapMm,
                request.MonitorVerticalOffsetsMm);

            using Image<Rgba32>? sharedBlurBackdrop = request.FitMode == FitMode.FitBlurBackdrop
                ? CreateSpanBlurredBackdrop(spanSource, layout.TotalCanvas)
                : null;

            foreach (MonitorCanvasRect mc in layout.Monitors)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (int pw, int ph) = ScaleMonitorDimensions(mc.Monitor.Width, mc.Monitor.Height, maxMonitorPreviewWidth);
                using Image<Rgba32> slice = RenderMonitorSliceFromSpan(
                    spanSource,
                    layout.TotalCanvas,
                    mc.CanvasRect,
                    pw,
                    ph,
                    request,
                    sharedBlurBackdrop);
                result[mc.Monitor.DevicePath] = EncodeToPngBytes(slice);
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyDictionary<string, string> RenderCore(
        RenderRequest request,
        long revision,
        int? maxPreviewWidth,
        CancellationToken cancellationToken)
    {
        var outputMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (request.LayoutMode is LayoutMode.PerMonitorIndependent or LayoutMode.MirrorDuplicate)
        {
            for (int i = 0; i < request.Monitors.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                MonitorInfo m = request.Monitors[i];
                string srcPath = request.LayoutMode == LayoutMode.MirrorDuplicate
                    ? request.SourceImagePaths[0]
                    : request.SourceImagePaths[i % request.SourceImagePaths.Count];

                if (!File.Exists(srcPath))
                {
                    continue;
                }

                (int outW, int outH) = maxPreviewWidth.HasValue
                    ? ScaleMonitorDimensions(m.Width, m.Height, maxPreviewWidth.Value)
                    : (Math.Max(1, m.Width), Math.Max(1, m.Height));

                using Image<Rgba32> src = LoadOriented(srcPath);
                using Image<Rgba32> slice = RenderSingleMonitorImage(src, outW, outH, request);
                string outFile = Path.Combine(request.OutputDirectory, $"span_m{m.Index}_r{revision}.png");
                slice.SaveAsPng(outFile);
                outputMap[m.DevicePath] = outFile;
            }
            return outputMap;
        }

        string primarySource = request.SourceImagePaths[0];
        if (!File.Exists(primarySource))
        {
            return outputMap;
        }

        using Image<Rgba32> source = LoadOriented(primarySource);
        VirtualLayout layout = SpanGeometryEngine.ComputeVirtualLayout(
            request.Monitors,
            request.LayoutMode,
            request.BezelGapMm,
            request.MonitorVerticalOffsetsMm);

        using Image<Rgba32>? sharedBlurBackdrop = request.FitMode == FitMode.FitBlurBackdrop
            ? CreateSpanBlurredBackdrop(source, layout.TotalCanvas)
            : null;

        foreach (MonitorCanvasRect mc in layout.Monitors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (int outW, int outH) = maxPreviewWidth.HasValue
                ? ScaleMonitorDimensions(mc.Monitor.Width, mc.Monitor.Height, maxPreviewWidth.Value)
                : (Math.Max(1, mc.Monitor.Width), Math.Max(1, mc.Monitor.Height));

            using Image<Rgba32> slice = RenderMonitorSliceFromSpan(
                source,
                layout.TotalCanvas,
                mc.CanvasRect,
                outW,
                outH,
                request,
                sharedBlurBackdrop);

            string outFile = Path.Combine(request.OutputDirectory, $"span_m{mc.Monitor.Index}_r{revision}.png");
            slice.SaveAsPng(outFile);
            outputMap[mc.Monitor.DevicePath] = outFile;
        }

        return outputMap;
    }

    private static Image<Rgba32> RenderSingleMonitorImage(
        Image<Rgba32> source,
        int targetWidth,
        int targetHeight,
        RenderRequest request)
    {
        var singleCanvas = new RectF(0, 0, targetWidth, targetHeight);
        using Image<Rgba32>? blur = request.FitMode == FitMode.FitBlurBackdrop
            ? CreateSpanBlurredBackdrop(source, singleCanvas)
            : null;

        return RenderMonitorSliceFromSpan(
            source,
            singleCanvas,
            singleCanvas,
            targetWidth,
            targetHeight,
            request,
            blur);
    }

    private static Image<Rgba32> RenderMonitorSliceFromSpan(
        Image<Rgba32> source,
        RectF totalCanvas,
        RectF monitorCanvas,
        int targetWidth,
        int targetHeight,
        RenderRequest request,
        Image<Rgba32>? sharedBlurBackdrop)
    {
        if (request.FitMode == FitMode.FillCrop)
        {
            RectF crop = SpanGeometryEngine.ComputeCoverSourceRect(
                source.Width,
                source.Height,
                totalCanvas,
                monitorCanvas,
                request.Zoom,
                request.GlobalHorizontalOffset,
                request.GlobalVerticalOffset);

            Rectangle srcRect = ToBoundedIntRect(crop, source.Width, source.Height);
            return source.Clone(ctx => ctx
                .Crop(srcRect)
                .Resize(targetWidth, targetHeight, KnownResamplers.Lanczos3));
        }

        Image<Rgba32> canvas;
        if (request.FitMode == FitMode.FitBlurBackdrop && sharedBlurBackdrop is not null)
        {
            double relX = (monitorCanvas.X - totalCanvas.X) / totalCanvas.Width;
            double relY = (monitorCanvas.Y - totalCanvas.Y) / totalCanvas.Height;
            double relW = monitorCanvas.Width / totalCanvas.Width;
            double relH = monitorCanvas.Height / totalCanvas.Height;

            Rectangle backdropCrop = ToBoundedIntRect(
                new RectF(
                    relX * sharedBlurBackdrop.Width,
                    relY * sharedBlurBackdrop.Height,
                    relW * sharedBlurBackdrop.Width,
                    relH * sharedBlurBackdrop.Height),
                sharedBlurBackdrop.Width,
                sharedBlurBackdrop.Height);

            canvas = sharedBlurBackdrop.Clone(ctx => ctx
                .Crop(backdropCrop)
                .Resize(targetWidth, targetHeight, KnownResamplers.Bicubic));
        }
        else
        {
            Rgba32 bg = ParseHexColorOrObsidian(request.SolidBackgroundHex);
            canvas = new Image<Rgba32>(targetWidth, targetHeight, bg);
        }

        RectF fitPlacement = SpanGeometryEngine.ComputeFitPlacement(
            source.Width,
            source.Height,
            totalCanvas.Width,
            totalCanvas.Height);

        double interLeft = Math.Max(monitorCanvas.X, fitPlacement.X);
        double interTop = Math.Max(monitorCanvas.Y, fitPlacement.Y);
        double interRight = Math.Min(monitorCanvas.Right, fitPlacement.Right);
        double interBottom = Math.Min(monitorCanvas.Bottom, fitPlacement.Bottom);

        if (interRight > interLeft && interBottom > interTop)
        {
            double srcX = (interLeft - fitPlacement.X) / fitPlacement.Width * source.Width;
            double srcY = (interTop - fitPlacement.Y) / fitPlacement.Height * source.Height;
            double srcW = (interRight - interLeft) / fitPlacement.Width * source.Width;
            double srcH = (interBottom - interTop) / fitPlacement.Height * source.Height;

            int dstX = (int)Math.Round((interLeft - monitorCanvas.X) / monitorCanvas.Width * targetWidth);
            int dstY = (int)Math.Round((interTop - monitorCanvas.Y) / monitorCanvas.Height * targetHeight);
            int dstW = Math.Max(1, (int)Math.Round((interRight - interLeft) / monitorCanvas.Width * targetWidth));
            int dstH = Math.Max(1, (int)Math.Round((interBottom - interTop) / monitorCanvas.Height * targetHeight));

            Rectangle fgSrcRect = ToBoundedIntRect(new RectF(srcX, srcY, srcW, srcH), source.Width, source.Height);
            using Image<Rgba32> fgPiece = source.Clone(ctx => ctx
                .Crop(fgSrcRect)
                .Resize(dstW, dstH, KnownResamplers.Lanczos3));

            canvas.Mutate(ctx => ctx.DrawImage(fgPiece, new Point(dstX, dstY), 1f));
        }

        return canvas;
    }

    private static Image<Rgba32> CreateSpanBlurredBackdrop(Image<Rgba32> source, RectF totalCanvas)
    {
        const int baseHeight = 200;
        double aspect = Math.Clamp(totalCanvas.Width / Math.Max(0.001, totalCanvas.Height), 0.25, 10.0);
        int blurW = Math.Max(32, (int)Math.Round(baseHeight * aspect));

        RectF fullCover = SpanGeometryEngine.ComputeCoverSourceRect(
            source.Width,
            source.Height,
            totalCanvas,
            totalCanvas);

        Rectangle srcRect = ToBoundedIntRect(fullCover, source.Width, source.Height);
        return source.Clone(ctx => ctx
            .Crop(srcRect)
            .Resize(blurW, baseHeight, KnownResamplers.Bicubic)
            .GaussianBlur(14f)
            .Brightness(0.52f));
    }

    internal static Rectangle ToBoundedIntRect(RectF rect, int maxWidth, int maxHeight)
    {
        int x = Math.Clamp((int)Math.Floor(rect.X), 0, Math.Max(0, maxWidth - 1));
        int y = Math.Clamp((int)Math.Floor(rect.Y), 0, Math.Max(0, maxHeight - 1));
        int w = Math.Clamp((int)Math.Ceiling(rect.Width), 1, maxWidth - x);
        int h = Math.Clamp((int)Math.Ceiling(rect.Height), 1, maxHeight - y);
        return new Rectangle(x, y, w, h);
    }

    private static (int Width, int Height) ScaleMonitorDimensions(int width, int height, int maxWidth)
    {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        if (w <= maxWidth)
        {
            return (w, h);
        }

        double scale = (double)maxWidth / w;
        return (maxWidth, Math.Max(1, (int)Math.Round(h * scale)));
    }

    private static Image<Rgba32> LoadOriented(string path)
    {
        Image<Rgba32> image = Image.Load<Rgba32>(path);
        image.Mutate(ctx => ctx.AutoOrient());
        return image;
    }

    private static byte[] EncodeToPngBytes(Image<Rgba32> image)
    {
        using var ms = new MemoryStream();
        image.SaveAsPng(ms);
        return ms.ToArray();
    }

    private static Rgba32 ParseHexColorOrObsidian(string? hex)
    {
        if (!string.IsNullOrWhiteSpace(hex) && Color.TryParseHex(hex.Trim(), out Color parsed))
        {
            return parsed.ToPixel<Rgba32>();
        }
        return new Rgba32(9, 9, 11, 255);
    }

    private static void CleanupOldCacheFiles(string directory, IEnumerable<string> keepFiles)
    {
        var keep = new HashSet<string>(keepFiles, StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string file in Directory.EnumerateFiles(directory, "span_m*_r*.png"))
            {
                if (!keep.Contains(file))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Generates 3 high-resolution (3840x1080) obsidian/emerald/amber dual-screen panoramic wallpapers
    /// so users can immediately test dual-monitor spanning across both screens.
    /// </summary>
    public static async Task<IReadOnlyList<string>> GenerateSamplePanoramasAsync(string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        return await Task.Run(() =>
        {
            const int w = 3840;
            const int h = 1080;
            var created = new List<string>();

            string p1 = Path.Combine(outputDir, "SpanWall_Sample_01_Emerald_Horizon_32x9.png");
            if (!File.Exists(p1))
            {
                using var img = new Image<Rgba32>(w, h);
                img.ProcessPixelRows(accessor =>
                {
                    for (int y = 0; y < accessor.Height; y++)
                    {
                        Span<Rgba32> row = accessor.GetRowSpan(y);
                        double ny = (double)y / h;
                        for (int x = 0; x < row.Length; x++)
                        {
                            double nx = (double)x / w;
                            double ridgeY = 0.54 - 0.08 * Math.Sin(nx * Math.PI * 2.0) + 0.03 * Math.Cos(nx * Math.PI * 5.0);
                            double dist = Math.Abs(ny - ridgeY);
                            double glow = Math.Exp(-dist * 18.0);
                            double core = Math.Exp(-dist * 160.0);
                            double below = ny > ridgeY ? Math.Exp(-(ny - ridgeY) * 3.5) * 0.35 : 0.0;

                            byte r = (byte)Math.Clamp(9 + glow * 8 + core * 95 + below * 4, 0, 255);
                            byte g = (byte)Math.Clamp(9 + glow * 135 + core * 225 + below * 55, 0, 255);
                            byte b = (byte)Math.Clamp(11 + glow * 95 + core * 165 + below * 42, 0, 255);
                            row[x] = new Rgba32(r, g, b, 255);
                        }
                    }
                });
                img.SaveAsPng(p1);
            }
            created.Add(p1);

            string p2 = Path.Combine(outputDir, "SpanWall_Sample_02_Obsidian_Amber_32x9.png");
            if (!File.Exists(p2))
            {
                using var img = new Image<Rgba32>(w, h);
                img.ProcessPixelRows(accessor =>
                {
                    for (int y = 0; y < accessor.Height; y++)
                    {
                        Span<Rgba32> row = accessor.GetRowSpan(y);
                        double ny = (double)y / h;
                        for (int x = 0; x < row.Length; x++)
                        {
                            double nx = (double)x / w;
                            double dune1 = 0.58 + 0.09 * Math.Sin(nx * Math.PI * 1.5 + 0.6);
                            double dune2 = 0.46 - 0.06 * Math.Cos(nx * Math.PI * 2.4);
                            double g1 = Math.Exp(-Math.Abs(ny - dune1) * 24.0);
                            double c1 = Math.Exp(-Math.Abs(ny - dune1) * 180.0);
                            double g2 = Math.Exp(-Math.Abs(ny - dune2) * 20.0);

                            double shade = ny > dune1 ? 0.14 * Math.Exp(-(ny - dune1) * 4.0) : 0.0;

                            byte r = (byte)Math.Clamp(9 + g1 * 180 + c1 * 245 + g2 * 25 + shade * 160, 0, 255);
                            byte g = (byte)Math.Clamp(9 + g1 * 110 + c1 * 185 + g2 * 135 + shade * 95, 0, 255);
                            byte b = (byte)Math.Clamp(11 + g1 * 12 + c1 * 45 + g2 * 95 + shade * 18, 0, 255);
                            row[x] = new Rgba32(r, g, b, 255);
                        }
                    }
                });
                img.SaveAsPng(p2);
            }
            created.Add(p2);

            string p3 = Path.Combine(outputDir, "SpanWall_Sample_03_Teal_Grid_32x9.png");
            if (!File.Exists(p3))
            {
                using var img = new Image<Rgba32>(w, h);
                img.ProcessPixelRows(accessor =>
                {
                    for (int y = 0; y < accessor.Height; y++)
                    {
                        Span<Rgba32> row = accessor.GetRowSpan(y);
                        double ny = (double)y / h;
                        bool hGrid = (y % 135) < 2;
                        double horizonGlow = Math.Exp(-Math.Abs(ny - 0.5) * 14.0);
                        double horizonLine = Math.Exp(-Math.Abs(ny - 0.5) * 220.0);

                        for (int x = 0; x < row.Length; x++)
                        {
                            bool vGrid = (x % 240) < 2;
                            double grid = (hGrid || vGrid) ? 1.0 : 0.0;
                            double radial = 1.0 - Math.Min(1.0, Math.Abs(((double)x / w) - 0.5) * 1.4);

                            byte r = (byte)Math.Clamp(9 + grid * 10 + horizonGlow * 12 + horizonLine * 90, 0, 255);
                            byte g = (byte)Math.Clamp(9 + grid * 38 + horizonGlow * (85 * radial + 30) + horizonLine * 220, 0, 255);
                            byte b = (byte)Math.Clamp(11 + grid * 34 + horizonGlow * (75 * radial + 25) + horizonLine * 195, 0, 255);
                            row[x] = new Rgba32(r, g, b, 255);
                        }
                    }
                });
                img.SaveAsPng(p3);
            }
            created.Add(p3);

            return created;
        }).ConfigureAwait(false);
    }
}
