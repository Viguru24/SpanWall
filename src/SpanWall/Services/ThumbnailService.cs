using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace SpanWall.Services;

/// <summary>
/// Generates and caches crisp JPEG thumbnails on disk for fast WPF virtualized grid scrolling.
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

    public async Task<BitmapImage?> GetThumbnailAsync(
        string imagePath,
        DateTime lastWriteUtc,
        int maxSize = 280,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            return null;
        }

        string cachePath = GetCachePath(imagePath, lastWriteUtc, maxSize);
        if (File.Exists(cachePath))
        {
            return LoadFrozenBitmap(cachePath);
        }

        await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(cachePath))
            {
                using Image<Rgba32> img = await Image.LoadAsync<Rgba32>(imagePath, cancellationToken).ConfigureAwait(false);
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

    private string GetCachePath(string imagePath, DateTime lastWriteUtc, int maxSize)
    {
        string raw = $"{imagePath.ToLowerInvariant()}|{lastWriteUtc.Ticks}|{maxSize}";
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
