using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The Remote hosts pane. Chevron (or Right / Left): expand or collapse; double-click or Enter: a host's first action (else its
/// editor); right click: the row's (or the selection's) actions; drag hosts or folders onto a folder to move them, or onto the top edge
/// of a row to place them in front of it. Reachability is checked when the pane is shown (results older than
/// <see cref="HostsViewModel.ReachTtl"/> only).
/// </summary>
public partial class HostsPaneView : UserControl
{
    /// <summary>Over a folder, the pointer within this many pixels of its top edge places in front of it; further down moves into it.</summary>
    const double BeforeEdge = 6;

    static readonly DataFormat<HostNode[]> NodesFormat = DataFormat.CreateInProcessFormat<HostNode[]>("PostFree.HostNodes");
    PointerPressedEventArgs? _press;
    Point _pressAt;
    HostNode? _pressNode;
    ListBoxItem? _dropTarget;
    HostsViewModel? _bound;
    bool _attached;

    public HostsPaneView()
    {
        InitializeComponent();
        List.AddHandler(KeyDownEvent, List_KeyDown, RoutingStrategies.Tunnel);
        List.DoubleTapped += (_, e) => { if (Node(e.Source) is { } n) _ = Vm?.ActivateCommand.ExecuteAsync(n); };
        List.ContextRequested += List_ContextRequested;
        List.SelectionChanged += (_, _) => { if (Vm is { } vm) vm.Selection = [.. List.SelectedItems?.OfType<HostNode>() ?? []]; };
        List.AddHandler(PointerPressedEvent, List_PointerPressed, RoutingStrategies.Tunnel);
        List.AddHandler(PointerMovedEvent, List_PointerMoved, RoutingStrategies.Tunnel);
        List.AddHandler(PointerReleasedEvent, (_, _) => _press = null, RoutingStrategies.Tunnel);
        List.AddHandler(DragDrop.DragOverEvent, List_DragOver);
        List.AddHandler(DragDrop.DragLeaveEvent, (_, _) => ShowDrop(null, into: false));
        List.AddHandler(DragDrop.DropEvent, List_Drop);
        HostMenus.FillOnOpening(SnippetsButton, SnippetEntries);
        HostMenus.FillOnOpening(OrganizeButton, () => Vm is { } vm ? HostMenus.OrganizeItems(vm, vm.SelectedHosts()) : []);
        DataContextChanged += (_, _) => Bind();
        AttachedToVisualTree += (_, _) => { _attached = true; Bind(); };
        DetachedFromVisualTree += (_, _) => { _attached = false; Bind(); };
    }

    HostsViewModel? Vm => DataContext as HostsViewModel;

    /// <summary>The view-model of the pane on screen: checks reachability once shown, and hands the selection back after a rebuild.</summary>
    void Bind()
    {
        var next = _attached ? Vm : null;
        if (next == _bound) return;
        if (_bound is not null)
        {
            _bound.SelectionRestored -= RestoreSelection;
            _bound.IsPaneShown = false;
        }
        _bound = next;
        if (next is null) return;
        next.SelectionRestored += RestoreSelection;
        next.IsPaneShown = true;
        next.CheckReachability();
    }

    void RestoreSelection(IReadOnlyList<int> rows)
    {
        List.Selection.BeginBatchUpdate();
        List.Selection.Clear();
        foreach (var i in rows) List.Selection.Select(i);
        List.Selection.EndBatchUpdate();
    }

    static ListBoxItem? Container(object? source) => (source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);

    static HostNode? Node(object? source) => Container(source)?.DataContext as HostNode;

