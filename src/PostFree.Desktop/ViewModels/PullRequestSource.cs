using System.IO;
using PostFree.Core.Git;
using PostFree.Core.Server;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Branches and pull requests of the open workspace, from the server (<see cref="ServerPullRequestSource"/>) or, for a workspace with
/// no server, from <c>.postfree/pulls/</c> (<see cref="LocalPullRequestSource"/>), so the branch picker and the pull request views work
/// the same in both. Ownership: a branch belongs to its creator, <c>main</c> to the workspace Owners (in local mode you own everything).
/// Calls run off the UI thread and continue on it; failures throw (git, HTTP, I/O) except the branch steps, which alert and return false.
/// </summary>
public interface IPullRequestSource
{
    bool IsServer { get; }
    /// <summary>Server user id, or the git email in local mode (matches <see cref="PullRequestDto.AuthorId"/>).</summary>
    string MeId { get; }
    string CurrentBranch { get; }
    /// <summary>Editors change main only through pull requests.</summary>
    bool RequirePullRequests { get; }

    /// <summary>A pull request was created or changed, here or (server) by a teammate. UI thread.</summary>
    event Action<PullRequestDto>? PullRequestChanged;
    /// <summary>Branches changed on the server. UI thread.</summary>
    event Action? BranchesChanged;

    // ---- Branches ----

    /// <summary>Server: fetches and reloads branch owners, the caller's role and the workspace settings. Local: nothing.</summary>
    Task RefreshAsync();
    /// <summary>Local branches plus remote-only ones from the last fetch, current first.</summary>
    Task<IReadOnlyList<BranchInfo>> BranchesAsync();
    /// <summary>Who owns the branch on the server (null: unknown or local mode).</summary>
    string? OwnerName(string branch);
    /// <summary>May rename, delete (and, for pull requests, merge into) the branch.</summary>
    bool Owns(string branch);
    bool CanPushTo(string branch);
    Task<bool> SwitchAsync(string branch);
    Task<bool> CreateBranchAsync(string name, string? from);
    Task<bool> RenameBranchAsync(BranchInfo branch, string newName);
    Task<bool> DeleteBranchAsync(BranchInfo branch);
    Task<bool> PublishBranchAsync(string name);
    Task<bool> MergeIntoCurrentAsync(string source);
    Task<string?> LastCommitMessageAsync(string branch);

    // ---- Pull requests ----

    Task<IReadOnlyList<PullRequestDto>> ListAsync();
    Task<IReadOnlyList<PullRequestCommentDto>> CommentsAsync(int number);
    Task<PullRequestDto> CreateAsync(CreatePullRequestRequest request);
    Task<PullRequestDto> UpdateAsync(int number, UpdatePullRequestRequest request);
    Task<PullRequestCommentDto> AddCommentAsync(int number, string body);
    /// <summary>The revisions a pull request compares (for its commits and the changes browser).</summary>
    (string From, string To, bool MergeBase) DiffRange(PullRequestDto pr);
    Task<IReadOnlyList<GitCommitInfo>> CommitsAsync(PullRequestDto pr);
    /// <summary>The changes browser (file list + diff) for the pull request's range; loaded by the caller.</summary>
    ChangesViewModel Changes(PullRequestDto pr);
    Task<MergePreview> PreviewAsync(PullRequestDto pr);
    /// <summary>Squash is a server-side merge; locally only merge commits.</summary>
    bool CanSquash { get; }
    /// <summary>Merges into the target; null when not done (conflicts left unresolved, cancelled).</summary>
    Task<PullRequestDto?> MergeAsync(PullRequestDto pr, MergePullRequestRequest options);
    /// <summary>Brings the target into the source branch (conflict flow), then pushes it in server mode.</summary>
    Task<bool> UpdateBranchAsync(PullRequestDto pr);
}

/// <summary>The git half both sources share: branch steps through the workspace funnel, commits, files and merge previews.</summary>
public abstract class GitPullRequestSource(WorkspaceViewModel ws) : IPullRequestSource
{
    protected WorkspaceViewModel Workspace { get; } = ws;

    public abstract bool IsServer { get; }
    public abstract string MeId { get; }
    public abstract bool RequirePullRequests { get; }
    public abstract bool CanSquash { get; }
    public string CurrentBranch => Workspace.CurrentBranch;

    public event Action<PullRequestDto>? PullRequestChanged;
    public event Action? BranchesChanged;

    protected PullRequestDto Raise(PullRequestDto pr)
    {
        PullRequestChanged?.Invoke(pr);
        return pr;
    }

    protected void RaiseBranchesChanged() => BranchesChanged?.Invoke();

