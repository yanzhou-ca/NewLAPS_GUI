using NewLapsGui.Core;
using NewLapsGui.Infrastructure.RemoteDesktop;
using NSubstitute;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

public sealed class WindowsRdpConnectorTests
{
    private readonly IRdpPortProbe _probe = Substitute.For<IRdpPortProbe>();

    [Fact]
    public async Task Connect_HostUnreachable_FailsFastWithRdpHostUnreachable()
    {
        _probe.IsReachableAsync("PC001", Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(false));
        var connector = new WindowsRdpConnector(_probe);

        Result result = await connector.ConnectAsync("PC001", "Administrator", "secret");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RdpHostUnreachable, result.ErrorCode);
        await _probe.Received(1)
            .IsReachableAsync("PC001", WindowsRdpConnector.ProbeTimeout, Arg.Any<CancellationToken>());
    }
}
