using System.Runtime.InteropServices;

namespace SpanWall.Interop;

public enum DesktopWallpaperPosition
{
    Center = 0,
    Tile = 1,
    Stretch = 2,
    Fit = 3,
    Fill = 4,
    Span = 5
}

[StructLayout(LayoutKind.Sequential)]
public struct NativeRect
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;

    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

[ComImport]
[Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDesktopWallpaper
{
    void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorID, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);

    [return: MarshalAs(UnmanagedType.LPWStr)]
    string GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorID);

    [return: MarshalAs(UnmanagedType.LPWStr)]
    string GetMonitorDevicePathAt(uint monitorIndex);

    uint GetMonitorDevicePathCount();

    void GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorID, out NativeRect displayRect);

    void SetBackgroundColor(uint color);

    uint GetBackgroundColor();

    void SetPosition(DesktopWallpaperPosition position);

    DesktopWallpaperPosition GetPosition();

    void SetSlideshow(IntPtr items);

    IntPtr GetSlideshow();

    void SetSlideshowOptions(int options, uint slideshowTick);

    void GetSlideshowOptions(out int options, out uint slideshowTick);

    void AdvanceSlideshow([MarshalAs(UnmanagedType.LPWStr)] string? monitorID, int direction);

    int GetStatus();

    void Enable([MarshalAs(UnmanagedType.Bool)] bool enable);
}

[ComImport]
[Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD")]
public class DesktopWallpaperClass
{
}

public sealed record ActiveMonitorRaw(string DevicePath, NativeRect Bounds, string CurrentWallpaper);

public interface IWallpaperApplier
{
    IReadOnlyList<ActiveMonitorRaw> GetActiveMonitors();
    void ApplyPerMonitorWallpapers(IReadOnlyDictionary<string, string> monitorPathMap, uint? backgroundColorRgb = null);
    IReadOnlyDictionary<string, string> GetCurrentWallpapers();
}

/// <summary>
/// Applies per-monitor desktop wallpapers using Windows IDesktopWallpaper COM interface.
/// Gracefully skips disconnected ghost monitors and recovers from Explorer restarts.
/// </summary>
public sealed class WindowsWallpaperApplier : IWallpaperApplier
{
    private readonly object _comLock = new();
    private IDesktopWallpaper? _instance;

    private IDesktopWallpaper GetClient(bool forceRecreate = false)
    {
        if (forceRecreate || _instance is null)
        {
            if (_instance is not null && Marshal.IsComObject(_instance))
            {
                try { Marshal.ReleaseComObject(_instance); } catch { }
            }
            _instance = (IDesktopWallpaper)new DesktopWallpaperClass();
        }
        return _instance;
    }

    public IReadOnlyList<ActiveMonitorRaw> GetActiveMonitors()
    {
        lock (_comLock)
        {
            return ExecuteWithRetry(client =>
            {
                var results = new List<ActiveMonitorRaw>();
                uint count = client.GetMonitorDevicePathCount();
                for (uint i = 0; i < count; i++)
                {
                    try
                    {
                        string path = client.GetMonitorDevicePathAt(i);
                        if (string.IsNullOrWhiteSpace(path))
                        {
                            continue;
                        }

                        // Disconnected/ghost monitor paths throw COMException (E_FAIL) on GetMonitorRECT.
                        client.GetMonitorRECT(path, out NativeRect rect);
                        if (rect.Width <= 0 || rect.Height <= 0)
                        {
                            continue;
                        }

                        string wp = string.Empty;
                        try { wp = client.GetWallpaper(path) ?? string.Empty; } catch { }

                        results.Add(new ActiveMonitorRaw(path, rect, wp));
                    }
                    catch (COMException)
                    {
                        // Skip inactive/disconnected display entries safely.
                    }
                }
                return results;
            });
        }
    }

    public void ApplyPerMonitorWallpapers(IReadOnlyDictionary<string, string> monitorPathMap, uint? backgroundColorRgb = null)
    {
        if (monitorPathMap.Count == 0)
        {
            return;
        }

        lock (_comLock)
        {
            ExecuteWithRetry(client =>
            {
                if (backgroundColorRgb.HasValue)
                {
                    client.SetBackgroundColor(backgroundColorRgb.Value);
                }

                // Fill ensures each pre-rendered native-resolution slice maps 1:1 to its monitor.
                client.SetPosition(DesktopWallpaperPosition.Fill);

                foreach (var kvp in monitorPathMap)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                    {
                        client.SetWallpaper(kvp.Key, kvp.Value);
                    }
                }

                return true;
            });
        }
    }

    public IReadOnlyDictionary<string, string> GetCurrentWallpapers()
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (ActiveMonitorRaw m in GetActiveMonitors())
        {
            dict[m.DevicePath] = m.CurrentWallpaper;
        }
        return dict;
    }

    private T ExecuteWithRetry<T>(Func<IDesktopWallpaper, T> action)
    {
        try
        {
            return action(GetClient());
        }
        catch (COMException)
        {
            return action(GetClient(forceRecreate: true));
        }
    }
}
