using NewLapsGui.Core;
using NewLapsGui.Core.Laps;
using NSubstitute;
using Xunit;

namespace NewLapsGui.Tests.Core;

public sealed class LapsServiceTests
{
    private readonly IDirectoryService _directory = Substitute.For<IDirectoryService>();
    private readonly ILapsDecryptor _decryptor = Substitute.For<ILapsDecryptor>();
    private readonly WindowsLapsJsonParser _parser = new(); // real parser, per design §7.5
    private readonly LapsService _service;

    private static readonly DateTimeOffset SampleExpiry = new(2026, 6, 5, 14, 30, 0, TimeSpan.Zero);
    private static long SampleFileTime => SampleExpiry.ToFileTime();

    public LapsServiceTests() => _service = new LapsService(_directory, _decryptor, _parser);

    private static ComputerLapsAttributes Attrs(
        string? legacyPwd = null, long? legacyExp = null,
        string? winJson = null, bool hasEncrypted = false, long? winExp = null,
        string name = "PC001", string dn = "CN=PC001,OU=Workstations,DC=corp,DC=local",
        string? os = null, string? osv = null, long? lastLogon = null, long? uac = null)
        => new(name, dn, legacyPwd, legacyExp, winJson, hasEncrypted, winExp, os, osv, lastLogon, uac);

    private void GivenComputer(ComputerLapsAttributes attrs)
        => _directory.FindComputerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                     .Returns(Task.FromResult(Result<ComputerLapsAttributes>.Success(attrs)));

    // ---- GetCurrentDomain ----

    [Fact]
    public void GetCurrentDomain_DelegatesToDirectory()
    {
        var domain = Result<DomainInfo>.Success(new DomainInfo("CORP.LOCAL", "DC=corp,DC=local"));
        _directory.DetectCurrentDomain().Returns(domain);

        Assert.Same(domain, _service.GetCurrentDomain());
    }

    // ---- FindComputer failures propagate ----

