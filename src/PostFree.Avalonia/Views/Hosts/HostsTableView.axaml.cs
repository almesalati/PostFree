using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The hosts table (<see cref="HostsTableTabViewModel"/>): drawn rows (<see cref="HostsTableGrid"/>) under drawn headers
/// (<see cref="HostsTableHeader"/>). Name ascending to start with. Which columns show is kept in the settings.
/// </summary>
public partial class HostsTableView : UserControl
{
    public HostsTableView()
    {
        InitializeComponent();
        var hidden = AppSettings.Current?.HostsTableHidden ?? [];
        foreach (var column in Table.Columns.Where(c => hidden.Contains(c.Id))) Table.SetVisible(column, false);
        Header.Attach(Table, Scroller);
        Table.AddHandler(KeyDownEvent, Table_KeyDown, RoutingStrategies.Tunnel);
        Table.DoubleTapped += (_, e) => { if (Table.RowAtPoint(e.GetPosition(Table)) is { } row) _ = Vm?.Hosts.ActivateCommand.ExecuteAsync(row.Node); };
        Scroller.ContextRequested += Table_ContextRequested;
        HostMenus.FillOnOpening(ColumnsButton, ColumnEntries);
        HostMenus.FillOnOpening(OrganizeButton, OrganizeEntries);
        DataContextChanged += (_, _) =>
        {
            Table.Tab = Vm;
            Header.Refresh();
        };
        AttachedToVisualTree += (_, _) => Shown(true);
        DetachedFromVisualTree += (_, _) => Shown(false);
    }

    HostsTableTabViewModel? Vm => DataContext as HostsTableTabViewModel;

    /// <summary>On screen, the table checks reachability like the pane (results older than <see cref="HostsViewModel.ReachTtl"/> only).</summary>
    void Shown(bool shown)
    {
        if (Vm?.Hosts is not { } hosts) return;
        hosts.IsTableShown = shown;
        if (shown) hosts.CheckReachability();
    }

    void Table_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || Table.CurrentRow is not { } row) return;
        var hosts = vm.Hosts;
        if (ShortcutKeys.Matches(AppShortcuts.SidebarOpen, e)) _ = hosts.ActivateCommand.ExecuteAsync(row.Node);
        else if (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None) _ = hosts.RenameCommand.ExecuteAsync(row.Node);
        else if (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None) vm.Delete.Execute(null);
        else if (e.Key == Key.D && e.KeyModifiers == KeyModifiers.Control) _ = hosts.DuplicateCommand.ExecuteAsync(row.Node);
        else return;
        e.Handled = true;
    }

    /// <summary>The pane's menu for <paramref name="row"/> (null: empty space), acting on the table's selection.</summary>
    internal ContextMenu MenuFor(HostsTableRow? row)
    {
        var vm = Vm!;
        var nodes = vm.SelectedNodes;
        ContextMenu menu = null!;
        vm.Hosts.ActOn(nodes, () => menu = HostMenus.Context(vm.Hosts, row?.Node, row is null ? [] : vm.Hosts.SelectedHosts(), nodes.Count > 1, table: true));
        HostMenus.Scope(menu.Items, vm.Scoped);
        return menu;
    }

    void Table_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is not { } vm) return;
        // By pointer, the row under it; from the keyboard, the row the keyboard is on.
        var row = e.TryGetPosition(Table, out var at) ? Table.RowAtPoint(at) : Table.CurrentRow;
        if (row is not null && !vm.IsSelected(row)) Table.SelectRows([row]);
        MenuFor(row).Open(Table);
        e.Handled = true;
    }

    /// <summary>The Organize button's menu.</summary>
    IEnumerable<Control> OrganizeEntries()
    {
        if (Vm is not { } vm) yield break;
        foreach (var item in HostMenus.OrganizeItems(vm.Hosts, [.. vm.SelectedNodes.Select(n => n.Host!)]))
        {
            HostMenus.Scope(item.Items, vm.Scoped);
            if (item.Command is { } command) item.Command = vm.Scoped(command);
            yield return item;
        }
    }

    /// <summary>The Columns button's menu: each column with a check; the name always shows.</summary>
    IEnumerable<Control> ColumnEntries()
    {
        foreach (var column in Table.Columns)
        {
            var item = new MenuItem { Header = column.Title, ToggleType = MenuItemToggleType.CheckBox, IsChecked = column.IsVisible, IsEnabled = column.Id != "name" };
            item.Click += (_, _) => SetColumnVisible(column, !column.IsVisible);
            yield return item;
        }
    }

    internal void SetColumnVisible(HostsTableColumn column, bool visible)
    {
        Table.SetVisible(column, visible);
        if (AppSettings.Current is not { } settings) return;
        settings.HostsTableHidden = [.. Table.Columns.Where(c => !c.IsVisible).Select(c => c.Id)];
        settings.Save();
    }
}
