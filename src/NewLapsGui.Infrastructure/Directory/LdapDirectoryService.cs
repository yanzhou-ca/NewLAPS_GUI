using System.DirectoryServices.Protocols;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using NewLapsGui.Core;

namespace NewLapsGui.Infrastructure.Directory;

/// <summary>
/// Talks to Active Directory over LDAP as the current Windows user (integrated/Negotiate auth)
/// using <see cref="System.DirectoryServices.Protocols"/> (detailed-design §5). It reads raw
/// LAPS attributes and writes the expiration attribute to force rotation; it performs no
/// decryption and applies no source-selection policy. Expected failures are returned as
/// <see cref="Result"/>s; LDAP exceptions are mapped via <see cref="LdapErrorMapper"/>.
/// </summary>
public sealed class LdapDirectoryService : IDirectoryService
{
    private const string LegacyPasswordAttribute = "ms-Mcs-AdmPwd";
    private const string LegacyExpirationAttribute = "ms-Mcs-AdmPwdExpirationTime";
    private const string WindowsPasswordAttribute = "msLAPS-Password";
    private const string WindowsEncryptedPasswordAttribute = "msLAPS-EncryptedPassword";
    private const string WindowsExpirationAttribute = "msLAPS-PasswordExpirationTime";
    private const string DefaultNamingContextAttribute = "defaultNamingContext";

    // General (non-LAPS) computer attributes that enrich the result card. All are standard,
    // non-confidential, and readable by default.
    private const string OperatingSystemAttribute = "operatingSystem";
    private const string OperatingSystemVersionAttribute = "operatingSystemVersion";
    private const string LastLogonTimestampAttribute = "lastLogonTimestamp";
    private const string UserAccountControlAttribute = "userAccountControl";

    public Result<DomainInfo> DetectCurrentDomain()
    {
        // Distinguish "no domain" from "DC unreachable" up front (proposal §6.1 / design §5.4).
        if (!IsDomainJoined())
        {
            return Result<DomainInfo>.Failure(LapsErrorCode.NotDomainJoined);
        }

        try
        {
            using LdapConnection connection = CreateConnection();
            string? namingContext = ReadRootDseValue(connection, DefaultNamingContextAttribute);
            if (string.IsNullOrEmpty(namingContext))
            {
                return Result<DomainInfo>.Failure(LapsErrorCode.NotDomainJoined);
            }

            return Result<DomainInfo>.Success(
                new DomainInfo(DomainDnsFromNamingContext(namingContext!), namingContext!));
        }
        catch (LdapException ex)
        {
            return Result<DomainInfo>.Failure(LdapErrorMapper.MapConnectionError(ex.ErrorCode), ex.Message);
        }
    }

    public Task<Result<ComputerLapsAttributes>> FindComputerAsync(
        string shortHostName, CancellationToken ct = default)
        => Task.Run(() => FindComputer(shortHostName), ct);

    public Task<Result<IReadOnlyList<string>>> FindSimilarComputerNamesAsync(
        string namePrefix, int maxResults, CancellationToken ct = default)
        => Task.Run(() => FindSimilarComputerNames(namePrefix, maxResults), ct);

