using System;
using System.Runtime.InteropServices;

namespace NewLapsGui.App;

/// <summary>
/// Applies Win11-era DWM window treatments — a theme-matched title bar and the Mica backdrop
/// material — degrading gracefully on older Windows where the attributes are ignored.
/// </summary>
internal static class WindowBackdrop
{
    private const int Windows11Build = 22000;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_MAINWINDOW = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    public static bool IsWindows11(int build) => build >= Windows11Build;

    public static void ApplyTitleBarTheme(IntPtr hwnd, bool dark)
    {
        int value = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, Marshal.SizeOf<int>());
    }

    /// <summary>
    /// Enables Win11 Mica backdrop properly for WPF: extends the DWM glass frame across the
    /// client area before requesting DWMSBT_MAINWINDOW so the client area renders true Mica
    /// (or Win11's #202020/#F3F3F3 fallback when transparency is off) instead of opaque #000000.
    /// </summary>
    public static bool TryEnableMica(IntPtr hwnd)
    {
        if (!IsWindows11(Environment.OSVersion.Version.Build))
        {
            return false;
        }

        var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        if (DwmExtendFrameIntoClientArea(hwnd, ref margins) != 0)
        {
            return false;
        }

        int value = DWMSBT_MAINWINDOW;
        return DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref value, Marshal.SizeOf<int>()) == 0;
    }
}
