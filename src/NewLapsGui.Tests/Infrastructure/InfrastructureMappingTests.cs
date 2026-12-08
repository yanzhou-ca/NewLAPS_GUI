using System.DirectoryServices.Protocols;
using NewLapsGui.Core;
using NewLapsGui.Infrastructure.Directory;
using NewLapsGui.Infrastructure.RemoteDesktop;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

/// <summary>
/// Consolidated unit tests for LDAP error mapping, post-send rotation ambiguity,
/// suggestion truncation, and RDP port-probe host safety short-circuiting.
/// </summary>
public sealed class InfrastructureMappingTests
{
    [Theory]
    [InlineData(ResultCode.InsufficientAccessRights, false, LapsErrorCode.ReadAccessDenied)]
    [InlineData(ResultCode.InsufficientAccessRights, true, LapsErrorCode.RotateAccessDenied)]
    [InlineData(ResultCode.NoSuchObject, false, LapsErrorCode.ComputerNotFound)]
    [InlineData(ResultCode.Unavailable, false, LapsErrorCode.DomainControllerUnreachable)]
    public void LdapErrorMapper_MapsExpectedResultCodes(
        ResultCode code, bool isModify, LapsErrorCode expected)
    {
        LdapOperation op = isModify ? LdapOperation.Modify : LdapOperation.Read;
        Assert.Equal(expected, LdapErrorMapper.MapResultCode(code, op));
    }

    [Fact]
    public void ProcessSimilarComputerNamesResponse_StripsDollarAndCapsAtMaxResults()
    {
        Result<IReadOnlyList<string>> result = LdapDirectoryService.ProcessSimilarComputerNamesResponse(
            ResultCode.SizeLimitExceeded,
            new[] { "PC001$", "PC002$", "PC003$", "PC004$" },
            maxResults: 3,
            diagnostic: null);

        Assert.True(result.IsSuccess);
        Assert.Equal(new[] { "PC001", "PC002", "PC003" }, result.Value);
    }

    [Fact]
    public void SendModify_ReturnsRotationOutcomeUnknownOnPostSendTimeoutOrCancellation()
    {
        Result onLdapDrop = LdapDirectoryService.SendModify(
            () => throw new LdapException(85, "timeout"),
            CancellationToken.None);
        Assert.False(onLdapDrop.IsSuccess);
        Assert.Equal(LapsErrorCode.RotationOutcomeUnknown, onLdapDrop.ErrorCode);

        Result onCancelAfterSend = LdapDirectoryService.SendModify(
            () => throw new OperationCanceledException(),
            CancellationToken.None);
        Assert.False(onCancelAfterSend.IsSuccess);
        Assert.Equal(LapsErrorCode.RotationOutcomeUnknown, onCancelAfterSend.ErrorCode);
    }

    [Fact]
    public async Task TcpRdpPortProbe_ShortCircuitsUnsafeHostNameWithoutConnecting()
    {
        var probe = new TcpRdpPortProbe();
        bool reachable = await probe.IsReachableAsync("bad host /v", TimeSpan.FromMilliseconds(200));
        Assert.False(reachable);
    }
}
