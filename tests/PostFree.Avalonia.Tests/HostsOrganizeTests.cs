using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Organizing hosts in the pane: placing by drag and drop (into a folder, in front of a row, the top level, favourites), sorting, moving
/// into a new folder, many at once (sign-in), what survives a rebuild (the selection, the folder rows, collapsed folders), the status
/// line and its filters, search words, the selection card, and the warning when a deleted host is someone's jump host.
/// </summary>
[Collection(nameof(HostsTests))] // the static AppSettings.Current and Ui overrides
public sealed class HostsOrganizeTests
{
    internal static async Task Settle(int frames = 3)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    internal static async Task Until(Func<bool> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for {what}");
            await Settle(1);
            await Task.Delay(20);
        }
        await Settle();
    }

    /// <summary>A shown pane on: Alpha { a1, a2, a3, Inner { i1 } }, Beta { b1 }, top (jumps through a1).</summary>
    internal static async Task Run(Func<HostsViewModel, HostsPaneView, WorkspaceStore, Task> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-hostorg-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Organize");
        var store = new WorkspaceStore(root);
        HostGroup alpha = new() { Name = "Alpha", Seq = 0 }, beta = new() { Name = "Beta", Seq = 1 }, inner = new() { Name = "Inner" };
        store.Save(alpha, store.HostsPath);
        store.Save(beta, store.HostsPath);
        store.Save(inner, alpha.Path);
        HostModel a1 = new() { Name = "a1", Address = "127.255.0.1", Seq = 0, Environment = "prod", Labels = ["web"] };
        store.Save(a1, alpha.Path);
        store.Save(new HostModel { Name = "a2", Address = "127.255.0.2", Seq = 1, Environment = "dev", Labels = ["web"] }, alpha.Path);
        store.Save(new HostModel { Name = "a3", Address = "127.255.0.3", Seq = 2, Environment = "prod", Labels = ["db"] }, alpha.Path);
        store.Save(new HostModel { Name = "i1", Address = "127.255.0.4" }, inner.Path);
        store.Save(new HostModel { Name = "b1", Address = "127.255.0.5" }, beta.Path);
        store.Save(new HostModel { Name = "top", Address = "127.255.0.6", JumpHosts = [a1.Id] }, store.HostsPath);

        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1300, Height = 850 };
        window.Show();
        await Settle();
        try
        {
            await main.OpenRecentCommand.ExecuteAsync(root);
            var hosts = main.Workspace!.Hosts;
            await hosts.WhenIdle;
            HostsPaneView? Shown() => window.GetVisualDescendants().OfType<HostsPaneView>().SingleOrDefault(v => v.IsEffectivelyVisible);
            for (var i = 0; i < 2 && Shown() is null; i++) // the layout outlives a window: toggling hides a pane an earlier test left showing
            {
                main.TogglePanelCommand.Execute(MainViewModel.HostsPanel);
                await Settle(6);
            }
            await test(hosts, Assert.IsType<HostsPaneView>(Shown()), store);
        }
        finally
        {
            Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
            try { window.Close(); }
            finally { (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null); }
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static HostNode Row(HostsViewModel hosts, string name) => hosts.Rows.First(r => r.Name == name && r.Section is null);

    static string[] HostsOf(HostGroup group) => [.. group.Hosts.Select(h => h.Name)];

    internal static HostGroup Folder(HostsViewModel hosts, string name) => hosts.Tree.AllGroups().Single(g => g.Name == name);

    [Fact]
    public Task The_context_menu_opens_on_a_host_and_on_a_selection() => Sta.Run(() => Run(async (hosts, pane, _) =>
    {
        // Opening the menu asks each item's command whether it can run, with its parameter: a parameter of the wrong type ends the app.
        void RightClick(string name)
        {
            var row = pane.GetVisualDescendants().OfType<ListBoxItem>().First(i => i.DataContext is HostNode n && n.Name == name);
            var args = new Avalonia.Input.ContextRequestedEventArgs();
            row.RaiseEvent(args);
            Assert.True(args.Handled);
        }

        hosts.Selection = [Row(hosts, "a1")];
        await Settle();
        RightClick("a1");
        await Settle();
        hosts.Selection = [Row(hosts, "a1"), Row(hosts, "a2")];
        await Settle();
        RightClick("a1");
        await Settle();
    }));

    [Fact]
    public Task Drag_places_hosts_and_folders() => Sta.Run(() => Run(async (hosts, _, _) =>
    {
        // In front of a host: only the files whose position changed are rewritten.
        await hosts.DropOnto([Row(hosts, "a3")], Row(hosts, "a1"), before: true);
        Assert.Equal(["a3", "a1", "a2"], HostsOf(Folder(hosts, "Alpha")));

        // Into a folder, last; from another folder, in front of a row.
        await hosts.DropOnto([Row(hosts, "a1")], Row(hosts, "Beta"), before: false);
        Assert.Equal(["b1", "a1"], HostsOf(Folder(hosts, "Beta")));
        Assert.Equal(["a3", "a2"], HostsOf(Folder(hosts, "Alpha")));
        await hosts.DropOnto([Row(hosts, "a1")], Row(hosts, "a2"), before: true);
        Assert.Equal(["a3", "a1", "a2"], HostsOf(Folder(hosts, "Alpha")));

        // A folder in front of another; never into itself or its own folder.
        await hosts.DropOnto([Row(hosts, "Beta")], Row(hosts, "Alpha"), before: true);
        Assert.Equal(["Beta", "Alpha"], hosts.Tree.Root.Groups.Select(g => g.Name));
        await hosts.DropOnto([Row(hosts, "Alpha")], Row(hosts, "Inner"), before: false);
        Assert.Equal(["Beta", "Alpha"], hosts.Tree.Root.Groups.Select(g => g.Name));

        // A folder with a host inside it, both selected: the host goes along, it doesn't leave the folder.
        await hosts.DropOnto([Row(hosts, "Inner"), Row(hosts, "i1")], Row(hosts, "Beta"), before: false);
        Assert.Equal("Beta", Folder(hosts, "Inner").Parent!.Name);
        Assert.Equal(["i1"], HostsOf(Folder(hosts, "Inner")));

        // Empty space: the top level. Recent takes nothing; Favourites adds, the host stays where it is.
        await hosts.DropOnto([Row(hosts, "a2")], null, before: false);
        Assert.Equal(["a2", "top"], hosts.Tree.Root.Hosts.Select(h => h.Name).Order());
        hosts.MarkUsed(hosts.Tree.Find("b1")!);
        await hosts.DropOnto([Row(hosts, "a3")], hosts.Rows.First(r => r.Section == "recent"), before: false);
        Assert.Equal("Alpha", hosts.Tree.Find("a3")!.Group!.Name);
        await hosts.DropOnto([Row(hosts, "a3")], hosts.Rows.First(r => r.Section == "recent" && r.Host is not null), before: true);
        Assert.Equal("Alpha", hosts.Tree.Find("a3")!.Group!.Name);
        hosts.SetFavorite(hosts.Tree.Find("b1")!, true);
        await hosts.DropOnto([Row(hosts, "a3")], hosts.Rows.First(r => r.Section == "favorites"), before: false);
        Assert.True(hosts.IsFavorite(hosts.Tree.Find("a3")!));
        Assert.Equal("Alpha", hosts.Tree.Find("a3")!.Group!.Name);
    }));

    [Fact]
    public Task Reordering_rewrites_only_what_moved() => Sta.Run(() => Run(async (hosts, _, store) =>
    {
        // Every file rewritten is a line in the workspace's git history: moving one host into a folder leaves its siblings' files alone.
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var alpha = Directory.GetFiles(Folder(hosts, "Alpha").Path, "*" + WorkspaceStore.HostExt);
        foreach (var f in alpha) File.SetLastWriteTimeUtc(f, old);
        await hosts.DropOnto([Row(hosts, "b1")], Row(hosts, "Alpha"), before: false);
        Assert.Equal(["a1", "a2", "a3", "b1"], HostsOf(Folder(hosts, "Alpha")));
        Assert.Equal([0, 1, 2, 3], Folder(hosts, "Alpha").Hosts.Select(h => h.Seq));
        Assert.All(alpha, f => Assert.Equal(old, File.GetLastWriteTimeUtc(f)));

        // Already there, or already sorted: nothing is written.
        await hosts.DropOnto([Row(hosts, "a1")], Row(hosts, "Alpha"), before: false);
        await hosts.SortAsync(Folder(hosts, "Alpha"));
        Assert.Equal(["a1", "a2", "a3", "b1"], HostsOf(Folder(hosts, "Alpha")));
        Assert.All(alpha, f => Assert.Equal(old, File.GetLastWriteTimeUtc(f)));
        Assert.Empty(store.LoadHosts().Notices);
    }));

    [Fact]
    public Task Sort_and_move_to_a_new_folder() => Sta.Run(() => Run(async (hosts, _, _) =>
    {
        await hosts.DropOnto([Row(hosts, "a3")], Row(hosts, "a1"), before: true);
        Assert.Equal(["a3", "a1", "a2"], HostsOf(Folder(hosts, "Alpha")));
        await hosts.SortFolderCommand.ExecuteAsync(Row(hosts, "Alpha"));
        Assert.Equal(["a1", "a2", "a3"], HostsOf(Folder(hosts, "Alpha")));
        await hosts.DropOnto([Row(hosts, "Beta")], Row(hosts, "Alpha"), before: true);
        await hosts.SortFolderCommand.ExecuteAsync(null); // the top level
        Assert.Equal(["Alpha", "Beta"], hosts.Tree.Root.Groups.Select(g => g.Name));

        hosts.Selection = [Row(hosts, "a1"), Row(hosts, "a2")];
        Ui.ContentDialogOverride = d =>
        {
            ((StackPanel)d.Content!).Children.OfType<TextBox>().Single().Text = "Web tier";
            return Task.FromResult(FAContentDialogResult.Primary);
        };
        await hosts.MoveToNewFolderCommand.ExecuteAsync(null);
        await hosts.WhenIdle;
        var folder = Folder(hosts, "Web tier");
        Assert.Equal("Alpha", folder.Parent!.Name); // next to where they were
        Assert.Equal(["a1", "a2"], HostsOf(folder));
        Assert.Equal(["a3"], HostsOf(Folder(hosts, "Alpha")));
    }));

    [Fact]
    public Task Selection_folder_rows_and_collapsed_folders_survive() => Sta.Run(() => Run(async (hosts, pane, _) =>
    {
        var list = pane.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "List");
        hosts.Selected = Row(hosts, "a1");
        list.Selection.Select(hosts.Rows.IndexOf(Row(hosts, "a2")));
        await Settle();
        Assert.Equal(["a1", "a2"], hosts.SelectedHosts().Select(h => h.Name));

        // A bulk edit reads the tree again: new rows, the same two selected, in the list too, so the next edit needs no reselecting.
        await hosts.UpdateHostsAsync(hosts.SelectedHosts(), h => h.Labels.Add("bulk"), "bulk");
        await Settle();
        Assert.Equal(["a1", "a2"], list.SelectedItems!.OfType<HostNode>().Select(n => n.Name));
        Assert.Equal(["a1", "a2"], hosts.SelectedHosts().Select(h => h.Name));
        Assert.All(hosts.SelectedHosts(), h => Assert.Contains("bulk", h.Labels));
        Assert.Equal("2 selected", hosts.CardTitle);
        Assert.True(hosts.IsBulkCard);

        // A favourite or a recent changes the sections only: the folders' rows and the selection stay as they are.
        var row = Row(hosts, "b1");
        hosts.SetFavorite(hosts.Tree.Find("b1")!, true);
        hosts.MarkUsed(hosts.Tree.Find("b1")!);
        await Settle();
        Assert.Same(row, Row(hosts, "b1"));
        Assert.True(row.IsFavorite);
        Assert.Equal(["a1", "a2"], list.SelectedItems!.OfType<HostNode>().Select(n => n.Name));

        // Collapsing is remembered: through a reload, and in local state for the next session.
        hosts.ToggleCommand.Execute(Row(hosts, "Alpha"));
        Assert.DoesNotContain(hosts.Rows, r => r.Name == "a3" && r.Section is null);
        await hosts.ReloadAsync();
        Assert.False(Row(hosts, "Alpha").IsExpanded);
        Assert.DoesNotContain(hosts.Rows, r => r.Name == "a3" && r.Section is null);
        hosts.ToggleCommand.Execute(Row(hosts, "Alpha"));
        Assert.Contains(hosts.Rows, r => r.Name == "a3" && r.Section is null);

        hosts.ToggleAllFoldersCommand.Execute(null);
        Assert.All(hosts.Rows, r => Assert.True(r.CanExpand || r.Name == "top"));
        hosts.ToggleAllFoldersCommand.Execute(null);
        Assert.Contains(hosts.Rows, r => r.Name == "i1");

        hosts.ToggleCommand.Execute(Row(hosts, "Beta"));
        var beta = Folder(hosts, "Beta").Id.ToString();
        var state = Path.Combine(hosts.Root, ".postfree", "state.json");
        Assert.DoesNotContain(beta, File.ReadAllText(state), StringComparison.Ordinal); // no write per click
        await hosts.Owner.CloseAsync();
        Assert.Contains(beta, File.ReadAllText(state), StringComparison.Ordinal);
    }));

    [Fact]
    public Task Status_filters_and_search_words() => Sta.Run(() => Run(async (hosts, _, store) =>
    {
        Assert.StartsWith("6 hosts", hosts.StatusText, StringComparison.Ordinal);
        Assert.False(hosts.IsFiltered);

        // Several words must all match, over the environment and the folder too.
        hosts.Filter = "prod web";
        await Until(() => hosts.Rows.Any(r => r.Name == "a1") && !hosts.Rows.Any(r => r.Name == "a3"), "two search words");
        Assert.Equal("1 of 6 hosts", hosts.StatusText);
        hosts.Filter = "beta";
        await Until(() => hosts.Rows.Any(r => r.Name == "b1") && !hosts.Rows.Any(r => r.Name == "a1"), "the folder's name");
        hosts.Filter = "zzzzqq";
        await Until(() => hosts.NoMatches, "nothing found");
        Assert.Equal("0 of 6 hosts", hosts.StatusText);
        hosts.ClearFiltersCommand.Execute(null);
        await Until(() => !hosts.NoMatches && hosts.Rows.Any(r => r.Name == "top"), "the cleared filters");

        // A host added or edited elsewhere is checked without a refresh (the pane is showing); Down filters the ones without answer.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var open = ((IPEndPoint)listener.LocalEndpoint).Port;
        store.Save(new HostModel { Name = "up", Address = "127.0.0.1", Port = open }, store.HostsPath);
        store.Save(new HostModel { Name = "down", Address = "127.0.0.1", Port = 1 }, store.HostsPath);
        store.Save(new HostModel { Name = "unresolved", Address = "{{nothing}}" }, store.HostsPath);
        await hosts.ReloadAsync();
        await Until(() => Row(hosts, "up").Reach == ReachState.Up && Row(hosts, "down").Reach == ReachState.Down, "the new hosts' checks");
        Assert.Equal(ReachState.Unknown, Row(hosts, "unresolved").Reach);
        Assert.True(hosts.DownCount >= 1);
        Assert.True(hosts.HasDown);
        await Until(() => hosts.StatusText.Contains("1 up", StringComparison.Ordinal), "the status line");
        hosts.OnlyDown = true;
        Assert.True(hosts.IsFiltered);
        Assert.Contains(hosts.Rows, r => r.Name == "down");
        Assert.DoesNotContain(hosts.Rows, r => r.Name is "up" or "unresolved");
        hosts.ClearFiltersCommand.Execute(null);
        Assert.False(hosts.OnlyDown);
        Assert.Contains(hosts.Rows, r => r.Name == "up");
    }));

    [Fact]
    public Task The_card_describes_the_selection() => Sta.Run(() => Run(async (hosts, _, _) =>
    {
        Assert.False(hosts.HasCard);
        hosts.Selected = Row(hosts, "top");
        Assert.True(hosts.IsHostCard);
        Assert.Equal("top", hosts.CardTitle);
        Assert.Contains("via a1", hosts.CardDetail, StringComparison.Ordinal);
        Assert.Contains(hosts.CardActions, a => a.Action.Id == HostActions.Terminal);
        hosts.Selected = Row(hosts, "Alpha");
        Assert.True(hosts.IsBulkCard);
        Assert.Equal(("Alpha", "4 hosts"), (hosts.CardTitle, hosts.CardDetail));
        await hosts.DropOnto([Row(hosts, "i1")], null, before: false);
        await hosts.DropOnto([Row(hosts, "a1"), Row(hosts, "a2"), Row(hosts, "a3")], null, before: false);
        hosts.Selected = Row(hosts, "Alpha");
        Assert.True(hosts.HasCard);
        Assert.False(hosts.IsBulkCard);
        Assert.Equal("No hosts in this folder yet", hosts.CardDetail);
    }));

    [Fact]
    public Task Sign_in_of_many_hosts_changes_only_what_is_filled_in() => Sta.Run(() => Run(async (hosts, _, _) =>
    {
        var bastion = hosts.Tree.Find("b1")!;
        hosts.Selection = [Row(hosts, "a1"), Row(hosts, "a2")];
        Ui.ShowDialogOverride = w =>
        {
            var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
            form["User"].Value = "deploy";
            form["Sign in with"].Value = HostDialogViewModel.AuthChoices.Single(c => c.Value == SshAuthKind.PrivateKey).Label;
            Assert.False(form.TryAccept()); // the key file is missing
            form["Private key file"].Value = "~/.ssh/deploy";
            form["Password"].Value = "s3cret-bulk";
            form["Jump host"].Value = bastion.Name;
            Assert.True(form.TryAccept());
            return Task.FromResult<bool?>(true);
        };
        await hosts.EditSignInCommand.ExecuteAsync(null);
        Ui.ShowDialogOverride = null;
        await hosts.WhenIdle;
        foreach (var name in (string[])["a1", "a2"])
        {
            var h = hosts.Tree.Find(name)!;
            Assert.Equal(("deploy", SshAuthKind.PrivateKey, "~/.ssh/deploy", bastion.Id), (h.User, h.Auth, h.KeyPath, h.JumpHosts.Single()));
            Assert.Equal("s3cret-bulk", hosts.Password(h));
            Assert.DoesNotContain("s3cret-bulk", File.ReadAllText(h.Path), StringComparison.Ordinal);
            Assert.Equal(["web"], h.Labels); // untouched
        }

        // Nothing filled in: nothing changes.
        hosts.Selection = [Row(hosts, "a1")];
        Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(true);
        await hosts.EditSignInCommand.ExecuteAsync(null);
        Ui.ShowDialogOverride = null;
        await hosts.WhenIdle;
        var a1 = hosts.Tree.Find("a1")!;
        Assert.Equal(("deploy", SshAuthKind.PrivateKey, bastion.Id), (a1.User, a1.Auth, a1.JumpHosts.Single()));
    }));

    [Fact]
    public Task Deleting_a_jump_host_says_who_uses_it() => Sta.Run(() => Run(async (hosts, _, _) =>
    {
        string? asked = null;
        Ui.ContentDialogOverride = d =>
        {
            asked = d.Content?.ToString();
            return Task.FromResult(FAContentDialogResult.None);
        };
        await hosts.DeleteCommand.ExecuteAsync(Row(hosts, "a1"));
        Assert.Contains("top jumps through this", asked, StringComparison.Ordinal);
        Assert.NotNull(hosts.Tree.Find("a1"));

        // A folder and a host inside it: asked once, both gone without an error.
        Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
        hosts.Selection = [Row(hosts, "Inner"), Row(hosts, "i1")];
        await hosts.DeleteCommand.ExecuteAsync(null);
        Assert.Null(hosts.Tree.Find("i1"));
        Assert.DoesNotContain(hosts.Tree.AllGroups(), g => g.Name == "Inner");
    }));

    [Fact]
    public void Label_box_completes_the_last_word()
    {
        Assert.True(HostDialogViewModel.MatchesLastLabel("web, ng", "nginx"));
        Assert.True(HostDialogViewModel.MatchesLastLabel("NG", "nginx"));
        Assert.False(HostDialogViewModel.MatchesLastLabel("web, ", "nginx"));
        Assert.False(HostDialogViewModel.MatchesLastLabel("nginx, we", "nginx"));
        Assert.Equal("web, nginx", HostDialogViewModel.CompleteLastLabel("web, ng", "nginx"));
        Assert.Equal("nginx", HostDialogViewModel.CompleteLastLabel("ng", "nginx"));
        Assert.Equal(Enum.GetValues<SshAuthKind>().Order(), HostDialogViewModel.AuthChoices.Select(c => c.Value).Order());
    }

    [Fact]
    public void Row_list_changes_only_the_run_that_differs()
    {
        RowList<string> rows = new(["a", "b", "c", "d"]);
        List<System.Collections.Specialized.NotifyCollectionChangedEventArgs> events = [];
        rows.CollectionChanged += (_, e) => events.Add(e);
        rows.Update(["a", "x", "y", "d"]);
        Assert.Equal(["a", "x", "y", "d"], rows);
        Assert.Equal(2, events.Count);
        Assert.Equal((2, 1), (events[0].OldItems!.Count, events[0].OldStartingIndex));
        Assert.Equal((2, 1), (events[1].NewItems!.Count, events[1].NewStartingIndex));
        events.Clear();
        rows.Update(["a", "x", "y", "d"]);
        Assert.Empty(events);
        rows.Update(["new", "a", "x", "y", "d"]);
        Assert.Equal(["new", "a", "x", "y", "d"], rows);
        Assert.Single(events); // only an insert
        events.Clear();
        rows.Update(["p", "q"]);
        Assert.Equal(["p", "q"], rows);
        Assert.Single(events); // nothing shared: one reset
    }
}
