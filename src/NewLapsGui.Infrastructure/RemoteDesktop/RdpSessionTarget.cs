namespace NewLapsGui.Infrastructure.RemoteDesktop;

/// <summary>
/// Pure naming helpers for staging a Remote Desktop sign-in (unit-testable without I/O):
/// the Credential Manager target the in-box RDP client looks up, the local-account form of
/// the user name, and the <c>mstsc.exe</c> arguments.
/// </summary>
internal static class RdpSessionTarget
{
    private const string TargetPrefix = "TERMSRV/";

    /// <summary>
    /// The Credential Manager target under which the RDP client (mstsc / CredSSP / NLA)
    /// looks up a stored credential for a given computer.
    /// </summary>
    public static string TargetName(string computerName) => TargetPrefix + computerName;

    /// <summary>The computer name a target name was built from (inverse of <see cref="TargetName"/>).</summary>
    public static string HostFromTargetName(string targetName) => targetName.Substring(TargetPrefix.Length);

    /// <summary>
    /// Local-account form (<c>HOST\Account</c>) so the target machine resolves the name
    /// against its own SAM instead of the domain — LAPS accounts are local accounts. This is
    /// also the only down-level form the Credential Manager accepts for Domain Password type
    /// entries (the type the RDP client consumes); <c>.\Account</c> is rejected by CredWrite.
    /// </summary>
    public static string LocalUserName(string computerName, string accountName)
        => computerName + "\\" + accountName;

    /// <summary>Command line for the in-box RDP client; the host must satisfy <see cref="IsSafeToken"/>.</summary>
    public static string MstscArguments(string computerName) => "/v:" + computerName;

    /// <summary>
    /// True when the value can travel through an unquoted command-line argument and a
    /// Credential Manager target name: non-empty and free of whitespace, quotes, and control
    /// characters.
    /// </summary>
    public static bool IsSafeToken(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c == '"')
            {
                return false;
            }
        }

        return true;
    }
}
