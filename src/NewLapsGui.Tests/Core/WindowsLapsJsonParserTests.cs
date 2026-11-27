using NewLapsGui.Core;
using NewLapsGui.Core.Laps;
using Xunit;

namespace NewLapsGui.Tests.Core;

public sealed class WindowsLapsJsonParserTests
{
    private const int JsonSizeLimit = 64 * 1024;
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
    [InlineData("""{"n":null,"p":"pw"}""")]
    [InlineData("""{"n":"acct","p":null}""")]
    [InlineData("""{"n":"","p":"pw"}""")]
    [InlineData("""{"n":"   ","p":"pw"}""")]
    [InlineData("""{"n":"\t\r\n","p":"pw"}""")]
    [InlineData("""{"n":"acct","p":""}""")]
    [InlineData("""{"n":"acct","p":"   "}""")]
    [InlineData("""{"n":"acct","p":"\t\r\n"}""")]
    public void Parse_NullOrBlankAccountOrPassword_ReturnsUnknownFailure(string json)
    {
        var result = _parser.Parse(json);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.Unknown, result.ErrorCode);
    }

    [Fact]
    public void Parse_OversizedJson_ReturnsUnknownFailureBeforeMemberValidation()
    {
        // A duplicate member would fail validation anyway. The size-specific diagnostic proves the
        // bounded length guard ran before the validator or deserializer touched this input.
        string json = "{\"n\":\"acct\",\"n\":\"other\",\"p\":\"pw\",\"padding\":\""
            + new string('x', JsonSizeLimit) + "\"}";
        Assert.True(json.Length > JsonSizeLimit);

        var result = _parser.Parse(json);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.Unknown, result.ErrorCode);
        Assert.Contains("maximum length", result.Diagnostic ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_JsonAtSizeLimit_RemainsValid()
    {
        const string prefix = "{\"n\":\"acct\",\"p\":\"";
        const string suffix = "\"}";
        string password = new string('p', JsonSizeLimit - prefix.Length - suffix.Length);
        string json = prefix + password + suffix;
        Assert.Equal(JsonSizeLimit, json.Length);

        var result = _parser.Parse(json);

        Assert.True(result.IsSuccess);
        Assert.Equal("acct", result.Value!.AccountName);
        Assert.Equal(password, result.Value.Password);
    }

    [Theory]
    [InlineData(64)]
    [InlineData(65)]
    public void UniqueMemberJsonValidator_EnforcesExactContainerDepthBoundary(int depth)
    {
        string json = new string('[', depth) + "null" + new string(']', depth);

        if (depth == 64)
        {
            UniqueMemberJsonValidator.Validate(json);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => UniqueMemberJsonValidator.Validate(json));
        }
    }

    [Theory]
    [InlineData(64)]
    [InlineData(65)]
    public void UniqueMemberJsonValidator_EmptyContainersAlsoObeyDepthBoundary(int depth)
    {
        string json = new string('[', depth) + new string(']', depth);

        if (depth == 64)
        {
            UniqueMemberJsonValidator.Validate(json);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => UniqueMemberJsonValidator.Validate(json));
        }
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

    [Theory]
    [InlineData("""{"n":"acct","n":"other","p":"pw"}""")]
    [InlineData("""{"n":"acct","p":"pw","p":"TOP-SECRET-PW"}""")]
    public void Parse_DuplicateAccountOrPassword_ReturnsUnknownFailureWithoutSecrets(string json)
    {
        const string secret = "TOP-SECRET-PW";

        var result = _parser.Parse(json);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.Unknown, result.ErrorCode);
        Assert.DoesNotContain(secret, result.Diagnostic ?? string.Empty);
    }

    [Theory]
    [InlineData("""{"n":"acct","p":"pw","extra":{"nested":{"p":"first","p":"second"}}}""")]
    [InlineData("""[{"n":"acct","p":"pw","extra":{"nested":{"n":"first","n":"second"}}}]""")]
    public void Parse_DuplicateNestedMember_ReturnsUnknownFailure(string json)
    {
        var result = _parser.Parse(json);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.Unknown, result.ErrorCode);
    }

    [Theory]
    [InlineData("""{"nested":{"\u006e":"first","n":"second"},"n":"acct","p":"pw"}""")]
    [InlineData("""{"nested":{"n":"first","\u006e":"second"},"n":"acct","p":"pw"}""")]
    public void Parse_DuplicateEscapedMemberName_ReturnsUnknownFailure(string json)
    {
        var result = _parser.Parse(json);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.Unknown, result.ErrorCode);
    }

    [Fact]
    public void Parse_MemberNamesInsideStrings_RemainValid()
    {
        var result = _parser.Parse(
            """{"extra":"n","nested":{"name":1},"extraText":"n\":\"not a member\"","n":"acct","p":"pw"}""");

        Assert.True(result.IsSuccess);
        Assert.Equal("acct", result.Value!.AccountName);
        Assert.Equal("pw", result.Value.Password);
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
