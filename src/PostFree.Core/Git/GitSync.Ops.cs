using LibGit2Sharp;

namespace PostFree.Core.Git;

// Source control operations beyond commit / sync / branches: the working state, the history graph, selective commit, amend and undo,
// revert, cherry-pick, reset, stashes and tags. Same rules as GitSync.cs: each call opens the repo briefly; paths are workspace-relative.
public sealed partial class GitSync
{
    /// <summary>Above this many changed files <see cref="Diff"/> skips the line counts (each needs the file's text diff).</summary>
    public const int LineStatsLimit = 500;

    /// <summary>One status pass: branch, ahead/behind, uncommitted and unsynced files, stash count, operation in progress.</summary>
    public GitWorkingState State()
    {
        using var repo = Open();
        var head = repo.Head;
        var upstream = head.IsTracking ? head.TrackedBranch : RemoteBranch(repo);
        var tracking = head.IsTracking ? head.TrackingDetails : null;
        var uncommitted = Changes(repo, head.Tip?.Tree, null, LineStatsLimit);
        var unsynced = upstream?.Tip is { } remote && remote != head.Tip ? Changes(repo, remote.Tree, null, 0) : uncommitted;
        var operation = repo.Info.CurrentOperation is var op and not CurrentOperation.None ? op.ToString() : null;
        return new(head.FriendlyName, upstream?.FriendlyName, tracking?.AheadBy ?? 0, tracking?.BehindBy ?? 0, uncommitted, unsynced,
            repo.Stashes.Count(), operation, head.Tip?.Sha);
    }

    /// <summary>
    /// Newest first, across every local branch, origin branch and tag (or only <paramref name="from"/>'s history), each with its parents
    /// and the refs that point at it. Lay it out with <see cref="GraphLayout"/>.
    /// </summary>
    public IReadOnlyList<GitGraphCommit> Graph(int max = 1000, string? from = null)
    {
        using var repo = Open();
        if (repo.Head.Tip is null) return [];
        var refs = new Dictionary<ObjectId, List<string>>();
        void Add(ObjectId? id, string name)
        {
            if (id is null) return;
            if (!refs.TryGetValue(id, out var names)) refs[id] = names = [];
            names.Add(name);
        }
        List<ObjectId> starts = [];
        foreach (var b in repo.Branches)
        {
            if (b.Tip is null || b.Reference is SymbolicReference) continue; // origin/HEAD
            if (b.IsRemote && b.RemoteName != Origin) continue;
            if (b.IsCurrentRepositoryHead) continue; // added first, below
            Add(b.Tip.Id, b.FriendlyName);
            starts.Add(b.Tip.Id);
        }
        var head = repo.Head.Tip.Id;
        if (refs.TryGetValue(head, out var atHead)) atHead.Insert(0, repo.Head.FriendlyName);
        else refs[head] = [repo.Head.FriendlyName];
        starts.Add(head);
        foreach (var t in repo.Tags)
            if (t.PeeledTarget is Commit c)
            {
                Add(c.Id, "tag: " + t.FriendlyName);
                starts.Add(c.Id);
            }
        var filter = new CommitFilter
        {
            IncludeReachableFrom = from is null ? starts : Resolve(repo, from),
            SortBy = CommitSortStrategies.Topological | CommitSortStrategies.Time,
        };
        return [.. repo.Commits.QueryBy(filter).Take(max).Select(c => new GitGraphCommit(c.Sha, c.Message.TrimEnd(), c.Author.Name, c.Author.Email,
            c.Author.When, [.. c.Parents.Select(p => p.Sha)], refs.TryGetValue(c.Id, out var names) ? names : [], c.Id == head))];
    }

    /// <summary>
    /// Commits only <paramref name="relativePaths"/> (new, changed or deleted files) with <paramref name="message"/>; the other changes
    /// stay uncommitted. <paramref name="amend"/>: replaces the last commit instead (its changes plus these). Null when nothing changed.
    /// </summary>
    public string? Commit(IEnumerable<string> relativePaths, string message, GitAuthor author, bool amend = false)
    {
        using var repo = Open();
        if (repo.Info.CurrentOperation != CurrentOperation.None) throw new InvalidOperationException("Finish or abort the merge first.");
        if (amend) EnsureUnpublished(repo, "amend");
        ExcludeLocalState(repo);
        // The index is HEAD plus exactly these paths: nothing staged earlier rides along.
        if (repo.Head.Tip is { } tip) repo.Index.Replace(tip.Tree);
        var paths = relativePaths.Select(Rel).Distinct().ToList();
        if (paths.Count > 0) Commands.Stage(repo, paths);
        var sig = Sig(author);
        try
        {
            return repo.Commit(message, amend ? repo.Head.Tip!.Author : sig, sig,
                new CommitOptions { AmendPreviousCommit = amend, AllowEmptyCommit = amend }).Sha;
        }
        catch (EmptyCommitException) { return null; }
        finally { PersistTreeCache(repo); }
    }

