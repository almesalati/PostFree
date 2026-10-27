using System.Reflection;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Git;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Auto-commit off: edits stay uncommitted, the Uncommitted changes window commits and discards them, a branch switch asks.</summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class AutoCommitSettingTests
{
    static string Generate(string root)
    {
        var ws = WorkspaceStore.Create(root, "Commits");
        var store = new WorkspaceStore(root);
        var folder = store.CreateFolder(store.CreateCollection(ws, "Shop"), "Orders");
        foreach (var name in new[] { "List", "Get" })
        {
            var r = store.CreateRequest(folder, name);
            r.Url = "http://shop/" + name;
            store.Save(r);
        }
        var author = new GitAuthor("T", "t@example.com");
        GitSync.Init(root, author).CommitAll("initial", author);
        return root;
    }

    static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Sta.Idle(20);
        Assert.True(condition(), what);
    }

    static Dictionary<object, Window> Shown =>
        (Dictionary<object, Window>)typeof(Ui).GetField("Shown", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    /// <summary>A local edit through the funnel, as a tab's save does it.</summary>
    static void Edit(WorkspaceViewModel ws, RequestItem request, string url)
    {
        request.Url = url;
        ws.Store.Save(request);
        ws.ItemSaved(request, request.Name, ws);
    }

    [Fact]
    public Task Auto_commit_off_leaves_changes_for_the_commit_window_and_asks_before_a_branch_switch() => Sta.Run(async () =>
    {
        var root = Generate(Path.Combine(Path.GetTempPath(), "pf-autocommit-" + Guid.NewGuid().ToString("N")));
        List<string> asked = [];
        try
        {
            var settings = new AppSettings();
            settings.Preferences.AutoCommit = false;
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            while (ws.Git is null) await Task.Delay(20);
            Assert.False(ws.AutoCommit);
            Task<int> Commits() => ws.RunGitAsync(g => g.History().Count);
            var folder = ws.Workspace.AllItems().OfType<Folder>().Single(f => f.Name == "Orders");
            var (list, get) = (folder.Requests.Single(r => r.Name == "List"), folder.Requests.Single(r => r.Name == "Get"));

            // Adding a request: on disk, not committed, counted in the status bar and listed in Uncommitted changes.
            var added = (await ws.NewRequestAsync(folder, RequestKind.Http))!;
            await Until(() => ws.UncommittedCount == 1, "the new request is counted");
            Assert.Equal(1, await Commits());
            Assert.Equal("Add request to Orders", ws.SuggestedCommitMessage);
            ws.ShowUncommittedChanges();
            var (changes, window) = Shown.Single(p => p.Key is ChangesViewModel) is var (k, w) ? ((ChangesViewModel)k, w) : default;
            await Until(() => changes.Files.Count == 1, "the window lists the new request");
            Assert.Equal(FileChangeKind.Added, changes.Files[0].Kind);
            Assert.Equal(ws.RelativePathOf(added), changes.Files[0].Change.Path);
            Assert.Equal("Add request to Orders", changes.CommitMessage);

            // Commit from the window: one commit with that message, the list and the count clear.
            changes.CommitMessage = "Add the order request";
            await changes.CommitCommand.ExecuteAsync(null);
            Assert.Equal(2, await Commits());
            Assert.Equal("Add the order request", await ws.RunGitAsync(g => g.History(null, 1)[0].Message));
            await Until(() => changes.Files.Count == 0 && ws.UncommittedCount == 0, "the list clears after the commit");

            // Discard: the file and the live item go back to the last commit; the open window refreshed itself meanwhile.
            Edit(ws, list, "http://changed");
            await Until(() => changes.Files.Count == 1 && ws.UncommittedCount == 1, "the edit shows in the open window");
            changes.SelectedFile = changes.Files[0];
            Ui.ContentDialogOverride = d =>
            {
                asked.Add($"{d.Title}");
                return Task.FromResult(FAContentDialogResult.Primary);
            };
            await changes.DiscardCommand.ExecuteAsync(null);
            Assert.Equal(["Discard changes"], asked);
            Assert.Equal(await ws.RunGitAsync(g => g.FileAt("HEAD", ws.RelativePathOf(list)!)), File.ReadAllText(list.Path));
            Assert.Equal("http://shop/List", ((RequestItem)ws.FindItem(list.Id)!).Url);
            await Until(() => changes.Files.Count == 0 && ws.UncommittedCount == 0, "nothing left after the discard");

            // Branch switch with uncommitted changes asks: Cancel stays, Commit and switch commits first, Carry over keeps them.
            await ws.RunGitAsync(g => { g.CreateBranch("feature", checkout: false); return true; });
            Edit(ws, list, "http://list-v2");
            var answer = FAContentDialogResult.None;
            asked.Clear();
            Ui.ContentDialogOverride = d =>
            {
                asked.Add($"{d.Title}: {d.PrimaryButtonText} / {d.SecondaryButtonText}");
                return Task.FromResult(answer);
            };
            Assert.False(await ws.SwitchBranchAsync("feature"));
            Assert.Equal(["Switch branch: Commit and switch / Carry over"], asked);
            Assert.Equal("main", ws.CurrentBranch);
            Assert.Equal(2, await Commits());

            answer = FAContentDialogResult.Primary;
            Assert.True(await ws.SwitchBranchAsync("feature"));
            Assert.Equal("feature", ws.CurrentBranch);
            Assert.Equal("Update List", await ws.RunGitAsync(g => g.Log(null, "main", 1)[0].Message));
            Assert.Equal("http://shop/List", ((RequestItem)ws.FindItem(list.Id)!).Url); // feature predates the commit

            answer = FAContentDialogResult.Secondary;
            Edit(ws, get, "http://get-v2");
            Assert.True(await ws.SwitchBranchAsync("main"));
            Assert.Equal("main", ws.CurrentBranch);
            Assert.Equal("http://get-v2", ((RequestItem)ws.FindItem(get.Id)!).Url); // carried over, still uncommitted
            Assert.Contains("get-v2", File.ReadAllText(get.Path));
            await Until(() => ws.UncommittedCount == 1, "the carried change is still uncommitted");
            Assert.Equal(3, asked.Count);

            // Turning auto-commit back on (Preferences) commits what is pending.
            var commitsBefore = await Commits();
            new PreferencesViewModel(vm, settings, () => Task.CompletedTask).AutoCommit = true;
            Assert.True(ws.AutoCommit);
            for (var i = 0; i < 500 && await Commits() == commitsBefore; i++) await Sta.Idle(20);
            Assert.Equal(commitsBefore + 1, await Commits());
            Assert.Equal(0, await ws.RunGitAsync(g => g.ChangedFileCount()));
            Assert.Equal("Update Get", await ws.RunGitAsync(g => g.History(null, 1)[0].Message));
            await Until(() => ws.UncommittedCount == 0, "the count clears");

            window.Close();
            await ws.CloseAsync();
        }
        finally
        {
            Ui.ContentDialogOverride = null;
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // git object files are read-only
        }
    });
}
