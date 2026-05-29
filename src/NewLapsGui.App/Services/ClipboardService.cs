using System.Windows;
using System.Windows.Threading;

namespace NewLapsGui.App.Services;

/// <summary>WPF clipboard access, marshaled to the UI thread (design §8.6).</summary>
public sealed class ClipboardService : IClipboardService
{
    private readonly Dispatcher _dispatcher;

    public ClipboardService(Dispatcher dispatcher) => _dispatcher = dispatcher;

    public void SetText(string text) => Invoke(() => Clipboard.SetText(text));

    public void Clear() => Invoke(Clipboard.Clear);

    public Task<string?> GetTextAsync()
        => Task.FromResult(Invoke(() => Clipboard.ContainsText() ? Clipboard.GetText() : null));

    private void Invoke(Action action)
    {
        if (_dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _dispatcher.Invoke(action);
        }
    }

    private T Invoke<T>(Func<T> func)
        => _dispatcher.CheckAccess() ? func() : _dispatcher.Invoke(func);
}