    private static Result<IReadOnlyList<string>> FindSimilarComputerNames(
        string namePrefix, int maxResults)
    {
        try
        {
            using LdapConnection connection = CreateConnection();
            string? baseDn = ReadRootDseValue(connection, DefaultNamingContextAttribute);
            if (string.IsNullOrEmpty(baseDn))
            {
                return Result<IReadOnlyList<string>>.Failure(LapsErrorCode.NotDomainJoined);
            }

            // Prefix-only (no *x* substring): sAMAccountName is indexed, so a leading-substring
            // match is fast even on large domains, whereas a substring would be an unindexed full
            // scan and would turn this into a directory browser. objectCategory=computer keeps
            // it to computer accounts; the user's input is RFC 4515-escaped so a typed '*' or
            // '(' cannot alter the filter — the '*' wildcard is added by the code.
            string filter =
                $"(&(objectCategory=computer)(sAMAccountName={LdapFilterEscaper.Escape(namePrefix)}*))";

            var request = new SearchRequest(
                baseDn, filter, SearchScope.Subtree, "sAMAccountName");
            // Server-side cap (one extra so the caller can detect truncation); the loop below
            // also caps client-side in case the server ignores SizeLimit.
            request.SizeLimit = maxResults;

            var response = (SearchResponse)connection.SendRequest(request);

            var names = new List<string>(Math.Min(response.Entries.Count, maxResults));
            for (int i = 0; i < response.Entries.Count && names.Count < maxResults; i++)
            {
                SearchResultEntry entry = response.Entries[i];
                string? sam = GetString(entry, "sAMAccountName");
                if (sam is null)
                {
                    continue;
                }

                // Computer sAMAccountNames end in '$'; strip it to get the short name the user types.
                if (sam.EndsWith("$", StringComparison.Ordinal))
                {
                    sam = sam.Substring(0, sam.Length - 1);
                }

                names.Add(sam);
            }

            return Result<IReadOnlyList<string>>.Success(names);
        }
        catch (DirectoryOperationException ex)
        {
            return Result<IReadOnlyList<string>>.Failure(MapOperation(ex, LdapOperation.Read), ex.Message);
        }
        catch (LdapException ex)
        {
            return Result<IReadOnlyList<string>>.Failure(
                LdapErrorMapper.MapConnectionError(ex.ErrorCode), ex.Message);
        }
    }

    private static Result<ComputerLapsAttributes> FindComputer(string shortHostName)
    {
        try
        {
            using LdapConnection connection = CreateConnection();
            string? baseDn = ReadRootDseValue(connection, DefaultNamingContextAttribute);
            if (string.IsNullOrEmpty(baseDn))
            {
                return Result<ComputerLapsAttributes>.Failure(LapsErrorCode.NotDomainJoined);
            }

            // RFC 4515-escaped to keep the host name from altering the filter (design §9.2).
            string filter =
                $"(&(objectCategory=computer)(sAMAccountName={LdapFilterEscaper.Escape(shortHostName)}$))";

            var request = new SearchRequest(
                baseDn, filter, SearchScope.Subtree,
                LegacyPasswordAttribute, LegacyExpirationAttribute,
                WindowsPasswordAttribute, WindowsEncryptedPasswordAttribute,
                WindowsExpirationAttribute, "distinguishedName",
                OperatingSystemAttribute, OperatingSystemVersionAttribute,
                LastLogonTimestampAttribute, UserAccountControlAttribute);

            var response = (SearchResponse)connection.SendRequest(request);
            if (response.Entries.Count == 0)
            {
                return Result<ComputerLapsAttributes>.Failure(LapsErrorCode.ComputerNotFound);
            }

            SearchResultEntry entry = response.Entries[0];

            // HasWindowsEncryptedPassword is set from attribute presence only; the encrypted
            // blob bytes are never returned (decryption is delegated — design §5.3).
            var attributes = new ComputerLapsAttributes(
                ComputerName: shortHostName,
                DistinguishedName: entry.DistinguishedName,
                LegacyPassword: GetString(entry, LegacyPasswordAttribute),
                LegacyExpirationFileTime: GetLong(entry, LegacyExpirationAttribute),
                WindowsCleartextJson: GetString(entry, WindowsPasswordAttribute),
                HasWindowsEncryptedPassword: HasValue(entry, WindowsEncryptedPasswordAttribute),
                WindowsExpirationFileTime: GetLong(entry, WindowsExpirationAttribute),
                OperatingSystem: GetString(entry, OperatingSystemAttribute),
                OperatingSystemVersion: GetString(entry, OperatingSystemVersionAttribute),
                LastLogonFileTime: GetLong(entry, LastLogonTimestampAttribute),
                UserAccountControl: GetLong(entry, UserAccountControlAttribute));

            return Result<ComputerLapsAttributes>.Success(attributes);
        }
        catch (DirectoryOperationException ex)
        {
            return Result<ComputerLapsAttributes>.Failure(MapOperation(ex, LdapOperation.Read), ex.Message);
        }
        catch (LdapException ex)
        {
            return Result<ComputerLapsAttributes>.Failure(
                LdapErrorMapper.MapConnectionError(ex.ErrorCode), ex.Message);
        }
    }

