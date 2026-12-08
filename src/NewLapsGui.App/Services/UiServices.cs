namespace NewLapsGui.App.Services;

/// <summary>
/// M3 (SecureClipboard): writes a secret to the Windows clipboard with privacy exclusion formats
/// and clears it later only if the Win32 clipboard sequence number has not changed.
/// </summary>
public interface IClipboardService
{
    Task<uint> SetSecretTextAsync(string text, CancellationToken ct = default);

    Task<bool> ClearIfSequenceMatchesAsync(uint expectedSequenceNumber, CancellationToken ct = default);
}

/// <summary>Modal dialogs (confirmation / message), abstracted away from the ViewModel.</summary>
public interface IDialogService
{
    Task<bool> ConfirmAsync(
        string title,
        string message,
        bool destructive = false,
        string? confirmText = null);

    Task ShowMessageAsync(string title, string message);
}

/// <summary>
/// Schedules a delayed action; <see cref="IDisposable.Dispose"/> cancels it.
/// </summary>
public interface IDelayScheduler
{
    IDisposable Schedule(TimeSpan delay, Func<Task> action);
}
