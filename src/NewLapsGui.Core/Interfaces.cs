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

    /// <summary>
    /// Best-effort prefix lookup of computer short names, for "did you mean" suggestions when an
    /// exact <see cref="FindComputerAsync"/> lookup fails (detailed-design §5). Prefix-only (no
    /// substring) so it stays index-friendly and bounded — never a directory browser. Returns at
    /// most <paramref name="maxResults"/> names; the caller may request one extra to detect
    /// truncation. Never throws; expected failures are returned as a <see cref="Result{T}"/>.
    /// </summary>
    Task<Result<IReadOnlyList<string>>> FindSimilarComputerNamesAsync(
        string namePrefix, int maxResults, CancellationToken ct = default);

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

    /// <summary>
    /// Best-effort "did you mean" suggestions for a host name whose exact lookup returned
    /// <see cref="LapsErrorCode.ComputerNotFound"/>. Returns computer short names that share a
    /// prefix with <paramref name="shortHostName"/> (bounded, prefix-only). A short input (below
    /// the service's minimum prefix length) returns an empty list without contacting the
    /// directory — short prefixes are noise. Never throws.
    /// </summary>
    Task<Result<IReadOnlyList<string>>> SuggestComputerNamesAsync(
        string shortHostName, CancellationToken ct = default);

    Task<Result> RotatePasswordAsync(
        LapsPasswordInfo current, CancellationToken ct = default);
}

/// <summary>
/// Starts an interactive Remote Desktop session to a computer using an explicit credential
/// (the queried LAPS account + password). Implementations stage the credential where the
/// in-box RDP client picks it up (including NLA pre-authentication), launch the in-box
/// <c>mstsc.exe</c>, and remove the staged credential again once the session process ends.
/// Returns as soon as the client has been launched, not when the session closes.
/// </summary>
public interface IRdpConnectService
{
    Task<Result> ConnectAsync(
        string computerName, string accountName, string password, CancellationToken ct = default);

    /// <summary>
    /// False when the client OS (Windows Defender Credential Guard / VBS) blocks the
    /// delegation of saved credentials to Remote Desktop by design; the caller should then
    /// hand the password to the user (e.g. via the clipboard) for interactive entry, since a
    /// silent sign-in is impossible on such machines.
    /// </summary>
    bool CanUseSavedCredentials();
}
