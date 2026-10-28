using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Git;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Source control: the working state (<see cref="GitState"/>, refreshed with the uncommitted count), the sidebar's change marks, and
/// the operations of the Source Control pane and the history graph: selective commit, amend, undo, revert, cherry-pick, reset,
/// stashes and tags. Every step goes through <see cref="BranchStepAsync"/> (serialized git off the UI thread, failures alerted).
/// </summary>
public sealed partial class WorkspaceViewModel
{
    /// <summary>Branch, ahead/behind, uncommitted and unsynced files, stashes, operation in progress; null until git is attached.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncCounts))]
    public partial GitWorkingState? GitState { get; private set; }

    /// <summary>"↑2 ↓1" for the status bar's branch item; empty when in step with the server (or there is none).</summary>
    public string SyncCounts => GitState is { } s
        ? string.Join(' ', (string?[])[s.Ahead > 0 ? $"↑{s.Ahead}" : null, s.Behind > 0 ? $"↓{s.Behind}" : null]).Trim()
        : "";

    SourceControlViewModel? _sourceControl;

    /// <summary>The Source Control pane's view-model (one per workspace, built on first use).</summary>
    public SourceControlViewModel SourceControl => _sourceControl ??= new(this);

    readonly List<TreeNodeViewModel> _marked = [];

    /// <summary>Reads the working state on the pool and applies it: the uncommitted count, the pane, the sidebar marks.</summary>
    async Task RefreshGitStateAsync()
    {
        var t = Perf.Now;
        var state = await RunGitAsync(g => g.State());
        Perf.Log($"git state ({state.Uncommitted.Count} uncommitted, {state.Unsynced.Count} unsynced)", t);
        GitState = state;
        UncommittedCount = AutoCommit ? 0 : state.Uncommitted.Count;
        ApplyGitMarks(state.Unsynced);
    }

    /// <summary>
    /// Marks the sidebar rows whose file is changed since the last sync (or commit, without a server): the change letter on the item,
    /// a dot on the folders above it. Only rows that change are touched.
    /// </summary>
    void ApplyGitMarks(IReadOnlyList<FileChange> changes)
    {
        if (changes.Count == 0 && _marked.Count == 0) return;
        var kinds = new Dictionary<string, FileChangeKind>(changes.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var c in changes) kinds[c.Path] = c.Kind;
        var marks = new Dictionary<TreeNodeViewModel, char>();
        if (kinds.Count > 0)
            foreach (var item in Workspace.AllItems())
            {
                if (RelativePathOf(item) is not { } path || !kinds.TryGetValue(path, out var kind) || FindNode(item) is not { } node) continue;
                marks[node] = Letter(kind);
                for (var parent = item.Parent; parent is not null; parent = parent.Parent)
                    if (FindNode(parent) is { } above) marks.TryAdd(above, TreeNodeViewModel.ChildChangedMark);
            }
        foreach (var node in _marked)
            if (!marks.ContainsKey(node)) node.GitMark = default;
        _marked.Clear();
        foreach (var (node, mark) in marks)
        {
            node.GitMark = mark;
            _marked.Add(node);
        }

        static char Letter(FileChangeKind kind) => kind switch
        {
            FileChangeKind.Added => 'A',
            FileChangeKind.Deleted => 'D',
            FileChangeKind.Renamed => 'R',
            _ => 'M',
        };
    }

    /// <summary>Commits only <paramref name="paths"/> (the pane's checked files); <paramref name="amend"/> replaces the last commit.</summary>
    public async Task<bool> CommitFilesAsync(IReadOnlyList<string> paths, string message, bool amend)
    {
        if (Git is null || message.Length == 0 || paths.Count == 0 && !amend) return false;
        Perf.Command(amend ? "amend" : "commit files");
        var author = Author;
        string? sha = null;
        var ok = await BranchStepAsync(amend ? "Amend last commit" : "Commit", g => sha = g.Commit(paths, message, author, amend));
        await RefreshUncommittedAsync();
        return ok && sha is not null;
    }

    /// <summary>Takes the last commit back into the working tree (auto-commit off only: on, it would be committed again at once).</summary>
    public async Task<GitCommitInfo?> UndoLastCommitAsync()
    {
        if (Git is null || AutoCommit) return null;
        GitCommitInfo? undone = null;
        await BranchStepAsync("Undo last commit", g => undone = g.UndoLastCommit());
        await RefreshUncommittedAsync();
        return undone;
    }

    /// <summary>A step that rewrites the working tree from history (revert, cherry-pick): pending edits are committed (or the user
    /// commits them) first, conflicts open the conflict window, and the workspace is re-read after.</summary>
    async Task<bool> HistoryStepAsync(string title, Func<GitSync, GitAuthor, IReadOnlyList<string>> step)
    {
        if (Git is null) return false;
        if (await ResolveUncommittedAsync(title, $"Commit and {title.ToLowerInvariant()}") == Uncommitted.Cancel) return false;
        Perf.Command(title);
        await FlushCommitAsync();
        var author = Author;
        IReadOnlyList<string> conflicts = [];
        if (!await BranchStepAsync(title, g => conflicts = step(g, author))) return false;
        if (conflicts.Count > 0) return await ResolveConflictsAsync(conflicts, commitOnly: true);
        await ReloadFromDiskAsync();
        return true;
    }

    public Task<bool> RevertAsync(string sha) => HistoryStepAsync("Revert", (g, a) => g.Revert(sha, a));

    public Task<bool> CherryPickAsync(string sha) => HistoryStepAsync("Cherry-pick", (g, a) => g.CherryPick(sha, a));

