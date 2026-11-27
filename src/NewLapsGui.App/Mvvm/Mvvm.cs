using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Input;

namespace NewLapsGui.App.Mvvm;

/// <summary>
/// Minimal hand-rolled MVVM primitives (so the app needs no MVVM NuGet package, keeping the
/// build tiny). The API surface matches what <c>MainViewModel</c> and its unit tests use.
/// </summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public interface IRelayCommand : ICommand
{
    void NotifyCanExecuteChanged();
}

public interface IAsyncRelayCommand : ICommand
{
    Task ExecuteAsync(object? parameter);

    void NotifyCanExecuteChanged();
}

/// <summary>Synchronous <see cref="ICommand"/>.</summary>
public sealed class RelayCommand : IRelayCommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

    public void Execute(object? parameter) => _execute();

    public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>Asynchronous <see cref="ICommand"/> that disables itself while running.</summary>
public sealed class AsyncRelayCommand : IAsyncRelayCommand
{
    private readonly Func<Task> _execute;
    private readonly Func<bool>? _canExecute;
    private readonly Action<Exception>? _onError;
    private int _runningCount;

    /// <param name="onError">
    /// Invoked on the UI thread when <see cref="Execute"/> catches an *unexpected* exception
    /// (expected errors are reported by the command body via the status line). Without this the
    /// fire-and-forget path would swallow the exception and leave the UI stuck (e.g. on
    /// "Querying…"). The handler typically shows a generic error status.
    /// </param>
    public AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null, Action<Exception>? onError = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
        _onError = onError;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => Volatile.Read(ref _runningCount) == 0 && (_canExecute?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        try
        {
            await ExecuteAsync(parameter);
        }
        catch (Exception ex)
        {
            // Expected errors are reported by the command body via the status line; this guard
            // only catches *unexpected* exceptions so the fire-and-forget UI path cannot crash
            // the app. Route them to onError instead of swallowing silently, otherwise the user
            // is left with a stuck status (e.g. "Querying…") and no feedback.
            _onError?.Invoke(ex);
        }
    }

    public async Task ExecuteAsync(object? parameter)
    {
        if (Interlocked.Increment(ref _runningCount) == 1)
        {
            NotifyCanExecuteChanged();
        }

        try
        {
            await _execute();
        }
        finally
        {
            if (Interlocked.Decrement(ref _runningCount) == 0)
            {
                NotifyCanExecuteChanged();
            }
        }
    }

    public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
