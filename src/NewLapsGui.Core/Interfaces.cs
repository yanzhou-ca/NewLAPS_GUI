using System.Net;
using System.Net.Sockets;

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
    /// <summary>
    /// Decrypts the encrypted password for the exact AD distinguished name returned by the
    /// directory lookup. A short host name is not an identity for this operation.
    /// </summary>
    Task<Result<LapsCredential>> GetDecryptedPasswordAsync(
        string computerDistinguishedName, CancellationToken ct = default);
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

/// <summary>A validated Remote Desktop target that can be launched after credential staging.</summary>
public sealed record RdpPreflight(string ComputerName, string AccountName)
{
    /// <summary>The local-account form shown in instructions, with IPv6 literals bracketed.</summary>
    public string AccountDisplayName => RdpAccountFormatter.Format(ComputerName, AccountName);
}

/// <summary>Formats a validated RDP host/account pair for display and username hints.</summary>
public static class RdpAccountFormatter
{
    public static string Format(string computerName, string accountName)
    {
        string host = IPAddress.TryParse(computerName, out IPAddress? address)
            && address.AddressFamily == AddressFamily.InterNetworkV6
            ? "[" + computerName + "]"
            : computerName;
        return host + "\\" + accountName;
    }
}

/// <summary>Launches an interactive Remote Desktop prompt; the caller supplies the password via the clipboard.</summary>
public interface IRdpConnectService
{
    /// <summary>Validates the target and verifies RDP reachability and the in-box client without side effects.</summary>
    Task<Result<RdpPreflight>> PreflightAsync(
        string computerName, string accountName, CancellationToken ct = default);

    /// <summary>Stages the username hint and launches the client for an already-preflighted target.</summary>
    Task<Result> LaunchAsync(RdpPreflight preflight, CancellationToken ct = default);

    /// <summary>Compatibility convenience that preflights and then launches the target.</summary>
    Task<Result> ConnectAsync(
        string computerName, string accountName, CancellationToken ct = default);
}
