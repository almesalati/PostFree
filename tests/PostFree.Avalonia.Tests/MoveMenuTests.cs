using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>Sidebar "Move to ▸" / "Move to collection ▸": nested folder submenus, relative to the collection, never into the node itself.</summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class MoveMenuTests
{
    [Fact]
    public Task Move_targets_nest_folders_and_skip_the_node_itself() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-move-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Move");
            var store = new WorkspaceStore(root);
            var c1 = store.CreateCollection(created, "C1");
            var f1 = store.CreateFolder(c1, "F1");
            var f1a = store.CreateFolder(f1, "F1a");
            store.CreateFolder(c1, "F2");
            store.CreateRequest(f1a, "R");
            var c2 = store.CreateCollection(created, "C2");
            store.CreateFolder(c2, "G");
            store.CreateCollection(created, "C3");
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            var all = ws.Workspace.AllItems().ToList();
            TreeNodeViewModel Node(string name) => ws.FindNode(all.Single(i => i.Name == name))!;

            var request = Node("R");
            var targets = request.MoveTargets;
            Assert.Equal(["Top level", "F1", "F2"], targets.Select(t => t.Label)); // no "C1 / …" paths
            Assert.Null(targets[1].Command); // F1 has a sub-folder: a submenu
            Assert.Equal(["Move here", "F1a"], targets[1].Children.Select(t => t.Label));
            Assert.False(targets[1].Children[1].Command!.CanExecute(null)); // F1a is where it already is
            Assert.Equal(["C2", "C3"], request.CollectionTargets.Select(t => t.Label));
            Assert.Equal(["Top level", "G"], request.CollectionTargets[0].Children.Select(t => t.Label));
            Assert.NotNull(request.CollectionTargets[1].Command); // no folders: moves on click

            // A folder never offers itself (or anything under it); its current parent is disabled.
            var folder = Node("F1").MoveTargets;
            Assert.Equal(["Top level", "F2"], folder.Select(t => t.Label));
            Assert.False(folder[0].Command!.CanExecute(null));

            targets[2].Command!.Execute(null);
            for (var i = 0; i < 20 && request.Item.Parent!.Name != "F2"; i++) await Sta.Idle(25); // the move runs async
            Assert.Equal("F2", request.Item.Parent!.Name);
            await ws.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });
}
