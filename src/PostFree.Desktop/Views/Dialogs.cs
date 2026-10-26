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

    /// <summary>Side-by-side read-only JSON: the tab's unsaved edits vs. the saved (remote) version.</summary>
    public static void ShowCompare(string title, string mine, string theirs)
    {
        var grid = new System.Windows.Controls.Grid { Margin = new Thickness(12, 0, 12, 12) };
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new());
        void Side(int column, string header, string json)
        {
            var label = new System.Windows.Controls.TextBlock { Text = header, Margin = new Thickness(4, 0, 0, 6), FontWeight = FontWeights.SemiBold };
            var editor = new CodeEditor { IsReadOnly = true, Syntax = "Json", Text = json };
            System.Windows.Controls.Grid.SetColumn(label, column);
            System.Windows.Controls.Grid.SetColumn(editor, column);
            System.Windows.Controls.Grid.SetRow(editor, 1);
            grid.Children.Add(label);
            grid.Children.Add(editor);
        }
        Side(0, "Mine (unsaved)", mine);
        Side(2, "Theirs (saved)", theirs);
        var root = new System.Windows.Controls.DockPanel();
        var bar = new Wpf.Ui.Controls.TitleBar { Title = title };
        System.Windows.Controls.DockPanel.SetDock(bar, System.Windows.Controls.Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(grid);
        new Wpf.Ui.Controls.FluentWindow
        {
            Title = title, Width = 1100, Height = 700, Content = root,
            ExtendsContentIntoTitleBar = true, WindowBackdropType = Wpf.Ui.Controls.WindowBackdropType.Mica,
            Owner = Application.Current?.MainWindow, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        }.Show();
    }
}
