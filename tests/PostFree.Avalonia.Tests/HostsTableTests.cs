using System.ComponentModel;
using System.Reflection;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The hosts table on HostsOrganizeTests' tree: one tab, columns, sorting, the pane's filters, the pane's commands on the table's own
/// selection, and staying live through reachability, edits and files that change on disk.
/// </summary>
[Collection(nameof(HostsTests))] // the static AppSettings.Current and Ui overrides
public sealed class HostsTableTests
{
    static Task Settle(int frames = 3) => HostsOrganizeTests.Settle(frames);

    static Task Run(Func<HostsViewModel, HostsTableTabViewModel, HostsTableView, DataGrid, WorkspaceStore, Task> test) => HostsOrganizeTests.Run(async (hosts, pane, store) =>
    {
        var tab = hosts.OpenTableTab();
        await Settle(6);
        var view = TopLevel.GetTopLevel(pane)!.GetVisualDescendants().OfType<HostsTableView>().Single(v => v.IsEffectivelyVisible);
        await test(hosts, tab, view, view.GetVisualDescendants().OfType<DataGrid>().Single(), store);
    });

    static DataGridColumn Column(DataGrid grid, string id) => grid.Columns.First(c => Equals(c.Tag, id));

    /// <summary>The rows as the grid shows them: sorted, and only what matches.</summary>
    static string[] Shown(DataGrid grid) => [.. ((DataGridCollectionView)grid.CollectionView!).Cast<HostsTableRow>().Select(r => r.Name)];

    static HostsTableRow RowOf(HostsTableTabViewModel tab, string name) => tab.Rows.First(r => r.Name == name);

    static void Select(DataGrid grid, HostsTableTabViewModel tab, params string[] names)
    {
        grid.SelectedItems.Clear();
        foreach (var n in names) grid.SelectedItems.Add(RowOf(tab, n));
    }

    static MenuItem Entry(IEnumerable<object?> items, string header) => items.OfType<MenuItem>().First(i => Equals(i.Header, header));

    [Fact]
    public Task One_tab_per_workspace_with_every_host() => Sta.Run(() => Run(async (hosts, tab, _, grid, _) =>
    {
        hosts.Owner.SelectedTab = hosts.Owner.Tabs.First(t => t != tab);
        await Settle();
        Assert.Same(tab, hosts.OpenTableTab());
        hosts.OpenTableCommand.Execute(null);
        Assert.Single(hosts.Owner.Tabs.OfType<HostsTableTabViewModel>());
        Assert.Same(tab, hosts.Owner.SelectedTab);
        await Settle();

        Assert.Equal(["a1", "a2", "a3", "b1", "i1", "top"], Shown(grid)); // Name ascending to start with
        Assert.NotEmpty(grid.GetVisualDescendants().OfType<DataGridRow>());
        Assert.Contains(grid.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "10.255.0.1");
        Assert.Equal(13, grid.Columns.Count);
        Assert.All(grid.Columns, c => Assert.True(c.CanUserSort && c.CanUserResize && c.IsVisible, $"{c.Tag}"));

        var top = RowOf(tab, "top");
        Assert.Equal(("10.255.0.6", "22", "", "Password", "", "SSH", "a1", ""), (top.Address, top.Port, top.Folder, top.SignIn, top.LabelsText, top.Protocols, top.JumpHosts, top.LastUsed));
        Assert.Equal(("Alpha / Inner", "web"), (RowOf(tab, "i1").Folder, RowOf(tab, "a1").LabelsText));
        Assert.Equal("prod", RowOf(tab, "a1").Environment);
    }));

