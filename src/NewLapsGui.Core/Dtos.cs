namespace NewLapsGui.Core;

/// <summary>The current domain and its default naming context (LDAP search base).</summary>
public sealed record DomainInfo(string DnsName, string DefaultNamingContext);

/// <summary>
/// Raw, undecrypted view of a computer's LAPS-related attributes, as read over LDAP
/// (detailed-design §4.2). The encrypted blob's bytes are intentionally not carried here —
/// decryption is delegated to the in-box tooling.
/// </summary>
public sealed record ComputerLapsAttributes(
    string ComputerName,
    string DistinguishedName,
    string? LegacyPassword,              // ms-Mcs-AdmPwd
    long? LegacyExpirationFileTime,      // ms-Mcs-AdmPwdExpirationTime (Windows FILETIME)
    string? WindowsCleartextJson,        // msLAPS-Password (null if absent)
    bool HasWindowsEncryptedPassword,    // msLAPS-EncryptedPassword present?
    long? WindowsExpirationFileTime);    // msLAPS-PasswordExpirationTime (FILETIME)

/// <summary>Account + password produced by the decryptor or the cleartext JSON parser.</summary>
public sealed record LapsCredential(string AccountName, string Password);

/// <summary>The fully resolved result shown to the user (detailed-design §4.2 / proposal §6.5).</summary>
public sealed record LapsPasswordInfo(
    string ComputerName,
    string ComputerDistinguishedName,
    string AccountName,
    string Password,
    DateTimeOffset? ExpirationTime,
    LapsSource Source);
