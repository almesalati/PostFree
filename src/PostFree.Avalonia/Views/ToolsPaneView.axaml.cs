using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The sidebar's Developer tools pane. Click a header: collapse / expand it; click a tool: open it. Keys: Down from the search
/// moves into the list, Esc clears the search, Enter opens the selected tool (or toggles the selected header).
/// </summary>
public partial class ToolsPaneView : UserControl
{
    public ToolsPaneView()
    {
        InitializeComponent();
        SearchBox.AddHandler(KeyDownEvent, SearchBox_KeyDown, RoutingStrategies.Tunnel);
        List.AddHandler(KeyDownEvent, List_KeyDown, RoutingStrategies.Tunnel);
    }

    ToolsPaneViewModel? Pane => DataContext as ToolsPaneViewModel;

    void Group_Tapped(object? sender, TappedEventArgs e) => Pane?.ToggleCommand.Execute((sender as Control)?.DataContext as PaneGroup);

    void Tool_Tapped(object? sender, TappedEventArgs e) => Pane?.OpenCommand.Execute((sender as Control)?.DataContext as ToolItem);

    void SearchBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Pane is not { } pane) return;
        if (e.Key == Key.Escape && pane.Search.Length > 0) pane.Search = "";
        else if (e.Key == Key.Down && pane.Rows.Count > 0)
        {
            List.SelectedIndex = Math.Max(0, pane.Rows.IndexOf(pane.Rows.FirstOrDefault(r => r is ToolItem) ?? pane.Rows[0]));
            List.ContainerFromIndex(List.SelectedIndex)?.Focus(NavigationMethod.Directional);
        }
        else return;
        e.Handled = true;
    }

    void List_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Pane is not { } pane || !ShortcutKeys.Matches(AppShortcuts.SidebarOpen, e)) return;
        switch (List.SelectedItem)
        {
            case ToolItem tool: pane.OpenCommand.Execute(tool); break;
            case PaneGroup group: pane.ToggleCommand.Execute(group); break;
            default: return;
        }
        e.Handled = true;
    }
}
