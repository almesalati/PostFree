using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class NetworkDevicesView : UserControl
{
    public NetworkDevicesView() => InitializeComponent();

    NetworkDevicesTabViewModel? Vm => DataContext as NetworkDevicesTabViewModel;

    void ZoomIn_Click(object? sender, RoutedEventArgs e) => Map.ZoomBy(1.25);
    void ZoomOut_Click(object? sender, RoutedEventArgs e) => Map.ZoomBy(0.8);
    void Fit_Click(object? sender, RoutedEventArgs e) => Map.Fit();

    async void ExportPng_Click(object? sender, RoutedEventArgs e)
    {
        if (await Ui.PickSaveFileAsync("Export the map", "network-map.png", "PNG image (*.png)|*.png") is not { } path) return;
        var png = Map.RenderPng();
        try { await Task.Run(() => File.WriteAllBytesAsync(path, png)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Ui.NotifyError("Export failed", ex.Message);
        }
    }

    /// <summary>Double-click a row: a port check of that device, as on the map.</summary>
    void List_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Avalonia.Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is DeviceRow row)
            Vm?.CheckPortsCommand.Execute(row);
    }
}
