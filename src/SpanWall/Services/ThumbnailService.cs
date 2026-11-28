using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SpanWall.Models;

namespace SpanWall.Services;

/// <summary>
/// Generates and caches crisp JPEG thumbnails on disk for both static images and video wallpapers.
/// </summary>
public sealed class ThumbnailService
{
    private readonly string _thumbsDirectory;
    private readonly SemaphoreSlim _concurrency = new(4, 4);

    public ThumbnailService(string thumbsDirectory)
    {
        _thumbsDirectory = thumbsDirectory;
        Directory.CreateDirectory(_thumbsDirectory);
    }

    public string GetOrCreateVideoFramePath(string videoPath, DateTime lastWriteUtc)
    {
        string cachePath = GetCachePath(videoPath, lastWriteUtc, maxSize: 640);
        if (File.Exists(cachePath))
        {
            return cachePath;
        }

        if (TryExtractVideoFrameWithFfmpeg(videoPath, cachePath, 640))
        {
            return cachePath;
        }

        CreateFallbackVideoCard(cachePath, 640, 360);
        return cachePath;
    }

    public async Task<BitmapImage?> GetThumbnailAsync(
        string mediaPath,
        DateTime lastWriteUtc,
        int maxSize = 280,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath))
        {
            return null;
        }

        string cachePath = GetCachePath(mediaPath, lastWriteUtc, maxSize);
        if (File.Exists(cachePath))
        {
            return LoadFrozenBitmap(cachePath);
        }

        await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(cachePath))
            {
                if (WallpaperItem.IsVideoPath(mediaPath))
                {
                    await Task.Run(() =>
                    {
                        if (!TryExtractVideoFrameWithFfmpeg(mediaPath, cachePath, maxSize))
                        {
                            CreateFallbackVideoCard(cachePath, maxSize, (int)(maxSize * 0.5625));
                        }
                    }, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    using Image<Rgba32> img = await Image.LoadAsync<Rgba32>(mediaPath, cancellationToken).ConfigureAwait(false);
                    img.Mutate(ctx => ctx
                        .AutoOrient()
                        .Resize(new ResizeOptions
                        {
                            Mode = ResizeMode.Max,
                            Size = new Size(maxSize, maxSize),
                            Sampler = KnownResamplers.Bicubic
                        }));

                    string tmp = cachePath + ".tmp";
                    await img.SaveAsJpegAsync(tmp, new JpegEncoder { Quality = 84 }, cancellationToken).ConfigureAwait(false);
                    File.Move(tmp, cachePath, overwrite: true);
                }
            }

            return LoadFrozenBitmap(cachePath);
        }
        catch
        {
            return null;
        }
        finally
        {
            _concurrency.Release();
        }
    }

    private static bool TryExtractVideoFrameWithFfmpeg(string videoPath, string outJpgPath, int maxWidth)
    {
        try
        {
            string tmp = outJpgPath + ".tmp.jpg";
            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = $"-y -ss 00:00:00.500 -i \"{videoPath}\" -frames:v 1 -vf \"scale='min({maxWidth},iw)':-2\" -q:v 4 \"{tmp}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            using Process? proc = Process.Start(psi);
            if (proc is null)
            {
                return false;
            }

            if (!proc.WaitForExit(4500))
            {
                try { proc.Kill(); } catch { }
                return false;
            }

            if (File.Exists(tmp) && new FileInfo(tmp).Length > 0)
            {
                File.Move(tmp, outJpgPath, overwrite: true);
                return true;
            }
        }
        catch
        {
        }
        return false;
    }

    private static void CreateFallbackVideoCard(string outJpgPath, int width, int height)
    {
        try
        {
            using var img = new Image<Rgba32>(width, height);
            img.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < accessor.Height; y++)
                {
                    Span<Rgba32> row = accessor.GetRowSpan(y);
                    double ny = (double)y / height;
                    for (int x = 0; x < row.Length; x++)
                    {
                        double nx = (double)x / width;
                        byte r = (byte)Math.Clamp(22 + nx * 25, 0, 255);
                        byte g = (byte)Math.Clamp(65 + ny * 55, 0, 255);
                        byte b = (byte)Math.Clamp(175 + (1 - ny) * 60, 0, 255);
                        row[x] = new Rgba32(r, g, b, 255);
                    }
                }
            });
            img.SaveAsJpeg(outJpgPath, new JpegEncoder { Quality = 85 });
        }
        catch
        {
        }
    }

    private string GetCachePath(string mediaPath, DateTime lastWriteUtc, int maxSize)
    {
        string raw = $"{mediaPath.ToLowerInvariant()}|{lastWriteUtc.Ticks}|{maxSize}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Path.Combine(_thumbsDirectory, Convert.ToHexString(hash)[..24] + ".jpg");
    }

    private static BitmapImage? LoadFrozenBitmap(string path)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