    [Fact]
    public Task Sorts_by_any_column_in_natural_order() => Sta.Run(() => Run(async (hosts, tab, _, grid, store) =>
    {
        await hosts.SaveHostAsync(new HostModel { Name = "a10", Address = "10.255.0.10" }, null, null, false, null, false);
        await Settle(6);
        Assert.Equal(["a1", "a2", "a3", "a10", "b1", "i1", "top"], Shown(grid));

        Column(grid, "name").Sort(ListSortDirection.Descending);
        await Settle();
        Assert.Equal(["top", "i1", "b1", "a10", "a3", "a2", "a1"], Shown(grid));

        Column(grid, "address").Sort(ListSortDirection.Descending);
        await Settle();
        Assert.Equal("a10", Shown(grid)[0]); // 10.255.0.10 comes after 10.255.0.6

        Column(grid, "folder").Sort(ListSortDirection.Ascending);
        await Settle();
        Assert.Equal(["a10", "top"], Shown(grid).Take(2).Order());
        Assert.Equal(["i1", "b1"], Shown(grid)[^2..]); // Alpha / Inner, Beta
        Assert.False(tab.HasSelection); // no sort or reload selects a row by itself

        // An edit that changes the sorted column's order moves the row; the column's arrow stays.
        Column(grid, "name").Sort(ListSortDirection.Ascending);
        await Settle();
        await hosts.UpdateHostsAsync([hosts.Tree.Find("a2")!], h => h.Name = "z2", "Rename");
        await Settle(6);
        Assert.Equal(["a1", "a3", "a10", "b1", "i1", "top", "z2"], Shown(grid));
        Column(grid, "name").Sort(ListSortDirection.Descending);
        await Settle();
        await hosts.UpdateHostsAsync([hosts.Tree.Find("z2")!], h => h.Name = "a2", "Rename");
        await Settle(6);
        Assert.Equal(["top", "i1", "b1", "a10", "a3", "a2", "a1"], Shown(grid));
        Assert.Empty(store.LoadHosts().Notices);
    }));

    [Fact]
    public Task Filters_are_the_panes() => Sta.Run(() => Run(async (hosts, tab, _, grid, _) =>
    {
        // One filter: both show the same hosts, whichever box it was typed in (the table shows the pane's own filter bar).
        hosts.Filter = "a1";
        await HostsOrganizeTests.Until(() => Shown(grid).SequenceEqual(["a1"]), "the search in the table");
        Assert.Contains(hosts.Rows, r => r.Name == "a1");
        Assert.DoesNotContain(hosts.Rows, r => r.Name == "b1");
        Assert.Equal("1 of 6 hosts", hosts.StatusText);
        hosts.Filter = "";
        await HostsOrganizeTests.Until(() => Shown(grid).Length == 6, "every host back");

        var chip = hosts.Chips.First(c => c.Name == "prod");
        hosts.ToggleChipCommand.Execute(chip);
        await Settle();
        Assert.Equal(["a1", "a3"], Shown(grid));
        var web = hosts.Chips.First(c => c.Name == "web");
        hosts.ToggleChipCommand.Execute(web);
        await Settle();
        Assert.Equal(["a1"], Shown(grid));

        // A selected row the filter hides isn't selected any more: an action never reaches what isn't shown.
        hosts.ClearFiltersCommand.Execute(null);
        await Settle();
        Select(grid, tab, "a1", "b1");
        await Settle();
        Assert.Equal(2, tab.Selected.Count);
        hosts.Filter = "b1";
        await HostsOrganizeTests.Until(() => Shown(grid).Length == 1, "the search");
        Assert.Equal(["b1"], tab.SelectedNodes.Select(n => n.Name));

        hosts.Filter = "";
        await HostsOrganizeTests.Until(() => Shown(grid).Length == 6, "every host back");
        var setReach = typeof(HostsViewModel).GetMethod("SetReach", BindingFlags.Instance | BindingFlags.NonPublic)!;
        setReach.Invoke(hosts, [hosts.Tree.Find("a2")!.Id, ReachState.Down, "x", DateTime.UtcNow]);
        await Settle();
        hosts.OnlyDown = true;
        await Settle();
        Assert.Contains("a2", Shown(grid));
        Assert.All(tab.Rows, r => Assert.Equal(ReachState.Down, r.Node.Reach)); // the others may have had their real answer by now
        hosts.OnlyDown = false;
        await Settle();
        hosts.Filter = "no such host";
        await HostsOrganizeTests.Until(() => hosts.NoMatches, "no matches");
        Assert.Empty(Shown(grid));
    }));