    /// <summary>Takes the last commit back: its changes return to the working tree, uncommitted. Refused once it is on the server.</summary>
    public GitCommitInfo UndoLastCommit()
    {
        using var repo = Open();
        if (repo.Info.CurrentOperation != CurrentOperation.None) throw new InvalidOperationException("Finish or abort the merge first.");
        var tip = repo.Head.Tip ?? throw new InvalidOperationException("Nothing is committed yet.");
        var parent = tip.Parents.FirstOrDefault() ?? throw new InvalidOperationException("The first commit can't be undone.");
        EnsureUnpublished(repo, "undo");
        repo.Reset(ResetMode.Mixed, parent);
        return new(tip.Sha, tip.Message.TrimEnd(), tip.Author.Name, tip.Author.When);
    }

    /// <summary>True when the upstream already has the tip (amend / undo would rewrite what teammates have).</summary>
    public bool IsTipPublished()
    {
        using var repo = Open();
        return IsPublished(repo, repo.Head.Tip);
    }

    static bool IsPublished(Repository repo, Commit? commit)
    {
        if (commit is null) return false;
        var upstream = repo.Head.IsTracking ? repo.Head.TrackedBranch?.Tip : RemoteBranch(repo)?.Tip;
        return upstream is not null && (upstream == commit || repo.ObjectDatabase.FindMergeBase(upstream, commit) == commit);
    }

    static void EnsureUnpublished(Repository repo, string what)
    {
        if (IsPublished(repo, repo.Head.Tip))
            throw new InvalidOperationException($"The last commit is already synced, so it can't be {(what == "undo" ? "undone" : "amended")}. Revert it instead.");
    }

    /// <summary>A new commit undoing <paramref name="sha"/>. Conflicts: left in progress, resolved and committed like a merge
    /// (<see cref="CommitMerge"/>, <see cref="AbortMerge"/>). A merge commit is reverted against its first parent.</summary>
    public IReadOnlyList<string> Revert(string sha, GitAuthor author)
    {
        using var repo = Open();
        EnsureClean(repo);
        var commit = Resolve(repo, sha);
        var result = repo.Revert(commit, Sig(author), new RevertOptions { Mainline = commit.Parents.Count() > 1 ? 1 : 0 });
        return result.Status == RevertStatus.Conflicts ? ConflictPaths(repo) : [];
    }

    /// <summary>Applies <paramref name="sha"/>'s changes on the current branch as a new commit. Conflicts as <see cref="Revert"/>.</summary>
    public IReadOnlyList<string> CherryPick(string sha, GitAuthor author)
    {
        using var repo = Open();
        EnsureClean(repo);
        var commit = Resolve(repo, sha);
        var result = repo.CherryPick(commit, Sig(author), new CherryPickOptions { Mainline = commit.Parents.Count() > 1 ? 1 : 0 });
        return result.Status == CherryPickStatus.Conflicts ? ConflictPaths(repo) : [];
    }

    /// <summary>Moves the current branch to <paramref name="sha"/>. KeepChanges: what the dropped commits did stays in the working tree,
    /// uncommitted; DiscardChanges: the working tree becomes that commit (uncommitted changes are lost too).</summary>
    public void Reset(string sha, GitResetMode mode)
    {
        using var repo = Open();
        repo.Reset(mode == GitResetMode.DiscardChanges ? ResetMode.Hard : ResetMode.Mixed, Resolve(repo, sha));
    }

    static void EnsureClean(Repository repo)
    {
        if (repo.Info.CurrentOperation != CurrentOperation.None) throw new InvalidOperationException("Finish or abort the merge first.");
        if (repo.RetrieveStatus(new StatusOptions { IncludeUntracked = true }).IsDirty)
            throw new InvalidOperationException("Commit, stash or discard your changes first.");
    }

    // ---- Stashes ----

    public IReadOnlyList<GitStash> Stashes()
    {
        using var repo = Open();
        return [.. repo.Stashes.Select((s, i) => new GitStash(i, s.Message, s.WorkTree.Sha, s.WorkTree.Author.When))];
    }

    /// <summary>Puts the uncommitted changes (new files too) aside and cleans the working tree; null when there was nothing to stash.</summary>
    public GitStash? Stash(string? message, GitAuthor author)
    {
        using var repo = Open();
        ExcludeLocalState(repo);
        var stash = string.IsNullOrWhiteSpace(message)
            ? repo.Stashes.Add(Sig(author), StashModifiers.IncludeUntracked)
            : repo.Stashes.Add(Sig(author), message.Trim(), StashModifiers.IncludeUntracked);
        return stash is null ? null : new(0, stash.Message, stash.WorkTree.Sha, stash.WorkTree.Author.When);
    }

