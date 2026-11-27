namespace NewLapsGui.Core;

/// <summary>The current domain and its default naming context (LDAP search base).</summary>
public sealed record DomainInfo(string DnsName, string DefaultNamingContext);

/// <summary>
/// Raw, undecrypted view of a computer's LAPS and general attributes, as read over LDAP
/// (detailed-design §4.2). The encrypted blob's bytes are intentionally not carried here —
/// decryption is delegated to the in-box tooling. The general attributes (OS, last logon,
/// account state) enrich the result card; all are standard, non-confidential, and null when
/// absent or unreadable.
/// </summary>
public sealed record ComputerLapsAttributes(
    string ComputerName,
    string DistinguishedName,
    string? LegacyPassword,              // ms-Mcs-AdmPwd
    long? LegacyExpirationFileTime,      // ms-Mcs-AdmPwdExpirationTime (Windows FILETIME)
    string? WindowsCleartextJson,        // msLAPS-Password (null if absent)
    bool HasWindowsEncryptedPassword,    // msLAPS-EncryptedPassword present?
    long? WindowsExpirationFileTime,     // msLAPS-PasswordExpirationTime (FILETIME)
    string? OperatingSystem = null,          // operatingSystem
    string? OperatingSystemVersion = null,   // operatingSystemVersion
    long? LastLogonFileTime = null,          // lastLogonTimestamp (FILETIME; replicated, ~14 d stale)
    long? UserAccountControl = null);        // userAccountControl (UF_ACCOUNTDISABLE = 0x2)

/// <summary>
/// General (non-LAPS) computer context resolved for display: the OS, when the machine last
/// authenticated to the domain (approximate — <c>lastLogonTimestamp</c> is replicated with a
/// ~14-day lag), and whether its computer account is disabled. <see cref="IsLastLogonKnown"/>
/// distinguishes an explicit never-logged-on value from a missing or invalid timestamp;
/// <see cref="IsAccountStateKnown"/> distinguishes a missing UAC value from an active account.
/// </summary>
public sealed record ComputerContext(
    string? OperatingSystem,
    string? OperatingSystemVersion,
    DateTimeOffset? LastLogonTime,
    bool IsAccountDisabled,
    bool IsLastLogonKnown = true,
    bool IsAccountStateKnown = true);

/// <summary>
/// Account + password produced by the decryptor or the cleartext JSON parser. The optional
/// expiration is supplied by the encrypted-password cmdlet; cleartext and legacy credentials
/// leave it null and resolve expiration from their directory attribute instead.
/// </summary>
public sealed record LapsCredential(
    string AccountName,
    string Password,
    DateTimeOffset? ExpirationTime = null);

/// <summary>
/// The fully resolved result shown to the user (detailed-design §4.2 / proposal §6.5).
/// <see cref="IsExpirationKnown"/> distinguishes an explicit never-expires value from a missing or
/// invalid expiration attribute when <see cref="ExpirationTime"/> is null.
/// </summary>
public sealed record LapsPasswordInfo(
    string ComputerName,
    string ComputerDistinguishedName,
    string AccountName,
    string Password,
    DateTimeOffset? ExpirationTime,
    LapsSource Source,
    ComputerContext? Context = null,
    bool IsExpirationKnown = true);
