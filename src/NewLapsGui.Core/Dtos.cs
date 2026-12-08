namespace NewLapsGui.Core;

/// <summary>The current domain and its default naming context (LDAP search base).</summary>
public sealed record DomainInfo(string DnsName, string DefaultNamingContext);

/// <summary>
/// Raw, undecrypted view of a computer's LAPS and general attributes, as read over LDAP.
/// The raw <c>msLAPS-EncryptedPassword</c> binary blob is preserved so the in-process DPAPI-NG
/// decryptor can decrypt it directly without a second AD lookup or a PowerShell child process.
/// </summary>
public sealed record ComputerLapsAttributes(
    string ComputerName,
    string DistinguishedName,
    string? LegacyPassword,                  // ms-Mcs-AdmPwd
    long? LegacyExpirationFileTime,          // ms-Mcs-AdmPwdExpirationTime (Windows FILETIME)
    string? WindowsCleartextJson,            // msLAPS-Password (null if absent)
    byte[]? EncryptedPasswordBlob,           // msLAPS-EncryptedPassword raw bytes (null if absent)
    long? WindowsExpirationFileTime,         // msLAPS-PasswordExpirationTime (FILETIME)
    string? OperatingSystem = null,          // operatingSystem
    string? OperatingSystemVersion = null,   // operatingSystemVersion
    long? LastLogonFileTime = null,          // lastLogonTimestamp (FILETIME; replicated, ~14 d stale)
    long? UserAccountControl = null)         // userAccountControl (UF_ACCOUNTDISABLE = 0x2)
{
    public bool HasWindowsEncryptedPassword => EncryptedPasswordBlob is { Length: > 0 };
}

/// <summary>
/// General (non-LAPS) computer context resolved for display: the OS, when the machine last
/// authenticated to the domain (approximate — <c>lastLogonTimestamp</c> is replicated with a
/// ~14-day lag), and whether its computer account is disabled.
/// </summary>
public sealed record ComputerContext(
    string? OperatingSystem,
    string? OperatingSystemVersion,
    DateTimeOffset? LastLogonTime,
    bool IsAccountDisabled,
    bool IsLastLogonKnown = true,
    bool IsAccountStateKnown = true);

/// <summary>Account + password produced by the decryptor or the cleartext JSON parser.</summary>
public sealed record LapsCredential(
    string AccountName,
    string Password,
    DateTimeOffset? ExpirationTime = null);

/// <summary>The fully resolved result shown to the user.</summary>
public sealed record LapsPasswordInfo(
    string ComputerName,
    string ComputerDistinguishedName,
    string AccountName,
    string Password,
    DateTimeOffset? ExpirationTime,
    LapsSource Source,
    ComputerContext? Context = null,
    bool IsExpirationKnown = true);