    [Fact]
    public Task Bulk_actions_are_the_panes_commands_on_the_tables_selection() => Sta.Run(() => Run(async (hosts, tab, view, grid, _) =>
    {
        // The pane has its own selection, which stays through all this.
        hosts.Selected = hosts.Rows.First(r => r.Name == "top");
        hosts.Selection = [hosts.Selected];
        Assert.False(tab.HasSelection);
        Select(grid, tab, "a1", "b1");
        await Settle();
        Assert.Equal(("2 selected", true), (tab.SelectionText, tab.HasSelection));

        // Organize, from the row's menu.
        var menu = view.MenuFor(RowOf(tab, "a1"));
        var organize = Entry(menu.Items, "Organize");
        var env = Entry(organize.Items, "Environment");
        var staging = Entry(env.Items, "staging");
        staging.Command!.Execute(staging.CommandParameter);
        await hosts.WhenIdle;
        await Settle();
        Assert.Equal(("staging", "staging", "prod"), (hosts.Tree.Find("a1")!.Environment, hosts.Tree.Find("b1")!.Environment, hosts.Tree.Find("a3")!.Environment));
        Assert.Null(hosts.Tree.Find("top")!.Environment);
        Assert.Equal(["top"], hosts.Selection.Select(n => n.Name));
        Assert.Equal(2, tab.Selected.Count); // the selection survived the reload

        // A label, through the Organize button's menu: it asks once for both.
        Ui.ContentDialogOverride = d =>
        {
            ((StackPanel)d.Content!).Children.OfType<TextBox>().Single().Text = "fleet";
            return Task.FromResult(FAContentDialogResult.Primary);
        };
        var flyout = (MenuFlyout)view.FindControl<Button>("OrganizeButton")!.Flyout!;
        flyout.ShowAt(view.FindControl<Button>("OrganizeButton")!);
        await Settle(4);
        var shownEntries = Assert.Single(TopLevel.GetTopLevel(view)!.GetVisualDescendants().OfType<MenuFlyoutPresenter>(), p => p.IsEffectivelyVisible && p.ItemCount > 0);
        Assert.Equal(flyout.Items.Count, shownEntries.ItemCount); // the menu shows them, not only holds them
        flyout.Hide();
        Entry(flyout.Items, "Add labels…").Command!.Execute(null);
        await HostsOrganizeTests.Until(() => hosts.Tree.Find("b1")!.Labels.Contains("fleet"), "the label");
        Assert.Contains("fleet", hosts.Tree.Find("a1")!.Labels);
        Assert.DoesNotContain("fleet", hosts.Tree.Find("a3")!.Labels);

        // Move to: a folder down from the same menu.
        var moveTo = Entry(Entry(view.MenuFor(RowOf(tab, "a1")).Items, "Organize").Items, "Move to");
        var beta = Entry(moveTo.Items, "Beta");
        beta.Command!.Execute(beta.CommandParameter);
        await hosts.WhenIdle;
        await Settle();
        Assert.Equal("Beta", hosts.Tree.Find("a1")!.Group!.Name);

        // Run a command and a playbook: tabs for these hosts.
        tab.Run.Execute(null);
        await Settle();
        var broadcast = Assert.IsType<BroadcastTabViewModel>(hosts.Owner.SelectedTab);
        Assert.Equal(["a1", "b1"], broadcast.Rows.Select(r => r.Host.Name).Order());
        tab.Playbook.Execute(null);
        await Settle();
        var run = Assert.IsType<AnsibleRunTabViewModel>(hosts.Owner.SelectedTab);
        Assert.Equal(["a1", "b1"], run.Limit.Split(',').Order());

        // Delete: asks, then both go, and only they.
        hosts.Owner.SelectedTab = tab;
        await Settle(6);
        string? asked = null;
        Ui.ContentDialogOverride = d =>
        {
            asked = d.Content?.ToString();
            return Task.FromResult(FAContentDialogResult.Primary);
        };
        tab.Delete.Execute(null);
        await HostsOrganizeTests.Until(() => hosts.Tree.Find("b1") is null, "the delete");
        Assert.Contains("2 items", asked, StringComparison.Ordinal);
        Assert.Null(hosts.Tree.Find("a1"));
        Assert.NotNull(hosts.Tree.Find("top"));
        await Settle();
        Assert.Equal(["a2", "a3", "i1", "top"], Shown(grid));
        Assert.False(tab.HasSelection);
    }));

