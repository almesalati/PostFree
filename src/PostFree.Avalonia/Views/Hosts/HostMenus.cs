using System.Windows.Input;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Core.Ssh;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The menus of hosts and folders: the same right-click menu and Organize entries in the Remote hosts pane and the hosts table.</summary>
public static class HostMenus
{
    public static SymbolIcon Icon(Symbol symbol) => new() { Symbol = symbol, FontSize = 16 };

    /// <param name="gesture">The key that does the same in the list ("F2"), shown on the right as the sidebar's menus show theirs.</param>
    public static MenuItem Item(string header, string icon, ICommand command, object? parameter, string? gesture = null) => new()
    {
        Header = header, Command = command, CommandParameter = parameter,
        Icon = Icon(Enum.TryParse<Symbol>(icon, out var s) ? s : Symbol.Circle),
        InputGesture = gesture is null ? null : KeyGesture.Parse(gesture),
    };

    static void AddSeparator(ItemCollection items)
    {
        if (items.Count > 0 && items[^1] is not Separator) items.Add(new Separator());
    }

    /// <summary>
    /// What applies to <paramref name="node"/> (null: empty space) and the selection it belongs to, <paramref name="hosts"/> being that
    /// selection's hosts. <paramref name="table"/>: the hosts table's menu (sorted by its columns, so no "Sort by name").
    /// </summary>
    public static ContextMenu Context(HostsViewModel vm, HostNode? node, IReadOnlyList<HostModel> hosts, bool several, bool table = false)
    {
        var menu = new ContextMenu();
        var items = menu.Items;
        void Add(string header, string icon, ICommand command, string? gesture = null) => items.Add(Item(header, icon, command, node, gesture));
        void AddOnSelection(string header, string icon, ICommand command) => items.Add(Item(header, icon, command, null)); // these read the selection; a parameter would be taken for a snippet

        if (node?.Host is { } host && hosts.Count <= 1)
        {
            // First what you do with the host (registered by the features that open sessions), then the host itself, then where it goes.
            // The first one is what Enter and a double-click do.
            foreach (var action in HostActions.For(host))
            {
                var first = items.Count == 0 && !action.Id.StartsWith(PluginService.ContributionPrefix, StringComparison.Ordinal);
                items.Add(Item(action.Title, action.Icon, vm.RunActionCommand, new HostActionRef(action, host), first ? "Enter" : null));
            }
            if (host.Tunnels.Count > 0) items.Add(TunnelsMenu(vm, host));
            AddSeparator(items);
            Add("Edit…", "Edit", vm.EditCommand, items.Count == 0 ? "Enter" : null);
            Add("Duplicate", "DocumentCopy", vm.DuplicateCommand, "Ctrl+D");
            Add("Test connection", "PlugConnected", vm.TestCommand);
            Add(vm.IsFavorite(host) ? "Remove from favourites" : "Add to favourites", "Star", vm.ToggleFavoriteCommand);
            AddSeparator(items);
            if (host.Protocols.Ssh)
            {
                AddOnSelection("Run a command…", "ServerMultiple", vm.BroadcastToSelectionCommand);
                AddOnSelection("Run playbook on this host…", "Play", vm.RunPlaybookCommand);
            }
            items.Add(OrganizeSubmenu(vm, hosts));
            var copy = new MenuItem { Header = "Copy", Icon = Icon(Symbol.Copy) };
            copy.Items.Add(Item("Name", "TextT", vm.CopyNameCommand, node));
            copy.Items.Add(Item("Address", "Globe", vm.CopyAddressCommand, node));
            copy.Items.Add(Item(host.Summary, "Person", vm.CopyLoginCommand, node));
            if (host.Protocols.Ssh) copy.Items.Add(Item("ssh command", "WindowConsole", vm.CopySshCommandCommand, node));
            items.Add(copy);
            AddSeparator(items);
            AddOnSelection("Export…", "FolderZip", vm.ExportSelectionCommand);
            Add("Rename…", "Rename", vm.RenameCommand, "F2");
            if (host.Protocols.Ssh) Add("Forget host key", "Key", vm.ForgetHostKeyCommand);
            Add("Delete…", "Delete", vm.DeleteCommand, "Delete");
            return menu;
        }
        if (!several && node?.Kind != HostNodeKind.Host)
        {
            Add(node?.Kind == HostNodeKind.Group ? "New host here…" : "New host…", "Add", vm.NewHostCommand);
            Add(node?.Kind == HostNodeKind.Group ? "New folder here…" : "New folder…", "FolderAdd", vm.NewGroupCommand);
            if (node?.Kind != HostNodeKind.Section && !table) Add("Sort by name", "ArrowSort", vm.SortFolderCommand);
            if (node?.Group is { } folder)
            {
                AddSeparator(items);
                Add("Folder defaults…", "DocumentSettings", vm.EditFolderDefaultsCommand);
                if (folder.Defaults is { IsEmpty: false } && hosts.Count > 0) Add("Apply to the hosts in this folder…", "CheckmarkCircle", vm.ApplyFolderDefaultsCommand);
            }
        }
        if (hosts.Count > 0)
        {
            AddSeparator(items);
            var count = $" ({hosts.Count} hosts)";
            if (hosts.Count > 1) AddOnSelection("Open terminals" + count, "WindowConsole", vm.OpenTerminalsForSelectionCommand);
            if (hosts.Any(h => h.Protocols.Ssh))
            {
                AddOnSelection("Run a command…" + (hosts.Count > 1 ? count : ""), "ServerMultiple", vm.BroadcastToSelectionCommand);
                AddOnSelection("Run playbook on these hosts…", "Play", vm.RunPlaybookCommand);
            }
            items.Add(OrganizeSubmenu(vm, hosts));
            if (hosts.Count > 1) AddOnSelection($"Copy addresses ({hosts.Count})", "Copy", vm.CopyAddressesCommand);
        }
        if (node?.IsEditable == true)
        {
            AddSeparator(items);
            AddOnSelection(several ? $"Export {vm.Selection.Count} items…" : "Export…", "FolderZip", vm.ExportSelectionCommand);
            if (!several) Add("Rename…", "Rename", vm.RenameCommand, "F2");
            Add(several ? $"Delete {vm.Selection.Count} items…" : "Delete…", "Delete", vm.DeleteCommand, "Delete");
        }
        return menu;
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
    public static IEnumerable<MenuItem> OrganizeItems(HostsViewModel vm, IReadOnlyList<HostModel> hosts)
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

    /// <summary>
    /// A button's menu made each time it opens. Through a list of its own: a flyout's presenter binds to its Items before Opening is
    /// raised, and while they are still untouched it never sees what is added to them, so the menu opens empty.
    /// </summary>
    public static void FillOnOpening(Button button, Func<IEnumerable<Control>> fill)
    {
        var menu = (MenuFlyout)button.Flyout!;
        AvaloniaList<Control> items = [];
        menu.ItemsSource = items;
        menu.Opening += (_, _) =>
        {
            items.Clear();
            items.AddRange(fill());
        };
    }

    /// <summary>Every command of a menu acts through <paramref name="scope"/> (the table: on its selection, not the pane's).</summary>
    public static void Scope(ItemCollection items, Func<ICommand, ICommand> scope)
    {
        foreach (var item in items.OfType<MenuItem>())
        {
            if (item.Command is { } command) item.Command = scope(command);
            Scope(item.Items, scope);
        }
    }

    /// <summary>
    /// Snippets as menu items nested in their folders' submenus: at each level the folders first, then the snippets filed there.
    /// <paramref name="leaf"/> makes a snippet's item; <paramref name="folderEnd"/> adds items at the end of a folder's submenu (its path).
    /// </summary>
    public static List<Control> SnippetTree(IEnumerable<HostSnippet> snippets, Func<HostSnippet, MenuItem> leaf, Func<string, IEnumerable<Control>>? folderEnd = null) =>
        SnippetLevel([.. snippets], "", leaf, folderEnd);

    static List<Control> SnippetLevel(List<HostSnippet> snippets, string prefix, Func<HostSnippet, MenuItem> leaf, Func<string, IEnumerable<Control>>? folderEnd)
    {
        List<Control> items = [];
        // The folder below this level: "" for a snippet filed here, "backups/old" for one under it.
        string Rest(HostSnippet s) => s.Folder.Length <= prefix.Length ? "" : prefix.Length == 0 ? s.Folder : s.Folder[(prefix.Length + 1)..];
        foreach (var sub in snippets.Where(s => Rest(s).Length > 0).GroupBy(s => Rest(s).Split('/')[0], StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var path = prefix.Length == 0 ? sub.Key : prefix + "/" + sub.Key;
            var folder = new MenuItem { Header = sub.Key, Icon = Icon(Symbol.Folder) };
            foreach (var c in SnippetLevel([.. sub], path, leaf, folderEnd)) folder.Items.Add(c);
            if (folderEnd is not null)
            {
                var end = folderEnd(path).ToList();
                if (end.Count > 0 && folder.Items.Count > 0) folder.Items.Add(new Separator());
                foreach (var c in end) folder.Items.Add(c);
            }
            items.Add(folder);
        }
        items.AddRange(snippets.Where(s => Rest(s).Length == 0).Select(leaf));
        return items;
    }
}
