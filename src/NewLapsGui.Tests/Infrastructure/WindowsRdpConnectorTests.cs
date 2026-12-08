using System.Diagnostics;
using NewLapsGui.Core;
using NewLapsGui.Infrastructure.RemoteDesktop;
using NSubstitute;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

public sealed class WindowsRdpConnectorTests
{
    private readonly IRdpPortProbe _probe = Substitute.For<IRdpPortProbe>();
    private readonly FakeRdpEnvironment _env = new();
    private readonly WindowsRdpConnector _sut;

    public WindowsRdpConnectorTests()
        => _sut = new WindowsRdpConnector(_probe, _env);

    [Fact]
    public async Task PreflightAsync_RejectsUnsafeHostWithoutProbing()
    {
        Result<RdpPreflight> result = await _sut.PreflightAsync("PC01 /admin", "Administrator");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RdpTargetInvalid, result.ErrorCode);
        await _probe.DidNotReceiveWithAnyArgs().IsReachableAsync(default!, default, default);
    }

    [Fact]
    public async Task PreflightAsync_ReturnsUnreachableWhenPort3389Closed()
    {
        _probe.IsReachableAsync("PC01", WindowsRdpConnector.ProbeTimeout, Arg.Any<CancellationToken>())
            .Returns(false);

        Result<RdpPreflight> result = await _sut.PreflightAsync("PC01", "Administrator");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RdpHostUnreachable, result.ErrorCode);
    }

    [Fact]
    public async Task PreflightAsync_ReturnsClientUnavailableWhenMstscMissing()
    {
        _probe.IsReachableAsync("PC01", WindowsRdpConnector.ProbeTimeout, Arg.Any<CancellationToken>())
            .Returns(true);
        _env.MstscExists = false;

        Result<RdpPreflight> result = await _sut.PreflightAsync("PC01", "Administrator");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RdpClientUnavailable, result.ErrorCode);
    }

    [Fact]
    public async Task LaunchAsync_StagesLapsUsernameHintAndStartsMstscWithPrompt()
    {
        var preflight = new RdpPreflight("PC01", "LocalAdmin");

        Result result = await _sut.LaunchAsync(preflight);

        Assert.True(result.IsSuccess);
        Assert.Equal("PC01\\LocalAdmin", _env.StagedUserName);
        Assert.NotNull(_env.LastStartInfo);
        Assert.Equal(@"C:\Windows\System32\mstsc.exe", _env.LastStartInfo!.FileName);
        Assert.Equal("/v:PC01 /prompt", _env.LastStartInfo.Arguments);
        Assert.False(_env.LastStartInfo.UseShellExecute);
    }

    [Fact]
    public async Task LaunchAsync_RestoresPreviousHintWhenStartFails()
    {
        _env.ReturnNullOnStart = true;
        var preflight = new RdpPreflight("PC01", "LocalAdmin");

        Result result = await _sut.LaunchAsync(preflight);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RdpClientUnavailable, result.ErrorCode);
        Assert.True(_env.WasRestored);
    }

    private sealed class FakeRdpEnvironment : IRdpClientEnvironment
    {
        public bool MstscExists { get; set; } = true;
        public bool ReturnNullOnStart { get; set; }
        public string? StagedUserName { get; private set; }
        public bool WasRestored { get; private set; }
        public ProcessStartInfo? LastStartInfo { get; private set; }

        public string ResolveMstscPath() => @"C:\Windows\System32\mstsc.exe";
        public bool FileExists(string path) => MstscExists;

        public (bool HadPrevious, string? PreviousValue) StageUsernameHint(string computerName, string userName)
        {
            StagedUserName = userName;
            return (true, @"CORP\olduser");
        }

        public void RestoreUsernameHint(string computerName, string stagedUserName, bool hadPrevious, string? previousValue)
            => WasRestored = true;

        public Process? Start(ProcessStartInfo startInfo)
        {
            LastStartInfo = startInfo;
            return ReturnNullOnStart ? null : new Process();
        }
    }
}
