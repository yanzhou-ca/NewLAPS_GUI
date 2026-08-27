using NewLapsGui.App;
using Xunit;

namespace NewLapsGui.Tests.Ui;

public sealed class SystemThemeTests
{
    [Fact]
    public void IsDarkTheme_Zero_IsDark()
        => Assert.True(SystemTheme.IsDarkTheme(0));

    [Fact]
    public void IsDarkTheme_One_IsLight()
        => Assert.False(SystemTheme.IsDarkTheme(1));

    [Fact]
    public void IsDarkTheme_Null_IsLight()
        => Assert.False(SystemTheme.IsDarkTheme(null));

    [Fact]
    public void IsDarkTheme_OtherValue_IsLight()
        => Assert.False(SystemTheme.IsDarkTheme(42));
}
