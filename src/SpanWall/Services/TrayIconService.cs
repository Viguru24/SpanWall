using System.Drawing.Drawing2D;
using SpanWall.Interop;
using SpanWall.Models;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace SpanWall.Services;

/// <summary>
/// Manages the Windows notification area (system tray) icon and dark obsidian context menu.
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
        (_trayIcon, _trayIconHandle) = CreateDualMonitorTrayIcon();

        var menu = new Forms.ContextMenuStrip
        {
            Renderer = new ObsidianToolStripRenderer(),
            BackColor = Drawing.Color.FromArgb(18, 18, 21),
            ForeColor = Drawing.Color.FromArgb(244, 244, 245),
            ShowImageMargin = true
        };

        _statusItem = new Forms.ToolStripMenuItem("SpanWall · Ready")
        {
            Enabled = false,
            ForeColor = Drawing.Color.FromArgb(52, 211, 153)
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
        AddLayoutOption(layoutSub, LayoutMode.SmartPhysicalSpan, "Smart Physical Span");
        AddLayoutOption(layoutSub, LayoutMode.PixelExactSpan, "Pixel Exact Span");
        AddLayoutOption(layoutSub, LayoutMode.PerMonitorIndependent, "Per-Monitor Independent");
        AddLayoutOption(layoutSub, LayoutMode.MirrorDuplicate, "Mirror / Duplicate");
        menu.Items.Add(layoutSub);

        var revealItem = new Forms.ToolStripMenuItem("Open Current Image in Explorer");
        revealItem.Click += (_, _) => RevealCurrentRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(revealItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var openItem = new Forms.ToolStripMenuItem("Open SpanWall")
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
            Text = "SpanWall · Multi-Monitor Wallpapers",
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

        // NotifyIcon.Text has a strict 127-char limit in Win32.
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

    private static (Drawing.Icon Icon, IntPtr Handle) CreateDualMonitorTrayIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (Drawing.Graphics g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);

            using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(9, 9, 11));
            using var borderPen = new Drawing.Pen(Drawing.Color.FromArgb(63, 63, 70), 1.5f);
            using var emeraldBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(16, 185, 129));
            using var tealBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(52, 211, 153));

            // Obsidian rounded badge
            using (var path = CreateRoundedRect(new Drawing.RectangleF(1, 1, 30, 30), 7))
            {
                g.FillPath(bgBrush, path);
                g.DrawPath(borderPen, path);
            }

            // Dual spanned screens motif
            g.FillRectangle(emeraldBrush, 5, 9, 10, 14);
            g.FillRectangle(tealBrush, 17, 10, 10, 12);

            // Span horizon bar connecting across screens
            using var highlight = new Drawing.SolidBrush(Drawing.Color.FromArgb(244, 244, 245));
            g.FillRectangle(highlight, 5, 15, 22, 2);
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

    private sealed class ObsidianToolStripRenderer : Forms.ToolStripProfessionalRenderer
    {
        public ObsidianToolStripRenderer() : base(new ObsidianColorTable()) { }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled
                ? Drawing.Color.FromArgb(244, 244, 245)
                : Drawing.Color.FromArgb(52, 211, 153);
            base.OnRenderItemText(e);
        }
    }

    private sealed class ObsidianColorTable : Forms.ProfessionalColorTable
    {
        private static readonly Drawing.Color Bg = Drawing.Color.FromArgb(18, 18, 21);
        private static readonly Drawing.Color Hover = Drawing.Color.FromArgb(39, 39, 42);
        private static readonly Drawing.Color Border = Drawing.Color.FromArgb(63, 63, 70);
        private static readonly Drawing.Color Emerald = Drawing.Color.FromArgb(16, 185, 129);

        public override Drawing.Color ToolStripDropDownBackground => Bg;
        public override Drawing.Color ImageMarginGradientBegin => Bg;
        public override Drawing.Color ImageMarginGradientMiddle => Bg;
        public override Drawing.Color ImageMarginGradientEnd => Bg;
        public override Drawing.Color MenuBorder => Border;
        public override Drawing.Color MenuItemBorder => Emerald;
        public override Drawing.Color MenuItemSelected => Hover;
        public override Drawing.Color MenuItemSelectedGradientBegin => Hover;
        public override Drawing.Color MenuItemSelectedGradientEnd => Hover;
        public override Drawing.Color SeparatorDark => Border;
        public override Drawing.Color SeparatorLight => Border;
        public override Drawing.Color CheckBackground => Drawing.Color.FromArgb(6, 78, 59);
        public override Drawing.Color CheckSelectedBackground => Emerald;
    }
}
