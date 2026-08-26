namespace NewLapsGui.Core;

/// <summary>
/// Identifies which LAPS attribute supplied the password, in precedence order
/// (Windows LAPS wins over Legacy LAPS). See detailed-design §4.1 / proposal §6.3.
/// </summary>
public enum LapsSource
{
    /// <summary>Legacy LAPS cleartext (<c>ms-Mcs-AdmPwd</c>).</summary>
    LegacyLapsCleartext,

    /// <summary>Windows LAPS cleartext JSON (<c>msLAPS-Password</c>).</summary>
    WindowsLapsCleartext,

    /// <summary>Windows LAPS encrypted (<c>msLAPS-EncryptedPassword</c>), decrypted via in-box tooling.</summary>
    WindowsLapsEncrypted
}

/// <summary>
/// Every expected failure surfaced by the modules. The App layer maps these to the
/// English strings catalogued in proposal §10; Core/Infrastructure never build user-facing text.
/// </summary>
public enum LapsErrorCode
{
    /// <summary>No error; the operation succeeded.</summary>
    None = 0,
    NotDomainJoined,
    DomainControllerUnreachable,
    ComputerNotFound,
    NoLapsPassword,
    ReadAccessDenied,
    NotAuthorizedDecryptor,
    DecryptionFailed,
    RotateAccessDenied,
    LapsToolingUnavailable,
    RdpClientUnavailable,
    RdpCredentialStoreFailed,
    Unknown
}
