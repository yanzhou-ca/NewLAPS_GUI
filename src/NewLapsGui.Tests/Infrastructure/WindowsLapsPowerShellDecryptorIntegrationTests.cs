using NewLapsGui.Core;
using NewLapsGui.Infrastructure.Laps;
using Xunit;

namespace NewLapsGui.Tests.Infrastructure;

/// <summary>
/// Optional integration test for <see cref="WindowsLapsPowerShellDecryptor"/>
/// (detailed-design §6.4). Requires a host with the in-box Windows LAPS tooling, an encrypted
/// password for the target, and a caller authorized to decrypt. Tagged <c>Integration</c> so
/// the autonomous gate skips it. Set <c>NEWLAPS_TEST_ENCRYPTED_DN</c> to the target's exact AD
/// distinguished name.
/// </summary>
[Trait("Category", "Integration")]
public sealed class WindowsLapsPowerShellDecryptorIntegrationTests
{
    [Fact]
    public async Task GetDecryptedPasswordAsync_ForAuthorizedCaller_ReturnsAccountAndPassword()
    {
        string? distinguishedName = Environment.GetEnvironmentVariable("NEWLAPS_TEST_ENCRYPTED_DN");
        Assert.False(string.IsNullOrWhiteSpace(distinguishedName), "Set NEWLAPS_TEST_ENCRYPTED_DN to run this integration test.");

        var decryptor = new WindowsLapsPowerShellDecryptor();

        Result<LapsCredential> result = await decryptor.GetDecryptedPasswordAsync(distinguishedName!);

        Assert.True(result.IsSuccess, result.Diagnostic);
        Assert.False(string.IsNullOrEmpty(result.Value!.AccountName));
        Assert.False(string.IsNullOrEmpty(result.Value.Password));
    }
}
