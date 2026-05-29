using System.DirectoryServices.Protocols;
using NewLapsGui.Core;

namespace NewLapsGui.Infrastructure.Directory;

/// <summary>Which LDAP operation produced an error — disambiguates insufficient-rights mapping.</summary>
internal enum LdapOperation
{
    Read,
    Modify,
}

/// <summary>
/// Pure mapping of LDAP failures to <see cref="LapsErrorCode"/> (detailed-design §5.4). Kept
/// separate from the I/O so it can be unit-tested without a live directory; the
/// <see cref="LdapDirectoryService"/> catches LDAP exceptions and routes them here.
/// </summary>
internal static class LdapErrorMapper
{
    /// <summary>Maps a server-returned result code (from <see cref="DirectoryOperationException"/>).</summary>
    public static LapsErrorCode MapResultCode(ResultCode code, LdapOperation operation) => code switch
    {
        ResultCode.InsufficientAccessRights => operation == LdapOperation.Modify
            ? LapsErrorCode.RotateAccessDenied
            : LapsErrorCode.ReadAccessDenied,
        ResultCode.NoSuchObject => LapsErrorCode.ComputerNotFound,
        ResultCode.Busy
            or ResultCode.Unavailable
            or ResultCode.TimeLimitExceeded
            or ResultCode.UnavailableCriticalExtension => LapsErrorCode.DomainControllerUnreachable,
        _ => LapsErrorCode.Unknown,
    };

    /// <summary>Maps a connection-level <see cref="LdapException.ErrorCode"/>.</summary>
    public static LapsErrorCode MapConnectionError(int ldapErrorCode) => ldapErrorCode switch
    {
        // 81 = LDAP_SERVER_DOWN, 85 = LDAP_TIMEOUT, 91 = LDAP_CONNECT_ERROR,
        // 51 = LDAP_BUSY, 52 = LDAP_UNAVAILABLE
        81 or 85 or 91 or 51 or 52 => LapsErrorCode.DomainControllerUnreachable,
        _ => LapsErrorCode.Unknown,
    };
}
