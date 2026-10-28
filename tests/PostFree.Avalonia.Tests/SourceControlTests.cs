using FluentAvalonia.UI.Controls;
using PostFree.Core.Git;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>The Source Control pane and the sidebar's change marks: selective commit, undo, stash, tags, the history graph.</summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class SourceControlTests
{
    static string Generate(string root)
    {
        var ws = WorkspaceStore.Create(root, "Scm");
        var store = new WorkspaceStore(root);
        var folder = store.CreateFolder(store.CreateCollection(ws, "Shop"), "Orders");
        foreach (var name in new[] { "List", "Get" }) store.CreateRequest(folder, name);
        var author = new GitAuthor("T", "t@example.com");
        GitSync.Init(root, author).CommitAll("initial", author);
        return root;
    }

    static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Sta.Idle(20);
        Assert.True(condition(), what);
    }

    static void Edit(WorkspaceViewModel ws, RequestItem request, string url)
    {
        request.Url = url;
        ws.Store.Save(request);
        ws.ItemSaved(request, request.Name, ws);
    }

    [Fact]
    public Task Pane_commits_checked_files_marks_the_sidebar_and_stashes_and_tags() => Sta.Run(async () =>
    {
        var root = Generate(Path.Combine(Path.GetTempPath(), "pf-scm-" + Guid.NewGuid().ToString("N")));
        try
        {
            var settings = new AppSettings();
            settings.Preferences.AutoCommit = false;
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            while (ws.Git is null) await Task.Delay(20);
            var scm = ws.SourceControl;
            var folder = ws.Workspace.AllItems().OfType<Folder>().Single(f => f.Name == "Orders");
            var (list, get) = (folder.Requests.Single(r => r.Name == "List"), folder.Requests.Single(r => r.Name == "Get"));

            // Two edits: both listed (checked, with line counts), marked in the sidebar, the folders above them dotted.
            Edit(ws, list, "http://shop/list");
            Edit(ws, get, "http://shop/get");
            await Until(() => scm.Files.Count == 2, "both edits are listed");
            Assert.All(scm.Files, f => Assert.True(f.IsChecked));
            Assert.All(scm.Files, f => Assert.Matches(@"^\+\d+ −\d+$", f.Lines));
            Assert.Equal('M', ws.FindNode(list)!.GitMark);
            Assert.Equal(TreeNodeViewModel.ChildChangedMark, ws.FindNode(folder)!.GitMark);
            Assert.Equal(TreeNodeViewModel.ChildChangedMark, ws.FindNode(folder.Collection)!.GitMark);
            Assert.Equal("Local only", scm.SyncSummary);

            // Uncheck Get: the commit takes List only; Get stays listed and marked, List's mark clears.
            scm.Files.Single(f => f.Name == "Get").IsChecked = false;
            Assert.Null(scm.AllChecked);
            scm.CommitMessage = "Point List at the shop";
            await scm.CommitCommand.ExecuteAsync(null);
            Assert.Equal("Point List at the shop", await ws.RunGitAsync(g => g.History(null, 1)[0].Message));
            await Until(() => scm.Files.Count == 1, "only Get is left");
            Assert.Equal("Get", scm.Files[0].Name);
            Assert.Equal(default, ws.FindNode(list)!.GitMark);
            Assert.Equal('M', ws.FindNode(get)!.GitMark);
            await Until(() => scm.Recent.Count == 2, "the new commit is in the recent list");

            // Undo last commit: List's change comes back uncommitted, its message back into the box.
            await scm.UndoCommand.ExecuteAsync(null);
            Assert.Equal("Point List at the shop", scm.CommitMessage);
            await Until(() => scm.Files.Count == 2, "the undone change is listed again");

            // Stash (asked for a message), then pop: the files go back to the commit, then return.
            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
            await scm.StashCommand.ExecuteAsync(null);
            await Until(() => scm.Files.Count == 0 && scm.Stashes.Count == 1, "the changes are stashed");
            Assert.Equal("", ((RequestItem)ws.FindItem(list.Id)!).Url);
            await scm.PopStashCommand.ExecuteAsync(scm.Stashes[0]);
            await Until(() => scm.Files.Count == 2 && scm.Stashes.Count == 0, "the stash is back");
            Assert.Equal("http://shop/list", ((RequestItem)ws.FindItem(list.Id)!).Url);

            // Tags and the graph.
            Assert.True(await ws.CreateTagAsync("v1", null, null));
            var graph = new CommitGraphViewModel(ws);
            await graph.LoadAsync();
            Assert.Contains("tag: v1", graph.Items[0].Commit.Refs);
            Assert.NotNull(graph.Items[0].Row);
            graph.Search = "nothing like this";
            await Until(() => graph.Items.Count == 0, "the search filters the graph");
            graph.Search = "initial";
            await Until(() => graph.Items.Count == 1, "the search finds the commit");
            Assert.Null(graph.Items[0].Row); // a filtered list has no lanes

            // The pane builds and binds in the dock's template.
            var view = new SourceControlView { DataContext = scm };
            Assert.NotNull(view);
        }
        finally
        {
            Ui.ContentDialogOverride = null;
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // git object files are read-only
        }
    });
}
