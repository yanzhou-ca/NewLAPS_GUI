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
    private readonly IRdpConnectService _rdp = Substitute.For<IRdpConnectService>();
    private readonly MainViewModel _vm;

    public MainViewModelTests() => _vm = new MainViewModel(_laps, _clipboard, _dialogs, _scheduler, _rdp);

    private static LapsPasswordInfo Info(
        string pw = "P@ss", string account = "Administrator",
        LapsSource source = LapsSource.WindowsLapsEncrypted, DateTimeOffset? expires = null,
        string dn = "CN=PC001,OU=Workstations,DC=corp,DC=local", string name = "PC001",
        ComputerContext? context = null)
        => new(name, dn, account, pw, expires, source, context);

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
        Assert.Equal("DOMAIN  CORP.LOCAL", _vm.DomainDisplay);
    }

    [Fact]
    public void Initialize_NotDomainJoined_DisablesQueryAndShowsNotice()
    {
        _laps.GetCurrentDomain().Returns(Result<DomainInfo>.Failure(LapsErrorCode.NotDomainJoined));

        _vm.Initialize();

        Assert.False(_vm.CanQuery);
        Assert.Equal("NOT DOMAIN-JOINED", _vm.DomainDisplay);
        Assert.Equal(StatusMessages.Get(LapsErrorCode.NotDomainJoined), _vm.StatusMessage);
    }

    [Fact]
    public void Initialize_DomainControllerUnreachable_ShowsUnavailableAndDisablesQuery()
    {
        _laps.GetCurrentDomain().Returns(Result<DomainInfo>.Failure(LapsErrorCode.DomainControllerUnreachable));

        _vm.Initialize();

        Assert.False(_vm.CanQuery);
        Assert.Equal("DOMAIN UNAVAILABLE", _vm.DomainDisplay);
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
        Assert.Equal("CN=PC001, OU=Workstations, DC=corp, DC=local", _vm.ComputerDnDisplay);
        Assert.Equal("Password retrieved.", _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Query_Failure_MarksStatusSeverityError()
    {
        _laps.GetPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result<LapsPasswordInfo>.Failure(LapsErrorCode.ReadAccessDenied)));

        await QueryAsync();

        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
    }

    [Fact]
    public async Task SetStatus_RepeatedIdenticalResult_StillRaisesStatusChanged()
    {
        // A repeated identical failure must still notify so the live region re-announces it —
        // PropertyChanged alone is suppressed when the text is unchanged.
        _laps.GetPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result<LapsPasswordInfo>.Failure(LapsErrorCode.ReadAccessDenied)));
        int count = 0;
        _vm.StatusChanged += (_, _) => count++;

        await QueryAsync("PC001");
        int afterFirst = count;
        await QueryAsync("PC001");

        Assert.True(afterFirst > 0);
        Assert.True(count > afterFirst);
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
        // No suggestions -> the plain "no computer found" message is shown.
        _laps.SuggestComputerNamesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result<IReadOnlyList<string>>.Success(new List<string>())));

        await QueryAsync("NOPE");

        Assert.False(_vm.IsResultVisible);
        Assert.Equal(StatusMessages.Get(LapsErrorCode.ComputerNotFound), _vm.StatusMessage);
    }

    [Fact]
    public async Task Query_NotFound_WithSuggestions_AppendsDidYouMean()
    {
        _laps.GetPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result<LapsPasswordInfo>.Failure(LapsErrorCode.ComputerNotFound)));
        _laps.SuggestComputerNamesAsync("PC001", Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result<IReadOnlyList<string>>.Success(
                 new List<string> { "PC0011", "PC0012" })));

        await QueryAsync("PC001");

        Assert.False(_vm.IsResultVisible);
        Assert.Equal(
            StatusMessages.Get(LapsErrorCode.ComputerNotFound) + " Did you mean: PC0011 or PC0012?",
            _vm.StatusMessage);
    }

    [Fact]
    public async Task Query_NotFound_WhenSuggestFails_FallsBackToPlainMessage()
    {
        _laps.GetPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result<LapsPasswordInfo>.Failure(LapsErrorCode.ComputerNotFound)));
        // A suggest-lookup failure must never mask the original ComputerNotFound error.
        _laps.SuggestComputerNamesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result<IReadOnlyList<string>>.Failure(LapsErrorCode.DomainControllerUnreachable)));

        await QueryAsync("PC001");

        Assert.Equal(StatusMessages.Get(LapsErrorCode.ComputerNotFound), _vm.StatusMessage);
    }

    [Fact]
    public async Task Query_NonNotFoundError_DoesNotCallSuggest()
    {
        _laps.GetPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result<LapsPasswordInfo>.Failure(LapsErrorCode.ReadAccessDenied)));

        await QueryAsync("PC001");

        Assert.Equal(StatusMessages.Get(LapsErrorCode.ReadAccessDenied), _vm.StatusMessage);
        await _laps.DidNotReceive().SuggestComputerNamesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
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
    public async Task Query_PastExpiration_ShowsExpiredState()
    {
        GivenQueryReturns(Info(expires: DateTimeOffset.UtcNow.AddDays(-5)));

        await QueryAsync();

        Assert.Equal(ExpirationState.Expired, _vm.ExpirationState);
        Assert.Contains("Expired", _vm.ExpiresDisplay);
    }

    [Fact]
    public async Task Query_FutureExpiration_ShowsSoonStateAndDatePrefix()
    {
        DateTimeOffset future = DateTimeOffset.UtcNow.AddDays(2);
        GivenQueryReturns(Info(expires: future));

        await QueryAsync();

        // 2 days is within the "soon" threshold and well clear of the boundaries, so the state is
        // stable. The relative phrase itself is not asserted: (int)TotalDays truncates, and the
        // milliseconds between constructing `future` and the formatter's `now` can shift the count
        // by one. The precise timestamp prefix is deterministic (same input, same .ToLocalTime()).
        Assert.Equal(ExpirationState.Soon, _vm.ExpirationState);
        Assert.Contains(
            future.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            _vm.ExpiresDisplay);
    }

    [Fact]
    public async Task Query_FarFutureExpiration_ShowsOkState()
    {
        GivenQueryReturns(Info(expires: DateTimeOffset.UtcNow.AddDays(30)));

        await QueryAsync();

        Assert.Equal(ExpirationState.Ok, _vm.ExpirationState);
    }

    [Fact]
    public async Task Query_NullExpiration_ShowsNeverState()
    {
        GivenQueryReturns(Info(expires: null));

        await QueryAsync();

        Assert.Equal(ExpirationState.Never, _vm.ExpirationState);
        Assert.Equal("Never", _vm.ExpiresDisplay);
    }

    // ---- Computer context (OS / last logon / account state) ----

    [Fact]
    public async Task Query_WithOsContext_ShowsCombinedOsDisplay()
    {
        GivenQueryReturns(Info(context: new ComputerContext("Windows 11 Pro", "10.0 (22631)", null, false)));

        await QueryAsync();

        Assert.Equal("Windows 11 Pro · 10.0 (22631)", _vm.OsDisplay);
    }

    [Fact]
    public async Task Query_WithNoOsContext_ShowsDash()
    {
        GivenQueryReturns(Info(context: new ComputerContext(null, null, null, false)));

        await QueryAsync();

        Assert.Equal("—", _vm.OsDisplay);
    }

    [Fact]
    public async Task Query_NullLastLogon_ShowsNever()
    {
        GivenQueryReturns(Info(context: new ComputerContext(null, null, null, false)));

        await QueryAsync();

        Assert.Equal("Never", _vm.LastLogonDisplay);
    }

    [Fact]
    public async Task Query_OldLastLogon_ShowsApproxAgo()
    {
        // The exact day count is not asserted: (int)TotalDays truncates and the milliseconds
        // between building the value and the formatter's `now` can shift it by one. "days ago"
        // is stable for a 30-day-old logon.
        GivenQueryReturns(Info(context: new ComputerContext(null, null, DateTimeOffset.UtcNow.AddDays(-30), false)));

        await QueryAsync();

        Assert.Contains("days ago", _vm.LastLogonDisplay);
    }

    [Fact]
    public async Task Query_DisabledAccount_FlagsDisabledState()
    {
        GivenQueryReturns(Info(context: new ComputerContext(null, null, null, true)));

        await QueryAsync();

        Assert.True(_vm.IsAccountDisabled);
        Assert.Equal("Disabled", _vm.AccountStateDisplay);
    }

    [Fact]
    public async Task Query_ActiveAccount_IsNotFlaggedDisabled()
    {
        GivenQueryReturns(Info(context: new ComputerContext(null, null, null, false)));

        await QueryAsync();

        Assert.False(_vm.IsAccountDisabled);
        Assert.Equal("Active", _vm.AccountStateDisplay);
    }

    [Fact]
    public async Task Query_WrapsDnAtCommas_NotInsideRdnValues()
    {
        // A space inside an RDN value ("Default Computers") must become non-breaking so the line
        // never splits there, while each comma is followed by a normal space (the wrap point).
        GivenQueryReturns(Info(dn: "CN=PC001,OU=Default Computers,DC=corp,DC=local"));

        await QueryAsync();

        Assert.Equal(
            "CN=PC001, OU=Default Computers, DC=corp, DC=local",
            _vm.ComputerDnDisplay);
    }

    // ---- Reveal toggle ----

    [Fact]
    public async Task ToggleReveal_FlipsPasswordDisplayAndLabel()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();

        Assert.Equal("secret", _vm.PasswordDisplay);
        Assert.Equal("_Hide", _vm.RevealToggleLabel);

        _vm.ToggleRevealCommand.Execute(null);
        Assert.Equal(Masked, _vm.PasswordDisplay);
        Assert.Equal("_Show", _vm.RevealToggleLabel);

        _vm.ToggleRevealCommand.Execute(null);
        Assert.Equal("secret", _vm.PasswordDisplay);
        Assert.Equal("_Hide", _vm.RevealToggleLabel);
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
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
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
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(Task.FromResult(false));

        await _vm.RotateCommand.ExecuteAsync(null);

        await _laps.DidNotReceive().RotatePasswordAsync(Arg.Any<LapsPasswordInfo>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Rotate_WhenConfirmed_Succeeds_SetsStatusAndDelegates()
    {
        LapsPasswordInfo info = Info(source: LapsSource.LegacyLapsCleartext);
        GivenQueryReturns(info);
        await QueryAsync();
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(Task.FromResult(true));
        _laps.RotatePasswordAsync(Arg.Any<LapsPasswordInfo>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result.Success()));

        await _vm.RotateCommand.ExecuteAsync(null);

        await _laps.Received(1).RotatePasswordAsync(info, Arg.Any<CancellationToken>());
        // The rotate confirmation must be flagged destructive so the dialog defaults to Cancel.
        await _dialogs.Received(1).ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), destructive: true);
        Assert.Equal(
            "Password expired. The computer will set a new one on its next Group Policy refresh — "
                + "typically within about two hours. Query again to check for the new password; running "
                + "gpupdate on the client forces an earlier rotation.",
            _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
        // The expiration attribute was just set to expired; the card must not keep showing the
        // stale future time (a new query shows the real state once the client has rotated).
        Assert.Equal("Expired", _vm.ExpiresDisplay);
        Assert.Equal(ExpirationState.Expired, _vm.ExpirationState);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Rotate_WhenConfirmed_Fails_KeepsExpiresDisplay()
    {
        DateTimeOffset future = DateTimeOffset.UtcNow.AddDays(2);
        GivenQueryReturns(Info(expires: future));
        await QueryAsync();
        string before = _vm.ExpiresDisplay;
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(Task.FromResult(true));
        _laps.RotatePasswordAsync(Arg.Any<LapsPasswordInfo>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result.Failure(LapsErrorCode.RotateAccessDenied)));

        await _vm.RotateCommand.ExecuteAsync(null);

        Assert.Equal(before, _vm.ExpiresDisplay);
    }

    [Fact]
    public async Task Rotate_WhenConfirmed_Fails_MapsStatus()
    {
        GivenQueryReturns(Info());
        await QueryAsync();
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(Task.FromResult(true));
        _laps.RotatePasswordAsync(Arg.Any<LapsPasswordInfo>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result.Failure(LapsErrorCode.RotateAccessDenied)));

        await _vm.RotateCommand.ExecuteAsync(null);

        Assert.Equal(StatusMessages.Get(LapsErrorCode.RotateAccessDenied), _vm.StatusMessage);
    }

    [Fact]
    public async Task Rotate_WithNoCurrentResult_DoesNothing()
    {
        await _vm.RotateCommand.ExecuteAsync(null);

        await _dialogs.DidNotReceive().ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>());
    }

    // ---- Remote Desktop connect ----

    private void GivenConnectReturns(Result result)
    {
        _rdp.ConnectAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(result));
        _rdp.CanUseSavedCredentials().Returns(true);
    }

    [Fact]
    public async Task Connect_Success_PassesDisplayedCredentialAndSetsSuccessStatus()
    {
        GivenQueryReturns(Info(pw: "secret", account: "Administrator", name: "PC001"));
        await QueryAsync();
        GivenConnectReturns(Result.Success());

        await _vm.ConnectCommand.ExecuteAsync(null);

        await _rdp.Received(1).ConnectAsync("PC001", "Administrator", "secret", Arg.Any<CancellationToken>());
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
        Assert.Contains("PC001", _vm.StatusMessage);
        _clipboard.DidNotReceive().SetText(Arg.Any<string>());
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Connect_CredentialGuardActive_CopiesPasswordForPasting()
    {
        GivenQueryReturns(Info(pw: "secret", account: "superman", name: "PC001"));
        await QueryAsync();
        GivenConnectReturns(Result.Success());
        _rdp.CanUseSavedCredentials().Returns(false);

        await _vm.ConnectCommand.ExecuteAsync(null);

        _clipboard.Received(1).SetText("secret");
        Assert.Equal(1, _scheduler.ScheduleCount);
        Assert.Equal(TimeSpan.FromSeconds(30), _scheduler.LastDelay);
        Assert.Contains("Credential Guard", _vm.StatusMessage);
        Assert.Contains("PC001\\superman", _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
    }

    [Fact]
    public async Task Connect_Failure_MapsStatus()
    {
        GivenQueryReturns(Info());
        await QueryAsync();
        GivenConnectReturns(Result.Failure(LapsErrorCode.RdpClientUnavailable));

        await _vm.ConnectCommand.ExecuteAsync(null);

        Assert.Equal(StatusMessages.Get(LapsErrorCode.RdpClientUnavailable), _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Connect_CredentialStoreFailure_MapsStatus()
    {
        GivenQueryReturns(Info());
        await QueryAsync();
        GivenConnectReturns(Result.Failure(LapsErrorCode.RdpCredentialStoreFailed));

        await _vm.ConnectCommand.ExecuteAsync(null);

        Assert.Equal(StatusMessages.Get(LapsErrorCode.RdpCredentialStoreFailed), _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
    }

    [Fact]
    public async Task Connect_HostUnreachable_MapsStatusAndKeepsPasswordVisible()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        GivenConnectReturns(Result.Failure(LapsErrorCode.RdpHostUnreachable));

        await _vm.ConnectCommand.ExecuteAsync(null);

        Assert.Equal(StatusMessages.Get(LapsErrorCode.RdpHostUnreachable), _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.False(_vm.IsBusy);

        // A failed connect must not hide or mask the already-displayed password, so the user can
        // still copy it and connect manually (e.g. via an RD Gateway).
        Assert.True(_vm.IsResultVisible);
        Assert.True(_vm.IsPasswordRevealed);
        Assert.Equal("secret", _vm.PasswordDisplay);
    }

    [Fact]
    public async Task Connect_WithNoCurrentResult_DoesNothing()
    {
        await _vm.ConnectCommand.ExecuteAsync(null);

        await _rdp.DidNotReceive()
            .ConnectAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Connect_UsesTheCredentialOfTheMostRecentQuery()
    {
        GivenQueryReturns(Info(pw: "first", name: "PC001"));
        await QueryAsync("PC001");
        _laps.GetPasswordAsync("PC002", Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result<LapsPasswordInfo>.Success(Info(pw: "second", name: "PC002"))));
        await QueryAsync("PC002");
        GivenConnectReturns(Result.Success());

        await _vm.ConnectCommand.ExecuteAsync(null);

        await _rdp.Received(1).ConnectAsync("PC002", "Administrator", "second", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Connect_WorksWhileThePasswordIsHidden()
    {
        // The in-memory credential, not the display state, drives the connect.
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        _vm.ToggleRevealCommand.Execute(null);
        GivenConnectReturns(Result.Success());

        await _vm.ConnectCommand.ExecuteAsync(null);

        await _rdp.Received(1).ConnectAsync("PC001", "Administrator", "secret", Arg.Any<CancellationToken>());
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
