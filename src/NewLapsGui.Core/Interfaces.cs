using System.Net;
using System.Net.Sockets;

namespace NewLapsGui.Core;

/// <summary>
/// M1 (DirectoryAccess): talks to Active Directory as the current Windows user (integrated auth).
/// Caches <c>defaultNamingContext</c> after initial discovery, fetches raw LAPS attributes
/// (including encrypted password bytes), suggests similar names, and marks passwords expired.
/// </summary>
public interface IDirectoryService
{
    Result<DomainInfo> DetectCurrentDomain();

    Task<Result<ComputerLapsAttributes>> FindComputerAsync(
        string shortHostName, CancellationToken ct = default);

    Task<Result<IReadOnlyList<string>>> FindSimilarComputerNamesAsync(
        string namePrefix, int maxResults, CancellationToken ct = default);

    Task<Result> MarkPasswordExpiredAsync(
        string computerDistinguishedName, LapsSource source, CancellationToken ct = default);
}

/// <summary>
/// M2 (LapsResolver): decrypts a raw <c>msLAPS-EncryptedPassword</c> binary blob in-process
/// using Windows DPAPI-NG (<c>ncrypt.dll!NCryptUnprotectSecret</c>) under the current user's AD identity.
/// </summary>
public interface ILapsDecryptor
{
    Task<Result<LapsCredential>> DecryptAsync(
        byte[] encryptedPasswordBlob, CancellationToken ct = default);
}

/// <summary>Parses the Windows LAPS JSON payload (<c>{"n","t","p"}</c>) into a credential.</summary>
public interface IWindowsLapsJsonParser
{
    Result<LapsCredential> Parse(string cleartextJson);
}

/// <summary>
/// Orchestrates M1 (DirectoryAccess) + M2 (LapsResolver): chooses password source by precedence,
/// resolves credential and metadata, suggests names, and delegates rotation.
/// </summary>
public interface ILapsService
{
    Result<DomainInfo> GetCurrentDomain();

    Task<Result<LapsPasswordInfo>> GetPasswordAsync(
        string shortHostName, CancellationToken ct = default);

    Task<Result<IReadOnlyList<string>>> SuggestComputerNamesAsync(
        string shortHostName, CancellationToken ct = default);

    Task<Result> RotatePasswordAsync(
        LapsPasswordInfo current, CancellationToken ct = default);
}

/// <summary>A validated Remote Desktop target that can be launched after clipboard copy.</summary>
public sealed record RdpPreflight(string ComputerName, string AccountName)
{
    /// <summary>The local-account form shown in Helpdesk instructions, with IPv6 literals bracketed.</summary>
    public string AccountDisplayName => RdpAccountFormatter.Format(ComputerName, AccountName);
}

/// <summary>Formats a validated RDP host/account pair for display.</summary>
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

/// <summary>
/// M4 (RdpLauncher): launches an interactive Remote Desktop prompt without ever receiving
/// the password or writing to the registry / Credential Manager.
/// </summary>
public interface IRdpConnectService
{
    Task<Result<RdpPreflight>> PreflightAsync(
        string computerName, string accountName, CancellationToken ct = default);

    Task<Result> LaunchAsync(RdpPreflight preflight, CancellationToken ct = default);

    Task<Result> ConnectAsync(
        string computerName, string accountName, CancellationToken ct = default);
}
