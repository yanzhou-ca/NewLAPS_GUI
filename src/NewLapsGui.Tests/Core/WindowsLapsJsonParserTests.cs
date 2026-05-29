using NewLapsGui.Core;
using NewLapsGui.Core.Laps;
using Xunit;

namespace NewLapsGui.Tests.Core;

public sealed class WindowsLapsJsonParserTests
{
    private readonly WindowsLapsJsonParser _parser = new();

    [Fact]
    public void Parse_ValidJson_ReturnsAccountAndPassword()
    {
        var result = _parser.Parse("""{"n":"Administrator","t":"1da9e3b","p":"P@ssw0rd-abc123"}""");

        Assert.True(result.IsSuccess);
        Assert.Equal("Administrator", result.Value!.AccountName);
        Assert.Equal("P@ssw0rd-abc123", result.Value.Password);
    }

    [Fact]
    public void Parse_CustomAccountName_IsPreserved()
    {
        var result = _parser.Parse("""{"n":"LapsAdmin","t":"0","p":"secret"}""");

        Assert.True(result.IsSuccess);
        Assert.Equal("LapsAdmin", result.Value!.AccountName);
        Assert.Equal("secret", result.Value.Password);
    }

    [Fact]
    public void Parse_IgnoresExtraAndOrderingOfFields()
    {
        var result = _parser.Parse("""{"p":"pw","extra":42,"n":"acct","t":"x"}""");

        Assert.True(result.IsSuccess);
        Assert.Equal("acct", result.Value!.AccountName);
        Assert.Equal("pw", result.Value.Password);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Parse_EmptyOrWhitespace_ReturnsUnknownFailure(string json)
    {
        var result = _parser.Parse(json);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.Unknown, result.ErrorCode);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{ broken json ")]
    public void Parse_MalformedJson_ReturnsUnknownFailure(string json)
    {
        var result = _parser.Parse(json);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.Unknown, result.ErrorCode);
    }

    [Theory]
    [InlineData("""{"n":"acct"}""")]               // missing password
    [InlineData("""{"p":"pw"}""")]                 // missing account
    [InlineData("""{"n":123,"p":"pw"}""")]         // account wrong type
    [InlineData("""{"n":"acct","p":456}""")]       // password wrong type
    [InlineData("""["n","p"]""")]                  // not an object
    public void Parse_MissingOrWrongTypedFields_ReturnsUnknownFailure(string json)
    {
        var result = _parser.Parse(json);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.Unknown, result.ErrorCode);
    }

    [Fact]
    public void Parse_FailureDiagnostic_NeverEchoesTheInputJson()
    {
        const string secretJson = """{"n":"acct","p":"TOP-SECRET-PW"}, trailing garbage""";

        var result = _parser.Parse(secretJson);

        Assert.False(result.IsSuccess);
        Assert.DoesNotContain("TOP-SECRET-PW", result.Diagnostic ?? string.Empty);
    }
}
