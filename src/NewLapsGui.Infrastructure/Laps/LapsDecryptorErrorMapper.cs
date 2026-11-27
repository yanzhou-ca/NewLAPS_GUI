using NewLapsGui.Core;

namespace NewLapsGui.Infrastructure.Laps;

/// <summary>
/// Pure mapping of a Windows LAPS decryption failure to a <see cref="LapsErrorCode"/>
/// (detailed-design §6.3). The decryptor builds a single error-description string from the
/// PowerShell error/exception and routes it here, so the classification is unit-testable
/// without the in-box tooling or a live domain. The keyword matching is heuristic and should
/// be confirmed against real tooling output.
/// </summary>
internal static class LapsDecryptorErrorMapper
{
    public static LapsErrorCode Map(string? errorText)
    {
        string text = (errorText ?? string.Empty).Trim().ToLowerInvariant();
        if (text.Length == 0)
        {
            return LapsErrorCode.DecryptionFailed;
        }

        // The LAPS module / cmdlet is not present on this machine.
        if (text.Contains("commandnotfound")
            || text.Contains("not recognized")
            || text.Contains("is not installed")
            || (text.Contains("module")
                && text.Contains("not")
                && (text.Contains("found") || text.Contains("loaded") || text.Contains("imported"))))
        {
            return LapsErrorCode.LapsToolingUnavailable;
        }

        // The caller is not an authorized decryptor (DPAPI-NG decrypt denied).
        if (text.Contains("not authorized")
            || text.Contains("notauthorized")
            || text.Contains("unauthorized")
            || text.Contains("authorizeddecryptor")
            || text.Contains("access is denied")
            || text.Contains("access denied")
            || (text.Contains("decrypt")
                && (text.Contains("denied") || text.Contains("permission") || text.Contains("not allowed"))))
        {
            return LapsErrorCode.NotAuthorizedDecryptor;
        }

        return LapsErrorCode.DecryptionFailed;
    }
}
