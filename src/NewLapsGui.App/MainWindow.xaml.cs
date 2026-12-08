using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NewLapsGui.App.ViewModels;

namespace NewLapsGui.App;

/// <summary>
/// The single Helpdesk application window. Display + binding only; all behavior lives in
/// <see cref="MainViewModel"/>.
/// </summary>
public partial class MainWindow : Window
{
    public MainViewModel? ViewModel { get; private set; }

    public MainWindow()
    {
        InitializeComponent();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        bool dark = SystemTheme.IsDarkTheme(SystemTheme.ReadAppsUseLightTheme());
        WindowBackdrop.ApplyTitleBarTheme(hwnd, dark);
        if (WindowBackdrop.TryEnableMica(hwnd))
        {
            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
            {
                target.BackgroundColor = Colors.Transparent;
            }

            Background = Brushes.Transparent;
        }
    }

    public void AttachViewModel(MainViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        viewModel.StatusChanged += OnStatusChanged;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;

        Loaded += (_, _) =>
        {
            AnnounceStatus();
            ComputerNameBox.Focus();
            ComputerNameBox.SelectAll();
        };
    }

    private bool _initialFocusDone;

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CanQuery) && !_initialFocusDone
            && ViewModel is { CanQuery: true })
        {
            _initialFocusDone = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                ComputerNameBox.Focus();
                ComputerNameBox.SelectAll();
            }));
            return;
        }

        if (e.PropertyName is not (nameof(MainViewModel.IsResultVisible) or nameof(MainViewModel.HasSuggestions)))
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(RefitHeightToContent));
            return;
        }

        RefitHeightToContent();
    }

    private void RefitHeightToContent()
    {
        if (WindowState == WindowState.Normal)
        {
            SizeToContent = SizeToContent.Height;
        }
    }

    private void OnStatusChanged(object? sender, EventArgs e) => AnnounceStatus();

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
        else if (e.Key == Key.Escape && ViewModel is { } vm && !string.IsNullOrEmpty(vm.ComputerNameInput))
        {
            vm.ComputerNameInput = string.Empty;
            e.Handled = true;
        }
    }

    private void OnComputerNameGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box && Mouse.LeftButton != MouseButtonState.Pressed)
        {
            box.SelectAll();
        }
    }

    private void OnSuggestionClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Content: string host } && ViewModel is { } viewModel)
        {
            _ = viewModel.QuerySuggestionAsync(host);
        }
    }
}
