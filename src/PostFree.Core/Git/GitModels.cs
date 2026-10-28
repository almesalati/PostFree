namespace PostFree.Core.Git;

/// <param name="IsRemoteOnly">Exists on origin only (not checked out locally yet).</param>
/// <param name="Ahead">Commits on the local branch not on its upstream; <paramref name="Behind"/> the reverse.</param>
public sealed record BranchInfo(
    string Name, bool IsCurrent, bool IsRemoteOnly, string? Upstream, int Ahead, int Behind,
    string? TipSha, string? TipAuthor, DateTimeOffset? TipWhen);

public enum FileChangeKind { Added, Modified, Deleted, Renamed }

/// <summary>One changed file between two revisions; <paramref name="OldPath"/> is set for renames. <paramref name="Added"/> /
/// <paramref name="Deleted"/>: changed line counts, -1 when not computed (see <see cref="GitSync.Diff"/>).</summary>
public sealed record FileChange(string Path, string? OldPath, FileChangeKind Kind, int Added = -1, int Deleted = -1);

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

/// <summary>A commit of the history graph: its parents (first = mainline) and the refs pointing at it ("main", "origin/main", "tag: v1").
/// <paramref name="IsHead"/>: the checked-out commit; its branch is then the first ref.</summary>
public sealed record GitGraphCommit(string Sha, string Message, string Author, string Email, DateTimeOffset When,
    IReadOnlyList<string> Parents, IReadOnlyList<string> Refs, bool IsHead = false)
{
    public string ShortSha => Sha[..Math.Min(7, Sha.Length)];
    public string Summary => Message.AsSpan().IndexOf('\n') is var nl and >= 0 ? Message[..nl].TrimEnd() : Message;
    /// <summary>The message after its first line (empty for a one-line message).</summary>
    public string Body => Message.AsSpan().IndexOf('\n') is var nl and >= 0 ? Message[(nl + 1)..].Trim() : "";
}

/// <summary>The checked-out branch against its upstream, what is left to commit or sync, and an operation in progress.</summary>
/// <param name="Uncommitted">Working tree vs HEAD.</param>
/// <param name="Unsynced">Working tree vs the upstream tip (commits not pushed yet plus <paramref name="Uncommitted"/>); vs HEAD without one.</param>
/// <param name="Operation">"Merge", "Revert", "CherryPick"… while one waits for its conflicts; null otherwise.</param>
/// <param name="Tip">HEAD's sha (null before the first commit).</param>
public sealed record GitWorkingState(string Branch, string? Upstream, int Ahead, int Behind, IReadOnlyList<FileChange> Uncommitted,
    IReadOnlyList<FileChange> Unsynced, int Stashes, string? Operation, string? Tip);

public sealed record GitTag(string Name, string Sha, string? Message, bool IsAnnotated);

/// <summary>A stash entry; <paramref name="Index"/> 0 is the newest.</summary>
public sealed record GitStash(int Index, string Message, string Sha, DateTimeOffset When);

/// <summary>Reset modes the app offers: keep the changes in the working tree (mixed) or drop them (hard).</summary>
public enum GitResetMode { KeepChanges, DiscardChanges }
