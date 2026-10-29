using Avalonia.Controls;
using Avalonia.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class InfraRackView : UserControl
{
    public InfraRackView() => InitializeComponent();

    void Unracked_Tapped(object? sender, TappedEventArgs e)
    {
        if (InfraHomeView.RowAt<InfraRow>(e) is { } row && DataContext is InfraRackViewModel vm) vm.OpenItem(row.Item);
    }
}
