using Microsoft.Win32;

namespace NewLapsGui.App;

/// <summary>
/// Reads the Windows personalization setting so the UI can follow the system app theme
/// (light/dark) at startup — no settings and no persistence, matching the tool's no-config
/// philosophy. The pure decision is separated from the registry read so the decision is
/// unit-testable without touching the registry.
/// </summary>
public static class SystemTheme
{
    /// <summary>
    /// True when the value indicates the dark apps theme. <c>AppsUseLightTheme</c> is <c>1</c> for
    /// light, <c>0</c> for dark; null/absent/any other value defaults to light (the safe default).
    /// </summary>
    public static bool IsDarkTheme(int? appsUseLightTheme) => appsUseLightTheme == 0;

    /// <summary>
    /// Reads <c>HKCU\…\Themes\Personalize\AppsUseLightTheme</c> (<c>0</c> = dark). Returns
    /// <c>null</c> on any failure (absent key/value, denied access, or a non-integer value) so the
    /// caller falls back to light. HKCU needs no elevation.
    /// </summary>
    public static int? ReadAppsUseLightTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key is null)
            {
                return null;
            }

            return key.GetValue("AppsUseLightTheme") is int value ? value : null;
        }
        catch (Exception)
        {
            // Best effort: unreadable → safe light default.
            return null;
        }
    }
}
