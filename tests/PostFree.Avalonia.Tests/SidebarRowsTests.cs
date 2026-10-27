using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class SidebarRowsTests
{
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
            var tree = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "Tree");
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
}
