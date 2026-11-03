using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>New / Edit connection (<see cref="ConnectionDialogViewModel"/>). Dialog result: true = Save; null = Cancel.</summary>
public partial class ConnectionDialog : ToolWindow
{
    public ConnectionDialog() => InitializeComponent();

    void Save_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ConnectionDialogViewModel vm && vm.Validate()) Close(true);
    }
}
