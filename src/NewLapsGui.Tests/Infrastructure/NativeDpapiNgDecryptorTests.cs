using System.Text;
using NewLapsGui.Core;
using NewLapsGui.Core.Laps;
using NewLapsGui.Infrastructure.Laps;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

public sealed class NativeDpapiNgDecryptorTests
{
    private readonly WindowsLapsJsonParser _parser = new();

    [Fact]
    public void Decrypt_ValidBlobAndHeader_ReturnsCredential()
    {
        byte[] payload = new byte[] { 1, 2, 3, 4, 5 };
        byte[] rawBlob = BuildBlob(payload);
        byte[] utf16Json = Encoding.Unicode.GetBytes("{\"n\":\"LapsAdmin\",\"t\":\"1d9\",\"p\":\"P@ssw0rd!\"}\0");

        var fake = new FakeUnprotector(NativeDpapiNgDecryptor.ErrorSuccess, utf16Json);
        var sut = new NativeDpapiNgDecryptor(_parser, fake);

        Result<LapsCredential> result = sut.Decrypt(rawBlob);

        Assert.True(result.IsSuccess);
        Assert.Equal("LapsAdmin", result.Value!.AccountName);
        Assert.Equal("P@ssw0rd!", result.Value.Password);
        Assert.Equal(payload, fake.ReceivedBlob);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(16)]
    public void Decrypt_TooShortBlob_FailsWithDecryptionFailed(int length)
    {
        var fake = new FakeUnprotector(NativeDpapiNgDecryptor.ErrorSuccess, Array.Empty<byte>());
        var sut = new NativeDpapiNgDecryptor(_parser, fake);

        Result<LapsCredential> result = sut.Decrypt(new byte[length]);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.DecryptionFailed, result.ErrorCode);
        Assert.Null(fake.ReceivedBlob);
    }

    [Theory]
    [InlineData(NativeDpapiNgDecryptor.NtePerm)]
    [InlineData(NativeDpapiNgDecryptor.EAccessDenied)]
    [InlineData(NativeDpapiNgDecryptor.StatusAccessDenied)]
    [InlineData(NativeDpapiNgDecryptor.NteNoKey)]
    public void Decrypt_UnauthorizedStatus_MapsToNotAuthorizedDecryptor(int status)
    {
        var fake = new FakeUnprotector(status, null);
        var sut = new NativeDpapiNgDecryptor(_parser, fake);

        Result<LapsCredential> result = sut.Decrypt(BuildBlob(new byte[] { 9, 9 }));

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.NotAuthorizedDecryptor, result.ErrorCode);
    }

    [Fact]
    public void Decrypt_MalformedDecryptedJson_FailsWithDecryptionFailed()
    {
        byte[] badUtf16 = Encoding.Unicode.GetBytes("{\"n\":\"OnlyAccount\"}");
        var fake = new FakeUnprotector(NativeDpapiNgDecryptor.ErrorSuccess, badUtf16);
        var sut = new NativeDpapiNgDecryptor(_parser, fake);

        Result<LapsCredential> result = sut.Decrypt(BuildBlob(new byte[] { 1, 2 }));

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.DecryptionFailed, result.ErrorCode);
    }

    private static byte[] BuildBlob(byte[] protectedPayload)
    {
        var raw = new byte[NativeDpapiNgDecryptor.HeaderLength + protectedPayload.Length];
        byte[] sizeBytes = BitConverter.GetBytes((uint)protectedPayload.Length);
        Buffer.BlockCopy(sizeBytes, 0, raw, 8, 4);
        Buffer.BlockCopy(protectedPayload, 0, raw, NativeDpapiNgDecryptor.HeaderLength, protectedPayload.Length);
        return raw;
    }

    private sealed class FakeUnprotector : INcryptUnprotector
    {
        private readonly int _status;
        private readonly byte[]? _plaintext;

        public byte[]? ReceivedBlob { get; private set; }

        public FakeUnprotector(int status, byte[]? plaintext)
            => (_status, _plaintext) = (status, plaintext);

        public int Unprotect(byte[] protectedBlob, out byte[]? plaintextBytes)
        {
            ReceivedBlob = protectedBlob;
            plaintextBytes = _plaintext is null ? null : (byte[])_plaintext.Clone();
            return _status;
        }
    }
}
