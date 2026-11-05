using Avalonia.Controls;
using Avalonia.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Search, chips and the status line of the hosts, shared by the Remote hosts pane and the hosts table.</summary>
public partial class HostsFilterBar : UserControl
{
    public HostsFilterBar() => InitializeComponent();

    /// <summary>A label chip's colour (one of the eight palette slots), saved in hosts/labels.json.</summary>
    void Chip_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is not HostsViewModel vm || (sender as Control)?.DataContext is not FilterChip chip) return;
        var menu = new ContextMenu();
        menu.Items.Add(HostMenus.Item($"Run a command on the {chip.Count} host{(chip.Count == 1 ? "" : "s")} {(chip.IsEnvironment ? "in" : "labelled")} {chip.Name}…", "ServerMultiple", vm.BroadcastToChipCommand, chip));
        if (chip.IsEnvironment)
        {
            menu.Open(sender as Control);
            e.Handled = true;
            return;
        }
        menu.Items.Add(new Separator());
        for (var slot = 1; slot <= 8; slot++)
        {
            var dot = new TextBlock { Text = "●", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            Converters.ThemeBrush.SetForeground(dot, $"ChartSeries{slot}Brush");
            var s = slot;
            var item = new MenuItem { Header = $"Colour {slot}", Icon = dot };
            item.Click += (_, _) => _ = vm.SetLabelColorAsync(chip.Name, s);
            menu.Items.Add(item);
        }
        menu.Open(sender as Control);
        e.Handled = true;
    }
}
