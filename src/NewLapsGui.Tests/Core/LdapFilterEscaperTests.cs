using NewLapsGui.Core;
using Xunit;

namespace NewLapsGui.Tests.Core;

public sealed class LdapFilterEscaperTests
{
    [Theory]
    [InlineData("*", @"\2a")]
    [InlineData("(", @"\28")]
    [InlineData(")", @"\29")]
    [InlineData("\\", @"\5c")]
    [InlineData("\0", @"\00")]
    [InlineData("/", @"\2f")]
    public void Escape_EscapesEachSpecialCharacter(string input, string expected)
    {
        Assert.Equal(expected, LdapFilterEscaper.Escape(input));
    }

    [Theory]
    [InlineData("PC001")]
    [InlineData("WORKSTATION-42")]
    [InlineData("a.b_c")]
    public void Escape_LeavesNormalNamesUnchanged(string input)
    {
        Assert.Equal(input, LdapFilterEscaper.Escape(input));
    }

    [Fact]
    public void Escape_EscapesAllSpecialsWithinAMixedValue()
    {
        // An injection attempt mixing several specials must be fully neutralized.
        Assert.Equal(@"PC\2a\29\28\5cx", LdapFilterEscaper.Escape("PC*)(\\x"));
    }

    [Fact]
    public void Escape_EmptyString_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, LdapFilterEscaper.Escape(string.Empty));
    }

    [Fact]
    public void Escape_Null_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => LdapFilterEscaper.Escape(null!));
    }
}
