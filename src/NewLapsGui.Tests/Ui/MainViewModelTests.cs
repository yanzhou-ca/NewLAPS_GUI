using NewLapsGui.App;
using NewLapsGui.App.Services;
using NewLapsGui.App.ViewModels;
using NewLapsGui.Core;
using NSubstitute;
using Xunit;

namespace NewLapsGui.Tests.Ui;

public sealed class MainViewModelTests
{
    private readonly ILapsService _laps = Substitute.For<ILapsService>();
    private readonly IClipboardService _clipboard = Substitute.For<IClipboardService>();
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();
    private readonly FakeDelayScheduler _scheduler = new();
    private readonly IRdpConnectService _rdp = Substitute.For<IRdpConnectService>();
    private readonly MainViewModel _sut;

    public MainViewModelTests()
        => _sut = new MainViewModel(_laps, _clipboard, _dialogs, _scheduler, _rdp);

    [Fact]
    public async Task InitializeAsync_SetsDomainAndEnablesQuery()
    {
        _laps.GetCurrentDomain().Returns(Result<DomainInfo>.Success(new DomainInfo("corp.local", "DC=corp,DC=local")));

        await _sut.InitializeAsync();

        Assert.Equal("DOMAIN  CORP.LOCAL", _sut.DomainDisplay);
        Assert.True(_sut.CanQuery);
    }

    [Fact]
    public async Task QueryCommand_Success_PopulatesResultCardAndRevealsPassword()
    {
        await PrepareDomainAsync();
        var info = new LapsPasswordInfo(
            "PC001", "CN=PC001,OU=Workstations,DC=corp,DC=local", "LocalAdmin", "S3cr3t!",
            DateTimeOffset.Now.AddDays(10), LapsSource.WindowsLapsEncrypted,
            new ComputerContext("Windows 11", "10.0 (22631)", DateTimeOffset.Now.AddDays(-2), false));

        _laps.GetPasswordAsync("PC001", Arg.Any<CancellationToken>())
            .Returns(Result<LapsPasswordInfo>.Success(info));

        _sut.ComputerNameInput = "PC001";
        await _sut.QueryCommand.ExecuteAsync(null);

        Assert.True(_sut.IsResultVisible);
        Assert.Equal("S3cr3t!", _sut.PasswordDisplay);
        Assert.Equal("LocalAdmin", _sut.AccountName);
        Assert.Equal("Windows LAPS (encrypted)", _sut.SourceDisplay);
        Assert.Equal(StatusSeverity.Success, _sut.StatusSeverity);
    }

    [Fact]
    public async Task QueryCommand_NotFound_AppendsSuggestions()
    {
        await PrepareDomainAsync();
        _laps.GetPasswordAsync("PC0", Arg.Any<CancellationToken>())
            .Returns(Result<LapsPasswordInfo>.Failure(LapsErrorCode.ComputerNotFound));
        _laps.SuggestComputerNamesAsync("PC0", Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<string>>.Success(new[] { "PC001", "PC002" }));

        _sut.ComputerNameInput = "PC0";
        await _sut.QueryCommand.ExecuteAsync(null);

        Assert.Contains("Did you mean: PC001, PC002?", _sut.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _sut.StatusSeverity);
    }

    [Fact]
    public async Task CopyCommand_CopiesSecretAndAutoClearsOnTimer()
    {
        await QuerySampleComputerAsync();
        _clipboard.SetSecretTextAsync("S3cr3t!", Arg.Any<CancellationToken>()).Returns(7u);
        _clipboard.ClearIfSequenceMatchesAsync(7u, Arg.Any<CancellationToken>()).Returns(true);

        await _sut.CopyCommand.ExecuteAsync(null);
        Assert.Equal(TimeSpan.FromSeconds(30), _scheduler.LastDelay);

        await _scheduler.FireAsync();
        await _clipboard.Received(1).ClearIfSequenceMatchesAsync(7u, Arg.Any<CancellationToken>());
        Assert.Equal("Clipboard cleared.", _sut.StatusMessage);
    }

    [Fact]
    public async Task ConnectCommand_PreflightsBeforeCopyAndClearsClipboardOnLaunchFailure()
    {
        await QuerySampleComputerAsync();
        var preflight = new RdpPreflight("PC001", "LocalAdmin");
        _rdp.PreflightAsync("PC001", "LocalAdmin", Arg.Any<CancellationToken>())
            .Returns(Result<RdpPreflight>.Success(preflight));
        _clipboard.SetSecretTextAsync("S3cr3t!", Arg.Any<CancellationToken>()).Returns(12u);
        _rdp.LaunchAsync(preflight, Arg.Any<CancellationToken>())
            .Returns(Result.Failure(LapsErrorCode.RdpClientUnavailable));

        await _sut.ConnectCommand.ExecuteAsync(null);

        await _clipboard.Received(1).ClearIfSequenceMatchesAsync(12u, CancellationToken.None);
        Assert.Equal(StatusSeverity.Error, _sut.StatusSeverity);
    }

    [Fact]
    public async Task ConnectCommand_PreflightFailure_DoesNotCopyPassword()
    {
        await QuerySampleComputerAsync();
        _rdp.PreflightAsync("PC001", "LocalAdmin", Arg.Any<CancellationToken>())
            .Returns(Result<RdpPreflight>.Failure(LapsErrorCode.RdpHostUnreachable));

        await _sut.ConnectCommand.ExecuteAsync(null);

        await _clipboard.DidNotReceiveWithAnyArgs().SetSecretTextAsync(default!, default);
        Assert.Equal(StatusSeverity.Error, _sut.StatusSeverity);
    }

