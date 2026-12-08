using System.Runtime.InteropServices;
using System.Text;
using NewLapsGui.Core;

namespace NewLapsGui.Infrastructure.Laps;

/// <summary>
/// Low-level CNG DPAPI-NG unprotect boundary, abstracted so <see cref="NativeDpapiNgDecryptor"/>
/// can be unit-tested offline without Active Directory or Windows KDS.
/// </summary>
internal interface INcryptUnprotector
{
    /// <summary>
    /// Decrypts a DPAPI-NG protected CMS blob. Returns Win32 <c>SECURITY_STATUS</c>
    /// (<c>0</c> = <c>ERROR_SUCCESS</c>).
    /// </summary>
    int Unprotect(byte[] protectedBlob, out byte[]? plaintextBytes);
}

/// <summary>
/// M2 (LapsResolver): decrypts a raw <c>msLAPS-EncryptedPassword</c> binary blob in-process
/// via Windows' in-box <c>ncrypt.dll!NCryptUnprotectSecret</c>.
///
/// Binary layout of <c>msLAPS-EncryptedPassword</c> (Windows LAPS):
///   - Bytes 0..3:  UpdateTimestampLow  (uint32 LE)
///   - Bytes 4..7:  UpdateTimestampHigh (uint32 LE)
///   - Bytes 8..11: EncryptedBufferSize (uint32 LE)
///   - Bytes 12..15: Flags              (uint32 LE)
///   - Bytes 16..N: DPAPI-NG protected CMS blob (decrypts to UTF-16LE JSON: {"n","t","p"})
/// </summary>
public sealed class NativeDpapiNgDecryptor : ILapsDecryptor
{
    internal const int HeaderLength = 16;
    internal const int MaxBlobBytes = 256 * 1024;

    // Common SECURITY_STATUS / HRESULT / NTSTATUS values returned when the caller is not
    // in the authorized decryptors group or lacks access to the KDS root key.
    internal const int ErrorSuccess = 0;
    internal const int NtePerm = unchecked((int)0x80090010);
    internal const int EAccessDenied = unchecked((int)0x80070005);
    internal const int StatusAccessDenied = unchecked((int)0xC0000022);
    internal const int NteNoKey = unchecked((int)0x8009000D);

    private readonly IWindowsLapsJsonParser _jsonParser;
    private readonly INcryptUnprotector _unprotector;

    public NativeDpapiNgDecryptor(IWindowsLapsJsonParser jsonParser)
        : this(jsonParser, new Win32NcryptUnprotector())
    {
    }

    internal NativeDpapiNgDecryptor(IWindowsLapsJsonParser jsonParser, INcryptUnprotector unprotector)
        => (_jsonParser, _unprotector) = (jsonParser, unprotector);

    public Task<Result<LapsCredential>> DecryptAsync(
        byte[] encryptedPasswordBlob, CancellationToken ct = default)
        => Task.Run(() => Decrypt(encryptedPasswordBlob, ct), ct);

    internal Result<LapsCredential> Decrypt(byte[]? encryptedPasswordBlob, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!TryExtractProtectedPayload(encryptedPasswordBlob, out byte[]? protectedBlob, out string? error))
        {
            return Result<LapsCredential>.Failure(LapsErrorCode.DecryptionFailed, error);
        }

        int status;
        byte[]? plaintextBytes = null;
        try
        {
            status = _unprotector.Unprotect(protectedBlob!, out plaintextBytes);
        }
        catch (DllNotFoundException)
        {
            return Result<LapsCredential>.Failure(
                LapsErrorCode.LapsToolingUnavailable,
                "Windows CNG DPAPI (ncrypt.dll) is unavailable on this machine.");
        }
        catch (EntryPointNotFoundException)
        {
            return Result<LapsCredential>.Failure(
                LapsErrorCode.LapsToolingUnavailable,
                "NCryptUnprotectSecret is unavailable on this version of Windows.");
        }
        catch (Exception)
        {
            return Result<LapsCredential>.Failure(
                LapsErrorCode.DecryptionFailed,
                "Unexpected error while invoking NCryptUnprotectSecret.");
        }

        if (status != ErrorSuccess)
        {
            return Result<LapsCredential>.Failure(
                MapSecurityStatus(status),
                $"NCryptUnprotectSecret failed with status 0x{status:X8}.");
        }

