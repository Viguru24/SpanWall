using System.Drawing.Drawing2D;
using SpanWall.Interop;
using SpanWall.Models;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace SpanWall.Services;

/// <summary>
/// Manages the Windows notification area (system tray) icon and clean White, Blue &amp; Gold context menu.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Drawing.Icon _trayIcon;
    private readonly IntPtr _trayIconHandle;

    private readonly Forms.ToolStripMenuItem _statusItem;
    private readonly Forms.ToolStripMenuItem _pauseResumeItem;
    private readonly Dictionary<LayoutMode, Forms.ToolStripMenuItem> _layoutItems = new();

    public event EventHandler? OpenRequested;
    public event EventHandler? NextRequested;
    public event EventHandler? PreviousRequested;
    public event EventHandler? TogglePauseRequested;
    public event EventHandler<LayoutMode>? LayoutModeSelected;
    public event EventHandler? RevealCurrentRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService()
    {
        (_trayIcon, _trayIconHandle) = CreateCleanTrayIcon();

        var menu = new Forms.ContextMenuStrip
        {
            Renderer = new LightBlueGoldToolStripRenderer(),
            BackColor = Drawing.Color.White,
            ForeColor = Drawing.Color.FromArgb(24, 24, 27),
            ShowImageMargin = true
        };

        _statusItem = new Forms.ToolStripMenuItem("SpanWall · Ready")
        {
            Enabled = false,
            ForeColor = Drawing.Color.FromArgb(30, 64, 175)
        };
        menu.Items.Add(_statusItem);
        menu.Items.Add(new Forms.ToolStripSeparator());

        var nextItem = new Forms.ToolStripMenuItem("Next Wallpaper   Ctrl+Alt+→");
        nextItem.Click += (_, _) => NextRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(nextItem);

        var prevItem = new Forms.ToolStripMenuItem("Previous Wallpaper   Ctrl+Alt+←");
        prevItem.Click += (_, _) => PreviousRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(prevItem);

        _pauseResumeItem = new Forms.ToolStripMenuItem("Pause Rotation   Ctrl+Alt+P");
        _pauseResumeItem.Click += (_, _) => TogglePauseRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(_pauseResumeItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var layoutSub = new Forms.ToolStripMenuItem("Layout Mode");
        AddLayoutOption(layoutSub, LayoutMode.AutoSmart, "Auto Smart (Panoramas Span, 16:9 Per-Screen)");
        AddLayoutOption(layoutSub, LayoutMode.PerMonitorIndependent, "Per-Monitor Independent");
        AddLayoutOption(layoutSub, LayoutMode.SmartPhysicalSpan, "Smart Physical Span");
        AddLayoutOption(layoutSub, LayoutMode.PixelExactSpan, "Pixel Exact Span");
        AddLayoutOption(layoutSub, LayoutMode.MirrorDuplicate, "Mirror / Duplicate");
        menu.Items.Add(layoutSub);

        var revealItem = new Forms.ToolStripMenuItem("Open Current Media in Explorer");
        revealItem.Click += (_, _) => RevealCurrentRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(revealItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var openItem = new Forms.ToolStripMenuItem("Open Wallpaper")
        {
            Font = new Drawing.Font("Segoe UI", 9f, Drawing.FontStyle.Bold)
        };
        openItem.Click += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(openItem);

        var exitItem = new Forms.ToolStripMenuItem("Exit");
        exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(exitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "Wallpaper · Multi-Monitor & Video Studio",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateState(string statusText, string tooltipText, bool isPaused, LayoutMode activeMode)
    {
        _statusItem.Text = statusText;
        _pauseResumeItem.Text = isPaused ? "Resume Rotation   Ctrl+Alt+P" : "Pause Rotation   Ctrl+Alt+P";

        foreach (var kvp in _layoutItems)
        {
            kvp.Value.Checked = kvp.Key == activeMode;
        }

        string safeTip = tooltipText.Length > 120 ? tooltipText[..120] + "…" : tooltipText;
        _notifyIcon.Text = safeTip;
    }

    private void AddLayoutOption(Forms.ToolStripMenuItem parent, LayoutMode mode, string label)
    {
        var item = new Forms.ToolStripMenuItem(label);
        item.Click += (_, _) => LayoutModeSelected?.Invoke(this, mode);
        _layoutItems[mode] = item;
        parent.DropDownItems.Add(item);
    }

    private static (Drawing.Icon Icon, IntPtr Handle) CreateCleanTrayIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (Drawing.Graphics g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);

            using var bgBrush = new LinearGradientBrush(
                new Drawing.RectangleF(1.5f, 1.5f, 29f, 29f),
                Drawing.Color.FromArgb(37, 99, 235),
                Drawing.Color.FromArgb(30, 58, 138),
                45f);
            using var borderPen = new Drawing.Pen(Drawing.Color.FromArgb(212, 175, 55), 2.0f);
            using var whitePen = new Drawing.Pen(Drawing.Color.White, 1.4f);
            using var screenLeft = new Drawing.SolidBrush(Drawing.Color.FromArgb(30, 64, 175));
            using var screenRight = new Drawing.SolidBrush(Drawing.Color.FromArgb(59, 130, 246));
            using var goldBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(212, 175, 55));

            using (GraphicsPath path = CreateRoundedRect(new Drawing.RectangleF(1.5f, 1.5f, 29f, 29f), 7f))
            {
                g.FillPath(bgBrush, path);
                g.DrawPath(borderPen, path);
            }

            g.FillRectangle(screenLeft, 5, 9, 10, 12);
            g.DrawRectangle(whitePen, 5, 9, 10, 12);
            g.FillRectangle(screenRight, 17, 9, 10, 12);
            g.DrawRectangle(whitePen, 17, 9, 10, 12);
            g.FillEllipse(goldBrush, 20.5f, 11f, 3.8f, 3.8f);
            g.FillPolygon(goldBrush, new[]
            {
                new Drawing.PointF(5.5f, 20.5f),
                new Drawing.PointF(12f, 14.5f),
                new Drawing.PointF(17f, 17.5f),
                new Drawing.PointF(21.5f, 14f),
                new Drawing.PointF(26.5f, 20.5f)
            });
        }

        IntPtr hIcon = bmp.GetHicon();
        return (Drawing.Icon.FromHandle(hIcon), hIcon);
    }

    private static GraphicsPath CreateRoundedRect(Drawing.RectangleF bounds, float radius)
    {
        float d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _trayIcon.Dispose();
        if (_trayIconHandle != IntPtr.Zero)
        {
            Win32Native.DestroyIcon(_trayIconHandle);
        }
    }

    private sealed class LightBlueGoldToolStripRenderer : Forms.ToolStripProfessionalRenderer
    {
        public LightBlueGoldToolStripRenderer() : base(new LightBlueGoldColorTable()) { }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled
                ? Drawing.Color.FromArgb(24, 24, 27)
                : Drawing.Color.FromArgb(30, 64, 175);
            base.OnRenderItemText(e);
        }
    }

    private sealed class LightBlueGoldColorTable : Forms.ProfessionalColorTable
    {
        private static readonly Drawing.Color Bg = Drawing.Color.White;
        private static readonly Drawing.Color Hover = Drawing.Color.FromArgb(239, 246, 255);
        private static readonly Drawing.Color Border = Drawing.Color.FromArgb(216, 226, 238);
        private static readonly Drawing.Color Blue = Drawing.Color.FromArgb(37, 99, 235);
        private static readonly Drawing.Color GoldTint = Drawing.Color.FromArgb(253, 248, 230);

        public override Drawing.Color ToolStripDropDownBackground => Bg;
        public override Drawing.Color ImageMarginGradientBegin => Bg;
        public override Drawing.Color ImageMarginGradientMiddle => Bg;
        public override Drawing.Color ImageMarginGradientEnd => Bg;
        public override Drawing.Color MenuBorder => Border;
        public override Drawing.Color MenuItemBorder => Blue;
        public override Drawing.Color MenuItemSelected => Hover;
        public override Drawing.Color MenuItemSelectedGradientBegin => Hover;
        public override Drawing.Color MenuItemSelectedGradientEnd => Hover;
        public override Drawing.Color SeparatorDark => Border;
        public override Drawing.Color SeparatorLight => Border;
        public override Drawing.Color CheckBackground => GoldTint;
        public override Drawing.Color CheckSelectedBackground => GoldTint;
    }
}