    [Fact]
    public async Task RotateCommand_ConfirmedSuccess_HidesAndClearsOldCredentialAndClipboard()
    {
        await QuerySampleComputerAsync();
        _clipboard.SetSecretTextAsync("S3cr3t!", Arg.Any<CancellationToken>()).Returns(9u);
        await _sut.CopyCommand.ExecuteAsync(null);

        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), true, "_Expire password").Returns(true);
        _laps.RotatePasswordAsync(Arg.Any<LapsPasswordInfo>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        await _sut.RotateCommand.ExecuteAsync(null);

        Assert.False(_sut.IsResultVisible);
        await _clipboard.Received(1).ClearIfSequenceMatchesAsync(9u, CancellationToken.None);
        Assert.Equal(StatusSeverity.Success, _sut.StatusSeverity);
    }

    [Fact]
    public async Task ClearClipboardForShutdownAsync_ClearsOwnedSequence()
    {
        await QuerySampleComputerAsync();
        _clipboard.SetSecretTextAsync("S3cr3t!", Arg.Any<CancellationToken>()).Returns(15u);
        await _sut.CopyCommand.ExecuteAsync(null);

        await _sut.ClearClipboardForShutdownAsync();

        await _clipboard.Received(1).ClearIfSequenceMatchesAsync(15u, CancellationToken.None);
    }


    [Fact]
    public async Task CopyAccountCommand_CopiesFormattedHostAndAccount()
    {
        await QuerySampleComputerAsync();
        _clipboard.SetSecretTextAsync("PC001\\LocalAdmin", Arg.Any<CancellationToken>()).Returns(21u);

        await _sut.CopyAccountCommand.ExecuteAsync(null);

        await _clipboard.Received(1).SetSecretTextAsync("PC001\\LocalAdmin", Arg.Any<CancellationToken>());
        Assert.Contains("PC001\\LocalAdmin", _sut.StatusMessage);
    }

    [Fact]
    public async Task QuerySuggestionAsync_PopulatesInputAndQueriesSelectedHost()
    {
        await PrepareDomainAsync();
        _laps.GetPasswordAsync("PC0", Arg.Any<CancellationToken>())
            .Returns(Result<LapsPasswordInfo>.Failure(LapsErrorCode.ComputerNotFound));
        _laps.SuggestComputerNamesAsync("PC0", Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<string>>.Success(new[] { "PC001", "PC002" }));

        _sut.ComputerNameInput = "PC0";
        await _sut.QueryCommand.ExecuteAsync(null);
        Assert.True(_sut.HasSuggestions);
        Assert.Equal(new[] { "PC001", "PC002" }, _sut.SuggestedComputers);

        var info = new LapsPasswordInfo("PC001", "CN=PC001,DC=corp,DC=local", "LocalAdmin", "S3cr3t!", null, LapsSource.WindowsLapsEncrypted);
        _laps.GetPasswordAsync("PC001", Arg.Any<CancellationToken>())
            .Returns(Result<LapsPasswordInfo>.Success(info));

        await _sut.QuerySuggestionAsync("PC001");

        Assert.False(_sut.HasSuggestions);
        Assert.True(_sut.IsResultVisible);
        Assert.Equal("PC001", _sut.ComputerNameInput);
    }


    [Fact]
    public async Task ComputerNameInput_ClearedAfterQuery_HidesResultAndRestoresReadyStatus()
    {
        await QuerySampleComputerAsync();
        Assert.True(_sut.IsResultVisible);

        _sut.ComputerNameInput = string.Empty;

        Assert.False(_sut.IsResultVisible);
        Assert.Equal("Ready.", _sut.StatusMessage);
        Assert.Equal(StatusSeverity.None, _sut.StatusSeverity);
    }

    private async Task PrepareDomainAsync()
    {
        _laps.GetCurrentDomain().Returns(Result<DomainInfo>.Success(new DomainInfo("corp.local", "DC=corp,DC=local")));
        await _sut.InitializeAsync();
    }

    private async Task QuerySampleComputerAsync()
    {
        await PrepareDomainAsync();
        var info = new LapsPasswordInfo(
            "PC001", "CN=PC001,DC=corp,DC=local", "LocalAdmin", "S3cr3t!",
            DateTimeOffset.Now.AddDays(10), LapsSource.WindowsLapsEncrypted);
        _laps.GetPasswordAsync("PC001", Arg.Any<CancellationToken>())
            .Returns(Result<LapsPasswordInfo>.Success(info));
        _sut.ComputerNameInput = "PC001";
        await _sut.QueryCommand.ExecuteAsync(null);
    }

    private sealed class FakeDelayScheduler : IDelayScheduler
    {
        private Func<Task>? _pending;
        public TimeSpan? LastDelay { get; private set; }

        public IDisposable Schedule(TimeSpan delay, Func<Task> action)
        {
            LastDelay = delay;
            _pending = action;
            return new CancellationHandle(() => _pending = null);
        }

        public Task FireAsync() => _pending is null ? Task.CompletedTask : _pending();

        private sealed class CancellationHandle : IDisposable
        {
            private readonly Action _onDispose;
            public CancellationHandle(Action onDispose) => _onDispose = onDispose;
            public void Dispose() => _onDispose();
        }
    }
}
