using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Git;
using LibGit2SharpException = LibGit2Sharp.LibGit2SharpException;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Branches of the workspace: switch, create, rename, delete, publish and merge. Every git step goes through <see cref="RunGitAsync"/>
/// (off the UI thread, serialized with auto-commit and sync); pending edits are committed on the branch they were made on first, and a
/// switch or merge re-reads the workspace through <see cref="ReloadFromDiskAsync"/> (items keep their identity, so open tabs stay).
/// Ownership rules (who may push, rename, delete) live in <see cref="IPullRequestSource"/>; failures here become an alert and false.
/// </summary>
public sealed partial class WorkspaceViewModel
{
    public const string DefaultBranch = "main";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnDefaultBranch))]
    public partial string CurrentBranch { get; private set; } = DefaultBranch;

    /// <summary>Also read by the realtime session's threads (a reference read).</summary>
    public bool IsOnDefaultBranch => CurrentBranch == DefaultBranch;

    /// <summary>Branch owners and pull requests: the server's for a linked workspace, else the local store. Set by the shell.</summary>
    [ObservableProperty] public partial IPullRequestSource? PullRequests { get; set; }

    /// <summary>The status bar's branch picker; null while there is no source (a server workspace while signed out).</summary>
    [ObservableProperty] public partial BranchPickerViewModel? BranchPicker { get; private set; }

    partial void OnPullRequestsChanged(IPullRequestSource? value) => BranchPicker = value is null ? null : new(value);

    GitAuthor Author => _session?.Author ?? new(AppSettings.Current?.GitName ?? Environment.UserName, AppSettings.Current?.GitEmail ?? "");

    /// <summary>Commits the debounced edits now (before git reads branches, e.g. a pull request's preview).</summary>
    internal Task CommitPendingAsync() => FlushCommitAsync();

    internal async Task RefreshCurrentBranchAsync()
    {
        if (Git is not null) CurrentBranch = await RunGitAsync(g => g.CurrentBranch);
    }

    /// <summary>Unsaved tabs stay open as drafts across a branch change; says so first. True: go ahead.</summary>
    async Task<bool> ConfirmDraftsAsync(string branch) =>
        DirtyCount == 0 || await Ui.ConfirmAsync("Switch branch",
            $"{DirtyCount} unsaved tab(s) stay open as drafts on \"{branch}\". Items that don't exist there are marked deleted; saving recreates them.",
            "Switch");

    /// <summary>
    /// Commits pending edits, checks out <paramref name="name"/> and re-reads the workspace. Auto-commit off: uncommitted changes are
    /// committed or carried over only as the user picks (<see cref="ResolveUncommittedAsync"/>).
    /// </summary>
    public async Task<bool> SwitchBranchAsync(string name)
    {
        if (Git is null || name == CurrentBranch || !await ConfirmDraftsAsync(name)) return false;
        var uncommitted = await ResolveUncommittedAsync("Switch branch", "Commit and switch", carryTo: name);
        if (uncommitted == Uncommitted.Cancel) return false;
        Perf.Command($"switch branch {name}");
        var t = Perf.Now;
        await FlushCommitAsync();
        var (author, commit, carry) = (Author, AutoCommit, uncommitted == Uncommitted.CarryOver);
        IReadOnlyList<string>? changed = null;
        if (!await BranchStepAsync("Switch branch", g =>
            {
                var c = Perf.Now;
                if (commit) g.CommitAll("Local changes", author);
                Perf.Log("branch switch: commit pending (pool)", c);
                c = Perf.Now;
                changed = g.Checkout(name, carry);
                Perf.Log("branch switch: checkout (pool)", c);
            }))
            return false;
        CurrentBranch = name;
        Perf.Log("branch switch: commit + checkout", t);
        // Pending edits were committed first (or carried over, still on disk), so the files the checkout didn't touch hold what the
        // live model holds.
        await ReloadFromDiskAsync(changed: changed);
        Perf.Log("branch switch → workspace reloaded", t);
        return true;
    }

    /// <summary>Creates <paramref name="name"/> at <paramref name="from"/> (null: the current branch) and checks it out.</summary>
    public async Task<bool> CreateBranchAsync(string name, string? from)
    {
        if (Git is null) return false;
        var moves = from is not null && from != CurrentBranch;
        if (moves && !await ConfirmDraftsAsync(name)) return false;
        // At the current branch the working tree carries over as it is; from elsewhere it is a switch.
        var uncommitted = moves ? await ResolveUncommittedAsync("New branch", "Commit and switch", carryTo: name) : Uncommitted.Clean;
        if (uncommitted == Uncommitted.Cancel) return false;
        await FlushCommitAsync();
        var (author, commit, carry) = (Author, AutoCommit, uncommitted == Uncommitted.CarryOver);
        if (!await BranchStepAsync("New branch", g =>
            {
                if (commit) g.CommitAll("Local changes", author);
                g.CreateBranch(name, from, checkout: !carry);
                if (carry) g.Checkout(name, carryChanges: true);
            }))
            return false;
        CurrentBranch = name;
        if (moves) await ReloadFromDiskAsync();
        return true;
    }

    public async Task<bool> RenameBranchAsync(string name, string newName)
    {
        if (Git is null || !await BranchStepAsync("Rename branch", g => g.RenameBranch(name, newName))) return false;
        if (CurrentBranch == name) CurrentBranch = newName;
        return true;
    }

    /// <summary>Deletes the local branch (never the current one). The caller confirms.</summary>
    public Task<bool> DeleteBranchAsync(string name) =>
        Git is null || name == CurrentBranch ? Task.FromResult(false) : BranchStepAsync("Delete branch", g => g.DeleteBranch(name));

    /// <summary>Pushes <paramref name="name"/> to the server and tracks it.</summary>
    public async Task<bool> PublishBranchAsync(string name)
    {
        if (Git is null || !HasRemote) return false;
        var (ok, credentials) = await CredentialsAsync("Publish branch");
        if (!ok) return false;
        await FlushCommitAsync();
        var (author, commit) = (Author, AutoCommit); // off: pushes what is committed, uncommitted changes stay local
        return await BranchStepAsync("Publish branch", g =>
        {
            if (commit) g.CommitAll("Local changes", author);
            g.PushBranch(name, credentials);
        });
    }

    /// <summary>Refreshes origin's branches; throws on git or network failures (the caller reports them).</summary>
    internal async Task FetchAsync()
    {
        if (Git is null || _session is null || !HasRemote) return;
        var credentials = await _session.GitCredentialsAsync();
        await RunGitAsync(g =>
        {
            g.Fetch(credentials);
            return true;
        });
        await RefreshUncommittedAsync(); // behind count
    }

    /// <summary>
    /// Merges <paramref name="source"/> (a branch or "origin/branch") into the current branch. Conflicts open the conflict window,
    /// whose Complete commits the merge without pushing. True once merged.
    /// </summary>
    public async Task<bool> MergeIntoCurrentAsync(string source, string? message = null)
    {
        if (Git is null) return false;
        if (await ResolveUncommittedAsync("Merge", "Commit and merge") == Uncommitted.Cancel) return false;
        Perf.Command($"merge {source}");
        await FlushCommitAsync();
        var (author, commit) = (Author, AutoCommit);
        IReadOnlyList<string> conflicts = [];
        if (!await BranchStepAsync("Merge", g =>
            {
                if (commit) g.CommitAll("Local changes", author);
                conflicts = g.MergeBranch(source, author, message);
            }))
            return false;
        if (conflicts.Count > 0) return await ResolveConflictsAsync(conflicts, commitOnly: true);
        await ReloadFromDiskAsync();
        return true;
    }

    /// <summary>Local pull request merge: <paramref name="source"/> into <paramref name="target"/> (switching there first). The merge commit's sha, or null.</summary>
    internal async Task<string?> MergeLocallyAsync(string source, string target, string message)
    {
        if (CurrentBranch != target && !await SwitchBranchAsync(target)) return null;
        if (!await MergeIntoCurrentAsync(source, message)) return null;
        return await RunGitAsync(g => g.History(null, 1) is [var tip, ..] ? tip.Sha : null);
    }

    /// <summary>
    /// "Update branch" of a pull request: brings <paramref name="from"/> (its target) into <paramref name="branch"/> (switching there
    /// first) through the conflict flow, then pushes when <paramref name="push"/>.
    /// </summary>
    internal async Task<bool> UpdateBranchAsync(string branch, string from, bool push)
    {
        if (CurrentBranch != branch && !await SwitchBranchAsync(branch)) return false;
        if (!await MergeIntoCurrentAsync(from, $"Merge {from} into {branch}")) return false;
        return !push || await PublishBranchAsync(branch);
    }

    /// <summary>A pull request was merged on the server: pull when it landed on the checked-out branch.</summary>
    internal Task AfterRemoteMergeAsync(string target) =>
        target == CurrentBranch && HasRemote ? SyncCoreAsync(quiet: true) : Task.CompletedTask;

    internal Task<string?> LastCommitMessageAsync(string branch) =>
        Git is null ? Task.FromResult<string?>(null)
            : RunGitAsync(g => g.Log(null, branch, 1) is [var c, ..] ? c.Message.Split('\n')[0].Trim() : null);

    /// <summary>Sync of a branch that was never pushed: nothing to pull, and the push has to be an explicit Publish.</summary>
    async Task<bool> IsUnpublishedBranchAsync() =>
        !IsOnDefaultBranch && await RunGitAsync(g => g.Branches().FirstOrDefault(b => b.IsCurrent) is { Upstream: null });

    /// <summary>The refusal text when the server rejects a push on this branch (the pull already went through).</summary>
    string ReadOnlyStatus() =>
        !IsOnDefaultBranch ? $"Read-only on {CurrentBranch} (another member's branch): pulled; local edits stay local"
        : PullRequests?.RequirePullRequests == true ? "Read-only on main (pull requests required): pulled; edit on a branch"
        : "Read-only (viewer): pulled; local edits stay local";

    async Task<(bool Ok, GitCredentials? Credentials)> CredentialsAsync(string title)
    {
        if (_session is null) return (false, null);
        try { return (true, await _session.GitCredentialsAsync()); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            await Ui.AlertAsync(title, ex.Message);
            return (false, null);
        }
    }

    async Task<bool> BranchStepAsync(string title, Action<GitSync> step)
    {
        try
        {
            return await RunGitAsync(g =>
            {
                step(g);
                return true;
            });
        }
        catch (Exception ex) when (ex is LibGit2SharpException or HttpRequestException or TaskCanceledException or InvalidOperationException
                                       or ArgumentException or IOException or UnauthorizedAccessException)
        {
            await Ui.AlertAsync(title, ex.Message);
            return false;
        }
    }
}
