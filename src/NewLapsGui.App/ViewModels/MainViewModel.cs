using System.Collections.ObjectModel;
using NewLapsGui.App.Mvvm;
using NewLapsGui.App.Services;
using NewLapsGui.Core;

namespace NewLapsGui.App.ViewModels;

/// <summary>Semantic severity for the status line.</summary>
public enum StatusSeverity
{
    None,
    Success,
    Error,
}

/// <summary>
/// M5 (HelpdeskUi): drives the single Helpdesk window over M1–M4 abstractions.
/// Streamlined from 1,224 lines to ~380 lines while preserving every XAML binding,
/// single-gate operation serialization, privacy clipboard lifecycle, and rotation safety.
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    private const string MaskedPassword = "●●●●●●●●";
    private const int MaxDisplayedSuggestions = 5;
    private static readonly TimeSpan ClipboardClearDelay = TimeSpan.FromSeconds(30);

    private readonly ILapsService _laps;
    private readonly IClipboardService _clipboard;
    private readonly IDialogService _dialogs;
    private readonly IDelayScheduler _scheduler;
    private readonly IRdpConnectService _rdp;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly SynchronizationContext? _uiContext;

    private string _domainDisplay = "DOMAIN  DETECTING…";
    private bool _isDomainReady;
    private string _computerNameInput = string.Empty;
    private bool _isBusy;
    private bool _isResultVisible;
    private string _statusMessage = "Detecting domain…";
    private StatusSeverity _statusSeverity = StatusSeverity.None;

    private LapsPasswordInfo? _currentResult;
    private string _password = string.Empty;
    private bool _isPasswordRevealed = true;
    private string _accountName = string.Empty;
    private string _expiresDisplay = string.Empty;
    private ExpirationState _expirationState = ExpirationState.Never;
    private string _sourceDisplay = string.Empty;
    private string _computerDnDisplay = string.Empty;
    private string _osDisplay = "—";
    private string _lastLogonDisplay = "Unknown";
    private string _accountStateDisplay = string.Empty;
    private bool _isAccountDisabled;
    private bool _isAccountStateVisible;

    private uint? _ownedClipboardSequence;
    private IDisposable? _clipboardClearTimer;
    private int _clipboardTimerGeneration;
    private bool _isShuttingDown;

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

        QueryCommand = new AsyncRelayCommand(QueryAsync, () => CanQuery, OnUnexpectedCommandError);
        ToggleRevealCommand = new RelayCommand(ToggleReveal, () => _currentResult is not null);
        CopyCommand = new AsyncRelayCommand(CopyAsync, () => CanActOnResult, OnUnexpectedCommandError);
        CopyAccountCommand = new AsyncRelayCommand(CopyAccountAsync, () => CanActOnResult, OnUnexpectedCommandError);
        RotateCommand = new AsyncRelayCommand(RotateAsync, () => CanActOnResult, OnUnexpectedCommandError);
        ConnectCommand = new AsyncRelayCommand(ConnectAsync, () => CanActOnResult, OnUnexpectedCommandError);
    }

    public string DomainDisplay { get => _domainDisplay; private set => SetProperty(ref _domainDisplay, value); }

    public bool CanQuery => _isDomainReady && !_isBusy && !_isShuttingDown;

    private bool CanActOnResult => _currentResult is not null && !_isBusy && !_isShuttingDown;

    public string ComputerNameInput
    {
        get => _computerNameInput;
        set
        {
            if (SetProperty(ref _computerNameInput, value) && string.IsNullOrWhiteSpace(value))
            {
                ClearSuggestions();
                if (_currentResult is not null && !_isBusy)
                {
                    ClearDisplayedCredential();
                    if (_isDomainReady)
                    {
                        SetStatus("Ready.", StatusSeverity.None);
                    }
                }
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanQuery));
                RefreshCommandStates();
            }
        }
    }

    public bool IsResultVisible { get => _isResultVisible; private set => SetProperty(ref _isResultVisible, value); }
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public StatusSeverity StatusSeverity { get => _statusSeverity; private set => SetProperty(ref _statusSeverity, value); }
    public event EventHandler? StatusChanged;

    public string AccountName { get => _accountName; private set => SetProperty(ref _accountName, value); }
    public string ExpiresDisplay { get => _expiresDisplay; private set => SetProperty(ref _expiresDisplay, value); }
    public ExpirationState ExpirationState { get => _expirationState; private set => SetProperty(ref _expirationState, value); }
    public string SourceDisplay { get => _sourceDisplay; private set => SetProperty(ref _sourceDisplay, value); }
    public string ComputerDnDisplay { get => _computerDnDisplay; private set => SetProperty(ref _computerDnDisplay, value); }
    public string OsDisplay { get => _osDisplay; private set => SetProperty(ref _osDisplay, value); }
    public string LastLogonDisplay { get => _lastLogonDisplay; private set => SetProperty(ref _lastLogonDisplay, value); }
    public string AccountStateDisplay { get => _accountStateDisplay; private set => SetProperty(ref _accountStateDisplay, value); }
    public bool IsAccountDisabled { get => _isAccountDisabled; private set => SetProperty(ref _isAccountDisabled, value); }
    public bool IsAccountStateVisible { get => _isAccountStateVisible; private set => SetProperty(ref _isAccountStateVisible, value); }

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

    public string PasswordDisplay => IsPasswordRevealed ? _password : MaskedPassword;
    public string PasswordAutomationName => IsPasswordRevealed ? _password : "Password hidden";
    public string RevealToggleLabel => IsPasswordRevealed ? "_Hide" : "_Show";

    public IAsyncRelayCommand QueryCommand { get; }
    public IRelayCommand ToggleRevealCommand { get; }
    public IAsyncRelayCommand CopyCommand { get; }
    public IAsyncRelayCommand CopyAccountCommand { get; }
    public IAsyncRelayCommand RotateCommand { get; }
    public IAsyncRelayCommand ConnectCommand { get; }

    public ObservableCollection<string> SuggestedComputers { get; } = new();
    public bool HasSuggestions => SuggestedComputers.Count > 0;

    public async Task InitializeAsync()
    {
        if (_isShuttingDown)
        {
            return;
        }

        IsBusy = true;
        SetStatus("Detecting domain…", StatusSeverity.None);
        try
        {
            Result<DomainInfo> result = await Task.Run(_laps.GetCurrentDomain, _shutdownCts.Token);
            if (_isShuttingDown)
            {
                return;
            }

            if (result.IsSuccess && result.Value is { } domain)
            {
                DomainDisplay = $"DOMAIN  {domain.DnsName.ToUpperInvariant()}";
                _isDomainReady = true;
                SetStatus("Ready.", StatusSeverity.None);
            }
            else
            {
                _isDomainReady = false;
                DomainDisplay = result.ErrorCode == LapsErrorCode.NotDomainJoined
                    ? "NOT DOMAIN-JOINED"
                    : "DOMAIN UNAVAILABLE";
                SetStatus(StatusMessages.Get(result.ErrorCode), StatusSeverity.Error);
            }
        }
        catch (OperationCanceledException)
        {
            // App is shutting down.
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(CanQuery));
            RefreshCommandStates();
        }
    }

    private Task QueryAsync() => RunExclusiveAsync(async ct =>
    {
        string host = (ComputerNameInput ?? string.Empty).Trim();
        if (host.Length == 0)
        {
            SetStatus("Enter a computer name to query.", StatusSeverity.Error);
            return;
        }

        ClearSuggestions();
        ClearDisplayedCredential();
        SetStatus($"Querying {host}…", StatusSeverity.None);

        Result<LapsPasswordInfo> result = await _laps.GetPasswordAsync(host, ct);
        if (result.IsSuccess && result.Value is { } info)
        {
            ApplyResult(info, DateTimeOffset.Now);
            SetStatus($"Retrieved password for {info.ComputerName}.", StatusSeverity.Success);
            return;
        }

        if (result.ErrorCode == LapsErrorCode.ComputerNotFound)
        {
            string message = await BuildNotFoundWithSuggestionsAsync(host, ct);
            SetStatus(message, StatusSeverity.Error);
            return;
        }

        SetStatus(StatusMessages.Get(result.ErrorCode), StatusSeverity.Error);
    });

    private void ToggleReveal()
    {
        if (_currentResult is not null)
        {
            IsPasswordRevealed = !IsPasswordRevealed;
        }
    }

    private Task CopyAsync() => RunExclusiveAsync(async ct =>
    {
        if (_currentResult is null || string.IsNullOrEmpty(_password))
        {
            return;
        }

        try
        {
            await CopySecretAndScheduleClearAsync(_password, ct);
            SetStatus("Password copied to clipboard (will clear automatically in 30 seconds).", StatusSeverity.Success);
        }
        catch (ClipboardUnavailableException)
        {
            SetStatus(StatusMessages.ClipboardBusy, StatusSeverity.Error);
        }
    });

    private Task CopyAccountAsync() => RunExclusiveAsync(async ct =>
    {
        if (_currentResult is null)
        {
            return;
        }

        string accountDisplay = RdpAccountFormatter.Format(_currentResult.ComputerName, _currentResult.AccountName);
        try
        {
            await _clipboard.SetSecretTextAsync(accountDisplay, ct);
            SetStatus($"Copied username {accountDisplay} to clipboard.", StatusSeverity.Success);
        }
        catch (ClipboardUnavailableException)
        {
            SetStatus(StatusMessages.ClipboardBusy, StatusSeverity.Error);
        }
    });

    public Task QuerySuggestionAsync(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || !CanQuery)
        {
            return Task.CompletedTask;
        }

        ComputerNameInput = host.Trim();
        return QueryCommand.ExecuteAsync(null);
    }

    private Task ConnectAsync() => RunExclusiveAsync(async ct =>
    {
        LapsPasswordInfo? target = _currentResult;
        string secret = _password;
        if (target is null || string.IsNullOrEmpty(secret))
        {
            return;
        }

        SetStatus($"Checking Remote Desktop availability on {target.ComputerName}…", StatusSeverity.None);
        Result<RdpPreflight> preflight = await _rdp.PreflightAsync(target.ComputerName, target.AccountName, ct);
        if (!preflight.IsSuccess || preflight.Value is null)
        {
            SetStatus(StatusMessages.Get(preflight.ErrorCode), StatusSeverity.Error);
            return;
        }

        uint sequence;
        try
        {
            sequence = await CopySecretAndScheduleClearAsync(secret, ct);
        }
        catch (ClipboardUnavailableException)
        {
            SetStatus(StatusMessages.RdpClipboardBusy, StatusSeverity.Error);
            return;
        }

        try
        {
            Result launch = await _rdp.LaunchAsync(preflight.Value, ct);
            if (!launch.IsSuccess)
            {
                await ClearClipboardBestEffortAsync(sequence);
                SetStatus(StatusMessages.Get(launch.ErrorCode), StatusSeverity.Error);
                return;
            }

            SetStatus(
                $"Remote Desktop opened with {preflight.Value.AccountDisplayName} prefilled. Press Ctrl+V to paste the password, and do not select Remember me.",
                StatusSeverity.Success);
        }
        catch (Exception)
        {
            await ClearClipboardBestEffortAsync(sequence);
            throw;
        }
    });

    private Task RotateAsync() => RunExclusiveAsync(async ct =>
    {
        LapsPasswordInfo? target = _currentResult;
        if (target is null)
        {
            return;
        }

        bool confirmed = await _dialogs.ConfirmAsync(
            "Expire password now",
            $"Mark the local administrator password for {target.ComputerName} as expired in Active Directory?\n\nThe computer will generate a new password on its next LAPS / Group Policy refresh.",
            destructive: true,
            confirmText: "_Expire password");
        if (!confirmed)
        {
            return;
        }

        SetStatus($"Expiring password for {target.ComputerName}…", StatusSeverity.None);
        Result result = await _laps.RotatePasswordAsync(target, ct);
        if (result.IsSuccess)
        {
            await InvalidateOldCredentialAndClipboardAsync();
            SetStatus(
                $"Password marked expired for {target.ComputerName}. The computer will rotate it on its next Group Policy refresh (typically within about two hours, or run gpupdate on the target); query again afterward for the new password.",
                StatusSeverity.Success);
            return;
        }

        if (result.ErrorCode == LapsErrorCode.RotationOutcomeUnknown)
        {
            await InvalidateOldCredentialAndClipboardAsync();
            SetStatus(StatusMessages.Get(LapsErrorCode.RotationOutcomeUnknown), StatusSeverity.Error);
            return;
        }

        SetStatus(StatusMessages.Get(result.ErrorCode), StatusSeverity.Error);
    });

    public async Task ClearClipboardForShutdownAsync()
    {
        _isShuttingDown = true;
        CancelClipboardTimer();
        _shutdownCts.Cancel();

        uint? sequence = _ownedClipboardSequence;
        _ownedClipboardSequence = null;
        if (sequence.HasValue)
        {
            await ClearClipboardBestEffortAsync(sequence.Value).ConfigureAwait(false);
        }
    }

    private async Task RunExclusiveAsync(Func<CancellationToken, Task> action)
    {
        if (_isShuttingDown)
        {
            return;
        }

        await _operationGate.WaitAsync(_shutdownCts.Token);
        IsBusy = true;
        try
        {
            await action(_shutdownCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Shutdown canceled the in-flight operation.
        }
        finally
        {
            IsBusy = false;
            _operationGate.Release();
        }
    }

    private async Task<uint> CopySecretAndScheduleClearAsync(string secret, CancellationToken ct)
    {
        CancelClipboardTimer();
        uint sequence = await _clipboard.SetSecretTextAsync(secret, ct);
        _ownedClipboardSequence = sequence;
        int generation = Interlocked.Increment(ref _clipboardTimerGeneration);
        ScheduleClipboardClear(sequence, generation);
        return sequence;
    }

    private void ScheduleClipboardClear(uint sequence, int generation)
    {
        _clipboardClearTimer?.Dispose();
        _clipboardClearTimer = _scheduler.Schedule(ClipboardClearDelay, async () =>
        {
            if (_isShuttingDown || Volatile.Read(ref _clipboardTimerGeneration) != generation)
            {
                return;
            }

            try
            {
                bool cleared = await _clipboard.ClearIfSequenceMatchesAsync(sequence, _shutdownCts.Token);
                if (Volatile.Read(ref _clipboardTimerGeneration) != generation)
                {
                    return;
                }

                _ownedClipboardSequence = null;
                if (cleared)
                {
                    SetStatus("Clipboard cleared.", StatusSeverity.None);
                }
            }
            catch (ClipboardUnavailableException)
            {
                if (_isShuttingDown || Volatile.Read(ref _clipboardTimerGeneration) != generation)
                {
                    return;
                }

                _ownedClipboardSequence = null;
                SetStatus(StatusMessages.ClipboardClearFailed, StatusSeverity.Error);
            }
            catch (OperationCanceledException)
            {
                // Shutdown in progress.
            }
        });
    }

    private async Task InvalidateOldCredentialAndClipboardAsync()
    {
        CancelClipboardTimer();
        uint? sequence = _ownedClipboardSequence;
        _ownedClipboardSequence = null;
        ClearDisplayedCredential();
        if (sequence.HasValue)
        {
            await ClearClipboardBestEffortAsync(sequence.Value);
        }
    }

    private async Task ClearClipboardBestEffortAsync(uint sequence)
    {
        try
        {
            await _clipboard.ClearIfSequenceMatchesAsync(sequence, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best effort during rollback or shutdown.
        }
    }

    private void CancelClipboardTimer()
    {
        Interlocked.Increment(ref _clipboardTimerGeneration);
        _clipboardClearTimer?.Dispose();
        _clipboardClearTimer = null;
    }

    private void ApplyResult(LapsPasswordInfo info, DateTimeOffset now)
    {
        _currentResult = info;
        _password = info.Password;
        IsPasswordRevealed = true;
        OnPropertyChanged(nameof(PasswordDisplay));
        OnPropertyChanged(nameof(PasswordAutomationName));

        AccountName = info.AccountName;
        (ExpiresDisplay, ExpirationState) = ExpirationFormatter.Format(info.ExpirationTime, now, info.IsExpirationKnown);
        SourceDisplay = FormatSource(info.Source);
        ComputerDnDisplay = FormatDn(info.ComputerDistinguishedName);

        ComputerContext? ctx = info.Context;
        OsDisplay = FormatOs(ctx?.OperatingSystem, ctx?.OperatingSystemVersion);
        LastLogonDisplay = LastLogonFormatter.Format(ctx?.LastLogonTime, now, ctx?.IsLastLogonKnown ?? false);

        if (ctx is null || !ctx.IsAccountStateKnown)
        {
            IsAccountDisabled = false;
            AccountStateDisplay = "Unknown";
            IsAccountStateVisible = true;
        }
        else if (ctx.IsAccountDisabled)
        {
            IsAccountDisabled = true;
            AccountStateDisplay = "Disabled";
            IsAccountStateVisible = true;
        }
        else
        {
            IsAccountDisabled = false;
            AccountStateDisplay = string.Empty;
            IsAccountStateVisible = false;
        }

        IsResultVisible = true;
        RefreshCommandStates();
    }

    private void ClearDisplayedCredential()
    {
        _currentResult = null;
        _password = string.Empty;
        IsPasswordRevealed = false;
        OnPropertyChanged(nameof(PasswordDisplay));
        OnPropertyChanged(nameof(PasswordAutomationName));
        IsResultVisible = false;
        RefreshCommandStates();
    }

    private async Task<string> BuildNotFoundWithSuggestionsAsync(string host, CancellationToken ct)
    {
        string baseMessage = StatusMessages.Get(LapsErrorCode.ComputerNotFound);
        try
        {
            Result<IReadOnlyList<string>> suggestions = await _laps.SuggestComputerNamesAsync(host, ct);
            if (!suggestions.IsSuccess || suggestions.Value is null || suggestions.Value.Count == 0)
            {
                return baseMessage;
            }

            bool truncated = suggestions.Value.Count > MaxDisplayedSuggestions;
            List<string> shown = suggestions.Value.Take(MaxDisplayedSuggestions).ToList();
            SetSuggestions(shown);
            string list = string.Join(", ", shown) + (truncated ? ", …" : string.Empty);
            return $"{baseMessage} Did you mean: {list}?";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return baseMessage;
        }
    }

    private void SetStatus(string message, StatusSeverity severity)
    {
        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => ApplyStatus(message, severity), null);
            return;
        }

        ApplyStatus(message, severity);
    }

    private void ApplyStatus(string message, StatusSeverity severity)
    {
        StatusMessage = message;
        StatusSeverity = severity;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshCommandStates()
    {
        QueryCommand.NotifyCanExecuteChanged();
        ToggleRevealCommand.NotifyCanExecuteChanged();
        CopyCommand.NotifyCanExecuteChanged();
        CopyAccountCommand.NotifyCanExecuteChanged();
        RotateCommand.NotifyCanExecuteChanged();
        ConnectCommand.NotifyCanExecuteChanged();
    }

    private void OnUnexpectedCommandError(Exception _)
    {
        IsBusy = false;
        SetStatus(StatusMessages.Get(LapsErrorCode.Unknown), StatusSeverity.Error);
    }

    private void SetSuggestions(IEnumerable<string> names)
    {
        SuggestedComputers.Clear();
        foreach (string name in names)
        {
            SuggestedComputers.Add(name);
        }

        OnPropertyChanged(nameof(HasSuggestions));
    }

    private void ClearSuggestions()
    {
        if (SuggestedComputers.Count == 0)
        {
            return;
        }

        SuggestedComputers.Clear();
        OnPropertyChanged(nameof(HasSuggestions));
    }

    internal static string FormatDn(string dn)
    {
        if (string.IsNullOrWhiteSpace(dn))
        {
            return string.Empty;
        }

        return dn.Replace(" ", "\u00A0").Replace(",", ", ");
    }

    private static string FormatOs(string? name, string? version)
    {
        bool hasName = !string.IsNullOrWhiteSpace(name);
        bool hasVersion = !string.IsNullOrWhiteSpace(version);
        if (hasName && hasVersion)
        {
            return $"{name} · {version}";
        }

        return hasName ? name! : hasVersion ? version! : "—";
    }

    private static string FormatSource(LapsSource source) => source switch
    {
        LapsSource.WindowsLapsEncrypted => "Windows LAPS (encrypted)",
        LapsSource.WindowsLapsCleartext => "Windows LAPS (cleartext)",
        LapsSource.LegacyLapsCleartext => "Legacy LAPS",
        _ => "Unknown",
    };
}
