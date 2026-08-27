using NewLapsGui.Infrastructure.RemoteDesktop;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

public sealed class TcpRdpPortProbeTests
{
    [Theory]
    [InlineData("")]
    [InlineData("PC 001")]
    [InlineData("PC\"001")]
    public async Task IsReachable_UnsafeHost_ShortCircuitsToFalse(string host)
    {
        var probe = new TcpRdpPortProbe();

        bool reachable = await probe.IsReachableAsync(host, TimeSpan.FromSeconds(1));

        Assert.False(reachable);
    }
}
