using PostFree.Core.Git;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class BranchSwitchTests
{
    /// <summary>The reload after a checkout reads only the files it changed; the live model must still equal a full read of the branch.</summary>
    [Fact]
    public Task Switching_branches_leaves_the_model_equal_to_the_files() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-branch-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Branches");
            var store = new WorkspaceStore(root);
            var col = store.CreateCollection(created, "Shop");
            var folder = store.CreateFolder(col, "Orders");
            var requests = Enumerable.Range(0, 6).Select(i => store.CreateRequest(folder, $"R{i}")).ToList();
            var author = new GitAuthor("T", "t@example.com");
            var git = GitSync.Init(root, author);
            git.CreateBranch("feature");
            requests[0].Url = "http://feature/0";
            store.Save(requests[0]);
            File.Delete(requests[1].Path);
            store.CreateRequest(folder, "Added on feature");
            git.CommitAll("feature", author);
            git.Checkout("main");

            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            while (ws.Git is null) await Task.Delay(20);
            var kept = ws.FindItem(requests[2].Id);

            foreach (var branch in new[] { "feature", "main", "feature" })
            {
                Assert.True(await ws.SwitchBranchAsync(branch));
                var expected = new WorkspaceStore(root).Load().AllItems().Select(Describe).Order().ToList();
                Assert.Equal(expected, ws.Workspace.AllItems().Select(Describe).Order().ToList());
            }
            Assert.Same(kept, ws.FindItem(requests[2].Id)); // unchanged items keep their identity
            await ws.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    static string Describe(TreeItem item) =>
        $"{item.Id} {item.Name} {item.Parent?.Id} {Path.GetFullPath(item.Path)} {(item as RequestItem)?.Url}";
}
