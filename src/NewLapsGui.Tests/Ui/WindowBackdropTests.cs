using NewLapsGui.App;
using Xunit;

namespace NewLapsGui.Tests.Ui;

public sealed class WindowBackdropTests
{
    [Theory]
    [InlineData(22000, true)]  // first Win11 build
    [InlineData(22631, true)]  // Win11 22H2
    [InlineData(26100, true)]  // Win11 24H2
    [InlineData(19045, false)] // Win10 22H2
    [InlineData(17763, false)] // Win10 1809
    public void IsWindows11_BuildThreshold(int build, bool expected)
        => Assert.Equal(expected, WindowBackdrop.IsWindows11(build));
}
