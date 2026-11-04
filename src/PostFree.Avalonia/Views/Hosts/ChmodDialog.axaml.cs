using Avalonia.Interactivity;

namespace PostFree.Desktop.Views;

/// <summary>Permissions of files on a host (<see cref="ViewModels.ChmodDialogViewModel"/>). Dialog result: true = Apply; null = Cancel.</summary>
public partial class ChmodDialog : ToolWindow
{
    public ChmodDialog() => InitializeComponent();

    void Apply_Click(object? sender, RoutedEventArgs e) => Close(true);
}
