using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using NewLapsGui.App;
using NewLapsGui.App.Mvvm;
using NewLapsGui.App.Services;
using NewLapsGui.App.ViewModels;
using NewLapsGui.Core;
using NSubstitute;
using Xunit;

namespace NewLapsGui.Tests.Ui;

public sealed class MainViewModelTests
{
    private static readonly string Masked = new('●', 8);
    private const long OwnedToken = 41L;
    private const long NewerToken = 42L;

    private readonly ILapsService _laps = Substitute.For<ILapsService>();
    private readonly IClipboardService _clipboard = Substitute.For<IClipboardService>();
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();
    private readonly FakeDelayScheduler _scheduler = new();
    private readonly IRdpConnectService _rdp = Substitute.For<IRdpConnectService>();
    private readonly MainViewModel _vm;

    public MainViewModelTests()
    {
        _clipboard.SetTextAsync(Arg.Any<string>()).Returns(Task.FromResult(OwnedToken));
        _clipboard.ClearIfOwnershipMatchesAsync(Arg.Any<long>()).Returns(Task.FromResult(true));
        _rdp.PreflightAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(Result<RdpPreflight>.Success(
                new RdpPreflight(call.ArgAt<string>(0), call.ArgAt<string>(1)))));
        _rdp.LaunchAsync(Arg.Any<RdpPreflight>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result.Success()));

        // Most tests model a host with no UI synchronization context. The dedicated affinity
        // test installs its own context before constructing a ViewModel.
        SynchronizationContext? previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(null);
            _vm = new MainViewModel(_laps, _clipboard, _dialogs, _scheduler, _rdp);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static LapsPasswordInfo Info(
        string pw = "P@ss", string account = "Administrator",
        LapsSource source = LapsSource.WindowsLapsEncrypted, DateTimeOffset? expires = null,
        string dn = "CN=PC001,OU=Workstations,DC=corp,DC=local", string name = "PC001",
        ComputerContext? context = null, bool expirationKnown = true)
        => new(name, dn, account, pw, expires, source, context, expirationKnown);

    private void GivenQueryReturns(LapsPasswordInfo info)
        => _laps.GetPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(Result<LapsPasswordInfo>.Success(info)));

    private async Task QueryAsync(string host = "PC001")
    {
        _vm.ComputerNameInput = host;
        await _vm.QueryCommand.ExecuteAsync(null);
    }

    private static async Task WaitForCompletionAsync(Task task)
    {
        Task completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(task, completed);
        await task;
    }

    // ---- Initialize ----

    [Fact]
    public async Task InitializeAsync_DomainDetected_SetsDomainDisplayAndEnablesQuery()
    {
        _laps.GetCurrentDomain().Returns(Result<DomainInfo>.Success(new DomainInfo("corp.local", "DC=corp,DC=local")));

        await _vm.InitializeAsync();

        Assert.True(_vm.CanQuery);
        Assert.True(_vm.QueryCommand.CanExecute(null));
        Assert.Equal("DOMAIN  CORP.LOCAL", _vm.DomainDisplay);
        Assert.Equal("Ready.", _vm.StatusMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task InitializeAsync_NotDomainJoined_DisablesQueryAndShowsNotice()
    {
        _laps.GetCurrentDomain().Returns(Result<DomainInfo>.Failure(LapsErrorCode.NotDomainJoined));

        await _vm.InitializeAsync();

        Assert.False(_vm.CanQuery);
        Assert.False(_vm.QueryCommand.CanExecute(null));
        Assert.Equal("NOT DOMAIN-JOINED", _vm.DomainDisplay);
        Assert.Equal(StatusMessages.Get(LapsErrorCode.NotDomainJoined), _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task InitializeAsync_DomainControllerUnreachable_ShowsUnavailableAndDisablesQuery()
    {
        _laps.GetCurrentDomain().Returns(Result<DomainInfo>.Failure(LapsErrorCode.DomainControllerUnreachable));

        await _vm.InitializeAsync();

        Assert.False(_vm.CanQuery);
        Assert.False(_vm.QueryCommand.CanExecute(null));
        Assert.Equal("DOMAIN UNAVAILABLE", _vm.DomainDisplay);
        Assert.Equal(StatusMessages.Get(LapsErrorCode.DomainControllerUnreachable), _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task InitializeAsync_DoesNotBlockCallerAndDetectsDomainOffCallerThread()
    {
        using var detectionStarted = new ManualResetEventSlim();
        using var releaseDetection = new ManualResetEventSlim();
        int callerThreadId = Environment.CurrentManagedThreadId;
        int detectionThreadId = 0;
        _laps.GetCurrentDomain().Returns(_ =>
        {
            detectionThreadId = Environment.CurrentManagedThreadId;
            detectionStarted.Set();
            if (!releaseDetection.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Test did not release domain detection.");
            }

            return Result<DomainInfo>.Success(new DomainInfo("corp.local", "DC=corp,DC=local"));
        });

        Task initialization = _vm.InitializeAsync();
        try
        {
            Assert.True(detectionStarted.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(initialization.IsCompleted);
            Assert.NotEqual(callerThreadId, detectionThreadId);
            Assert.True(_vm.IsBusy);
            Assert.False(_vm.CanQuery);
            Assert.False(_vm.QueryCommand.CanExecute(null));
            Assert.Equal("DETECTING DOMAIN", _vm.DomainDisplay);
            Assert.Equal("Detecting domain…", _vm.StatusMessage);
        }
        finally
        {
            releaseDetection.Set();
        }

        await initialization;

        Assert.True(_vm.CanQuery);
        Assert.Equal("DOMAIN  CORP.LOCAL", _vm.DomainDisplay);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task InitializeAsync_UnexpectedException_DisablesQueryAndShowsSafeError()
    {
        _laps.GetCurrentDomain().Returns(_ => throw new InvalidOperationException("detection failed"));

        await _vm.InitializeAsync();

        Assert.False(_vm.CanQuery);
        Assert.False(_vm.QueryCommand.CanExecute(null));
        Assert.Equal("DOMAIN UNAVAILABLE", _vm.DomainDisplay);
        Assert.Equal(StatusMessages.Get(LapsErrorCode.Unknown), _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.False(_vm.IsBusy);
    }

    // ---- Shared operation gate ----

    [Fact]
    public async Task Operations_WhileQueryRuns_DisableEveryAsyncCommand()
    {
        var pending = new TaskCompletionSource<Result<LapsPasswordInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _laps.GetPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(pending.Task);
        _vm.ComputerNameInput = "PC001";

        Task query = _vm.QueryCommand.ExecuteAsync(null);
        try
        {
            Assert.True(_vm.IsBusy);
            Assert.False(_vm.QueryCommand.CanExecute(null));
            Assert.False(_vm.CopyCommand.CanExecute(null));
            Assert.False(_vm.RotateCommand.CanExecute(null));
            Assert.False(_vm.ConnectCommand.CanExecute(null));
        }
        finally
        {
            pending.SetResult(Result<LapsPasswordInfo>.Success(Info()));
            await query;
        }

        Assert.False(_vm.IsBusy);
        Assert.True(_vm.CopyCommand.CanExecute(null));
        Assert.True(_vm.RotateCommand.CanExecute(null));
        Assert.True(_vm.ConnectCommand.CanExecute(null));
    }

    [Fact]
    public async Task Operations_DirectExecuteAsyncCalls_DoNotOverlap()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        var pending = new TaskCompletionSource<Result<LapsPasswordInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _laps.GetPasswordAsync("PC002", Arg.Any<CancellationToken>()).Returns(pending.Task);
        _vm.ComputerNameInput = "PC002";

        Task query = _vm.QueryCommand.ExecuteAsync(null);
        Task copy = _vm.CopyCommand.ExecuteAsync(null);
        try
        {
            // ExecuteAsync bypasses ICommand.CanExecute, so the ViewModel itself must serialize it.
            Assert.True(_vm.IsBusy);
            Assert.False(copy.IsCompleted);
        }
        finally
        {
            pending.SetResult(Result<LapsPasswordInfo>.Success(Info(pw: "second", name: "PC002")));
            await Task.WhenAll(query, copy);
        }

        Assert.False(_vm.IsBusy);
        Assert.Equal("second", _vm.PasswordDisplay);
        await _clipboard.Received(1).SetTextAsync("second");
    }

    [Fact]
    public async Task Operations_DirectEmptyQuery_WaitsForRunningOperationBeforeUpdatingStatus()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        var pendingCopy = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        _clipboard.SetTextAsync("secret").Returns(pendingCopy.Task);
        Task copy = _vm.CopyCommand.ExecuteAsync(null);
        _vm.ComputerNameInput = " ";

        Task query = _vm.QueryCommand.ExecuteAsync(null);
        try
        {
            Assert.False(copy.IsCompleted);
            Assert.False(query.IsCompleted);
            Assert.Equal("Password retrieved.", _vm.StatusMessage);
        }
        finally
        {
            pendingCopy.SetResult(OwnedToken);
            await Task.WhenAll(copy, query);
        }

        Assert.Equal("Enter a computer name to query.", _vm.StatusMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Operations_QueuedAfterEarlierAsyncVoidFault_RemainBusyAndDisabled()
    {
        _laps.GetCurrentDomain().Returns(Result<DomainInfo>.Success(new DomainInfo("corp.local", "DC=corp,DC=local")));
        await _vm.InitializeAsync();
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();

        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingConnect = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(confirmation.Task);
        _clipboard.SetTextAsync("secret").Returns(Task.FromResult(OwnedToken));
        _rdp.LaunchAsync(Arg.Any<RdpPreflight>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                connectStarted.SetResult(true);
                return pendingConnect.Task;
            });
        // The async-void path reports an unexpected fault after its Task has completed. A direct
        // ExecuteAsync call queued behind it must already own the gate when that late handler runs.
        _vm.RotateCommand.Execute(null);
        Task connect = _vm.ConnectCommand.ExecuteAsync(null);
        try
        {
            Assert.True(_vm.IsBusy);
            Assert.False(connect.IsCompleted);

            confirmation.SetException(new InvalidOperationException("confirmation failed"));
            await WaitForCompletionAsync(connectStarted.Task);

            Assert.True(_vm.IsBusy);
            Assert.False(_vm.QueryCommand.CanExecute(null));
            Assert.False(_vm.CopyCommand.CanExecute(null));
            Assert.False(_vm.RotateCommand.CanExecute(null));
            Assert.False(_vm.ConnectCommand.CanExecute(null));
            Assert.False(connect.IsCompleted);
        }
        finally
        {
            confirmation.TrySetResult(false);
            pendingConnect.TrySetResult(Result.Success());
            await WaitForCompletionAsync(connect);
        }

        Assert.False(_vm.IsBusy);
        Assert.True(_vm.QueryCommand.CanExecute(null));
        Assert.True(_vm.CopyCommand.CanExecute(null));
        Assert.True(_vm.RotateCommand.CanExecute(null));
        Assert.True(_vm.ConnectCommand.CanExecute(null));
    }

    [Fact]
    public async Task Operations_LateAsyncVoidFault_DoesNotOverwriteQueuedOperationStatus()
    {
        _laps.GetCurrentDomain().Returns(Result<DomainInfo>.Success(new DomainInfo("corp.local", "DC=corp,DC=local")));
        await _vm.InitializeAsync();
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();

        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingSecond = new TaskCompletionSource<Result<LapsPasswordInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(confirmation.Task);
        _laps.GetPasswordAsync("PC002", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            secondStarted.TrySetResult(true);
            return pendingSecond.Task;
        });

        bool staleFaultObserved = false;
        _vm.StatusChanged += (_, _) =>
        {
            if (secondStarted.Task.IsCompleted
                && _vm.StatusMessage == StatusMessages.Get(LapsErrorCode.Unknown)
                && _vm.StatusSeverity == StatusSeverity.Error)
            {
                staleFaultObserved = true;
            }
        };

        // AsyncRelayCommand raises this after the ViewModel gate is released but before async-void
        // delivers its exception to OnCommandFault. Queue the next operation at that exact point.
        Task? second = null;
        _vm.RotateCommand.CanExecuteChanged += (_, _) =>
        {
            if (second is null && confirmation.Task.IsFaulted && !_vm.IsBusy)
            {
                _vm.ComputerNameInput = "PC002";
                second = _vm.QueryCommand.ExecuteAsync(null);
            }
        };

        try
        {
            _vm.RotateCommand.Execute(null);
            confirmation.SetException(new InvalidOperationException("confirmation failed"));

            await WaitForCompletionAsync(secondStarted.Task);
            Assert.NotNull(second);
            Assert.False(staleFaultObserved);
            Assert.Equal("Querying…", _vm.StatusMessage);
            Assert.Equal(StatusSeverity.None, _vm.StatusSeverity);
            Assert.True(_vm.IsBusy);
            Assert.False(second!.IsCompleted);

            pendingSecond.SetResult(Result<LapsPasswordInfo>.Success(Info(pw: "second", name: "PC002")));
            await second;
        }
        finally
        {
            confirmation.TrySetResult(false);
            pendingSecond.TrySetResult(Result<LapsPasswordInfo>.Success(Info(pw: "second", name: "PC002")));
            if (second != null)
            {
                await second;
            }
        }
    }

    [Fact]
    public async Task ClearClipboardForShutdownAsync_CancelsPendingAndQueuedOperationsAfterDisablingCommands()
    {
        var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingFirst = new TaskCompletionSource<Result<LapsPasswordInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken firstToken = default;
        CancellationTokenRegistration? registration = null;
        bool commandsDisabledWhenCanceled = false;
        _laps.GetPasswordAsync("PC001", Arg.Any<CancellationToken>()).Returns(call =>
        {
            firstToken = call.ArgAt<CancellationToken>(1);
            registration = firstToken.Register(() =>
            {
                commandsDisabledWhenCanceled =
                    !_vm.QueryCommand.CanExecute(null)
                    && !_vm.CopyCommand.CanExecute(null)
                    && !_vm.RotateCommand.CanExecute(null)
                    && !_vm.ConnectCommand.CanExecute(null);
                pendingFirst.TrySetCanceled(firstToken);
            });
            firstStarted.TrySetResult(true);
            return pendingFirst.Task;
        });
        _vm.ComputerNameInput = "PC001";

        Task first = _vm.QueryCommand.ExecuteAsync(null);
        Task? queued = null;
        try
        {
            await WaitForCompletionAsync(firstStarted.Task);
            _vm.ComputerNameInput = "PC002";
            queued = _vm.QueryCommand.ExecuteAsync(null);

            await _vm.ClearClipboardForShutdownAsync();

            Assert.True(firstToken.IsCancellationRequested);
            Assert.True(commandsDisabledWhenCanceled);
            await WaitForCompletionAsync(first);
            await WaitForCompletionAsync(queued);
            await _laps.DidNotReceive().GetPasswordAsync("PC002", Arg.Any<CancellationToken>());
            Assert.False(_vm.IsBusy);
        }
        finally
        {
            registration?.Dispose();
            pendingFirst.TrySetResult(Result<LapsPasswordInfo>.Success(Info()));
            await first;
            if (queued != null)
            {
                await queued;
            }
        }
    }

    [Fact]
    public async Task AsyncRelayCommand_OverlappingExecutions_RemainDisabledUntilAllComplete()
    {
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int executionCount = 0;
        var command = new AsyncRelayCommand(() => ++executionCount == 1 ? first.Task : second.Task);
        int canExecuteChanges = 0;
        command.CanExecuteChanged += (_, _) => canExecuteChanges++;

        Task firstExecution = command.ExecuteAsync(null);
        Task secondExecution = command.ExecuteAsync(null);
        try
        {
            Assert.Equal(2, executionCount);
            Assert.False(command.CanExecute(null));

            first.SetResult(true);
            await firstExecution;

            Assert.False(secondExecution.IsCompleted);
            Assert.False(command.CanExecute(null));
        }
        finally
        {
            second.SetResult(true);
            await secondExecution;
        }

        Assert.True(command.CanExecute(null));
        Assert.Equal(2, canExecuteChanges);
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
    public async Task SetStatus_FromWorker_PostsToCapturedContextAndRaisesStatusChangedOnContextThread()
    {
        using var context = new RecordingSynchronizationContext();
        MainViewModel? vm = null;
        await context.RunAsync(() => vm = new MainViewModel(_laps, _clipboard, _dialogs, _scheduler, _rdp));
        Assert.NotNull(vm);
        MainViewModel viewModel = vm!;

        int contextThreadId = context.ThreadId;
        var statusThreadIds = new ConcurrentQueue<int>();
        viewModel.StatusChanged += (_, _) => statusThreadIds.Enqueue(Environment.CurrentManagedThreadId);
        _laps.GetPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<LapsPasswordInfo>.Success(Info(pw: "secret"))));
        viewModel.ComputerNameInput = "PC001";
        int workerThreadId = 0;

        await Task.Run(() =>
        {
            workerThreadId = Environment.CurrentManagedThreadId;
            return viewModel.QueryCommand.ExecuteAsync(null);
        });

        Assert.Equal(2, context.PostCount);
        await context.RunAsync(() => { }); // barrier: all earlier posted status work is complete

        Assert.Equal(2, statusThreadIds.Count);
        Assert.NotEqual(contextThreadId, workerThreadId);
        Assert.All(statusThreadIds, threadId => Assert.Equal(contextThreadId, threadId));
        Assert.Equal("Password retrieved.", viewModel.StatusMessage);
        Assert.Equal(StatusSeverity.Success, viewModel.StatusSeverity);
    }

    [Fact]
    public async Task SetStatusIfCurrent_PreemptedBeforePostedCallbackRuns_DoesNotOverwriteNewerStatus()
    {
        var context = new ManualSynchronizationContext();
        MainViewModel? vm = null;
        long operationVersion = 0;
        long statusVersion = 0;
        await context.RunAsync(() =>
        {
            vm = new MainViewModel(_laps, _clipboard, _dialogs, _scheduler, _rdp);
            operationVersion = ReadViewModelVersion(vm, "_operationVersion");
            statusVersion = ReadViewModelVersion(vm, "_statusVersion");
        });
        MainViewModel viewModel = vm!;
        // Queue the delayed update first, then let a newer operation apply on the captured context
        // before that queued callback executes. The callback must revalidate both versions.
        await Task.Run(() => viewModel.SetStatusIfCurrent(
            operationVersion, statusVersion, "Stale delayed status", StatusSeverity.Error));
        Assert.Equal(1, context.PendingCount);
        await context.RunAsync(() => InvokeSetStatus(viewModel, "Newer operation status", StatusSeverity.Success));
        Assert.Equal("Newer operation status", viewModel.StatusMessage);

        context.PumpAll();

        Assert.Equal("Newer operation status", viewModel.StatusMessage);
        Assert.Equal(StatusSeverity.Success, viewModel.StatusSeverity);
        Assert.Equal(0, context.PendingCount);
    }

    private static long ReadViewModelVersion(MainViewModel viewModel, string fieldName)
        => (long)typeof(MainViewModel)
            .GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(viewModel)!;

    private static void InvokeSetStatus(MainViewModel viewModel, string message, StatusSeverity severity)
        => typeof(MainViewModel)
            .GetMethod("SetStatus", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(viewModel, new object[] { message, severity });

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
    public async Task Query_NotFound_WhenSuggestThrows_PreservesOriginalNotFoundStatus()
    {
        _laps.GetPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<LapsPasswordInfo>.Failure(LapsErrorCode.ComputerNotFound)));
        _laps.SuggestComputerNamesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Result<IReadOnlyList<string>>>(
                new InvalidOperationException("suggestion failed")));

        Exception? error = await Record.ExceptionAsync(() => QueryAsync("PC001"));

        Assert.Null(error);
        Assert.Equal(StatusMessages.Get(LapsErrorCode.ComputerNotFound), _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Query_NotFound_LookupAndSuggestionsShareShutdownCancellationToken()
    {
        var tokens = new List<CancellationToken>();
        _laps.GetPasswordAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                tokens.Add(call.ArgAt<CancellationToken>(1));
                return Task.FromResult(Result<LapsPasswordInfo>.Failure(LapsErrorCode.ComputerNotFound));
            });
        _laps.SuggestComputerNamesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                tokens.Add(call.ArgAt<CancellationToken>(1));
                return Task.FromResult(Result<IReadOnlyList<string>>.Success(new List<string>()));
            });

        await QueryAsync("PC001");
        await _vm.ClearClipboardForShutdownAsync();

        Assert.Equal(2, tokens.Count);
        Assert.All(tokens, token => Assert.True(token.CanBeCanceled));
        Assert.Equal(tokens[0], tokens[1]);
        Assert.All(tokens, token => Assert.True(token.IsCancellationRequested));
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

    [Fact]
    public async Task Query_UnknownExpiration_ShowsUnknownState()
    {
        GivenQueryReturns(Info(expires: null, expirationKnown: false));

        await QueryAsync();

        Assert.Equal(ExpirationState.Never, _vm.ExpirationState);
        Assert.Equal("Unknown", _vm.ExpiresDisplay);
    }

    // ---- Computer context (OS / last logon / account state) ----

    [Fact]
    public async Task Query_MissingContext_ShowsUnknownLogonAndAccountState()
    {
        GivenQueryReturns(Info(context: null));

        await QueryAsync();

        Assert.Equal("Unknown", _vm.LastLogonDisplay);
        Assert.Equal("Unknown", _vm.AccountStateDisplay);
        Assert.False(_vm.IsAccountDisabled);
        Assert.True(_vm.IsAccountStateVisible);
    }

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
    public async Task Query_UnknownLastLogon_ShowsUnknown()
    {
        GivenQueryReturns(Info(context: new ComputerContext(
            null, null, null, false, IsLastLogonKnown: false)));

        await QueryAsync();

        Assert.Equal("Unknown", _vm.LastLogonDisplay);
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
        Assert.True(_vm.IsAccountStateVisible);
    }

    [Fact]
    public async Task Query_ActiveAccount_IsNotFlaggedDisabled()
    {
        GivenQueryReturns(Info(context: new ComputerContext(null, null, null, false)));

        await QueryAsync();

        Assert.False(_vm.IsAccountDisabled);
        Assert.Equal("Active", _vm.AccountStateDisplay);
        Assert.False(_vm.IsAccountStateVisible);
    }

    [Fact]
    public async Task Query_UnknownAccountState_IsVisibleAndNotActive()
    {
        GivenQueryReturns(Info(context: new ComputerContext(
            null, null, null, false, IsAccountStateKnown: false)));

        await QueryAsync();

        Assert.False(_vm.IsAccountDisabled);
        Assert.Equal("Unknown", _vm.AccountStateDisplay);
        Assert.True(_vm.IsAccountStateVisible);
    }

    [Fact]
    public async Task Query_WrapsDnAtCommas_NotInsideRdnValues()
    {
        // A space inside an RDN value ("Default Computers") must become non-breaking so the line
        // never splits there, while each comma is followed by a normal space (the wrap point).
        GivenQueryReturns(Info(dn: "CN=PC001,OU=Default Computers,DC=corp,DC=local"));

        await QueryAsync();

        Assert.Equal(
            "CN=PC001, OU=Default\u00A0Computers, DC=corp, DC=local",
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

        await _clipboard.Received(1).SetTextAsync("secret");
        Assert.Equal(1, _scheduler.ScheduleCount);
        Assert.Equal(TimeSpan.FromSeconds(30), _scheduler.LastDelay);
        Assert.Equal("Password copied; clipboard clears in 30 seconds.", _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
    }

    [Fact]
    public async Task Copy_AutoClear_ClearsWhenClipboardStillOwnsTheToken()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);

        await _scheduler.FireAsync();

        await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(OwnedToken);
        Assert.Equal("Password removed from clipboard.", _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
    }

    [Fact]
    public async Task Copy_AutoClear_PreservesSupersedingClipboardContent()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken).Returns(Task.FromResult(false));

        await _scheduler.FireAsync();

        await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(OwnedToken);
        Assert.Equal("Password copied; clipboard clears in 30 seconds.", _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
    }

    [Fact]
    public async Task Copy_AutoClear_StaleScheduledCallback_DoesNotClearANewerToken()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.SetTextAsync("secret").Returns(Task.FromResult(NewerToken));
        await _vm.CopyCommand.ExecuteAsync(null);

        // A callback already queued when the old timer was disposed must still be harmless.
        await _scheduler.FireAsync(1);

        await _clipboard.DidNotReceive().ClearIfOwnershipMatchesAsync(Arg.Any<long>());

        await _scheduler.FireAsync();

        await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(NewerToken);
        await _clipboard.DidNotReceive().ClearIfOwnershipMatchesAsync(OwnedToken);
    }

    [Fact]
    public async Task Copy_SameTextRecopy_AutoClearUsesOnlyTheNewerToken()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.SetTextAsync("secret").Returns(Task.FromResult(NewerToken));
        await _vm.CopyCommand.ExecuteAsync(null);

        await _scheduler.FireAsync();

        await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(NewerToken);
        await _clipboard.DidNotReceive().ClearIfOwnershipMatchesAsync(OwnedToken);
    }

    [Fact]
    public async Task Copy_SecondCopy_CancelsThePriorClearHandle()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();

        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.SetTextAsync("secret").Returns(Task.FromResult(NewerToken));
        await _vm.CopyCommand.ExecuteAsync(null);

        Assert.Equal(2, _scheduler.ScheduleCount);
        Assert.Equal(1, _scheduler.DisposeCount);
    }

    [Fact]
    public async Task Copy_WithNoPassword_DoesNothing()
    {
        await _vm.CopyCommand.ExecuteAsync(null);

        await _clipboard.DidNotReceive().SetTextAsync(Arg.Any<string>());
        Assert.Equal(0, _scheduler.ScheduleCount);
    }

    // ---- Clipboard unavailable (another program holds it open) ----

    private static ClipboardUnavailableException ClipboardBusy()
        => new(new System.Runtime.InteropServices.COMException("locked", unchecked((int)0x800401D0)));

    [Fact]
    public async Task Copy_WhenClipboardIsBusy_ReportsItSpecificallyInsteadOfAGenericError()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        _clipboard.SetTextAsync(Arg.Any<string>()).Returns(Task.FromException<long>(ClipboardBusy()));

        await _vm.CopyCommand.ExecuteAsync(null);

        Assert.Equal(StatusMessages.ClipboardBusy, _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.Equal(0, _scheduler.ScheduleCount); // nothing was copied, so nothing to auto-clear
        Assert.True(_vm.IsResultVisible);           // the password stays available to retry
    }

    [Fact]
    public async Task Copy_WhenClipboardIsBusy_LeavesAnEarlierAutoClearRunning()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.SetTextAsync(Arg.Any<string>()).Returns(Task.FromException<long>(ClipboardBusy()));

        await _vm.CopyCommand.ExecuteAsync(null);

        // The first copy is still on the clipboard, so its 30-second wipe must not be cancelled.
        Assert.Equal(1, _scheduler.ScheduleCount);
        Assert.Equal(0, _scheduler.DisposeCount);
    }

    [Fact]
    public async Task Copy_AfterABusyFailure_SucceedsWhenTheClipboardFreesUp()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        _clipboard.SetTextAsync(Arg.Any<string>()).Returns(Task.FromException<long>(ClipboardBusy()));
        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.SetTextAsync(Arg.Any<string>()).Returns(Task.FromResult(OwnedToken));

        await _vm.CopyCommand.ExecuteAsync(null);

        Assert.Equal("Password copied; clipboard clears in 30 seconds.", _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
        Assert.Equal(1, _scheduler.ScheduleCount);
    }

    [Fact]
    public async Task AutoClear_WhenTheTokenCannotBeCleared_WarnsThePasswordMayRemainAfterRetries()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken)
            .Returns(Task.FromException<bool>(ClipboardBusy()));

        for (int attempt = 0; attempt < 4; attempt++)
        {
            await _scheduler.FireAsync();
        }

        Assert.Equal(StatusMessages.ClipboardClearFailed, _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
    }

    [Fact]
    public async Task AutoClear_UnexpectedFailure_IsReportedInsteadOfBeingSwallowed()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken)
            .Returns(Task.FromException<bool>(new InvalidOperationException("unexpected clear failure")));

        await _scheduler.FireAsync();
        Assert.Equal(StatusMessages.ClipboardClearRetrying, _vm.StatusMessage);

        for (int attempt = 1; attempt < 4; attempt++)
        {
            await _scheduler.FireAsync();
        }

        Assert.Equal(StatusMessages.ClipboardClearFailed, _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
    }

    [Fact]
    public async Task AutoClear_WhenClipboardBusy_SchedulesBackoffRetryAndEventuallyClears()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken)
            .Returns(Task.FromException<bool>(ClipboardBusy()));

        await _scheduler.FireAsync();

        Assert.Equal(2, _scheduler.ScheduleCount);
        Assert.Equal(TimeSpan.FromSeconds(1), _scheduler.LastDelay);
        // A pending retry is not yet a failure, so no "password may remain" warning.
        Assert.Equal(StatusMessages.ClipboardClearRetrying, _vm.StatusMessage);
        Assert.Equal(StatusSeverity.None, _vm.StatusSeverity);

        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken).Returns(Task.FromResult(true));
        await _scheduler.FireAsync();

        await _clipboard.Received(2).ClearIfOwnershipMatchesAsync(OwnedToken);
        Assert.Equal(2, _scheduler.ScheduleCount);
        Assert.Equal("Password removed from clipboard.", _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
    }

    [Fact]
    public async Task AutoClear_WhenClipboardStaysBusy_BackoffIsBoundedAndStopsScheduling()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken)
            .Returns(Task.FromException<bool>(ClipboardBusy()));

        for (int attempt = 0; attempt < 4; attempt++)
        {
            await _scheduler.FireAsync();
        }

        Assert.Equal(4, _scheduler.ScheduleCount); // initial 30-second clear + three retries
        Assert.Equal(new[] { 30, 1, 2, 4 }, _scheduler.Delays.Select(delay => (int)delay.TotalSeconds));
        await _clipboard.Received(4).ClearIfOwnershipMatchesAsync(OwnedToken);
        Assert.Equal(StatusMessages.ClipboardClearFailed, _vm.StatusMessage);
    }

    [Fact]
    public async Task AutoClear_StaleRetry_DoesNotClearOrRescheduleForANewerToken()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken)
            .Returns(Task.FromException<bool>(ClipboardBusy()));
        await _scheduler.FireAsync();
        Assert.Equal(2, _scheduler.ScheduleCount); // the failed clear queued its retry

        _clipboard.SetTextAsync("secret").Returns(Task.FromResult(NewerToken));
        await _vm.CopyCommand.ExecuteAsync(null);
        await _scheduler.FireAsync(2); // already queued when the newer copy cancelled it

        await _clipboard.DidNotReceive().ClearIfOwnershipMatchesAsync(NewerToken);
        Assert.Equal(3, _scheduler.ScheduleCount);

        await _scheduler.FireAsync();
        await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(NewerToken);
    }

    [Fact]
    public async Task AutoClear_Failure_DoesNotOverwriteANewerUnrelatedOperationStatus()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        await QueryAsync(); // a newer operation now owns the status line
        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken)
            .Returns(Task.FromException<bool>(ClipboardBusy()));

        await _scheduler.FireAsync();

        Assert.Equal("Password retrieved.", _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
        Assert.Equal(2, _scheduler.ScheduleCount); // cleanup still retries; only stale status is suppressed
    }

    [Fact]
    public async Task AutoClear_Success_DoesNotOverwriteANewerOperationStatus()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        var clearStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingClear = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken).Returns(_ =>
        {
            clearStarted.TrySetResult(true);
            return pendingClear.Task;
        });

        Task autoClear = _scheduler.FireAsync();
        await WaitForCompletionAsync(clearStarted.Task);
        try
        {
            await QueryAsync(); // a newer operation now owns the status line
            Assert.Equal("Password retrieved.", _vm.StatusMessage);
        }
        finally
        {
            pendingClear.TrySetResult(true);
            await autoClear;
        }

        Assert.Equal("Password retrieved.", _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
    }

    [Fact]
    public async Task AutoClear_Success_DoesNotUpdateStatusAfterShutdownStarts()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        var clearStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingClear = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken).Returns(_ =>
        {
            clearStarted.TrySetResult(true);
            return pendingClear.Task;
        });

        Task autoClear = _scheduler.FireAsync();
        await WaitForCompletionAsync(clearStarted.Task);
        Task shutdown = _vm.ClearClipboardForShutdownAsync();
        Assert.False(shutdown.IsCompleted);
        pendingClear.SetResult(true);
        await Task.WhenAll(autoClear, shutdown);

        Assert.Equal("Password copied; clipboard clears in 30 seconds.", _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
    }

    [Fact]
    public async Task Copy_WhenTimerSchedulingThrows_ImmediatelyClearsTheWriteAndSurfacesFailure()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        _scheduler.ScheduleException = new InvalidOperationException("timer unavailable");

        await _vm.CopyCommand.ExecuteAsync(null);

        await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(OwnedToken);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity); // nothing remains copied
        Assert.Contains("schedule", _vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cleared immediately", _vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("may remain", _vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Connect_WhenTimerSchedulingThrows_SaysRemoteDesktopWasNotStartedAsAnError()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        _scheduler.ScheduleException = new InvalidOperationException("timer unavailable");

        await _vm.ConnectCommand.ExecuteAsync(null);

        await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(OwnedToken);
        await _rdp.DidNotReceive().LaunchAsync(Arg.Any<RdpPreflight>(), Arg.Any<CancellationToken>());
        Assert.StartsWith("Remote Desktop was not started.", _vm.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("cleared immediately", _vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
    }

    [Fact]
    public async Task ClearClipboardForShutdownAsync_AwaitsQuiescenceBeforeFinalTokenCleanup()
    {
        var clipboard = new RecordingClipboardService();
        MainViewModel vm = CreateViewModel(clipboard);
        GivenQueryReturns(Info(pw: "secret"));
        vm.ComputerNameInput = "PC001";
        await vm.QueryCommand.ExecuteAsync(null);
        await vm.CopyCommand.ExecuteAsync(null);

        Task shutdown = vm.ClearClipboardForShutdownAsync();
        try
        {
            Task started = await Task.WhenAny(
                clipboard.QuiesceStarted.Task, Task.Delay(TimeSpan.FromSeconds(1)));
            Assert.Same(clipboard.QuiesceStarted.Task, started);
            Assert.False(shutdown.IsCompleted);
            Assert.Equal(new[] { "set", "quiesce" }, clipboard.Operations);
            Assert.InRange(clipboard.LastQuiesceTimeout, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(5));

            clipboard.QuiesceGate.SetResult(true);
            await shutdown;

            Assert.Equal(new[] { "set", "quiesce", "clear" }, clipboard.Operations);
        }
        finally
        {
            clipboard.QuiesceGate.TrySetResult(true);
            await shutdown;
        }
    }

    [Fact]
    public async Task ClearClipboardForShutdownAsync_QuiescenceFailure_StillAttemptsFinalTokenCleanup()
    {
        var clipboard = new RecordingClipboardService
        {
            QuiesceException = new ClipboardCleanupException(new InvalidOperationException("late cleanup failed")),
        };
        MainViewModel vm = CreateViewModel(clipboard);
        GivenQueryReturns(Info(pw: "secret"));
        vm.ComputerNameInput = "PC001";
        await vm.QueryCommand.ExecuteAsync(null);
        await vm.CopyCommand.ExecuteAsync(null);

        await vm.ClearClipboardForShutdownAsync();

        Assert.Equal(1, clipboard.QuiesceCalls);
        Assert.Equal(new[] { "set", "quiesce", "clear" }, clipboard.Operations);
    }

    private MainViewModel CreateViewModel(IClipboardService clipboard)
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(null);
            return new MainViewModel(_laps, clipboard, _dialogs, _scheduler, _rdp);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    // ---- Normal-shutdown clipboard cleanup ----

    [Fact]
    public async Task ClearClipboardForShutdownAsync_DisposesTimerAndClearsOnlyTheOwnedToken()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);

        await _vm.ClearClipboardForShutdownAsync();
        await _scheduler.FireAsync(); // even an already-queued callback is now stale

        Assert.Equal(1, _scheduler.DisposeCount);
        await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(OwnedToken);
        await _clipboard.DidNotReceive().ClearIfOwnershipMatchesAsync(NewerToken);
    }

    [Fact]
    public async Task ClearClipboardForShutdownAsync_WithoutACopy_DoesNotTouchTheClipboard()
    {
        await _vm.ClearClipboardForShutdownAsync();

        Assert.Equal(0, _scheduler.DisposeCount);
        await _clipboard.DidNotReceive().ClearIfOwnershipMatchesAsync(Arg.Any<long>());
    }

    [Fact]
    public async Task ClearClipboardForShutdownAsync_ClearFailure_DoesNotPreventShutdown()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken)
            .Returns(Task.FromException<bool>(ClipboardBusy()));

        await _vm.ClearClipboardForShutdownAsync();

        Assert.Equal(1, _scheduler.DisposeCount);
        await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(OwnedToken);
    }

    [Fact]
    public async Task ClearClipboardForShutdownAsync_PendingCopy_WaitsThenClearsLatePublishedToken()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        var writeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingWrite = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        _clipboard.SetTextAsync("secret").Returns(_ =>
        {
            writeStarted.TrySetResult(true);
            return pendingWrite.Task;
        });

        Task copy = _vm.CopyCommand.ExecuteAsync(null);
        await writeStarted.Task;
        Task shutdown = _vm.ClearClipboardForShutdownAsync();
        try
        {
            Assert.False(shutdown.IsCompleted);
            await _clipboard.DidNotReceive().ClearIfOwnershipMatchesAsync(Arg.Any<long>());

            pendingWrite.SetResult(OwnedToken);
            await Task.WhenAll(copy, shutdown);

            await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(OwnedToken);
            Assert.Equal(0, _scheduler.ScheduleCount); // shutdown suppresses the late timer
            Assert.Equal("Password retrieved.", _vm.StatusMessage); // no late copy status overwrite
        }
        finally
        {
            pendingWrite.TrySetResult(OwnedToken);
            await copy;
        }
    }

    [Fact]
    public async Task ClearClipboardForShutdownAsync_AfterShutdownBegins_NoNewCopyStarts()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();

        await _vm.ClearClipboardForShutdownAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        await _vm.ConnectCommand.ExecuteAsync(null);

        await _clipboard.DidNotReceive().SetTextAsync(Arg.Any<string>());
        Assert.Equal(0, _scheduler.ScheduleCount);
    }

    [Fact]
    public async Task ClearClipboardForShutdownAsync_PendingCopyFails_CompletesWithoutClearing()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        var writeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingWrite = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        _clipboard.SetTextAsync("secret").Returns(_ =>
        {
            writeStarted.TrySetResult(true);
            return pendingWrite.Task;
        });

        Task copy = _vm.CopyCommand.ExecuteAsync(null);
        await writeStarted.Task;
        Task shutdown = _vm.ClearClipboardForShutdownAsync();
        pendingWrite.SetException(ClipboardBusy());
        await Task.WhenAll(copy, shutdown);

        await _clipboard.DidNotReceive().ClearIfOwnershipMatchesAsync(Arg.Any<long>());
        Assert.Equal("Password retrieved.", _vm.StatusMessage); // shutdown suppresses late failure status too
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
    public async Task Rotate_WhenConfirmed_ShowsProgressBeforeNetworkIo()
    {
        GivenQueryReturns(Info());
        await QueryAsync();
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rotationStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingRotation = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? statusDuringIo = null;
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(confirmation.Task);
        _laps.RotatePasswordAsync(Arg.Any<LapsPasswordInfo>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            statusDuringIo = _vm.StatusMessage;
            rotationStarted.TrySetResult(true);
            return pendingRotation.Task;
        });

        Task rotation = _vm.RotateCommand.ExecuteAsync(null);
        Assert.Equal("Password retrieved.", _vm.StatusMessage);
        confirmation.SetResult(true);
        await WaitForCompletionAsync(rotationStarted.Task);
        try
        {
            Assert.Equal("Expiring password…", statusDuringIo);
            Assert.Equal("Expiring password…", _vm.StatusMessage);
            Assert.True(_vm.IsBusy);
            Assert.False(rotation.IsCompleted);
        }
        finally
        {
            pendingRotation.TrySetResult(Result.Success());
            await rotation;
        }
    }

    [Fact]
    public async Task Rotate_WhenAnotherQueryIsRequestedDuringConfirmation_UsesOriginalTargetAndKeepsLatestResult()
    {
        LapsPasswordInfo original = Info(pw: "first", name: "PC001", expires: DateTimeOffset.UtcNow.AddDays(2));
        LapsPasswordInfo latest = Info(
            pw: "second", name: "PC002", dn: "CN=PC002,OU=Workstations,DC=corp,DC=local",
            expires: DateTimeOffset.UtcNow.AddDays(10));
        GivenQueryReturns(original);
        await QueryAsync();
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(confirmation.Task);
        _laps.RotatePasswordAsync(Arg.Any<LapsPasswordInfo>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result.Success()));
        _laps.GetPasswordAsync("PC002", Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result<LapsPasswordInfo>.Success(latest)));
        _vm.ComputerNameInput = "PC002";

        Task rotate = _vm.RotateCommand.ExecuteAsync(null);
        Task query = _vm.QueryCommand.ExecuteAsync(null);
        try
        {
            // The confirmation is pending; the requested query must not replace the rotate target.
            Assert.False(query.IsCompleted);
        }
        finally
        {
            confirmation.SetResult(true);
            await Task.WhenAll(rotate, query);
        }

        await _laps.Received(1).RotatePasswordAsync(original, Arg.Any<CancellationToken>());
        Assert.Equal("second", _vm.PasswordDisplay);
        Assert.Equal(ExpirationState.Ok, _vm.ExpirationState);
        Assert.Equal("Password retrieved.", _vm.StatusMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Rotate_WhenConfirmed_Succeeds_InvalidatesCredentialAndClipboardAndDelegates()
    {
        LapsPasswordInfo info = Info(source: LapsSource.LegacyLapsCleartext);
        GivenQueryReturns(info);
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(Task.FromResult(true));
        CancellationToken rotateToken = default;
        _laps.RotatePasswordAsync(Arg.Any<LapsPasswordInfo>(), Arg.Any<CancellationToken>())
             .Returns(call =>
             {
                 rotateToken = call.ArgAt<CancellationToken>(1);
                 return Task.FromResult(Result.Success());
             });

        await _vm.RotateCommand.ExecuteAsync(null);

        await _laps.Received(1).RotatePasswordAsync(info, Arg.Any<CancellationToken>());
        // The rotate confirmation must be flagged destructive so the dialog defaults to Cancel.
        await _dialogs.Received(1).ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), destructive: true);
        Assert.True(rotateToken.CanBeCanceled);
        Assert.Equal(
            "Password expired. The computer will set a new one on its next Group Policy refresh — "
                + "typically within about two hours. Query again to check for the new password; running "
                + "gpupdate on the client forces an earlier rotation.",
            _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);

        // Rotation invalidates the credential that was displayed and any clipboard copy of it.
        await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(OwnedToken);
        Assert.Equal(1, _scheduler.DisposeCount);
        Assert.False(_vm.IsResultVisible);
        Assert.False(_vm.IsPasswordRevealed);
        Assert.Equal(Masked, _vm.PasswordDisplay);
        Assert.Equal("Password hidden", _vm.PasswordAutomationName);
        Assert.False(_vm.CopyCommand.CanExecute(null));
        Assert.False(_vm.RotateCommand.CanExecute(null));
        Assert.False(_vm.ConnectCommand.CanExecute(null));

        await _vm.CopyCommand.ExecuteAsync(null);
        await _vm.ConnectCommand.ExecuteAsync(null);
        await _clipboard.Received(1).SetTextAsync("P@ss");
        await _rdp.DidNotReceive().PreflightAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        // The stale expiration lives only on the hidden card; a new query shows the real state.
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Rotate_Success_WhenClipboardClearFails_WarnsAndSchedulesBoundedRetry()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(Task.FromResult(true));
        _laps.RotatePasswordAsync(Arg.Any<LapsPasswordInfo>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result.Success()));
        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken)
            .Returns(Task.FromException<bool>(ClipboardBusy()));

        await _vm.RotateCommand.ExecuteAsync(null);

        Assert.False(_vm.IsResultVisible);
        Assert.Equal(Masked, _vm.PasswordDisplay);
        Assert.Contains("Query again", _vm.StatusMessage);
        Assert.Contains(StatusMessages.ClipboardClearFailed, _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.Equal(2, _scheduler.ScheduleCount);
        Assert.Equal(TimeSpan.FromSeconds(1), _scheduler.LastDelay);

        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken).Returns(Task.FromResult(true));
        await _scheduler.FireAsync();

        await _clipboard.Received(2).ClearIfOwnershipMatchesAsync(OwnedToken);
        Assert.Equal(2, _scheduler.ScheduleCount);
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
    public async Task Rotate_OutcomeUnknown_MasksCredentialAndClearsOwnedClipboardWithWarning()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _dialogs.ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>())
            .Returns(Task.FromResult(true));
        _laps.RotatePasswordAsync(Arg.Any<LapsPasswordInfo>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result.Failure(LapsErrorCode.RotationOutcomeUnknown)));

        await _vm.RotateCommand.ExecuteAsync(null);

        await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(OwnedToken);
        Assert.False(_vm.IsResultVisible);
        Assert.False(_vm.IsPasswordRevealed);
        Assert.Equal(Masked, _vm.PasswordDisplay);
        Assert.Equal("Password hidden", _vm.PasswordAutomationName);
        Assert.Contains("could not be confirmed", _vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("query again", _vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.False(_vm.CopyCommand.CanExecute(null));
        Assert.False(_vm.RotateCommand.CanExecute(null));
        Assert.False(_vm.ConnectCommand.CanExecute(null));
    }

    [Fact]
    public async Task Rotate_WithNoCurrentResult_DoesNothing()
    {
        await _vm.RotateCommand.ExecuteAsync(null);

        await _dialogs.DidNotReceive().ConfirmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>());
    }

    // ---- Remote Desktop connect ----

    private void GivenPreflightReturns(Result<RdpPreflight> result)
        => _rdp.PreflightAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(result));

    private void GivenLaunchReturns(Result result)
        => _rdp.LaunchAsync(Arg.Any<RdpPreflight>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(result));

    [Fact]
    public async Task Connect_PreflightsBeforeCopyingAndLaunchesAfterCopying()
    {
        GivenQueryReturns(Info(pw: "secret", account: "Administrator", name: "PC001"));
        await QueryAsync();
        var preflight = new RdpPreflight("PC001", "Administrator");
        var operations = new List<string>();
        var tokens = new List<CancellationToken>();
        _rdp.PreflightAsync("PC001", "Administrator", Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                operations.Add("preflight");
                tokens.Add(call.ArgAt<CancellationToken>(2));
                return Task.FromResult(Result<RdpPreflight>.Success(preflight));
            });
        _clipboard.SetTextAsync("secret").Returns(_ =>
        {
            operations.Add("copy");
            return Task.FromResult(OwnedToken);
        });
        _rdp.LaunchAsync(preflight, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                operations.Add("launch");
                tokens.Add(call.ArgAt<CancellationToken>(1));
                return Task.FromResult(Result.Success());
            });

        await _vm.ConnectCommand.ExecuteAsync(null);

        Assert.Equal(new[] { "preflight", "copy", "launch" }, operations);
        Assert.Equal(2, tokens.Count);
        Assert.All(tokens, token => Assert.True(token.CanBeCanceled));
        Assert.Equal(tokens[0], tokens[1]);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
        Assert.Contains("PC001", _vm.StatusMessage);
        Assert.Contains("Ctrl+V", _vm.StatusMessage);
        Assert.Contains("Windows Security prompt", _vm.StatusMessage);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Connect_WaitsForSuccessfulPreflightBeforeCopying()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        var pendingPreflight = new TaskCompletionSource<Result<RdpPreflight>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _rdp.PreflightAsync("PC001", "Administrator", Arg.Any<CancellationToken>())
            .Returns(pendingPreflight.Task);

        Task connect = _vm.ConnectCommand.ExecuteAsync(null);
        try
        {
            Assert.False(connect.IsCompleted);
            await _clipboard.DidNotReceive().SetTextAsync(Arg.Any<string>());
        }
        finally
        {
            pendingPreflight.TrySetResult(Result<RdpPreflight>.Success(
                new RdpPreflight("PC001", "Administrator")));
            await connect;
        }
    }

    [Fact]
    public async Task Connect_WaitsForSuccessfulCopyBeforeLaunching()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        var pendingCopy = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        _clipboard.SetTextAsync("secret").Returns(pendingCopy.Task);

        Task connect = _vm.ConnectCommand.ExecuteAsync(null);
        try
        {
            Assert.False(connect.IsCompleted);
            await _rdp.DidNotReceive().LaunchAsync(Arg.Any<RdpPreflight>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            pendingCopy.TrySetResult(OwnedToken);
            await connect;
        }
    }

    [Fact]
    public async Task Connect_PreflightFailure_WritesNothingToClipboardAndKeepsPasswordVisible()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        GivenPreflightReturns(Result<RdpPreflight>.Failure(LapsErrorCode.RdpHostUnreachable));

        await _vm.ConnectCommand.ExecuteAsync(null);

        await _clipboard.DidNotReceive().SetTextAsync(Arg.Any<string>());
        await _rdp.DidNotReceive().LaunchAsync(Arg.Any<RdpPreflight>(), Arg.Any<CancellationToken>());
        Assert.Equal(StatusMessages.Get(LapsErrorCode.RdpHostUnreachable), _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.True(_vm.IsResultVisible);
        Assert.True(_vm.IsPasswordRevealed);
        Assert.Equal("secret", _vm.PasswordDisplay);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Connect_WhenClipboardBusy_DoesNotLaunchRemoteDesktop()
    {
        GivenQueryReturns(Info(pw: "secret", account: "Administrator", name: "PC001"));
        await QueryAsync();
        _clipboard.SetTextAsync("secret").Returns(Task.FromException<long>(ClipboardBusy()));

        await _vm.ConnectCommand.ExecuteAsync(null);

        await _rdp.DidNotReceive().LaunchAsync(Arg.Any<RdpPreflight>(), Arg.Any<CancellationToken>());
        Assert.Equal(
            "Couldn't start Remote Desktop: another program is using the clipboard. "
                + "Close it and click Remote Desktop to try again.",
            _vm.StatusMessage);
        Assert.DoesNotContain("Copy", _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.Equal(0, _scheduler.ScheduleCount);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Connect_Success_ShowsAccountInPasteInstructions()
    {
        GivenQueryReturns(Info(pw: "secret", account: "superman", name: "PC001"));
        await QueryAsync();

        await _vm.ConnectCommand.ExecuteAsync(null);

        await _clipboard.Received(1).SetTextAsync("secret");
        await _rdp.Received(1).LaunchAsync(
            new RdpPreflight("PC001", "superman"), Arg.Any<CancellationToken>());
        Assert.Equal(1, _scheduler.ScheduleCount);
        Assert.Equal(TimeSpan.FromSeconds(30), _scheduler.LastDelay);
        Assert.Contains("Ctrl+V", _vm.StatusMessage);
        Assert.Contains("PC001\\superman", _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
    }

    [Fact]
    public async Task Connect_Success_BracketsIpv6HostInAccountInstructions()
    {
        const string host = "2001:db8::1";
        GivenQueryReturns(Info(pw: "secret", account: "Administrator", name: host));
        await QueryAsync(host);

        await _vm.ConnectCommand.ExecuteAsync(null);

        Assert.Contains($"[{host}]\\Administrator", _vm.StatusMessage, StringComparison.Ordinal);
        Assert.DoesNotContain($"{host}\\Administrator", _vm.StatusMessage, StringComparison.Ordinal);
        Assert.Equal(StatusSeverity.Success, _vm.StatusSeverity);
    }

    [Fact]
    public async Task Connect_WhenClipboardBusy_PreservesEarlierAutoClear()
    {
        GivenQueryReturns(Info(pw: "secret", account: "superman", name: "PC001"));
        await QueryAsync();
        await _vm.CopyCommand.ExecuteAsync(null);
        _clipboard.SetTextAsync(Arg.Any<string>()).Returns(Task.FromException<long>(ClipboardBusy()));

        await _vm.ConnectCommand.ExecuteAsync(null);

        await _rdp.DidNotReceive().LaunchAsync(Arg.Any<RdpPreflight>(), Arg.Any<CancellationToken>());
        Assert.Equal(
            "Couldn't start Remote Desktop: another program is using the clipboard. "
                + "Close it and click Remote Desktop to try again.",
            _vm.StatusMessage);
        Assert.DoesNotContain("Copy", _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.Equal(1, _scheduler.ScheduleCount);
        Assert.Equal(0, _scheduler.DisposeCount);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Connect_LaunchFailure_ClearsExactOwnedClipboardAndKeepsPasswordVisible()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        GivenLaunchReturns(Result.Failure(LapsErrorCode.RdpClientUnavailable));

        await _vm.ConnectCommand.ExecuteAsync(null);

        await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(OwnedToken);
        await _clipboard.DidNotReceive().ClearIfOwnershipMatchesAsync(NewerToken);
        Assert.Equal(1, _scheduler.DisposeCount);
        Assert.Equal(StatusMessages.Get(LapsErrorCode.RdpClientUnavailable), _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.True(_vm.IsPasswordRevealed);
        Assert.Equal("secret", _vm.PasswordDisplay);
        Assert.False(_vm.IsBusy);
    }

    [Fact]
    public async Task Connect_LaunchException_ClearsExactOwnedClipboardAndShowsControlledError()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        _rdp.LaunchAsync(Arg.Any<RdpPreflight>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Result>(new InvalidOperationException("launch failed")));

        await _vm.ConnectCommand.ExecuteAsync(null);

        await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(OwnedToken);
        await _clipboard.DidNotReceive().ClearIfOwnershipMatchesAsync(NewerToken);
        Assert.Equal(1, _scheduler.DisposeCount);
        Assert.Equal(StatusMessages.Get(LapsErrorCode.Unknown), _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.False(_vm.IsBusy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Connect_LaunchFailure_WhenClipboardCleanupFails_AppendsWarningAndSchedulesRetry(
        bool launchThrows)
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        _rdp.LaunchAsync(Arg.Any<RdpPreflight>(), Arg.Any<CancellationToken>())
            .Returns(launchThrows
                ? Task.FromException<Result>(new InvalidOperationException("launch failed"))
                : Task.FromResult(Result.Failure(LapsErrorCode.RdpClientUnavailable)));
        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken)
            .Returns(Task.FromException<bool>(ClipboardBusy()));

        await _vm.ConnectCommand.ExecuteAsync(null);

        string launchError = launchThrows
            ? StatusMessages.Get(LapsErrorCode.Unknown)
            : StatusMessages.Get(LapsErrorCode.RdpClientUnavailable);
        Assert.Equal(launchError + " " + StatusMessages.ClipboardClearFailed, _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
        Assert.Equal(2, _scheduler.ScheduleCount);
        Assert.Equal(TimeSpan.FromSeconds(1), _scheduler.LastDelay);
        Assert.Equal(1, _scheduler.DisposeCount);
        Assert.False(_vm.IsBusy);

        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken).Returns(Task.FromResult(true));
        await _scheduler.FireAsync();

        await _clipboard.Received(2).ClearIfOwnershipMatchesAsync(OwnedToken);
        Assert.Equal(2, _scheduler.ScheduleCount);
    }

    [Fact]
    public async Task Connect_LaunchFailure_CleanupRetryIsBoundedAndRetainsOwnershipForShutdown()
    {
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        GivenLaunchReturns(Result.Failure(LapsErrorCode.RdpClientUnavailable));
        _clipboard.ClearIfOwnershipMatchesAsync(OwnedToken)
            .Returns(Task.FromException<bool>(ClipboardBusy()));

        await _vm.ConnectCommand.ExecuteAsync(null);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            await _scheduler.FireAsync();
        }

        Assert.Equal(4, _scheduler.ScheduleCount); // initial 30-second clear + three retries
        Assert.Equal(new[] { 30, 1, 2, 4 }, _scheduler.Delays.Select(delay => (int)delay.TotalSeconds));
        await _clipboard.Received(4).ClearIfOwnershipMatchesAsync(OwnedToken);

        await _vm.ClearClipboardForShutdownAsync();

        // Failed cleanup never dropped ownership: shutdown still makes its final bounded attempt.
        await _clipboard.Received(5).ClearIfOwnershipMatchesAsync(OwnedToken);
    }

    [Fact]
    public async Task Connect_UsernameHintFailure_MapsStatusAndClearsClipboard()
    {
        GivenQueryReturns(Info());
        await QueryAsync();
        GivenLaunchReturns(Result.Failure(LapsErrorCode.RdpUsernameHintFailed));

        await _vm.ConnectCommand.ExecuteAsync(null);

        await _clipboard.Received(1).ClearIfOwnershipMatchesAsync(OwnedToken);
        Assert.Equal(StatusMessages.Get(LapsErrorCode.RdpUsernameHintFailed), _vm.StatusMessage);
        Assert.Equal(StatusSeverity.Error, _vm.StatusSeverity);
    }

    [Fact]
    public async Task Connect_WithNoCurrentResult_DoesNothing()
    {
        await _vm.ConnectCommand.ExecuteAsync(null);

        await _rdp.DidNotReceive()
            .PreflightAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _rdp.DidNotReceive().LaunchAsync(Arg.Any<RdpPreflight>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Connect_UsesTheCredentialOfTheMostRecentQuery()
    {
        GivenQueryReturns(Info(pw: "first", name: "PC001"));
        await QueryAsync("PC001");
        _laps.GetPasswordAsync("PC002", Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(Result<LapsPasswordInfo>.Success(Info(pw: "second", name: "PC002"))));
        await QueryAsync("PC002");

        await _vm.ConnectCommand.ExecuteAsync(null);

        await _rdp.Received(1).PreflightAsync("PC002", "Administrator", Arg.Any<CancellationToken>());
        await _rdp.Received(1).LaunchAsync(
            new RdpPreflight("PC002", "Administrator"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Connect_WorksWhileThePasswordIsHidden()
    {
        // The in-memory credential, not the display state, drives the connect.
        GivenQueryReturns(Info(pw: "secret"));
        await QueryAsync();
        _vm.ToggleRevealCommand.Execute(null);

        await _vm.ConnectCommand.ExecuteAsync(null);

        await _rdp.Received(1).PreflightAsync("PC001", "Administrator", Arg.Any<CancellationToken>());
        await _rdp.Received(1).LaunchAsync(
            new RdpPreflight("PC001", "Administrator"), Arg.Any<CancellationToken>());
        Assert.False(_vm.IsPasswordRevealed);
        Assert.Equal(Masked, _vm.PasswordDisplay);
    }

    private sealed class ManualSynchronizationContext : SynchronizationContext
    {
        private readonly List<(SendOrPostCallback Callback, object? State)> _callbacks = new();

        public int PendingCount
        {
            get
            {
                lock (_callbacks)
                {
                    return _callbacks.Count;
                }
            }
        }

        public override void Post(SendOrPostCallback callback, object? state)
        {
            lock (_callbacks)
            {
                _callbacks.Add((callback, state));
            }
        }

        public Task RunAsync(Action action)
        {
            SynchronizationContext? previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(this);
                action();
                return Task.CompletedTask;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        public void PumpAll()
        {
            while (true)
            {
                (SendOrPostCallback Callback, object? State) work;
                lock (_callbacks)
                {
                    if (_callbacks.Count == 0)
                    {
                        return;
                    }

                    work = _callbacks[0];
                    _callbacks.RemoveAt(0);
                }

                RunAsync(() => work.Callback(work.State));
            }
        }
    }

    private sealed class RecordingSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _callbacks = new();
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Thread _thread;
        private int _postCount;

        public int ThreadId { get; private set; }
        public int PostCount => Volatile.Read(ref _postCount);

        public RecordingSynchronizationContext()
        {
            _thread = new Thread(Run) { IsBackground = true };
            _thread.Start();
            if (!_ready.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Synchronization context thread did not start.");
            }
        }

        public override void Post(SendOrPostCallback callback, object? state)
        {
            Interlocked.Increment(ref _postCount);
            _callbacks.Add((callback, state));
        }

        public Task RunAsync(Action action)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _callbacks.Add((_ =>
            {
                try
                {
                    action();
                    completion.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            }, null));
            return completion.Task;
        }

        private void Run()
        {
            SynchronizationContext.SetSynchronizationContext(this);
            ThreadId = Environment.CurrentManagedThreadId;
            _ready.Set();
            try
            {
                foreach (var work in _callbacks.GetConsumingEnumerable())
                {
                    try
                    {
                        work.Callback(work.State);
                    }
                    catch (Exception)
                    {
                        // Posted UI callbacks have no awaiting caller. Test assertions run outside
                        // this loop; RunAsync reports its own action exceptions through its Task.
                    }
                }
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        }

        public void Dispose()
        {
            _callbacks.CompleteAdding();
            _thread.Join();
            _callbacks.Dispose();
            _ready.Dispose();
        }
    }

    private sealed class RecordingClipboardService : IClipboardService
    {
        private readonly List<string> _operations = new();

        public TaskCompletionSource<bool> QuiesceStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> QuiesceGate { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Exception? QuiesceException { get; set; }

        public int QuiesceCalls { get; private set; }

        public TimeSpan LastQuiesceTimeout { get; private set; }

        public IReadOnlyList<string> Operations
        {
            get
            {
                lock (_operations)
                {
                    return _operations.ToArray();
                }
            }
        }

        public Task<long> SetTextAsync(string text)
        {
            lock (_operations)
            {
                _operations.Add("set");
            }

            return Task.FromResult(OwnedToken);
        }

        public Task<bool> ClearIfOwnershipMatchesAsync(long token)
        {
            lock (_operations)
            {
                _operations.Add("clear");
            }

            return Task.FromResult(true);
        }

        public Task QuiesceAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            QuiesceCalls++;
            LastQuiesceTimeout = timeout;
            lock (_operations)
            {
                _operations.Add("quiesce");
            }

            QuiesceStarted.TrySetResult(true);
            return QuiesceException is null ? QuiesceGate.Task : Task.FromException(QuiesceException);
        }
    }

    private sealed class FakeDelayScheduler : IDelayScheduler
    {
        private readonly List<Func<Task>> _actions = new();

        public int ScheduleCount { get; private set; }
        public int DisposeCount { get; private set; }
        public TimeSpan LastDelay { get; private set; }
        public List<TimeSpan> Delays { get; } = new();
        public Exception? ScheduleException { get; set; }

        public IDisposable Schedule(TimeSpan delay, Func<Task> action)
        {
            ScheduleCount++;
            LastDelay = delay;
            Delays.Add(delay);
            if (ScheduleException != null)
            {
                throw ScheduleException;
            }

            _actions.Add(action);
            return new Handle(this);
        }

        public Task FireAsync() => FireAsync(ScheduleCount);

        /// <summary>Invokes a callback by its one-based schedule number, even if its handle was
        /// disposed, to model a callback that was already queued when the timer was cancelled.</summary>
        public Task FireAsync(int scheduleNumber) => _actions[scheduleNumber - 1]();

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
