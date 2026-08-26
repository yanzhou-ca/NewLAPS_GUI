using Microsoft.Win32;

namespace NewLapsGui.Infrastructure.RemoteDesktop;

/// <summary>
/// The mstsc per-server sign-in state in <c>HKCU\Software\Microsoft\Terminal Server
/// Client\Servers\&lt;server&gt;</c>. The RDP client only consumes a staged
/// <c>TERMSRV/&lt;server&gt;</c> credential silently (no prompt, no "Remember me" checkbox)
/// when the server's <c>UsernameHint</c> value is present — this is the same pair of state
/// items its own "Remember me" writes. Staging both makes the connect a silent sign-in;
/// removing both afterwards guarantees nothing is ever remembered (LAPS passwords rotate).
/// </summary>
internal static class TerminalServerClientState
{
    private const string ServersKeyPath = @"Software\Microsoft\Terminal Server Client\Servers";
    private const string UsernameHintValueName = "UsernameHint";

    /// <summary>Current <c>UsernameHint</c> for the server; <c>null</c> when absent.</summary>
    public static string? GetUsernameHint(string server)
    {
        using RegistryKey? servers = Registry.CurrentUser.OpenSubKey(ServersKeyPath);
        using RegistryKey? serverKey = servers?.OpenSubKey(server);
        return serverKey?.GetValue(UsernameHintValueName) as string;
    }

    /// <summary>Writes (creates or overwrites) the <c>UsernameHint</c> value for the server.</summary>
    public static void SetUsernameHint(string server, string usernameHint)
    {
        using RegistryKey servers = Registry.CurrentUser.CreateSubKey(ServersKeyPath);
        using RegistryKey serverKey = servers.CreateSubKey(server);
        serverKey.SetValue(UsernameHintValueName, usernameHint, RegistryValueKind.String);
    }

    /// <summary>
    /// Deletes the <c>UsernameHint</c> value; the server key itself is removed too when left
    /// empty, so no state survives.
    /// </summary>
    public static void DeleteUsernameHint(string server)
    {
        using RegistryKey? servers = Registry.CurrentUser.OpenSubKey(ServersKeyPath, writable: true);
        if (servers is null)
        {
            return;
        }

        using (RegistryKey? serverKey = servers.OpenSubKey(server, writable: true))
        {
            if (serverKey is null)
            {
                return;
            }

            serverKey.DeleteValue(UsernameHintValueName, throwOnMissingValue: false);
            if (serverKey.ValueCount == 0)
            {
                servers.DeleteSubKey(server, throwOnMissingSubKey: false);
            }
        }
    }
}
