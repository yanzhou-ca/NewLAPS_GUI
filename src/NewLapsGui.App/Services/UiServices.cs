using System.ComponentModel;

namespace NewLapsGui.App.Services;

/// <summary>
/// Clipboard access, abstracted so the ViewModel stays unit-testable (design §8.2). Transient
/// <see cref="ExternalException"/> failures retry briefly; native attempts have independent
/// deadlines, and timed-out work is tracked/quiesced rather than blindly retried.
/// </summary>
public interface IClipboardService
{
    /// <summary>Writes text and returns an opaque ownership token for that exact write.</summary>
    Task<long> SetTextAsync(string text);

    /// <summary>Atomically clears the clipboard only if its private ownership marker still matches.
    /// Returns <c>false</c> without clearing when newer content has replaced it.</summary>
    Task<bool> ClearIfOwnershipMatchesAsync(long token);

    /// <summary>
    /// Waits, within <paramref name="timeout"/>, for outstanding native STA attempts and their
    /// late commit/rollback/cleanup tasks. A timeout does not forget that work; a later call can
    /// observe its terminal result. Late cleanup failures are surfaced as
    /// <see cref="ClipboardCleanupException"/>.
    /// </summary>
    Task QuiesceAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}

/// <summary>Modal dialogs (confirmation / message), abstracted away from the ViewModel.</summary>
public interface IDialogService
{
    /// <param name="destructive">
    /// When true, the dialog makes Cancel the safe default (focused, and triggered by Enter/Esc)
    /// so an accidental keypress cannot confirm a consequential action.
    /// </param>
    Task<bool> ConfirmAsync(string title, string message, bool destructive = false);

    Task ShowMessageAsync(string title, string message);
}

/// <summary>
/// Schedules a delayed action; <see cref="IDisposable.Dispose"/> cancels it. A fake
/// implementation lets unit tests fire the action on demand (design §8.2 / §8.7).
/// </summary>
public interface IDelayScheduler
{
    IDisposable Schedule(TimeSpan delay, Func<Task> action);
}
