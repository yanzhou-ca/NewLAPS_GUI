using System.Windows;
using System.Windows.Input;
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

    /// <summary>Wires the composed ViewModel to the view and runs its initial domain detection.</summary>
    public void AttachViewModel(MainViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        viewModel.Initialize();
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
