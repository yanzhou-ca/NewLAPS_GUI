using System.Net;
using System.Net.Sockets;
using NewLapsGui.Infrastructure.RemoteDesktop;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

/// <summary>
/// Optional integration tests for <see cref="TcpRdpPortProbe"/> against a real loopback
/// listener. They open a local TCP port and are tagged <c>Integration</c> so the autonomous
/// gate (<c>--filter Category!=Integration</c>) skips them, matching how the LDAP integration
/// tests treat real-network I/O.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TcpRdpPortProbeIntegrationTests
{
    [Fact]
    public async Task IsReachable_OpenLoopbackPort_ReturnsTrue()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var probe = new TcpRdpPortProbe(port);

            bool reachable = await probe.IsReachableAsync("127.0.0.1", TimeSpan.FromSeconds(2));

            Assert.True(reachable);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task IsReachable_ClosedLoopbackPort_ReturnsFalse()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop(); // free the port with no listener -> connection refused

        var probe = new TcpRdpPortProbe(port);

        bool reachable = await probe.IsReachableAsync("127.0.0.1", TimeSpan.FromSeconds(2));

        Assert.False(reachable);
    }
}
