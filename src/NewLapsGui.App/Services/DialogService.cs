using System.Windows;
using NewLapsGui.App.Views;

namespace NewLapsGui.App.Services;

/// <summary>Shows Fluent-styled modal dialogs owned by the main window (design §8.6).</summary>
public sealed class DialogService : IDialogService
{
    private readonly Window _owner;

    public DialogService(Window owner) => _owner = owner;

    public Task<bool> ConfirmAsync(string title, string message)
    {
        var dialog = new DialogWindow(title, message, primaryText: "Yes", closeText: "Cancel") { Owner = _owner };
        return Task.FromResult(dialog.ShowDialog() == true);
    }

    public Task ShowMessageAsync(string title, string message)
    {
        var dialog = new DialogWindow(title, message, primaryText: null, closeText: "OK") { Owner = _owner };
        dialog.ShowDialog();
        return Task.CompletedTask;
    }
}
