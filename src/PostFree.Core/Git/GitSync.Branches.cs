using LibGit2Sharp;

namespace PostFree.Core.Git;

// Branches, merges between branches, diff and blame. Same rules as GitSync.cs: each call opens the repo briefly; paths are
// workspace-relative; revisions are branch names, "origin/<branch>" or commit shas.
public sealed partial class GitSync
{
    /// <summary>Name of the checked-out branch ("main" on an unborn repo).</summary>
    public string CurrentBranch
    {
        get { using var repo = Open(); return repo.Head.FriendlyName; }
    }

    /// <summary>Local branches plus remote-only ones from the last fetch, current first.</summary>
    public IReadOnlyList<BranchInfo> Branches()
    {
        using var repo = Open();
        List<BranchInfo> local = [], remoteOnly = [];
        HashSet<string> localNames = [];
        foreach (var b in repo.Branches)
            if (!b.IsRemote)
            {
                localNames.Add(b.FriendlyName);
                var tracking = b.IsTracking ? b.TrackingDetails : null;
                local.Add(Info(b, b.FriendlyName, b.IsCurrentRepositoryHead, false,
                    b.IsTracking ? b.TrackedBranch.FriendlyName : null, tracking?.AheadBy ?? 0, tracking?.BehindBy ?? 0));
            }
        foreach (var b in repo.Branches)
        {
            if (!b.IsRemote || b.RemoteName != Origin || b.Reference is SymbolicReference) continue; // skip origin/HEAD
            var name = b.FriendlyName[(Origin.Length + 1)..];
            if (!localNames.Contains(name)) remoteOnly.Add(Info(b, name, false, true, b.FriendlyName, 0, 0));
        }
        return [.. local.OrderByDescending(b => b.IsCurrent).ThenBy(b => b.Name, StringComparer.Ordinal),
            .. remoteOnly.OrderBy(b => b.Name, StringComparer.Ordinal)];

        static BranchInfo Info(Branch b, string name, bool current, bool remoteOnly, string? upstream, int ahead, int behind) =>
            new(name, current, remoteOnly, upstream, ahead, behind, b.Tip?.Sha, b.Tip?.Author.Name, b.Tip?.Author.When);
    }

    /// <summary>Creates <paramref name="name"/> at <paramref name="from"/> (default: HEAD) and optionally checks it out.</summary>
    public void CreateBranch(string name, string? from = null, bool checkout = true)
    {
        using (var repo = Open())
        {
            var start = from is null ? repo.Head.Tip ?? throw new InvalidOperationException("Commit something before creating a branch.")
                : Resolve(repo, from);
            repo.CreateBranch(name, start);
            // At HEAD the working tree already matches: just move HEAD (works with pending changes, no checkout cost).
            if (checkout && start == repo.Head.Tip) { repo.Refs.UpdateTarget("HEAD", "refs/heads/" + name); return; }
        }
        if (checkout) Checkout(name);
    }

