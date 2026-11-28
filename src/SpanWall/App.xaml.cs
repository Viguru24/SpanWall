using System.Windows;
using SpanWall.Interop;
using SpanWall.Services;

namespace SpanWall;

public partial class App : Application
{
    private const string MutexName = "SpanWall_SingleInstance_Mutex_v1";
    private const string ShowEventName = "SpanWall_ShowWindow_Event_v1";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private RegisteredWaitHandle? _waitRegistration;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using EventWaitHandle existing = EventWaitHandle.OpenExisting(ShowEventName);
                existing.Set();
            }
            catch
            {
            }
            Shutdown();
            return;
        }

        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _waitRegistration = ThreadPool.RegisterWaitForSingleObject(
            _showWindowEvent,
            (_, _) => Dispatcher.BeginInvoke(() => _mainWindow?.RestoreFromTray()),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        var settingsService = new SettingsService();
        var applier = new WindowsWallpaperApplier();
        var monitorService = new MonitorService(applier);
        var renderService = new ImageRenderService();
        var libraryService = new LibraryService();
        var thumbService = new ThumbnailService(settingsService.ThumbnailsDirectory);
        var rotationEngine = new RotationEngine();
        var windowsIntegration = new WindowsIntegrationService();
        var trayService = new TrayIconService();

        _mainWindow = new MainWindow(
            settingsService,
            applier,
            monitorService,
            renderService,
            libraryService,
            thumbService,
            rotationEngine,
            windowsIntegration,
            trayService,
            startMinimized);

        MainWindow = _mainWindow;

        if (!startMinimized)
        {
            _mainWindow.Show();
        }
        else
        {
            // Force HWND creation while remaining hidden so global hotkeys work even when launched minimized.
            _mainWindow.EnsureHandleCreated();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _waitRegistration?.Unregister(null);
        _showWindowEvent?.Dispose();
        if (_singleInstanceMutex is not null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _singleInstanceMutex.Dispose();
        }
        base.OnExit(e);
    }
}
