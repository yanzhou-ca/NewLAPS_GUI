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
    public void LocalUserName_Ipv6Host_UsesBracketsAndPreservesLocalAccountSpaces()
        => Assert.Equal(
            "[2001:db8::1]\\Local User",
            RdpSessionTarget.LocalUserName("2001:db8::1", "Local User"));

    [Theory]
    [InlineData("PC 001", "Administrator")]
    [InlineData("CORP\\PC001", "Administrator")]
    [InlineData("PC001", "CORP\\Administrator")]
    [InlineData("PC001", "administrator@corp.local")]
    public void LocalUserName_RejectsUnsafeHostOrAccount(string computerName, string accountName)
        => Assert.Throws<ArgumentException>(
            () => RdpSessionTarget.LocalUserName(computerName, accountName));

    [Fact]
    public void MstscArguments_ConnectsToTheGivenComputerAndPromptsForCredentials()
        => Assert.Equal("/v:PC001 /prompt", RdpSessionTarget.MstscArguments("PC001"));

    [Fact]
    public void MstscArguments_Ipv6Host_IsPassedWithoutLocalUserNameBrackets()
        => Assert.Equal("/v:2001:db8::1 /prompt", RdpSessionTarget.MstscArguments("2001:db8::1"));

    [Theory]
    [InlineData("PC 001")]
    [InlineData("CORP\\PC001")]
    [InlineData("PC001/evil")]
    [InlineData("*.corp.local")]
    [InlineData("-PC001")]
    public void MstscArguments_RejectsUnsafeHost(string computerName)
        => Assert.Throws<ArgumentException>(() => RdpSessionTarget.MstscArguments(computerName));

    [Theory]
    [InlineData("PC001", true)]
    [InlineData("123", true)]
    [InlineData("svc-laps.admin", true)]
    [InlineData("PC_001", true)]
    [InlineData("_PC001", true)]
    [InlineData("PC001.corp.local.", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("2001:db8::1", true)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("PC 001", false)]
    [InlineData("PC\"001", false)]
    [InlineData("PC\t001", false)]
    [InlineData("PC\n001", false)]
    [InlineData("CORP\\PC001", false)]
    [InlineData("CORP/PC001", false)]
    [InlineData("*.corp.local", false)]
    [InlineData("PC?.corp.local", false)]
    [InlineData("-PC001", false)]
    [InlineData("PC-.corp.local", false)]
    [InlineData(".PC001", false)]
    [InlineData("PC..001", false)]
    [InlineData("PC:001", false)]
    [InlineData("999.999.999.999", false)]
    [InlineData("2001:db8:::1", false)]
    public void IsSafeHostName_AcceptsOnlySemanticDnsNetbiosOrIpHosts(string value, bool expected)
        => Assert.Equal(expected, RdpSessionTarget.IsSafeHostName(value));

    [Theory]
    [InlineData("Administrator", true)]
    [InlineData("Local User", true)]
    [InlineData("User.Name", true)]
    [InlineData("user_name", true)]
    [InlineData("12345678901234567890", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("...", false)]
    [InlineData(". .", false)]
    [InlineData(".user", false)]
    [InlineData("user.", false)]
    [InlineData("CORP\\user", false)]
    [InlineData("user@corp.local", false)]
    [InlineData("123456789012345678901", false)]
    [InlineData("bad\"name", false)]
    [InlineData("bad/name", false)]
    [InlineData("bad\\name", false)]
    [InlineData("bad[name", false)]
    [InlineData("bad]name", false)]
    [InlineData("bad:name", false)]
    [InlineData("bad;name", false)]
    [InlineData("bad|name", false)]
    [InlineData("bad=name", false)]
    [InlineData("bad,name", false)]
    [InlineData("bad+name", false)]
    [InlineData("bad*name", false)]
    [InlineData("bad?name", false)]
    [InlineData("bad<name", false)]
    [InlineData("bad>name", false)]
    [InlineData("bad\tname", false)]
    [InlineData("bad\nname", false)]
    public void IsSafeLocalAccountName_AcceptsOnlyUnqualifiedWindowsLocalAccounts(string value, bool expected)
        => Assert.Equal(expected, RdpSessionTarget.IsSafeLocalAccountName(value));
}
