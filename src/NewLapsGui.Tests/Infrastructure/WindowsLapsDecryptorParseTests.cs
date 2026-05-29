using NewLapsGui.Core;
using NewLapsGui.Infrastructure.Laps;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

public sealed class WindowsLapsDecryptorParseTests
{
    [Fact]
    public void Parse_ObjectJson_ReturnsAccountAndPassword()
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            """{"Account":"Administrator","Password":"P@ssw0rd-xyz","ComputerName":"PC001"}""");

        Assert.True(result.IsSuccess);
        Assert.Equal("Administrator", result.Value!.AccountName);
        Assert.Equal("P@ssw0rd-xyz", result.Value.Password);
    }

    [Fact]
    public void Parse_ArrayJson_UsesFirstElement()
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            """[{"Account":"Admin","Password":"pw"}]""");

        Assert.True(result.IsSuccess);
        Assert.Equal("Admin", result.Value!.AccountName);
        Assert.Equal("pw", result.Value.Password);
    }

    [Theory]
    [InlineData("""{"Account":"Admin"}""")]              // missing password
    [InlineData("""{"Password":"pw"}""")]                // missing account
    [InlineData("""{"Account":1,"Password":"pw"}""")]    // wrong type
    [InlineData("[]")]                                   // empty array
    [InlineData("not json")]                             // malformed
    public void Parse_BadOutput_ReturnsDecryptionFailed(string json)
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(json);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.DecryptionFailed, result.ErrorCode);
    }

    [Fact]
    public void Parse_FailureDiagnostic_NeverEchoesThePassword()
    {
        // Account missing but a password value present: the diagnostic must not leak it.
        const string json = """{"Password":"TOP-SECRET-PW"}""";

        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(json);

        Assert.False(result.IsSuccess);
        Assert.DoesNotContain("TOP-SECRET-PW", result.Diagnostic ?? string.Empty);
    }
}
