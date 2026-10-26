using PostFree.Core.Git;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

public sealed class GitTests : IDisposable
{
    static readonly GitAuthor Alice = new("Alice", "alice@example.com"), Bob = new("Bob", "bob@example.com");

    readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-git-" + Guid.NewGuid().ToString("N"));
    string Remote => Path.Combine(_dir, "remote.git");

    public GitTests()
    {
        LibGit2Sharp.Repository.Init(Remote, isBare: true);
        using var bare = new LibGit2Sharp.Repository(Remote);
        bare.Refs.UpdateTarget("HEAD", "refs/heads/main"); // same as server-created repos
    }

    public void Dispose()
    {
        // git objects are read-only on Windows
        foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_dir, recursive: true);
    }

    /// <summary>A workspace with one collection and two requests, published to the empty bare remote.</summary>
    (GitSync Git, string Root) Publish()
    {
        var root = Path.Combine(_dir, "a");
        var ws = WorkspaceStore.Create(root, "Shared");
        var store = new WorkspaceStore(root);
        var col = store.CreateCollection(ws, "API");
        store.CreateRequest(col, "One");
        store.CreateRequest(col, "Two");
        var git = GitSync.Init(root, Alice);
        Assert.False(git.HasRemote);
        git.SetRemote(Remote);
        var result = git.Sync(Alice);
        Assert.True(result.Pushed);
        using (var bare = new LibGit2Sharp.Repository(Remote)) Assert.NotNull(bare.Branches["main"]); // server repos expect main
        return (git, root);
    }

    static void Edit(string root, string name, string url)
    {
        var store = new WorkspaceStore(root);
        var req = store.Load().Collections[0].Requests.Single(r => r.Name == name);
        req.Url = url;
        store.Save(req);
    }

    static string Url(string root, string name) =>
        new WorkspaceStore(root).Load().Collections[0].Requests.Single(r => r.Name == name).Url;

    [Fact]
    public void Publishing_to_empty_remote_then_clone_sees_workspace_and_ignores_local_state()
    {
        var (a, rootA) = Publish();
        Directory.CreateDirectory(Path.Combine(rootA, WorkspaceStore.LocalDir));
        File.WriteAllText(Path.Combine(rootA, WorkspaceStore.LocalDir, "secrets.json"), "{}");

        Assert.Null(a.CommitAll("noop", Alice));
        Assert.True(a.HasRemote);
        GitSync.Init(rootA, Alice); // no-op on an existing repo
        Assert.Single(a.History());

        var b = GitSync.Clone(Remote, Path.Combine(_dir, "b"));
        var loaded = new WorkspaceStore(b.Root).Load();
        Assert.Equal(["One", "Two"], loaded.Collections.Single().Requests.Select(r => r.Name));
        Assert.False(Directory.Exists(Path.Combine(b.Root, WorkspaceStore.LocalDir)));
        var nothingNew = b.Sync(Bob);
        Assert.Equal((false, false), (nothingNew.Pulled, nothingNew.Pushed));
    }

    [Fact]
    public void Cloning_an_empty_remote_then_creating_a_workspace_publishes_main()
    {
        var git = GitSync.Clone(Remote, Path.Combine(_dir, "empty"));
        WorkspaceStore.Create(git.Root, "Fresh");
        Assert.NotNull(git.CommitAll("Create workspace", Alice));
        Assert.True(git.Sync(Alice).Pushed);
        using var bare = new LibGit2Sharp.Repository(Remote);
        Assert.NotNull(bare.Branches["main"]);
    }

    [Fact]
    public void Two_clones_editing_different_files_both_see_each_others_changes()
    {
        var (a, rootA) = Publish();
        var b = GitSync.Clone(Remote, Path.Combine(_dir, "b"));

        Edit(rootA, "One", "http://a");
        Assert.NotNull(a.CommitAll("edit one", Alice));
        Edit(b.Root, "Two", "http://b");
        Assert.NotNull(b.CommitAll("edit two", Bob));

        Assert.False(a.Sync(Alice).HasConflicts);
        var bResult = b.Sync(Bob);
        Assert.Equal((false, true, true), (bResult.HasConflicts, bResult.Pulled, bResult.Pushed));
        Assert.True(a.Sync(Alice).Pulled);

        Assert.Equal(("http://a", "http://b"), (Url(b.Root, "One"), Url(b.Root, "Two")));
        Assert.Equal(("http://a", "http://b"), (Url(rootA, "One"), Url(rootA, "Two")));
    }

    [Fact]
    public void Same_file_conflict_is_reported_then_resolved_keep_mine_and_pushed()
    {
        var (a, rootA) = Publish();
        var b = GitSync.Clone(Remote, Path.Combine(_dir, "b"));
        Edit(rootA, "One", "http://a");
        a.Sync(Alice);
        Edit(b.Root, "One", "http://b"); // uncommitted: Sync commits it first

        var conflict = b.Sync(Bob);
        var path = Assert.Single(conflict.Conflicts);
        Assert.Equal("collections/API/One.req.json", path);
        Assert.Null(b.CommitAll("auto-save must not commit markers", Bob));

        b.AbortMerge();
        Assert.Empty(b.Conflicts());
        Assert.Equal("http://b", Url(b.Root, "One"));

        Assert.Equal([path], b.Sync(Bob).Conflicts); // conflict again
        Assert.True(b.CompleteMerge(Bob).HasConflicts); // unresolved: refuses
        b.ResolveConflict(path, keepMine: true);
        var done = b.CompleteMerge(Bob);
        Assert.Equal((false, true), (done.HasConflicts, done.Pushed));

        a.Sync(Alice);
        Assert.Equal("http://b", Url(rootA, "One"));
    }

    [Fact]
    public void History_of_one_file_lists_its_commits_and_restores_old_versions()
    {
        var (a, rootA) = Publish();
        const string path = "collections/API/One.req.json";
        Edit(rootA, "One", "http://v1");
        var v1 = a.CommitAll("v1", Alice)!;
        Edit(rootA, "Two", "http://other");
        a.CommitAll("other file", Bob);
        Edit(rootA, "One", "http://v2");
        a.CommitAll("v2", Bob);

        var history = a.History(path);
        Assert.Equal(["v2", "v1", "Initial commit"], history.Select(h => h.Message));
        Assert.Equal("Bob", history[0].Author);
        Assert.Equal(4, a.History(max: 10).Count);
        Assert.Contains("http://v1", a.FileAt(v1, path));
        Assert.Null(a.FileAt(v1, "nope.json"));

        a.Restore(v1, path);
        Assert.Equal("http://v1", Url(rootA, "One"));
    }
}
