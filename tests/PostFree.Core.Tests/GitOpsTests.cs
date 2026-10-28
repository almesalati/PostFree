using PostFree.Core.Git;

namespace PostFree.Core.Tests;

/// <summary>Source control operations: working state, selective commit, amend / undo, revert, cherry-pick, reset, stashes, tags, graph.</summary>
public sealed class GitOpsTests : IDisposable
{
    static readonly GitAuthor Alice = new("Alice", "alice@example.com");

    readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-gitops-" + Guid.NewGuid().ToString("N"));
    readonly GitSync _git;

    string Root => _git.Root;

    public GitOpsTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "a.json"), "1\n2\n3\n");
        File.WriteAllText(Path.Combine(_dir, "b.json"), "x\n");
        _git = GitSync.Init(_dir, Alice);
    }

    public void Dispose()
    {
        foreach (var d in new[] { _dir, _dir + ".git" }.Where(Directory.Exists))
        {
            foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(d, recursive: true);
        }
    }

    void Write(string name, string text) => File.WriteAllText(Path.Combine(Root, name), text);
    string Read(string name) => File.ReadAllText(Path.Combine(Root, name));

    [Fact]
    public void State_lists_uncommitted_files_with_line_counts_and_selective_commit_takes_only_the_chosen_ones()
    {
        Write("a.json", "1\nTWO\n3\n4\n");
        Write("c.json", "new\n");
        var state = _git.State();
        Assert.Equal("main", state.Branch);
        Assert.Null(state.Operation);
        var a = state.Uncommitted.Single(f => f.Path == "a.json");
        Assert.Equal((FileChangeKind.Modified, 2, 1), (a.Kind, a.Added, a.Deleted));
        Assert.Equal(FileChangeKind.Added, state.Uncommitted.Single(f => f.Path == "c.json").Kind);

        Assert.NotNull(_git.Commit(["c.json"], "Add c", Alice));
        Assert.Equal(["a.json"], _git.State().Uncommitted.Select(f => f.Path));
        Assert.Equal("Add c", _git.History(null, 1)[0].Message);
    }

    [Fact]
    public void Amend_replaces_the_last_commit_and_undo_brings_its_changes_back()
    {
        Write("a.json", "changed\n");
        _git.Commit(["a.json"], "First try", Alice);
        Write("b.json", "y\n");
        _git.Commit(["b.json"], "Both files", Alice, amend: true);
        var history = _git.History();
        Assert.Equal(2, history.Count); // initial + amended
        Assert.Equal("Both files", history[0].Message);

        var undone = _git.UndoLastCommit();
        Assert.Equal("Both files", undone.Message);
        Assert.Single(_git.History());
        Assert.Equal(["a.json", "b.json"], _git.State().Uncommitted.Select(f => f.Path).Order());
        Assert.Equal("changed\n", Read("a.json")); // the working tree keeps the changes
    }

    [Fact]
    public void Undo_and_amend_are_refused_once_the_commit_is_pushed()
    {
        var remote = _dir + ".git";
        LibGit2Sharp.Repository.Init(remote, isBare: true);
        _git.SetRemote(remote);
        Write("a.json", "pushed\n");
        _git.Sync(Alice);
        Assert.True(_git.IsTipPublished());
        Assert.Throws<InvalidOperationException>(() => _git.UndoLastCommit());
        Assert.Throws<InvalidOperationException>(() => _git.Commit([], "Reword", Alice, amend: true));
    }

    [Fact]
    public void Revert_undoes_a_commit_and_cherry_pick_copies_one_across_branches()
    {
        Write("a.json", "bad\n");
        _git.CommitAll("Bad change", Alice);
        Assert.Empty(_git.Revert(_git.History(null, 1)[0].Sha, Alice));
        Assert.Equal("1\n2\n3\n", Read("a.json"));
        Assert.StartsWith("Revert \"Bad change\"", _git.History(null, 1)[0].Message);

        _git.CreateBranch("feature");
        Write("b.json", "feature\n");
        var sha = _git.CommitAll("Feature work", Alice)!;
        _git.Checkout("main");
        Assert.Empty(_git.CherryPick(sha, Alice));
        Assert.Equal("feature\n", Read("b.json"));
        Assert.Equal("Feature work", _git.History(null, 1)[0].Message);
    }

    [Fact]
    public void Revert_with_conflicts_waits_and_commit_merge_finishes_it()
    {
        Write("a.json", "one\n");
        var sha = _git.CommitAll("One", Alice)!;
        Write("a.json", "two\n");
        _git.CommitAll("Two", Alice);
        var conflicts = _git.Revert(sha, Alice);
        Assert.Equal(["a.json"], conflicts);
        Assert.Equal("Revert", _git.State().Operation);
        _git.ResolveConflict("a.json", keepMine: true);
        Assert.Empty(_git.CommitMerge(Alice));
        Assert.Null(_git.State().Operation);
        Assert.StartsWith("Revert", _git.History(null, 1)[0].Message);
    }

    [Fact]
    public void Reset_keeping_changes_leaves_them_uncommitted_and_discarding_drops_them()
    {
        var start = _git.History(null, 1)[0].Sha;
        Write("a.json", "later\n");
        _git.CommitAll("Later", Alice);
        _git.Reset(start, GitResetMode.KeepChanges);
        Assert.Equal("later\n", Read("a.json"));
        Assert.Single(_git.State().Uncommitted);
        _git.Reset(start, GitResetMode.DiscardChanges);
        Assert.Equal("1\n2\n3\n", Read("a.json"));
        Assert.Empty(_git.State().Uncommitted);
    }

    [Fact]
    public void Stash_puts_changes_aside_and_pop_brings_them_back()
    {
        Write("a.json", "wip\n");
        Write("new.json", "new\n");
        var stash = _git.Stash("Work in progress", Alice);
        Assert.NotNull(stash);
        Assert.Equal("1\n2\n3\n", Read("a.json"));
        Assert.False(File.Exists(Path.Combine(Root, "new.json")));
        Assert.Equal(1, _git.State().Stashes);
        var listed = Assert.Single(_git.Stashes());
        Assert.Contains("Work in progress", listed.Message);
        Assert.Equal(["a.json", "new.json"], _git.StashChanges(0).Select(c => c.Path).Order());
        Assert.Equal("new\n", _git.StashFileAt(0, "new.json"));

        _git.ApplyStash(0, drop: true);
        Assert.Equal("wip\n", Read("a.json"));
        Assert.Equal("new\n", Read("new.json"));
        Assert.Empty(_git.Stashes());
    }

    [Fact]
    public void Tags_are_created_listed_pushed_and_deleted()
    {
        var remote = _dir + ".git";
        LibGit2Sharp.Repository.Init(remote, isBare: true);
        _git.SetRemote(remote);
        _git.Sync(Alice);
        _git.CreateTag("v1", null, null, Alice);
        _git.CreateTag("v1-notes", null, "Release notes", Alice);
        var tags = _git.Tags();
        Assert.Equal(["v1", "v1-notes"], tags.Select(t => t.Name));
        Assert.True(tags[1].IsAnnotated);
        Assert.Equal("Release notes", tags[1].Message);

        _git.PushTag("v1");
        using (var bare = new LibGit2Sharp.Repository(remote)) Assert.NotNull(bare.Tags["v1"]);
        _git.DeleteRemoteTag("v1");
        using (var bare = new LibGit2Sharp.Repository(remote)) Assert.Null(bare.Tags["v1"]);
        _git.DeleteTag("v1");
        Assert.Equal(["v1-notes"], _git.Tags().Select(t => t.Name));
    }

    [Fact]
    public void Graph_has_refs_and_lays_a_merged_branch_out_in_two_lanes()
    {
        _git.CreateBranch("feature");
        Write("b.json", "feature\n");
        _git.CommitAll("Feature", Alice);
        _git.Checkout("main");
        Write("a.json", "main\n");
        _git.CommitAll("Main", Alice);
        _git.CreateTag("v1", null, null, Alice);
        Assert.Empty(_git.MergeBranch("feature", Alice));

        var commits = _git.Graph();
        Assert.Equal(4, commits.Count);
        var merge = commits[0];
        Assert.Equal(2, merge.Parents.Count);
        Assert.Contains("main", merge.Refs);
        Assert.Contains(commits, c => c.Refs.Contains("feature"));
        Assert.Contains(commits, c => c.Refs.Contains("tag: v1"));

        var rows = GraphLayout.Layout(commits);
        Assert.Equal(0, rows[0].Column);
        Assert.Contains(new GraphEdge(0, 1, true), rows[0].Edges); // the merge opens a second lane
        Assert.Equal(2, rows.Max(r => r.Lanes));
        Assert.Equal(0, rows[^1].Column); // both lanes meet again at the root
        Assert.Contains(rows[^1].Edges, e => e is { From: 1, To: 0, Bottom: false });
        Assert.DoesNotContain(rows[^1].Edges, e => e.Bottom); // the root continues nowhere
    }

    [Fact]
    public void Layout_of_a_straight_history_is_one_lane()
    {
        List<GitGraphCommit> commits = [C("c", "b"), C("b", "a"), C("a")];
        var rows = GraphLayout.Layout(commits);
        Assert.All(rows, r => Assert.Equal((0, 1), (r.Column, r.Lanes)));
        Assert.Equal([new GraphEdge(0, 0, true)], rows[0].Edges); // tip: nothing above
        Assert.Equal([new GraphEdge(0, 0, false)], rows[2].Edges); // root: nothing below

        static GitGraphCommit C(string sha, params string[] parents) => new(sha, sha, "A", "a@x", DateTimeOffset.UnixEpoch, parents, []);
    }
}
