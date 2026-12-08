using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace NewLapsGui.App.Views;

/// <summary>A small Fluent-styled modal dialog used for confirmations and messages.</summary>
public partial class DialogWindow : Window
{
    private readonly Button _initialFocus;

    public DialogWindow(string title, string message, string? primaryText, string closeText, bool destructive = false)
    {
        InitializeComponent();

        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        CloseButton.Content = closeText;
        CloseButton.IsCancel = true;

        bool isMessageDialog = primaryText is null;
        if (isMessageDialog)
        {
            PrimaryButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            PrimaryButton.Content = primaryText;
            if (destructive && TryFindResource("DangerButtonStyle") is Style dangerStyle)
            {
                PrimaryButton.Style = dangerStyle;
            }
        }

        bool defaultToClose = isMessageDialog || destructive;
        CloseButton.IsDefault = defaultToClose;
        PrimaryButton.IsDefault = !defaultToClose;

        _initialFocus = defaultToClose ? CloseButton : PrimaryButton;
        Loaded += (_, _) => _initialFocus.Focus();
    }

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