    void Chevron_Tapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is HostNode node) Vm?.ToggleCommand.Execute(node);
        e.Handled = true;
    }

    void List_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || List.SelectedItem is not HostNode node) return;
        if (ShortcutKeys.Matches(AppShortcuts.SidebarOpen, e)) _ = vm.ActivateCommand.ExecuteAsync(node);
        else if (e.Key == Key.Right && node is { CanExpand: true, IsExpanded: false } || e.Key == Key.Left && node is { CanExpand: true, IsExpanded: true }) vm.ToggleCommand.Execute(node);
        else if (e.Key == Key.Left && node.Parent is { } parent) // as tree views do: Left on a leaf or a collapsed folder goes to its folder
        {
            vm.Selected = parent;
            List.ScrollIntoView(parent);
        }
        else if (e.Key == Key.F2 && node.IsEditable) _ = vm.RenameCommand.ExecuteAsync(node);
        else if (e.Key == Key.Delete && node.IsEditable) _ = vm.DeleteCommand.ExecuteAsync(node);
        else if (e.Key == Key.D && e.KeyModifiers == KeyModifiers.Control && node.IsHost) _ = vm.DuplicateCommand.ExecuteAsync(node);
        else return;
        e.Handled = true;
    }

    // ---- Menus ----

    void List_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var node = Node(e.Source);
        if (node is not null && !List.SelectedItems!.Contains(node)) vm.Selected = node;
        HostMenus.Context(vm, node, node is null ? [] : vm.SelectedHosts(), vm.Selection.Count > 1).Open(List);
        e.Handled = true;
    }

    /// <summary>
    /// The Snippets button's menu: the snippets in their folders (each: run in the active terminal, on the selection, edit, delete;
    /// each folder: New snippet here), then New.
    /// </summary>
    IEnumerable<Control> SnippetEntries()
    {
        if (Vm is not { } vm) return [];
        var hosts = vm.SelectedHosts().Count;
        List<Control> entries = HostMenus.SnippetTree(vm.Snippets, s =>
        {
            var item = new MenuItem { Header = s.Name, Icon = HostMenus.Icon(Symbol.CodeBlock) };
            ToolTip.SetTip(item, s.Description is { } d ? s.Command + "\n\n" + d : s.Command);
            item.Items.Add(HostMenus.Item("Run in the active terminal", "WindowConsole", vm.RunSnippetCommand, s));
            if (hosts > 0) item.Items.Add(HostMenus.Item(hosts == 1 ? "Run on the selected host…" : $"Run on the {hosts} selected hosts…", "ServerMultiple", vm.BroadcastToSelectionCommand, s));
            item.Items.Add(new Separator());
            item.Items.Add(HostMenus.Item("Edit…", "Edit", vm.EditSnippetCommand, s));
            item.Items.Add(HostMenus.Item("Delete…", "Delete", vm.DeleteSnippetCommand, s));
            return item;
        }, folder => [HostMenus.Item("New snippet here…", "Add", vm.NewSnippetInCommand, folder)]);
        if (entries.Count > 0) entries.Add(new Separator());
        entries.Add(HostMenus.Item("New snippet…", "Add", vm.NewSnippetCommand, null));
        if (vm.Snippets.Count > 0) entries.Add(HostMenus.Item("Export snippets…", "FolderZip", vm.ExportSnippetsCommand, null));
        return entries;
    }

    // ---- Drag hosts and folders onto a folder, or in front of a row ----

    void List_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _press = null;
        if (!e.GetCurrentPoint(List).Properties.IsLeftButtonPressed || Node(e.Source) is not { IsEditable: true } node) return;
        (_press, _pressAt, _pressNode) = (e, e.GetPosition(List), node);
    }

    async void List_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || Vm is not { } vm) return;
        var delta = e.GetPosition(List) - _pressAt;
        if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
        _press = null;
        // The selection when the drag starts on it; otherwise the row under the pointer, whatever the list has selected so far.
        var nodes = vm.Selection.Contains(_pressNode!) ? vm.Selection.Where(n => n.IsEditable).ToArray() : [_pressNode!];
        if (nodes.Length == 0) return;
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(NodesFormat, nodes));
        try { await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move); }
        finally { ShowDrop(null, into: false); }
    }

    /// <summary>
    /// Where a drop would land: empty space is the top level (no row to mark); the top edge of a folder or anywhere on a host places
    /// in front of it; the rest of a folder moves into it. Favourites adds to favourites; Recent takes nothing.
    /// </summary>
    static (ListBoxItem? Item, HostNode? Target, bool Before)? DropAt(DragEventArgs e)
    {
        if (e.DataTransfer.TryGetValue(NodesFormat) is not { } dragged) return null;
        var item = Container(e.Source);
        if (item?.DataContext is not HostNode target) return (null, null, false);
        if (target.Section == "recent" || dragged.Contains(target)) return null;
        if (target.Section is not null) return (item, target, false);
        return (item, target, target.IsHost || e.GetPosition(item).Y < BeforeEdge);
    }

    void List_DragOver(object? sender, DragEventArgs e)
    {
        var drop = DropAt(e);
        e.DragEffects = drop is null ? DragDropEffects.None : DragDropEffects.Move;
        ShowDrop(drop?.Item, into: drop is { Before: false });
        e.Handled = true;
    }

    void List_Drop(object? sender, DragEventArgs e)
    {
        var drop = DropAt(e);
        ShowDrop(null, into: false);
        if (Vm is not { } vm || drop is not { } d || e.DataTransfer.TryGetValue(NodesFormat) is not { } dragged) return;
        _ = vm.DropOnto(dragged, d.Target, d.Before);
        e.Handled = true;
    }

    /// <summary>Drop indicator: an accent line on top of the row ("before") or an accent outline on it ("into").</summary>
    void ShowDrop(ListBoxItem? item, bool into)
    {
        if (_dropTarget is not null)
        {
            _dropTarget.Classes.Remove("dropBefore");
            _dropTarget.Classes.Remove("dropInto");
        }
        _dropTarget = item;
        item?.Classes.Add(into ? "dropInto" : "dropBefore");
    }
}