    /// <summary>The ref a pull request's branch is read from: the branch itself, or origin's copy in server mode.</summary>
    protected abstract string Ref(string branch);

    /// <summary>Before reading pull request refs: pending edits committed (and, on the server, a recent fetch).</summary>
    protected virtual Task PrepareAsync() => Workspace.CommitPendingAsync();

    public abstract Task RefreshAsync();
    public Task<IReadOnlyList<BranchInfo>> BranchesAsync() => Workspace.RunGitAsync(g => g.Branches());
    public abstract string? OwnerName(string branch);
    public abstract bool Owns(string branch);
    public abstract bool CanPushTo(string branch);
    public Task<bool> SwitchAsync(string branch) => Workspace.SwitchBranchAsync(branch);
    public Task<bool> CreateBranchAsync(string name, string? from) => Workspace.CreateBranchAsync(name, from);
    public virtual Task<bool> RenameBranchAsync(BranchInfo branch, string newName) => Workspace.RenameBranchAsync(branch.Name, newName);
    public virtual Task<bool> DeleteBranchAsync(BranchInfo branch) => Workspace.DeleteBranchAsync(branch.Name);
    public abstract Task<bool> PublishBranchAsync(string name);
    public Task<bool> MergeIntoCurrentAsync(string source) => Workspace.MergeIntoCurrentAsync(source);
    public Task<string?> LastCommitMessageAsync(string branch) => Workspace.LastCommitMessageAsync(branch);

    public abstract Task<IReadOnlyList<PullRequestDto>> ListAsync();
    public abstract Task<IReadOnlyList<PullRequestCommentDto>> CommentsAsync(int number);
    public abstract Task<PullRequestDto> CreateAsync(CreatePullRequestRequest request);
    public abstract Task<PullRequestDto> UpdateAsync(int number, UpdatePullRequestRequest request);
    public abstract Task<PullRequestCommentDto> AddCommentAsync(int number, string body);
    public abstract Task<PullRequestDto?> MergeAsync(PullRequestDto pr, MergePullRequestRequest options);
    public abstract Task<bool> UpdateBranchAsync(PullRequestDto pr);

    /// <summary>Open: what the source brings in since it left the target. Merged: what the merge commit brought in.</summary>
    // NOTE: a merged pull request is read through "<merge sha>^1"; a squash shows its one commit. Recording the source tip at
    // merge time would show the original commits instead.
    public (string From, string To, bool MergeBase) DiffRange(PullRequestDto pr) =>
        pr is { State: PullRequestState.Merged, MergeSha: { } sha } ? ($"{sha}^1", sha, false) : (Ref(pr.TargetBranch), Ref(pr.SourceBranch), true);

    public async Task<IReadOnlyList<GitCommitInfo>> CommitsAsync(PullRequestDto pr)
    {
        await PrepareAsync();
        var (from, to, _) = DiffRange(pr);
        return await Workspace.RunGitAsync(g => g.Log(from, to));
    }

    public ChangesViewModel Changes(PullRequestDto pr)
    {
        var (from, to, mergeBase) = DiffRange(pr);
        var source = ChangesViewModel.Revisions(Workspace, from, to, mergeBase);
        var files = source.Files;
        source = source with
        {
            Files = async () =>
            {
                await PrepareAsync(); // origin refs current, pending edits committed
                return await files();
            },
        };
        return new($"{pr.SourceBranch} → {pr.TargetBranch}", source, Workspace.ItemNameLookup());
    }

    public async Task<MergePreview> PreviewAsync(PullRequestDto pr)
    {
        await PrepareAsync();
        var (source, target) = (Ref(pr.SourceBranch), Ref(pr.TargetBranch));
        return await Workspace.RunGitAsync(g => g.PreviewMerge(source, target));
    }

    protected static string MergeMessage(PullRequestDto pr) => $"Merge pull request #{pr.Number} from {pr.SourceBranch}\n\n{pr.Title}";
}

/// <summary>A workspace with no server: pull requests in <see cref="LocalPullRequests"/>, authored by the git identity in settings.</summary>
public sealed class LocalPullRequestSource(WorkspaceViewModel ws, AppSettings settings) : GitPullRequestSource(ws)
{
    readonly LocalPullRequests _store = new(ws.Workspace.Root);

    GitAuthor Me => new(settings.GitName, settings.GitEmail);

    public override bool IsServer => false;
    public override string MeId => settings.GitEmail;
    public override bool RequirePullRequests => false;
    // NOTE: local merges are merge commits only (GitSync.MergeBranch has no squash); a squash here would need a strategy on it.
    public override bool CanSquash => false;

