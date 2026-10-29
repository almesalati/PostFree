using Avalonia.Controls;
using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The Developer tools tab. DataContext: the tab's <see cref="ToolsViewModel"/> (ViewMap sets it).</summary>
public partial class ToolsView : UserControl
{
    public ToolsView() => InitializeComponent();

    /// <summary>A Network entry: opens that network tab (Tools > Network).</summary>
    void Network_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name } && Enum.TryParse<MainViewModel.NetworkTool>(name, out var tool)
            && TopLevel.GetTopLevel(this)?.DataContext is MainViewModel main)
            main.OpenNetworkCommand.Execute(tool);
    }
}
