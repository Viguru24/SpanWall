using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;
using SpanWall.Interop;
using SpanWall.Models;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using WebView2Control = Microsoft.Web.WebView2.WinForms.WebView2;

namespace SpanWall.Services;

/// <summary>
/// Hosts hardware-accelerated DirectComposition/NVDEC video wallpapers directly behind Windows desktop icons.
/// Uses a WinForms child HWND paired with WebView2 + an embedded HTTP Range media server so Windows 11
/// 24H2/26H2 layered Progman composition and classic Windows 10/11 WorkerW hosts composite video cleanly.
/// </summary>
public sealed partial class DesktopVideoHostService : IDisposable
{
    private static readonly string DebugLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SpanWall",
        "video_debug.log");

    private static readonly string WebViewUserDataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SpanWall",
        "WebView2");

    private LocalMediaServer? _mediaServer;
    private VideoDesktopForm? _desktopForm;
    private bool _isPaused;

    public bool IsVideoActive => _desktopForm is not null && !_desktopForm.IsDisposed;
    public string? LastError { get; private set; }

    public void ApplyVideoLayout(
        IReadOnlyList<MonitorInfo> monitors,
        IReadOnlyList<string> mediaPaths,
        LayoutMode layoutMode,
        FitMode fitMode,
        bool muteAudio,
        double volume,
        string solidBackgroundHex = "#09090B")
    {
        LastError = null;

        if (monitors.Count == 0 || mediaPaths.Count == 0 || !mediaPaths.Any(WallpaperItem.IsVideoPath))
        {
            StopAndClose();
            return;
        }

        Log($"ApplyVideoLayout: monitors={monitors.Count}, layout={layoutMode}, fit={fitMode}, media=[{string.Join(", ", mediaPaths)}]");
        EnsureDesktopForm();
        if (_desktopForm is null)
        {
            LastError = "Could not attach video layer to Windows desktop (Progman/WorkerW).";
            Log("ERROR: " + LastError);
            return;
        }

        LocalMediaServer server = EnsureMediaServer();
        _desktopForm.ConfigureMedia(
            monitors,
            mediaPaths,
            layoutMode,
            fitMode,
            muteAudio,
            volume,
            _isPaused,
            solidBackgroundHex,
            server);
    }

    public void UpdateAudio(bool mute, double volume)
    {
        _desktopForm?.SetAudio(mute, volume);
    }

    public void SetPaused(bool paused)
    {
        if (_isPaused == paused)
        {
            return;
        }

        _isPaused = paused;
        Log($"SetPaused: {paused}");
        _desktopForm?.SetPaused(paused);
    }

    public void StopAndClose()
    {
        if (_desktopForm is not null)
        {
            Log("StopAndClose: tearing down desktop video window.");
            try
            {
                _desktopForm.CleanupAndClose();
            }
            catch
            {
            }
            _desktopForm = null;
        }

        _mediaServer?.Clear();

        IntPtr progman = Win32Native.FindWindow("Progman", null);
        if (progman != IntPtr.Zero)
        {
            Win32Native.InvalidateRect(progman, IntPtr.Zero, true);
        }
    }

    private LocalMediaServer EnsureMediaServer() => _mediaServer ??= new LocalMediaServer();

    private void EnsureDesktopForm()
    {
        if (_desktopForm is not null && !_desktopForm.IsDisposed)
        {
            _desktopForm.RepositionOnDesktop();
            return;
        }

        var form = new VideoDesktopForm(Log, err => LastError = err);
        form.Show();
        if (!form.AttachBehindDesktopIcons())
        {
            form.CleanupAndClose();
            return;
        }

        _desktopForm = form;
    }

    private static void Log(string msg)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DebugLogPath)!);
            File.AppendAllText(DebugLogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        StopAndClose();
        _mediaServer?.Dispose();
        _mediaServer = null;
    }

    [GeneratedRegex("^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$")]
    private static partial Regex HexColorRegex();

    internal static string SanitizeHexColor(string? hex)
    {
        string trimmed = hex?.Trim() ?? string.Empty;
        return HexColorRegex().IsMatch(trimmed) ? trimmed : "#09090B";
    }

    private sealed class VideoDesktopForm : Forms.Form
    {
        private readonly Action<string> _log;
        private readonly Action<string> _onError;
        private readonly WebView2Control _webView;
        private readonly Forms.Timer _settleTimer;

        private IntPtr _parentHostHwnd;
        private IntPtr _insertAfterHwnd;
        private bool _is24H2Progman;
        private bool _webViewReady;
        private bool _disposed;
        private Task? _initTask;
        private string? _pendingHtml;

        private bool _muteAudio = true;
        private double _volume = 0.35;
        private bool _isPaused;

        protected override bool ShowWithoutActivation => true;

        protected override Forms.CreateParams CreateParams
        {
            get
            {
                Forms.CreateParams cp = base.CreateParams;
                cp.ExStyle |= Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        public VideoDesktopForm(Action<string> log, Action<string> onError)
        {
            _log = log;
            _onError = onError;

            FormBorderStyle = Forms.FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = Forms.FormStartPosition.Manual;
            ControlBox = false;
            TopMost = false;
            Text = "WallpaperVideoLayer";
            BackColor = Drawing.Color.FromArgb(10, 15, 28);

            int vx = Win32Native.GetSystemMetrics(Win32Native.SM_XVIRTUALSCREEN);
            int vy = Win32Native.GetSystemMetrics(Win32Native.SM_YVIRTUALSCREEN);
            int vw = Math.Max(640, Win32Native.GetSystemMetrics(Win32Native.SM_CXVIRTUALSCREEN));
            int vh = Math.Max(480, Win32Native.GetSystemMetrics(Win32Native.SM_CYVIRTUALSCREEN));
            Bounds = new Drawing.Rectangle(vx, vy, vw, vh);

            _webView = new WebView2Control
            {
                Dock = Forms.DockStyle.Fill,
                DefaultBackgroundColor = Drawing.Color.FromArgb(255, 10, 15, 28)
            };
            Controls.Add(_webView);

            _settleTimer = new Forms.Timer { Interval = 350 };
            _settleTimer.Tick += (_, _) =>
            {
                _settleTimer.Stop();
                if (!_disposed && !IsDisposed)
                {
                    RepositionOnDesktop();
                }
            };
        }

        public bool AttachBehindDesktopIcons()
        {
            IntPtr hwnd = Handle;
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
                // Windows 11 24H2 / 26H2+ layered Progman path:
                // Child layered HWND attached directly to Progman between SHELLDLL_DefView and child WorkerW.
                int style = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_STYLE);
                style = (style & ~(Win32Native.WS_POPUP | Win32Native.WS_CAPTION | Win32Native.WS_THICKFRAME | Win32Native.WS_BORDER))
                        | Win32Native.WS_CHILD
                        | Win32Native.WS_VISIBLE
                        | Win32Native.WS_CLIPSIBLINGS
                        | Win32Native.WS_CLIPCHILDREN;
                Win32Native.SetWindowLong(hwnd, Win32Native.GWL_STYLE, style);

                int exStyle = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_EXSTYLE);
                exStyle |= Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_NOACTIVATE | Win32Native.WS_EX_LAYERED;
                Win32Native.SetWindowLong(hwnd, Win32Native.GWL_EXSTYLE, exStyle);
                Win32Native.SetLayeredWindowAttributes(hwnd, 0, 255, Win32Native.LWA_ALPHA);

                IntPtr prevParent = Win32Native.SetParent(hwnd, progman);
                _parentHostHwnd = progman;
                _insertAfterHwnd = defViewInProgman;
                _is24H2Progman = true;
                _log($"Attached 24H2 child form to Progman: prevParent=0x{prevParent:X}, insertAfter=0x{_insertAfterHwnd:X}");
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
                style = (style & ~(Win32Native.WS_POPUP | Win32Native.WS_CAPTION | Win32Native.WS_THICKFRAME | Win32Native.WS_BORDER))
                        | Win32Native.WS_CHILD
                        | Win32Native.WS_VISIBLE
                        | Win32Native.WS_CLIPSIBLINGS
                        | Win32Native.WS_CLIPCHILDREN;
                Win32Native.SetWindowLong(hwnd, Win32Native.GWL_STYLE, style);

                int exStyle = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_EXSTYLE);
                exStyle |= Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_NOACTIVATE;
                Win32Native.SetWindowLong(hwnd, Win32Native.GWL_EXSTYLE, exStyle);

                IntPtr prevParent = Win32Native.SetParent(hwnd, targetParent);
                _parentHostHwnd = targetParent;
                _insertAfterHwnd = IntPtr.Zero;
                _is24H2Progman = false;
                _log($"Attached classic child form to 0x{targetParent:X}: prevParent=0x{prevParent:X}");
            }

            RepositionOnDesktop();
            _settleTimer.Start();
            return true;
        }

        public void RepositionOnDesktop()
        {
            if (_disposed || IsDisposed || _parentHostHwnd == IntPtr.Zero)
            {
                return;
            }

            IntPtr hwnd = Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            int vx = Win32Native.GetSystemMetrics(Win32Native.SM_XVIRTUALSCREEN);
            int vy = Win32Native.GetSystemMetrics(Win32Native.SM_YVIRTUALSCREEN);
            int vw = Math.Max(1, Win32Native.GetSystemMetrics(Win32Native.SM_CXVIRTUALSCREEN));
            int vh = Math.Max(1, Win32Native.GetSystemMetrics(Win32Native.SM_CYVIRTUALSCREEN));

            var topLeft = new Win32Native.NativePoint { X = vx, Y = vy };
            Win32Native.ScreenToClient(_parentHostHwnd, ref topLeft);

            bool ok = Win32Native.SetWindowPos(
                hwnd,
                _insertAfterHwnd,
                topLeft.X,
                topLeft.Y,
                vw,
                vh,
                Win32Native.SWP_NOACTIVATE | Win32Native.SWP_SHOWWINDOW | Win32Native.SWP_FRAMECHANGED);

            int pushedWorkers = 0;
            if (_is24H2Progman)
            {
                IntPtr worker = IntPtr.Zero;
                for (int guard = 0; guard < 32; guard++)
                {
                    worker = Win32Native.FindWindowEx(_parentHostHwnd, worker, "WorkerW", null);
                    if (worker == IntPtr.Zero)
                    {
                        break;
                    }
                    if (worker != hwnd)
                    {
                        Win32Native.SetWindowPos(
                            worker,
                            hwnd,
                            0,
                            0,
                            0,
                            0,
                            Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE);
                        pushedWorkers++;
                    }
                }
            }

            _webView.Size = ClientSize;
            _log($"RepositionOnDesktop: client=({topLeft.X},{topLeft.Y}) phys=({vw}x{vh}) ok={ok} pushedWorkers={pushedWorkers}");
        }

        public void ConfigureMedia(
            IReadOnlyList<MonitorInfo> monitors,
            IReadOnlyList<string> paths,
            LayoutMode layoutMode,
            FitMode fitMode,
            bool muteAudio,
            double volume,
            bool startPaused,
            string solidBackgroundHex,
            LocalMediaServer mediaServer)
        {
            if (_disposed || IsDisposed)
            {
                return;
            }

            _muteAudio = muteAudio;
            _volume = Math.Clamp(volume, 0.0, 1.0);
            _isPaused = startPaused;

            RepositionOnDesktop();

            string html = BuildStageHtml(
                monitors,
                paths,
                layoutMode,
                fitMode,
                _muteAudio,
                _volume,
                _isPaused,
                solidBackgroundHex,
                mediaServer);

            _pendingHtml = html;
            if (_webViewReady && _webView.CoreWebView2 is not null)
            {
                _webView.NavigateToString(html);
            }
            else
            {
                _initTask ??= InitializeWebViewAsync();
            }
        }

        public void SetAudio(bool mute, double volume)
        {
            _muteAudio = mute;
            _volume = Math.Clamp(volume, 0.0, 1.0);
            PushPlaybackStateToScript();
        }

        public void SetPaused(bool paused)
        {
            _isPaused = paused;
            PushPlaybackStateToScript();
        }

        public void CleanupAndClose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pendingHtml = null;

            try { _settleTimer.Stop(); _settleTimer.Dispose(); } catch { }

            try
            {
                if (_webViewReady && _webView.CoreWebView2 is not null)
                {
                    _webView.NavigateToString("<html><body style='background:#09090B'></body></html>");
                }
            }
            catch
            {
            }

            try { _webView.Dispose(); } catch { }
            try { Close(); } catch { }
            try { Dispose(); } catch { }
        }

        private async Task InitializeWebViewAsync()
        {
            try
            {
                Directory.CreateDirectory(WebViewUserDataFolder);
                var options = new CoreWebView2EnvironmentOptions(
                    "--autoplay-policy=no-user-gesture-required " +
                    "--disable-background-timer-throttling " +
                    "--disable-renderer-backgrounding " +
                    "--disable-features=CalculateNativeWinOcclusion");

                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: null,
                    userDataFolder: WebViewUserDataFolder,
                    options: options);

                if (_disposed || IsDisposed)
                {
                    return;
                }

                await _webView.EnsureCoreWebView2Async(env);
                if (_disposed || IsDisposed || _webView.CoreWebView2 is null)
                {
                    return;
                }

                CoreWebView2 core = _webView.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.Settings.IsBuiltInErrorPageEnabled = false;

                core.WebMessageReceived += (_, args) =>
                {
                    try
                    {
                        string msg = args.TryGetWebMessageAsString();
                        _log("WebView2: " + msg);
                        if (msg.StartsWith("error:", StringComparison.OrdinalIgnoreCase))
                        {
                            _onError(msg["error:".Length..].Trim());
                        }
                    }
                    catch
                    {
                    }
                };

                core.NavigationCompleted += (_, args) =>
                {
                    _log($"WebView2 NavigationCompleted: success={args.IsSuccess}, status={args.WebErrorStatus}");
                    if (!args.IsSuccess)
                    {
                        _onError($"Video host navigation failed ({args.WebErrorStatus}).");
                        return;
                    }
                    PushPlaybackStateToScript();
                };

                _webViewReady = true;
                _log("WebView2 CoreWebView2 ready.");

                if (!string.IsNullOrEmpty(_pendingHtml))
                {
                    core.NavigateToString(_pendingHtml);
                }
            }
            catch (Exception ex)
            {
                _log($"WebView2 init error: {ex.Message}");
                _onError($"Video engine failed to initialize: {ex.Message}");
            }
        }

        private void PushPlaybackStateToScript()
        {
            if (_disposed || IsDisposed || !_webViewReady || _webView.CoreWebView2 is null)
            {
                return;
            }

            string muteLit = _muteAudio ? "true" : "false";
            string volLit = _volume.ToString("0.###", CultureInfo.InvariantCulture);
            string pausedLit = _isPaused ? "true" : "false";
            string script = $"if(window.__spanWallApplyState)window.__spanWallApplyState({muteLit},{volLit},{pausedLit});";

            try
            {
                _ = _webView.CoreWebView2.ExecuteScriptAsync(script);
            }
            catch
            {
            }
        }

        private static string BuildStageHtml(
            IReadOnlyList<MonitorInfo> monitors,
            IReadOnlyList<string> paths,
            LayoutMode layoutMode,
            FitMode fitMode,
            bool muteAudio,
            double volume,
            bool startPaused,
            string solidBackgroundHex,
            LocalMediaServer mediaServer)
        {
            int vx = Win32Native.GetSystemMetrics(Win32Native.SM_XVIRTUALSCREEN);
            int vy = Win32Native.GetSystemMetrics(Win32Native.SM_YVIRTUALSCREEN);
            int vw = Math.Max(1, Win32Native.GetSystemMetrics(Win32Native.SM_CXVIRTUALSCREEN));
            int vh = Math.Max(1, Win32Native.GetSystemMetrics(Win32Native.SM_CYVIRTUALSCREEN));

            string bgHex = SanitizeHexColor(solidBackgroundHex);
            string objectFit = fitMode == FitMode.FillCrop ? "cover" : "contain";

            var usedFiles = new List<string>();
            var slotsHtml = new StringBuilder();

            bool spanSingleVideo = (layoutMode is LayoutMode.SmartPhysicalSpan or LayoutMode.PixelExactSpan)
                                   && WallpaperItem.IsVideoPath(paths[0])
                                   && File.Exists(paths[0]);

            if (spanSingleVideo)
            {
                string url = mediaServer.RegisterFile(paths[0]);
                usedFiles.Add(paths[0]);
                AppendSlotHtml(slotsHtml, url, isVideo: true, isPrimaryVideo: true, 0, 0, 100, 100, fitMode, objectFit, bgHex, muteAudio);
            }
            else
            {
                bool assignedPrimaryVideo = false;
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

                    usedFiles.Add(mediaPath);
                    string url = mediaServer.RegisterFile(mediaPath);
                    bool isVid = WallpaperItem.IsVideoPath(mediaPath);
                    bool isPrimaryVid = isVid && !assignedPrimaryVideo;
                    if (isPrimaryVid)
                    {
                        assignedPrimaryVideo = true;
                    }

                    double leftPct = (m.Left - vx) * 100.0 / vw;
                    double topPct = (m.Top - vy) * 100.0 / vh;
                    double widthPct = m.Width * 100.0 / vw;
                    double heightPct = m.Height * 100.0 / vh;

                    AppendSlotHtml(
                        slotsHtml,
                        url,
                        isVid,
                        isPrimaryVid,
                        leftPct,
                        topPct,
                        widthPct,
                        heightPct,
                        fitMode,
                        objectFit,
                        bgHex,
                        muteAudio);
                }
            }

            mediaServer.ReplaceRegisteredFiles(usedFiles);

            string initMute = muteAudio ? "true" : "false";
            string initVol = volume.ToString("0.###", CultureInfo.InvariantCulture);
            string initPaused = startPaused ? "true" : "false";

            return $$"""
<!DOCTYPE html>
<html>
<head>
<meta charset="utf-8" />
<style>
  html, body {
    margin: 0;
    padding: 0;
    width: 100vw;
    height: 100vh;
    overflow: hidden;
    background: {{bgHex}};
    user-select: none;
  }
  .slot {
    position: absolute;
    overflow: hidden;
    background: {{bgHex}};
  }
  .bg-blur {
    position: absolute;
    inset: -6%;
    width: 112%;
    height: 112%;
    object-fit: cover;
    filter: blur(26px) brightness(0.55);
    pointer-events: none;
  }
  .fg-media {
    position: relative;
    z-index: 1;
    width: 100%;
    height: 100%;
    display: block;
    pointer-events: none;
  }
</style>
</head>
<body>
{{slotsHtml}}
<script>
(function() {
  var state = { mute: {{initMute}}, volume: {{initVol}}, paused: {{initPaused}} };
  function logHost(msg) {
    try {
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.postMessage(String(msg));
      }
    } catch (e) {}
  }
  function applyToAllVideos() {
    var vids = document.querySelectorAll('video');
    vids.forEach(function(v) {
      var isPrimary = v.getAttribute('data-primary') === '1';
      var shouldMute = state.mute || !isPrimary;
      v.muted = shouldMute;
      v.volume = state.volume;
      if (state.paused) {
        try { v.pause(); } catch (e) {}
      } else {
        var p = v.play();
        if (p && typeof p.catch === 'function') {
          p.catch(function() {
            v.muted = true;
            v.play().catch(function(){});
          });
        }
      }
    });
  }
  window.__spanWallApplyState = function(mute, vol, paused) {
    state.mute = !!mute;
    state.volume = Math.max(0, Math.min(1, Number(vol) || 0));
    state.paused = !!paused;
    applyToAllVideos();
  };
  document.querySelectorAll('video').forEach(function(v) {
    v.addEventListener('playing', function() {
      logHost('playing: ' + v.videoWidth + 'x' + v.videoHeight + ' primary=' + (v.getAttribute('data-primary') === '1'));
    });
    v.addEventListener('error', function() {
      var code = v.error ? v.error.code : 'unknown';
      logHost('error: HTML5 video failed (code=' + code + '). Codec may not be supported by WebView2.');
    });
  });
  applyToAllVideos();
})();
</script>
</body>
</html>
""";
        }

        private static void AppendSlotHtml(
            StringBuilder sb,
            string mediaUrl,
            bool isVideo,
            bool isPrimaryVideo,
            double leftPct,
            double topPct,
            double widthPct,
            double heightPct,
            FitMode fitMode,
            string objectFit,
            string bgHex,
            bool muteAudio)
        {
            string l = leftPct.ToString("0.####", CultureInfo.InvariantCulture);
            string t = topPct.ToString("0.####", CultureInfo.InvariantCulture);
            string w = widthPct.ToString("0.####", CultureInfo.InvariantCulture);
            string h = heightPct.ToString("0.####", CultureInfo.InvariantCulture);
            string encodedUrl = WebUtility.HtmlEncode(mediaUrl);

            sb.Append($"<div class=\"slot\" style=\"left:{l}%;top:{t}%;width:{w}%;height:{h}%;background:{bgHex};\">");
            if (isVideo)
            {
                if (fitMode == FitMode.FitBlurBackdrop)
                {
                    sb.Append($"<video class=\"bg-blur\" src=\"{encodedUrl}\" autoplay loop muted playsinline preload=\"auto\"></video>");
                }

                string primaryAttr = isPrimaryVideo ? " data-primary=\"1\"" : string.Empty;
                string mutedAttr = (muteAudio || !isPrimaryVideo) ? " muted" : string.Empty;
                sb.Append($"<video class=\"fg-media\" style=\"object-fit:{objectFit};\" src=\"{encodedUrl}\" autoplay loop playsinline preload=\"auto\"{primaryAttr}{mutedAttr}></video>");
            }
            else
            {
                if (fitMode == FitMode.FitBlurBackdrop)
                {
                    sb.Append($"<img class=\"bg-blur\" src=\"{encodedUrl}\" alt=\"\" />");
                }
                sb.Append($"<img class=\"fg-media\" style=\"object-fit:{objectFit};\" src=\"{encodedUrl}\" alt=\"\" />");
            }
            sb.AppendLine("</div>");
        }
    }
}
