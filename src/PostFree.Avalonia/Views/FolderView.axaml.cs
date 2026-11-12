using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class FolderView : UserControl
{
    public FolderView() => InitializeComponent();

    void MoreButton_Click(object? sender, RoutedEventArgs e) => OpenMenu(MoreButton, PlacementMode.BottomEdgeAlignedRight);

    /// <summary>Right-click: the menu at the pointer; the context-menu key or Shift+F10: under the More button.</summary>
    void Header_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.TryGetPosition(Header, out _)) OpenMenu(Header, PlacementMode.Pointer);
        else OpenMenu(MoreButton, PlacementMode.BottomEdgeAlignedRight);
        e.Handled = true;
    }

    /// <summary>The sidebar row's menu (NodeMenus.axaml) on this collection's or folder's node: the same entries and commands.</summary>
    internal ContextMenu? OpenMenu(Control target, PlacementMode placement)
    {
        if (DataContext is not FolderTabViewModel { Node: { } node } tab
            || !this.TryFindResource(tab.IsCollection ? "CollectionMenu" : "FolderMenu", out var resource) || resource is not ContextMenu menu) return null;
        menu.DataContext = node;
        menu.Placement = placement;
        menu.Open(target);
        return menu;
    }
}
