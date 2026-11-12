using System.Windows.Input;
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
/// The Proxmox VE pane: connections in their groups, their nodes and guests. Double-click or Enter activates a row (a running guest's
/// console, else details; a row with children opens or closes), Ctrl+Enter opens details, Right / Left open and close, F2 edits,
/// Delete deletes a connection or group, F5 connects; right click: the row's actions, on the whole selection for guests. The
/// view-model polls only while this view is in the window (<see cref="ProxmoxViewModel.IsPaneShown"/>).
/// </summary>
public partial class ProxmoxPaneView : UserControl
{
    ProxmoxViewModel? _bound;
    bool _attached;

    public ProxmoxPaneView()
    {
        InitializeComponent();
        List.AddHandler(KeyDownEvent, List_KeyDown, RoutingStrategies.Tunnel);
        List.DoubleTapped += (_, e) => { if (Row(e.Source) is { } r) _ = Vm?.ActivateCommand.ExecuteAsync(r); };
        List.ContextRequested += List_ContextRequested;
        List.SelectionChanged += (_, _) => { if (Vm is { } vm) vm.Selection = [.. List.SelectedItems?.OfType<PveRow>() ?? []]; };
        DataContextChanged += (_, _) => Bind();
        AttachedToVisualTree += (_, _) => { _attached = true; Bind(); };
        DetachedFromVisualTree += (_, _) => { _attached = false; Bind(); };
    }

    ProxmoxViewModel? Vm => DataContext as ProxmoxViewModel;

    void Bind()
    {
        var next = _attached ? Vm : null;
        if (next == _bound) return;
        if (_bound is not null) _bound.IsPaneShown = false;
        _bound = next;
        if (next is not null) next.IsPaneShown = true;
    }

    static PveRow? Row(object? source) => ((source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true))?.DataContext as PveRow;