    /// <summary>Moves the current branch to <paramref name="sha"/> (the caller confirms) and re-reads the workspace.</summary>
    public async Task<bool> ResetToAsync(string sha, GitResetMode mode)
    {
        if (Git is null) return false;
        Perf.Command($"reset {mode}");
        await FlushCommitAsync();
        if (!await BranchStepAsync("Reset", g => g.Reset(sha, mode))) return false;
        await ReloadFromDiskAsync();
        return true;
    }

    /// <summary>Picks up a merge, revert or cherry-pick left waiting for its conflicts (the pane's banner).</summary>
    public async Task ResolvePendingOperationAsync()
    {
        if (Git is null) return;
        IReadOnlyList<string> conflicts;
        try { conflicts = await RunGitAsync(g => g.Conflicts()); }
        catch (Exception ex) when (ChangesViewModel.IsGitError(ex)) { await Ui.AlertAsync("Resolve conflicts", ex.Message); return; }
        // A sync's merge completes (and pushes) through Sync; a branch merge, revert or cherry-pick is committed here.
        if (GitState?.Operation == "Merge" && HasRemote) await SyncCoreAsync(quiet: false);
        else await ResolveConflictsAsync(conflicts, commitOnly: true);
        await RefreshUncommittedAsync();
    }

    public async Task AbortPendingOperationAsync()
    {
        if (Git is null || !await Ui.ConfirmAsync("Abort", "Drop the unfinished operation and return to the last commit? Conflict resolutions made so far are lost.",
                "Abort", danger: true))
            return;
        await BranchStepAsync("Abort", g => g.AbortMerge());
        await ReloadFromDiskAsync();
    }

    // ---- Stashes ----

    /// <summary>Puts the uncommitted changes aside (new files too) and re-reads the workspace. False when there was nothing to stash.</summary>
    public async Task<bool> StashAsync(string? message)
    {
        if (Git is null) return false;
        Perf.Command("stash");
        await FlushCommitAsync(); // auto-commit on: nothing stays uncommitted for long; commit the burst rather than stash half of it
        var author = Author;
        GitStash? stash = null;
        if (!await BranchStepAsync("Stash changes", g => stash = g.Stash(message, author))) return false;
        if (stash is null)
        {
            await Ui.AlertAsync("Stash changes", "There are no uncommitted changes to stash.");
            return false;
        }
        _pendingChanges.Clear();
        await ReloadFromDiskAsync();
        return true;
    }

    public async Task<bool> ApplyStashAsync(int index, bool drop)
    {
        if (Git is null) return false;
        Perf.Command(drop ? "pop stash" : "apply stash");
        await FlushCommitAsync();
        if (!await BranchStepAsync(drop ? "Pop stash" : "Apply stash", g => g.ApplyStash(index, drop))) return false;
        await ReloadFromDiskAsync();
        Changed("Apply stash"); // auto-commit commits it; off, it is the suggested message
        return true;
    }

    public async Task<bool> DropStashAsync(int index)
    {
        if (Git is null || !await BranchStepAsync("Drop stash", g => g.DropStash(index))) return false;
        await RefreshUncommittedAsync();
        return true;
    }

    /// <summary>The changes browser over a stash: its files against the commit it was made on.</summary>
    public void ShowStashChanges(GitStash stash)
    {
        if (Git is null) return;
        var index = stash.Index;
        var source = new ChangeSource(
            () => RunGitAsync(g => g.StashChanges(index)),
            change => RunGitAsync(g =>
            {
                var @base = g.Stashes().ElementAtOrDefault(index) is { } s ? s.Sha + "^" : "HEAD";
                var old = change.Kind == FileChangeKind.Added ? null : g.FileAt(@base, change.OldPath ?? change.Path);
                var @new = change.Kind == FileChangeKind.Deleted ? null : g.StashFileAt(index, change.Path);
                return (old, @new);
            }));
        ShowChanges(new ChangesViewModel($"Stash: {stash.Message}", source, ItemNameLookup()));
    }

    // ---- Tags ----

    public async Task<bool> CreateTagAsync(string name, string? sha, string? message)
    {
        if (Git is null) return false;
        await FlushCommitAsync();
        var author = Author;
        return await BranchStepAsync("New tag", g => g.CreateTag(name, sha, message, author));
    }

    /// <summary>Deletes the tag locally and, when <paramref name="onServer"/>, on the server too.</summary>
    public async Task<bool> DeleteTagAsync(string name, bool onServer)
    {
        if (Git is null) return false;
        GitCredentials? credentials = null;
        if (onServer)
        {
            var (ok, c) = await CredentialsAsync("Delete tag");
            if (!ok) return false;
            credentials = c;
        }
        return await BranchStepAsync("Delete tag", g =>
        {
            if (onServer) g.DeleteRemoteTag(name, credentials);
            g.DeleteTag(name);
        });
    }

    public async Task<bool> PushTagAsync(string name)
    {
        if (Git is null || !HasRemote) return false;
        var (ok, credentials) = await CredentialsAsync("Publish tag");
        return ok && await BranchStepAsync("Publish tag", g => g.PushTag(name, credentials));
    }

    // ---- Windows ----

    /// <summary>The history graph of the workspace (all branches and tags).</summary>
    public void ShowGraph()
    {
        if (Git is null) return;
        var vm = new CommitGraphViewModel(this);
        Ui.Show(vm);
        _ = vm.LoadAsync();
    }

    /// <summary>The item's name for a workspace-relative path, else the file's (pane rows, marks).</summary>
    internal static string LocationOf(string path)
    {
        var dir = Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "";
        return Path.GetFileName(path) == WorkspaceStore.FolderFile ? Path.GetDirectoryName(dir)?.Replace('\\', '/') ?? "" : dir;
    }
}
