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

    /// <summary>How many names the "did you mean" line lists before appending "…" to invite the
    /// user to narrow. The service fetches one more (see <c>LapsService.MaxSuggestionFetch</c>)
    /// so truncation is detectable.</summary>
    private const int MaxDisplayedSuggestions = 5;

    private readonly ILapsService _laps;
    private readonly IClipboardService _clipboard;
    private readonly IDialogService _dialogs;
    private readonly IDelayScheduler _scheduler;
    private readonly IRdpConnectService _rdp;

    private string _password = string.Empty;
    private LapsPasswordInfo? _current;
    private IDisposable? _clearHandle;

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

        QueryCommand = new AsyncRelayCommand(QueryAsync, onError: OnCommandFault);
        ToggleRevealCommand = new RelayCommand(ToggleReveal);
        CopyCommand = new AsyncRelayCommand(CopyAsync, onError: OnCommandFault);
        RotateCommand = new AsyncRelayCommand(RotateAsync, onError: OnCommandFault);
        ConnectCommand = new AsyncRelayCommand(ConnectAsync, onError: OnCommandFault);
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
        StatusSeverity = severity;
        StatusMessage = message;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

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
    /// True when the queried computer's AD account is disabled. Drives both the visibility and
    /// the red colour of the "Computer account" row — the row only appears when there is a
    /// problem to surface, so a healthy machine does not carry an "Active" row of noise.
    /// </summary>
    private bool _isAccountDisabled;
    public bool IsAccountDisabled { get => _isAccountDisabled; private set => SetProperty(ref _isAccountDisabled, value); }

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

    /// <summary>Detects the current domain and sets the domain label / <see cref="CanQuery"/>.</summary>
    public void Initialize()
    {
        Result<DomainInfo> domain = _laps.GetCurrentDomain();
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
            CanQuery = false;
            SetStatus(StatusMessages.Get(domain.ErrorCode), StatusSeverity.Error);
        }
    }

    private async Task QueryAsync()
    {
        string host = (ComputerNameInput ?? string.Empty).Trim();
        if (host.Length == 0)
        {
            SetStatus("Enter a computer name to query.");
            return;
        }

        await RunQueryAsync(host);
    }

    private async Task RunQueryAsync(string host)
    {
        // Mask the previously displayed password before starting (proposal §6.7 — no idle timer).
        MaskCurrentResult();

        IsBusy = true;
        SetStatus("Querying…");
        try
        {
            Result<LapsPasswordInfo> result = await _laps.GetPasswordAsync(host);
            if (result.IsSuccess)
            {
                LapsPasswordInfo info = result.Value!;
                _current = info;
                _password = info.Password;
                AccountName = info.AccountName;
                (string expiresDisplay, ExpirationState expirationState) =
                    ExpirationFormatter.Format(info.ExpirationTime, DateTimeOffset.Now);
                ExpiresDisplay = expiresDisplay;
                ExpirationState = expirationState;
                SourceDisplay = DescribeSource(info.Source);
                ComputerDnDisplay = FormatDn(info.ComputerDistinguishedName);
                ComputerContext context = info.Context ?? new ComputerContext(null, null, null, false);
                OsDisplay = FormatOs(context);
                LastLogonDisplay = LastLogonFormatter.Format(context.LastLogonTime, DateTimeOffset.Now);
                IsAccountDisabled = context.IsAccountDisabled;
                AccountStateDisplay = context.IsAccountDisabled ? "Disabled" : "Active";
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
                    ? await ComposeComputerNotFoundStatusAsync(host)
                    : StatusMessages.Get(result.ErrorCode);
                SetStatus(message, StatusSeverity.Error);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Composes the "did you mean" line for a failed exact-name lookup. Asks the service for
    /// similar names (prefix-only, bounded); any failure or empty result degrades to the plain
    /// "no computer found" message — the suggestion lookup must never mask the original error.
    /// </summary>
    private async Task<string> ComposeComputerNotFoundStatusAsync(string host)
    {
        Result<IReadOnlyList<string>> suggestions = await _laps.SuggestComputerNamesAsync(host);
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

    private void ToggleReveal() => IsPasswordRevealed = !IsPasswordRevealed;

    private Task CopyAsync()
    {
        if (_password.Length == 0)
        {
            return Task.CompletedTask;
        }

        CopyPasswordToClipboard();
        SetStatus("Password copied; clipboard clears in 30 seconds.", StatusSeverity.Success);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Puts the current password on the clipboard with the 30-second compare-before-clear
    /// auto-wipe; reused by Copy and by the Credential Guard connect fallback.
    /// </summary>
    private void CopyPasswordToClipboard()
    {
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
    }

    private async Task RotateAsync()
    {
        if (_current is null)
        {
            return;
        }

        bool confirmed = await _dialogs.ConfirmAsync(
            "Expire password",
            $"Expire the password for {_current.ComputerName}? The computer will set a new "
                + "password on its next policy refresh. This does not contact the computer.",
            destructive: true);
        if (!confirmed)
        {
            return;
        }

        IsBusy = true;
        try
        {
            Result result = await _laps.RotatePasswordAsync(_current);
            if (result.IsSuccess)
            {
                // The displayed expiration is stale: the attribute was just set to expired.
                // Reflect it locally instead of showing the old future time until a new query.
                ExpiresDisplay = "Expired";
                ExpirationState = ExpirationState.Expired;
                SetStatus(
                    "Password expired. The computer will set a new one on its next Group Policy "
                        + "refresh — typically within about two hours. Query again to check for the "
                        + "new password; running gpupdate on the client forces an earlier rotation.",
                    StatusSeverity.Success);
            }
            else
            {
                SetStatus(StatusMessages.Get(result.ErrorCode), StatusSeverity.Error);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ConnectAsync()
    {
        if (_current is null || _password.Length == 0)
        {
            return;
        }

        IsBusy = true;
        SetStatus("Starting Remote Desktop…");
        try
        {
            Result result = await _rdp.ConnectAsync(_current.ComputerName, _current.AccountName, _password);
            if (result.IsSuccess)
            {
                if (_rdp.CanUseSavedCredentials())
                {
                    SetStatus(
                        $"Remote Desktop started for {_current.ComputerName}. The staged credential "
                            + "is removed when the session ends.",
                        StatusSeverity.Success);
                }
                else
                {
                    // Credential Guard blocks saved credentials by design, so the connector
                    // staged only the user-name hint (no credential: that would check
                    // "Remember me"). The prompt shows the LAPS account pre-filled; make the
                    // password one paste away (same 30 s clipboard hygiene).
                    CopyPasswordToClipboard();
                    SetStatus(
                        $"Credential Guard blocks saved credentials on this PC: the Windows "
                            + $"Security prompt shows {_current.ComputerName}\\{_current.AccountName} "
                            + "pre-filled — paste the copied password (Ctrl+V). Nothing is "
                            + "remembered; clipboard clears in 30 seconds.",
                        StatusSeverity.Success);
                }
            }
            else
            {
                SetStatus(StatusMessages.Get(result.ErrorCode), StatusSeverity.Error);
            }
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
        ExpirationState = ExpirationState.Never;
        OsDisplay = string.Empty;
        LastLogonDisplay = string.Empty;
        AccountStateDisplay = string.Empty;
        IsAccountDisabled = false;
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
        IsBusy = false;
        SetStatus(StatusMessages.Get(LapsErrorCode.Unknown), StatusSeverity.Error);
    }

    /// <summary>
    /// Makes a distinguished name wrap gracefully and read cleanly: spaces inside an RDN value
    /// (e.g. <c>OU=Default Computers</c>) become non-breaking so the line never splits there, and
    /// each comma is followed by a normal space — the RFC 4514 readable form — which is a natural
    /// wrap point. A plain space (not a zero-width space) is used as the break opportunity because
    /// some WPF render paths draw a zero-width space as a visible .notdef glyph.
    /// </summary>
    private static string FormatDn(string distinguishedName)
        => distinguishedName.Replace(" ", " ").Replace(",", ", ");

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
