using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A broadcast's command and results. Ctrl+Enter in the command runs it; a click on a host's row shows its output.</summary>
public partial class BroadcastView : UserControl
{
    public BroadcastView()
    {
        InitializeComponent();
        CommandBox.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.Control || DataContext is not BroadcastTabViewModel vm) return;
            if (vm.RunCommand.CanExecute(null)) _ = vm.RunCommand.ExecuteAsync(null);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        List.AddHandler(TappedEvent, (_, e) =>
        {
            // A click inside the expanded output selects text; only the header row toggles.
            if (e.Source is SelectableTextBlock || DataContext is not BroadcastTabViewModel vm) return;
            if ((e.Source as Avalonia.Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is BroadcastRow row) vm.ToggleRowCommand.Execute(row);
        });
    }
}
