using System.Windows;

namespace NewLapsGui.App.Views;

/// <summary>A small Fluent-styled modal dialog used for confirmations and messages.</summary>
public partial class DialogWindow : Window
{
    public DialogWindow(string title, string message, string? primaryText, string closeText)
    {
        InitializeComponent();

        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        CloseButton.Content = closeText;

        if (primaryText is null)
        {
            PrimaryButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            PrimaryButton.Content = primaryText;
        }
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
