using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace NewLapsGui.App.Views;

/// <summary>A small Fluent-styled modal dialog used for confirmations and messages.</summary>
public partial class DialogWindow : Window
{
    private readonly Button _initialFocus;

    /// <param name="destructive">
    /// For a confirmation whose affirmative action is consequential: makes Cancel the default
    /// (Enter/Esc both cancel) and gives it initial focus, so a stray keypress cannot confirm.
    /// </param>
    public DialogWindow(string title, string message, string? primaryText, string closeText, bool destructive = false)
    {
        InitializeComponent();

        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        CloseButton.Content = closeText;

        // Esc always cancels.
        CloseButton.IsCancel = true;

        bool isMessageDialog = primaryText is null;
        if (isMessageDialog)
        {
            PrimaryButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            PrimaryButton.Content = primaryText;
        }

        // Enter activates the safe choice: the only button for a message; Cancel for a destructive
        // confirm; otherwise the affirmative button.
        bool defaultToClose = isMessageDialog || destructive;
        CloseButton.IsDefault = defaultToClose;
        PrimaryButton.IsDefault = !defaultToClose;

        _initialFocus = defaultToClose ? CloseButton : PrimaryButton;
        Loaded += (_, _) => _initialFocus.Focus();
    }

    /// <summary>Match the dialog's title bar to the app theme once its handle exists.</summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        WindowBackdrop.ApplyTitleBarTheme(hwnd, SystemTheme.IsDarkTheme(SystemTheme.ReadAppsUseLightTheme()));
    }

    private void OnPrimaryClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