    [Fact]
    public Task Enter_and_the_row_menu_behave_as_in_the_pane() => Sta.Run(() => Run(async (hosts, tab, view, grid, _) =>
    {
        // Without an action for it (no SSH, no remote desktop), opening a host is its editor.
        await hosts.SaveHostAsync(new HostModel { Name = "bare", Address = "10.255.0.9", Protocols = new HostProtocols { Ssh = false } }, null, null, false, null, false);
        await Settle(6);
        object? opened = null;
        Ui.ShowDialogOverride = w =>
        {
            opened = w.DataContext;
            return Task.FromResult<bool?>(null);
        };
        Select(grid, tab, "bare");
        await Settle();
        grid.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await HostsOrganizeTests.Until(() => opened is HostDialogViewModel, "the editor");
        Assert.Equal("Edit bare", ((HostDialogViewModel)opened!).Title);
        Ui.ShowDialogOverride = null;

        // One host's menu, then several rows': the pane's entries.
        Select(grid, tab, "a1");
        await Settle();
        Assert.Contains(view.MenuFor(RowOf(tab, "a1")).Items.OfType<MenuItem>(), i => Equals(i.Header, "Edit…"));
        Select(grid, tab, "a1", "a2");
        await Settle();
        var several = view.MenuFor(RowOf(tab, "a1")).Items.OfType<MenuItem>().Select(i => (string)i.Header!).ToList();
        Assert.Contains("Open terminals (2 hosts)", several);
        Assert.Contains("Delete 2 items…", several);
        Assert.DoesNotContain("Edit…", several);
    }));

    /// <summary>A command that takes a snippet, handed a row, throws as soon as a menu asks whether it can run.</summary>
    static void EveryEntryCanAskItsCommand(IEnumerable<object?> items)
    {
        foreach (var item in items.OfType<MenuItem>())
        {
            item.Command?.CanExecute(item.CommandParameter);
            EveryEntryCanAskItsCommand(item.Items);
        }
    }

    [Fact]
    public Task Menus_can_ask_their_commands() => Sta.Run(() => Run(async (hosts, tab, view, grid, _) =>
    {
        Select(grid, tab, "a1");
        await Settle();
        EveryEntryCanAskItsCommand(view.MenuFor(RowOf(tab, "a1")).Items);
        Select(grid, tab, "a1", "a2");
        await Settle();
        EveryEntryCanAskItsCommand(view.MenuFor(RowOf(tab, "a1")).Items);
        EveryEntryCanAskItsCommand(view.MenuFor(null).Items);

        // The pane's own, from the same code: a host, and a folder.
        var host = HostsOrganizeTests.Row(hosts, "a1");
        hosts.Selection = [host];
        EveryEntryCanAskItsCommand(HostMenus.Context(hosts, host, hosts.SelectedHosts(), false).Items);
        var folder = HostsOrganizeTests.Row(hosts, "Alpha");
        hosts.Selection = [folder];
        EveryEntryCanAskItsCommand(HostMenus.Context(hosts, folder, hosts.SelectedHosts(), false).Items);
    }));

