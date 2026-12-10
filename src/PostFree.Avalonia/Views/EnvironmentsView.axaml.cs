using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class EnvironmentsView : UserControl
{
    public EnvironmentsView() => InitializeComponent();

    /// <summary>Overview: double-click a row to edit the environment (not on its buttons, which act themselves).</summary>
    void HomeList_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual v && v.FindAncestorOfType<Button>(includeSelf: true) is null
            && v.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is EnvironmentHomeRow row && DataContext is EnvironmentsTabViewModel tab)
            tab.Edit(row.Env);
    }

    /// <summary>Right-click (or the context-menu key / Shift+F10) on an overview or list row: the environment's menu.</summary>
    void List_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { } row || DataContext is not EnvironmentsTabViewModel tab
            || (row.DataContext switch { EnvironmentHomeRow home => home.Env, EnvironmentViewModel env => env, _ => null }) is not { } target
            || !this.TryFindResource("EnvironmentMenu", out var resource) || resource is not ContextMenu menu) return;
        menu.DataContext = new EnvironmentActions(tab, target);
        menu.Placement = e.TryGetPosition(row, out _) ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedLeft;
        menu.Open(row);
        e.Handled = true;
    }
}
