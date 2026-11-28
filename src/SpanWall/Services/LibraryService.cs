using System.IO;
using SixLabors.ImageSharp;
using SpanWall.Models;

namespace SpanWall.Services;

/// <summary>
/// Scans wallpaper folders for both images and videos, reads headers cheaply,
/// and watches folders live for newly added media.
/// </summary>
public sealed class LibraryService : IDisposable
{
    public static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff", ".gif",
        ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".wmv", ".avi"
    };

    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly System.Timers.Timer _debounceTimer;
    private readonly object _watcherLock = new();

    public event EventHandler? LibraryChanged;

    public LibraryService()
    {
        _debounceTimer = new System.Timers.Timer(1400) { AutoReset = false };
        _debounceTimer.Elapsed += (_, _) => LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<IReadOnlyList<WallpaperItem>> ScanFoldersAsync(
        IReadOnlyList<string> folders,
        bool includeSubfolders,
        IReadOnlySet<string> favorites,
        IReadOnlySet<string> excluded,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var items = new List<WallpaperItem>();
            SearchOption option = includeSubfolders ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;

            foreach (string folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    continue;
                }

                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(folder, "*.*", option);
                }
                catch
                {
                    continue;
                }

                foreach (string file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string ext = Path.GetExtension(file);
                    if (!SupportedExtensions.Contains(ext) || !seen.Add(file))
                    {
                        continue;
                    }

                    try
                    {
                        var info = new FileInfo(file);
                        if (!info.Exists || info.Length == 0)
                        {
                            continue;
                        }

                        int width = 0;
                        int height = 0;
                        if (!WallpaperItem.IsVideoPath(file))
                        {
                            try
                            {
                                ImageInfo? header = Image.Identify(file);
                                width = header?.Width ?? 0;
                                height = header?.Height ?? 0;
                            }
                            catch
                            {
                            }
                        }

                        items.Add(new WallpaperItem
                        {
                            FilePath = file,
                            Width = width,
                            Height = height,
                            LastWriteUtc = info.LastWriteTimeUtc,
                            IsFavorite = favorites.Contains(file),
                            IsExcluded = excluded.Contains(file)
                        });
                    }
                    catch
                    {
                    }
                }
            }

            return (IReadOnlyList<WallpaperItem>)items;
        }, cancellationToken).ConfigureAwait(false);
    }

    public void UpdateWatchers(IReadOnlyList<string> folders, bool includeSubfolders)
    {
        lock (_watcherLock)
        {
            ClearWatchersLocked();

            foreach (string folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    continue;
                }

                try
                {
                    var watcher = new FileSystemWatcher(folder)
                    {
                        IncludeSubdirectories = includeSubfolders,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.DirectoryName,
                        EnableRaisingEvents = true
                    };
                    watcher.Created += OnFolderEvent;
                    watcher.Deleted += OnFolderEvent;
                    watcher.Renamed += OnFolderEvent;
                    _watchers.Add(watcher);
                }
                catch
                {
                }
            }
        }
    }

    private void OnFolderEvent(object sender, FileSystemEventArgs e)
    {
        string ext = Path.GetExtension(e.FullPath);
        if (string.IsNullOrEmpty(ext) || SupportedExtensions.Contains(ext))
        {
            _debounceTimer.Stop();
            _debounceTimer.Start();
        }
    }

    private void ClearWatchersLocked()
    {
        foreach (FileSystemWatcher w in _watchers)
        {
            w.EnableRaisingEvents = false;
            w.Created -= OnFolderEvent;
            w.Deleted -= OnFolderEvent;
            w.Renamed -= OnFolderEvent;
            w.Dispose();
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        lock (_watcherLock)
        {
            ClearWatchersLocked();
        }
        _debounceTimer.Dispose();
    }
}
