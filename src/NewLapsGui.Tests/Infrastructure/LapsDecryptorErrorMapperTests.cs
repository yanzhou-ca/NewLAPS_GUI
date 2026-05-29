using NewLapsGui.Core;
using NewLapsGui.Infrastructure.Laps;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

public sealed class LapsDecryptorErrorMapperTests
{
    [Theory]
    [InlineData("CommandNotFoundException")]
    [InlineData("The term 'Get-LapsADPassword' is not recognized as the name of a cmdlet.")]
    [InlineData("The specified module 'LAPS' was not loaded because no valid module file was found.")]
    public void Map_ToolingMissing_IsLapsToolingUnavailable(string errorText)
    {
        Assert.Equal(LapsErrorCode.LapsToolingUnavailable, LapsDecryptorErrorMapper.Map(errorText));
    }

    [Theory]
    [InlineData("The caller is not authorized to decrypt the password.")]
    [InlineData("Unauthorized: you are not in the authorized decryptors group.")]
    [InlineData("Failed to decrypt the encrypted password: access is denied.")]
    [InlineData("Decryption failed because permission was refused.")]
    public void Map_NotAuthorized_IsNotAuthorizedDecryptor(string errorText)
    {
        Assert.Equal(LapsErrorCode.NotAuthorizedDecryptor, LapsDecryptorErrorMapper.Map(errorText));
    }

    [Theory]
    [InlineData("The directory service is unavailable for an unspecified reason.")]
    [InlineData("Something unexpected happened.")]
    public void Map_OtherFailure_IsDecryptionFailed(string errorText)
    {
        Assert.Equal(LapsErrorCode.DecryptionFailed, LapsDecryptorErrorMapper.Map(errorText));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Map_EmptyOrNull_IsDecryptionFailed(string? errorText)
    {
        Assert.Equal(LapsErrorCode.DecryptionFailed, LapsDecryptorErrorMapper.Map(errorText));
    }
}
