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

    /// <summary>Init and Clone stage and write files on several handles and merge their indexes (ParallelIndex): with enough files to
    /// split, the result must be what a plain stage or checkout gives — every file committed byte for byte, a clean status, and an
    /// index whose stat data lets the next commit skip unchanged files.</summary>
    [Fact]
    public void Init_and_clone_of_many_files_commit_every_byte_and_leave_a_clean_index()
    {
        var root = Path.Combine(_dir, "many");
        var ws = WorkspaceStore.Create(root, "Many");
        var store = new WorkspaceStore(root);
        for (var c = 0; c < 3; c++)
        {
            var folder = store.CreateFolder(store.CreateCollection(ws, $"Col {c}"), "Nested [x]");
            for (var r = 0; r < 100; r++) store.CreateRequest(r % 2 == 0 ? folder : folder.Parent!, $"Req {r} *");
        }
        Directory.CreateDirectory(Path.Combine(root, WorkspaceStore.LocalDir));
        File.WriteAllText(Path.Combine(root, WorkspaceStore.LocalDir, "secrets.json"), "{}");
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + WorkspaceStore.LocalDir + Path.DirectorySeparatorChar))
            .ToDictionary(f => Path.GetRelativePath(root, f), File.ReadAllBytes);

        var git = GitSync.Init(root, Alice);
        AssertClean(root, files.Count);
        Assert.Null(git.CommitAll("noop", Alice));
        git.SetRemote(Remote);
        Assert.True(git.Sync(Alice).Pushed);

        var clone = GitSync.Clone(Remote, Path.Combine(_dir, "many-clone"));
        AssertClean(clone.Root, files.Count);
        foreach (var (rel, bytes) in files) Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(clone.Root, rel)));
        Assert.Null(clone.CommitAll("noop", Bob));

        static void AssertClean(string root, int count)
        {
            using var repo = new LibGit2Sharp.Repository(root);
            Assert.Equal(count, repo.Index.Count);
            Assert.Equal(count, repo.Head.Tip.Tree.Count == 0 ? 0 : CountBlobs(repo.Head.Tip.Tree));
            Assert.DoesNotContain(repo.RetrieveStatus(new LibGit2Sharp.StatusOptions()), e => e.State != LibGit2Sharp.FileStatus.Ignored);
        }

        static int CountBlobs(LibGit2Sharp.Tree tree) => tree.Sum(e => e.Target is LibGit2Sharp.Tree t ? CountBlobs(t) : 1);
    }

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

    static string[] Tracked(string root) =>
        [.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => !f.StartsWith(".git/", StringComparison.Ordinal) && !f.StartsWith(WorkspaceStore.LocalDir + "/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)];

    static void AssertSameFiles(string expected, string actual)
    {
        Assert.Equal(Tracked(expected), Tracked(actual));
        foreach (var f in Tracked(expected))
        {
            var bytes = File.ReadAllBytes(Path.Combine(actual, f));
            Assert.Equal(File.ReadAllBytes(Path.Combine(expected, f)), bytes);
            Assert.DoesNotContain((byte)13, bytes);
        }
    }

    [Fact]
    public void Clones_and_pulls_check_out_the_exact_LF_bytes_whatever_core_autocrlf_says()
    {
        var (a, rootA) = Publish();
        var b = GitSync.Clone(Remote, Path.Combine(_dir, "b"));
        AssertSameFiles(rootA, b.Root);
        Edit(rootA, "One", "http://lf");
        a.Sync(Alice);
        Assert.True(b.Sync(Bob).Pulled);
        AssertSameFiles(rootA, b.Root);
        Assert.Null(b.CommitAll("nothing changed", Bob)); // checkout didn't leave line-ending churn behind
        using var repo = new LibGit2Sharp.Repository(b.Root);
        Assert.False(repo.Config.Get<bool>("core.autocrlf", LibGit2Sharp.ConfigurationLevel.Local).Value); // machine config can't turn it on
    }

    [Fact]
    public void Manual_merge_takes_the_written_content_and_both_sides_converge()
    {
        var (a, rootA) = Publish();
        var b = GitSync.Clone(Remote, Path.Combine(_dir, "b"));
        Edit(rootA, "One", "http://a");
        a.Sync(Alice);
        Edit(b.Root, "One", "http://b");
        var path = Assert.Single(b.Sync(Bob).Conflicts);

        Assert.Contains("http://b", b.FileAt("HEAD", path));
        Assert.Contains("http://a", b.FileAt("MERGE_HEAD", path));
        var merged = b.FileAt("HEAD", path)!.Replace("http://b", "http://merged");
        b.ResolveConflict(path, merged);
        Assert.Empty(b.Conflicts());
        Assert.True(b.CompleteMerge(Bob).Pushed);

        a.Sync(Alice);
        Assert.Equal("http://merged", Url(rootA, "One"));
        AssertSameFiles(rootA, b.Root);
    }

    [Fact]
    public void Take_theirs_resolution_converges_on_the_remote_version()
    {
        var (a, rootA) = Publish();
        var b = GitSync.Clone(Remote, Path.Combine(_dir, "b"));
        Edit(rootA, "One", "http://a");
        a.Sync(Alice);
        Edit(b.Root, "One", "http://b");
        var path = Assert.Single(b.Sync(Bob).Conflicts);
        b.ResolveConflict(path, keepMine: false);
        var done = b.CompleteMerge(Bob);
        Assert.False(done.HasConflicts);
        Assert.Equal("http://a", Url(b.Root, "One"));
        a.Sync(Alice);
        AssertSameFiles(rootA, b.Root);
    }

    [Fact]
    public void Delete_vs_modify_conflicts_resolve_either_way()
    {
        var (a, rootA) = Publish();
        var b = GitSync.Clone(Remote, Path.Combine(_dir, "b"));
        var wsA = new WorkspaceStore(rootA);
        var loaded = wsA.Load();
        wsA.Delete(loaded, loaded.Collections[0].Requests.Single(r => r.Name == "One"));
        a.Sync(Alice);
        Edit(b.Root, "One", "http://b");

        var path = Assert.Single(b.Sync(Bob).Conflicts);
        Assert.Null(b.FileAt("MERGE_HEAD", path)); // their side deleted it
        b.ResolveConflict(path, keepMine: true); // keep the edited request
        Assert.True(b.CompleteMerge(Bob).Pushed);
        a.Sync(Alice);
        Assert.Equal("http://b", Url(rootA, "One"));

        // Now the other way round: B deletes, A edits, A takes theirs (the delete).
        var wsB = new WorkspaceStore(b.Root);
        loaded = wsB.Load();
        wsB.Delete(loaded, loaded.Collections[0].Requests.Single(r => r.Name == "One"));
        b.Sync(Bob);
        Edit(rootA, "One", "http://a2");
        Assert.Equal([path], a.Sync(Alice).Conflicts);
        a.ResolveConflict(path, keepMine: false);
        Assert.True(a.CompleteMerge(Alice).Pushed);
        Assert.False(File.Exists(Path.Combine(rootA, path)));
        b.Sync(Bob);
        AssertSameFiles(rootA, b.Root);
    }

    [Fact]
    public void Rename_on_one_side_and_edit_on_the_other_merge_into_the_renamed_edited_file()
    {
        var (a, rootA) = Publish();
        var b = GitSync.Clone(Remote, Path.Combine(_dir, "b"));
        var storeA = new WorkspaceStore(rootA);
        var ws = storeA.Load();
        var col = ws.Collections[0];
        var folder = storeA.CreateFolder(col, "Sub");
        storeA.Move(col.Requests.Single(r => r.Name == "One"), folder);
        storeA.Rename(folder.Requests.Single(), "One renamed");
        a.Sync(Alice);
        Edit(b.Root, "One", "http://b");

        var result = b.Sync(Bob);
        Assert.False(result.HasConflicts);
        Assert.True(result.Pushed);
        a.Sync(Alice);
        var moved = new WorkspaceStore(rootA).Load().Collections[0].Folders.Single().Requests.Single();
        Assert.Equal(("One renamed", "http://b"), (moved.Name, moved.Url));
        Assert.False(File.Exists(Path.Combine(b.Root, "collections/API/One.req.json")));
        AssertSameFiles(rootA, b.Root);
    }

    [Fact]
    public void Abort_merge_drops_files_the_merge_brought_in()
    {
        var (a, rootA) = Publish();
        var b = GitSync.Clone(Remote, Path.Combine(_dir, "b"));
        var storeA = new WorkspaceStore(rootA);
        storeA.CreateRequest(storeA.Load().Collections[0], "Three");
        Edit(rootA, "One", "http://a");
        a.Sync(Alice);
        Edit(b.Root, "One", "http://b");
        Assert.NotEmpty(b.Sync(Bob).Conflicts);

        b.AbortMerge();
        Assert.False(File.Exists(Path.Combine(b.Root, "collections/API/Three.req.json")));
        Assert.Null(b.CommitAll("nothing left over", Bob));
        Assert.Equal("http://b", Url(b.Root, "One"));
    }

    [Fact]
    public void Local_state_is_never_committed_even_when_the_gitignore_is_gone()
    {
        var (a, rootA) = Publish();
        File.Delete(Path.Combine(rootA, ".gitignore")); // e.g. a teammate removed it
        var local = Path.Combine(rootA, WorkspaceStore.LocalDir);
        Directory.CreateDirectory(Path.Combine(local, "responses"));
        File.WriteAllText(Path.Combine(local, "state.json"), "{\"secrets\":\"s3cret\"}");
        File.WriteAllText(Path.Combine(local, "responses", "r.json"), "{}");
        Edit(rootA, "One", "http://a");
        Assert.True(a.Sync(Alice).Pushed);

        using var bare = new LibGit2Sharp.Repository(Remote);
        foreach (var c in bare.Commits.QueryBy(new LibGit2Sharp.CommitFilter { IncludeReachableFrom = bare.Branches["main"] }))
            Assert.DoesNotContain(Walk(c.Tree), p => p.StartsWith(WorkspaceStore.LocalDir, StringComparison.Ordinal));

        static IEnumerable<string> Walk(LibGit2Sharp.Tree tree) =>
            tree.SelectMany(e => e.TargetType == LibGit2Sharp.TreeEntryTargetType.Tree ? Walk((LibGit2Sharp.Tree)e.Target).Prepend(e.Path) : [e.Path]);
    }
}
