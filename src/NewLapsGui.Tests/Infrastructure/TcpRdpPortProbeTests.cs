using System.Net;
using System.Net.Sockets;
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

    [Ipv6LoopbackFact]
    public async Task IsReachable_Ipv6LoopbackPort_ReturnsTrue()
    {
        var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var probe = new TcpRdpPortProbe(port);

            bool reachable = await probe.IsReachableAsync("::1", TimeSpan.FromSeconds(2));

            Assert.True(reachable);
        }
        finally
        {
            listener.Stop();
        }
    }

    private sealed class Ipv6LoopbackFactAttribute : FactAttribute
    {
        public Ipv6LoopbackFactAttribute()
        {
            if (!Socket.OSSupportsIPv6)
            {
                Skip = "IPv6 loopback is not supported by this OS.";
            }
        }
    }
}