    /// <summary>Switches the working tree to <paramref name="name"/> (a remote-only branch gets a tracking local branch).
    /// Pending changes are committed first by the caller (<see cref="CommitAll"/>); throws if the tree is dirty or mid-merge, unless
    /// <paramref name="carryChanges"/>: then they stay in the working tree as with git, and a change the switch would overwrite
    /// throws <see cref="CheckoutConflictException"/> with the files untouched.
    /// Returns the workdir-relative paths ('/') the checkout wrote or deleted, or null when libgit2 checked out (paths unknown).</summary>
    public IReadOnlyList<string>? Checkout(string name, bool carryChanges = false)
    {
        using var repo = Open();
        if (repo.Head.FriendlyName == name) return [];
        if (repo.Info.CurrentOperation != CurrentOperation.None)
            throw new InvalidOperationException("Finish or abort the merge before switching branches.");
        var dirty = repo.RetrieveStatus(new StatusOptions { IncludeUntracked = true }).IsDirty;
        if (dirty && !carryChanges)
            throw new InvalidOperationException("Commit or discard your changes before switching branches.");
        var branch = repo.Branches[name];
        if (branch is null || branch.IsRemote)
        {
            var remote = repo.Branches[$"{Origin}/{name}"] ?? throw new ArgumentException($"No branch named '{name}'.", nameof(name));
            branch = repo.CreateBranch(name, remote.Tip);
            branch = repo.Branches.Update(branch, b => b.Remote = Origin, b => b.UpstreamBranch = "refs/heads/" + name);
        }
        var from = repo.Head.FriendlyName;
        // NOTE: carried changes go through libgit2's safe checkout (slower than the direct write on a big switch); the direct write
        // would need the dirty paths in its overwrite check to take them.
        if (!dirty && repo.Head.Tip is { } tip && branch.Tip is { } target && WriteChanges(repo, tip.Tree, target.Tree, out var changed))
        {
            repo.Refs.UpdateTarget(repo.Refs.Head, repo.Refs[branch.CanonicalName], $"checkout: moving from {from} to {name}");
            // Whatever the direct write missed (it shouldn't): libgit2 brings the tree in line, touching only what differs.
            if (!repo.RetrieveStatus(new StatusOptions()).IsDirty) return changed;
            Commands.Checkout(repo, branch, new CheckoutOptions { CheckoutModifiers = CheckoutModifiers.Force });
            return null;
        }
        Commands.Checkout(repo, branch);
        return null;
    }

    /// <summary>
    /// Brings a clean working tree at <paramref name="from"/> to <paramref name="to"/> directly: deletes the removed files and writes
    /// and indexes the added and changed ones on parallel handles (<see cref="ParallelIndex"/>; one at a time, each written file costs
    /// ~1.5-2 ms under real-time antivirus). False, with nothing touched, when a change isn't a plain file (renames, executables,
    /// links, .gitattributes): libgit2's checkout handles those.
    /// </summary>
    static bool WriteChanges(Repository repo, Tree from, Tree to, out IReadOnlyList<string>? changed)
    {
        changed = null;
        var changes = repo.Diff.Compare<TreeChanges>(from, to);
        List<string> write = [], delete = [];
        foreach (var c in changes)
        {
            var path = Rel(c.Path);
            if (Path.GetFileName(path) == ".gitattributes") return false;
            switch (c.Status)
            {
                case ChangeKind.Added or ChangeKind.Modified when c.Mode == Mode.NonExecutableFile && c.OldMode is Mode.NonExecutableFile or Mode.Nonexistent:
                    write.Add(path);
                    break;
                case ChangeKind.Deleted when c.OldMode == Mode.NonExecutableFile:
                    delete.Add(path);
                    break;
                default:
                    return false;
            }
        }
        var root = repo.Info.WorkingDirectory;
        foreach (var path in delete)
        {
            var full = Path.Combine(root, path);
            File.Delete(full);
            // As checkout does: folders left empty go too.
            for (var dir = Path.GetDirectoryName(full); dir is not null && dir.Length > root.Length && !Directory.EnumerateFileSystemEntries(dir).Any();
                 dir = Path.GetDirectoryName(dir))
                Directory.Delete(dir);
        }
        HashSet<string> replaced = [.. write, .. delete];
        if (OperatingSystem.IsWindows())
            ParallelIndex.WriteIndexed(root.TrimEnd(Path.DirectorySeparatorChar), [.. write.Select(p => ((Blob)to[p].Target) is var blob ? (p, blob.Id, Bytes(blob)) : default)],
                path => !replaced.Contains(path));
        else
            ParallelIndex.Run(root.TrimEnd(Path.DirectorySeparatorChar), write, null, (handle, share) =>
            {
                foreach (var path in share)
                {
                    WriteBlob((Blob)to[path].Target, Path.Combine(root, path));
                    handle.Index.Add(path);
                }
            }, keep: path => !replaced.Contains(path));
        changed = [.. write, .. delete];
        return true;
    }

