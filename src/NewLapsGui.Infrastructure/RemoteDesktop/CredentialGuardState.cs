using Microsoft.Win32;

namespace NewLapsGui.Infrastructure.RemoteDesktop;

/// <summary>
/// Detects whether Windows Defender Credential Guard (VBS-isolated LSA) is running on this
/// machine. When it is, the OS refuses to delegate <em>saved</em> credentials to Remote
/// Desktop (the client shows "Windows Defender Credential Guard does not allow using saved
/// credentials"), so a silent sign-in is impossible by design and the user must enter the
/// password at the prompt.
/// </summary>
internal static class CredentialGuardState
{
    private const string HypervisorEnforcedCodeIntegrityKey =
        @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity";

    private const string LsaKey = @"SYSTEM\CurrentControlSet\Control\LSA";

    public static bool IsRunning()
    {
        using (RegistryKey? scenario = Registry.LocalMachine.OpenSubKey(HypervisorEnforcedCodeIntegrityKey))
        {
            if (scenario?.GetValue("Enabled") is int enabled && enabled == 1)
            {
                return true;
            }
        }

        using (RegistryKey? lsa = Registry.LocalMachine.OpenSubKey(LsaKey))
        {
            if (lsa?.GetValue("LsaCfgFlags") is int flags && (flags & 1) == 1)
            {
                return true;
            }
        }

        return false;
    }
}
