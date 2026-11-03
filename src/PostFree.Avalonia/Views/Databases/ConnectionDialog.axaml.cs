using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>New / Edit connection (<see cref="ConnectionDialogViewModel"/>). Dialog result: true = Save; null = Cancel.</summary>
public partial class ConnectionDialog : ToolWindow
{
    public ConnectionDialog()
    {
        InitializeComponent();
        // Sized to its content up to most of the screen: with Advanced open, the body scrolls and Save / Cancel stay in view.
        Opened += (_, _) =>
        {
            if (Screens.ScreenFromWindow(this) is { } screen) MaxHeight = screen.WorkingArea.Height / screen.Scaling * 0.9;
        };
    }

    void Save_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ConnectionDialogViewModel vm && vm.Validate()) Close(true);
    }
}