    public Task<Result> MarkPasswordExpiredAsync(
        string computerDistinguishedName, LapsSource source, CancellationToken ct = default)
        => Task.Run(() => MarkPasswordExpired(computerDistinguishedName, source), ct);

    private static Result MarkPasswordExpired(string distinguishedName, LapsSource source)
    {
        try
        {
            using LdapConnection connection = CreateConnection();

            // Legacy expires by writing 0; Windows LAPS expires by writing "now" (design §5.3).
            (string attributeName, string value) = source == LapsSource.LegacyLapsCleartext
                ? (LegacyExpirationAttribute, "0")
                : (WindowsExpirationAttribute,
                   FileTimeConverter.ToFileTimeUtcNow().ToString(CultureInfo.InvariantCulture));

            var modification = new DirectoryAttributeModification
            {
                Name = attributeName,
                Operation = DirectoryAttributeOperation.Replace,
            };
            modification.Add(value);

            connection.SendRequest(new ModifyRequest(distinguishedName, modification));
            return Result.Success();
        }
        catch (DirectoryOperationException ex)
        {
            return Result.Failure(MapOperation(ex, LdapOperation.Modify), ex.Message);
        }
        catch (LdapException ex)
        {
            return Result.Failure(LdapErrorMapper.MapConnectionError(ex.ErrorCode), ex.Message);
        }
    }

    private static LapsErrorCode MapOperation(DirectoryOperationException ex, LdapOperation operation)
        => LdapErrorMapper.MapResultCode(ex.Response?.ResultCode ?? ResultCode.Other, operation);

    private static LdapConnection CreateConnection()
    {
        // Serverless bind: the DC locator picks a DC. AuthType.Negotiate with no credentials
        // uses the current Windows logon identity (Kerberos/NTLM) — design §5.2.
        var connection = new LdapConnection(new LdapDirectoryIdentifier(null!))
        {
            AuthType = AuthType.Negotiate,
        };
        connection.SessionOptions.ProtocolVersion = 3;
        // Caps every bind + send (RootDSE read, search, modify) so an unresponsive DC cannot hang
        // a call indefinitely. The UI awaits these off-thread, but startup domain detection runs
        // synchronously, so the cap keeps that bounded too.
        connection.Timeout = TimeSpan.FromSeconds(30);
        connection.Bind();
        return connection;
    }

    private static string? ReadRootDseValue(LdapConnection connection, string attributeName)
    {
        var request = new SearchRequest(string.Empty, "(objectClass=*)", SearchScope.Base, attributeName);
        var response = (SearchResponse)connection.SendRequest(request);
        return response.Entries.Count == 0 ? null : GetString(response.Entries[0], attributeName);
    }

    private static bool HasValue(SearchResultEntry entry, string name)
        => entry.Attributes.Contains(name) && entry.Attributes[name].Count > 0;

    private static string? GetString(SearchResultEntry entry, string name)
    {
        if (!entry.Attributes.Contains(name))
        {
            return null;
        }

        DirectoryAttribute attribute = entry.Attributes[name];
        if (attribute.Count == 0)
        {
            return null;
        }

        return attribute[0] switch
        {
            string s => s,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            object other => other.ToString(),
            _ => null,
        };
    }

    private static long? GetLong(SearchResultEntry entry, string name)
        => long.TryParse(GetString(entry, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value)
            ? value
            : null;

    private static string DomainDnsFromNamingContext(string namingContext)
        // "DC=corp,DC=local" -> "corp.local"
        => string.Join(".", namingContext
            .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim())
            .Where(part => part.StartsWith("DC=", StringComparison.OrdinalIgnoreCase))
            .Select(part => part.Substring(3)));

    private static bool IsDomainJoined()
    {
        int result = NetGetJoinInformation(null, out IntPtr buffer, out NetJoinStatus status);
        if (buffer != IntPtr.Zero)
        {
            NetApiBufferFree(buffer);
        }

        return result == 0 && status == NetJoinStatus.NetSetupDomainName;
    }

    private enum NetJoinStatus
    {
        NetSetupUnknownStatus = 0,
        NetSetupUnjoined,
        NetSetupWorkgroupName,
        NetSetupDomainName,
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetGetJoinInformation(string? server, out IntPtr name, out NetJoinStatus status);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
