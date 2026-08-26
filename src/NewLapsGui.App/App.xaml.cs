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
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var window = new MainWindow();
        Dispatcher dispatcher = window.Dispatcher;

        // Core orchestration over the Infrastructure I/O implementations.
        IDirectoryService directory = new LdapDirectoryService();
        ILapsDecryptor decryptor = new WindowsLapsPowerShellDecryptor();
        IWindowsLapsJsonParser parser = new WindowsLapsJsonParser();
        ILapsService laps = new LapsService(directory, decryptor, parser);

        // WPF UI services.
        IClipboardService clipboard = new ClipboardService(dispatcher);
        IDialogService dialogs = new DialogService(window);
        IDelayScheduler scheduler = new DelayScheduler(dispatcher);

        // Remote Desktop connect (stages the queried credential, launches the in-box mstsc).
        IRdpConnectService rdp = new WindowsRdpConnector();

        var viewModel = new MainViewModel(laps, clipboard, dialogs, scheduler, rdp);
        window.AttachViewModel(viewModel);
        window.Show();
    }
}
