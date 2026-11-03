using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A message-broker form (<see cref="BrokerFormViewModel"/>). Dialog result: true = the primary button (once valid); null = Cancel.</summary>
public partial class BrokerFormDialog : ToolWindow
{
    public BrokerFormDialog()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            if (Screens.ScreenFromWindow(this) is { } screen) MaxHeight = screen.WorkingArea.Height / screen.Scaling * 0.9;
        };
    }

    void Accept_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is BrokerFormViewModel vm && vm.TryAccept()) Close(true);
    }
}