    static byte[] Bytes(Blob blob)
    {
        using var stream = blob.GetContentStream();
        var bytes = new byte[blob.Size];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Renames the local branch; its upstream (if any) follows the new name, which the next push or sync publishes.</summary>
    public void RenameBranch(string name, string newName)
    {
        using var repo = Open();
        var branch = repo.Branches[name];
        if (branch is null || branch.IsRemote) throw new ArgumentException($"No local branch named '{name}'.", nameof(name));
        var tracked = branch.UpstreamBranchCanonicalName is not null;
        var renamed = repo.Branches.Rename(branch, newName); // libgit2 moves the branch.<name> config section too
        if (tracked) repo.Branches.Update(renamed, b => b.Remote = Origin, b => b.UpstreamBranch = "refs/heads/" + newName);
    }

    /// <summary>Deletes the local branch (never the current one).</summary>
    public void DeleteBranch(string name)
    {
        using var repo = Open();
        var branch = repo.Branches[name];
        if (branch is null || branch.IsRemote) throw new ArgumentException($"No local branch named '{name}'.", nameof(name));
        if (branch.IsCurrentRepositoryHead) throw new InvalidOperationException("Switch to another branch before deleting this one.");
        repo.Branches.Remove(branch);
    }

    /// <summary>Updates the remote-tracking branches (pruning ones deleted on origin); local branches don't move.</summary>
    public void Fetch(GitCredentials? credentials = null)
    {
        using var repo = Open();
        Remote(() => Commands.Fetch(repo, Origin, [], new FetchOptions { CredentialsProvider = Provider(credentials), Prune = true }, null));
    }

    /// <summary>Publishes <paramref name="name"/> to origin and tracks it.</summary>
    public void PushBranch(string name, GitCredentials? credentials = null)
    {
        using var repo = Open();
        var branch = repo.Branches[name];
        if (branch is null || branch.IsRemote) throw new ArgumentException($"No local branch named '{name}'.", nameof(name));
        Push(repo, $"{branch.CanonicalName}:{branch.CanonicalName}", credentials);
        repo.Branches.Update(branch, b => b.Remote = Origin, b => b.UpstreamBranch = branch.CanonicalName);
    }

    public void DeleteRemoteBranch(string name, GitCredentials? credentials = null)
    {
        using var repo = Open();
        Push(repo, ":refs/heads/" + name, credentials);
        if (repo.Refs[$"refs/remotes/{Origin}/{name}"] is { } tracking) repo.Refs.Remove(tracking);
    }

    static void Push(Repository repo, string refspec, GitCredentials? credentials)
    {
        string? error = null;
        var remote = repo.Network.Remotes[Origin] ?? throw new InvalidOperationException("No remote configured.");
        Remote(() => repo.Network.Push(remote, refspec,
            new PushOptions { CredentialsProvider = Provider(credentials), OnPushStatusError = e => error = e.Message }));
        if (error is not null) throw new InvalidOperationException("Push rejected: " + error);
    }

    /// <summary>Merges <paramref name="source"/> into the current branch. Conflicts non-empty: left mid-merge, resolved with
    /// <see cref="ResolveConflict"/> then committed by <see cref="CommitMerge"/> (or <see cref="AbortMerge"/>).</summary>
    public IReadOnlyList<string> MergeBranch(string source, GitAuthor author, string? message = null)
    {
        using var repo = Open();
        if (repo.Info.CurrentOperation != CurrentOperation.None)
            throw new InvalidOperationException("Finish or abort the current merge first.");
        var result = repo.Merge(Resolve(repo, source), Sig(author), new MergeOptions
        {
            FastForwardStrategy = FastForwardStrategy.Default,
            FileConflictStrategy = CheckoutFileConflictStrategy.Normal,
            CommitOnSuccess = false, // committed below with our message
        });
        message ??= $"Merge branch '{source}' into {repo.Head.FriendlyName}";
        if (result.Status == MergeStatus.Conflicts)
        {
            File.WriteAllText(Path.Combine(repo.Info.Path, "MERGE_MSG"), message + "\n"); // CommitMerge picks it up
            return ConflictPaths(repo);
        }
        if (result.Status == MergeStatus.NonFastForward) Commit(repo, author, message);
        return [];
    }

    /// <summary>Commits a merge whose conflicts are all resolved, without syncing. Returns the remaining conflicts instead.</summary>
    public IReadOnlyList<string> CommitMerge(GitAuthor author, string? message = null)
    {
        using var repo = Open();
        if (ConflictPaths(repo) is { Count: > 0 } left) return left;
        if (repo.Info.CurrentOperation == CurrentOperation.Merge)
            Commit(repo, author, message ?? repo.Info.Message?.TrimEnd() ?? "Merge");
        return [];
    }

    static void Commit(Repository repo, GitAuthor author, string message)
    {
        Commands.Stage(repo, "*");
        var sig = Sig(author);
        repo.Commit(message, sig, sig, new CommitOptions { AllowEmptyCommit = true });
        PersistTreeCache(repo);
    }

    /// <summary>What merging <paramref name="source"/> into <paramref name="target"/> would do; the working tree is untouched.</summary>
    public MergePreview PreviewMerge(string source, string target)
    {
        using var repo = Open();
        Commit s = Resolve(repo, source), t = Resolve(repo, target);
        var mergeBase = repo.ObjectDatabase.FindMergeBase(s, t);
        if (mergeBase == s) return new(true, false, []);
        if (mergeBase == t) return new(false, true, []);
        var merged = repo.ObjectDatabase.MergeCommits(t, s, new MergeTreeOptions());
        return new(false, false, merged.Status == MergeTreeStatus.Conflicts ? Paths(merged.Conflicts) : []);
    }

    /// <summary>The best common ancestor of <paramref name="a"/> and <paramref name="b"/> (what a merge compares against); null when
    /// the histories are unrelated.</summary>
    public string? MergeBase(string a, string b)
    {
        using var repo = Open();
        return repo.ObjectDatabase.FindMergeBase(Resolve(repo, a), Resolve(repo, b))?.Sha;
    }

    /// <summary>Commits reachable from <paramref name="to"/> but not from <paramref name="from"/> (all of <paramref name="to"/>'s
    /// history when null), newest first.</summary>
    public IReadOnlyList<GitCommitInfo> Log(string? from, string to, int max = 500)
    {
        using var repo = Open();
        var filter = new CommitFilter
        {
            IncludeReachableFrom = Resolve(repo, to),
            ExcludeReachableFrom = from is null ? null : Resolve(repo, from),
            SortBy = CommitSortStrategies.Topological | CommitSortStrategies.Time,
        };
        return [.. repo.Commits.QueryBy(filter).Take(max).Select(c => new GitCommitInfo(c.Sha, c.Message.TrimEnd(), c.Author.Name, c.Author.When))];
    }

    /// <summary>Files changed from <paramref name="from"/> to <paramref name="to"/>; <paramref name="to"/> null = the working tree.
    /// <paramref name="mergeBase"/>: compare against the merge base of the two (what a pull request would bring in).</summary>
    public IReadOnlyList<FileChange> Diff(string from, string? to = null, bool mergeBase = false)
    {
        using var repo = Open();
        // "<sha>^" of a root commit has no parent: everything the commit added, against the empty tree.
        var old = from.EndsWith('^') && !Resolve(repo, from[..^1]).Parents.Any() ? null : Resolve(repo, from);
        var target = to is null ? null : Resolve(repo, to);
        if (mergeBase && old is not null && (target ?? repo.Head.Tip) is { } other)
            old = repo.ObjectDatabase.FindMergeBase(old, other) ?? old;
        var options = new CompareOptions { Similarity = SimilarityOptions.Renames };
        // NOTE: against the working tree a moved, not yet committed file shows as deleted + added (LibGit2Sharp doesn't expose
        // libgit2's rename detection for untracked files); committed changes get renames. Stage into a scratch index if needed.
        using var changes = target is null
            ? repo.Diff.Compare<TreeChanges>(old?.Tree, DiffTargets.Index | DiffTargets.WorkingDirectory, null, null, options)
            : repo.Diff.Compare<TreeChanges>(old?.Tree, target.Tree, options);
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
            if (kind is { } k)
                list.Add(new(Rel(c.Path), k == FileChangeKind.Renamed ? Rel(c.OldPath) : null, k));
        }
        return list;
    }

