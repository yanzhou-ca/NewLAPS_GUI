using NewLapsGui.Infrastructure.RemoteDesktop;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

public sealed class RdpSessionTargetTests
{
    [Fact]
    public void TargetName_UsesTheTermsrvPrefixTheRdpClientLooksUp()
        => Assert.Equal("TERMSRV/PC001", RdpSessionTarget.TargetName("PC001"));

    [Fact]
    public void HostFromTargetName_InvertsTargetName()
        => Assert.Equal("PC001", RdpSessionTarget.HostFromTargetName(RdpSessionTarget.TargetName("PC001")));

    [Fact]
    public void LocalUserName_ForcesLocalAccountResolutionOnTheTarget()
        => Assert.Equal("PC001\\Administrator", RdpSessionTarget.LocalUserName("PC001", "Administrator"));

    [Fact]
    public void MstscArguments_ConnectsToTheGivenComputer()
        => Assert.Equal("/v:PC001", RdpSessionTarget.MstscArguments("PC001"));

    [Theory]
    [InlineData("PC001", true)]
    [InlineData("Administrator", true)]
    [InlineData("svc-laps.admin", true)]
    [InlineData("", false)]
    [InlineData("PC 001", false)]
    [InlineData("PC\"001", false)]
    [InlineData("PC\t001", false)]
    [InlineData("PC\n001", false)]
    public void IsSafeToken_RejectsValuesThatCannotTravelUnquoted(string value, bool expected)
        => Assert.Equal(expected, RdpSessionTarget.IsSafeToken(value));
}
