using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A broker list over the results grid; tells its view-model which rows are selected (the actions act on them) and runs its key actions.</summary>
public partial class BrokerTableView : UserControl
{
    public BrokerTableView()
    {
        InitializeComponent();
        // Before the grid's own keys (it reads F2 as "view value"): the list's Delete and F2 actions.
        Grid.AddHandler(KeyDownEvent, OnGridKey, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is not BrokerTableViewModel vm) return;
        vm.Selection = () => Grid.SelectedRows;
        AutomationProperties.SetName(Grid, vm.Title);
    }

    void OnGridKey(object? sender, KeyEventArgs e)
    {
        if (DataContext is not BrokerTableViewModel vm || e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Delete or Key.F2)) return;
        if (vm.ActionFor(e.Key.ToString()) is not { } action || vm.SelectedRow is null) return;
        if (action.Command.CanExecute(null)) action.Command.Execute(null);
        e.Handled = true;
    }
}
