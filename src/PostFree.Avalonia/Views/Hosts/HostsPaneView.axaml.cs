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
/// editor); right click: the row's (or the selection's) actions; drag hosts or folders onto a folder to move them. Reachability is
/// checked when the pane is shown (results older than <see cref="HostsViewModel.ReachTtl"/> only).
/// </summary>
public partial class HostsPaneView : UserControl
{
    static readonly DataFormat<HostNode[]> NodesFormat = DataFormat.CreateInProcessFormat<HostNode[]>("PostFree.HostNodes");
    PointerPressedEventArgs? _press;
    Point _pressAt;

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
        List.AddHandler(DragDrop.DropEvent, List_Drop);
        SnippetsMenu.Opening += (_, _) => FillSnippets();
        DataContextChanged += (_, _) => Vm?.CheckReachability();
        AttachedToVisualTree += (_, _) => Vm?.CheckReachability();
    }

    HostsViewModel? Vm => DataContext as HostsViewModel;

    MenuFlyout SnippetsMenu => (MenuFlyout)SnippetsButton.Flyout!;

    static HostNode? Node(object? source) => ((source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true))?.DataContext as HostNode;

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

    // ---- Context menu ----

    static MenuItem Item(string header, string icon, ICommand command, object? parameter) => new()
    {
        Header = header, Command = command, CommandParameter = parameter,
        Icon = new SymbolIcon { Symbol = Enum.TryParse<Symbol>(icon, out var s) ? s : Symbol.Circle, FontSize = 16 },
    };

    void List_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var node = Node(e.Source);
        if (node is not null && !List.SelectedItems!.Contains(node)) vm.Selected = node;
        var menu = new ContextMenu();
        void Add(string header, string icon, ICommand command, object? parameter = null) => menu.Items.Add(Item(header, icon, command, parameter ?? node));
        void Sep() { if (menu.Items.Count > 0 && menu.Items[^1] is not Separator) menu.Items.Add(new Separator()); }

        var hosts = vm.SelectedHosts();
        if (node?.Host is { } host && hosts.Count <= 1)
        {
            // Registered by the features that open sessions (shell, files, remote desktop); none registered: none shown.
            foreach (var action in HostActions.For(host)) Add(action.Title, action.Icon, vm.RunActionCommand, new HostActionRef(action, host));
            if (host.Tunnels.Count > 0)
            {
                var tunnels = new MenuItem { Header = "Tunnels", Icon = new SymbolIcon { Symbol = Symbol.ArrowSwap, FontSize = 16 } };
                foreach (var t in host.Tunnels)
                {
                    var running = vm.Running(host, t) is not null;
                    tunnels.Items.Add(new MenuItem
                    {
                        Header = (running ? "Stop " : "Start ") + (t.Name is { } n ? $"{n} ({t.Summary})" : t.Summary),
                        Command = vm.ToggleTunnelCommand, CommandParameter = new HostTunnelRef(host, t),
                        Icon = new SymbolIcon { Symbol = running ? Symbol.Stop : Symbol.Play, FontSize = 16 },
                    });
                }
                menu.Items.Add(tunnels);
            }
            Sep();
            Add("Test connection", "PlugConnected", vm.TestCommand);
            Add(vm.IsFavorite(host) ? "Remove from favourites" : "Add to favourites", "Star", vm.ToggleFavoriteCommand);
            Add("Copy address", "Copy", vm.CopyAddressCommand);
            Add("Copy ssh command", "WindowConsole", vm.CopySshCommandCommand);
            Add("Forget host key", "Key", vm.ForgetHostKeyCommand);
            Sep();
            Add("Edit…", "Edit", vm.EditCommand);
            Add("Duplicate", "DocumentCopy", vm.DuplicateCommand);
        }
        if (hosts.Count > 0) BulkItems(menu, vm, hosts);
        if (node?.IsEditable == true)
        {
            Sep();
            if (vm.Selection.Count <= 1) Add("Rename…", "Rename", vm.RenameCommand);
            Add(vm.Selection.Count > 1 ? $"Delete {vm.Selection.Count} items…" : "Delete…", "Delete", vm.DeleteCommand);
        }
        Sep();
        Add("New host…", "Add", vm.NewHostCommand);
        Add("New folder…", "FolderAdd", vm.NewGroupCommand, node?.Kind == HostNodeKind.Group ? node : null);
        menu.Open(List);
        e.Handled = true;
    }

    /// <summary>The Snippets button's menu: each snippet (run in the active terminal, on the selection, edit, delete), then New.</summary>
    void FillSnippets()
    {
        if (Vm is not { } vm) return;
        SnippetsMenu.Items.Clear();
        var hosts = vm.SelectedHosts().Count;
        foreach (var s in vm.Snippets)
        {
            var item = new MenuItem { Header = s.Name, Icon = new SymbolIcon { Symbol = Symbol.CodeBlock, FontSize = 16 } };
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

    /// <summary>Terminals and a broadcast for the selection, then labels, environment and folder (a folder's hosts included).</summary>
    static void BulkItems(ContextMenu menu, HostsViewModel vm, IReadOnlyList<HostModel> hosts)
    {
        if (menu.Items.Count > 0 && menu.Items[^1] is not Separator) menu.Items.Add(new Separator());
        var count = hosts.Count == 1 ? "" : $" ({hosts.Count} hosts)";
        if (hosts.Count > 1) menu.Items.Add(Item($"Open terminals{count}", "WindowConsole", vm.OpenTerminalsForSelectionCommand, null));
        menu.Items.Add(Item("Run a command…" + count, "ServerMultiple", vm.BroadcastToSelectionCommand, null));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Add labels…" + count, "Tag", vm.AddLabelCommand, null));
        var labels = hosts.SelectMany(h => h.Labels).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (labels.Count > 0)
        {
            var remove = new MenuItem { Header = "Remove label", Icon = new SymbolIcon { Symbol = Symbol.Tag, FontSize = 16 } };
            foreach (var l in labels) remove.Items.Add(new MenuItem { Header = l, Command = vm.RemoveLabelCommand, CommandParameter = l });
            menu.Items.Add(remove);
        }
        var env = new MenuItem { Header = "Environment", Icon = new SymbolIcon { Symbol = Symbol.Globe, FontSize = 16 } };
        foreach (var name in new[] { "prod", "staging", "dev" }.Concat(vm.Hosts.Select(h => h.Environment).OfType<string>()).Distinct(StringComparer.OrdinalIgnoreCase))
            env.Items.Add(new MenuItem { Header = name, Command = vm.SetEnvironmentCommand, CommandParameter = name });
        env.Items.Add(new Separator());
        env.Items.Add(new MenuItem { Header = "Other…", Command = vm.SetEnvironmentCommand, CommandParameter = null });
        env.Items.Add(new MenuItem { Header = "None", Command = vm.SetEnvironmentCommand, CommandParameter = "" });
        menu.Items.Add(env);
        var move = new MenuItem { Header = "Move to", Icon = new SymbolIcon { Symbol = Symbol.FolderOpen, FontSize = 16 } };
        move.Items.Add(new MenuItem { Header = "(top level)", Command = vm.MoveToCommand, CommandParameter = null });
        foreach (var g in vm.Tree.AllGroups()) move.Items.Add(new MenuItem { Header = PathOf(g), Command = vm.MoveToCommand, CommandParameter = g });
        menu.Items.Add(move);
        if (hosts.Any(h => h.Protocols.Ssh)) menu.Items.Add(Item("Run playbook on these hosts…", "Play", vm.RunPlaybookCommand, null));
    }

    static string PathOf(HostGroup g) => g.Parent is { Name.Length: > 0 } p ? PathOf(p) + " / " + g.Name : g.Name;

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

    // ---- Drag hosts and folders onto a folder ----

    void List_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _press = null;
        if (!e.GetCurrentPoint(List).Properties.IsLeftButtonPressed || Node(e.Source) is not { IsEditable: true }) return;
        (_press, _pressAt) = (e, e.GetPosition(List));
    }

    async void List_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || Vm is not { } vm) return;
        var delta = e.GetPosition(List) - _pressAt;
        if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
        _press = null;
        var nodes = vm.Selection.Where(n => n.IsEditable).ToArray();
        if (nodes.Length == 0) return;
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(NodesFormat, nodes));
        await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move);
    }

    void List_DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.TryGetValue(NodesFormat) is not null ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    void List_Drop(object? sender, DragEventArgs e)
    {
        if (Vm is not { } vm || e.DataTransfer.TryGetValue(NodesFormat) is not { } dragged) return;
        _ = vm.DropOnto(dragged, Node(e.Source));
        e.Handled = true;
    }
}