        if (plaintextBytes is null || plaintextBytes.Length < 2)
        {
            return Result<LapsCredential>.Failure(
                LapsErrorCode.DecryptionFailed,
                "Decrypted Windows LAPS payload is empty.");
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            // Windows LAPS stores decrypted JSON as NUL-terminated UTF-16LE.
            string json = DecodeUtf16Json(plaintextBytes);
            Result<LapsCredential> parsed = _jsonParser.Parse(json);
            if (!parsed.IsSuccess)
            {
                return Result<LapsCredential>.Failure(
                    LapsErrorCode.DecryptionFailed,
                    "Decrypted Windows LAPS JSON was malformed or missing required fields.");
            }

            return parsed;
        }
        finally
        {
            Array.Clear(plaintextBytes, 0, plaintextBytes.Length);
        }
    }

    internal static bool TryExtractProtectedPayload(
        byte[]? rawBlob, out byte[]? protectedBlob, out string? diagnostic)
    {
        protectedBlob = null;
        diagnostic = null;

        if (rawBlob is null || rawBlob.Length <= HeaderLength)
        {
            diagnostic = "The msLAPS-EncryptedPassword blob is missing or shorter than the 16-byte header.";
            return false;
        }

        if (rawBlob.Length > MaxBlobBytes)
        {
            diagnostic = "The msLAPS-EncryptedPassword blob exceeds the maximum supported size.";
            return false;
        }

        uint declaredSize = BitConverter.ToUInt32(rawBlob, 8);
        int availableBytes = rawBlob.Length - HeaderLength;
        int payloadLength = declaredSize > 0 && declaredSize <= (uint)availableBytes
            ? (int)declaredSize
            : availableBytes;

        if (payloadLength <= 0)
        {
            diagnostic = "The msLAPS-EncryptedPassword blob contains an empty encrypted payload.";
            return false;
        }

        protectedBlob = new byte[payloadLength];
        Buffer.BlockCopy(rawBlob, HeaderLength, protectedBlob, 0, payloadLength);
        return true;
    }

    internal static LapsErrorCode MapSecurityStatus(int status) => status switch
    {
        NtePerm or EAccessDenied or StatusAccessDenied or NteNoKey =>
            LapsErrorCode.NotAuthorizedDecryptor,
        _ => LapsErrorCode.DecryptionFailed,
    };

    internal static string DecodeUtf16Json(byte[] utf16Bytes)
    {
        int evenLength = utf16Bytes.Length & ~1;
        string decoded = Encoding.Unicode.GetString(utf16Bytes, 0, evenLength);
        return decoded.TrimEnd('\0');
    }

    private sealed class Win32NcryptUnprotector : INcryptUnprotector
    {
        private const int NcryptSilentFlag = 0x00000040;

        public int Unprotect(byte[] protectedBlob, out byte[]? plaintextBytes)
        {
            plaintextBytes = null;
            IntPtr inputBuffer = IntPtr.Zero;
            IntPtr outputBuffer = IntPtr.Zero;
            uint outputLength = 0;

            try
            {
                inputBuffer = Marshal.AllocHGlobal(protectedBlob.Length);
                Marshal.Copy(protectedBlob, 0, inputBuffer, protectedBlob.Length);

                int status = NCryptUnprotectSecret(
                    IntPtr.Zero,
                    NcryptSilentFlag,
                    inputBuffer,
                    (uint)protectedBlob.Length,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    out outputBuffer,
                    out outputLength);

                if (status != ErrorSuccess || outputBuffer == IntPtr.Zero || outputLength == 0)
                {
                    return status;
                }

                if (outputLength > MaxBlobBytes)
                {
                    return unchecked((int)0x80090027); // NTE_INVALID_PARAMETER
                }

                var result = new byte[outputLength];
                Marshal.Copy(outputBuffer, result, 0, (int)outputLength);
                plaintextBytes = result;
                return ErrorSuccess;
            }
            finally
            {
                if (inputBuffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(inputBuffer);
                }

                if (outputBuffer != IntPtr.Zero)
                {
                    if (outputLength > 0 && outputLength <= MaxBlobBytes)
                    {
                        var zeros = new byte[outputLength];
                        Marshal.Copy(zeros, 0, outputBuffer, (int)outputLength);
                    }

                    LocalFree(outputBuffer);
                }
            }
        }

        [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
        private static extern int NCryptUnprotectSecret(
            IntPtr phDescriptor,
            int dwFlags,
            IntPtr pbProtectedBlob,
            uint cbProtectedBlob,
            IntPtr pMemPara,
            IntPtr hWnd,
            out IntPtr ppbData,
            out uint pcbData);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);
    }
}
