using System.Globalization;
using NewLapsGui.App;
using NewLapsGui.App.Services;
using NewLapsGui.App.ViewModels;
using NewLapsGui.Core;
using NSubstitute;
using Xunit;

namespace NewLapsGui.Tests.Ui;

public sealed class MainViewModelTests
{
    private static readonly string Masked = new('●', 8);

    private readonly ILapsService _laps = Substitute.For<ILapsService>();
    private readonly IClipboardService _clipboard = Substitute.For<IClipboardService>();
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();
    private readonly FakeDelayScheduler _scheduler = new();
    private readonly MainViewModel _vm;

    public MainViewModelTests() => _vm = new MainViewModel(_laps, _clipboard, _dialogs, _scheduler);

    private static LapsPasswordInfo Info(
        string pw = "P@ss", string account = "Administrator",
        LapsSource source = LapsSource.WindowsLapsEncrypted, DateTimeOffset? expires = null,
        string dn = "CN=PC001,OU=Workstations,DC=corp,DC=local", string name = "PC001")
        => new(name, dn, account, pw, expires, source);

    private void GivenQueryReturns(LapsPasswordInfo info)
        => _laps.GetPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(Result<LapsPasswordInfo>.Success(info)));

    private async Task QueryAsync(string host = "PC001")
    {
        _vm.ComputerNameInput = host;
        await _vm.QueryCommand.ExecuteAsync(null);
    }

    // ---- Initialize ----

    [Fact]
    public void Initialize_DomainDetected_SetsDomainDisplayAndEnablesQuery()
    {
        _laps.GetCurrentDomain().Returns(Result<DomainInfo>.Success(new DomainInfo("corp.local", "DC=corp,DC=local")));

        _vm.Initialize();

        Assert.True(_vm.CanQuery);
        Assert.Equal("Domain: CORP.LOCAL", _vm.DomainDisplay);
    }

    [Fact]
    public void Initialize_NotDomainJoined_DisablesQueryAndShowsNotice()
    {
        _laps.GetCurrentDomain().Returns(Result<DomainInfo>.Failure(LapsErrorCode.NotDomainJoined));

        _vm.Initialize();

        Assert.False(_vm.CanQuery);
        Assert.Equal("Not domain-joined", _vm.DomainDisplay);
        Assert.Equal(StatusMessages.Get(LapsErrorCode.NotDomainJoined), _vm.StatusMessage);
    }

    [Fact]
    public void Initialize_DomainControllerUnreachable_ShowsUnavailableAndDisablesQuery()
    {
        _laps.GetCurrentDomain().Returns(Result<DomainInfo>.Failure(LapsErrorCode.DomainControllerUnreachable));

        _vm.Initialize();

        Assert.False(_vm.CanQuery);
        Assert.Equal("Domain unavailable", _vm.DomainDisplay);
        Assert.Equal(StatusMessages.Get(LapsErrorCode.DomainControllerUnreachable), _vm.StatusMessage);
    }

    // ---- Query ----

    [Fact]
    public async Task Query_Success_PopulatesFieldsAndRevealsPassword()
    {
        GivenQueryReturns(Info(pw: "secret", account: "Administrator", source: LapsSource.WindowsLapsEncrypted));

        await QueryAsync();

        Assert.True(_vm.IsResultVisible);
        Assert.True(_vm.IsPasswordRevealed);
        Assert.Equal("secret", _vm.PasswordDisplay);
        Assert.Equal("Administrator", _vm.AccountName);
        Assert.Equal("Windows LAPS (encrypted)", _vm.SourceDisplay);
        Assert.Equal("Never", _vm.ExpiresDisplay);
        Assert.Equal("CN=PC001,OU=Workstations,DC=corp,DC=local", _vm.ComputerDnDisplay);
        Assert.Equal("Password retrieved.", _vm.StatusMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Query_IsBusyTrueDuringCallAndFalseAfter()
    {
        bool busyDuring = false;
        _laps.GetPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
             .Returns(_ =>
             {
                 busyDuring = _vm.IsBusy;
                 return Task.FromResult(Result<LapsPasswordInfo>.Success(Info()));
             });

        await QueryAsync();

        Assert.True(busyDuring);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Query_Failure_SetsMappedStatusAndKeepsResultHidden()
    {
        _laps.GetPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result<LapsPasswordInfo>.Failure(LapsErrorCode.ComputerNotFound)));

        await QueryAsync("NOPE");

        Assert.False(_vm.IsResultVisible);
        Assert.Equal(StatusMessages.Get(LapsErrorCode.ComputerNotFound), _vm.StatusMessage);
    }

    [Fact]
    public async Task Query_EmptyInput_PromptsAndDoesNotCallService()
    {
        await QueryAsync("   ");

        Assert.Equal("Enter a computer name to query.", _vm.StatusMessage);
        await _laps.DidNotReceive().GetPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Query_TrimsHostNameBeforeLookup()
    {
        GivenQueryReturns(Info());

        await QueryAsync("  PC001  ");

        await _laps.Received(1).GetPasswordAsync("PC001", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Query_MasksPreviousResultBeforeStartingNewQuery()
    {
        GivenQueryReturns(Info(pw: "first"));
        await QueryAsync("PC001");
        Assert.True(_vm.IsResultVisible);

        bool visibleDuring = true;
        string displayDuring = string.Empty;
        _laps.GetPasswordAsync("PC002", Arg.Any<CancellationToken>())
             .Returns(_ =>
             {
                 visibleDuring = _vm.IsResultVisible;
                 displayDuring = _vm.PasswordDisplay;
                 return Task.FromResult(Result<LapsPasswordInfo>.Success(Info(pw: "second")));
             });

        await QueryAsync("PC002");

        Assert.False(visibleDuring);          // previous result hidden before the call
        Assert.Equal(Masked, displayDuring);  // previous password masked before the call
    }

    [Theory]
    [InlineData(LapsSource.WindowsLapsEncrypted, "Windows LAPS (encrypted)")]
    [InlineData(LapsSource.WindowsLapsCleartext, "Windows LAPS (cleartext)")]
    [InlineData(LapsSource.LegacyLapsCleartext, "Legacy LAPS (cleartext)")]
    public async Task Query_SetsSourceDisplayPerSource(LapsSource source, string expected)
    {
        GivenQueryReturns(Info(source: source));

        await QueryAsync();

        Assert.Equal(expected, _vm.SourceDisplay);
    }

    [Fact]
    public async Task Query_PastExpiration_ShowsExpired()
    {
        GivenQueryReturns(Info(expires: DateTimeOffset.UtcNow.AddDays(-1)));

        await QueryAsync();

        Assert.Equal("Expired", _vm.ExpiresDisplay);
    }

    [Fact]
    public async Task Query_FutureExpiration_ShowsLocalTime()
    {
        DateTimeOffset future = DateTimeOffset.UtcNow.AddDays(2);
        GivenQueryReturns(Info(expires: future));

        await QueryAsync();

        Assert.Equal(
            future.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            _vm.ExpiresDisplay);
    }

    // ---- Reveal toggle ----

    [Fact]
    public async Task ToggleReveal_FlipsPasswordDisplayAndLabel()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();

        Assert.Equal("secret", _vm.PasswordDisplay);
        Assert.Equal("Hide", _vm.RevealToggleLabel);

        _vm.ToggleRevealCommand.Execute(null);
        Assert.Equal(Masked, _vm.PasswordDisplay);
        Assert.Equal("Show", _vm.RevealToggleLabel);

        _vm.ToggleRevealCommand.Execute(null);
        Assert.Equal("secret", _vm.PasswordDisplay);
        Assert.Equal("Hide", _vm.RevealToggleLabel);
    }

    // ---- Copy + auto-clear ----

    [Fact]
    public async Task Copy_SetsClipboardAndSchedulesThirtySecondClear()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();

        await _vm.CopyCommand.ExecuteAsync(null);

        _clipboard.Received(1).SetText("secret");
        Assert.Equal(1, _scheduler.ScheduleCount);
        Assert.Equal(TimeSpan.FromSeconds(30), _scheduler.LastDelay);
        Assert.Equal("Password copied; clipboard clears in 30 seconds.", _vm.StatusMessage);
    }

    [Fact]
    public async Task Copy_AutoClear_ClearsWhenClipboardStillHoldsOurPassword()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.GetTextAsync().Returns(Task.FromResult<string?>("secret"));

        await _scheduler.FireAsync();

        _clipboard.Received(1).Clear();
    }

    [Fact]
    public async Task Copy_AutoClear_PreservesSupersedingClipboardContent()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.GetTextAsync().Returns(Task.FromResult<string?>("something the user copied later"));

        await _scheduler.FireAsync();

        _clipboard.DidNotReceive().Clear();
    }

    [Fact]
    public async Task Copy_SecondCopy_CancelsThePriorClearHandle()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();

        await _vm.CopyCommand.ExecuteAsync(null);
        await _vm.CopyCommand.ExecuteAsync(null);

        Assert.Equal(2, _scheduler.ScheduleCount);
        Assert.Equal(1, _scheduler.DisposeCount);
    }

    [Fact]
    public async Task Copy_WithNoPassword_DoesNothing()
    {
        await _vm.CopyCommand.ExecuteAsync(null);

        _clipboard.DidNotReceive().SetText(Arg.Any<string>());
        Assert.Equal(0, _scheduler.ScheduleCount);
    }

    // ---- Rotate ----

    [Fact]
    public async Task Rotate_WhenDeclined_DoesNotRotate()
    {
        GivenQueryReturns(Info());
        await QueryAsync();
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(Task.FromResult(false));

        await _vm.RotateCommand.ExecuteAsync(null);

        await _laps.DidNotReceive().RotatePasswordAsync(Arg.Any<LapsPasswordInfo>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Rotate_WhenConfirmed_Succeeds_SetsStatusAndDelegates()
    {
        LapsPasswordInfo info = Info(source: LapsSource.LegacyLapsCleartext);
        GivenQueryReturns(info);
        await QueryAsync();
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(Task.FromResult(true));
        _laps.RotatePasswordAsync(Arg.Any<LapsPasswordInfo>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result.Success()));

        await _vm.RotateCommand.ExecuteAsync(null);

        await _laps.Received(1).RotatePasswordAsync(info, Arg.Any<CancellationToken>());
        Assert.Equal("Password marked expired; the client will change it on its next refresh.", _vm.StatusMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Rotate_WhenConfirmed_Fails_MapsStatus()
    {
        GivenQueryReturns(Info());
        await QueryAsync();
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(Task.FromResult(true));
        _laps.RotatePasswordAsync(Arg.Any<LapsPasswordInfo>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result.Failure(LapsErrorCode.RotateAccessDenied)));

        await _vm.RotateCommand.ExecuteAsync(null);

        Assert.Equal(StatusMessages.Get(LapsErrorCode.RotateAccessDenied), _vm.StatusMessage);
    }

    [Fact]
    public async Task Rotate_WithNoCurrentResult_DoesNothing()
    {
        await _vm.RotateCommand.ExecuteAsync(null);

        await _dialogs.DidNotReceive().ConfirmAsync(Arg.Any<string>(), Arg.Any<string>());
    }

    private sealed class FakeDelayScheduler : IDelayScheduler
    {
        private Func<Task>? _action;

        public int ScheduleCount { get; private set; }
        public int DisposeCount { get; private set; }
        public TimeSpan LastDelay { get; private set; }

        public IDisposable Schedule(TimeSpan delay, Func<Task> action)
        {
            ScheduleCount++;
            LastDelay = delay;
            _action = action;
            return new Handle(this);
        }

        public Task FireAsync() => _action?.Invoke() ?? Task.CompletedTask;

        private sealed class Handle : IDisposable
        {
            private readonly FakeDelayScheduler _owner;
            private bool _disposed;

            public Handle(FakeDelayScheduler owner) => _owner = owner;

            public void Dispose()
            {
                if (!_disposed)
                {
                    _disposed = true;
                    _owner.DisposeCount++;
                }
            }
        }
    }
}
