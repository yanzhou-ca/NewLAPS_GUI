using NewLapsGui.Core;

namespace NewLapsGui.App;

/// <summary>
/// Maps <see cref="LapsErrorCode"/> values to the English status-line strings catalogued in
/// proposal §10. This is a presentation concern (design §8.5); Core/Infrastructure never
/// build user-facing text.
/// </summary>
public static class StatusMessages
{
    public static string Get(LapsErrorCode code) => code switch
    {
        LapsErrorCode.None => "Ready.",
        LapsErrorCode.NotDomainJoined =>
            "This computer is not joined to a domain, so the tool cannot operate.",
        LapsErrorCode.DomainControllerUnreachable =>
            "Could not contact a domain controller. Check the network connection and try again.",
        LapsErrorCode.ComputerNotFound =>
            "No computer with that name was found in the current domain.",
        LapsErrorCode.NoLapsPassword =>
            "This computer has no Legacy or Windows LAPS password stored. The LAPS policy may not have applied to this computer yet.",
        LapsErrorCode.LapsPasswordNotVisible =>
            "This computer has a LAPS expiration time but no readable password. You may lack permission to read it, or the password may have been removed.",
        LapsErrorCode.ReadAccessDenied =>
            "You do not have permission to read this computer's LAPS password.",
        LapsErrorCode.NotAuthorizedDecryptor =>
            "You are not authorized to decrypt this computer's encrypted password.",
        LapsErrorCode.DecryptionFailed =>
            "The encrypted password could not be decrypted.",
        LapsErrorCode.RotateAccessDenied =>
            "You do not have permission to expire this computer's password.",
        LapsErrorCode.LapsToolingUnavailable =>
            "The Windows LAPS tooling needed to decrypt this password is not available on this machine.",
        LapsErrorCode.RdpClientUnavailable =>
            "Could not start Remote Desktop (mstsc.exe) on this machine.",
        LapsErrorCode.RdpCredentialStoreFailed =>
            "Could not stage the sign-in credential in the Windows Credential Manager.",
        LapsErrorCode.RdpHostUnreachable =>
            "Can't reach the computer — it's offline, Remote Desktop isn't enabled on it, or the "
                + "Remote Desktop port (3389) is blocked. The password is still shown; copy it to "
                + "connect manually.",
        LapsErrorCode.Unknown => "An unexpected error occurred. Please try again.",
        _ => "An unexpected error occurred. Please try again.",
    };
}