    /// <summary>Who last changed each line of <paramref name="relativePath"/> at <paramref name="revision"/> (default: HEAD).</summary>
    public IReadOnlyList<BlameHunk> Blame(string relativePath, string? revision = null)
    {
        using var repo = Open();
        var options = new BlameOptions { StartingAt = revision is null ? repo.Head.Tip : Resolve(repo, revision) };
        return [.. repo.Blame(Rel(relativePath), options).Select(h => new BlameHunk(h.FinalStartLineNumber + 1, h.LineCount,
            h.FinalCommit.Sha, h.FinalSignature.Name, h.FinalSignature.Email, h.FinalSignature.When, h.FinalCommit.MessageShort))];
    }

    /// <summary>Merges <paramref name="source"/> into <paramref name="target"/> inside a bare repository (the server's copy), moving
    /// the target ref only when there are no conflicts. MergeCommit always writes a merge commit (also when a fast-forward
    /// was possible) so merged pull requests stay visible in history; Squash writes one commit on the target with the merged tree.
    /// Already merged: the target's current tip, nothing written.</summary>
    public static BareMergeResult MergeBare(string repoPath, string source, string target, GitAuthor author, string message,
        MergeStrategy strategy)
    {
        using var repo = new Repository(repoPath);
        var targetRef = repo.Refs["refs/heads/" + target] ?? throw new ArgumentException($"No branch named '{target}'.", nameof(target));
        Commit s = Resolve(repo, source), t = repo.Lookup<Commit>(targetRef.TargetIdentifier);
        if (repo.ObjectDatabase.FindMergeBase(s, t) == s) return new(t.Sha, []);
        var merged = repo.ObjectDatabase.MergeCommits(t, s, new MergeTreeOptions());
        if (merged.Status == MergeTreeStatus.Conflicts) return new(null, Paths(merged.Conflicts));
        var sig = Sig(author);
        var commit = repo.ObjectDatabase.CreateCommit(sig, sig, message, merged.Tree,
            strategy == MergeStrategy.Squash ? [t] : [t, s], prettifyMessage: true);
        repo.Refs.UpdateTarget(targetRef, commit.Id, $"merge {source}"); // fails if the ref moved since it was read
        return new(commit.Sha, []);
    }

    /// <summary>A branch name, or anything rev-parse takes ("&lt;sha&gt;^", tags). Not a valid branch name ("&lt;sha&gt;^"): skip the
    /// branch lookup, which throws on it.</summary>
    static Commit Resolve(Repository repo, string revision) =>
        (Reference.IsValidName("refs/heads/" + revision) ? repo.Branches[revision]?.Tip : null) ?? repo.Lookup<Commit>(revision)
        ?? throw new ArgumentException($"Unknown branch or commit '{revision}'.", nameof(revision));

    static IReadOnlyList<string> Paths(IEnumerable<Conflict> conflicts) =>
        [.. conflicts.Select(c => (c.Ours ?? c.Theirs ?? c.Ancestor).Path.Replace('\\', '/')).Distinct()];
}