    /// <summary>Brings stash <paramref name="index"/> back into the working tree (<paramref name="drop"/>: and removes it). Throws
    /// when it would overwrite uncommitted changes or conflicts, with nothing changed.</summary>
    public void ApplyStash(int index, bool drop)
    {
        using var repo = Open();
        var options = new StashApplyOptions { ApplyModifiers = StashApplyModifiers.Default };
        var status = drop ? repo.Stashes.Pop(index, options) : repo.Stashes.Apply(index, options);
        switch (status)
        {
            case StashApplyStatus.Applied: return;
            case StashApplyStatus.Conflicts: throw new InvalidOperationException("The stash conflicts with the files as they are now. Commit or discard them first.");
            case StashApplyStatus.UncommittedChanges: throw new InvalidOperationException("The stash would overwrite uncommitted changes. Commit or discard them first.");
            default: throw new ArgumentException("No such stash.", nameof(index));
        }
    }

    public void DropStash(int index)
    {
        using var repo = Open();
        repo.Stashes.Remove(index);
    }

    /// <summary>What stash <paramref name="index"/> changes against the commit it was made on (new files included).</summary>
    public IReadOnlyList<FileChange> StashChanges(int index)
    {
        using var repo = Open();
        var stash = repo.Stashes[index] ?? throw new ArgumentException("No such stash.", nameof(index));
        var changes = Changes(repo, stash.Base.Tree, stash.WorkTree.Tree, LineStatsLimit).ToList();
        if (stash.Untracked is { } untracked)
            changes.AddRange(Changes(repo, null, untracked.Tree, LineStatsLimit));
        return changes;
    }

    /// <summary>The stash's version of a file (its work tree, else its untracked files); null if it has none.</summary>
    public string? StashFileAt(int index, string relativePath)
    {
        using var repo = Open();
        var stash = repo.Stashes[index] ?? throw new ArgumentException("No such stash.", nameof(index));
        var path = Rel(relativePath);
        return ((stash.WorkTree[path] ?? stash.Untracked?[path])?.Target as Blob)?.GetContentText();
    }

    // ---- Tags ----

    /// <summary>Tags pointing at commits, by name.</summary>
    public IReadOnlyList<GitTag> Tags()
    {
        using var repo = Open();
        return [.. repo.Tags.Where(t => t.PeeledTarget is Commit).OrderBy(t => t.FriendlyName, StringComparer.Ordinal)
            .Select(t => new GitTag(t.FriendlyName, t.PeeledTarget.Sha, t.Annotation?.Message.TrimEnd(), t.IsAnnotated))];
    }

    /// <summary>Tags <paramref name="sha"/> (default HEAD); with a message the tag is annotated.</summary>
    public void CreateTag(string name, string? sha, string? message, GitAuthor author)
    {
        using var repo = Open();
        var target = sha is null ? repo.Head.Tip ?? throw new InvalidOperationException("Commit something before tagging.") : Resolve(repo, sha);
        if (string.IsNullOrWhiteSpace(message)) repo.ApplyTag(name, target.Sha);
        else repo.ApplyTag(name, target.Sha, Sig(author), message.Trim());
    }

    public void DeleteTag(string name)
    {
        using var repo = Open();
        repo.Tags.Remove(name);
    }

    public void PushTag(string name, GitCredentials? credentials = null)
    {
        using var repo = Open();
        Push(repo, $"refs/tags/{name}:refs/tags/{name}", credentials);
    }

    public void DeleteRemoteTag(string name, GitCredentials? credentials = null)
    {
        using var repo = Open();
        Push(repo, ":refs/tags/" + name, credentials);
    }

    // ---- internals ----

    /// <summary><paramref name="to"/> null = the working tree. Line counts when there are at most <paramref name="statsLimit"/> files.</summary>
    static IReadOnlyList<FileChange> Changes(Repository repo, Tree? from, Tree? to, int statsLimit)
    {
        var options = new CompareOptions { Similarity = SimilarityOptions.Renames };
        using var changes = to is null
            ? repo.Diff.Compare<TreeChanges>(from, DiffTargets.Index | DiffTargets.WorkingDirectory, null, null, options)
            : repo.Diff.Compare<TreeChanges>(from, to, options);
        var list = new List<FileChange>(changes.Count);
        foreach (var c in changes)
        {
            FileChangeKind? kind = c.Status switch
            {
                ChangeKind.Added or ChangeKind.Copied or ChangeKind.Untracked => FileChangeKind.Added,
                ChangeKind.Modified or ChangeKind.TypeChanged => FileChangeKind.Modified,
                ChangeKind.Deleted => FileChangeKind.Deleted,
                ChangeKind.Renamed => FileChangeKind.Renamed,
                _ => null,
            };
            if (kind is { } k) list.Add(new(Rel(c.Path), k == FileChangeKind.Renamed ? Rel(c.OldPath) : null, k));
        }
        if (list.Count == 0 || list.Count > statsLimit) return list;
        using var stats = to is null
            ? repo.Diff.Compare<PatchStats>(from, DiffTargets.Index | DiffTargets.WorkingDirectory, null, null, options)
            : repo.Diff.Compare<PatchStats>(from, to, options);
        for (var i = 0; i < list.Count; i++)
            if (stats[list[i].Path] is { } s) list[i] = list[i] with { Added = s.LinesAdded, Deleted = s.LinesDeleted };
        return list;
    }
}
