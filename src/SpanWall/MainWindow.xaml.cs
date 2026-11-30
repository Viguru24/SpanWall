using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using SpanWall.Interop;
using SpanWall.Models;
using SpanWall.Services;
using IOPath = System.IO.Path;

namespace SpanWall;

public partial class MainWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly IWallpaperApplier _applier;
    private readonly MonitorService _monitorService;
    private readonly ImageRenderService _renderService;
    private readonly DesktopVideoHostService _videoHostService;
    private readonly LibraryService _libraryService;
    private readonly ThumbnailService _thumbService;
    private readonly RotationEngine _rotationEngine;
    private readonly WindowsIntegrationService _windowsIntegration;
    private readonly TrayIconService _trayService;

    private readonly ObservableCollection<FolderChipItem> _folderChips = new();
    private readonly ObservableCollection<WallpaperTileItem> _filteredTiles = new();
    private readonly ObservableCollection<MonitorCalibrationItem> _calibrationItems = new();
    private readonly List<WallpaperTileItem> _allTiles = new();

    private readonly DispatcherTimer _rotationTickTimer;
    private readonly DispatcherTimer _previewDebounceTimer;
    private readonly DispatcherTimer _reapplyDebounceTimer;

    private AppSettings _settings;
    private IReadOnlyList<MonitorInfo> _monitors = Array.Empty<MonitorInfo>();
    private List<string> _previewPaths = new();
    private Dictionary<string, BitmapImage> _previewBitmaps = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _applyCts;
    private DateTime _nextRotationUtc;
    private TimeSpan _remainingBeforePause;
    private bool _isManualPaused;
    private bool _isSyncingUi = true;
    private bool _isUpdatingSelectionFromCode;
    private bool _isExiting;
    private bool _hasUnappliedPreviewEdits;
    private int _selectedMonitorIndex;

    public MainWindow(
        SettingsService settingsService,
        IWallpaperApplier applier,
        MonitorService monitorService,
        ImageRenderService renderService,
        DesktopVideoHostService videoHostService,
        LibraryService libraryService,
        ThumbnailService thumbService,
        RotationEngine rotationEngine,
        WindowsIntegrationService windowsIntegration,
        TrayIconService trayService,
        bool startMinimized)
    {
        InitializeComponent();

        _settingsService = settingsService;
        _applier = applier;
        _monitorService = monitorService;
        _renderService = renderService;
        _videoHostService = videoHostService;
        _libraryService = libraryService;
        _thumbService = thumbService;
        _rotationEngine = rotationEngine;
        _windowsIntegration = windowsIntegration;
        _trayService = trayService;

        _settings = _settingsService.Load();
        if (_settings.StartWithWindows != WindowsIntegrationService.IsStartupEnabled())
        {
            _settings.StartWithWindows = WindowsIntegrationService.IsStartupEnabled();
        }

        FolderChipsControl.ItemsSource = _folderChips;
        LibraryListBox.ItemsSource = _filteredTiles;
        MonitorCalibrationList.ItemsSource = _calibrationItems;

        _rotationTickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _rotationTickTimer.Tick += RotationTickTimer_Tick;

        _previewDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _previewDebounceTimer.Tick += async (_, _) =>
        {
            _previewDebounceTimer.Stop();
            await RenderLivePreviewAsync();
        };

        _reapplyDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _reapplyDebounceTimer.Tick += async (_, _) =>
        {
            _reapplyDebounceTimer.Stop();
            if (_hasUnappliedPreviewEdits && _previewPaths.Count > 0)
            {
                _hasUnappliedPreviewEdits = false;
                await ApplySelectionToDesktopAsync(_previewPaths, recordHistory: false);
            }
        };

        HookServiceEvents();
        SyncControlsFromSettings();
        RefreshDisplays();

        _remainingBeforePause = _settings.GetRotationInterval();
        _nextRotationUtc = DateTime.UtcNow + _remainingBeforePause;
        _rotationTickTimer.Start();

        Loaded += MainWindow_Loaded;
        SourceInitialized += MainWindow_SourceInitialized;

        _ = InitializeLibraryAsync(isStartup: true);
    }

    public void EnsureHandleCreated()
    {
        var helper = new WindowInteropHelper(this);
        helper.EnsureHandle();
        Win32Native.ApplyLightStudioTitleBar(helper.Handle);
        _windowsIntegration.AttachWindowHotkeys(helper.Handle, _settings.EnableGlobalHotkeys);
    }

    public void RestoreFromTray()
    {
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        Win32Native.ApplyLightStudioTitleBar(hwnd);
        _windowsIntegration.AttachWindowHotkeys(hwnd, _settings.EnableGlobalHotkeys);
    }

    private void MainWindow_Loaded(object? sender, RoutedEventArgs e)
    {
        DrawPreviewStage();
    }

    private void HookServiceEvents()
    {
        _libraryService.LibraryChanged += (_, _) =>
            Dispatcher.BeginInvoke(async () => await InitializeLibraryAsync(isStartup: false));

        _windowsIntegration.DisplaySettingsChangedDebounced += (_, _) =>
            Dispatcher.BeginInvoke(async () =>
            {
                RefreshDisplays();
                if (_settings.ReapplyOnDisplayChange && _rotationEngine.CurrentSelection.Count > 0)
                {
                    await ApplySelectionToDesktopAsync(_rotationEngine.CurrentSelection, recordHistory: false);
                }
                else
                {
                    await RenderLivePreviewAsync();
                }
            });

        _windowsIntegration.SessionOrPowerStateChanged += (_, _) =>
            Dispatcher.BeginInvoke(UpdateCountdownAndTrayUi);

        _windowsIntegration.HotkeyNextPressed += (_, _) =>
            Dispatcher.BeginInvoke(async () => await AdvanceWallpaperAsync());

        _windowsIntegration.HotkeyPreviousPressed += (_, _) =>
            Dispatcher.BeginInvoke(async () => await PreviousWallpaperAsync());

        _windowsIntegration.HotkeyTogglePausePressed += (_, _) =>
            Dispatcher.BeginInvoke(TogglePause);

        _trayService.OpenRequested += (_, _) => Dispatcher.BeginInvoke(RestoreFromTray);
        _trayService.NextRequested += (_, _) => Dispatcher.BeginInvoke(async () => await AdvanceWallpaperAsync());
        _trayService.PreviousRequested += (_, _) => Dispatcher.BeginInvoke(async () => await PreviousWallpaperAsync());
        _trayService.TogglePauseRequested += (_, _) => Dispatcher.BeginInvoke(TogglePause);
        _trayService.LayoutModeSelected += (_, mode) => Dispatcher.BeginInvoke(async () =>
        {
            _settings.LayoutMode = mode;
            SaveSettings();
            SyncControlsFromSettings();
            DrawPreviewStage();
            if (_rotationEngine.CurrentSelection.Count > 0)
            {
                await ApplySelectionToDesktopAsync(_rotationEngine.CurrentSelection, recordHistory: false);
            }
            else
            {
                await RenderLivePreviewAsync();
            }
        });
        _trayService.RevealCurrentRequested += (_, _) => Dispatcher.BeginInvoke(RevealCurrentWallpaperInExplorer);
        _trayService.ExitRequested += (_, _) => Dispatcher.BeginInvoke(ExitApplication);
    }

    private void SyncControlsFromSettings()
    {
        _isSyncingUi = true;
        try
        {
            LayoutAutoSmartRadio.IsChecked = _settings.LayoutMode == LayoutMode.AutoSmart;
            LayoutPerMonitorRadio.IsChecked = _settings.LayoutMode == LayoutMode.PerMonitorIndependent;
            LayoutSmartSpanRadio.IsChecked = _settings.LayoutMode == LayoutMode.SmartPhysicalSpan;
            LayoutPixelSpanRadio.IsChecked = _settings.LayoutMode == LayoutMode.PixelExactSpan;
            LayoutMirrorRadio.IsChecked = _settings.LayoutMode == LayoutMode.MirrorDuplicate;

            FitFillRadio.IsChecked = _settings.FitMode == FitMode.FillCrop;
            FitBlurRadio.IsChecked = _settings.FitMode == FitMode.FitBlurBackdrop;
            FitSolidRadio.IsChecked = _settings.FitMode == FitMode.FitSolidColor;

            BezelGapSlider.Value = _settings.BezelGapMm;
            ZoomSlider.Value = _settings.Zoom;
            HorizontalOffsetSlider.Value = _settings.GlobalHorizontalOffset;
            VerticalOffsetSlider.Value = _settings.GlobalVerticalOffset;
            UpdateFramingLabels();

            MuteVideoCheck.IsChecked = _settings.MuteVideoAudio;
            VideoVolumeSlider.Value = _settings.VideoVolume;
            VideoVolumeText.Text = $"{Math.Round(_settings.VideoVolume * 100):0}%";

            RotationEnabledCheck.IsChecked = _settings.RotationEnabled;
            IntervalValueBox.Text = _settings.IntervalValue.ToString();
            SelectComboTag(IntervalUnitCombo, _settings.IntervalUnit.ToString());
            SelectComboTag(SortOrderCombo, _settings.SortOrder.ToString());

            FavoritesOnlyCheck.IsChecked = _settings.FavoritesOnly;
            IncludeSubfoldersCheck.IsChecked = _settings.IncludeSubfolders;
            ChangeOnStartupCheck.IsChecked = _settings.ChangeOnStartup;

            StartWithWindowsCheck.IsChecked = _settings.StartWithWindows;
            MinimizeToTrayCheck.IsChecked = _settings.MinimizeToTrayOnClose;
            PauseFullscreenCheck.IsChecked = _settings.PauseWhenFullscreen;
            PauseLockedCheck.IsChecked = _settings.PauseWhenLocked;
            PauseBatteryCheck.IsChecked = _settings.PauseOnBattery;
            GlobalHotkeysCheck.IsChecked = _settings.EnableGlobalHotkeys;
            ReapplyDisplayCheck.IsChecked = _settings.ReapplyOnDisplayChange;
        }
        finally
        {
            _isSyncingUi = false;
        }

        RefreshTargetMonitorPills();
    }

    private static void SelectComboTag(ComboBox combo, string tag)
    {
        foreach (object item in combo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private void RefreshDisplays()
    {
        _monitors = _monitorService.DetectMonitors(_settings.MonitorVerticalOffsetsMm);

        _calibrationItems.Clear();
        foreach (MonitorInfo m in _monitors)
        {
            _settings.MonitorVerticalOffsetsMm.TryGetValue(m.DevicePath, out double mm);
            _calibrationItems.Add(new MonitorCalibrationItem
            {
                Monitor = m,
                VerticalOffsetMm = mm
            });
        }

        if (_monitors.Count == 0)
        {
            _selectedMonitorIndex = 0;
            MonitorSummaryText.Text = "No active monitors detected";
        }
        else
        {
            _selectedMonitorIndex = Math.Clamp(_selectedMonitorIndex, 0, _monitors.Count - 1);
            string summary = $"{_monitors.Count} Display{(_monitors.Count == 1 ? "" : "s")} · " +
                             string.Join(" + ", _monitors.Select(m => $"{m.FriendlyName} ({m.ResolutionLabel})"));
            MonitorSummaryText.Text = summary;
        }

        RefreshTargetMonitorPills();
        DrawPreviewStage();
    }

    private async Task InitializeLibraryAsync(bool isStartup)
    {
        _libraryService.UpdateWatchers(_settings.Folders, _settings.IncludeSubfolders);
        IReadOnlyList<WallpaperItem> scanned = await _libraryService.ScanFoldersAsync(
            _settings.Folders,
            _settings.IncludeSubfolders,
            _settings.FavoritePaths,
            _settings.ExcludedPaths);

        _allTiles.Clear();
        foreach (WallpaperItem item in scanned)
        {
            _allTiles.Add(new WallpaperTileItem
            {
                Source = item,
                IsFavorite = item.IsFavorite
            });
        }

        RebuildFolderChips();
        _rotationEngine.UpdateLibrary(
            scanned,
            _settings.SortOrder,
            _settings.FavoritesOnly,
            _settings.ExcludedPaths,
            _settings.FavoritePaths);

        if (_settings.LastAppliedPaths.Count > 0)
        {
            List<string> existingLast = _settings.LastAppliedPaths.Where(File.Exists).ToList();
            if (existingLast.Count > 0)
            {
                _rotationEngine.SeedInitialSelection(existingLast);
                _previewPaths = existingLast;
            }
        }

        if (_previewPaths.Count == 0 && _allTiles.Count > 0)
        {
            WallpaperTileItem? initial = _allTiles.FirstOrDefault(t => !t.Source.IsExcluded);
            if (initial is not null)
            {
                _previewPaths = BuildSelectionForSinglePick(initial.FilePath);
            }
        }

        ApplyLibraryFilter();
        MarkActiveAndPreviewTiles();

        if (isStartup && _settings.ChangeOnStartup && _rotationEngine.EligibleCount > 0)
        {
            await AdvanceWallpaperAsync();
        }
        else
        {
            // Re-attach live video layer if the user's last active wallpaper was a video.
            if (isStartup && _previewPaths.Any(WallpaperItem.IsVideoPath) && _monitors.Count > 0)
            {
                LayoutMode effectiveStartup = ImageRenderService.ResolveEffectiveLayoutMode(
                    _settings.LayoutMode,
                    _previewPaths[0],
                    _monitors.Count);
                _videoHostService.ApplyVideoLayout(
                    _monitors,
                    _previewPaths,
                    effectiveStartup,
                    _settings.FitMode,
                    _settings.MuteVideoAudio,
                    _settings.VideoVolume,
                    _settings.SolidBackgroundHex);
            }
            await RenderLivePreviewAsync();
        }

        UpdateCountdownAndTrayUi();
    }

    private IEnumerable<string> GetEligibleLibraryPaths() =>
        _allTiles
            .Where(t => !_settings.ExcludedPaths.Contains(t.FilePath))
            .Select(t => t.FilePath);

    private List<string> BuildSelectionForSinglePick(string chosenPath, int? monitorIndexOverride = null)
    {
        LayoutMode effective = ImageRenderService.ResolveEffectiveLayoutMode(_settings.LayoutMode, chosenPath, _monitors.Count);
        if (!monitorIndexOverride.HasValue && (effective != LayoutMode.PerMonitorIndependent || _monitors.Count <= 1))
        {
            return new List<string> { chosenPath };
        }

        int targetIndex = monitorIndexOverride ?? _selectedMonitorIndex;
        return MonitorSelectionHelper.BuildPerMonitorSelection(
            _previewPaths,
            chosenPath,
            targetIndex,
            _monitors.Count,
            GetEligibleLibraryPaths());
    }

    private void RefreshTargetMonitorPills()
    {
        TargetMonitorSelectorPanel.Children.Clear();

        if (_monitors.Count <= 1)
        {
            TargetMonitorSelectorPanel.Visibility = Visibility.Collapsed;
            SwapMonitorsButton.Visibility = Visibility.Collapsed;
            return;
        }

        _selectedMonitorIndex = Math.Clamp(_selectedMonitorIndex, 0, _monitors.Count - 1);
        TargetMonitorSelectorPanel.Visibility = Visibility.Visible;

        TargetMonitorSelectorPanel.Children.Add(new TextBlock
        {
            Text = "ASSIGN TO:",
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)FindResource("TextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });

        var pillStyle = (Style)FindResource("PillRadioStyle");
        for (int i = 0; i < _monitors.Count; i++)
        {
            MonitorInfo mon = _monitors[i];
            int capturedIdx = i;
            var rb = new RadioButton
            {
                GroupName = "TargetMonitorGroup",
                Style = pillStyle,
                Content = $"Display {mon.Index + 1}",
                IsChecked = i == _selectedMonitorIndex,
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11,
                Margin = new Thickness(0, 0, 4, 0),
                ToolTip = $"Target Display {mon.Index + 1} · {mon.FriendlyName} ({mon.ResolutionLabel}) — then click any wallpaper below"
            };
            rb.Click += (_, _) =>
            {
                if (!_isSyncingUi)
                {
                    SelectTargetMonitor(capturedIdx, autoSwitchToPerMonitor: true);
                }
            };
            TargetMonitorSelectorPanel.Children.Add(rb);
        }

        SwapMonitorsButton.Visibility =
            _settings.LayoutMode is LayoutMode.PerMonitorIndependent or LayoutMode.AutoSmart
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private async void SelectTargetMonitor(int monitorIndex, bool autoSwitchToPerMonitor)
    {
        if (_monitors.Count == 0)
        {
            return;
        }

        int clamped = Math.Clamp(monitorIndex, 0, _monitors.Count - 1);
        bool targetChanged = _selectedMonitorIndex != clamped;
        _selectedMonitorIndex = clamped;

        bool layoutSwitched = false;
        if (autoSwitchToPerMonitor && _monitors.Count > 1)
        {
            bool currentlySpanning = _settings.LayoutMode is LayoutMode.SmartPhysicalSpan or LayoutMode.PixelExactSpan or LayoutMode.MirrorDuplicate;
            if (!currentlySpanning && _settings.LayoutMode == LayoutMode.AutoSmart && _previewPaths.Count > 0)
            {
                currentlySpanning = ImageRenderService.ResolveEffectiveLayoutMode(
                    _settings.LayoutMode,
                    _previewPaths[0],
                    _monitors.Count) != LayoutMode.PerMonitorIndependent;
            }

            if (currentlySpanning)
            {
                _settings.LayoutMode = LayoutMode.PerMonitorIndependent;
                SaveSettings();
                SyncControlsFromSettings();
                layoutSwitched = true;
            }

            if (_previewPaths.Count > 0 && _previewPaths.Count < _monitors.Count)
            {
                _previewPaths = MonitorSelectionHelper.BuildPerMonitorSelection(
                    _previewPaths,
                    _previewPaths[0],
                    targetMonitorIndex: 0,
                    _monitors.Count,
                    GetEligibleLibraryPaths());
                layoutSwitched = true;
            }
        }

        _isUpdatingSelectionFromCode = true;
        try
        {
            LibraryListBox.SelectedItem = null;
        }
        finally
        {
            _isUpdatingSelectionFromCode = false;
        }

        RefreshTargetMonitorPills();
        MarkActiveAndPreviewTiles();
        DrawPreviewStage();

        if (layoutSwitched || targetChanged)
        {
            await RenderLivePreviewAsync();
        }
    }

    private void RebuildFolderChips()
    {
        _folderChips.Clear();
        foreach (string folder in _settings.Folders)
        {
            int count = _allTiles.Count(t => t.FilePath.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
            _folderChips.Add(new FolderChipItem
            {
                FolderPath = folder,
                ImageCount = count
            });
        }
    }

    private void ApplyLibraryFilter()
    {
        bool favOnly = FilterFavRadio.IsChecked == true;
        bool imagesOnly = FilterImagesRadio.IsChecked == true;
        bool videosOnly = FilterVideosRadio.IsChecked == true;
        string query = SearchBox.Text?.Trim() ?? string.Empty;

        IEnumerable<WallpaperTileItem> visible = _allTiles
            .Where(t => !_settings.ExcludedPaths.Contains(t.FilePath))
            .Where(t => !favOnly || t.IsFavorite)
            .Where(t => !imagesOnly || !t.IsVideo)
            .Where(t => !videosOnly || t.IsVideo);

        if (!string.IsNullOrEmpty(query))
        {
            visible = visible.Where(t =>
                t.FileName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                t.AspectLabel.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                t.ResolutionLabel.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        List<WallpaperTileItem> ordered = _settings.SortOrder switch
        {
            SortOrder.NameAscending => visible.OrderBy(t => t.FileName, StringComparer.OrdinalIgnoreCase).ToList(),
            SortOrder.DateNewestFirst => visible.OrderByDescending(t => t.LastWriteUtc).ToList(),
            SortOrder.DateOldestFirst => visible.OrderBy(t => t.LastWriteUtc).ToList(),
            _ => visible.OrderByDescending(t => t.IsActive).ThenByDescending(t => t.LastWriteUtc).ToList()
        };

        _filteredTiles.Clear();
        foreach (WallpaperTileItem tile in ordered)
        {
            _filteredTiles.Add(tile);
        }

        int totalActive = _allTiles.Count(t => !_settings.ExcludedPaths.Contains(t.FilePath));
        LibraryCountText.Text = $"{_filteredTiles.Count} of {totalActive} item{(totalActive == 1 ? "" : "s")}";
        EmptyLibraryOverlay.Visibility = totalActive == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MarkActiveAndPreviewTiles()
    {
        var activeSet = new HashSet<string>(_settings.LastAppliedPaths, StringComparer.OrdinalIgnoreCase);
        var previewSet = new HashSet<string>(_previewPaths, StringComparer.OrdinalIgnoreCase);

        bool perMonitorActive = _monitors.Count > 1 && _settings.LastAppliedPaths.Count > 0 &&
            ImageRenderService.ResolveEffectiveLayoutMode(_settings.LayoutMode, _settings.LastAppliedPaths[0], _monitors.Count) == LayoutMode.PerMonitorIndependent;
        bool perMonitorPreview = _monitors.Count > 1 && _previewPaths.Count > 0 &&
            ImageRenderService.ResolveEffectiveLayoutMode(_settings.LayoutMode, _previewPaths[0], _monitors.Count) == LayoutMode.PerMonitorIndependent;

        foreach (WallpaperTileItem tile in _allTiles)
        {
            tile.IsActive = activeSet.Contains(tile.FilePath);
            tile.ActiveBadgeText = tile.IsActive
                ? MonitorSelectionHelper.FormatActiveMonitorBadge(tile.FilePath, _settings.LastAppliedPaths, _monitors.Count, perMonitorActive)
                : "ACTIVE";

            tile.IsSelectedForPreview = previewSet.Contains(tile.FilePath);

            if (!tile.IsSelectedForPreview)
            {
                tile.PreviewBadgeText = string.Empty;
            }
            else if (perMonitorPreview)
            {
                var unappliedDisplays = new List<int>();
                for (int i = 0; i < _monitors.Count; i++)
                {
                    string previewAssigned = _previewPaths[i % _previewPaths.Count];
                    if (!previewAssigned.Equals(tile.FilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    bool alreadyActiveOnThisMonitor = _settings.LastAppliedPaths.Count > 0 &&
                        _settings.LastAppliedPaths[i % _settings.LastAppliedPaths.Count].Equals(tile.FilePath, StringComparison.OrdinalIgnoreCase);
                    if (!alreadyActiveOnThisMonitor)
                    {
                        unappliedDisplays.Add(i + 1);
                    }
                }

                tile.PreviewBadgeText = unappliedDisplays.Count > 0
                    ? "PREVIEW · D" + string.Join(" & ", unappliedDisplays)
                    : string.Empty;
            }
            else
            {
                tile.PreviewBadgeText = !tile.IsActive ? "PREVIEW" : string.Empty;
            }
        }

        if (_settings.LastAppliedPaths.Count > 0)
        {
            string names = (_monitors.Count > 1 && perMonitorActive)
                ? string.Join("  +  ", _monitors.Select((m, idx) => $"D{m.Index + 1}: {IOPath.GetFileName(_settings.LastAppliedPaths[idx % _settings.LastAppliedPaths.Count])}"))
                : string.Join("  +  ", _settings.LastAppliedPaths.Select(IOPath.GetFileName));
            string prefix = _videoHostService.IsVideoActive ? "RTX Video Active: " : "Desktop Active: ";
            ActiveWallpaperSummaryText.Text = prefix + names;
        }
        else if (_previewPaths.Count > 0)
        {
            string names = (_monitors.Count > 1 && perMonitorPreview)
                ? string.Join("  +  ", _monitors.Select((m, idx) => $"D{m.Index + 1}: {IOPath.GetFileName(_previewPaths[idx % _previewPaths.Count])}"))
                : string.Join("  +  ", _previewPaths.Select(IOPath.GetFileName));
            ActiveWallpaperSummaryText.Text = $"Previewing: {names} (click Apply to Desktop)";
        }
        else
        {
            ActiveWallpaperSummaryText.Text = "No wallpaper selected yet — add a folder or drop images & videos here";
        }
    }

    private List<string> ResolveStaticImagePathsForRender(IReadOnlyList<string> mediaPaths)
    {
        var resolved = new List<string>(mediaPaths.Count);
        foreach (string p in mediaPaths)
        {
            if (WallpaperItem.IsVideoPath(p))
            {
                DateTime utc = File.Exists(p) ? File.GetLastWriteTimeUtc(p) : DateTime.UtcNow;
                resolved.Add(_thumbService.GetOrCreateVideoFramePath(p, utc));
            }
            else
            {
                resolved.Add(p);
            }
        }
        return resolved;
    }

    private async Task RenderLivePreviewAsync()
    {
        _previewCts?.Cancel();
        _previewCts = new CancellationTokenSource();
        CancellationToken ct = _previewCts.Token;

        if (_monitors.Count == 0 || _previewPaths.Count == 0)
        {
            _previewBitmaps.Clear();
            PreviewEmptyHint.Visibility = Visibility.Visible;
            PreviewSourceLabel.Text = string.Empty;
            DrawPreviewStage();
            return;
        }

        PreviewEmptyHint.Visibility = Visibility.Collapsed;
        LayoutMode effectiveForLabel = ImageRenderService.ResolveEffectiveLayoutMode(
            _settings.LayoutMode,
            _previewPaths[0],
            _monitors.Count);
        PreviewSourceLabel.Text = (_monitors.Count > 1 && _previewPaths.Count > 1 && effectiveForLabel == LayoutMode.PerMonitorIndependent)
            ? string.Join("  ·  ", _monitors.Select((m, idx) => $"D{m.Index + 1}: {IOPath.GetFileName(_previewPaths[idx % _previewPaths.Count])}"))
            : string.Join("  ·  ", _previewPaths.Select(IOPath.GetFileName));

        List<string> staticPaths = await Task.Run(() => ResolveStaticImagePathsForRender(_previewPaths), ct);

        var req = new RenderRequest(
            _monitors,
            staticPaths,
            _settings.LayoutMode,
            _settings.FitMode,
            _settings.SolidBackgroundHex,
            _settings.BezelGapMm,
            _settings.GlobalHorizontalOffset,
            _settings.GlobalVerticalOffset,
            _settings.Zoom,
            _settings.MonitorVerticalOffsetsMm,
            _settingsService.CacheDirectory);

        try
        {
            IReadOnlyDictionary<string, byte[]> slices = await _renderService.RenderPreviewSlicesAsync(req, 640, ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            var nextBitmaps = new Dictionary<string, BitmapImage>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in slices)
            {
                using var ms = new MemoryStream(kvp.Value);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                nextBitmaps[kvp.Key] = bmp;
            }

            _previewBitmaps = nextBitmaps;
            DrawPreviewStage();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void DrawPreviewStage()
    {
        PreviewCanvas.Children.Clear();
        double cw = PreviewCanvas.ActualWidth;
        double ch = PreviewCanvas.ActualHeight;
        if (cw < 40 || ch < 40 || _monitors.Count == 0)
        {
            return;
        }

        LayoutMode visualMode = _settings.LayoutMode is LayoutMode.PerMonitorIndependent or LayoutMode.MirrorDuplicate or LayoutMode.AutoSmart
            ? LayoutMode.SmartPhysicalSpan
            : _settings.LayoutMode;

        VirtualLayout layout = SpanGeometryEngine.ComputeVirtualLayout(
            _monitors,
            visualMode,
            _settings.BezelGapMm,
            _settings.MonitorVerticalOffsetsMm);

        const double pad = 20.0;
        double availW = Math.Max(20, cw - pad * 2);
        double availH = Math.Max(20, ch - pad * 2);

        double scale = Math.Min(
            availW / Math.Max(0.001, layout.TotalCanvas.Width),
            availH / Math.Max(0.001, layout.TotalCanvas.Height));

        double totalDrawW = layout.TotalCanvas.Width * scale;
        double totalDrawH = layout.TotalCanvas.Height * scale;
        double originX = (cw - totalDrawW) * 0.5;
        double originY = (ch - totalDrawH) * 0.5;

        // Clean metallic gold horizon alignment guide across both screens
        var guideLine = new Line
        {
            X1 = Math.Max(12, originX - 10),
            X2 = Math.Min(cw - 12, originX + totalDrawW + 10),
            Y1 = ch * 0.5,
            Y2 = ch * 0.5,
            Stroke = new SolidColorBrush(Color.FromArgb(140, 212, 175, 55)),
            StrokeThickness = 1.2,
            StrokeDashArray = new DoubleCollection { 4, 4 }
        };
        PreviewCanvas.Children.Add(guideLine);

        for (int idx = 0; idx < layout.Monitors.Count; idx++)
        {
            MonitorCanvasRect mc = layout.Monitors[idx];
            double x = originX + mc.CanvasRect.X * scale;
            double y = originY + mc.CanvasRect.Y * scale;
            double w = Math.Max(40, mc.CanvasRect.Width * scale);
            double h = Math.Max(30, mc.CanvasRect.Height * scale);

            var innerGrid = new Grid();

            if (_previewBitmaps.TryGetValue(mc.Monitor.DevicePath, out BitmapImage? bmp))
            {
                innerGrid.Children.Add(new Image
                {
                    Source = bmp,
                    Stretch = Stretch.Fill
                });
            }

            // Top-left display badge (clean frosted white pill)
            var topBadge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(232, 255, 255, 255)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(6),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top
            };
            var topRow = new StackPanel { Orientation = Orientation.Horizontal };
            if (mc.Monitor.IsPrimary)
            {
                topRow.Children.Add(new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = (Brush)FindResource("GoldBrightBrush"),
                    Margin = new Thickness(0, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            topRow.Children.Add(new TextBlock
            {
                Text = $"{mc.Monitor.Index + 1} · {mc.Monitor.FriendlyName}",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            });
            topBadge.Child = topRow;
            innerGrid.Children.Add(topBadge);

            // Video badge if this monitor has a video assigned
            LayoutMode effectivePreviewMode = _previewPaths.Count > 0
                ? ImageRenderService.ResolveEffectiveLayoutMode(_settings.LayoutMode, _previewPaths[0], _monitors.Count)
                : _settings.LayoutMode;
            string assignedForMonitor = _previewPaths.Count == 0
                ? string.Empty
                : effectivePreviewMode == LayoutMode.PerMonitorIndependent
                    ? _previewPaths[idx % _previewPaths.Count]
                    : _previewPaths[0];
            bool monHasVideo = !string.IsNullOrEmpty(assignedForMonitor) && WallpaperItem.IsVideoPath(assignedForMonitor);
            if (monHasVideo)
            {
                var vidPill = new Border
                {
                    Background = (Brush)FindResource("GoldBrightBrush"),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 2, 6, 2),
                    Margin = new Thickness(6),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Child = new TextBlock
                    {
                        Text = "▶ RTX VIDEO",
                        FontSize = 9.5,
                        FontWeight = FontWeights.Bold,
                        Foreground = Brushes.White
                    }
                };
                innerGrid.Children.Add(vidPill);
            }

            bool showPerMonitorTarget = _monitors.Count > 1
                && _settings.LayoutMode is LayoutMode.PerMonitorIndependent or LayoutMode.AutoSmart;
            bool isTargetMonitor = showPerMonitorTarget && idx == _selectedMonitorIndex;

            if (showPerMonitorTarget)
            {
                var targetHint = new Border
                {
                    Background = isTargetMonitor
                        ? (Brush)FindResource("GoldBrightBrush")
                        : new SolidColorBrush(Color.FromArgb(232, 255, 255, 255)),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 2, 6, 2),
                    Margin = new Thickness(6),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Child = new TextBlock
                    {
                        Text = isTargetMonitor ? "● TARGET · CLICK BELOW" : "Click to edit",
                        FontSize = 9.5,
                        FontWeight = isTargetMonitor ? FontWeights.Bold : FontWeights.Medium,
                        Foreground = isTargetMonitor ? Brushes.White : (Brush)FindResource("TextSecondaryBrush")
                    }
                };
                innerGrid.Children.Add(targetHint);
            }

            // Bottom-right specs pill
            var specBadge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(232, 255, 255, 255)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(6),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom
            };
            specBadge.Child = new TextBlock
            {
                Text = $"{mc.Monitor.ResolutionLabel} · {mc.Monitor.PhysicalSizeLabel}",
                FontSize = 10,
                Foreground = (Brush)FindResource("TextSecondaryBrush")
            };
            innerGrid.Children.Add(specBadge);

            Brush frameBorderBrush = isTargetMonitor
                ? (Brush)FindResource("GoldBrightBrush")
                : mc.Monitor.IsPrimary
                    ? (Brush)FindResource("EmeraldPrimaryBrush")
                    : (Brush)FindResource("ObsidianBorderStrongBrush");
            double frameThickness = isTargetMonitor ? 2.8 : (mc.Monitor.IsPrimary ? 2 : 1.2);

            var frame = new Border
            {
                Width = w,
                Height = h,
                Background = Brushes.White,
                BorderBrush = frameBorderBrush,
                BorderThickness = new Thickness(frameThickness),
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                Child = innerGrid
            };

            if (_monitors.Count > 1)
            {
                int capturedIdx = idx;
                frame.Cursor = Cursors.Hand;
                frame.ToolTip = $"Click to select Display {mc.Monitor.Index + 1} ({mc.Monitor.FriendlyName}) — then click any image or video below";
                frame.MouseLeftButtonDown += (_, _) => SelectTargetMonitor(capturedIdx, autoSwitchToPerMonitor: true);
            }

            Canvas.SetLeft(frame, x);
            Canvas.SetTop(frame, y);
            PreviewCanvas.Children.Add(frame);
        }

        if (_settings.BezelGapMm > 0 && layout.Monitors.Count >= 2 && visualMode == LayoutMode.SmartPhysicalSpan)
        {
            RectF leftRect = layout.Monitors[0].CanvasRect;
            RectF rightRect = layout.Monitors[1].CanvasRect;
            double gapCenterX = originX + ((leftRect.Right + rightRect.X) * 0.5) * scale;
            var gapPill = new Border
            {
                Background = Brushes.White,
                BorderBrush = (Brush)FindResource("GoldBrightBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                Child = new TextBlock
                {
                    Text = $"{_settings.BezelGapMm:0} mm gap",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)FindResource("AmberAccentBrush")
                }
            };
            gapPill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(gapPill, gapCenterX - gapPill.DesiredSize.Width * 0.5);
            Canvas.SetTop(gapPill, Math.Max(4, originY - 12));
            PreviewCanvas.Children.Add(gapPill);
        }
    }

    private async Task ApplySelectionToDesktopAsync(IReadOnlyList<string> paths, bool recordHistory = true)
    {
        if (paths.Count == 0 || _monitors.Count == 0)
        {
            return;
        }

        _applyCts?.Cancel();
        _applyCts = new CancellationTokenSource();
        CancellationToken ct = _applyCts.Token;

        try
        {
            if (recordHistory)
            {
                _rotationEngine.SelectExplicit(paths);
            }

            _previewPaths = paths.ToList();
            _settings.LastAppliedPaths = paths.ToList();
            SaveSettings();

            bool hasVideo = paths.Any(WallpaperItem.IsVideoPath);

            if (hasVideo)
            {
                // Avoid calling IDesktopWallpaper.SetWallpaper right before video playback:
                // Windows Explorer's wallpaper fade animation recreates/raises WorkerW over the video layer.
                LayoutMode effective = ImageRenderService.ResolveEffectiveLayoutMode(_settings.LayoutMode, paths[0], _monitors.Count);
                _videoHostService.ApplyVideoLayout(
                    _monitors,
                    paths,
                    effective,
                    _settings.FitMode,
                    _settings.MuteVideoAudio,
                    _settings.VideoVolume,
                    _settings.SolidBackgroundHex);
            }
            else
            {
                _videoHostService.StopAndClose();

                List<string> staticBackdropPaths = await Task.Run(() => ResolveStaticImagePathsForRender(paths), ct);
                var req = new RenderRequest(
                    _monitors,
                    staticBackdropPaths,
                    _settings.LayoutMode,
                    _settings.FitMode,
                    _settings.SolidBackgroundHex,
                    _settings.BezelGapMm,
                    _settings.GlobalHorizontalOffset,
                    _settings.GlobalVerticalOffset,
                    _settings.Zoom,
                    _settings.MonitorVerticalOffsetsMm,
                    _settingsService.CacheDirectory);

                IReadOnlyDictionary<string, string> renderedFiles = await _renderService.RenderWallpapersAsync(req, ct);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                if (renderedFiles.Count > 0)
                {
                    _applier.ApplyPerMonitorWallpapers(renderedFiles);
                }
            }

            MarkActiveAndPreviewTiles();
            if (hasVideo && !string.IsNullOrWhiteSpace(_videoHostService.LastError))
            {
                ActiveWallpaperSummaryText.Text = _videoHostService.LastError;
            }
            ResetCountdown();
            await RenderLivePreviewAsync();
            UpdateCountdownAndTrayUi();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ActiveWallpaperSummaryText.Text = $"Apply failed: {ex.Message}";
        }
    }

    private async Task AdvanceWallpaperAsync()
    {
        if (_rotationEngine.EligibleCount == 0)
        {
            return;
        }

        int count = _settings.LayoutMode is LayoutMode.PerMonitorIndependent or LayoutMode.AutoSmart
            ? Math.Max(1, _monitors.Count)
            : 1;
        IReadOnlyList<string> next = _rotationEngine.Next(count);
        if (next.Count > 0)
        {
            await ApplySelectionToDesktopAsync(next, recordHistory: false);
        }
    }

    private async Task PreviousWallpaperAsync()
    {
        if (!_rotationEngine.CanGoPrevious)
        {
            return;
        }

        IReadOnlyList<string> prev = _rotationEngine.Previous();
        if (prev.Count > 0)
        {
            await ApplySelectionToDesktopAsync(prev, recordHistory: false);
        }
    }

    private void TogglePause()
    {
        if (!_isManualPaused)
        {
            _remainingBeforePause = MaxZero(_nextRotationUtc - DateTime.UtcNow);
            _isManualPaused = true;
        }
        else
        {
            _isManualPaused = false;
            _nextRotationUtc = DateTime.UtcNow + (_remainingBeforePause > TimeSpan.FromSeconds(1)
                ? _remainingBeforePause
                : _settings.GetRotationInterval());
        }

        UpdateCountdownAndTrayUi();
    }

    private void ResetCountdown()
    {
        TimeSpan interval = _settings.GetRotationInterval();
        _remainingBeforePause = interval;
        _nextRotationUtc = DateTime.UtcNow + interval;
    }

    private async void RotationTickTimer_Tick(object? sender, EventArgs e)
    {
        bool fullscreen = _windowsIntegration.IsFullscreenActive();
        bool locked = _windowsIntegration.IsSessionLocked;
        bool onBattery = _windowsIntegration.IsOnBattery();
        bool suspended = _windowsIntegration.IsSystemSuspended;

        // Auto-pause GPU video decode to 0% load whenever a fullscreen game/app, lock screen, or battery guard triggers.
        bool shouldPauseGpuVideo = suspended
            || (_settings.PauseWhenFullscreen && fullscreen)
            || (_settings.PauseWhenLocked && locked)
            || (_settings.PauseOnBattery && onBattery);
        _videoHostService.SetPaused(shouldPauseGpuVideo);

        PauseReason reason = RotationEngine.EvaluatePauseReason(
            _settings,
            _rotationEngine.EligibleCount,
            _isManualPaused,
            fullscreen,
            locked,
            onBattery,
            suspended);

        if (reason != PauseReason.None)
        {
            _nextRotationUtc = DateTime.UtcNow + _remainingBeforePause;
            UpdateCountdownAndTrayUi(reason);
            return;
        }

        TimeSpan remaining = _nextRotationUtc - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            ResetCountdown();
            await AdvanceWallpaperAsync();
            return;
        }

        _remainingBeforePause = remaining;
        UpdateCountdownAndTrayUi(PauseReason.None);
    }

    private void UpdateCountdownAndTrayUi()
    {
        PauseReason reason = RotationEngine.EvaluatePauseReason(
            _settings,
            _rotationEngine.EligibleCount,
            _isManualPaused,
            _windowsIntegration.IsFullscreenActive(),
            _windowsIntegration.IsSessionLocked,
            _windowsIntegration.IsOnBattery(),
            _windowsIntegration.IsSystemSuspended);
        UpdateCountdownAndTrayUi(reason);
    }

    private void UpdateCountdownAndTrayUi(PauseReason reason)
    {
        string text;
        bool pausedVisual = reason != PauseReason.None;

        switch (reason)
        {
            case PauseReason.Disabled:
                text = "Timer Off";
                break;
            case PauseReason.EmptyPool:
                text = "Add Media";
                break;
            case PauseReason.ManualPause:
                text = "Paused";
                break;
            case PauseReason.FullscreenApp:
                text = "Paused · Fullscreen";
                break;
            case PauseReason.WorkstationLocked:
                text = "Paused · Locked";
                break;
            case PauseReason.OnBattery:
                text = "Paused · Battery";
                break;
            case PauseReason.SystemSuspended:
                text = "Paused · Sleep";
                break;
            default:
                TimeSpan rem = MaxZero(_nextRotationUtc - DateTime.UtcNow);
                text = rem.TotalHours >= 1
                    ? $"Next in {(int)rem.TotalHours}:{rem.Minutes:D2}:{rem.Seconds:D2}"
                    : $"Next in {rem.Minutes:D2}:{rem.Seconds:D2}";
                break;
        }

        CountdownText.Text = text;
        StatusDot.Fill = (Brush)FindResource(pausedVisual ? "GoldBrightBrush" : "GoldChampagneBrush");
        PauseButton.Content = _isManualPaused ? "▶ Resume" : "❚❚ Pause";
        PreviousButton.IsEnabled = _rotationEngine.CanGoPrevious;
        NextButton.IsEnabled = _rotationEngine.EligibleCount > 0;
        ApplyButton.IsEnabled = _previewPaths.Count > 0 && _monitors.Count > 0;

        string currentName = _settings.LastAppliedPaths.Count > 0
            ? IOPath.GetFileName(_settings.LastAppliedPaths[0])
            : "None";
        _trayService.UpdateState(
            $"Wallpaper · {text}",
            $"Wallpaper · {text} · {currentName}",
            _isManualPaused,
            _settings.LayoutMode);
    }

    private static TimeSpan MaxZero(TimeSpan t) => t < TimeSpan.Zero ? TimeSpan.Zero : t;

    private void UpdateFramingLabels()
    {
        BezelGapText.Text = $"{_settings.BezelGapMm:0} mm";
        ZoomText.Text = $"{_settings.Zoom:0.00}×";
        HorizontalOffsetText.Text = $"{_settings.GlobalHorizontalOffset * 100:+0;-0;0}%";
        VerticalOffsetText.Text = $"{_settings.GlobalVerticalOffset * 100:+0;-0;0}%";
    }

    private void SaveSettings() => _settingsService.Save(_settings);

    // --- Event Handlers ---

    private async void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_previewPaths.Count > 0)
        {
            await ApplySelectionToDesktopAsync(_previewPaths);
        }
    }

    private async void NextButton_Click(object sender, RoutedEventArgs e) => await AdvanceWallpaperAsync();

    private async void PreviousButton_Click(object sender, RoutedEventArgs e) => await PreviousWallpaperAsync();

    private void PauseButton_Click(object sender, RoutedEventArgs e) => TogglePause();

    private void ResetFramingButton_Click(object sender, RoutedEventArgs e)
    {
        _isSyncingUi = true;
        try
        {
            _settings.BezelGapMm = 0;
            _settings.Zoom = 1.0;
            _settings.GlobalHorizontalOffset = 0;
            _settings.GlobalVerticalOffset = 0;
            BezelGapSlider.Value = 0;
            ZoomSlider.Value = 1.0;
            HorizontalOffsetSlider.Value = 0;
            VerticalOffsetSlider.Value = 0;
            UpdateFramingLabels();
        }
        finally
        {
            _isSyncingUi = false;
        }

        SaveSettings();
        DrawPreviewStage();
        SchedulePreviewAndLiveReapply();
    }

    private void LayoutModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi || !IsInitialized) return;

        if (LayoutAutoSmartRadio.IsChecked == true) _settings.LayoutMode = LayoutMode.AutoSmart;
        else if (LayoutPerMonitorRadio.IsChecked == true) _settings.LayoutMode = LayoutMode.PerMonitorIndependent;
        else if (LayoutSmartSpanRadio.IsChecked == true) _settings.LayoutMode = LayoutMode.SmartPhysicalSpan;
        else if (LayoutPixelSpanRadio.IsChecked == true) _settings.LayoutMode = LayoutMode.PixelExactSpan;
        else if (LayoutMirrorRadio.IsChecked == true) _settings.LayoutMode = LayoutMode.MirrorDuplicate;

        if (_monitors.Count > 1 && _previewPaths.Count == 1 &&
            ImageRenderService.ResolveEffectiveLayoutMode(_settings.LayoutMode, _previewPaths[0], _monitors.Count) == LayoutMode.PerMonitorIndependent)
        {
            _previewPaths = MonitorSelectionHelper.BuildPerMonitorSelection(
                _previewPaths,
                _previewPaths[0],
                targetMonitorIndex: 0,
                _monitors.Count,
                GetEligibleLibraryPaths());
        }

        SaveSettings();
        RefreshTargetMonitorPills();
        MarkActiveAndPreviewTiles();
        DrawPreviewStage();
        SchedulePreviewAndLiveReapply();
    }

    private void FitModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi || !IsInitialized) return;

        if (FitFillRadio.IsChecked == true) _settings.FitMode = FitMode.FillCrop;
        else if (FitBlurRadio.IsChecked == true) _settings.FitMode = FitMode.FitBlurBackdrop;
        else if (FitSolidRadio.IsChecked == true) _settings.FitMode = FitMode.FitSolidColor;

        SaveSettings();
        SchedulePreviewAndLiveReapply();
    }

    private void FramingSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncingUi || !IsInitialized) return;

        _settings.BezelGapMm = BezelGapSlider.Value;
        _settings.Zoom = ZoomSlider.Value;
        _settings.GlobalHorizontalOffset = HorizontalOffsetSlider.Value;
        _settings.GlobalVerticalOffset = VerticalOffsetSlider.Value;
        UpdateFramingLabels();
        SaveSettings();
        DrawPreviewStage();
        SchedulePreviewAndLiveReapply();
    }

    private void VideoSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi || !IsInitialized) return;

        _settings.MuteVideoAudio = MuteVideoCheck.IsChecked == true;
        SaveSettings();
        _videoHostService.UpdateAudio(_settings.MuteVideoAudio, _settings.VideoVolume);
    }

    private void VideoVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncingUi || !IsInitialized) return;

        _settings.VideoVolume = VideoVolumeSlider.Value;
        VideoVolumeText.Text = $"{Math.Round(_settings.VideoVolume * 100):0}%";
        SaveSettings();
        _videoHostService.UpdateAudio(_settings.MuteVideoAudio, _settings.VideoVolume);
    }

    private void MonitorOffsetSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncingUi || !IsInitialized) return;

        bool changed = false;
        foreach (MonitorCalibrationItem item in _calibrationItems)
        {
            _settings.MonitorVerticalOffsetsMm.TryGetValue(item.DevicePath, out double prev);
            if (Math.Abs(prev - item.VerticalOffsetMm) > 0.05)
            {
                _settings.MonitorVerticalOffsetsMm[item.DevicePath] = item.VerticalOffsetMm;
                changed = true;
            }
        }

        if (!changed) return;
        SaveSettings();
        DrawPreviewStage();
        SchedulePreviewAndLiveReapply();
    }

    private void SchedulePreviewAndLiveReapply()
    {
        _previewDebounceTimer.Stop();
        _previewDebounceTimer.Start();

        if (_settings.LastAppliedPaths.Count > 0 &&
            _previewPaths.SequenceEqual(_settings.LastAppliedPaths, StringComparer.OrdinalIgnoreCase))
        {
            _hasUnappliedPreviewEdits = true;
            _reapplyDebounceTimer.Stop();
            _reapplyDebounceTimer.Start();
        }
    }

    private void PreviewCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawPreviewStage();

    private async void AddFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Wallpaper Folder(s)",
            Multiselect = true
        };

        if (dialog.ShowDialog(this) == true && dialog.FolderNames.Length > 0)
        {
            await AddFoldersAndScanAsync(dialog.FolderNames);
        }
    }

    private async void CreateSamplesButton_Click(object sender, RoutedEventArgs e)
    {
        CreateSamplesButton.IsEnabled = false;
        try
        {
            IReadOnlyList<string> samples = await ImageRenderService.GenerateSamplePanoramasAsync(_settingsService.SamplesDirectory);
            await AddFoldersAndScanAsync(new[] { _settingsService.SamplesDirectory });

            if (samples.Count > 0)
            {
                _previewPaths = new List<string> { samples[0] };
                MarkActiveAndPreviewTiles();
                await RenderLivePreviewAsync();
            }
        }
        finally
        {
            CreateSamplesButton.IsEnabled = true;
        }
    }

    private async Task AddFoldersAndScanAsync(IEnumerable<string> folders)
    {
        bool changed = false;
        foreach (string folder in folders)
        {
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder) &&
                !_settings.Folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
            {
                _settings.Folders.Add(folder);
                changed = true;
            }
        }

        if (changed)
        {
            SaveSettings();
        }
        await InitializeLibraryAsync(isStartup: false);
    }

    private async void RemoveFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            _settings.Folders.RemoveAll(f => f.Equals(path, StringComparison.OrdinalIgnoreCase));
            SaveSettings();
            await InitializeLibraryAsync(isStartup: false);
        }
    }

    private async void RescanButton_Click(object sender, RoutedEventArgs e) => await InitializeLibraryAsync(isStartup: false);

    private void LibraryFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyLibraryFilter();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyLibraryFilter();
    }

    private async void ThumbnailTile_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WallpaperTileItem tile } && tile.Thumbnail is null)
        {
            BitmapImage? thumb = await _thumbService.GetThumbnailAsync(tile.FilePath, tile.LastWriteUtc);
            if (thumb is not null)
            {
                tile.Thumbnail = thumb;
            }
        }
    }

    private async void SwapMonitorsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_monitors.Count < 2 || _previewPaths.Count < 2)
        {
            return;
        }

        _previewPaths = MonitorSelectionHelper.SwapMonitors(_previewPaths, _monitors.Count);
        MarkActiveAndPreviewTiles();
        await RenderLivePreviewAsync();
        UpdateCountdownAndTrayUi();

        if (_settings.LastAppliedPaths.Count > 0)
        {
            await ApplySelectionToDesktopAsync(_previewPaths);
        }
    }

    private async void LibraryListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingSelectionFromCode)
        {
            return;
        }

        if (LibraryListBox.SelectedItem is WallpaperTileItem tile)
        {
            _previewPaths = BuildSelectionForSinglePick(tile.FilePath);
            MarkActiveAndPreviewTiles();
            await RenderLivePreviewAsync();
            UpdateCountdownAndTrayUi();
        }
    }

    private async void LibraryListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LibraryListBox.SelectedItem is WallpaperTileItem tile)
        {
            await ApplySelectionToDesktopAsync(BuildSelectionForSinglePick(tile.FilePath));
        }
    }

    private void TileBorder_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Border { ContextMenu: ContextMenu menu, DataContext: WallpaperTileItem tile })
        {
            return;
        }

        menu.Items.Clear();

        if (_monitors.Count > 1)
        {
            for (int i = 0; i < _monitors.Count; i++)
            {
                MonitorInfo mon = _monitors[i];
                int capturedIdx = i;
                var perMonItem = new MenuItem { Header = $"Set on Display {mon.Index + 1} · {mon.FriendlyName}" };
                perMonItem.Click += async (_, _) =>
                {
                    LayoutMode resolved = ImageRenderService.ResolveEffectiveLayoutMode(_settings.LayoutMode, tile.FilePath, _monitors.Count);
                    if (_settings.LayoutMode != LayoutMode.PerMonitorIndependent && resolved != LayoutMode.PerMonitorIndependent)
                    {
                        _settings.LayoutMode = LayoutMode.PerMonitorIndependent;
                        SaveSettings();
                        SyncControlsFromSettings();
                    }
                    else if (_settings.LayoutMode is LayoutMode.SmartPhysicalSpan or LayoutMode.PixelExactSpan or LayoutMode.MirrorDuplicate)
                    {
                        _settings.LayoutMode = LayoutMode.PerMonitorIndependent;
                        SaveSettings();
                        SyncControlsFromSettings();
                    }

                    _selectedMonitorIndex = capturedIdx;
                    RefreshTargetMonitorPills();
                    await ApplySelectionToDesktopAsync(BuildSelectionForSinglePick(tile.FilePath, capturedIdx));
                };
                menu.Items.Add(perMonItem);
            }

            var allDisplaysItem = new MenuItem { Header = "Set on All Displays" };
            allDisplaysItem.Click += async (_, _) =>
            {
                if (_settings.LayoutMode is LayoutMode.SmartPhysicalSpan or LayoutMode.PixelExactSpan)
                {
                    _settings.LayoutMode = LayoutMode.PerMonitorIndependent;
                    SaveSettings();
                    SyncControlsFromSettings();
                }

                await ApplySelectionToDesktopAsync(MonitorSelectionHelper.BuildAllMonitorsSelection(tile.FilePath, _monitors.Count));
            };
            menu.Items.Add(allDisplaysItem);
            menu.Items.Add(new Separator());
        }

        var applyItem = new MenuItem { Header = "Apply to Desktop Now" };
        applyItem.Click += TileContextApply_Click;
        menu.Items.Add(applyItem);

        var favItem = new MenuItem { Header = tile.IsFavorite ? "Remove from Favorites" : "Toggle Favorite" };
        favItem.Click += TileContextFavorite_Click;
        menu.Items.Add(favItem);

        var excludeItem = new MenuItem { Header = "Exclude from Rotation" };
        excludeItem.Click += TileContextExclude_Click;
        menu.Items.Add(excludeItem);

        menu.Items.Add(new Separator());

        var revealItem = new MenuItem { Header = "Show in Explorer" };
        revealItem.Click += TileContextReveal_Click;
        menu.Items.Add(revealItem);
    }

    private void TileFavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: WallpaperTileItem tile })
        {
            ToggleTileFavorite(tile);
        }
    }

    private void TileExcludeButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: WallpaperTileItem tile })
        {
            ExcludeTile(tile);
        }
    }

    private async void TileContextApply_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextTile(sender) is WallpaperTileItem tile)
        {
            await ApplySelectionToDesktopAsync(BuildSelectionForSinglePick(tile.FilePath));
        }
    }

    private void TileContextFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextTile(sender) is WallpaperTileItem tile)
        {
            ToggleTileFavorite(tile);
        }
    }

    private void TileContextExclude_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextTile(sender) is WallpaperTileItem tile)
        {
            ExcludeTile(tile);
        }
    }

    private void TileContextReveal_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextTile(sender) is WallpaperTileItem tile && File.Exists(tile.FilePath))
        {
            try { Process.Start("explorer.exe", $"/select,\"{tile.FilePath}\""); } catch { }
        }
    }

    private static WallpaperTileItem? GetContextTile(object sender)
    {
        if (sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement fe } })
        {
            return fe.DataContext as WallpaperTileItem;
        }
        return null;
    }

    private void ToggleTileFavorite(WallpaperTileItem tile)
    {
        bool next = !tile.IsFavorite;
        tile.IsFavorite = next;
        if (next) _settings.FavoritePaths.Add(tile.FilePath);
        else _settings.FavoritePaths.Remove(tile.FilePath);

        SaveSettings();
        UpdateRotationPool();
        ApplyLibraryFilter();
    }

    private void ExcludeTile(WallpaperTileItem tile)
    {
        tile.Source.IsExcluded = true;
        _settings.ExcludedPaths.Add(tile.FilePath);
        SaveSettings();
        UpdateRotationPool();
        RebuildFolderChips();
        ApplyLibraryFilter();
    }

    private void UpdateRotationPool()
    {
        _rotationEngine.UpdateLibrary(
            _allTiles.Select(t => t.Source).ToList(),
            _settings.SortOrder,
            _settings.FavoritesOnly,
            _settings.ExcludedPaths,
            _settings.FavoritePaths);
        UpdateCountdownAndTrayUi();
    }

    private void IntervalPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string raw })
        {
            string[] parts = raw.Split(':');
            if (parts.Length == 2 && int.TryParse(parts[0], out int val) && Enum.TryParse<IntervalUnit>(parts[1], out IntervalUnit unit))
            {
                _isSyncingUi = true;
                _settings.IntervalValue = val;
                _settings.IntervalUnit = unit;
                IntervalValueBox.Text = val.ToString();
                SelectComboTag(IntervalUnitCombo, unit.ToString());
                _isSyncingUi = false;

                SaveSettings();
                ResetCountdown();
                UpdateCountdownAndTrayUi();
            }
        }
    }

    private void IntervalValueBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitIntervalFromBox();
        }
    }

    private void IntervalValueBox_Changed(object sender, RoutedEventArgs e) => CommitIntervalFromBox();

    private void CommitIntervalFromBox()
    {
        if (_isSyncingUi) return;

        if (int.TryParse(IntervalValueBox.Text, out int val) && val >= 1)
        {
            _settings.IntervalValue = val;
            SaveSettings();
            ResetCountdown();
            UpdateCountdownAndTrayUi();
        }
        else
        {
            IntervalValueBox.Text = _settings.IntervalValue.ToString();
        }
    }

    private void IntervalCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingUi) return;

        if (IntervalUnitCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
            Enum.TryParse<IntervalUnit>(tag, out IntervalUnit unit))
        {
            _settings.IntervalUnit = unit;
            SaveSettings();
            ResetCountdown();
            UpdateCountdownAndTrayUi();
        }
    }

    private void SortOrderCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingUi) return;

        if (SortOrderCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
            Enum.TryParse<SortOrder>(tag, out SortOrder order))
        {
            _settings.SortOrder = order;
            SaveSettings();
            UpdateRotationPool();
            ApplyLibraryFilter();
        }
    }

    private void SettingsCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi) return;

        _settings.RotationEnabled = RotationEnabledCheck.IsChecked == true;
        _settings.FavoritesOnly = FavoritesOnlyCheck.IsChecked == true;
        _settings.ChangeOnStartup = ChangeOnStartupCheck.IsChecked == true;
        _settings.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
        _settings.MinimizeToTrayOnClose = MinimizeToTrayCheck.IsChecked == true;
        _settings.PauseWhenFullscreen = PauseFullscreenCheck.IsChecked == true;
        _settings.PauseWhenLocked = PauseLockedCheck.IsChecked == true;
        _settings.PauseOnBattery = PauseBatteryCheck.IsChecked == true;
        _settings.ReapplyOnDisplayChange = ReapplyDisplayCheck.IsChecked == true;

        WindowsIntegrationService.SetStartupEnabled(_settings.StartWithWindows);
        SaveSettings();
        UpdateRotationPool();
    }

    private async void IncludeSubfolders_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi) return;
        _settings.IncludeSubfolders = IncludeSubfoldersCheck.IsChecked == true;
        SaveSettings();
        await InitializeLibraryAsync(isStartup: false);
    }

    private void HotkeysCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi) return;
        _settings.EnableGlobalHotkeys = GlobalHotkeysCheck.IsChecked == true;
        SaveSettings();

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        _windowsIntegration.AttachWindowHotkeys(hwnd, _settings.EnableGlobalHotkeys);
    }

    private async void RefreshDisplaysButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshDisplays();
        await RenderLivePreviewAsync();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] paths)
        {
            return;
        }

        var foldersToAdd = new List<string>();
        string? directFile = null;

        foreach (string p in paths)
        {
            if (Directory.Exists(p))
            {
                foldersToAdd.Add(p);
            }
            else if (File.Exists(p) && LibraryService.SupportedExtensions.Contains(IOPath.GetExtension(p)))
            {
                directFile ??= p;
                string? parent = IOPath.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(parent))
                {
                    foldersToAdd.Add(parent);
                }
            }
        }

        await AddFoldersAndScanAsync(foldersToAdd);

        if (directFile is not null)
        {
            _previewPaths = BuildSelectionForSinglePick(directFile);
            MarkActiveAndPreviewTiles();
            await RenderLivePreviewAsync();
        }
    }

    private void RevealCurrentWallpaperInExplorer()
    {
        string? path = _settings.LastAppliedPaths.FirstOrDefault(File.Exists)
            ?? _previewPaths.FirstOrDefault(File.Exists);
        if (!string.IsNullOrEmpty(path))
        {
            try { Process.Start("explorer.exe", $"/select,\"{path}\""); } catch { }
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExiting && _settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        CleanupAndShutdown();
    }

    private void ExitApplication()
    {
        _isExiting = true;
        CleanupAndShutdown();
        Application.Current.Shutdown();
    }

    private void CleanupAndShutdown()
    {
        _rotationTickTimer.Stop();
        _previewDebounceTimer.Stop();
        _reapplyDebounceTimer.Stop();
        _previewCts?.Cancel();
        _applyCts?.Cancel();
        _videoHostService.Dispose();
        _windowsIntegration.Dispose();
        _libraryService.Dispose();
        _trayService.Dispose();
    }
}
