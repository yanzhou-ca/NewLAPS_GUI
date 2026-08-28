using NewLapsGui.App;
using NewLapsGui.Core;
using Xunit;

namespace NewLapsGui.Tests.Ui;

public sealed class StatusMessagesTests
{
    [Fact]
    public void Get_EveryDefinedErrorCode_HasNonEmptyMessage()
    {
        foreach (LapsErrorCode code in (LapsErrorCode[])Enum.GetValues(typeof(LapsErrorCode)))
        {
            Assert.False(string.IsNullOrWhiteSpace(StatusMessages.Get(code)), $"No message for {code}.");
        }
    }

    [Fact]
    public void Get_UnrecognizedValue_ReturnsFallbackMessage()
    {
        Assert.False(string.IsNullOrWhiteSpace(StatusMessages.Get((LapsErrorCode)9999)));
    }

    [Theory]
    [InlineData(LapsErrorCode.ComputerNotFound)]
    [InlineData(LapsErrorCode.NotAuthorizedDecryptor)]
    [InlineData(LapsErrorCode.RotateAccessDenied)]
    [InlineData(LapsErrorCode.RdpClientUnavailable)]
    [InlineData(LapsErrorCode.RdpCredentialStoreFailed)]
    [InlineData(LapsErrorCode.RdpHostUnreachable)]
    [InlineData(LapsErrorCode.LapsPasswordNotVisible)]
    public void Get_DistinctCodes_ProduceDistinctMessages(LapsErrorCode code)
    {
        // A specific code must not collapse to the generic fallback.
        Assert.NotEqual(StatusMessages.Get((LapsErrorCode)9999), StatusMessages.Get(code));
    }
}