    protected override string Ref(string branch) => branch;
    public override Task RefreshAsync() => Task.CompletedTask;
    public override string? OwnerName(string branch) => null;
    public override bool Owns(string branch) => true;
    public override bool CanPushTo(string branch) => true;
    public override Task<bool> PublishBranchAsync(string name) => Task.FromResult(false);

    public override async Task<IReadOnlyList<PullRequestDto>> ListAsync() => await Task.Run(() => _store.List());
    public override async Task<IReadOnlyList<PullRequestCommentDto>> CommentsAsync(int number) => await Task.Run(() => _store.Comments(number));
    public override async Task<PullRequestDto> CreateAsync(CreatePullRequestRequest request) => Raise(await Task.Run(() => _store.Create(request, Me)));
    public override async Task<PullRequestDto> UpdateAsync(int number, UpdatePullRequestRequest request) => Raise(await Task.Run(() => _store.Update(number, request)));

    public override async Task<PullRequestCommentDto> AddCommentAsync(int number, string body)
    {
        var (comment, pr) = await Task.Run(() => (_store.AddComment(number, body, Me), _store.Get(number)));
        if (pr is not null) Raise(pr);
        return comment;
    }

    public override async Task<PullRequestDto?> MergeAsync(PullRequestDto pr, MergePullRequestRequest options)
    {
        if (await Workspace.MergeLocallyAsync(pr.SourceBranch, pr.TargetBranch, MergeMessage(pr)) is not { } sha) return null;
        var merged = await Task.Run(() => _store.MarkMerged(pr.Number, sha, Me));
        if (options.DeleteSourceBranch) await Workspace.DeleteBranchAsync(pr.SourceBranch);
        return Raise(merged);
    }

    public override Task<bool> UpdateBranchAsync(PullRequestDto pr) => Workspace.UpdateBranchAsync(pr.SourceBranch, pr.TargetBranch, push: false);
}

/// <summary>
/// A server workspace: pull requests and branch owners from the server (the target owner merges there), live updates from the hub
/// through the workspace's <see cref="RealtimeSession"/>; refs are read from origin after a fetch.
/// </summary>
public sealed class ServerPullRequestSource : GitPullRequestSource, IDisposable
{
    static readonly TimeSpan FetchAge = TimeSpan.FromSeconds(15);

    readonly ServerSession _session;
    Dictionary<string, BranchDto> _branches = [];
    WorkspaceRole _role = WorkspaceRole.Editor;
    bool _requirePullRequests;
    DateTime _fetchedAt;

    public ServerPullRequestSource(WorkspaceViewModel ws, RealtimeSession realtime, ServerSession session) : base(ws)
    {
        (Realtime, _session) = (realtime, session);
        realtime.PullRequestChanged += OnPullRequestChanged;
        realtime.BranchesChanged += OnBranchesChanged;
    }

    public RealtimeSession Realtime { get; }
    PostFreeClient Client => Realtime.Api;
    Guid Id => Realtime.WorkspaceId;

    public override bool IsServer => true;
    public override string MeId => _session.Me?.Id ?? "";
    public override bool RequirePullRequests => _requirePullRequests;
    public override bool CanSquash => true;

    void OnPullRequestChanged(PullRequestDto pr) => Raise(pr);

    void OnBranchesChanged()
    {
        _fetchedAt = default;
        RaiseBranchesChanged();
    }

    protected override string Ref(string branch) => "origin/" + branch;

    // NOTE: one fetch serves the reads of the next 15 s (commits, files, preview of one pull request); hub events reset it.
    protected override async Task PrepareAsync()
    {
        await base.PrepareAsync();
        if (DateTime.UtcNow - _fetchedAt < FetchAge) return;
        await Workspace.FetchAsync();
        _fetchedAt = DateTime.UtcNow;
    }

    public override async Task RefreshAsync()
    {
        var branches = await Client.ListBranchesAsync(Id);
        var role = (await Client.GetWorkspaceAsync(Id)).Role;
        var settings = await Client.GetWorkspaceSettingsAsync(Id);
        (_branches, _role, _requirePullRequests) = (branches.ToDictionary(b => b.Name), role, settings.RequirePullRequests);
        _fetchedAt = default;
        await PrepareAsync();
    }

    static bool IsDefault(string branch) => branch == WorkspaceViewModel.DefaultBranch;

    public override string? OwnerName(string branch) =>
        IsDefault(branch) ? "Workspace owners" : _branches.GetValueOrDefault(branch)?.OwnerName;

    // NOTE: before the first RefreshAsync (or offline) owners are unknown and a branch counts as yours; the server enforces the rules anyway.
    public override bool Owns(string branch) =>
        IsDefault(branch) ? _role == WorkspaceRole.Owner : !_branches.TryGetValue(branch, out var b) || b.OwnerId == MeId;

