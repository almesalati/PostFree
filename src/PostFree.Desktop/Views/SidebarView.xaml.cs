using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Sidebar glue: click-to-open, inline rename focus, tree keyboard (Shortcuts.Sidebar.cs), drag/drop, section resizing,
/// and Ctrl+Shift+F on the window.
/// </summary>
public partial class SidebarView : UserControl
{
    Point _dragStart;
    TreeNodeViewModel? _dragNode;
    SidebarViewModel? _sidebar;
    Window? _window;
    readonly KeyBinding _focusSearch;

    public SidebarView()
    {
        InitializeComponent();
        _focusSearch = new KeyBinding(new RelayCommand(FocusSearch), Key.F, ModifierKeys.Control | ModifierKeys.Shift);
        Loaded += (_, _) =>
        {
            _window = Window.GetWindow(this);
            if (_window is not null && !_window.InputBindings.Contains(_focusSearch)) _window.InputBindings.Add(_focusSearch);
        };
        Unloaded += (_, _) => _window?.InputBindings.Remove(_focusSearch);
        DataContextChanged += (_, _) => Watch();
    }

    MainViewModel? Main => DataContext as MainViewModel;
    WorkspaceViewModel? Workspace => Main?.Workspace;

    /// <summary>Follows workspace switches so reveal requests reach this view.</summary>
    void Watch()
    {
        if (Main is { } main)
        {
            main.PropertyChanged -= OnMainChanged;
            main.PropertyChanged += OnMainChanged;
        }
        Attach();
    }

