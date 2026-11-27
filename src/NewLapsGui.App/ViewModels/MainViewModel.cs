using NewLapsGui.App.Mvvm;
using NewLapsGui.App.Services;
using NewLapsGui.Core;

namespace NewLapsGui.App.ViewModels;

/// <summary>Tone of the current status-line message, so the View can colour/icon it.</summary>
public enum StatusSeverity
{
    /// <summary>Neutral / informational (gray, no icon).</summary>
    None,

    /// <summary>An action completed (green, check icon).</summary>
    Success,

    /// <summary>An action failed or is blocked (red, error icon).</summary>
    Error,
}

/// <summary>
/// All UI behavior for the single window (design §8.3/§8.4). Depends only on abstractions
/// (<see cref="ILapsService"/> + the three UI services), so it is fully unit-testable. The
/// View binds to these properties/commands and contains no logic of its own.
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    private static readonly TimeSpan ClipboardClearDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ShutdownClipboardQuiesceTimeout = TimeSpan.FromSeconds(2);
    private const int MaxClipboardClearAttempts = 4; // initial clear + three bounded backoff retries
    private const string ClipboardPrivacyFailed =
        "Couldn't copy securely: Windows couldn't exclude the password from clipboard history and cloud sync. Nothing was copied.";
    private const string ClipboardScheduleFailed =
        "Couldn't schedule automatic clipboard clearing — the copied password was cleared immediately.";
    private const string ClipboardScheduleCleanupFailed =
        "Couldn't schedule automatic clipboard clearing, and cleanup couldn't be verified — the password may remain on the clipboard.";
    private const string RdpNotStartedPrefix = "Remote Desktop was not started. ";

    /// <summary>How many names the "did you mean" line lists before appending "…" to invite the
    /// user to narrow. The service fetches one more (see <c>LapsService.MaxSuggestionFetch</c>)
    /// so truncation is detectable.</summary>
    private const int MaxDisplayedSuggestions = 5;

    private readonly ILapsService _laps;
    private readonly IClipboardService _clipboard;
    private readonly IDialogService _dialogs;
    private readonly IDelayScheduler _scheduler;
    private readonly IRdpConnectService _rdp;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly object _clipboardStateLock = new();
    private readonly object _operationStateLock = new();

    // App-lifetime source: shutdown cleanup sets the shutting-down state before cancelling it,
    // so every queued or in-flight service operation observes the same cancellation boundary.
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly SynchronizationContext? _uiContext;
    private TaskCompletionSource<bool>? _clipboardWritesSettled;

    private string _password = string.Empty;
    private LapsPasswordInfo? _current;
    private IDisposable? _clearHandle;
    private long? _ownedClipboardToken;
    private int _clearGeneration;
    private int _pendingClipboardWrites;
    private int _shuttingDown;
    private long _operationVersion;
    private long _failedOperationVersion;
    private long _statusVersion;

    public MainViewModel(
        ILapsService laps,
        IClipboardService clipboard,
        IDialogService dialogs,
        IDelayScheduler scheduler,
        IRdpConnectService rdp)
    {
        _laps = laps;
        _clipboard = clipboard;
        _dialogs = dialogs;
        _scheduler = scheduler;
        _rdp = rdp;
        _uiContext = SynchronizationContext.Current;

        QueryCommand = new AsyncRelayCommand(QueryAsync, () => CanQuery && !IsBusy && !IsShuttingDown, onError: OnCommandFault);
        ToggleRevealCommand = new RelayCommand(ToggleReveal, () => !IsShuttingDown);
        CopyCommand = new AsyncRelayCommand(CopyAsync, () => HasCurrentCredential && !IsBusy && !IsShuttingDown, onError: OnCommandFault);
        RotateCommand = new AsyncRelayCommand(RotateAsync, () => HasCurrentCredential && !IsBusy && !IsShuttingDown, onError: OnCommandFault);
        ConnectCommand = new AsyncRelayCommand(ConnectAsync, () => HasCurrentCredential && !IsBusy && !IsShuttingDown, onError: OnCommandFault);
    }

    // ---- bound state ----

    private string _domainDisplay = string.Empty;
    public string DomainDisplay { get => _domainDisplay; private set => SetProperty(ref _domainDisplay, value); }

    private bool _canQuery;
    public bool CanQuery
    {
        get => _canQuery;
        private set
        {
            if (SetProperty(ref _canQuery, value))
            {
                QueryCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private string _computerNameInput = string.Empty;
    public string ComputerNameInput { get => _computerNameInput; set => SetProperty(ref _computerNameInput, value); }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }

    private bool _isResultVisible;
    public bool IsResultVisible { get => _isResultVisible; private set => SetProperty(ref _isResultVisible, value); }

    private string _statusMessage = string.Empty;
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

    private StatusSeverity _statusSeverity;
    public StatusSeverity StatusSeverity { get => _statusSeverity; private set => SetProperty(ref _statusSeverity, value); }

    /// <summary>
    /// Raised on every status update — even when the new text equals the old — so the View can
    /// re-announce it to screen readers. (PropertyChanged is suppressed for equal values, which
    /// would otherwise leave a repeated identical result silent for assistive tech.)
    /// </summary>
    public event EventHandler? StatusChanged;

    /// <summary>Sets the status text and its tone together (keeps the two always in sync).</summary>
    private void SetStatus(string message, StatusSeverity severity = StatusSeverity.None)
    {
        if (_uiContext is null || ReferenceEquals(_uiContext, SynchronizationContext.Current))
        {
            ApplyStatus(message, severity);
            return;
        }

        // StatusChanged drives WPF UI Automation, so both the bound properties and the event must
        // be raised on the captured UI context rather than on a service continuation thread.
        _uiContext.Post(_ => ApplyStatus(message, severity), null);
    }

    internal void SetStatusIfCurrent(
        long expectedOperationVersion,
        long expectedStatusVersion,
        string message,
        StatusSeverity severity = StatusSeverity.None)
    {
        void ApplyIfCurrent()
        {
            lock (_operationStateLock)
            {
                if (!IsShuttingDown
                    && Volatile.Read(ref _operationVersion) == expectedOperationVersion
                    && Volatile.Read(ref _statusVersion) == expectedStatusVersion)
                {
                    ApplyStatus(message, severity);
                }
            }
        }

        if (_uiContext is null || ReferenceEquals(_uiContext, SynchronizationContext.Current))
        {
            ApplyIfCurrent();
            return;
        }

        // Revalidate on the captured context, immediately before applying. A newer operation can
        // preempt this delayed update after the caller's earlier check but before this callback runs.
        _uiContext.Post(_ => ApplyIfCurrent(), null);
    }

    private void ApplyStatus(string message, StatusSeverity severity)
    {
        Interlocked.Increment(ref _statusVersion);
        StatusSeverity = severity;
        StatusMessage = message;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool IsShuttingDown => Volatile.Read(ref _shuttingDown) != 0;

    private bool HasCurrentCredential => _current is not null && _password.Length > 0;

    private string _accountName = string.Empty;
    public string AccountName { get => _accountName; private set => SetProperty(ref _accountName, value); }

    private string _expiresDisplay = string.Empty;
    public string ExpiresDisplay { get => _expiresDisplay; private set => SetProperty(ref _expiresDisplay, value); }

    /// <summary>
    /// Attention state of <see cref="ExpiresDisplay"/> (Never/Ok/Soon/Expired) so the View can
    /// colour the Expires value — mirroring how <see cref="StatusSeverity"/> drives the status
    /// line's colour. The text always carries the meaning; the colour only reinforces it.
    /// </summary>
    private ExpirationState _expirationState;
    public ExpirationState ExpirationState { get => _expirationState; private set => SetProperty(ref _expirationState, value); }

    private string _sourceDisplay = string.Empty;
    public string SourceDisplay { get => _sourceDisplay; private set => SetProperty(ref _sourceDisplay, value); }

    private string _computerDnDisplay = string.Empty;
    public string ComputerDnDisplay { get => _computerDnDisplay; private set => SetProperty(ref _computerDnDisplay, value); }

    private string _osDisplay = string.Empty;
    public string OsDisplay { get => _osDisplay; private set => SetProperty(ref _osDisplay, value); }

    private string _lastLogonDisplay = string.Empty;
    public string LastLogonDisplay { get => _lastLogonDisplay; private set => SetProperty(ref _lastLogonDisplay, value); }

    private string _accountStateDisplay = string.Empty;
    public string AccountStateDisplay { get => _accountStateDisplay; private set => SetProperty(ref _accountStateDisplay, value); }

    /// <summary>
    /// True when the queried computer's AD account is disabled. The row's red colour reinforces the
    /// explicit "Disabled" text; <see cref="IsAccountStateVisible"/> controls whether it appears.
    /// </summary>
    private bool _isAccountDisabled;
    public bool IsAccountDisabled { get => _isAccountDisabled; private set => SetProperty(ref _isAccountDisabled, value); }

    /// <summary>
    /// True for a disabled or unknown account state. A known active account hides the row so a
    /// healthy machine does not carry an "Active" row of noise.
    /// </summary>
    private bool _isAccountStateVisible;
    public bool IsAccountStateVisible { get => _isAccountStateVisible; private set => SetProperty(ref _isAccountStateVisible, value); }

    private bool _isPasswordRevealed;
    public bool IsPasswordRevealed
    {
        get => _isPasswordRevealed;
        private set
        {
            if (SetProperty(ref _isPasswordRevealed, value))
            {
                OnPropertyChanged(nameof(PasswordDisplay));
                OnPropertyChanged(nameof(PasswordAutomationName));
                OnPropertyChanged(nameof(RevealToggleLabel));
            }
        }
    }

    /// <summary>Cleartext when revealed; eight mask glyphs otherwise (never the real length).</summary>
    public string PasswordDisplay => IsPasswordRevealed ? _password : new string('●', 8);

    /// <summary>
    /// Screen-reader name for the password field. When revealed it returns the cleartext so an
    /// assistive-tech user can hear the value they chose to show — note this also publishes it to
    /// the UI Automation tree, the same way a plain TextBlock already exposes its Text. While
    /// masked it returns a short phrase so the eight mask glyphs are not spelled out one by one.
    /// </summary>
    public string PasswordAutomationName => IsPasswordRevealed ? _password : "Password hidden";

    /// <summary>Label carries an access key (Alt+S / Alt+H); the View strips the underscore.</summary>
    public string RevealToggleLabel => IsPasswordRevealed ? "_Hide" : "_Show";

    // ---- commands ----

    public IAsyncRelayCommand QueryCommand { get; }
    public IRelayCommand ToggleRevealCommand { get; }
    public IAsyncRelayCommand CopyCommand { get; }
    public IAsyncRelayCommand RotateCommand { get; }
    public IAsyncRelayCommand ConnectCommand { get; }

    /// <summary>
    /// Serializes every user operation, including confirmation and clipboard awaits. Direct
    /// <see cref="IAsyncRelayCommand.ExecuteAsync"/> calls bypass <see cref="ICommand.CanExecute"/>,
    /// so the gate lives here rather than relying only on disabled buttons.
    /// </summary>
    private async Task RunOperationAsync(Func<CancellationToken, Task> operation)
    {
        CancellationToken token = _shutdownCts.Token;
        if (IsShuttingDown)
        {
            return;
        }

        bool gateAcquired = false;
        try
        {
            await _operationGate.WaitAsync(token);
            gateAcquired = true;
            if (IsShuttingDown)
            {
                return;
            }

            long version;
            lock (_operationStateLock)
            {
                version = Interlocked.Increment(ref _operationVersion);
            }

            try
            {
                SetOperationBusy(true);
                await operation(token);
            }
            catch (Exception)
            {
                // AsyncRelayCommand reports this after the gate is released. Record which
                // operation failed so its late handler cannot paint over a newer operation.
                Interlocked.Exchange(ref _failedOperationVersion, version);
                throw;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Shutdown cancellation is expected, not a user-facing command fault.
        }
        finally
        {
            if (gateAcquired)
            {
                try
                {
                    SetOperationBusy(false);
                }
                finally
                {
                    _operationGate.Release();
                }
            }
        }
    }

    /// <summary>Notifies all gated commands, not just the command that changed the busy state.</summary>
    private void SetOperationBusy(bool busy)
    {
        IsBusy = busy;
        QueryCommand.NotifyCanExecuteChanged();
        CopyCommand.NotifyCanExecuteChanged();
        RotateCommand.NotifyCanExecuteChanged();
        ConnectCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Detects the current domain away from the UI thread and sets the domain label /
    /// <see cref="CanQuery"/>. The window can be shown while detection is in progress.
    /// </summary>
    public async Task InitializeAsync()
    {
        await RunOperationAsync(async token =>
        {
            CanQuery = false;
            DomainDisplay = "DETECTING DOMAIN";
            SetStatus("Detecting domain…");
            try
            {
                Result<DomainInfo> domain = await Task.Run(_laps.GetCurrentDomain, token);
                token.ThrowIfCancellationRequested();
                if (domain.IsSuccess)
                {
                    // Eyebrow style: an upper-case label + value on one quiet line.
                    DomainDisplay = $"DOMAIN  {domain.Value!.DnsName.ToUpperInvariant()}";
                    CanQuery = true;
                    SetStatus("Ready.");
                }
                else
                {
                    // Short upper-case state for the eyebrow; the full explanation goes on the status line.
                    DomainDisplay = domain.ErrorCode == LapsErrorCode.NotDomainJoined
                        ? "NOT DOMAIN-JOINED"
                        : "DOMAIN UNAVAILABLE";
                    SetStatus(StatusMessages.Get(domain.ErrorCode), StatusSeverity.Error);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Domain detection is synchronous in Core, so unexpected failures must be contained
                // here rather than escaping the fire-and-forget startup path.
                if (IsShuttingDown)
                {
                    return;
                }

                DomainDisplay = "DOMAIN UNAVAILABLE";
                CanQuery = false;
                SetStatus(StatusMessages.Get(LapsErrorCode.Unknown), StatusSeverity.Error);
            }
        });
    }

    private async Task QueryAsync()
    {
        string host = (ComputerNameInput ?? string.Empty).Trim();
        await RunOperationAsync(token => RunQueryAsync(host, token));
    }

    private async Task RunQueryAsync(string host, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (host.Length == 0)
        {
            SetStatus("Enter a computer name to query.");
            return;
        }

        // Mask the previously displayed password before starting (proposal §6.7 — no idle timer).
        MaskCurrentResult();

        SetStatus("Querying…");
        Result<LapsPasswordInfo> result = await _laps.GetPasswordAsync(host, token);
        token.ThrowIfCancellationRequested();
        if (result.IsSuccess)
        {
            LapsPasswordInfo info = result.Value!;
            _current = info;
            _password = info.Password;
            AccountName = info.AccountName;
            (string expiresDisplay, ExpirationState expirationState) =
                ExpirationFormatter.Format(info.ExpirationTime, DateTimeOffset.Now, info.IsExpirationKnown);
            ExpiresDisplay = expiresDisplay;
            ExpirationState = expirationState;
            SourceDisplay = DescribeSource(info.Source);
            ComputerDnDisplay = FormatDn(info.ComputerDistinguishedName);
            ComputerContext context = info.Context ?? new ComputerContext(
                null, null, null, false, IsLastLogonKnown: false, IsAccountStateKnown: false);
            OsDisplay = FormatOs(context);
            LastLogonDisplay = LastLogonFormatter.Format(
                context.LastLogonTime, DateTimeOffset.Now, context.IsLastLogonKnown);
            IsAccountDisabled = context.IsAccountDisabled;
            AccountStateDisplay = !context.IsAccountStateKnown
                ? "Unknown"
                : context.IsAccountDisabled ? "Disabled" : "Active";
            IsAccountStateVisible = !context.IsAccountStateKnown || context.IsAccountDisabled;
            IsPasswordRevealed = true; // shown in cleartext immediately on success
            IsResultVisible = true;
            OnPropertyChanged(nameof(PasswordDisplay));
            OnPropertyChanged(nameof(PasswordAutomationName));
            SetStatus("Password retrieved.", StatusSeverity.Success);
        }
        else
        {
            // On ComputerNotFound, do a best-effort "did you mean" lookup before showing the
            // status (still within IsBusy, so the progress bar keeps the wait honest) and set
            // the final message once — no flicker from showing the bare error then replacing.
            string message = result.ErrorCode == LapsErrorCode.ComputerNotFound
                ? await ComposeComputerNotFoundStatusAsync(host, token)
                : StatusMessages.Get(result.ErrorCode);
            token.ThrowIfCancellationRequested();
            SetStatus(message, StatusSeverity.Error);
        }
    }

    /// <summary>
    /// Composes the "did you mean" line for a failed exact-name lookup. Asks the service for
    /// similar names (prefix-only, bounded); any failure or empty result degrades to the plain
    /// "no computer found" message — the suggestion lookup must never mask the original error.
    /// </summary>
    private async Task<string> ComposeComputerNotFoundStatusAsync(string host, CancellationToken token)
    {
        try
        {
            Result<IReadOnlyList<string>> suggestions = await _laps.SuggestComputerNamesAsync(host, token);
            IReadOnlyList<string>? names = suggestions.IsSuccess ? suggestions.Value : null;
            if (names is null || names.Count == 0)
            {
                return StatusMessages.Get(LapsErrorCode.ComputerNotFound);
            }

            bool truncated = names.Count > MaxDisplayedSuggestions;
            var shown = names.Take(MaxDisplayedSuggestions).ToList();
            string joined = truncated
                ? string.Join(", ", shown) + " …"
                : shown.Count switch
                {
                    1 => shown[0],
                    2 => shown[0] + " or " + shown[1],
                    _ => string.Join(", ", shown.Take(shown.Count - 1)) + ", or " + shown[shown.Count - 1],
                };

            return StatusMessages.Get(LapsErrorCode.ComputerNotFound) + " Did you mean: " + joined + "?";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Suggestions are best-effort and must never replace the original lookup failure.
            return StatusMessages.Get(LapsErrorCode.ComputerNotFound);
        }
    }

    private void ToggleReveal()
    {
        if (!IsShuttingDown)
        {
            IsPasswordRevealed = !IsPasswordRevealed;
        }
    }

    private async Task CopyAsync()
    {
        await RunOperationAsync(async token =>
        {
            string password = _password;
            if (password.Length == 0)
            {
                return;
            }

            // The native clipboard API is intentionally tokenless and already bounded.
            ClipboardCopyResult result = await TryCopyPasswordToClipboardAsync(password);
            if (IsShuttingDown || token.IsCancellationRequested)
            {
                return;
            }

            if (result == ClipboardCopyResult.Success)
            {
                SetStatus("Password copied; clipboard clears in 30 seconds.", StatusSeverity.Success);
            }
            else
            {
                SetClipboardCopyFailureStatus(result);
            }
        });
    }

    private static string WithClipboardClearWarning(string message, bool clipboardCleared)
        => clipboardCleared ? message : message + " " + StatusMessages.ClipboardClearFailed;

    /// <summary>
    /// Every outcome here means the copy (and, for Remote Desktop, the launch) did not happen, so it
    /// is always an error even when the privacy cleanup itself succeeded.
    /// </summary>
    private void SetClipboardCopyFailureStatus(ClipboardCopyResult result, bool forRemoteDesktop = false)
    {
        if (result is ClipboardCopyResult.Unavailable or ClipboardCopyResult.ShuttingDown)
        {
            SetStatus(
                forRemoteDesktop ? StatusMessages.RdpClipboardBusy : StatusMessages.ClipboardBusy,
                StatusSeverity.Error);
            return;
        }

        string message = result switch
        {
            ClipboardCopyResult.SecurityFailed => ClipboardPrivacyFailed,
            ClipboardCopyResult.ScheduleFailed => ClipboardScheduleFailed,
            ClipboardCopyResult.ScheduleCleanupFailed => ClipboardScheduleCleanupFailed,
            _ => StatusMessages.ClipboardClearFailed,
        };
        SetStatus(forRemoteDesktop ? RdpNotStartedPrefix + message : message, StatusSeverity.Error);
    }

    /// <summary>
    /// Publishes ownership and installs its timer as one lifecycle transaction. A pending native
    /// write is tracked before the await so shutdown can quiesce it and clear a late-published token.
    /// </summary>
    private async Task<ClipboardCopyResult> TryCopyPasswordToClipboardAsync(string password)
    {
        if (!BeginClipboardWrite())
        {
            return ClipboardCopyResult.ShuttingDown;
        }

        try
        {
            long token;
            try
            {
                // OnExit blocks the WPF UI thread; publishing the token must not depend on a
                // continuation posted back to that blocked dispatcher.
                token = await _clipboard.SetTextAsync(password).ConfigureAwait(false);
            }
            catch (ClipboardUnavailableException)
            {
                return ClipboardCopyResult.Unavailable;
            }
            catch (ClipboardSecurityException)
            {
                return ClipboardCopyResult.SecurityFailed;
            }
            catch (ClipboardCleanupException)
            {
                return ClipboardCopyResult.CleanupFailed;
            }

            bool scheduleFailed;
            int generation;
            long operationVersion;
            lock (_clipboardStateLock)
            {
                _ownedClipboardToken = token;
                operationVersion = Volatile.Read(ref _operationVersion);
                generation = ++_clearGeneration;
                scheduleFailed = false;
                if (!IsShuttingDown)
                {
                    try
                    {
                        _clearHandle?.Dispose();
                        _clearHandle = _scheduler.Schedule(
                            ClipboardClearDelay,
                            () => ClearClipboardIfStillOwnedAsync(token, attempt: 1, operationVersion, generation));
                    }
                    catch (Exception)
                    {
                        _clearHandle = null;
                        scheduleFailed = true;
                    }
                }
            }

            if (scheduleFailed)
            {
                bool cleaned = await CleanupAfterScheduleFailureAsync(token).ConfigureAwait(false);
                return cleaned ? ClipboardCopyResult.ScheduleFailed : ClipboardCopyResult.ScheduleCleanupFailed;
            }

            return ClipboardCopyResult.Success;
        }
        finally
        {
            EndClipboardWrite();
        }
    }

    private async Task ClearClipboardIfStillOwnedAsync(
        long token, int attempt, long operationVersion, int generation, bool reportFailure = true)
    {
        bool current;
        lock (_clipboardStateLock)
        {
            current = _ownedClipboardToken == token && _clearGeneration == generation && !IsShuttingDown;
        }

        if (!current)
        {
            return;
        }

        long statusVersion = Volatile.Read(ref _statusVersion);
        try
        {
            bool cleared = await _clipboard.ClearIfOwnershipMatchesAsync(token);
            lock (_clipboardStateLock)
            {
                current = _ownedClipboardToken == token && _clearGeneration == generation;
                if (current)
                {
                    // Either we cleared it or a newer clipboard write removed our ownership marker.
                    _ownedClipboardToken = null;
                    _clearHandle = null;
                    _clearGeneration++;
                }
            }

            if (cleared && current)
            {
                SetStatusIfCurrent(
                    operationVersion, statusVersion, "Password removed from clipboard.", StatusSeverity.Success);
            }
        }
        catch (Exception)
        {
            bool retryScheduled = false;
            bool scheduleFailed = false;
            bool retriesExhausted = false;
            lock (_clipboardStateLock)
            {
                if (_ownedClipboardToken == token && _clearGeneration == generation && !IsShuttingDown)
                {
                    if (attempt < MaxClipboardClearAttempts)
                    {
                        int nextGeneration = ++_clearGeneration;
                        try
                        {
                            _clearHandle = _scheduler.Schedule(
                                ClipboardClearBackoff(attempt),
                                () => ClearClipboardIfStillOwnedAsync(
                                    token, attempt + 1, operationVersion, nextGeneration, reportFailure));
                            retryScheduled = true;
                        }
                        catch (Exception)
                        {
                            _clearHandle = null;
                            scheduleFailed = true;
                        }
                    }
                    else
                    {
                        retriesExhausted = true;
                    }
                }
            }

            if (retryScheduled)
            {
                // Not a failure yet: a bounded retry is pending, and its outcome replaces this status.
                if (reportFailure)
                {
                    SetStatusIfCurrent(
                        operationVersion, statusVersion, StatusMessages.ClipboardClearRetrying, StatusSeverity.None);
                }

                return;
            }

            if (scheduleFailed)
            {
                bool stillOwned;
                lock (_clipboardStateLock)
                {
                    // A retry Schedule exception invalidates the generation but retains ownership.
                    stillOwned = _ownedClipboardToken == token;
                }

                if (!stillOwned)
                {
                    return;
                }

                bool cleaned = await CleanupAfterScheduleFailureAsync(token);
                if (reportFailure)
                {
                    SetStatusIfCurrent(
                        operationVersion,
                        statusVersion,
                        cleaned ? ClipboardScheduleFailed : ClipboardScheduleCleanupFailed,
                        cleaned ? StatusSeverity.Success : StatusSeverity.Error);
                }

                return;
            }

            if (retriesExhausted && reportFailure)
            {
                SetStatusIfCurrent(
                    operationVersion, statusVersion, StatusMessages.ClipboardClearFailed, StatusSeverity.Error);
            }
        }
    }

    private static TimeSpan ClipboardClearBackoff(int failedAttempt)
        => TimeSpan.FromSeconds(1 << (failedAttempt - 1)); // 1s, 2s, 4s; never a tight loop

    private async Task<bool> CleanupAfterScheduleFailureAsync(long token)
    {
        try
        {
            await _clipboard.ClearIfOwnershipMatchesAsync(token).ConfigureAwait(false);
            lock (_clipboardStateLock)
            {
                if (_ownedClipboardToken == token)
                {
                    _ownedClipboardToken = null;
                    _clearHandle = null;
                    _clearGeneration++;
                }
            }

            return true;
        }
        catch (Exception)
        {
            // Retain ownership so normal shutdown can make one final bounded attempt.
            return false;
        }
    }

    /// <summary>
    /// A failed launch must not leave its copied password pending on the normal 30-second timer.
    /// Returns whether cleanup succeeded so the controlled launch error can carry a privacy warning.
    /// </summary>
    private Task<bool> ClearClipboardAfterLaunchFailureAsync() => ClearOwnedClipboardAsync();

    /// <summary>
    /// Invalidates callbacks and immediately clears only the exact owned token. If the native clear
    /// fails, ownership is retained and a bounded retry is scheduled instead of silently stranding it.
    /// </summary>
    private async Task<bool> ClearOwnedClipboardAsync()
    {
        long? token;
        IDisposable? clearHandle;
        long operationVersion;
        lock (_clipboardStateLock)
        {
            token = _ownedClipboardToken;
            operationVersion = Volatile.Read(ref _operationVersion);
            _clearGeneration++;
            clearHandle = _clearHandle;
            _clearHandle = null;
        }

        if (!token.HasValue)
        {
            return true;
        }

        try
        {
            clearHandle?.Dispose();
        }
        catch (Exception)
        {
            // A broken timer handle must not prevent the immediate privacy cleanup below.
        }

        try
        {
            await _clipboard.ClearIfOwnershipMatchesAsync(token.Value).ConfigureAwait(false);
            lock (_clipboardStateLock)
            {
                if (_ownedClipboardToken == token)
                {
                    _ownedClipboardToken = null;
                }
            }

            return true;
        }
        catch (Exception)
        {
            bool cleanupRequired = false;
            lock (_clipboardStateLock)
            {
                if (_ownedClipboardToken == token)
                {
                    if (!IsShuttingDown)
                    {
                        int nextGeneration = ++_clearGeneration;
                        try
                        {
                            _clearHandle = _scheduler.Schedule(
                                ClipboardClearBackoff(1),
                                () => ClearClipboardIfStillOwnedAsync(
                                    token.Value, attempt: 2, operationVersion, nextGeneration, reportFailure: false));
                        }
                        catch (Exception)
                        {
                            _clearHandle = null;
                            cleanupRequired = true;
                        }
                    }
                    else
                    {
                        // Shutdown cleanup owns the final bounded attempt.
                        return false;
                    }
                }
            }

            if (cleanupRequired)
            {
                return await CleanupAfterScheduleFailureAsync(token.Value).ConfigureAwait(false);
            }

            return false;
        }
    }

    private bool BeginClipboardWrite()
    {
        lock (_clipboardStateLock)
        {
            if (IsShuttingDown)
            {
                return false;
            }

            if (_pendingClipboardWrites++ == 0)
            {
                _clipboardWritesSettled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return true;
        }
    }

    private void EndClipboardWrite()
    {
        TaskCompletionSource<bool>? settled = null;
        lock (_clipboardStateLock)
        {
            if (--_pendingClipboardWrites == 0)
            {
                settled = _clipboardWritesSettled;
                _clipboardWritesSettled = null;
            }
        }

        settled?.TrySetResult(true);
    }

    /// <summary>
    /// Best-effort normal-shutdown cleanup: block new clipboard writes, cancel the pending timer,
    /// wait for any in-flight native write to publish its token, then clear only that exact write.
    /// App.OnExit bounds this entire wait with its existing five-second timeout.
    /// </summary>
    public async Task ClearClipboardForShutdownAsync()
    {
        Task pendingWrites;
        lock (_clipboardStateLock)
        {
            Volatile.Write(ref _shuttingDown, 1);
            _clearGeneration++;
            try
            {
                _clearHandle?.Dispose();
            }
            catch (Exception)
            {
                // A broken timer handle must not prevent clipboard quiescing and cleanup.
            }

            _clearHandle = null;
            pendingWrites = _pendingClipboardWrites == 0
                ? Task.CompletedTask
                : _clipboardWritesSettled!.Task;
        }

        // Cancel only after the shutdown state is visible. Queued gate waits and in-flight service
        // calls now unwind; the native clipboard write remains tokenless and bounded as before.
        try
        {
            _shutdownCts.Cancel();
        }
        catch (Exception)
        {
            // A misbehaving cancellation callback must not prevent clipboard cleanup or exit.
        }

        await pendingWrites.ConfigureAwait(false);

        try
        {
            // Public clipboard timeouts can return while their STA attempt is still running. Wait
            // for the service's tracked attempts and late commit/rollback/cleanup before the final
            // token clear. The service bounds this wait; App.OnExit retains the overall five-second
            // shutdown bound, and a timeout never drops the service's tracked work.
            await _clipboard.QuiesceAsync(ShutdownClipboardQuiesceTimeout, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A late cleanup failure is surfaced here as a terminal ClipboardCleanupException. Still
            // attempt the exact owned-token clear below; shutdown itself must remain bounded.
        }

        long? token;
        lock (_clipboardStateLock)
        {
            token = _ownedClipboardToken;
            _ownedClipboardToken = null;
            _clearGeneration++;
        }

        if (!token.HasValue)
        {
            return;
        }

        try
        {
            await _clipboard.ClearIfOwnershipMatchesAsync(token.Value).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Shutdown must continue even if the clipboard stays locked or cleanup fails.
        }
    }

    private enum ClipboardCopyResult
    {
        Success,
        Unavailable,
        ShuttingDown,
        SecurityFailed,
        ScheduleFailed,
        ScheduleCleanupFailed,
        CleanupFailed,
    }

    private async Task RotateAsync()
    {
        await RunOperationAsync(async token =>
        {
            // Capture the displayed target before yielding to the modal confirmation. A queued
            // query may run afterwards, but this rotation and its UI updates belong to this target.
            LapsPasswordInfo? target = _current;
            if (target is null)
            {
                return;
            }

            bool confirmed = await _dialogs.ConfirmAsync(
                "Expire password",
                $"Expire the password for {target.ComputerName}? The computer will set a new "
                    + "password on its next policy refresh. This does not contact the computer.",
                destructive: true);
            if (!confirmed)
            {
                return;
            }

            token.ThrowIfCancellationRequested();
            SetStatus("Expiring password…");
            Result result = await _laps.RotatePasswordAsync(target, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_current, target))
            {
                // Never paint a stale rotation completion over a different queried result.
                return;
            }

            if (result.ErrorCode == LapsErrorCode.RotationOutcomeUnknown)
            {
                // The directory may already have expired the credential. Invalidate it
                // conservatively even though the modify outcome could not be confirmed.
                Task<bool> clipboardCleanup = ClearOwnedClipboardAsync();
                MaskCurrentResult();
                bool clipboardCleared = await clipboardCleanup;
                if (IsShuttingDown)
                {
                    return;
                }

                SetStatus(
                    WithClipboardClearWarning(StatusMessages.Get(LapsErrorCode.RotationOutcomeUnknown), clipboardCleared),
                    StatusSeverity.Error);
            }
            else if (result.IsSuccess)
            {
                // Start token invalidation/cleanup before masking, so neither a queued timer nor a
                // slow native clear can leave the stale credential available for another action.
                Task<bool> clipboardCleanup = ClearOwnedClipboardAsync();
                MaskCurrentResult();
                bool clipboardCleared = await clipboardCleanup;
                if (IsShuttingDown)
                {
                    return;
                }

                // MaskCurrentResult hid the card, so its stale expiration is never shown; the next
                // query displays the real state once the client has rotated.
                const string message =
                    "Password expired. The computer will set a new one on its next Group Policy "
                        + "refresh — typically within about two hours. Query again to check for the "
                        + "new password; running gpupdate on the client forces an earlier rotation.";
                SetStatus(
                    WithClipboardClearWarning(message, clipboardCleared),
                    clipboardCleared ? StatusSeverity.Success : StatusSeverity.Error);
            }
            else
            {
                SetStatus(StatusMessages.Get(result.ErrorCode), StatusSeverity.Error);
            }
        });
    }

    private async Task ConnectAsync()
    {
        await RunOperationAsync(async token =>
        {
            LapsPasswordInfo? current = _current;
            string password = _password;
            if (current is null || password.Length == 0)
            {
                return;
            }

            SetStatus("Starting Remote Desktop…");
            Result<RdpPreflight> preflightResult = await _rdp.PreflightAsync(
                current.ComputerName, current.AccountName, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!preflightResult.IsSuccess)
            {
                SetStatus(StatusMessages.Get(preflightResult.ErrorCode), StatusSeverity.Error);
                return;
            }

            ClipboardCopyResult copyResult = await TryCopyPasswordToClipboardAsync(password);
            if (IsShuttingDown || token.IsCancellationRequested)
            {
                return;
            }

            if (copyResult != ClipboardCopyResult.Success)
            {
                SetClipboardCopyFailureStatus(copyResult, forRemoteDesktop: true);
                return;
            }

            Result result;
            try
            {
                result = await _rdp.LaunchAsync(preflightResult.Value!, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                await ClearClipboardAfterLaunchFailureAsync().ConfigureAwait(false);
                throw;
            }
            catch
            {
                bool clipboardCleared = await ClearClipboardAfterLaunchFailureAsync().ConfigureAwait(false);
                if (!IsShuttingDown)
                {
                    SetStatus(
                        WithClipboardClearWarning(StatusMessages.Get(LapsErrorCode.Unknown), clipboardCleared),
                        StatusSeverity.Error);
                }

                return;
            }

            if (!result.IsSuccess)
            {
                bool clipboardCleared = await ClearClipboardAfterLaunchFailureAsync().ConfigureAwait(false);
                if (!IsShuttingDown)
                {
                    SetStatus(
                        WithClipboardClearWarning(StatusMessages.Get(result.ErrorCode), clipboardCleared),
                        StatusSeverity.Error);
                }

                return;
            }

            SetStatus(
                $"Remote Desktop started for {current.ComputerName}. Paste the copied password "
                    + $"(Ctrl+V) into the Windows Security prompt for {preflightResult.Value!.AccountDisplayName}. "
                    + "The clipboard clears in 30 seconds; do not save the credential.",
                StatusSeverity.Success);
        });
    }

    private void MaskCurrentResult()
    {
        _current = null;
        _password = string.Empty;
        IsResultVisible = false;
        IsPasswordRevealed = false;
        ExpirationState = ExpirationState.Never;
        OsDisplay = string.Empty;
        LastLogonDisplay = string.Empty;
        AccountStateDisplay = string.Empty;
        IsAccountDisabled = false;
        IsAccountStateVisible = false;
        OnPropertyChanged(nameof(PasswordDisplay));
        OnPropertyChanged(nameof(PasswordAutomationName));
    }

    /// <summary>
    /// Defensive handler for an *unexpected* exception escaping an async command body (wired via
    /// <c>AsyncRelayCommand</c>'s <c>onError</c>). Expected failures are reported by the body
    /// itself; this only fires for the truly unforeseen, so the user is never left staring at a
    /// stuck "Querying…" with no feedback. The exception detail is intentionally not shown
    /// (diagnostics must not reach the UI — see security notes).
    /// </summary>
    private void OnCommandFault(Exception _)
    {
        lock (_operationStateLock)
        {
            if (IsShuttingDown)
            {
                return;
            }

            long failedVersion = Volatile.Read(ref _failedOperationVersion);
            if (failedVersion == 0 || failedVersion != Volatile.Read(ref _operationVersion))
            {
                // A newer operation already owns the status line.
                return;
            }

            SetStatus(StatusMessages.Get(LapsErrorCode.Unknown), StatusSeverity.Error);
        }
    }

    /// <summary>
    /// Makes a distinguished name wrap gracefully and read cleanly: spaces inside an RDN value
    /// (e.g. <c>OU=Default Computers</c>) become non-breaking so the line never splits there, and
    /// each comma is followed by a normal space — the RFC 4514 readable form — which is a natural
    /// wrap point. A plain space (not a zero-width space) is used as the break opportunity because
    /// some WPF render paths draw a zero-width space as a visible .notdef glyph.
    /// </summary>
    private static string FormatDn(string distinguishedName)
        => distinguishedName.Replace(" ", "\u00A0").Replace(",", ", ");

    /// <summary>
    /// Combines the OS name and version ("Windows 10 Pro · 10.0 (19045)"). Either part may be
    /// absent on a computer object; when both are missing the row shows a quiet dash.
    /// </summary>
    private static string FormatOs(ComputerContext context)
    {
        string? os = context.OperatingSystem;
        string? version = context.OperatingSystemVersion;
        if (os is null && version is null)
        {
            return "—";
        }

        if (os is null)
        {
            return version!;
        }

        if (version is null)
        {
            return os;
        }

        return os + " · " + version;
    }

    private static string DescribeSource(LapsSource source) => source switch
    {
        LapsSource.WindowsLapsEncrypted => "Windows LAPS (encrypted)",
        LapsSource.WindowsLapsCleartext => "Windows LAPS (cleartext)",
        LapsSource.LegacyLapsCleartext => "Legacy LAPS (cleartext)",
        _ => "Unknown",
    };
}
