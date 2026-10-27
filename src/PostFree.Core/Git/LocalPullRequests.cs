using PostFree.Core.Server;

namespace PostFree.Core.Git;

/// <summary>
/// Pull requests of a workspace with no server: JSON under <c>.postfree/pulls/</c> (local, never committed), authored by the
/// local git identity. Same DTOs as the server's, so the app shows both through one view-model. Uploaded when the workspace is published.
/// </summary>
public sealed class LocalPullRequests(string workspaceRoot)
{
    public string Folder { get; } = Path.Combine(workspaceRoot, Storage.WorkspaceStore.LocalDir, "pulls");

    public IReadOnlyList<PullRequestDto> List(PullRequestState? state = null) => throw new NotImplementedException();

    public PullRequestDto? Get(int number) => throw new NotImplementedException();

    public PullRequestDto Create(CreatePullRequestRequest request, GitAuthor author) => throw new NotImplementedException();

    public PullRequestDto Update(int number, UpdatePullRequestRequest request) => throw new NotImplementedException();

    public IReadOnlyList<PullRequestCommentDto> Comments(int number) => throw new NotImplementedException();

    public PullRequestCommentDto AddComment(int number, string body, GitAuthor author) => throw new NotImplementedException();

    /// <summary>Records a merge done with <see cref="GitSync.MergeBranch"/>.</summary>
    public PullRequestDto MarkMerged(int number, string mergeSha, GitAuthor by) => throw new NotImplementedException();
}
