using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PostFree.Desktop.Views;

public partial class InfraMapView : UserControl
{
    public InfraMapView() => InitializeComponent();

    void Fit_Click(object? sender, RoutedEventArgs e) => Map.Fit();
}
