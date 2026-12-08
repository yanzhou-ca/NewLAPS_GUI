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
/// Application entry point and composition root: binds M1–M4 to their implementations,
/// builds M5 (<see cref="MainViewModel"/>), and shows the single Helpdesk window.
/// </summary>
public partial class App : Application
{
    private static readonly TimeSpan ShutdownClipboardCleanupTimeout = TimeSpan.FromSeconds(1);

    private MainViewModel? _viewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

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

        // M1 (DirectoryAccess) + M2 (LapsResolver: in-process DPAPI-NG decryption).
        IDirectoryService directory = new LdapDirectoryService();
        IWindowsLapsJsonParser parser = new WindowsLapsJsonParser();
        ILapsDecryptor decryptor = new NativeDpapiNgDecryptor(parser);
        ILapsService laps = new LapsService(directory, decryptor, parser);

        // M3 (SecureClipboard) + WPF dialog/scheduler + M4 (RdpLauncher).
        IClipboardService clipboard = new ClipboardService();
        IDialogService dialogs = new DialogService(window);
        IDelayScheduler scheduler = new DelayScheduler(dispatcher);
        IRdpConnectService rdp = new WindowsRdpConnector();

        var viewModel = new MainViewModel(laps, clipboard, dialogs, scheduler, rdp);
        _viewModel = viewModel;
        window.AttachViewModel(viewModel);
        window.Show();

        _ = viewModel.InitializeAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_viewModel is not null)
            {
                Task cleanup = _viewModel.ClearClipboardForShutdownAsync();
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
