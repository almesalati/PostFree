using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Tree interaction glue: click-to-open, inline rename focus, keyboard shortcuts and drag/drop.</summary>
public partial class SidebarView : UserControl
{
    Point _dragStart;
    TreeNodeViewModel? _dragNode;

    public SidebarView() => InitializeComponent();

    WorkspaceViewModel? Workspace => (DataContext as MainViewModel)?.Workspace;

    void Node_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is TreeNodeViewModel { IsEditing: false } node) node.OpenCommand.Execute(null);
    }

    void RenameBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) return;
        var box = (TextBox)sender;
        box.Dispatcher.BeginInvoke(() => { box.Focus(); box.SelectAll(); });
    }

    void RenameBox_LostFocus(object sender, RoutedEventArgs e) =>
        ((sender as FrameworkElement)?.DataContext as TreeNodeViewModel)?.CommitRenameCommand.Execute(null);

    void Tree_KeyDown(object sender, KeyEventArgs e)
    {
        if (Tree.SelectedItem is not TreeNodeViewModel { IsEditing: false } node) return;
        if (e.Key == Key.F2) node.BeginRenameCommand.Execute(null);
        else if (e.Key == Key.Delete) node.DeleteCommand.Execute(null);
        else if (e.Key == Key.Enter) node.OpenCommand.Execute(null);
        else return;
        e.Handled = true;
    }

    // ---- Drag / drop ----

    void Tree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(null);
        _dragNode = ContainerFrom(e.OriginalSource)?.DataContext as TreeNodeViewModel;
    }

    void Tree_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragNode is null or { IsEditing: true }) return;
        var delta = e.GetPosition(null) - _dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        var node = _dragNode;
        _dragNode = null;
        DragDrop.DoDragDrop(Tree, node, DragDropEffects.Move);
    }

    void Tree_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(TreeNodeViewModel)) && ContainerFrom(e.OriginalSource) is not null
            ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    void Tree_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(TreeNodeViewModel)) is not TreeNodeViewModel source
            || ContainerFrom(e.OriginalSource) is not { DataContext: TreeNodeViewModel target } container)
            return;
        // Top edge of a folder row = "place before"; anywhere else on a folder = "move into".
        var before = e.GetPosition(container).Y < 6;
        Workspace?.Drop(source.Item, target.Item, before);
    }

    static TreeViewItem? ContainerFrom(object source)
    {
        for (var d = source as DependencyObject; d is not null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is TreeViewItem item) return item;
        return null;
    }
}
