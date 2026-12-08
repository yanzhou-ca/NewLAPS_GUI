using NewLapsGui.Core;
using NewLapsGui.Core.Laps;
using Xunit;

namespace NewLapsGui.Tests.Core;

public sealed class WindowsLapsJsonParserTests
{
    private readonly WindowsLapsJsonParser _sut = new();

    [Fact]
    public void Parse_ValidJson_ReturnsAccountAndPassword()
    {
        Result<LapsCredential> result = _sut.Parse("{\"n\":\"LocalAdmin\",\"t\":\"1d97a0000000000\",\"p\":\"S3cr3t!Pass\"}");

        Assert.True(result.IsSuccess);
        Assert.Equal("LocalAdmin", result.Value!.AccountName);
        Assert.Equal("S3cr3t!Pass", result.Value.Password);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{}")]
    [InlineData("{\"n\":\"LocalAdmin\"}")]
    [InlineData("{\"p\":\"secret\"}")]
    [InlineData("{\"n\":\"\",\"p\":\"secret\"}")]
    [InlineData("{\"n\":\"LocalAdmin\",\"p\":\"   \"}")]
    [InlineData("not-json")]
    public void Parse_InvalidOrIncompleteJson_FailsWithoutEchoingSecret(string input)
    {
        Result<LapsCredential> result = _sut.Parse(input);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.Unknown, result.ErrorCode);
        if (!string.IsNullOrWhiteSpace(input))
        {
            Assert.DoesNotContain(input, result.Diagnostic ?? string.Empty);
        }
    }

    [Fact]
    public void Parse_OversizedPayload_FailsBeforeDeserialization()
    {
        string oversized = new string('a', WindowsLapsJsonParser.MaxJsonLength + 1);

        Result<LapsCredential> result = _sut.Parse(oversized);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.Unknown, result.ErrorCode);
    }
}
