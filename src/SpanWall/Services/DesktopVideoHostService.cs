using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using SpanWall.Interop;
using SpanWall.Models;

namespace SpanWall.Services;

/// <summary>
/// Hosts hardware-accelerated DirectX/MediaFoundation video wallpapers directly behind Windows desktop icons.
/// Supports both Windows 11 24H2/26300 layered Progman and classic Windows 10/11 WorkerW hierarchies,
/// leveraging NVIDIA NVDEC &amp; RTX Video Super Resolution / HDR via WPF MediaPlayer + VideoDrawing.
/// </summary>
public sealed class DesktopVideoHostService : IDisposable
{
    private static readonly string DebugLogPath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SpanWall",
        "video_debug.log");

    private VideoDesktopWindow? _desktopWindow;
    private bool _isPaused;

    public bool IsVideoActive => _desktopWindow is not null;
    public string? LastError { get; private set; }

    public void ApplyVideoLayout(
        IReadOnlyList<MonitorInfo> monitors,
        IReadOnlyList<string> mediaPaths,
        LayoutMode layoutMode,
        FitMode fitMode,
        bool muteAudio,
        double volume)
    {
        LastError = null;

        if (monitors.Count == 0 || mediaPaths.Count == 0 || !mediaPaths.Any(WallpaperItem.IsVideoPath))
        {
            StopAndClose();
            return;
        }

        Log($"ApplyVideoLayout: monitors={monitors.Count}, layout={layoutMode}, fit={fitMode}, media=[{string.Join(", ", mediaPaths)}]");
        EnsureDesktopWindow();
        if (_desktopWindow is null)
        {
            LastError = "Could not attach video layer to Windows desktop (Progman/WorkerW).";
            Log("ERROR: " + LastError);
            return;
        }

        _desktopWindow.ConfigureMedia(monitors, mediaPaths, layoutMode, fitMode, muteAudio, volume, _isPaused);
    }

    public void UpdateAudio(bool mute, double volume)
    {
        _desktopWindow?.SetAudio(mute, volume);
    }

    public void SetPaused(bool paused)
    {
        _isPaused = paused;
        _desktopWindow?.SetPaused(paused);
    }

    public void StopAndClose()
    {
        if (_desktopWindow is not null)
        {
            Log("StopAndClose: tearing down desktop video window.");
            try
            {
                _desktopWindow.CleanupMedia();
                _desktopWindow.Close();
            }
            catch
            {
            }
            _desktopWindow = null;
        }

        IntPtr progman = Win32Native.FindWindow("Progman", null);
        if (progman != IntPtr.Zero)
        {
            Win32Native.InvalidateRect(progman, IntPtr.Zero, true);
        }
    }

    private void EnsureDesktopWindow()
    {
        if (_desktopWindow is not null)
        {
            _desktopWindow.RepositionOnDesktop();
            return;
        }

        var win = new VideoDesktopWindow(Log);
        win.Show();
        if (!win.AttachBehindDesktopIcons())
        {
            win.CleanupMedia();
            win.Close();
            return;
        }

        _desktopWindow = win;
    }

    private static void Log(string msg)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(DebugLogPath)!);
            File.AppendAllText(DebugLogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    public void Dispose() => StopAndClose();

    private sealed class VideoDesktopWindow : Window
    {
        private readonly Action<string> _log;
        private readonly Canvas _rootCanvas = new() { Background = new SolidColorBrush(Color.FromRgb(10, 15, 28)) };
        private readonly List<MediaPlayer> _players = new();
        private IntPtr _parentHostHwnd;
        private IntPtr _insertAfterHwnd;

        public VideoDesktopWindow(Action<string> log)
        {
            _log = log;
            Title = "WallpaperVideoLayer";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            IsHitTestVisible = false;
            Background = new SolidColorBrush(Color.FromRgb(10, 15, 28));

            // Pre-size window to full virtual desktop before Show() so WPF allocates full-size D3D surface.
            Left = SystemParameters.VirtualScreenLeft;
            Top = SystemParameters.VirtualScreenTop;
            Width = Math.Max(640, SystemParameters.VirtualScreenWidth);
            Height = Math.Max(480, SystemParameters.VirtualScreenHeight);

            Content = _rootCanvas;
        }

        public bool AttachBehindDesktopIcons()
        {
            IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
            if (hwnd == IntPtr.Zero)
            {
                _log("AttachBehindDesktopIcons: hwnd is zero.");
                return false;
            }

            IntPtr progman = Win32Native.FindWindow("Progman", null);
            if (progman == IntPtr.Zero)
            {
                _log("AttachBehindDesktopIcons: Progman not found.");
                return false;
            }

            // Initialize Explorer's desktop wallpaper worker layer.
            _ = Win32Native.SendMessageTimeout(progman, 0x052C, new IntPtr(0xD), new IntPtr(0x1), 0, 1000, out _);
            _ = Win32Native.SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 1000, out _);

            IntPtr defViewInProgman = Win32Native.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            IntPtr workerInProgman = Win32Native.FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
            int progmanExStyle = Win32Native.GetWindowLong(progman, Win32Native.GWL_EXSTYLE);
            bool isLayeredProgman24H2 = (progmanExStyle & Win32Native.WS_EX_NOREDIRECTIONBITMAP) != 0
                                        || (defViewInProgman != IntPtr.Zero && workerInProgman != IntPtr.Zero);

            _log($"Progman=0x{progman:X}, exStyle=0x{progmanExStyle:X}, defViewInProgman=0x{defViewInProgman:X}, workerInProgman=0x{workerInProgman:X}, is24H2={isLayeredProgman24H2}");

            if (isLayeredProgman24H2 && defViewInProgman != IntPtr.Zero)
            {
                // Windows 11 24H2 / 26300+ path:
                // Child of Progman with WS_CHILD + WS_EX_LAYERED (alpha=255), positioned behind SHELLDLL_DefView
                // and in front of Progman's child WorkerW.
                int style = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_STYLE);
                style = (style & ~Win32Native.WS_POPUP) | Win32Native.WS_CHILD;
                Win32Native.SetWindowLong(hwnd, Win32Native.GWL_STYLE, style);

                int exStyle = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_EXSTYLE);
                exStyle |= Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_NOACTIVATE | Win32Native.WS_EX_LAYERED;
                Win32Native.SetWindowLong(hwnd, Win32Native.GWL_EXSTYLE, exStyle);
                Win32Native.SetLayeredWindowAttributes(hwnd, 0, 255, Win32Native.LWA_ALPHA);

                IntPtr prevParent = Win32Native.SetParent(hwnd, progman);
                _parentHostHwnd = progman;
                _insertAfterHwnd = defViewInProgman;
                _log($"Attached 24H2 child to Progman: prevParent=0x{prevParent:X}, insertAfter=0x{_insertAfterHwnd:X}");
            }
            else
            {
                // Classic Windows 10 / 11 (21H2-23H2) top-level WorkerW path:
                IntPtr backgroundWorkerW = IntPtr.Zero;
                Win32Native.EnumWindows((topHwnd, _) =>
                {
                    IntPtr shellView = Win32Native.FindWindowEx(topHwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (shellView != IntPtr.Zero)
                    {
                        backgroundWorkerW = Win32Native.FindWindowEx(IntPtr.Zero, topHwnd, "WorkerW", null);
                        return false;
                    }
                    return true;
                }, IntPtr.Zero);

                IntPtr targetParent = backgroundWorkerW != IntPtr.Zero ? backgroundWorkerW : progman;
                int style = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_STYLE);
                style = (style & ~Win32Native.WS_POPUP) | Win32Native.WS_CHILD;
                Win32Native.SetWindowLong(hwnd, Win32Native.GWL_STYLE, style);

                int exStyle = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_EXSTYLE);
                exStyle |= Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_NOACTIVATE;
                Win32Native.SetWindowLong(hwnd, Win32Native.GWL_EXSTYLE, exStyle);

                IntPtr prevParent = Win32Native.SetParent(hwnd, targetParent);
                _parentHostHwnd = targetParent;
                _insertAfterHwnd = IntPtr.Zero;
                _log($"Attached classic child to 0x{targetParent:X}: prevParent=0x{prevParent:X}");
            }

            RepositionOnDesktop();

            // Re-assert Z-order once after Explorer settles so static WorkerW stays behind us.
            var settleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            settleTimer.Tick += (_, _) =>
            {
                settleTimer.Stop();
                RepositionOnDesktop();
            };
            settleTimer.Start();

            return true;
        }

        public void RepositionOnDesktop()
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero || _parentHostHwnd == IntPtr.Zero)
            {
                return;
            }

            int vx = Win32Native.GetSystemMetrics(Win32Native.SM_XVIRTUALSCREEN);
            int vy = Win32Native.GetSystemMetrics(Win32Native.SM_YVIRTUALSCREEN);
            int vw = Math.Max(1, Win32Native.GetSystemMetrics(Win32Native.SM_CXVIRTUALSCREEN));
            int vh = Math.Max(1, Win32Native.GetSystemMetrics(Win32Native.SM_CYVIRTUALSCREEN));

            var topLeft = new Win32Native.NativePoint { X = vx, Y = vy };
            Win32Native.ScreenToClient(_parentHostHwnd, ref topLeft);

            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            Width = vw / scaleX;
            Height = vh / scaleY;
            _rootCanvas.Width = vw / scaleX;
            _rootCanvas.Height = vh / scaleY;

            bool ok = Win32Native.SetWindowPos(
                hwnd,
                _insertAfterHwnd,
                topLeft.X,
                topLeft.Y,
                vw,
                vh,
                Win32Native.SWP_NOACTIVATE | Win32Native.SWP_SHOWWINDOW | Win32Native.SWP_FRAMECHANGED);
            _log($"RepositionOnDesktop: client=({topLeft.X},{topLeft.Y}) phys=({vw}x{vh}) dip=({Width:0}x{Height:0}) ok={ok}");
        }

        public void ConfigureMedia(
            IReadOnlyList<MonitorInfo> monitors,
            IReadOnlyList<string> paths,
            LayoutMode layoutMode,
            FitMode fitMode,
            bool muteAudio,
            double volume,
            bool startPaused)
        {
            RepositionOnDesktop();
            CleanupMedia();

            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            int vx = Win32Native.GetSystemMetrics(Win32Native.SM_XVIRTUALSCREEN);
            int vy = Win32Native.GetSystemMetrics(Win32Native.SM_YVIRTUALSCREEN);
            int vw = Math.Max(1, Win32Native.GetSystemMetrics(Win32Native.SM_CXVIRTUALSCREEN));
            int vh = Math.Max(1, Win32Native.GetSystemMetrics(Win32Native.SM_CYVIRTUALSCREEN));

            Stretch stretch = fitMode == FitMode.FillCrop ? Stretch.UniformToFill : Stretch.Uniform;

            bool spanSingleVideo = (layoutMode is LayoutMode.SmartPhysicalSpan or LayoutMode.PixelExactSpan)
                                   && WallpaperItem.IsVideoPath(paths[0]);

            if (spanSingleVideo)
            {
                double wDip = vw / scaleX;
                double hDip = vh / scaleY;
                UIElement surface = CreateGpuVideoSurface(paths[0], wDip, hDip, stretch, muteAudio, volume, startPaused);
                Canvas.SetLeft(surface, 0);
                Canvas.SetTop(surface, 0);
                _rootCanvas.Children.Add(surface);
                return;
            }

            for (int i = 0; i < monitors.Count; i++)
            {
                MonitorInfo m = monitors[i];
                string mediaPath = layoutMode == LayoutMode.MirrorDuplicate
                    ? paths[0]
                    : paths[i % paths.Count];

                if (!File.Exists(mediaPath))
                {
                    continue;
                }

                double leftDip = (m.Left - vx) / scaleX;
                double topDip = (m.Top - vy) / scaleY;
                double widthDip = m.Width / scaleX;
                double heightDip = m.Height / scaleY;

                if (WallpaperItem.IsVideoPath(mediaPath))
                {
                    bool muteThis = muteAudio || _players.Count > 0;
                    UIElement surface = CreateGpuVideoSurface(mediaPath, widthDip, heightDip, stretch, muteThis, volume, startPaused);
                    Canvas.SetLeft(surface, leftDip);
                    Canvas.SetTop(surface, topDip);
                    _rootCanvas.Children.Add(surface);
                }
                else
                {
                    try
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.UriSource = new Uri(mediaPath, UriKind.Absolute);
                        bmp.EndInit();
                        bmp.Freeze();

                        var img = new Image
                        {
                            Source = bmp,
                            Width = widthDip,
                            Height = heightDip,
                            Stretch = stretch
                        };
                        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                        Canvas.SetLeft(img, leftDip);
                        Canvas.SetTop(img, topDip);
                        _rootCanvas.Children.Add(img);
                    }
                    catch (Exception ex)
                    {
                        _log($"Image load error ({mediaPath}): {ex.Message}");
                    }
                }
            }
        }

        public void SetAudio(bool mute, double volume)
        {
            double clamped = Math.Clamp(volume, 0.0, 1.0);
            for (int i = 0; i < _players.Count; i++)
            {
                _players[i].IsMuted = mute || i > 0;
                _players[i].Volume = clamped;
            }
        }

        public void SetPaused(bool paused)
        {
            foreach (MediaPlayer p in _players)
            {
                try
                {
                    if (paused) p.Pause();
                    else p.Play();
                }
                catch
                {
                }
            }
        }

        public void CleanupMedia()
        {
            foreach (MediaPlayer p in _players)
            {
                try
                {
                    p.Stop();
                    p.Close();
                }
                catch
                {
                }
            }
            _players.Clear();
            _rootCanvas.Children.Clear();
        }

        private UIElement CreateGpuVideoSurface(
            string path,
            double widthDip,
            double heightDip,
            Stretch stretch,
            bool mute,
            double volume,
            bool startPaused)
        {
            var player = new MediaPlayer
            {
                IsMuted = mute,
                Volume = Math.Clamp(volume, 0.0, 1.0),
                ScrubbingEnabled = false
            };

            player.MediaOpened += (_, _) =>
            {
                _log($"MediaOpened: {path} ({player.NaturalVideoWidth}x{player.NaturalVideoHeight}, dur={player.NaturalDuration})");
                if (!startPaused)
                {
                    player.Play();
                }
            };

            player.MediaEnded += (_, _) =>
            {
                player.Position = TimeSpan.Zero;
                player.Play();
            };

            player.MediaFailed += (_, args) =>
            {
                _log($"MediaFailed: {path} -> {args.ErrorException?.Message ?? "Unknown error"}");
            };

            player.Open(new Uri(path, UriKind.Absolute));
            if (!startPaused)
            {
                player.Play();
            }

            _players.Add(player);

            var drawing = new VideoDrawing
            {
                Player = player,
                Rect = new Rect(0, 0, Math.Max(1, widthDip), Math.Max(1, heightDip))
            };

            var brush = new DrawingBrush(drawing)
            {
                Stretch = stretch,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center
            };

            return new Rectangle
            {
                Width = widthDip,
                Height = heightDip,
                Fill = brush
            };
        }
    }
}
