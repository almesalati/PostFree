namespace PostFree.Core.Server;

// Branches (owned by their creator) and pull requests of a server workspace.
public sealed partial class PostFreeClient
{
    public Task<List<BranchDto>> ListBranchesAsync(Guid workspaceId, CancellationToken ct = default) =>
        GetAsync<List<BranchDto>>($"workspaces/{workspaceId}/branches", ct);

    /// <summary>The branch's owner only; also deletes it on the server. The default branch can't be deleted.</summary>
    public Task DeleteBranchAsync(Guid workspaceId, string branch, CancellationToken ct = default) =>
        CallAsync(HttpMethod.Delete, $"workspaces/{workspaceId}/branches?name={Uri.EscapeDataString(branch)}", null, ct);

    public Task<WorkspaceSettingsDto> GetWorkspaceSettingsAsync(Guid workspaceId, CancellationToken ct = default) =>
        GetAsync<WorkspaceSettingsDto>($"workspaces/{workspaceId}/settings", ct);

    /// <summary>Workspace Owners only.</summary>
    public Task<WorkspaceSettingsDto> UpdateWorkspaceSettingsAsync(Guid workspaceId, WorkspaceSettingsDto settings, CancellationToken ct = default) =>
        CallAsync<WorkspaceSettingsDto>(HttpMethod.Put, $"workspaces/{workspaceId}/settings", settings, ct);

    /// <summary>Newest first.</summary>
    public Task<List<PullRequestDto>> ListPullRequestsAsync(Guid workspaceId, PullRequestState? state = null, CancellationToken ct = default) =>
        GetAsync<List<PullRequestDto>>($"workspaces/{workspaceId}/pulls{(state is { } s ? $"?state={s}" : "")}", ct);

    public Task<PullRequestDto> GetPullRequestAsync(Guid workspaceId, int number, CancellationToken ct = default) =>
        GetAsync<PullRequestDto>($"workspaces/{workspaceId}/pulls/{number}", ct);

    /// <summary>Editors and Owners; both branches must be on the server. Also how local pull requests are uploaded on publish.</summary>
    public Task<PullRequestDto> CreatePullRequestAsync(Guid workspaceId, CreatePullRequestRequest request, CancellationToken ct = default) =>
        CallAsync<PullRequestDto>(HttpMethod.Post, $"workspaces/{workspaceId}/pulls", request, ct);

    /// <summary>Title/description by the author; close/reopen by the author or the target branch's owner.</summary>
    public Task<PullRequestDto> UpdatePullRequestAsync(Guid workspaceId, int number, UpdatePullRequestRequest request, CancellationToken ct = default) =>
        CallAsync<PullRequestDto>(HttpMethod.Patch, $"workspaces/{workspaceId}/pulls/{number}", request, ct);

    public Task<List<PullRequestCommentDto>> ListPullRequestCommentsAsync(Guid workspaceId, int number, CancellationToken ct = default) =>
        GetAsync<List<PullRequestCommentDto>>($"workspaces/{workspaceId}/pulls/{number}/comments", ct);

    public Task<PullRequestCommentDto> AddPullRequestCommentAsync(Guid workspaceId, int number, string body, CancellationToken ct = default) =>
        CallAsync<PullRequestCommentDto>(HttpMethod.Post, $"workspaces/{workspaceId}/pulls/{number}/comments", new AddCommentRequest(body), ct);

    /// <summary>The target branch's owner only. Conflicts: 409 whose message lists the conflicting paths (the body is a
    /// <see cref="MergeConflictDto"/>-shaped problem).</summary>
    public Task<PullRequestDto> MergePullRequestAsync(Guid workspaceId, int number, MergePullRequestRequest request, CancellationToken ct = default) =>
        CallAsync<PullRequestDto>(HttpMethod.Post, $"workspaces/{workspaceId}/pulls/{number}/merge", request, ct);
}
