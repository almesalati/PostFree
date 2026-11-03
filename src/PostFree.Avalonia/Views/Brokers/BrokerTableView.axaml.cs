using Avalonia.Automation;
using Avalonia.Controls;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A broker list over the results grid; tells its view-model which rows are selected (the actions act on them).</summary>
public partial class BrokerTableView : UserControl
{
    public BrokerTableView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is not BrokerTableViewModel vm) return;
        vm.Selection = () => Grid.SelectedRows;
        AutomationProperties.SetName(Grid, vm.Title);
    }
}