    [Theory]
    [InlineData(LapsErrorCode.ComputerNotFound)]
    [InlineData(LapsErrorCode.ReadAccessDenied)]
    [InlineData(LapsErrorCode.DomainControllerUnreachable)]
    [InlineData(LapsErrorCode.NotDomainJoined)]
    public async Task GetPasswordAsync_WhenFindFails_PropagatesErrorAndSkipsDecryptor(LapsErrorCode code)
    {
        _directory.FindComputerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                  .Returns(Task.FromResult(Result<ComputerLapsAttributes>.Failure(code, "diag")));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.False(result.IsSuccess);
        Assert.Equal(code, result.ErrorCode);
        Assert.Equal("diag", result.Diagnostic);
        await _decryptor.DidNotReceive().GetDecryptedPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // ---- Encrypted source ----

    [Fact]
    public async Task GetPasswordAsync_EncryptedDecryptorOmitsExpiration_FallsBackToWindowsExpiration()
    {
        GivenComputer(Attrs(hasEncrypted: true, winExp: SampleFileTime));
        _decryptor.GetDecryptedPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                  .Returns(Task.FromResult(Result<LapsCredential>.Success(
                      new LapsCredential("Administrator", "decrypted-pw", null))));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        Assert.Equal(LapsSource.WindowsLapsEncrypted, result.Value!.Source);
        Assert.Equal("Administrator", result.Value.AccountName);
        Assert.Equal("decrypted-pw", result.Value.Password);
        Assert.Equal(SampleExpiry.UtcDateTime, result.Value.ExpirationTime!.Value.UtcDateTime);
        Assert.True(result.Value.IsExpirationKnown);
        Assert.Equal("CN=PC001,OU=Workstations,DC=corp,DC=local", result.Value.ComputerDistinguishedName);
        await _decryptor.Received(1).GetDecryptedPasswordAsync(
            "CN=PC001,OU=Workstations,DC=corp,DC=local", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetPasswordAsync_EncryptedDecryptorExpiration_WinsOverStaleLdapExpiration()
    {
        var staleLdapExpiration = new DateTimeOffset(2026, 6, 4, 9, 0, 0, TimeSpan.Zero);
        var decryptedExpiration = new DateTimeOffset(2026, 6, 5, 16, 45, 0, TimeSpan.Zero);
        GivenComputer(Attrs(hasEncrypted: true, winExp: staleLdapExpiration.ToFileTime()));
        _decryptor.GetDecryptedPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                  .Returns(Task.FromResult(Result<LapsCredential>.Success(
                      new LapsCredential("Administrator", "decrypted-pw", decryptedExpiration))));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        Assert.Equal(LapsSource.WindowsLapsEncrypted, result.Value!.Source);
        Assert.Equal(decryptedExpiration, result.Value.ExpirationTime);
        Assert.True(result.Value.IsExpirationKnown);
    }

    [Fact]
    public async Task GetPasswordAsync_EncryptedDecryptorExpiration_WithMissingLdapExpiration_RemainsKnown()
    {
        GivenComputer(Attrs(hasEncrypted: true));
        _decryptor.GetDecryptedPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                  .Returns(Task.FromResult(Result<LapsCredential>.Success(
                      new LapsCredential("Administrator", "decrypted-pw", SampleExpiry))));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        Assert.Equal(SampleExpiry, result.Value!.ExpirationTime);
        Assert.True(result.Value.IsExpirationKnown);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(-1L, false)]
    [InlineData(0L, true)]
    [InlineData(long.MaxValue, true)]
    public async Task GetPasswordAsync_EncryptedLdapExpirationMetadata_DistinguishesUnknownFromNever(
        long? expiration, bool expectedKnown)
    {
        GivenComputer(Attrs(hasEncrypted: true, winExp: expiration));
        _decryptor.GetDecryptedPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                  .Returns(Task.FromResult(Result<LapsCredential>.Success(
                      new LapsCredential("Administrator", "decrypted-pw"))));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        Assert.Equal(expectedKnown, result.Value!.IsExpirationKnown);
    }

    [Fact]
    public async Task GetPasswordAsync_EncryptedWins_OverCleartextAndLegacy()
    {
        GivenComputer(Attrs(
            legacyPwd: "legacy-pw",
            winJson: """{"n":"acct","p":"cleartext-pw"}""",
            hasEncrypted: true));
        _decryptor.GetDecryptedPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                  .Returns(Task.FromResult(Result<LapsCredential>.Success(new LapsCredential("Administrator", "enc-pw"))));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.Equal(LapsSource.WindowsLapsEncrypted, result.Value!.Source);
        Assert.Equal("enc-pw", result.Value.Password);
        await _decryptor.Received(1).GetDecryptedPasswordAsync(
            "CN=PC001,OU=Workstations,DC=corp,DC=local", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(LapsErrorCode.NotAuthorizedDecryptor)]
    [InlineData(LapsErrorCode.DecryptionFailed)]
    [InlineData(LapsErrorCode.LapsToolingUnavailable)]
    public async Task GetPasswordAsync_EncryptedDecryptorFails_PropagatesError(LapsErrorCode code)
    {
        GivenComputer(Attrs(hasEncrypted: true));
        _decryptor.GetDecryptedPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                  .Returns(Task.FromResult(Result<LapsCredential>.Failure(code)));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.False(result.IsSuccess);
        Assert.Equal(code, result.ErrorCode);
    }

    // ---- Windows cleartext source ----

    [Fact]
    public async Task GetPasswordAsync_WindowsCleartext_ParsesJsonAndUsesWindowsExpiration()
    {
        GivenComputer(Attrs(
            winJson: """{"n":"CustomAdmin","t":"abc","p":"clear-pw"}""",
            winExp: SampleFileTime));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        Assert.Equal(LapsSource.WindowsLapsCleartext, result.Value!.Source);
        Assert.Equal("CustomAdmin", result.Value.AccountName);
        Assert.Equal("clear-pw", result.Value.Password);
        Assert.Equal(SampleExpiry.UtcDateTime, result.Value.ExpirationTime!.Value.UtcDateTime);
        Assert.True(result.Value.IsExpirationKnown);
        await _decryptor.DidNotReceive().GetDecryptedPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(-1L, false)]
    [InlineData(0L, true)]
    [InlineData(long.MaxValue, true)]
    public async Task GetPasswordAsync_WindowsCleartextExpirationMetadata_DistinguishesUnknownFromNever(
        long? expiration, bool expectedKnown)
    {
        GivenComputer(Attrs(winJson: """{"n":"acct","p":"win-pw"}""", winExp: expiration));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        Assert.Equal(expectedKnown, result.Value!.IsExpirationKnown);
    }

    [Fact]
    public async Task GetPasswordAsync_WindowsCleartextMalformed_PropagatesUnknown()
    {
        GivenComputer(Attrs(winJson: "not valid json"));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.Unknown, result.ErrorCode);
    }

    [Fact]
    public async Task GetPasswordAsync_CleartextWins_OverLegacy()
    {
        GivenComputer(Attrs(
            legacyPwd: "legacy-pw",
            winJson: """{"n":"acct","p":"win-pw"}"""));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.Equal(LapsSource.WindowsLapsCleartext, result.Value!.Source);
        Assert.Equal("win-pw", result.Value.Password);
    }

    // ---- Computer context ----

    [Fact]
    public async Task GetPasswordAsync_PopulatesComputerContext()
    {
        GivenComputer(Attrs(
            winJson: """{"n":"acct","p":"win-pw"}""",
            os: "Windows 11 Pro",
            osv: "10.0 (22631)",
            lastLogon: SampleFileTime,
            uac: 0x1020)); // workstation trust account, not disabled

        var result = await _service.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        ComputerContext context = result.Value!.Context!;
        Assert.Equal("Windows 11 Pro", context.OperatingSystem);
        Assert.Equal("10.0 (22631)", context.OperatingSystemVersion);
        Assert.Equal(SampleExpiry.UtcDateTime, context.LastLogonTime!.Value.UtcDateTime);
        Assert.True(context.IsLastLogonKnown);
        Assert.False(context.IsAccountDisabled);
        Assert.True(context.IsAccountStateKnown);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(-1L, false)]
    [InlineData(0L, true)]
    [InlineData(long.MaxValue, true)]
    public async Task GetPasswordAsync_LastLogonMetadata_DistinguishesUnknownFromNever(
        long? lastLogon, bool expectedKnown)
    {
        GivenComputer(Attrs(winJson: """{"n":"acct","p":"win-pw"}""", lastLogon: lastLogon));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        Assert.Equal(expectedKnown, result.Value!.Context!.IsLastLogonKnown);
    }

    [Fact]
    public async Task GetPasswordAsync_DisabledAccountFlag_IsDetected()
    {
        GivenComputer(Attrs(
            winJson: """{"n":"acct","p":"win-pw"}""",
            uac: 0x1022)); // adds UF_ACCOUNTDISABLE (0x2)

        var result = await _service.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        Assert.True(result.Value!.Context!.IsAccountDisabled);
        Assert.True(result.Value.Context.IsAccountStateKnown);
    }

    [Fact]
    public async Task GetPasswordAsync_NoContextAttributes_YieldsEmptyContext()
    {
        GivenComputer(Attrs(winJson: """{"n":"acct","p":"win-pw"}"""));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        ComputerContext context = result.Value!.Context!;
        Assert.Null(context.OperatingSystem);
        Assert.Null(context.OperatingSystemVersion);
        Assert.Null(context.LastLogonTime);
        Assert.False(context.IsLastLogonKnown);
        Assert.False(context.IsAccountDisabled);
        Assert.False(context.IsAccountStateKnown);
    }

    // ---- Legacy source ----

    [Fact]
    public async Task GetPasswordAsync_LegacyOnly_UsesAdministratorAndLegacyExpiration()
    {
        GivenComputer(Attrs(legacyPwd: "legacy-pw", legacyExp: SampleFileTime));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        Assert.Equal(LapsSource.LegacyLapsCleartext, result.Value!.Source);
        Assert.Equal("Administrator", result.Value.AccountName);
        Assert.Equal("legacy-pw", result.Value.Password);
        Assert.Equal(SampleExpiry.UtcDateTime, result.Value.ExpirationTime!.Value.UtcDateTime);
        Assert.True(result.Value.IsExpirationKnown);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public async Task GetPasswordAsync_LegacyBlankPassword_IsRejectedBeforeCredentialCreation(string password)
    {
        GivenComputer(Attrs(legacyPwd: password));

        Result<LapsPasswordInfo> result = await _service.GetPasswordAsync("PC001");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.Unknown, result.ErrorCode);
        if (password.Length > 0)
        {
            Assert.DoesNotContain(password, result.Diagnostic ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task GetPasswordAsync_LegacyUnreasonablyLongPassword_IsRejected()
    {
        GivenComputer(Attrs(legacyPwd: new string('x', 257)));

        Result<LapsPasswordInfo> result = await _service.GetPasswordAsync("PC001");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.Unknown, result.ErrorCode);
        Assert.DoesNotContain("xxx", result.Diagnostic ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetPasswordAsync_LegacyPasswordAtMaximumLength_IsPreservedExactly()
    {
        string password = new('p', 256);
        GivenComputer(Attrs(legacyPwd: password));

        Result<LapsPasswordInfo> result = await _service.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        Assert.Equal(password, result.Value!.Password);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(-1L, false)]
    [InlineData(0L, true)]
    [InlineData(long.MaxValue, true)]
    public async Task GetPasswordAsync_LegacyExpirationMetadata_DistinguishesUnknownFromNever(
        long? expiration, bool expectedKnown)
    {
        GivenComputer(Attrs(legacyPwd: "legacy-pw", legacyExp: expiration));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        Assert.Equal(expectedKnown, result.Value!.IsExpirationKnown);
    }

    [Fact]
    public async Task GetPasswordAsync_LegacyZeroExpiration_YieldsExpiredTime()
    {
        // 0 is the legacy "expired/reset" sentinel (the value written to force rotation): it
        // must resolve to a past instant so the UI shows "Expired", not "Never".
        GivenComputer(Attrs(legacyPwd: "legacy-pw", legacyExp: 0));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value!.ExpirationTime);
        Assert.True(result.Value!.ExpirationTime!.Value < DateTimeOffset.Now);
    }

    [Fact]
    public async Task GetPasswordAsync_NoLapsAttributes_ReturnsNoLapsPassword()
    {
        GivenComputer(Attrs());

        var result = await _service.GetPasswordAsync("PC001");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.NoLapsPassword, result.ErrorCode);
    }

    [Fact]
    public async Task GetPasswordAsync_OnlyLegacyExpiration_ReturnsLapsPasswordNotVisible()
    {
        // Expiration present but the confidential ms-Mcs-AdmPwd was omitted (no read right) or
        // removed — distinguish from "never enrolled" (which has no data at all).
        GivenComputer(Attrs(legacyExp: SampleFileTime));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.LapsPasswordNotVisible, result.ErrorCode);
    }

    [Fact]
    public async Task GetPasswordAsync_OnlyWindowsExpiration_ReturnsLapsPasswordNotVisible()
    {
        GivenComputer(Attrs(winExp: SampleFileTime));

        var result = await _service.GetPasswordAsync("PC001");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.LapsPasswordNotVisible, result.ErrorCode);
    }

    // ---- Rotation ----

    [Fact]
    public async Task RotatePasswordAsync_DelegatesWithDistinguishedNameAndSource()
    {
        var info = new LapsPasswordInfo(
            "PC1", "CN=PC1,DC=corp,DC=local", "Administrator", "pw", null, LapsSource.WindowsLapsEncrypted);
        _directory.MarkPasswordExpiredAsync("CN=PC1,DC=corp,DC=local", LapsSource.WindowsLapsEncrypted, Arg.Any<CancellationToken>())
                  .Returns(Task.FromResult(Result.Success()));

        var result = await _service.RotatePasswordAsync(info);

        Assert.True(result.IsSuccess);
        await _directory.Received(1).MarkPasswordExpiredAsync(
            "CN=PC1,DC=corp,DC=local", LapsSource.WindowsLapsEncrypted, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RotatePasswordAsync_SurfacesRotateAccessDenied()
    {
        var info = new LapsPasswordInfo(
            "PC1", "CN=PC1,DC=corp,DC=local", "Administrator", "pw", null, LapsSource.LegacyLapsCleartext);
        _directory.MarkPasswordExpiredAsync(Arg.Any<string>(), Arg.Any<LapsSource>(), Arg.Any<CancellationToken>())
                  .Returns(Task.FromResult(Result.Failure(LapsErrorCode.RotateAccessDenied)));

        var result = await _service.RotatePasswordAsync(info);

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.RotateAccessDenied, result.ErrorCode);
    }

    // ---- Suggestions (did-you-mean) ----

    [Fact]
    public async Task SuggestComputerNamesAsync_DelegatesToDirectoryWithPrefix()
    {
        _directory.FindSimilarComputerNamesAsync("PC001", Arg.Any<int>(), Arg.Any<CancellationToken>())
                  .Returns(Task.FromResult(Result<IReadOnlyList<string>>.Success(
                      new List<string> { "PC0011", "PC0012" })));

        Result<IReadOnlyList<string>> result = await _service.SuggestComputerNamesAsync("PC001");

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Value!.Count);
        Assert.Equal("PC0011", result.Value[0]);
        Assert.Equal("PC0012", result.Value[1]);
        // Fetches one extra beyond the display cap so the caller can detect truncation.
        await _directory.Received(1).FindSimilarComputerNamesAsync(
            "PC001", LapsService.MaxSuggestionFetch, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SuggestComputerNamesAsync_BelowMinPrefixLength_ReturnsEmptyWithoutDirectory()
    {
        Result<IReadOnlyList<string>> result = await _service.SuggestComputerNamesAsync("PC");

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value!);
        await _directory.DidNotReceive().FindSimilarComputerNamesAsync(
            Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }
}
