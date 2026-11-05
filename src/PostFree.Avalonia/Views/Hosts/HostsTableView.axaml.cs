using System.ComponentModel;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The hosts table (<see cref="HostsTableTabViewModel"/>): a DataGrid over the matching hosts, sorted by the grid's own view with each
/// column's comparer (see <see cref="HostsTableRow.Comparers"/>). Name ascending to start with. Which columns show is kept in the settings.
/// </summary>
public partial class HostsTableView : UserControl
{
    DataGridCollectionView? _view;
    HostsTableTabViewModel? _bound;

    public HostsTableView()
    {
        InitializeComponent();
        var hidden = AppSettings.Current?.HostsTableHidden ?? [];
        foreach (var column in Table.Columns)
        {
            var id = (string)column.Tag!;
            column.CustomSortComparer = HostsTableRow.Comparers[id];
            column.IsVisible = !hidden.Contains(id);
        }
        Table.AddHandler(KeyDownEvent, Table_KeyDown, RoutingStrategies.Tunnel);
        Table.DoubleTapped += (_, e) => { if (Row(e.Source) is { } row) _ = Vm?.Hosts.ActivateCommand.ExecuteAsync(row.Node); };
        Table.ContextRequested += Table_ContextRequested;
        Table.SelectionChanged += (_, _) => { if (Vm is { } vm) vm.Selected = [.. Table.SelectedItems.OfType<HostsTableRow>()]; };
        HostMenus.FillOnOpening(ColumnsButton, ColumnEntries);
        HostMenus.FillOnOpening(OrganizeButton, OrganizeEntries);
        DataContextChanged += (_, _) => Bind();
        AttachedToVisualTree += (_, _) => Shown(true);
        DetachedFromVisualTree += (_, _) => Shown(false);
    }

    HostsTableTabViewModel? Vm => DataContext as HostsTableTabViewModel;

    void Bind()
    {
        if (Vm == _bound) return;
        if (_bound is not null)
        {
            _bound.ReSort -= ReSort;
            _bound.RowsReplaced -= KeepSelection;
        }
        _bound = Vm;
        if (_bound is not { } vm) return;
        vm.ReSort += ReSort;
        vm.RowsReplaced += KeepSelection;
        _view = new DataGridCollectionView(vm.Rows);
        _view.MoveCurrentToPosition(-1); // or the grid selects the first row by itself
        _view.SortDescriptions.Add(DataGridSortDescription.FromComparer(HostsTableRow.Comparers["name"]));
        ShowRowsInSteps(_view);
    }

    /// <summary>
    /// The first rows, a few per step after the tab shows, since the grid makes every row in view in one layout pass: it starts short
    /// and grows up to the room it has.
    /// </summary>
    // NOTE: the grid's first pass with data (its headers and first rows) still takes over 100 ms on a loaded machine, more the first time
    // in a process. Only opening pays it: the view is kept while the tab is open. Drawn cells (as in RunResultList) are the upgrade.
    void ShowRowsInSteps(DataGridCollectionView view)
    {
        const int RowsPerStep = 4;
        double Row = double.IsNaN(Table.RowHeight) ? 28 : Table.RowHeight; // NaN until the theme's resource has landed
        void Grow()
        {
            if (_view != view) return;
            if (Table.ItemsSource != view)
            {
                Table.MaxHeight = Row * (RowsPerStep + 1);
                Table.ItemsSource = view;
            }
            else if (Table.MaxHeight >= ((Control)Table.Parent!).Bounds.Height)
            {
                Table.ClearValue(MaxHeightProperty);
                return;
            }
            else Table.MaxHeight += Row * RowsPerStep;
            Ui.Post(Grow, UiPriority.Background);
        }
        Ui.Post(Grow, UiPriority.Background);
    }

    /// <summary>On screen, the table checks reachability like the pane (results older than <see cref="HostsViewModel.ReachTtl"/> only).</summary>
    void Shown(bool shown)
    {
        if (Vm?.Hosts is not { } hosts) return;
        hosts.IsTableShown = shown;
        if (shown) hosts.CheckReachability();
    }

    /// <summary>When the row it had as current is gone, the grid makes another one current and selects it: a row nobody chose, for Delete to act on.</summary>
    void KeepSelection(IReadOnlyList<HostsTableRow> keep)
    {
        if (Table.SelectedItems.Count <= keep.Count) return;
        foreach (var row in Table.SelectedItems.OfType<HostsTableRow>().Except(keep).ToList()) Table.SelectedItems.Remove(row);
        if (keep.Count == 0) _view?.MoveCurrentToPosition(-1);
    }

    /// <summary>An edit may have moved a row: sort again only then, as sorting drops the grid's rows.</summary>
    void ReSort()
    {
        if (_view is not { SortDescriptions: [var sort, ..] } view) return;
        var comparer = sort.Comparer;
        var descending = sort.Direction == ListSortDirection.Descending;
        for (var i = 1; i < view.Count; i++)
        {
            var c = comparer.Compare(view[i - 1], view[i]);
            if (descending ? c >= 0 : c <= 0) continue;
            view.Refresh();
            return;
        }
    }

    static HostsTableRow? Row(object? source) => (source as Avalonia.Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext as HostsTableRow;

    void Table_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || Table.SelectedItem is not HostsTableRow row) return;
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
        vm.Hosts.ActOn(nodes, () => menu = HostMenus.Context(vm.Hosts, row?.Node, row is null ? [] : vm.Hosts.SelectedHosts(), nodes.Count > 1));
        HostMenus.Scope(menu.Items, vm.Scoped);
        return menu;
    }

    void Table_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is null) return;
        var row = Row(e.Source);
        if (row is not null && !Table.SelectedItems.Contains(row)) Table.SelectedItem = row;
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
        foreach (var column in Table.Columns.OrderBy(c => c.DisplayIndex))
        {
            var item = new MenuItem { Header = column.Header, ToggleType = MenuItemToggleType.CheckBox, IsChecked = column.IsVisible, IsEnabled = !Equals(column.Tag, "name") };
            item.Click += (_, _) => SetColumnVisible(column, !column.IsVisible);
            yield return item;
        }
    }

    internal void SetColumnVisible(DataGridColumn column, bool visible)
    {
        column.IsVisible = visible;
        if (AppSettings.Current is not { } settings) return;
        settings.HostsTableHidden = [.. Table.Columns.Where(c => !c.IsVisible).Select(c => (string)c.Tag!)];
        settings.Save();
    }
}
