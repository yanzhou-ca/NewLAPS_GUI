using System.Windows.Threading;

namespace NewLapsGui.App.Services;

/// <summary>
/// Schedules a one-shot action after a delay on the UI thread via a <see cref="DispatcherTimer"/>;
/// disposing the returned handle cancels it (design §8.6).
/// </summary>
public sealed class DelayScheduler : IDelayScheduler
{
    private readonly Dispatcher _dispatcher;

    public DelayScheduler(Dispatcher dispatcher) => _dispatcher = dispatcher;

    public IDisposable Schedule(TimeSpan delay, Func<Task> action)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = delay };
        var handle = new TimerHandle(timer);

        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            if (handle.IsDisposed)
            {
                return;
            }

            try
            {
                await action();
            }
            catch (Exception)
            {
                // Best-effort background callback (e.g., clipboard clear); failures are ignored.
            }
        };

        timer.Start();
        return handle;
    }

    private sealed class TimerHandle : IDisposable
    {
        private readonly DispatcherTimer _timer;

        public TimerHandle(DispatcherTimer timer) => _timer = timer;

        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            IsDisposed = true;
            _timer.Stop();
        }
    }
}
