using System.Windows.Interop;
using Microsoft.Win32;
using SpanWall.Interop;
using Forms = System.Windows.Forms;

namespace SpanWall.Services;

/// <summary>
/// Integrates SpanWall with Windows startup registry, display hotplug events,
/// lock/sleep states, battery status, fullscreen detection, and global hotkeys.
/// </summary>
public sealed class WindowsIntegrationService : IDisposable
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "SpanWall";

    private const int HotkeyIdNext = 9001;
    private const int HotkeyIdPrev = 9002;
    private const int HotkeyIdPause = 9003;

    private readonly System.Timers.Timer _displayDebounce;
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _hotkeysRegistered;

    public bool IsSessionLocked { get; private set; }
    public bool IsSystemSuspended { get; private set; }

    public event EventHandler? DisplaySettingsChangedDebounced;
    public event EventHandler? SessionOrPowerStateChanged;
    public event EventHandler? HotkeyNextPressed;
    public event EventHandler? HotkeyPreviousPressed;
    public event EventHandler? HotkeyTogglePausePressed;

    public WindowsIntegrationService()
    {
        _displayDebounce = new System.Timers.Timer(1500) { AutoReset = false };
        _displayDebounce.Elapsed += (_, _) => DisplaySettingsChangedDebounced?.Invoke(this, EventArgs.Empty);

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    public static bool IsStartupEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(StartupValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetStartupEnabled(bool enable)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return;
            }

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(StartupValueName, $"\"{exePath}\" --minimized");
                }
            }
            else
            {
                key.DeleteValue(StartupValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
        }
    }

    public bool IsFullscreenActive() => Win32Native.IsFullscreenAppRunning();

    public bool IsOnBattery()
    {
        try
        {
            return Forms.SystemInformation.PowerStatus.PowerLineStatus == Forms.PowerLineStatus.Offline;
        }
        catch
        {
            return false;
        }
    }

    public void AttachWindowHotkeys(IntPtr hwnd, bool enable)
    {
        DetachHotkeys();
        _hwnd = hwnd;

        if (!enable || hwnd == IntPtr.Zero)
        {
            return;
        }

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProcHook);

        uint mods = Win32Native.MOD_CONTROL | Win32Native.MOD_ALT | Win32Native.MOD_NOREPEAT;
        bool ok1 = Win32Native.RegisterHotKey(hwnd, HotkeyIdNext, mods, Win32Native.VK_RIGHT);
        bool ok2 = Win32Native.RegisterHotKey(hwnd, HotkeyIdPrev, mods, Win32Native.VK_LEFT);
        bool ok3 = Win32Native.RegisterHotKey(hwnd, HotkeyIdPause, mods, Win32Native.VK_P);
        _hotkeysRegistered = ok1 || ok2 || ok3;
    }

    public void DetachHotkeys()
    {
        if (_hwnd != IntPtr.Zero && _hotkeysRegistered)
        {
            Win32Native.UnregisterHotKey(_hwnd, HotkeyIdNext);
            Win32Native.UnregisterHotKey(_hwnd, HotkeyIdPrev);
            Win32Native.UnregisterHotKey(_hwnd, HotkeyIdPause);
            _hotkeysRegistered = false;
        }

        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProcHook);
            _hwndSource = null;
        }
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Native.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            switch (id)
            {
                case HotkeyIdNext:
                    HotkeyNextPressed?.Invoke(this, EventArgs.Empty);
                    handled = true;
                    break;
                case HotkeyIdPrev:
                    HotkeyPreviousPressed?.Invoke(this, EventArgs.Empty);
                    handled = true;
                    break;
                case HotkeyIdPause:
                    HotkeyTogglePausePressed?.Invoke(this, EventArgs.Empty);
                    handled = true;
                    break;
            }
        }
        return IntPtr.Zero;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _displayDebounce.Stop();
        _displayDebounce.Start();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            IsSessionLocked = true;
            SessionOrPowerStateChanged?.Invoke(this, EventArgs.Empty);
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            IsSessionLocked = false;
            SessionOrPowerStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            IsSystemSuspended = true;
        }
        else if (e.Mode == PowerModes.Resume)
        {
            IsSystemSuspended = false;
        }
        SessionOrPowerStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        DetachHotkeys();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _displayDebounce.Dispose();
    }
}