    [Fact]
    public Task Stays_live() => Sta.Run(() => Run(async (hosts, tab, _, grid, store) =>
    {
        var row = RowOf(tab, "a2");
        Select(grid, tab, "a2");
        await Settle();

        // A reachability result lands on the row's dot.
        var setReach = typeof(HostsViewModel).GetMethod("SetReach", BindingFlags.Instance | BindingFlags.NonPublic)!;
        setReach.Invoke(hosts, [row.Node.Host!.Id, ReachState.Down, "x", DateTime.UtcNow]);
        await Settle();
        Assert.Equal(ReachState.Down, row.Node.Reach);

        // An edit: the same row and selection, the new values.
        await hosts.UpdateHostsAsync([hosts.Tree.Find("a2")!], h => (h.Address, h.User) = ("10.255.0.22", "ops"), "Edit");
        await Settle(6);
        Assert.Same(row, RowOf(tab, "a2"));
        Assert.Equal(("10.255.0.22", "ops"), (row.Address, row.User));
        Assert.Same(row, Assert.Single(tab.Selected));
        Assert.Contains(grid.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "10.255.0.22");

        // Use: the last-used column.
        hosts.MarkUsed(row.Node.Host!);
        await Settle();
        Assert.NotEmpty(row.LastUsed);

        // A teammate's change, and a pull: files change on disk, the tree is read again.
        var added = new HostModel { Name = "pulled", Address = "10.255.0.77" };
        store.Save(added, store.HostsPath);
        await hosts.ReloadAsync();
        await Settle(6);
        Assert.Contains("pulled", Shown(grid));
        Assert.True(hosts.ApplyRemote(added.Path, null));
        await hosts.WhenIdle;
        await Settle(6);
        Assert.DoesNotContain("pulled", Shown(grid));
        Assert.Same(row, Assert.Single(tab.Selected));
    }));

    [Fact]
    public Task A_reload_keeps_the_scroll_position() => Sta.Run(() => Run(async (hosts, tab, _, grid, store) =>
    {
        store.WriteBatched(() =>
        {
            for (var i = 0; i < 300; i++) store.Save(new HostModel { Name = $"m{i:000}", Address = $"10.1.{i / 250}.{i % 250 + 1}", Seq = i }, store.HostsPath);
        });
        await hosts.ReloadAsync();
        await Settle(6);
        var far = RowOf(tab, "m200");
        grid.ScrollIntoView(far, null);
        await Settle(6);
        string[] Visible() => [.. grid.GetVisualDescendants().OfType<DataGridRow>().Where(r => r.IsVisible).Select(r => r.DataContext).OfType<HostsTableRow>().Select(r => r.Name)];
        Assert.Contains("m200", Visible());

        // Nothing moved: not touched. A row that moves in the sort, a host added: still around where it was.
        await hosts.ReloadAsync();
        await Settle(6);
        Assert.Contains("m200", Visible());
        store.Save(new HostModel { Name = "m1000", Address = "10.9.9.9" }, store.HostsPath);
        await hosts.ReloadAsync();
        await Settle(6);
        Assert.Contains("m200", Visible());
        await hosts.UpdateHostsAsync([hosts.Tree.Find("m001")!], h => h.Name = "zz1", "Rename");
        await Settle(6);
        Assert.Contains("m200", Visible());
    }));

    [Fact]
    public Task Chosen_columns_are_remembered() => Sta.Run(() => Run(async (hosts, _, view, grid, _) =>
    {
        view.SetColumnVisible(Column(grid, "os"), false);
        await Settle();
        Assert.False(Column(grid, "os").IsVisible);
        Assert.Equal(["os"], AppSettings.Current!.HostsTableHidden);
        Assert.False(Column(new HostsTableView().FindControl<DataGrid>("Table")!, "os").IsVisible);
        view.SetColumnVisible(Column(grid, "os"), true);
        Assert.Empty(AppSettings.Current.HostsTableHidden);
    }));

    [Fact]
    public Task Closed_it_stops_listening() => Sta.Run(() => Run(async (hosts, tab, _, _, _) =>
    {
        await hosts.Owner.CloseTabAsync(tab);
        await Settle();
        Assert.DoesNotContain(tab, hosts.Owner.Tabs);
        var matched = (MulticastDelegate?)typeof(HostsViewModel).GetField(nameof(HostsViewModel.Matched), BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(hosts);
        Assert.Null(matched); // the pane collects nothing for a table again
        hosts.Filter = "a1";
        await HostsOrganizeTests.Until(() => hosts.Rows.All(r => r.Name != "b1"), "the pane's search");
        Assert.Equal(6, tab.Rows.Count);
        Assert.False(hosts.IsTableShown);
    }));
}
