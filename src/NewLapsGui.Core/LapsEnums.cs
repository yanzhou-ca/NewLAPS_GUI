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

    /// <summary>
    /// A LAPS expiration attribute is present (so LAPS has managed this computer) but no password
    /// attribute is readable. The confidential password attributes are omitted silently by AD when
    /// the operator lacks read permission (no error is returned), so this distinguishes "managed but
    /// not readable to you" from <see cref="NoLapsPassword"/> (no LAPS data at all). It also covers a
    /// password that was removed while the expiration attribute lingered. Distinct from
    /// <see cref="ReadAccessDenied"/>, which is reserved for the rarer case where the computer
    /// object itself is denied.
    /// </summary>
    LapsPasswordNotVisible,
    ReadAccessDenied,
    NotAuthorizedDecryptor,
    DecryptionFailed,
    RotateAccessDenied,
    LapsToolingUnavailable,
    RdpClientUnavailable,
    RdpUsernameHintFailed,

    /// <summary>
    /// The pre-connect probe could not reach the queried host on the Remote Desktop port (3389)
    /// — the host is offline, Remote Desktop is not enabled on it, or the port is blocked. The
    /// RDP client was not launched; the displayed password remains available for a manual
    /// connection (e.g. via an RD Gateway).
    /// </summary>
    RdpHostUnreachable,

    /// <summary>The computer or local account name is unsafe for Remote Desktop.</summary>
    RdpTargetInvalid = 100,

    /// <summary>
    /// The expiration modify was sent, but a timeout, connection loss, or cancellation prevented
    /// confirming whether the directory applied it. The previous credential must be invalidated.
    /// </summary>
    RotationOutcomeUnknown = 101,
    Unknown
}
