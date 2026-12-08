using NewLapsGui.Core;
using NewLapsGui.Core.Laps;
using NSubstitute;
using Xunit;

namespace NewLapsGui.Tests.Core;

public sealed class LapsServiceTests
{
    private readonly IDirectoryService _directory = Substitute.For<IDirectoryService>();
    private readonly ILapsDecryptor _decryptor = Substitute.For<ILapsDecryptor>();
    private readonly IWindowsLapsJsonParser _parser = Substitute.For<IWindowsLapsJsonParser>();
    private readonly LapsService _sut;

    public LapsServiceTests()
        => _sut = new LapsService(_directory, _decryptor, _parser);

    [Fact]
    public async Task GetPasswordAsync_PrefersWindowsEncryptedOverCleartextAndLegacy()
    {
        byte[] blob = new byte[32];
        var attrs = new ComputerLapsAttributes(
            ComputerName: "PC001",
            DistinguishedName: "CN=PC001,DC=corp,DC=local",
            LegacyPassword: "legacy-pass",
            LegacyExpirationFileTime: 134000000000000000,
            WindowsCleartextJson: "{\"n\":\"LocalAdmin\",\"p\":\"clear-pass\"}",
            EncryptedPasswordBlob: blob,
            WindowsExpirationFileTime: 134000000000000000);

        _directory.FindComputerAsync("PC001", Arg.Any<CancellationToken>())
            .Returns(Result<ComputerLapsAttributes>.Success(attrs));
        _decryptor.DecryptAsync(blob, Arg.Any<CancellationToken>())
            .Returns(Result<LapsCredential>.Success(new LapsCredential("EncAdmin", "enc-secret")));

        Result<LapsPasswordInfo> result = await _sut.GetPasswordAsync("PC001");

        Assert.True(result.IsSuccess);
        Assert.Equal(LapsSource.WindowsLapsEncrypted, result.Value!.Source);
        Assert.Equal("EncAdmin", result.Value.AccountName);
        Assert.Equal("enc-secret", result.Value.Password);
        await _decryptor.Received(1).DecryptAsync(blob, Arg.Any<CancellationToken>());
        _parser.DidNotReceiveWithAnyArgs().Parse(default!);
    }

    [Fact]
    public async Task GetPasswordAsync_UsesWindowsCleartextWhenEncryptedAbsent()
    {
        var attrs = new ComputerLapsAttributes(
            ComputerName: "PC002",
            DistinguishedName: "CN=PC002,DC=corp,DC=local",
            LegacyPassword: "legacy-pass",
            LegacyExpirationFileTime: null,
            WindowsCleartextJson: "{\"n\":\"LocalAdmin\",\"p\":\"clear-pass\"}",
            EncryptedPasswordBlob: null,
            WindowsExpirationFileTime: 134000000000000000);

        _directory.FindComputerAsync("PC002", Arg.Any<CancellationToken>())
            .Returns(Result<ComputerLapsAttributes>.Success(attrs));
        _parser.Parse(attrs.WindowsCleartextJson!)
            .Returns(Result<LapsCredential>.Success(new LapsCredential("LocalAdmin", "clear-pass")));

        Result<LapsPasswordInfo> result = await _sut.GetPasswordAsync("PC002");

        Assert.True(result.IsSuccess);
        Assert.Equal(LapsSource.WindowsLapsCleartext, result.Value!.Source);
        Assert.Equal("LocalAdmin", result.Value.AccountName);
        Assert.Equal("clear-pass", result.Value.Password);
    }

    [Fact]
    public async Task GetPasswordAsync_FallsBackToLegacyWithAdministratorAccount()
    {
        var attrs = new ComputerLapsAttributes(
            ComputerName: "PC003",
            DistinguishedName: "CN=PC003,DC=corp,DC=local",
            LegacyPassword: "legacy-secret",
            LegacyExpirationFileTime: 134000000000000000,
            WindowsCleartextJson: null,
            EncryptedPasswordBlob: null,
            WindowsExpirationFileTime: null);

        _directory.FindComputerAsync("PC003", Arg.Any<CancellationToken>())
            .Returns(Result<ComputerLapsAttributes>.Success(attrs));

        Result<LapsPasswordInfo> result = await _sut.GetPasswordAsync("PC003");

        Assert.True(result.IsSuccess);
        Assert.Equal(LapsSource.LegacyLapsCleartext, result.Value!.Source);
        Assert.Equal("Administrator", result.Value.AccountName);
        Assert.Equal("legacy-secret", result.Value.Password);
    }

    [Fact]
    public async Task GetPasswordAsync_ReturnsLapsPasswordNotVisibleWhenOnlyExpirationPresent()
    {
        var attrs = new ComputerLapsAttributes(
            ComputerName: "PC004",
            DistinguishedName: "CN=PC004,DC=corp,DC=local",
            LegacyPassword: null,
            LegacyExpirationFileTime: null,
            WindowsCleartextJson: null,
            EncryptedPasswordBlob: null,
            WindowsExpirationFileTime: 134000000000000000);

        _directory.FindComputerAsync("PC004", Arg.Any<CancellationToken>())
            .Returns(Result<ComputerLapsAttributes>.Success(attrs));

        Result<LapsPasswordInfo> result = await _sut.GetPasswordAsync("PC004");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.LapsPasswordNotVisible, result.ErrorCode);
    }

    [Fact]
    public async Task GetPasswordAsync_ReturnsNoLapsPasswordWhenNoAttributesPresent()
    {
        var attrs = new ComputerLapsAttributes(
            ComputerName: "PC005",
            DistinguishedName: "CN=PC005,DC=corp,DC=local",
            LegacyPassword: null,
            LegacyExpirationFileTime: null,
            WindowsCleartextJson: null,
            EncryptedPasswordBlob: null,
            WindowsExpirationFileTime: null);

        _directory.FindComputerAsync("PC005", Arg.Any<CancellationToken>())
            .Returns(Result<ComputerLapsAttributes>.Success(attrs));

        Result<LapsPasswordInfo> result = await _sut.GetPasswordAsync("PC005");

        Assert.False(result.IsSuccess);
        Assert.Equal(LapsErrorCode.NoLapsPassword, result.ErrorCode);
    }

    [Fact]
    public async Task SuggestComputerNamesAsync_SkipsDirectoryForShortPrefixes()
    {
        Result<IReadOnlyList<string>> result = await _sut.SuggestComputerNamesAsync("PC");

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value!);
        await _directory.DidNotReceiveWithAnyArgs().FindSimilarComputerNamesAsync(default!, default, default);
    }

    [Fact]
    public async Task RotatePasswordAsync_DelegatesExactDnAndSource()
    {
        var info = new LapsPasswordInfo(
            "PC001", "CN=PC001,DC=corp,DC=local", "Admin", "secret", null, LapsSource.WindowsLapsEncrypted);
        _directory.MarkPasswordExpiredAsync("CN=PC001,DC=corp,DC=local", LapsSource.WindowsLapsEncrypted, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        Result result = await _sut.RotatePasswordAsync(info);

        Assert.True(result.IsSuccess);
    }
}
