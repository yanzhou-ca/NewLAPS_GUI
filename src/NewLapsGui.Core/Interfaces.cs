namespace NewLapsGui.Core;

/// <summary>
/// Talks to Active Directory as the current Windows user (integrated auth): detect the
/// domain, find a computer's raw LAPS attributes, and force rotation by writing the
/// expiration attribute. No decryption and no source-selection policy (detailed-design §5).
/// </summary>
public interface IDirectoryService
{
    Result<DomainInfo> DetectCurrentDomain();

    Task<Result<ComputerLapsAttributes>> FindComputerAsync(
        string shortHostName, CancellationToken ct = default);

    Task<Result> MarkPasswordExpiredAsync(
        string computerDistinguishedName, LapsSource source, CancellationToken ct = default);
}

/// <summary>
/// Retrieves and decrypts an encrypted Windows LAPS password via the in-box tooling, using
/// the operator's own AD identity (detailed-design §6).
/// </summary>
public interface ILapsDecryptor
{
    Task<Result<LapsCredential>> GetDecryptedPasswordAsync(
        string shortHostName, CancellationToken ct = default);
}

/// <summary>Parses the <c>msLAPS-Password</c> cleartext JSON into a credential (detailed-design §7.3).</summary>
public interface IWindowsLapsJsonParser
{
    Result<LapsCredential> Parse(string cleartextJson);
}

/// <summary>
/// Orchestrates directory + decryptor + parser: choose the password source by precedence,
/// resolve the credential and expiration, and delegate rotation (detailed-design §7).
/// </summary>
public interface ILapsService
{
    Result<DomainInfo> GetCurrentDomain();

    Task<Result<LapsPasswordInfo>> GetPasswordAsync(
        string shortHostName, CancellationToken ct = default);

    Task<Result> RotatePasswordAsync(
        LapsPasswordInfo current, CancellationToken ct = default);
}
