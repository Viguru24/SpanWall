using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SpanWall.Interop;
using SpanWall.Models;

namespace SpanWall.Services;

/// <summary>
/// Hosts hardware-accelerated DirectX/MediaFoundation video wallpapers directly behind Windows desktop icons.
/// Supports both Windows 11 24H2/26300 layered Progman and classic Windows 10/11 WorkerW hierarchies,
/// leveraging NVIDIA NVDEC &amp; RTX Video Super Resolution / HDR through Windows Media Foundation EVR.
/// </summary>
public sealed class DesktopVideoHostService : IDisposable
{
    private VideoDesktopWindow? _desktopWindow;
    private bool _isPaused;

    public bool IsVideoActive => _desktopWindow is not null;

    public void ApplyVideoLayout(
        IReadOnlyList<MonitorInfo> monitors,
        IReadOnlyList<string> mediaPaths,
        LayoutMode layoutMode,
        FitMode fitMode,
        bool muteAudio,
        double volume)
    {
        if (monitors.Count == 0 || mediaPaths.Count == 0 || !mediaPaths.Any(WallpaperItem.IsVideoPath))
        {
            StopAndClose();
            return;
        }

        EnsureDesktopWindow();
        if (_desktopWindow is null)
        {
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

        // Ask Explorer to repaint static wallpaper cleanly after removing video layer.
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

        var win = new VideoDesktopWindow();
        win.Show();
        if (!win.AttachBehindDesktopIcons())
        {
            win.CleanupMedia();
            win.Close();
            return;
        }

        _desktopWindow = win;
    }

    public void Dispose() => StopAndClose();

    private sealed class VideoDesktopWindow : Window
    {
        private readonly Canvas _rootCanvas = new() { Background = new SolidColorBrush(Color.FromRgb(9, 13, 22)) };
        private readonly List<MediaElement> _players = new();
        private IntPtr _parentHostHwnd;
        private IntPtr _insertAfterHwnd;

        public VideoDesktopWindow()
        {
            Title = "WallpaperVideoLayer";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            IsHitTestVisible = false;
            Background = new SolidColorBrush(Color.FromRgb(9, 13, 22));
            Content = _rootCanvas;
        }

        public bool AttachBehindDesktopIcons()
        {
            IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            IntPtr progman = Win32Native.FindWindow("Progman", null);
            if (progman == IntPtr.Zero)
            {
                return false;
            }

            // Spawn Explorer's WorkerW wallpaper layer if not already initialized.
            _ = Win32Native.SendMessageTimeout(progman, 0x052C, new IntPtr(0xD), new IntPtr(0x1), 0, 1000, out _);
            _ = Win32Native.SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 1000, out _);

            IntPtr defViewInProgman = Win32Native.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            IntPtr workerInProgman = Win32Native.FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
            int progmanExStyle = Win32Native.GetWindowLong(progman, Win32Native.GWL_EXSTYLE);
            bool isLayeredProgman24H2 = (progmanExStyle & Win32Native.WS_EX_NOREDIRECTIONBITMAP) != 0
                                        || (defViewInProgman != IntPtr.Zero && workerInProgman != IntPtr.Zero);

            if (isLayeredProgman24H2 && defViewInProgman != IntPtr.Zero)
            {
                // Windows 11 24H2 / 26300+ path:
                // Child of Progman with WS_CHILD + WS_EX_LAYERED (alpha=255), Z-ordered immediately behind SHELLDLL_DefView.
                int style = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_STYLE);
                style = (style & ~Win32Native.WS_POPUP) | Win32Native.WS_CHILD;
                Win32Native.SetWindowLong(hwnd, Win32Native.GWL_STYLE, style);

                int exStyle = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_EXSTYLE);
                exStyle |= Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_NOACTIVATE | Win32Native.WS_EX_LAYERED;
                Win32Native.SetWindowLong(hwnd, Win32Native.GWL_EXSTYLE, exStyle);
                Win32Native.SetLayeredWindowAttributes(hwnd, 0, 255, Win32Native.LWA_ALPHA);

                Win32Native.SetParent(hwnd, progman);
                _parentHostHwnd = progman;
                _insertAfterHwnd = defViewInProgman;
            }
            else
            {
                // Classic Windows 10 / 11 (21H2-23H2) sibling WorkerW path:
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
                int exStyle = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_EXSTYLE);
                exStyle |= Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_NOACTIVATE;
                Win32Native.SetWindowLong(hwnd, Win32Native.GWL_EXSTYLE, exStyle);

                Win32Native.SetParent(hwnd, targetParent);
                _parentHostHwnd = targetParent;
                _insertAfterHwnd = IntPtr.Zero;
            }

            RepositionOnDesktop();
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

            Win32Native.SetWindowPos(
                hwnd,
                _insertAfterHwnd,
                topLeft.X,
                topLeft.Y,
                vw,
                vh,
                Win32Native.SWP_NOACTIVATE | Win32Native.SWP_SHOWWINDOW | Win32Native.SWP_FRAMECHANGED);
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
                MediaElement player = CreateVideoPlayer(paths[0], stretch, muteAudio, volume, startPaused);
                player.Width = vw / scaleX;
                player.Height = vh / scaleY;
                Canvas.SetLeft(player, 0);
                Canvas.SetTop(player, 0);
                _rootCanvas.Children.Add(player);
                _players.Add(player);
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
                    // Only allow audio on primary/first video stream so dual videos don't overlap audio.
                    bool muteThis = muteAudio || _players.Count > 0;
                    MediaElement player = CreateVideoPlayer(mediaPath, stretch, muteThis, volume, startPaused);
                    player.Width = widthDip;
                    player.Height = heightDip;
                    Canvas.SetLeft(player, leftDip);
                    Canvas.SetTop(player, topDip);
                    _rootCanvas.Children.Add(player);
                    _players.Add(player);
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
                    catch
                    {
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
            foreach (MediaElement p in _players)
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
            foreach (MediaElement p in _players)
            {
                try
                {
                    p.Stop();
                    p.Close();
                    p.Source = null;
                }
                catch
                {
                }
            }
            _players.Clear();
            _rootCanvas.Children.Clear();
        }

        private static MediaElement CreateVideoPlayer(
            string path,
            Stretch stretch,
            bool mute,
            double volume,
            bool startPaused)
        {
            var me = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Close,
                Stretch = stretch,
                IsMuted = mute,
                Volume = Math.Clamp(volume, 0.0, 1.0),
                ScrubbingEnabled = false,
                Source = new Uri(path, UriKind.Absolute)
            };

            me.MediaEnded += (s, _) =>
            {
                if (s is MediaElement player)
                {
                    player.Position = TimeSpan.Zero;
                    player.Play();
                }
            };

            me.MediaOpened += (s, _) =>
            {
                if (s is MediaElement player && !startPaused)
                {
                    player.Play();
                }
            };

            if (!startPaused)
            {
                me.Play();
            }

            return me;
        }
    }
}
