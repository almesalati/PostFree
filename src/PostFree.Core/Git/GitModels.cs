namespace PostFree.Core.Git;

/// <param name="IsRemoteOnly">Exists on origin only (not checked out locally yet).</param>
/// <param name="Ahead">Commits on the local branch not on its upstream; <paramref name="Behind"/> the reverse.</param>
public sealed record BranchInfo(
    string Name, bool IsCurrent, bool IsRemoteOnly, string? Upstream, int Ahead, int Behind,
    string? TipSha, string? TipAuthor, DateTimeOffset? TipWhen);

public enum FileChangeKind { Added, Modified, Deleted, Renamed }

/// <summary>One changed file between two revisions; <paramref name="OldPath"/> is set for renames.</summary>
public sealed record FileChange(string Path, string? OldPath, FileChangeKind Kind);

/// <summary>Consecutive lines (1-based <paramref name="StartLine"/>) last changed by one commit.</summary>
public sealed record BlameHunk(int StartLine, int LineCount, string Sha, string Author, string Email, DateTimeOffset When, string Summary);

/// <summary>What merging a branch would do, computed without touching the working tree.</summary>
public sealed record MergePreview(bool UpToDate, bool CanFastForward, IReadOnlyList<string> Conflicts)
{
    public bool HasConflicts => Conflicts.Count > 0;
}

public enum MergeStrategy { MergeCommit, Squash }

/// <summary>A merge done directly in a (bare) repository: the new target tip, or the conflicting paths (nothing written).</summary>
public sealed record BareMergeResult(string? Sha, IReadOnlyList<string> Conflicts);