    void OnMainChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Workspace)) Attach();
    }

    void Attach()
    {
        if (_sidebar is not null) _sidebar.RevealRequested -= Reveal;
        _sidebar = Workspace?.Sidebar;
        if (_sidebar is not null) _sidebar.RevealRequested += Reveal;
    }

    public void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    /// <summary>Scrolls the row into view and puts keyboard focus on it (after the list has laid out the new rows).</summary>
    void Reveal(TreeNodeViewModel node)
    {
        Tree.ScrollIntoView(node);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            Tree.SelectedItem = node;
            if (!node.IsEditing && Tree.ItemContainerGenerator.ContainerFromItem(node) is ListBoxItem item) item.Focus();
        });
    }

    void Select(TreeNodeViewModel? node)
    {
        if (node is null) return;
        Tree.SelectedItem = node;
        Reveal(node);
    }

    // ---- Mouse ----

    /// <summary>Click a request: open it. Click a folder: expand/collapse (double-click also opens its settings).</summary>
    void Node_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not TreeNodeViewModel { IsEditing: false } node) return;
        if (node.IsFolder) node.IsExpanded = !node.IsExpanded;
        else node.OpenCommand.Execute(null);
    }

    void Environment_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is SidebarEnvironment { IsEditing: false } env) env.EditCommand.Execute(null);
    }

    void History_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) =>
        _sidebar?.OpenHistoryCommand.Execute(((FrameworkElement)sender).DataContext as SidebarHistoryEntry);

    void Monitor_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) =>
        _sidebar?.OpenMonitorCommand.Execute(((FrameworkElement)sender).DataContext as SidebarMonitor);

    /// <summary>Toolbar drop-down buttons (New, Sort, Filter) open their ContextMenu under the button.</summary>
    void OpenMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        _sidebar?.ClearFiltersCommand.Execute(null);
        if (Workspace is { } ws) ws.SearchText = "";
    }

    // ---- Rename ----

    void RenameBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true) return;
        var box = (TextBox)sender;
        box.Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { box.Focus(); box.SelectAll(); });
    }

    void RenameBox_LostFocus(object sender, RoutedEventArgs e) =>
        ((sender as FrameworkElement)?.DataContext as TreeNodeViewModel)?.CommitRenameCommand.Execute(null);

    void EnvironmentRename_LostFocus(object sender, RoutedEventArgs e) =>
        ((sender as FrameworkElement)?.DataContext as SidebarEnvironment)?.CommitRenameCommand.Execute(null);

    // ---- Keyboard (listed in Shortcuts.Sidebar.cs) ----

    void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Workspace is { SearchText.Length: > 0 } ws)
        {
            ws.SearchText = "";
            e.Handled = true;
        }
        else if (e.Key == Key.Down && Tree.Items.Count > 0)
        {
            Select(Tree.SelectedItem as TreeNodeViewModel ?? (TreeNodeViewModel)Tree.Items[0]!);
            e.Handled = true;
        }
    }

    void Tree_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Workspace is not { } ws || _sidebar is not { } sidebar) return;
        if (Tree.SelectedItem is not TreeNodeViewModel node)
        {
            if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control) sidebar.Paste(null);
            return;
        }
        if (node.IsEditing || e.OriginalSource is TextBox) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        switch (key, mods)
        {
            case (Key.Enter, ModifierKeys.None): node.OpenCommand.Execute(null); break;
            case (Key.Enter, ModifierKeys.Control) when node.IsRequest: node.SendCommand.Execute(null); break;
            case (Key.F2, ModifierKeys.None): node.BeginRenameCommand.Execute(null); break;
            case (Key.Delete, ModifierKeys.None): node.DeleteCommand.Execute(null); break;
            case (Key.D, ModifierKeys.Control): node.DuplicateCommand.Execute(null); break;
            case (Key.C, ModifierKeys.Control): sidebar.Copy(node); break;
            case (Key.V, ModifierKeys.Control): sidebar.Paste(node); break;
            case (Key.Up or Key.Down, ModifierKeys.Alt):
                ws.MoveSibling(node.Item, key == Key.Up ? -1 : 1);
                _ = sidebar.RevealAsync(node.Item);
                break;
            case (Key.Right, ModifierKeys.None) when node.IsFolder:
                if (!node.IsExpanded) node.IsExpanded = true;
                else if (Next(node) is { } child && child.Depth > node.Depth) Select(child);
                break;
            case (Key.Left, ModifierKeys.None):
                if (node.IsFolder && node.IsExpanded) node.IsExpanded = false;
                else if (node.Item.Parent is { } parent) Select(ws.FindNode(parent));
                break;
            case (Key.Multiply, _):
            case (Key.D8, ModifierKeys.Shift):
                sidebar.SetExpanded(node, true);
                break;
            case (Key.Escape, ModifierKeys.None) when ws.SearchText.Length > 0: ws.SearchText = ""; break;
            default: return;
        }
        e.Handled = true;
    }

    TreeNodeViewModel? Next(TreeNodeViewModel node) =>
        Tree.Items.IndexOf(node) is var i and >= 0 && i + 1 < Tree.Items.Count ? Tree.Items[i + 1] as TreeNodeViewModel : null;

    void EnvironmentList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (EnvironmentList.SelectedItem is not SidebarEnvironment { IsEditing: false } env || e.OriginalSource is TextBox) return;
        switch (e.Key, Keyboard.Modifiers)
        {
            case (Key.Enter, ModifierKeys.None): env.EditCommand.Execute(null); break;
            case (Key.F2, ModifierKeys.None): env.BeginRenameCommand.Execute(null); break;
            case (Key.Delete, ModifierKeys.None): env.DeleteCommand.Execute(null); break;
            case (Key.D, ModifierKeys.Control): env.DuplicateCommand.Execute(null); break;
            default: return;
        }
        e.Handled = true;
    }

    // ---- Section resizing ----

    void SectionGrip_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is SidebarSection section)
            section.Height = Math.Clamp(section.Height - e.VerticalChange, 40, 600);
    }

    void SectionGrip_DragCompleted(object sender, DragCompletedEventArgs e) => (((FrameworkElement)sender).Tag as SidebarSection)?.Save();

    // ---- Drag / drop ----

    void Tree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(null);
        _dragNode = ContainerFrom(e.OriginalSource)?.DataContext as TreeNodeViewModel;
        if (e.ClickCount == 2 && _dragNode is { IsFolder: true, IsEditing: false } folder) folder.OpenCommand.Execute(null);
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

    static ListBoxItem? ContainerFrom(object source)
    {
        for (var d = source as DependencyObject; d is not null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ListBoxItem item) return item;
        return null;
    }
}
