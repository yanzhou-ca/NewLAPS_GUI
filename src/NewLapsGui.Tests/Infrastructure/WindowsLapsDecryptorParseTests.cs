using NewLapsGui.Core;
using NewLapsGui.Infrastructure.Laps;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

public sealed class WindowsLapsDecryptorParseTests
{
    private const string DistinguishedName = "CN=PC001,OU=Workstations,DC=corp,DC=local";

    [Theory]
    [InlineData("EncryptedPassword")]
    public void Parse_ValidEncryptedOutput_ReturnsAccountAndPassword(string source)
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            $$"""{"DistinguishedName":"{{DistinguishedName}}","DecryptionStatus":"Success","Source":"{{source}}","Account":"Administrator","Password":"P@ssw0rd-xyz","ComputerName":"PC001"}""",
            DistinguishedName);

        Assert.True(result.IsSuccess, result.Diagnostic);
        Assert.Equal("Administrator", result.Value!.AccountName);
        Assert.Equal("P@ssw0rd-xyz", result.Value.Password);
        Assert.Null(result.Value.ExpirationTime);
    }

    [Fact]
    public void Parse_NumericDecryptionStatusAndSource_ReturnsAccountAndPassword()
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            $$"""{"DistinguishedName":"{{DistinguishedName}}","DecryptionStatus":1,"Source":3,"Account":"Administrator","Password":"P@ssw0rd-xyz","ComputerName":"PC001"}""",
            DistinguishedName);

        Assert.True(result.IsSuccess, result.Diagnostic);
        Assert.Equal("Administrator", result.Value!.AccountName);
        Assert.Equal("P@ssw0rd-xyz", result.Value.Password);
        Assert.Null(result.Value.ExpirationTime);
    }

    [Theory]
    [InlineData("\"EncryptedDSRMPassword\"")]
    [InlineData("5")]
    public void Parse_DsrmSource_ReturnsDecryptionFailedWithoutPassword(string sourceJson)
    {
        const string password = "TOP-SECRET-DSRM-PW";
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            $$"""{"DistinguishedName":"{{DistinguishedName}}","DecryptionStatus":"Success","Source":{{sourceJson}},"Account":"Administrator","Password":"{{password}}"}""",
            DistinguishedName);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Value);
        Assert.Equal(LapsErrorCode.DecryptionFailed, result.ErrorCode);
        Assert.DoesNotContain(password, result.Diagnostic ?? string.Empty);
    }

    [Fact]
    public void Parse_IsoExpirationTimestamp_ReturnsCredentialExpiration()
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            $$"""{"DistinguishedName":"{{DistinguishedName}}","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Administrator","Password":"P@ssw0rd-xyz","ExpirationTimestamp":"2026-06-05T14:30:00.0000000Z"}""",
            DistinguishedName);

        Assert.True(result.IsSuccess, result.Diagnostic);
        Assert.Equal(
            new DateTimeOffset(2026, 6, 5, 14, 30, 0, TimeSpan.Zero),
            result.Value!.ExpirationTime);
    }

    [Fact]
    public void Parse_WindowsPowerShell51DateExpirationTimestamp_ReturnsUtcExpiration()
    {
        // Windows PowerShell 5.1 ConvertTo-Json writes a raw DateTime as "\/Date(ms)\/", which
        // JavaScriptSerializer turns into a DateTime rather than a string.
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            $$"""{"DistinguishedName":"{{DistinguishedName}}","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Administrator","Password":"P@ssw0rd-xyz","ExpirationTimestamp":"\/Date(1796137200000)\/"}""",
            DistinguishedName);

        Assert.True(result.IsSuccess, result.Diagnostic);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1796137200000), result.Value!.ExpirationTime);
        Assert.Equal(TimeSpan.Zero, result.Value.ExpirationTime!.Value.Offset);
    }

    [Fact]
    public void Parse_NullExpirationTimestamp_ReturnsNullExpiration()
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            $$"""{"DistinguishedName":"{{DistinguishedName}}","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Administrator","Password":"P@ssw0rd-xyz","ExpirationTimestamp":null}""",
            DistinguishedName);

        Assert.True(result.IsSuccess, result.Diagnostic);
        Assert.Null(result.Value!.ExpirationTime);
    }

    [Theory]
    [InlineData("\"not-a-timestamp\"")]
    [InlineData("42")]
    public void Parse_InvalidExpirationTimestamp_ReturnsDecryptionFailedWithoutTimestamp(string expirationJson)
    {
        const string expiration = "not-a-timestamp";
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            $$"""{"DistinguishedName":"{{DistinguishedName}}","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Administrator","Password":"P@ssw0rd-xyz","ExpirationTimestamp":{{expirationJson}}}""",
            DistinguishedName);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.DecryptionFailed, result.ErrorCode);
        Assert.DoesNotContain(expiration, result.Diagnostic ?? string.Empty);
    }

    [Fact]
    public void Parse_NumericUnauthorizedDecryptionStatus_ReturnsNotAuthorizedDecryptorWithoutPassword()
    {
        const string password = "TOP-SECRET-PW";
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            $$"""{"DistinguishedName":"{{DistinguishedName}}","DecryptionStatus":2,"Source":3,"Account":"Admin","Password":"{{password}}"}""",
            DistinguishedName);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Value);
        Assert.Equal(LapsErrorCode.NotAuthorizedDecryptor, result.ErrorCode);
        Assert.DoesNotContain(password, result.Diagnostic ?? string.Empty);
    }

    [Fact]
    public void Parse_SingleElementArray_ReturnsAccountAndPassword()
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            $$"""[{"DistinguishedName":"{{DistinguishedName}}","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Admin","Password":"pw"}]""",
            DistinguishedName);

        Assert.True(result.IsSuccess, result.Diagnostic);
        Assert.Equal("Admin", result.Value!.AccountName);
        Assert.Equal("pw", result.Value.Password);
    }

    [Fact]
    public void Parse_DistinguishedNameDiffersOnlyByCase_ReturnsAccountAndPassword()
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            """{"DistinguishedName":"cn=pc001,ou=workstations,dc=CORP,dc=LOCAL","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Admin","Password":"pw"}""",
            DistinguishedName);

        Assert.True(result.IsSuccess, result.Diagnostic);
        Assert.Equal("pw", result.Value!.Password);
    }

    [Fact]
    public void Parse_MismatchingDistinguishedName_ReturnsDecryptionFailedWithoutPassword()
    {
        const string password = "TOP-SECRET-PW";
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            $$"""{"DistinguishedName":"CN=PC002,OU=Workstations,DC=corp,DC=local","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Admin","Password":"{{password}}"}""",
            DistinguishedName);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.DecryptionFailed, result.ErrorCode);
        Assert.DoesNotContain(password, result.Diagnostic ?? string.Empty);
    }

    [Theory]
    [InlineData("""{"DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Admin","Password":"pw"}""")]
    [InlineData("""{"DistinguishedName":42,"DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Admin","Password":"pw"}""")]
    [InlineData("""{"DistinguishedName":"","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Admin","Password":"pw"}""")]
    public void Parse_MissingOrInvalidDistinguishedName_ReturnsDecryptionFailed(string json)
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(json, DistinguishedName);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.DecryptionFailed, result.ErrorCode);
    }

    [Fact]
    public void Parse_ArrayJson_WithMultipleResults_ReturnsDecryptionFailed()
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            $$"""[{"DistinguishedName":"{{DistinguishedName}}","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Admin","Password":"pw"},{"DistinguishedName":"{{DistinguishedName}}","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Admin","Password":"other-pw"}]""",
            DistinguishedName);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.DecryptionFailed, result.ErrorCode);
        Assert.DoesNotContain("other-pw", result.Diagnostic ?? string.Empty);
    }

    [Theory]
    [InlineData("""{"DistinguishedName":"CN=PC001,OU=Workstations,DC=corp,DC=local","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Admin"}""")] // missing password
    [InlineData("""{"DistinguishedName":"CN=PC001,OU=Workstations,DC=corp,DC=local","DecryptionStatus":"Success","Source":"EncryptedPassword","Password":"pw"}""")] // missing account
    [InlineData("""{"DistinguishedName":"CN=PC001,OU=Workstations,DC=corp,DC=local","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":1,"Password":"pw"}""")] // wrong type
    [InlineData("""{"DistinguishedName":"CN=PC001,OU=Workstations,DC=corp,DC=local","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"","Password":"pw"}""")] // empty account
    [InlineData("""{"DistinguishedName":"CN=PC001,OU=Workstations,DC=corp,DC=local","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Admin","Password":"   "}""")] // blank password
    [InlineData("[]")] // empty array
    [InlineData("not json")] // malformed
    public void Parse_BadOutput_ReturnsDecryptionFailed(string json)
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(json, DistinguishedName);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.DecryptionFailed, result.ErrorCode);
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("NotApplicable")]
    [InlineData("success")]
    public void Parse_UnsuccessfulDecryptionStatus_ReturnsDecryptionFailed(string status)
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            $$"""{"DistinguishedName":"{{DistinguishedName}}","DecryptionStatus":"{{status}}","Source":"EncryptedPassword","Account":"Admin","Password":"pw"}""",
            DistinguishedName);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.DecryptionFailed, result.ErrorCode);
    }

    [Theory]
    [InlineData("Unauthorized")]
    [InlineData("NotAuthorized")]
    public void Parse_UnauthorizedStatus_ReturnsNotAuthorizedDecryptor(string status)
    {
        const string password = "TOP-SECRET-PW";
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            $$"""{"DistinguishedName":"{{DistinguishedName}}","DecryptionStatus":"{{status}}","Source":"EncryptedPassword","Account":"Admin","Password":"{{password}}"}""",
            DistinguishedName);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.NotAuthorizedDecryptor, result.ErrorCode);
        Assert.DoesNotContain(password, result.Diagnostic ?? string.Empty);
    }

    [Theory]
    [InlineData("CleartextPassword")]
    [InlineData("EncryptedPasswordHistory")]
    [InlineData("LegacyLapsCleartextPassword")]
    [InlineData("encryptedpassword")]
    public void Parse_WrongSource_ReturnsDecryptionFailed(string source)
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(
            $$"""{"DistinguishedName":"{{DistinguishedName}}","DecryptionStatus":"Success","Source":"{{source}}","Account":"Admin","Password":"pw"}""",
            DistinguishedName);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.DecryptionFailed, result.ErrorCode);
    }

    [Theory]
    [InlineData("""{"DistinguishedName":"CN=PC001,OU=Workstations,DC=corp,DC=local","DistinguishedName":"CN=PC002,OU=Workstations,DC=corp,DC=local","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Admin","Password":"pw"}""")]
    [InlineData("""{"DistinguishedName":"CN=PC001,OU=Workstations,DC=corp,DC=local","Password":"pw","Password":"TOP-SECRET-PW","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Admin"}""")]
    public void Parse_DuplicateDistinguishedNameOrPassword_ReturnsDecryptionFailedWithoutSecrets(string json)
    {
        const string secret = "TOP-SECRET-PW";

        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(json, DistinguishedName);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.DecryptionFailed, result.ErrorCode);
        Assert.DoesNotContain(secret, result.Diagnostic ?? string.Empty);
    }

    [Theory]
    [InlineData("""{"Metadata":{"Password":"first","Password":"second"},"DistinguishedName":"CN=PC001,OU=Workstations,DC=corp,DC=local","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Admin","Password":"pw"}""")]
    [InlineData("""[{"Metadata":{"Items":[{"DistinguishedName":"first","DistinguishedName":"second"}]},"DistinguishedName":"CN=PC001,OU=Workstations,DC=corp,DC=local","DecryptionStatus":"Success","Source":"EncryptedPassword","Account":"Admin","Password":"pw"}]""")]
    public void Parse_DuplicateNestedMember_ReturnsDecryptionFailed(string json)
    {
        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(json, DistinguishedName);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.DecryptionFailed, result.ErrorCode);
    }

    [Fact]
    public void Parse_FailureDiagnostic_NeverEchoesThePassword()
    {
        // Account missing but a password value present: the diagnostic must not leak it.
        const string json = """{"Password":"TOP-SECRET-PW"}""";

        var result = WindowsLapsPowerShellDecryptor.ParseDecryptedPasswordJson(json, DistinguishedName);

        Assert.False(result.IsSuccess);
        Assert.DoesNotContain("TOP-SECRET-PW", result.Diagnostic ?? string.Empty);
    }
}
