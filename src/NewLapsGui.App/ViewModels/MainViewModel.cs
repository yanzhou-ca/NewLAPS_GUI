using System.Globalization;
using NewLapsGui.App.Mvvm;
using NewLapsGui.App.Services;
using NewLapsGui.Core;

namespace NewLapsGui.App.ViewModels;

/// <summary>
/// All UI behavior for the single window (design §8.3/§8.4). Depends only on abstractions
/// (<see cref="ILapsService"/> + the three UI services), so it is fully unit-testable. The
/// View binds to these properties/commands and contains no logic of its own.
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    private static readonly TimeSpan ClipboardClearDelay = TimeSpan.FromSeconds(30);

    private readonly ILapsService _laps;
    private readonly IClipboardService _clipboard;
    private readonly IDialogService _dialogs;
    private readonly IDelayScheduler _scheduler;

    private string _password = string.Empty;
    private LapsPasswordInfo? _current;
    private IDisposable? _clearHandle;

    public MainViewModel(
        ILapsService laps,
        IClipboardService clipboard,
        IDialogService dialogs,
        IDelayScheduler scheduler)
    {
        _laps = laps;
        _clipboard = clipboard;
        _dialogs = dialogs;
        _scheduler = scheduler;

        QueryCommand = new AsyncRelayCommand(QueryAsync);
        ToggleRevealCommand = new RelayCommand(ToggleReveal);
        CopyCommand = new AsyncRelayCommand(CopyAsync);
        RotateCommand = new AsyncRelayCommand(RotateAsync);
    }

    // ---- bound state ----

    private string _domainDisplay = string.Empty;
    public string DomainDisplay { get => _domainDisplay; private set => SetProperty(ref _domainDisplay, value); }

    private bool _canQuery;
    public bool CanQuery { get => _canQuery; private set => SetProperty(ref _canQuery, value); }

    private string _computerNameInput = string.Empty;
    public string ComputerNameInput { get => _computerNameInput; set => SetProperty(ref _computerNameInput, value); }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }

    private bool _isResultVisible;
    public bool IsResultVisible { get => _isResultVisible; private set => SetProperty(ref _isResultVisible, value); }

    private string _statusMessage = string.Empty;
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

    private string _accountName = string.Empty;
    public string AccountName { get => _accountName; private set => SetProperty(ref _accountName, value); }

    private string _expiresDisplay = string.Empty;
    public string ExpiresDisplay { get => _expiresDisplay; private set => SetProperty(ref _expiresDisplay, value); }

    private string _sourceDisplay = string.Empty;
    public string SourceDisplay { get => _sourceDisplay; private set => SetProperty(ref _sourceDisplay, value); }

    private string _computerDnDisplay = string.Empty;
    public string ComputerDnDisplay { get => _computerDnDisplay; private set => SetProperty(ref _computerDnDisplay, value); }

    private bool _isPasswordRevealed;
    public bool IsPasswordRevealed
    {
        get => _isPasswordRevealed;
        private set
        {
            if (SetProperty(ref _isPasswordRevealed, value))
            {
                OnPropertyChanged(nameof(PasswordDisplay));
                OnPropertyChanged(nameof(RevealToggleLabel));
            }
        }
    }

    /// <summary>Cleartext when revealed; eight mask glyphs otherwise (never the real length).</summary>
    public string PasswordDisplay => IsPasswordRevealed ? _password : new string('●', 8);

    public string RevealToggleLabel => IsPasswordRevealed ? "Hide" : "Show";

    // ---- commands ----

    public IAsyncRelayCommand QueryCommand { get; }
    public IRelayCommand ToggleRevealCommand { get; }
    public IAsyncRelayCommand CopyCommand { get; }
    public IAsyncRelayCommand RotateCommand { get; }

    /// <summary>Detects the current domain and sets the domain label / <see cref="CanQuery"/>.</summary>
    public void Initialize()
    {
        Result<DomainInfo> domain = _laps.GetCurrentDomain();
        if (domain.IsSuccess)
        {
            DomainDisplay = $"Domain: {domain.Value!.DnsName.ToUpperInvariant()}";
            CanQuery = true;
            StatusMessage = "Ready.";
        }
        else
        {
            // Keep the header short; the full explanation goes on the status line only.
            DomainDisplay = domain.ErrorCode == LapsErrorCode.NotDomainJoined
                ? "Not domain-joined"
                : "Domain unavailable";
            CanQuery = false;
            StatusMessage = StatusMessages.Get(domain.ErrorCode);
        }
    }

    private async Task QueryAsync()
    {
        // Mask the previously displayed password before starting (proposal §6.7 — no idle timer).
        MaskCurrentResult();

        string host = (ComputerNameInput ?? string.Empty).Trim();
        if (host.Length == 0)
        {
            StatusMessage = "Enter a computer name to query.";
            return;
        }

        IsBusy = true;
        StatusMessage = "Querying…";
        try
        {
            Result<LapsPasswordInfo> result = await _laps.GetPasswordAsync(host);
            if (result.IsSuccess)
            {
                LapsPasswordInfo info = result.Value!;
                _current = info;
                _password = info.Password;
                AccountName = info.AccountName;
                ExpiresDisplay = FormatExpiration(info.ExpirationTime);
                SourceDisplay = DescribeSource(info.Source);
                ComputerDnDisplay = info.ComputerDistinguishedName;
                IsPasswordRevealed = true; // shown in cleartext immediately on success
                IsResultVisible = true;
                OnPropertyChanged(nameof(PasswordDisplay));
                StatusMessage = "Password retrieved.";
            }
            else
            {
                StatusMessage = StatusMessages.Get(result.ErrorCode);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ToggleReveal() => IsPasswordRevealed = !IsPasswordRevealed;

    private Task CopyAsync()
    {
        if (_password.Length == 0)
        {
            return Task.CompletedTask;
        }

        _clipboard.SetText(_password);

        // Reset any pending auto-clear so a fresh copy gets the full window.
        _clearHandle?.Dispose();
        string copied = _password;
        _clearHandle = _scheduler.Schedule(ClipboardClearDelay, async () =>
        {
            // Compare-before-clear: never wipe something the user copied afterwards.
            string? current = await _clipboard.GetTextAsync();
            if (current == copied)
            {
                _clipboard.Clear();
            }
        });

        StatusMessage = "Password copied; clipboard clears in 30 seconds.";
        return Task.CompletedTask;
    }

    private async Task RotateAsync()
    {
        if (_current is null)
        {
            return;
        }

        bool confirmed = await _dialogs.ConfirmAsync(
            "Rotate password",
            $"Mark the password for {_current.ComputerName} as expired? The computer will set a new "
                + "password on its next policy refresh. This does not contact the computer.");
        if (!confirmed)
        {
            return;
        }

        IsBusy = true;
        try
        {
            Result result = await _laps.RotatePasswordAsync(_current);
            StatusMessage = result.IsSuccess
                ? "Password marked expired; the client will change it on its next refresh."
                : StatusMessages.Get(result.ErrorCode);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void MaskCurrentResult()
    {
        _current = null;
        _password = string.Empty;
        IsResultVisible = false;
        IsPasswordRevealed = false;
        OnPropertyChanged(nameof(PasswordDisplay));
    }

    private static string FormatExpiration(DateTimeOffset? expiration)
    {
        if (expiration is null)
        {
            return "Never";
        }

        if (expiration.Value < DateTimeOffset.Now)
        {
            return "Expired";
        }

        return expiration.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    private static string DescribeSource(LapsSource source) => source switch
    {
        LapsSource.WindowsLapsEncrypted => "Windows LAPS (encrypted)",
        LapsSource.WindowsLapsCleartext => "Windows LAPS (cleartext)",
        LapsSource.LegacyLapsCleartext => "Legacy LAPS (cleartext)",
        _ => "Unknown",
    };
}
