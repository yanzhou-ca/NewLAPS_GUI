using System;
using System.Runtime.InteropServices;

namespace NewLapsGui.App;

/// <summary>
/// Applies Win11-era DWM window treatments — a theme-matched title bar and the Mica backdrop
/// material — degrading gracefully on older Windows where the attributes are ignored. Both are
/// cosmetic and never affect behavior; a failed attribute call simply leaves the default look.
/// </summary>
internal static class WindowBackdrop
{
    /// <summary>First Windows 11 build.</summary>
    private const int Windows11Build = 22000;

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    // DWM_SYSTEMBACKDROP_TYPE: MAINWINDOW = Mica.
    private const int DWMSBT_MAINWINDOW = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>True when the given OS build is Windows 11 or later.</summary>
    public static bool IsWindows11(int build) => build >= Windows11Build;

    /// <summary>Colors the title bar to match the app theme (Win10 1903+ / Win11; a no-op earlier).</summary>
    public static void ApplyTitleBarTheme(IntPtr hwnd, bool dark)
    {
        int value = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, Marshal.SizeOf<int>());
    }

    /// <summary>
    /// Enables the Mica backdrop material (Win11 only). Returns true when applied so the caller
    /// can make the client area transparent and let the material show; on older Windows the
    /// attribute is ignored and the caller keeps its solid fill.
    /// </summary>
    public static bool TryEnableMica(IntPtr hwnd)
    {
        if (!IsWindows11(Environment.OSVersion.Version.Build))
        {
            return false;
        }

        int value = DWMSBT_MAINWINDOW;
        return DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref value, Marshal.SizeOf<int>()) == 0;
    }
}
