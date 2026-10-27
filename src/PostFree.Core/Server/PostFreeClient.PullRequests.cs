using PostFree.Core.Git;

namespace PostFree.Core.Server;

// Branches (owned by their creator) and pull requests of a server workspace.
public sealed partial class PostFreeClient
{
    public Task<List<BranchDto>> ListBranchesAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotImplementedException();

    /// <summary>Owner of the branch (or an Owner of the workspace for the default branch) only; also deletes it on the server.</summary>
    public Task DeleteBranchAsync(Guid workspaceId, string branch, CancellationToken ct = default) => throw new NotImplementedException();

    public Task<WorkspaceSettingsDto> GetWorkspaceSettingsAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotImplementedException();

    /// <summary>Workspace Owners only.</summary>
    public Task<WorkspaceSettingsDto> UpdateWorkspaceSettingsAsync(Guid workspaceId, WorkspaceSettingsDto settings, CancellationToken ct = default) =>
        throw new NotImplementedException();

    public Task<List<PullRequestDto>> ListPullRequestsAsync(Guid workspaceId, PullRequestState? state = null, CancellationToken ct = default) =>
        throw new NotImplementedException();

    public Task<PullRequestDto> GetPullRequestAsync(Guid workspaceId, int number, CancellationToken ct = default) => throw new NotImplementedException();

    public Task<PullRequestDto> CreatePullRequestAsync(Guid workspaceId, CreatePullRequestRequest request, CancellationToken ct = default) =>
        throw new NotImplementedException();

    /// <summary>Title/description by the author; close/reopen by the author or the target branch's owner.</summary>
    public Task<PullRequestDto> UpdatePullRequestAsync(Guid workspaceId, int number, UpdatePullRequestRequest request, CancellationToken ct = default) =>
        throw new NotImplementedException();

    public Task<List<PullRequestCommentDto>> ListPullRequestCommentsAsync(Guid workspaceId, int number, CancellationToken ct = default) =>
        throw new NotImplementedException();

    public Task<PullRequestCommentDto> AddPullRequestCommentAsync(Guid workspaceId, int number, string body, CancellationToken ct = default) =>
        throw new NotImplementedException();

    /// <summary>The target branch's owner only. Conflicts: 409 with the conflicting paths (<see cref="MergeConflictDto"/>).</summary>
    public Task<PullRequestDto> MergePullRequestAsync(Guid workspaceId, int number, MergePullRequestRequest request, CancellationToken ct = default) =>
        throw new NotImplementedException();
}
