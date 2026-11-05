using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Core.Ssh;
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
        SnippetsMenu.Opening += (_, _) => FillSnippets();
        OrganizeMenu.Opening += (_, _) => FillOrganize();
        DataContextChanged += (_, _) => Bind();
        AttachedToVisualTree += (_, _) => { _attached = true; Bind(); };
        DetachedFromVisualTree += (_, _) => { _attached = false; Bind(); };
    }

    HostsViewModel? Vm => DataContext as HostsViewModel;

    MenuFlyout SnippetsMenu => (MenuFlyout)SnippetsButton.Flyout!;

    MenuFlyout OrganizeMenu => (MenuFlyout)OrganizeButton.Flyout!;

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
        else if (e.Key == Key.F2 && node.IsEditable) _ = vm.RenameCommand.ExecuteAsync(node);
        else if (e.Key == Key.Delete && node.IsEditable) _ = vm.DeleteCommand.ExecuteAsync(node);
        else if (e.Key == Key.D && e.KeyModifiers == KeyModifiers.Control && node.IsHost) _ = vm.DuplicateCommand.ExecuteAsync(node);
        else return;
        e.Handled = true;
    }

    // ---- Menus ----

    static SymbolIcon Icon(Symbol symbol) => new() { Symbol = symbol, FontSize = 16 };

    static MenuItem Item(string header, string icon, ICommand command, object? parameter) => new()
    {
        Header = header, Command = command, CommandParameter = parameter,
        Icon = Icon(Enum.TryParse<Symbol>(icon, out var s) ? s : Symbol.Circle),
    };

    static void AddSeparator(ItemCollection items)
    {
        if (items.Count > 0 && items[^1] is not Separator) items.Add(new Separator());
    }

    void List_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var node = Node(e.Source);
        if (node is not null && !List.SelectedItems!.Contains(node)) vm.Selected = node;
        var menu = new ContextMenu();
        var items = menu.Items;
        // Null means the row's node, so a command typed for something else (a snippet) goes through Item directly: a wrong parameter type throws when the menu opens.
        void Add(string header, string icon, ICommand command, object? parameter = null) => items.Add(Item(header, icon, command, parameter ?? node));

        var hosts = node is null ? [] : vm.SelectedHosts();
        var several = vm.Selection.Count > 1;
        if (node?.Host is { } host && hosts.Count <= 1)
        {
            // First what you do with the host (registered by the features that open sessions), then the host itself, then where it goes.
            foreach (var action in HostActions.For(host)) Add(action.Title, action.Icon, vm.RunActionCommand, new HostActionRef(action, host));
            if (host.Tunnels.Count > 0) items.Add(TunnelsMenu(vm, host));
            AddSeparator(items);
            Add("Edit…", "Edit", vm.EditCommand);
            Add("Duplicate", "DocumentCopy", vm.DuplicateCommand);
            Add("Test connection", "PlugConnected", vm.TestCommand);
            Add(vm.IsFavorite(host) ? "Remove from favourites" : "Add to favourites", "Star", vm.ToggleFavoriteCommand);
            AddSeparator(items);
            if (host.Protocols.Ssh)
            {
                items.Add(Item("Run a command…", "ServerMultiple", vm.BroadcastToSelectionCommand, null));
                Add("Run playbook on this host…", "Play", vm.RunPlaybookCommand, null);
            }
            items.Add(OrganizeSubmenu(vm, hosts));
            var copy = new MenuItem { Header = "Copy", Icon = Icon(Symbol.Copy) };
            copy.Items.Add(Item("Address", "Copy", vm.CopyAddressCommand, node));
            copy.Items.Add(Item("ssh command", "WindowConsole", vm.CopySshCommandCommand, node));
            items.Add(copy);
            AddSeparator(items);
            Add("Rename…", "Rename", vm.RenameCommand);
            Add("Forget host key", "Key", vm.ForgetHostKeyCommand);
            Add("Delete…", "Delete", vm.DeleteCommand);
            menu.Open(List);
            e.Handled = true;
            return;
        }
        if (!several && node?.Kind != HostNodeKind.Host)
        {
            Add(node?.Kind == HostNodeKind.Group ? "New host here…" : "New host…", "Add", vm.NewHostCommand);
            Add(node?.Kind == HostNodeKind.Group ? "New folder here…" : "New folder…", "FolderAdd", vm.NewGroupCommand);
            if (node?.Kind != HostNodeKind.Section) Add("Sort by name", "ArrowSort", vm.SortFolderCommand);
        }
        if (hosts.Count > 0)
        {
            AddSeparator(items);
            var count = $" ({hosts.Count} hosts)";
            if (hosts.Count > 1) Add("Open terminals" + count, "WindowConsole", vm.OpenTerminalsForSelectionCommand, null);
            if (hosts.Any(h => h.Protocols.Ssh))
            {
                items.Add(Item("Run a command…" + (hosts.Count > 1 ? count : ""), "ServerMultiple", vm.BroadcastToSelectionCommand, null));
                Add("Run playbook on these hosts…", "Play", vm.RunPlaybookCommand, null);
            }
            items.Add(OrganizeSubmenu(vm, hosts));
        }
        if (node?.IsEditable == true)
        {
            AddSeparator(items);
            if (!several) Add("Rename…", "Rename", vm.RenameCommand);
            Add(several ? $"Delete {vm.Selection.Count} items…" : "Delete…", "Delete", vm.DeleteCommand);
        }
        menu.Open(List);
        e.Handled = true;
    }

    static MenuItem TunnelsMenu(HostsViewModel vm, HostModel host)
    {
        var tunnels = new MenuItem { Header = "Tunnels", Icon = Icon(Symbol.ArrowSwap) };
        foreach (var t in host.Tunnels)
        {
            var running = vm.Running(host, t) is not null;
            tunnels.Items.Add(new MenuItem
            {
                Header = (running ? "Stop " : "Start ") + (t.Name is { } n ? $"{n} ({t.Summary})" : t.Summary),
                Command = vm.ToggleTunnelCommand, CommandParameter = new HostTunnelRef(host, t),
                Icon = Icon(running ? Symbol.Stop : Symbol.Play),
            });
        }
        return tunnels;
    }

    static MenuItem OrganizeSubmenu(HostsViewModel vm, IReadOnlyList<HostModel> hosts)
    {
        var organize = new MenuItem { Header = "Organize", Icon = Icon(Symbol.Tag) };
        foreach (var item in OrganizeItems(vm, hosts)) organize.Items.Add(item);
        return organize;
    }

    /// <summary>What applies to many hosts at once: labels, environment, folder, sign-in (the row's submenu, the card's button).</summary>
    static IEnumerable<MenuItem> OrganizeItems(HostsViewModel vm, IReadOnlyList<HostModel> hosts)
    {
        yield return Item("Add labels…", "Tag", vm.AddLabelCommand, null);
        var labels = hosts.SelectMany(h => h.Labels).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (labels.Count > 0)
        {
            var remove = new MenuItem { Header = "Remove label", Icon = Icon(Symbol.TagDismiss) };
            foreach (var l in labels) remove.Items.Add(new MenuItem { Header = l, Command = vm.RemoveLabelCommand, CommandParameter = l });
            yield return remove;
        }
        var env = new MenuItem { Header = "Environment", Icon = Icon(Symbol.Globe) };
        foreach (var name in vm.EnvironmentNames) env.Items.Add(new MenuItem { Header = name, Command = vm.SetEnvironmentCommand, CommandParameter = name });
        env.Items.Add(new Separator());
        env.Items.Add(new MenuItem { Header = "Other…", Command = vm.SetEnvironmentCommand, CommandParameter = null });
        env.Items.Add(new MenuItem { Header = "None", Command = vm.SetEnvironmentCommand, CommandParameter = "" });
        yield return env;
        var move = new MenuItem { Header = "Move to", Icon = Icon(Symbol.FolderOpen) };
        move.Items.Add(new MenuItem { Header = "New folder…", Command = vm.MoveToNewFolderCommand, Icon = Icon(Symbol.FolderAdd) });
        move.Items.Add(new Separator());
        move.Items.Add(new MenuItem { Header = "(top level)", Command = vm.MoveToCommand, CommandParameter = null });
        foreach (var g in vm.Tree.AllGroups()) move.Items.Add(new MenuItem { Header = g.DisplayPath, Command = vm.MoveToCommand, CommandParameter = g });
        yield return move;
        if (hosts.Any(h => h.Protocols.Ssh)) yield return Item("Sign-in and jump host…", "Key", vm.EditSignInCommand, null);
    }

    void FillOrganize()
    {
        if (Vm is not { } vm) return;
        OrganizeMenu.Items.Clear();
        foreach (var item in OrganizeItems(vm, vm.SelectedHosts())) OrganizeMenu.Items.Add(item);
    }

    /// <summary>The Snippets button's menu: each snippet (run in the active terminal, on the selection, edit, delete), then New.</summary>
    void FillSnippets()
    {
        if (Vm is not { } vm) return;
        SnippetsMenu.Items.Clear();
        var hosts = vm.SelectedHosts().Count;
        foreach (var s in vm.Snippets)
        {
            var item = new MenuItem { Header = s.Name, Icon = Icon(Symbol.CodeBlock) };
            ToolTip.SetTip(item, s.Description is { } d ? $"{s.Command}\n\n{d}" : s.Command);
            item.Items.Add(Item("Run in the active terminal", "WindowConsole", vm.RunSnippetCommand, s));
            if (hosts > 0) item.Items.Add(Item(hosts == 1 ? "Run on the selected host…" : $"Run on the {hosts} selected hosts…", "ServerMultiple", vm.BroadcastToSelectionCommand, s));
            item.Items.Add(new Separator());
            item.Items.Add(Item("Edit…", "Edit", vm.EditSnippetCommand, s));
            item.Items.Add(Item("Delete…", "Delete", vm.DeleteSnippetCommand, s));
            SnippetsMenu.Items.Add(item);
        }
        if (SnippetsMenu.Items.Count > 0) SnippetsMenu.Items.Add(new Separator());
        SnippetsMenu.Items.Add(Item("New snippet…", "Add", vm.NewSnippetCommand, null));
    }

    /// <summary>A label chip's colour (one of the eight palette slots), saved in hosts/labels.json.</summary>
    void Chip_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is not { } vm || (sender as Control)?.DataContext is not FilterChip chip) return;
        var menu = new ContextMenu();
        menu.Items.Add(Item($"Run a command on the {chip.Count} host{(chip.Count == 1 ? "" : "s")} {(chip.IsEnvironment ? "in" : "labelled")} {chip.Name}…", "ServerMultiple", vm.BroadcastToChipCommand, chip));
        if (chip.IsEnvironment)
        {
            menu.Open(sender as Control);
            e.Handled = true;
            return;
        }
        menu.Items.Add(new Separator());
        for (var slot = 1; slot <= 8; slot++)
        {
            var dot = new TextBlock { Text = "●", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            Converters.ThemeBrush.SetForeground(dot, $"ChartSeries{slot}Brush");
            var s = slot;
            var item = new MenuItem { Header = $"Colour {slot}", Icon = dot };
            item.Click += (_, _) => _ = vm.SetLabelColorAsync(chip.Name, s);
            menu.Items.Add(item);
        }
        menu.Open(sender as Control);
        e.Handled = true;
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
