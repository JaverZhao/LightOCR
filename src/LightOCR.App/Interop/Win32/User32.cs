using System.Runtime.InteropServices;

namespace LightOCR.App.Interop.Win32;

internal static partial class User32
{
    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out System.Drawing.Point point);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y,
        int width, int height, uint flags);

    [DllImport("dwmapi.dll")]
    public static extern int DwmFlush();

    public const int WM_HOTKEY = 0x0312;

    public const int MOD_ALT = 0x0001;
    public const int MOD_CONTROL = 0x0002;
    public const int MOD_SHIFT = 0x0004;
    public const int MOD_WIN = 0x0008;
}
