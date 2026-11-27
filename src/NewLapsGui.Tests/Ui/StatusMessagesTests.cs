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

    [Fact]
    public void ClipboardMessages_AreSpecificAndDistinct()
    {
        string generic = StatusMessages.Get((LapsErrorCode)9999);

        Assert.False(string.IsNullOrWhiteSpace(StatusMessages.ClipboardBusy));
        Assert.False(string.IsNullOrWhiteSpace(StatusMessages.ClipboardClearFailed));
        Assert.NotEqual(StatusMessages.ClipboardBusy, generic);
        Assert.NotEqual(StatusMessages.ClipboardClearFailed, generic);
        Assert.NotEqual(StatusMessages.ClipboardBusy, StatusMessages.ClipboardClearFailed);
    }

    [Fact]
    public void Get_RdpHostUnreachable_SaysPasswordRemainsAvailableInTheResult()
    {
        Assert.Equal(
            "Can't reach the computer — it's offline, Remote Desktop isn't enabled on it, or the "
                + "Remote Desktop port (3389) is blocked. The password remains available in the result, "
                + "even while hidden; reveal or copy it to connect manually.",
            StatusMessages.Get(LapsErrorCode.RdpHostUnreachable));
    }

    [Fact]
    public void Get_RdpUsernameHintFailed_ExplainsUsernameHintCouldNotBePrepared()
    {
        Assert.Equal(
            "The Remote Desktop username hint could not be prepared, so Remote Desktop was not started.",
            StatusMessages.Get(LapsErrorCode.RdpUsernameHintFailed));
    }

    [Fact]
    public void Get_RdpTargetInvalid_ExplainsUnsafeNamesInsteadOfBlamingClientAvailability()
    {
        string message = StatusMessages.Get(LapsErrorCode.RdpTargetInvalid);

        Assert.Contains("computer or account name", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not safe", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mstsc", message, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(StatusMessages.Get(LapsErrorCode.RdpClientUnavailable), message);
    }

    [Fact]
    public void Get_RotationOutcomeUnknown_WarnsToQueryAgain()
    {
        string message = StatusMessages.Get(LapsErrorCode.RotationOutcomeUnknown);

        Assert.Contains("could not be confirmed", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("query again", message, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(StatusMessages.Get(LapsErrorCode.Unknown), message);
    }

    [Theory]
    [InlineData(LapsErrorCode.ComputerNotFound)]
    [InlineData(LapsErrorCode.NotAuthorizedDecryptor)]
    [InlineData(LapsErrorCode.RotateAccessDenied)]
    [InlineData(LapsErrorCode.RotationOutcomeUnknown)]
    [InlineData(LapsErrorCode.RdpClientUnavailable)]
    [InlineData(LapsErrorCode.RdpTargetInvalid)]
    [InlineData(LapsErrorCode.RdpUsernameHintFailed)]
    [InlineData(LapsErrorCode.RdpHostUnreachable)]
    [InlineData(LapsErrorCode.LapsPasswordNotVisible)]
    public void Get_DistinctCodes_ProduceDistinctMessages(LapsErrorCode code)
    {
        // A specific code must not collapse to the generic fallback.
        Assert.NotEqual(StatusMessages.Get((LapsErrorCode)9999), StatusMessages.Get(code));
    }
}
