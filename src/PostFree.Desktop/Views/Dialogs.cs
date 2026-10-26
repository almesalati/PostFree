using System.Windows;
using MessageBox = Wpf.Ui.Controls.MessageBox;
using MessageBoxResult = Wpf.Ui.Controls.MessageBoxResult;

namespace PostFree.Desktop.Views;

/// <summary>Fluent message boxes for confirmations and errors.</summary>
public static class Dialogs
{
    static MessageBox Create(string title, string message, string close) => new()
    {
        Title = title,
        Content = new System.Windows.Controls.TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 },
        CloseButtonText = close,
        Owner = Application.Current?.MainWindow,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
    };

    public static async Task<bool> ConfirmAsync(string title, string message, string action)
    {
        var box = Create(title, message, "Cancel");
        box.PrimaryButtonText = action;
        box.PrimaryButtonAppearance = Wpf.Ui.Controls.ControlAppearance.Danger;
        return await box.ShowDialogAsync() == MessageBoxResult.Primary;
    }

    /// <summary>True = save, false = discard, null = cancel.</summary>
    public static async Task<bool?> AskSaveAsync(string name)
    {
        var box = Create("Unsaved changes", $"Save changes to \"{name}\" before closing?", "Cancel");
        box.PrimaryButtonText = "Save";
        box.SecondaryButtonText = "Don't save";
        box.IsSecondaryButtonEnabled = true;
        return await box.ShowDialogAsync() switch
        {
            MessageBoxResult.Primary => true,
            MessageBoxResult.Secondary => false,
            _ => null,
        };
    }

    public static async Task ErrorAsync(string message) => await Create("PostFree", message, "OK").ShowDialogAsync();
}
