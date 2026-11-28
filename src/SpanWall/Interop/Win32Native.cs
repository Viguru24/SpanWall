using System.Runtime.InteropServices;

namespace SpanWall.Interop;

public static class Win32Native
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_CAPTION_COLOR = 35;

    public const int WM_HOTKEY = 0x0312;

    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_NOREPEAT = 0x4000;

    public const uint VK_LEFT = 0x25;
    public const uint VK_RIGHT = 0x27;
    public const uint VK_P = 0x50;

    public enum QueryUserNotificationState
    {
        QUNS_NOT_PRESENT = 1,
        QUNS_BUSY = 2,
        QUNS_RUNNING_D3D_FULL_SCREEN = 3,
        QUNS_PRESENTATION_MODE = 4,
        QUNS_ACCEPTS_NOTIFICATIONS = 5,
        QUNS_QUIET_TIME = 6,
        QUNS_APP = 7
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out QueryUserNotificationState pquns);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>
    /// Enables Windows 11 dark mode title bar and sets true obsidian caption color (#09090B).
    /// </summary>
    public static void ApplyObsidianTitleBar(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            int darkMode = 1;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

            // COLORREF is 0x00BBGGRR -> #09090B => R=09, G=09, B=0B => 0x000B0909
            int captionColorRef = 0x000B0909;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColorRef, sizeof(int));
        }
        catch
        {
            // Ignore on older Windows builds that lack DWMWA_CAPTION_COLOR.
        }
    }

    /// <summary>
    /// Returns true if a fullscreen Direct3D game, video, or presentation is active.
    /// </summary>
    public static bool IsFullscreenAppRunning()
    {
        try
        {
            int hr = SHQueryUserNotificationState(out QueryUserNotificationState state);
            if (hr != 0)
            {
                return false;
            }

            return state is QueryUserNotificationState.QUNS_BUSY
                or QueryUserNotificationState.QUNS_RUNNING_D3D_FULL_SCREEN
                or QueryUserNotificationState.QUNS_PRESENTATION_MODE;
        }
        catch
        {
            return false;
        }
    }
}
