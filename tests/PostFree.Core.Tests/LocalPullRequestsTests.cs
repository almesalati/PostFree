using PostFree.Core.Git;
using PostFree.Core.Server;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

public sealed class LocalPullRequestsTests : IDisposable
{
    static readonly GitAuthor Alice = new("Alice", "alice@example.com");
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-pulls-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Create_comment_close_reopen_and_merge_round_trip_through_files()
    {
        var ws = WorkspaceStore.Create(_root, "W");
        var pulls = new LocalPullRequests(_root);
        Assert.Empty(pulls.List());
        var pr = pulls.Create(new("Add users", "desc", "feature", "main"), Alice);
        Assert.Equal((1, ws.Info.Id, "alice@example.com", "Alice", PullRequestState.Open), (pr.Number, pr.WorkspaceId, pr.AuthorId, pr.AuthorName, pr.State));
        Assert.Equal(2, pulls.Create(new("Second", null, "other", "main"), Alice).Number);
        Assert.Throws<ArgumentException>(() => pulls.Create(new("Same", null, "main", "main"), Alice));

        pulls.AddComment(1, "Looks good", Alice);
        var reopened = new LocalPullRequests(_root); // state lives on disk
        Assert.Equal("Looks good", Assert.Single(reopened.Comments(1)).Body);
        Assert.Equal(1, reopened.Get(1)!.CommentCount);

        Assert.Equal(PullRequestState.Closed, pulls.Update(2, new(State: PullRequestState.Closed)).State);
        Assert.Equal([1], pulls.List(PullRequestState.Open).Select(p => p.Number));
        Assert.Equal(("Renamed", PullRequestState.Open), (pulls.Update(2, new("Renamed", State: PullRequestState.Open)) is var u ? (u.Title, u.State) : default));

        var merged = pulls.MarkMerged(1, "abc123", Alice);
        Assert.Equal((PullRequestState.Merged, "abc123", "Alice"), (merged.State, merged.MergeSha, merged.MergedByName));
        Assert.Throws<InvalidOperationException>(() => pulls.Update(1, new(State: PullRequestState.Open)));
        Assert.Throws<KeyNotFoundException>(() => pulls.AddComment(9, "x", Alice));
        Assert.Null(pulls.Get(9));
        Assert.Equal([2, 1], pulls.List().Select(p => p.Number));
        Assert.Empty(Directory.GetFiles(pulls.Folder, "*.tmp"));
    }

    [Fact]
    public void Concurrent_creates_get_distinct_numbers()
    {
        WorkspaceStore.Create(_root, "W");
        var numbers = new System.Collections.Concurrent.ConcurrentBag<int>();
        Parallel.For(0, 20, i => numbers.Add(new LocalPullRequests(_root).Create(new($"PR {i}", null, $"b{i}", "main"), Alice).Number));
        Assert.Equal(Enumerable.Range(1, 20), numbers.Order());
    }
}
