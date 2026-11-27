using System.Windows;
using System.Windows.Threading;
using NewLapsGui.App.Services;
using NewLapsGui.App.ViewModels;
using NewLapsGui.Core;
using NewLapsGui.Core.Laps;
using NewLapsGui.Infrastructure.Directory;
using NewLapsGui.Infrastructure.Laps;
using NewLapsGui.Infrastructure.RemoteDesktop;

namespace NewLapsGui.App;

/// <summary>
/// Application entry point and composition root (design §8.6): binds the Core interfaces to
/// their Infrastructure implementations and the WPF UI services, builds the
/// <see cref="MainViewModel"/>, and shows the window.
/// </summary>
public partial class App : Application
{
    private static readonly TimeSpan ShutdownClipboardCleanupTimeout = TimeSpan.FromSeconds(5);

    private MainViewModel? _viewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Theme: follow the Windows app-theme (light/dark) at startup. The chosen token
        // dictionary is merged before Fluent.xaml so Fluent.xaml's StaticResource brush
        // references resolve against the active palette. No settings, no persistence;
        // restart to reflect an OS theme change.
        string theme = SystemTheme.IsDarkTheme(SystemTheme.ReadAppsUseLightTheme()) ? "Dark" : "Light";
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Themes/Theme.{theme}.xaml"),
        });
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Themes/Fluent.xaml"),
        });

        var window = new MainWindow();
        Dispatcher dispatcher = window.Dispatcher;

        // Core orchestration over the Infrastructure I/O implementations.
        IDirectoryService directory = new LdapDirectoryService();
        ILapsDecryptor decryptor = new WindowsLapsPowerShellDecryptor();
        IWindowsLapsJsonParser parser = new WindowsLapsJsonParser();
        ILapsService laps = new LapsService(directory, decryptor, parser);

        // WPF UI services.
        IClipboardService clipboard = new ClipboardService();
        IDialogService dialogs = new DialogService(window);
        IDelayScheduler scheduler = new DelayScheduler(dispatcher);

        // Remote Desktop connect (username hint + mstsc credential prompt).
        IRdpConnectService rdp = new WindowsRdpConnector();

        var viewModel = new MainViewModel(laps, clipboard, dialogs, scheduler, rdp);
        _viewModel = viewModel;
        window.AttachViewModel(viewModel);
        window.Show();

        // Show the window first, then detect the domain without blocking startup.
        _ = viewModel.InitializeAsync();
    }

    /// <summary>
    /// Bounded best-effort cleanup for normal WPF shutdown only. Process crashes and forced
    /// termination cannot run managed shutdown code.
    /// </summary>
    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_viewModel != null)
            {
                Task cleanup = _viewModel.ClearClipboardForShutdownAsync();

                // WPF does not await an async-void OnExit. Wait synchronously (the ViewModel's
                // clipboard await is ConfigureAwait(false)) so normal shutdown cannot overtake
                // cleanup, while the timeout still bounds how long exit can be delayed.
                Task winner = Task.WhenAny(cleanup, Task.Delay(ShutdownClipboardCleanupTimeout))
                    .GetAwaiter().GetResult();
                if (winner == cleanup)
                {
                    cleanup.GetAwaiter().GetResult();
                }
            }
        }
        catch (Exception)
        {
            // A cleanup failure must not prevent normal application shutdown.
        }
        finally
        {
            base.OnExit(e);
        }
    }
}
