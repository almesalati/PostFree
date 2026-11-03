using Avalonia.Controls;
using Avalonia.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class NetworkHomeView : UserControl
{
    public NetworkHomeView() => InitializeComponent();

    /// <summary>Enter in the host box pings it.</summary>
    void HostBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || DataContext is not NetworkHomeTabViewModel vm) return;
        vm.PingCommand.Execute(null);
        e.Handled = true;
    }
}
