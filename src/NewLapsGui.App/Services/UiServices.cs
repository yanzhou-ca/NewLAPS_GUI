namespace NewLapsGui.App.Services;

/// <summary>Clipboard access, abstracted so the ViewModel stays unit-testable (design §8.2).</summary>
public interface IClipboardService
{
    void SetText(string text);

    /// <summary>Best-effort current clipboard text, used for compare-before-clear.</summary>
    Task<string?> GetTextAsync();

    void Clear();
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
