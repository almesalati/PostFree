using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class SidebarRowsTests
{
    /// <summary>The sidebar's tree list: the window adds its panes over a few dispatcher steps after Show, so wait for it.</summary>
    static async Task<ListBox> TreeOf(Window window)
    {
        for (var i = 0; i < 500; i++)
        {
            if (window.GetVisualDescendants().OfType<ListBox>().SingleOrDefault(l => l.Name == "Tree") is { } tree) return tree;
            await Sta.Idle(10);
        }
        throw new TimeoutException("The sidebar's tree list never appeared.");
    }

    /// <summary>
    /// Switching collection re-points the long-lived row slots (the list keeps its containers) and only adds or removes slots at the
    /// end; selection is the node's and follows it into whichever slot shows it.
    /// </summary>
    [Fact]
    public Task Collection_switch_keeps_row_slots_and_containers() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-rows-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Rows");
            var store = new WorkspaceStore(root);
            var small = store.CreateCollection(created, "Small");
            for (var i = 0; i < 3; i++) store.CreateRequest(small, "S" + i);
            var big = store.CreateCollection(created, "Big");
            for (var i = 0; i < 6; i++) store.CreateRequest(big, "B" + i);
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            var window = new MainWindow(vm, settings) { Width = 1200, Height = 800 };
            window.Show();
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            var sidebar = ws.Sidebar;
            sidebar.SelectCollection(ws.Workspace.Collections.Single(c => c.Name == "Small"));
            await sidebar.RebuildAsync(debounce: false);
            await Sta.Idle();
            var tree = await TreeOf(window);
            var slots = sidebar.Rows.ToList();
            var container = tree.ContainerFromIndex(0);
            Assert.Equal(["S0", "S1", "S2"], sidebar.Rows.Select(r => r.Node.Name));
            Assert.NotNull(container);

            List<NotifyCollectionChangedEventArgs> changes = [];
            sidebar.Rows.CollectionChanged += (_, e) => changes.Add(e);
            sidebar.SelectCollection(ws.Workspace.Collections.Single(c => c.Name == "Big"));
            await sidebar.RebuildAsync(debounce: false);
            await Sta.Idle();

            Assert.Equal(["B0", "B1", "B2", "B3", "B4", "B5"], sidebar.Rows.Select(r => r.Node.Name));
            Assert.Equal(slots, sidebar.Rows.Take(3));
            Assert.Same(container, tree.ContainerFromIndex(0));
            var add = Assert.Single(changes);
            Assert.Equal((NotifyCollectionChangedAction.Add, 3, 3), (add.Action, add.NewStartingIndex, add.NewItems!.Count));

            // Selection belongs to the node: it moves with the node to another slot, and back.
            var b4 = sidebar.Rows[4].Node;
            b4.IsSelected = true;
            Assert.True(sidebar.Rows[4].IsSelected);
            Assert.Same(b4, sidebar.Selected);
            await Sta.Idle();
            Assert.Same(sidebar.Rows[4], tree.SelectedItem);

            changes.Clear();
            sidebar.SelectCollection(ws.Workspace.Collections.Single(c => c.Name == "Small"));
            await sidebar.RebuildAsync(debounce: false);
            await Sta.Idle();
            Assert.Equal(slots, sidebar.Rows);
            var remove = Assert.Single(changes);
            Assert.Equal((NotifyCollectionChangedAction.Remove, 3, 3), (remove.Action, remove.OldStartingIndex, remove.OldItems!.Count));
            Assert.True(b4.IsSelected); // not shown, still selected for when its collection comes back
            Assert.All(sidebar.Rows, r => Assert.False(r.IsSelected));

            await ws.FlushOnExit();
            window.Close();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // git object files are read-only
        }
    });

    /// <summary>
    /// Expand all on a collapsed tree grows the list a few slots per dispatcher job (each slice's rows are built in their own
    /// layout), and collapsing and expanding again shows the same row controls: the panel recycles the containers, and a row built
    /// by an item template would be built again on every reuse.
    /// </summary>
    [Fact]
    public Task Expand_all_grows_in_slices_and_reuses_row_controls() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-rows-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Rows");
            var store = new WorkspaceStore(root);
            var collection = store.CreateCollection(created, "Big");
            for (var f = 0; f < 4; f++)
            {
                var folder = store.CreateFolder(collection, "F" + f);
                for (var i = 0; i < 30; i++) store.CreateRequest(folder, $"R{f}-{i}");
            }
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            var window = new MainWindow(vm, settings) { Width = 1200, Height = 800 };
            window.Show();
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var sidebar = vm.Workspace!.Sidebar;
            sidebar.SelectCollection(collection);
            sidebar.CollapseAllCommand.Execute(null);
            await Sta.Idle();
            Assert.Equal(4, sidebar.Rows.Count);
            var tree = await TreeOf(window);

            List<NotifyCollectionChangedEventArgs> changes = [];
            sidebar.Rows.CollectionChanged += (_, e) => changes.Add(e);
            HashSet<TreeRowView> built = [];
            for (var round = 0; round < 2; round++)
            {
                if (round > 0)
                {
                    sidebar.CollapseAllCommand.Execute(null);
                    await Sta.Idle();
                }
                changes.Clear();
                sidebar.ExpandAllCommand.Execute(null);
                await Sta.Idle();
                Assert.Equal(124, sidebar.Rows.Count);
                Assert.True(changes.Count > 1, "grown in more than one step");
                Assert.All(changes.Take(changes.Count - 1), c => Assert.InRange(c.NewItems!.Count, 1, 4));
                Assert.NotNull(tree.ContainerFromIndex(5));
                var shown = tree.GetVisualDescendants().OfType<TreeRowView>().ToList();
                if (round == 0) built.UnionWith(shown); // the first expand builds the rows the list never had
                else Assert.Subset(built, shown.ToHashSet());
            }

            await vm.Workspace.FlushOnExit();
            window.Close();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // git object files are read-only
        }
    });
}