    void Chevron_Tapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is PveRow { CanExpand: true } row) Vm?.ToggleCommand.Execute(row);
        e.Handled = true;
    }

    void List_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || List.SelectedItem is not PveRow row) return;
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control) vm.OpenDetailsCommand.Execute(row);
        else if (ShortcutKeys.Matches(AppShortcuts.SidebarOpen, e)) _ = vm.ActivateCommand.ExecuteAsync(row);
        else if (row.CanExpand && (e.Key == Key.Right && !row.IsExpanded || e.Key == Key.Left && row.IsExpanded)) vm.ToggleCommand.Execute(row);
        else if (e.Key == Key.Left && row.Parent is { } parent) vm.SelectedRow = parent;
        else if (e.Key == Key.F2 && row.IsGroup) _ = vm.RenameGroupCommand.ExecuteAsync(row);
        else if (e.Key == Key.F2 && row.IsConnection) _ = vm.EditCommand.ExecuteAsync(row);
        else if (e.Key == Key.Delete && row.IsGroup) _ = vm.DeleteGroupCommand.ExecuteAsync(row);
        else if (e.Key == Key.Delete && row.IsConnection) _ = vm.DeleteConnectionCommand.ExecuteAsync(row);
        else if (e.Key == Key.F5) _ = vm.ConnectCommand.ExecuteAsync(row);
        else return;
        e.Handled = true;
    }

    void List_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var row = Row(e.Source);
        if (row is not null && !(List.SelectedItems?.Contains(row) ?? false)) vm.SelectedRow = row; // right-click outside the selection: just that row
        var menu = new ContextMenu();
        foreach (var item in Items(vm, row)) menu.Items.Add(item);
        MenuKeys.Hint(menu, ("Details", "Ctrl+Enter"), ("Edit", "F2"), ("Rename", "F2"), ("Delete", "Delete"), ("Connect", "F5")).Open(List);
        e.Handled = true;
    }

    static MenuItem Item(string header, Symbol icon, ICommand command, object? parameter) =>
        new() { Header = header, Command = command, CommandParameter = parameter, Icon = new SymbolIcon { Symbol = icon, Theme = AppThemes.Get("InlineIconTheme") } };

    /// <summary>The row's actions: power and consoles for guests (the selection's when several), create on nodes, settings on connections.</summary>
    internal static List<Control> Items(ProxmoxViewModel vm, PveRow? row)
    {
        List<Control> items = [];
        void Add(string header, Symbol icon, ICommand command, object? parameter) => items.Add(Item(header, icon, command, parameter));
        void Sep() { if (items.Count > 0 && items[^1] is not Separator) items.Add(new Separator()); }
        if (row is { IsGuest: true })
        {
            var batch = vm.Batch(row);
            var n = batch.Count > 1 ? $" {batch.Count} guests" : "";
            if (batch.Count == 1)
            {
                if (!row.IsTemplate)
                {
                    Add("Console", Symbol.WindowConsole, vm.OpenConsoleCommand, row);
                    Add("Graphical console", Symbol.Desktop, vm.GraphicalConsoleCommand, row);
                    var ssh = new MenuItem { Header = "More consoles", Icon = new SymbolIcon { Symbol = Symbol.WindowConsole, Theme = AppThemes.Get("InlineIconTheme") } };
                    ssh.Items.Add(Item(row.IsContainer ? "Shell over SSH (pct enter)" : "Serial over SSH (qm terminal)", Symbol.Key, vm.OpenSshCommand, row));
                    ssh.Items.Add(Item("SSH to the guest", Symbol.PlugConnected, vm.SshToGuestCommand, row));
                    ssh.Items.Add(Item("Remote desktop", Symbol.Desktop, vm.RemoteDesktopCommand, row));
                    ssh.Items.Add(Item("Graphical console in the browser", Symbol.Globe, vm.OpenInBrowserCommand, row));
                    items.Add(ssh);
                }
                if (row is { IsTemplate: true, Resource.Type: "qemu" }) Add("Deploy from template…", Symbol.Rocket, vm.DeployFromTemplateCommand, row);
                Add("Details", Symbol.Info, vm.OpenDetailsCommand, row);
                Sep();
            }
            if (!row.IsTemplate)
            {
                Add("Start" + n, Symbol.Play, vm.StartCommand, row);
                Add("Shut down" + n, Symbol.Power, vm.ShutdownCommand, row);
                Add("Reboot" + n, Symbol.ArrowClockwise, vm.RebootCommand, row);
                Add("Stop" + n + "…", Symbol.Stop, vm.StopCommand, row);
                if (batch.All(r => r.IsVm))
                {
                    var more = new MenuItem { Header = "Reset, suspend, resume", Icon = new SymbolIcon { Symbol = Symbol.Pause, Theme = AppThemes.Get("InlineIconTheme") } };
                    more.Items.Add(Item("Reset" + n + "…", Symbol.ArrowReset, vm.ResetCommand, row));
                    more.Items.Add(Item("Suspend" + n, Symbol.Pause, vm.SuspendCommand, row));
                    more.Items.Add(Item("Resume" + n, Symbol.Play, vm.ResumeCommand, row));
                    items.Add(more);
                }
                Sep();
                Add("Take snapshot" + n + "…", Symbol.Camera, vm.SnapshotCommand, row);
                Add("Add to Hosts" + n, Symbol.ServerMultiple, vm.AddToHostsCommand, row);
            }
            if (batch.Count == 1)
            {
                Add("Clone…", Symbol.Copy, vm.CloneCommand, row);
                if (!row.IsTemplate) Add("Convert to template…", Symbol.DocumentCopy, vm.ConvertToTemplateCommand, row);
                Add("Migrate…", Symbol.ArrowSwap, vm.MigrateCommand, row);
                Add("Copy id", Symbol.Copy, vm.CopyVmIdCommand, row);
                Sep();
                Add("Delete…", Symbol.Delete, vm.DeleteGuestCommand, row);
            }
            return items;
        }
        if (row is { IsNode: true } or { IsCategory: true })
        {
            if (row.IsNode)
            {
                Add("Details", Symbol.Info, vm.OpenDetailsCommand, row);
                Add("Network map", Symbol.Organization, vm.OpenNetworkMapCommand, row);
                Add("Shell", Symbol.WindowConsole, vm.OpenConsoleCommand, row);
                Add("Shell over SSH", Symbol.Key, vm.OpenSshCommand, row);
                Sep();
            }
            Add("New virtual machine…", Symbol.Desktop, vm.CreateVmCommand, row);
            Add("New container…", Symbol.Box, vm.CreateContainerCommand, row);
            Add("New template from cloud image…", Symbol.CloudArrowDown, vm.CreateCloudTemplateCommand, row);
            return items;
        }
        if (row is { IsConnection: true, Session.Connection.IsBackupServer: true })
        {
            Add("Connect", Symbol.PlugConnected, vm.ConnectCommand, row);
            Add("Backup server", Symbol.Archive, vm.OpenDetailsCommand, row);
            Add("Edit…", Symbol.Edit, vm.EditCommand, row);
            Sep();
        }
        else if (row is { IsConnection: true })
        {
            Add("Connect", Symbol.PlugConnected, vm.ConnectCommand, row);
            Add("Datacenter", Symbol.BuildingMultiple, vm.OpenDetailsCommand, row);
            Add("Network map", Symbol.Organization, vm.OpenNetworkMapCommand, row);
            Add("Edit…", Symbol.Edit, vm.EditCommand, row);
            Add("Sync all guests to Hosts", Symbol.ServerMultiple, vm.SyncAllGuestsCommand, row);
            Add("New virtual machine…", Symbol.Desktop, vm.CreateVmCommand, row);
            Add("New container…", Symbol.Box, vm.CreateContainerCommand, row);
            Add("New template from cloud image…", Symbol.CloudArrowDown, vm.CreateCloudTemplateCommand, row);
            Sep();
        }
        if (row is { IsGroup: true } or { IsConnection: true } && vm.MoveTargets(row) is { Count: > 0 } targets)
        {
            var move = new MenuItem { Header = "Move to", Icon = new SymbolIcon { Symbol = Symbol.FolderArrowRight, Theme = AppThemes.Get("InlineIconTheme") } };
            foreach (var (label, request) in targets) move.Items.Add(new MenuItem { Header = label, Command = vm.MoveToCommand, CommandParameter = request });
            items.Add(move);
        }
        if (row is { IsGroup: true })
        {
            Add("Rename…", Symbol.Rename, vm.RenameGroupCommand, row);
            Add("Delete…", Symbol.Delete, vm.DeleteGroupCommand, row);
            Sep();
        }
        else if (row is { IsConnection: true })
        {
            Add("Delete…", Symbol.Delete, vm.DeleteConnectionCommand, row);
            Sep();
        }
        var profiles = new MenuItem { Header = "Cloud-init profiles", Icon = new SymbolIcon { Symbol = Symbol.CloudArrowUp, Theme = AppThemes.Get("InlineIconTheme") } };
        foreach (var p in vm.Profiles) profiles.Items.Add(new MenuItem { Header = p.Name, Command = vm.OpenCloudProfileCommand, CommandParameter = p });
        if (vm.Profiles.Count > 0) profiles.Items.Add(new Separator());
        profiles.Items.Add(Item("New profile…", Symbol.Add, vm.NewCloudProfileCommand, null));
        items.Add(profiles);
        Sep();
        Add(row is null ? "New connection…" : "New connection here…", Symbol.Add, vm.NewInCommand, row);
        Add(row is null ? "New group…" : "New group here…", Symbol.FolderAdd, vm.NewGroupCommand, row);
        return items;
    }
}
