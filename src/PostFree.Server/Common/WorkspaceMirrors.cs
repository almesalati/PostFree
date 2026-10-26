using System.Collections.Concurrent;
using LibGit2Sharp;
using Microsoft.Extensions.Options;
using PostFree.Core.Storage;
using Model = PostFree.Core.Model;

namespace PostFree.Server.Common;

/// <summary>
/// One non-bare working copy per workspace (<see cref="StorageOptions.MirrorPath"/>), fetched from the local bare repo,
/// so mocks and monitors can read the workspace with <see cref="WorkspaceStore"/>. The loaded workspace is cached
/// per commit: a push moves <c>main</c>, which makes the cache stale.
/// </summary>
public sealed class WorkspaceMirrors(IOptions<StorageOptions> storage)
{
    const string Origin = "origin";
    const string NoCommits = "";

    sealed class Entry
    {
        public readonly SemaphoreSlim Lock = new(1, 1);
        /// <summary>Commit the cached workspace was loaded from; null = never loaded.</summary>
        public string? Sha;
        public Model.Workspace? Workspace;
    }

    readonly ConcurrentDictionary<Guid, Entry> _entries = new();

    /// <summary>The workspace at the tip of <c>main</c>; null if nothing (or no workspace.json) has been pushed yet.</summary>
    public async Task<Model.Workspace?> GetWorkspaceAsync(Guid id, CancellationToken ct = default)
    {
        var entry = _entries.GetOrAdd(id, _ => new());
        await entry.Lock.WaitAsync(ct);
        try
        {
            // Comparing against the bare repo's tip (one ref read) instead of trusting a flag set by the push hook:
            // the pusher can get its response before the hook runs.
            if (entry.Sha is null || entry.Sha != BareTip(id))
                (entry.Workspace, entry.Sha) = Refresh(id);
            return entry.Workspace;
        }
        finally
        {
            entry.Lock.Release();
        }
    }

    /// <summary>Call after a push: fetch + hard reset to <c>origin/main</c>, reload.</summary>
    public Task RefreshAsync(Guid id, CancellationToken ct = default) => GetWorkspaceAsync(id, ct);

    public async Task DeleteAsync(Guid id)
    {
        var entry = _entries.GetOrAdd(id, _ => new());
        await entry.Lock.WaitAsync();
        try
        {
            Repos.Delete(storage.Value.MirrorPath(id));
            (entry.Workspace, entry.Sha) = (null, null);
            _entries.TryRemove(id, out _);
        }
        finally
        {
            entry.Lock.Release();
        }
    }

    string BareTip(Guid id)
    {
        var bare = storage.Value.RepoPath(id);
        if (!Directory.Exists(bare)) return NoCommits;
        using var repo = new Repository(bare);
        return repo.Branches[Repos.DefaultBranch]?.Tip?.Sha ?? NoCommits;
    }

    (Model.Workspace?, string Sha) Refresh(Guid id)
    {
        var bare = storage.Value.RepoPath(id);
        var dir = storage.Value.MirrorPath(id);
        if (!Directory.Exists(bare)) return (null, NoCommits);

        // Init + origin + fetch is a local clone that also works while the bare repo is still empty.
        if (!Repository.IsValid(dir))
        {
            Repos.Delete(dir);
            Repository.Init(dir);
            using var init = new Repository(dir);
            init.Network.Remotes.Add(Origin, bare);
        }

        string sha;
        using (var repo = new Repository(dir))
        {
            Commands.Fetch(repo, Origin, [], null, null);
            if (repo.Branches[$"{Origin}/{Repos.DefaultBranch}"]?.Tip is not { } tip) return (null, NoCommits);
            repo.Reset(ResetMode.Hard, tip);
            repo.RemoveUntrackedFiles();
            sha = tip.Sha;
        }

        return (File.Exists(Path.Combine(dir, WorkspaceStore.WorkspaceFile)) ? new WorkspaceStore(dir).Load() : null, sha);
    }
}
