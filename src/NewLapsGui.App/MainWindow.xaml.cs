using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NewLapsGui.App.ViewModels;

namespace NewLapsGui.App;

/// <summary>
/// The single application window. Display + binding only (design §8.1): it sets the ViewModel
/// as its data context and forwards the Enter key to the query command. All behavior lives in
/// <see cref="MainViewModel"/>. The window/taskbar icon comes from the exe's embedded
/// &lt;ApplicationIcon&gt; (WPF uses it by default).
/// </summary>
public partial class MainWindow : Window
{
    public MainViewModel? ViewModel { get; private set; }

    public MainWindow()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Once the window handle exists, apply the Win11-era treatments: a theme-matched title bar
    /// and (Win11 only) the Mica backdrop, making the client area transparent so the material
    /// shows. On older Windows the DWM attributes are ignored and the solid fill is kept.
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        bool dark = SystemTheme.IsDarkTheme(SystemTheme.ReadAppsUseLightTheme());
        WindowBackdrop.ApplyTitleBarTheme(hwnd, dark);
        if (WindowBackdrop.TryEnableMica(hwnd))
        {
            Background = Brushes.Transparent; // let Mica show through the client area
        }
    }

    /// <summary>Wires the composed ViewModel to the view and runs its initial domain detection.</summary>
    public void AttachViewModel(MainViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        viewModel.StatusChanged += OnStatusChanged;
        viewModel.Initialize();

        // The first status is set during Initialize(), before the window is shown and has an
        // automation peer, so announce once on load — this is how an initial error (e.g. not
        // domain-joined) reaches a screen reader.
        Loaded += (_, _) => AnnounceStatus();
    }

    /// <summary>Fired on every status update (even identical text) so the result is re-announced.</summary>
    private void OnStatusChanged(object? sender, EventArgs e) => AnnounceStatus();

    /// <summary>
    /// Re-announces the status line to screen readers. The status TextBlock is a polite live
    /// region in XAML, but assistive tech only re-reads it when we raise this event.
    /// </summary>
    private void AnnounceStatus()
    {
        AutomationPeer? peer = UIElementAutomationPeer.FromElement(StatusText)
                               ?? UIElementAutomationPeer.CreatePeerForElement(StatusText);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OnComputerNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ViewModel is { } viewModel && viewModel.QueryCommand.CanExecute(null))
        {
            viewModel.QueryCommand.Execute(null);
            e.Handled = true;
        }
    }
}
