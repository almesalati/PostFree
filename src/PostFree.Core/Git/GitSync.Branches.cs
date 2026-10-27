namespace PostFree.Core.Git;

// Branches, merges between branches, diff and blame. Same rules as GitSync.cs: each call opens the repo briefly; paths are
// workspace-relative; revisions are branch names, "origin/<branch>" or commit shas.
public sealed partial class GitSync
{
    /// <summary>Name of the checked-out branch ("main" on an unborn repo).</summary>
    public string CurrentBranch => throw new NotImplementedException();

    /// <summary>Local branches plus remote-only ones from the last fetch, current first.</summary>
    public IReadOnlyList<BranchInfo> Branches() => throw new NotImplementedException();

    /// <summary>Creates <paramref name="name"/> at <paramref name="from"/> (default: HEAD) and optionally checks it out.</summary>
    public void CreateBranch(string name, string? from = null, bool checkout = true) => throw new NotImplementedException();

    /// <summary>Switches the working tree to <paramref name="name"/> (a remote-only branch gets a tracking local branch).
    /// Pending changes are committed first by the caller (<see cref="CommitAll"/>); throws if the tree is dirty or mid-merge.</summary>
    public void Checkout(string name) => throw new NotImplementedException();

    public void RenameBranch(string name, string newName) => throw new NotImplementedException();

    /// <summary>Deletes the local branch (never the current one).</summary>
    public void DeleteBranch(string name) => throw new NotImplementedException();

    public void Fetch(GitCredentials? credentials = null) => throw new NotImplementedException();

    /// <summary>Publishes <paramref name="name"/> to origin and tracks it.</summary>
    public void PushBranch(string name, GitCredentials? credentials = null) => throw new NotImplementedException();

    public void DeleteRemoteBranch(string name, GitCredentials? credentials = null) => throw new NotImplementedException();

    /// <summary>Merges <paramref name="source"/> into the current branch. Conflicts non-empty: left mid-merge, resolved with
    /// <see cref="ResolveConflict"/> then committed by <see cref="CommitMerge"/> (or <see cref="AbortMerge"/>).</summary>
    public IReadOnlyList<string> MergeBranch(string source, GitAuthor author, string? message = null) => throw new NotImplementedException();

    /// <summary>Commits a merge whose conflicts are all resolved, without syncing. Returns the remaining conflicts instead.</summary>
    public IReadOnlyList<string> CommitMerge(GitAuthor author, string? message = null) => throw new NotImplementedException();

    /// <summary>What merging <paramref name="source"/> into <paramref name="target"/> would do; the working tree is untouched.</summary>
    public MergePreview PreviewMerge(string source, string target) => throw new NotImplementedException();

    /// <summary>Commits reachable from <paramref name="to"/> but not from <paramref name="from"/> (all of <paramref name="to"/>'s
    /// history when null), newest first.</summary>
    public IReadOnlyList<GitCommitInfo> Log(string? from, string to, int max = 500) => throw new NotImplementedException();

    /// <summary>Files changed from <paramref name="from"/> to <paramref name="to"/>; <paramref name="to"/> null = the working tree.
    /// <paramref name="mergeBase"/>: compare against the merge base of the two (what a pull request would bring in).</summary>
    public IReadOnlyList<FileChange> Diff(string from, string? to = null, bool mergeBase = false) => throw new NotImplementedException();

    /// <summary>Who last changed each line of <paramref name="relativePath"/> at <paramref name="revision"/> (default: HEAD).</summary>
    public IReadOnlyList<BlameHunk> Blame(string relativePath, string? revision = null) => throw new NotImplementedException();

    /// <summary>Merges <paramref name="source"/> into <paramref name="target"/> inside a bare repository (the server's copy), moving
    /// the target ref only when there are no conflicts.</summary>
    public static BareMergeResult MergeBare(string repoPath, string source, string target, GitAuthor author, string message,
        MergeStrategy strategy) => throw new NotImplementedException();
}