    public override bool CanPushTo(string branch) =>
        _role >= WorkspaceRole.Editor && (IsDefault(branch) ? _role == WorkspaceRole.Owner || !_requirePullRequests : Owns(branch));

    public override async Task<bool> PublishBranchAsync(string name)
    {
        if (!await Workspace.PublishBranchAsync(name)) return false;
        await TryServerAsync("Publish branch", RefreshAsync);
        return true;
    }

    /// <summary>A published branch is renamed by publishing the new name and deleting the old one on the server.</summary>
    public override async Task<bool> RenameBranchAsync(BranchInfo branch, string newName) =>
        await Workspace.RenameBranchAsync(branch.Name, newName)
        && (!IsPublished(branch) || (await Workspace.PublishBranchAsync(newName)
                                     && await TryServerAsync("Rename branch", () => Client.DeleteBranchAsync(Id, branch.Name))));

    public override async Task<bool> DeleteBranchAsync(BranchInfo branch)
    {
        if (IsPublished(branch) && !await TryServerAsync("Delete branch", () => Client.DeleteBranchAsync(Id, branch.Name))) return false;
        return branch.IsRemoteOnly || await Workspace.DeleteBranchAsync(branch.Name);
    }

    static bool IsPublished(BranchInfo branch) => branch.IsRemoteOnly || branch.Upstream is not null;

    static async Task<bool> TryServerAsync(string title, Func<Task> call)
    {
        try
        {
            await call();
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            await Ui.AlertAsync(title, ex.Message);
            return false;
        }
    }

    public override async Task<IReadOnlyList<PullRequestDto>> ListAsync() => await Client.ListPullRequestsAsync(Id);
    public override async Task<IReadOnlyList<PullRequestCommentDto>> CommentsAsync(int number) => await Client.ListPullRequestCommentsAsync(Id, number);
    public override async Task<PullRequestDto> CreateAsync(CreatePullRequestRequest request) => Raise(await Client.CreatePullRequestAsync(Id, request));
    public override async Task<PullRequestDto> UpdateAsync(int number, UpdatePullRequestRequest request) => Raise(await Client.UpdatePullRequestAsync(Id, number, request));

    public override async Task<PullRequestCommentDto> AddCommentAsync(int number, string body)
    {
        var comment = await Client.AddPullRequestCommentAsync(Id, number, body);
        Raise(await Client.GetPullRequestAsync(Id, number)); // the hub event follows; the comment count updates at once
        return comment;
    }

    public override async Task<PullRequestDto?> MergeAsync(PullRequestDto pr, MergePullRequestRequest options)
    {
        var merged = Raise(await Client.MergePullRequestAsync(Id, pr.Number, options));
        _fetchedAt = default;
        await Workspace.AfterRemoteMergeAsync(merged.TargetBranch);
        return merged;
    }

    public override async Task<bool> UpdateBranchAsync(PullRequestDto pr)
    {
        await PrepareAsync();
        return await Workspace.UpdateBranchAsync(pr.SourceBranch, Ref(pr.TargetBranch), push: true);
    }

    /// <summary>
    /// Publishing a local workspace: its open local pull requests (branches pushed first) are created on the server. Returns how many.
    /// </summary>
    // NOTE: comments are re-posted under the publishing account, and the local copies stay in .postfree/pulls/ (no longer shown).
    public static async Task<int> UploadLocalAsync(WorkspaceViewModel ws, PostFreeClient client, Guid workspaceId, ServerSession session)
    {
        var store = new LocalPullRequests(ws.Workspace.Root);
        var open = await Task.Run(() => Directory.Exists(store.Folder) ? store.List(PullRequestState.Open) : []);
        if (open.Count == 0) return 0;
        var credentials = await session.GitCredentialsAsync();
        foreach (var pr in open)
        {
            await ws.RunGitAsync(g =>
            {
                foreach (var branch in new[] { pr.SourceBranch, pr.TargetBranch }.Where(b => !IsDefault(b))) g.PushBranch(branch, credentials);
                return true;
            });
            var created = await client.CreatePullRequestAsync(workspaceId, new(pr.Title, pr.Description, pr.SourceBranch, pr.TargetBranch));
            foreach (var c in await Task.Run(() => store.Comments(pr.Number))) await client.AddPullRequestCommentAsync(workspaceId, created.Number, c.Body);
        }
        return open.Count;
    }

    public void Dispose()
    {
        Realtime.PullRequestChanged -= OnPullRequestChanged;
        Realtime.BranchesChanged -= OnBranchesChanged;
    }
}
