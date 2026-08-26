using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace NewLapsGui.Infrastructure.RemoteDesktop;

/// <summary>
/// Thin P/Invoke wrapper over the Windows Credential Manager (advapi32) for GENERIC
/// credentials: write, read, delete. The staged RDP password travels as an in-memory blob —
/// never on a child-process command line (as it would if the tool shelled out to
/// <c>cmdkey.exe</c>), which also keeps passwords containing quotes or backslashes safe.
/// </summary>
internal static class NativeCredentialManager
{
    private const int ErrorNotFound = 1168;

    /// <summary>What <c>cmdkey /generic</c> writes; visible to generic lookups only.</summary>
    public const int CredTypeGeneric = 1;

    /// <summary>
    /// The type the RDP client's own "Remember me" writes for <c>TERMSRV/&lt;host&gt;</c> —
    /// and the type its NLA/CredSSP path consumes. Staging this type is what makes the
    /// sign-in silent.
    /// </summary>
    public const int CredTypeDomainPassword = 2;

    /// <summary>
    /// Enterprise persistence — the same value <c>cmdkey /generic</c> and mstsc's own
    /// "Remember me" write. The entry is deleted again after the session regardless.
    /// </summary>
    public const int PersistEnterprise = 3;

    /// <summary>A credential read back from the store (used to restore a user's pre-existing entry).</summary>
    public sealed class StoredCredential
    {
        public StoredCredential(string userName, byte[] blob, int persist, int type)
            => (UserName, Blob, Persist, Type) = (userName, blob, persist, type);

        public string UserName { get; }

        public byte[] Blob { get; }

        public int Persist { get; }

        public int Type { get; }
    }

    /// <summary>Credential Manager stores password blobs as UTF-16 bytes.</summary>
    public static byte[] ToUnicodeBlob(string secret) => Encoding.Unicode.GetBytes(secret);

    /// <summary>Creates or overwrites a credential of the given type. Throws <see cref="Win32Exception"/> on failure.</summary>
    public static void Write(string targetName, string userName, byte[] blob, int persist, int type)
    {
        IntPtr blobPtr = Marshal.AllocHGlobal(Math.Max(blob.Length, 1));
        try
        {
            if (blob.Length > 0)
            {
                Marshal.Copy(blob, 0, blobPtr, blob.Length);
            }

            var credential = new NativeCredential
            {
                Type = type,
                TargetName = targetName,
                CredentialBlobSize = blob.Length,
                CredentialBlob = blobPtr,
                Persist = persist,
                UserName = userName,
            };

            if (!CredWrite(ref credential, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        finally
        {
            Marshal.FreeHGlobal(blobPtr);
        }
    }

    /// <summary>
    /// Reads a credential of the given type; <c>null</c> when absent (ERROR_NOT_FOUND).
    /// Throws <see cref="Win32Exception"/> on any other failure.
    /// </summary>
    public static StoredCredential? TryRead(string targetName, int type)
    {
        if (!CredRead(targetName, type, 0, out IntPtr credentialPtr))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound)
            {
                return null;
            }

            throw new Win32Exception(error);
        }

        try
        {
            NativeCredential native = Marshal.PtrToStructure<NativeCredential>(credentialPtr);
            var blob = new byte[native.CredentialBlobSize];
            if (blob.Length > 0)
            {
                Marshal.Copy(native.CredentialBlob, blob, 0, blob.Length);
            }

            return new StoredCredential(native.UserName ?? string.Empty, blob, native.Persist, native.Type);
        }
        finally
        {
            CredFree(credentialPtr);
        }
    }

    /// <summary>
    /// Reads whatever is stored for the target, preferring the RDP-native Domain Password
    /// type over Generic. <c>null</c> when nothing is stored.
    /// </summary>
    public static StoredCredential? TryReadAny(string targetName)
        => TryRead(targetName, CredTypeDomainPassword) ?? TryRead(targetName, CredTypeGeneric);

    /// <summary>Deletes a credential of the given type; absent (ERROR_NOT_FOUND) is not an error.</summary>
    public static void Delete(string targetName, int type)
    {
        if (!CredDelete(targetName, type, 0))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != ErrorNotFound)
            {
                throw new Win32Exception(error);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public int Flags;
        public int Type;
        public string? TargetName;
        public string? Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredWrite(ref NativeCredential credential, int flags);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredRead(string targetName, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredDelete(string targetName, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
