using System.IO;
using System.Net.Http;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibGit2SharpException = LibGit2Sharp.LibGit2SharpException;
using PostFree.Core.Git;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>Git side of a workspace: debounced auto-commit, sync with the server remote, reload after pulls, history.</summary>
public sealed partial class WorkspaceViewModel
{
    static readonly TimeSpan CommitDelay = TimeSpan.FromSeconds(2);

    // One git operation at a time per workspace; all of them run off the UI thread.
    readonly SemaphoreSlim _gitLock = new(1, 1);
    readonly List<string> _pendingChanges = [];
    CancellationTokenSource? _commitDelay;
    ServerSession? _session;
    bool _resolving; // the conflict window is open

    public GitSync? Git { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SyncCommand))]
    public partial bool HasRemote { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SyncCommand))]
    public partial bool IsSyncing { get; set; }

    [ObservableProperty] public partial string SyncStatus { get; set; } = "";

    /// <summary>The server refused a push (Viewer): sync only pulls.</summary>
    [ObservableProperty] public partial bool IsReadOnly { get; set; }

    /// <summary>Makes the workspace a git repo (no-op if it already is) and picks up its remote.</summary>
    public async Task AttachGitAsync(ServerSession session)
    {
        _session = session;
        try
        {
            var author = session.Author;
            Git = await Task.Run(() => GitSync.Init(Workspace.Root, author));
            await RefreshCurrentBranchAsync();
            HasRemote = await RunGitAsync(g => g.HasRemote);
            if ((await RunGitAsync(g => g.Conflicts())).Count > 0) SyncStatus = "Unfinished merge: Sync to resolve";
            else if (HasRemote && session.IsSignedIn) await SyncCoreAsync(quiet: true);
            if (_pendingChanges.Count > 0) await FlushCommitAsync();
        }
        catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException)
        {
            SyncStatus = $"Git unavailable: {ex.Message}";
        }
    }

    /// <summary>Runs a git operation on the thread pool, serialized with every other git operation on this workspace.</summary>
    internal async Task<T> RunGitAsync<T>(Func<GitSync, T> operation)
    {
        var git = Git ?? throw new InvalidOperationException("This workspace is not a git repository.");
        await _gitLock.WaitAsync();
        // Released on the pool thread, so a synchronous wait on the UI thread (exit flush) can't deadlock with it.
        return await Task.Run(() =>
        {
            try { return operation(git); }
            finally { _gitLock.Release(); }
        });
    }

    // ---- Auto-commit ----

    /// <summary>Records a change on disk; changes within a ~2s burst become one commit.</summary>
    public void Changed(string message)
    {
        if (!_pendingChanges.Contains(message)) _pendingChanges.Add(message);
        _commitDelay?.Cancel();
        _commitDelay = new();
        _ = CommitAfterDelayAsync(_commitDelay.Token);
    }

    async Task CommitAfterDelayAsync(CancellationToken ct)
    {
        try { await Task.Delay(CommitDelay, ct); }
        catch (OperationCanceledException) { return; }
        await FlushCommitAsync();
    }

    async Task FlushCommitAsync()
    {
        if (TakePendingCommit() is not var (message, author)) return;
        try
        {
            await RunGitAsync(g => g.CommitAll(message, author)); // null while mid-merge: nothing is committed
        }
        catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException)
        {
            SyncStatus = $"Auto-commit failed: {ex.Message}";
        }
    }

    (string Message, Core.Git.GitAuthor Author)? TakePendingCommit()
    {
        _commitDelay?.Cancel();
        if (Git is null || _session is null || _pendingChanges.Count == 0) return null;
        var message = _pendingChanges.Count == 1
            ? _pendingChanges[0]
            : $"{_pendingChanges[0]} and {_pendingChanges.Count - 1} more\n\n{string.Join('\n', _pendingChanges.Select(m => "- " + m))}";
        _pendingChanges.Clear();
        return (message, _session.Author);
    }

    /// <summary>
    /// Window closing / workspace switch: writes the session now and commits pending changes, so the ~2s debounces lose nothing.
    /// The commit runs on a foreground thread: the UI never waits for git (a running sync or a big commit can take seconds),
    /// and the process stays alive until it is done. Completes when committed (or skipped).
    /// </summary>
    // NOTE: reopening the same workspace within that window can hit git's index.lock once; the next auto-commit retries.
    public Task FlushOnExit()
    {
        SaveSessionNow();
        if (TakePendingCommit() is not var (message, author) || Git is not { } git) return Task.CompletedTask;
        var done = new TaskCompletionSource();
        new Thread(() =>
        {
            // NOTE: gives up after 30s behind a stuck git operation (e.g. a hung sync); the files stay for the next commit.
            if (_gitLock.Wait(TimeSpan.FromSeconds(30)))
            {
                try { git.CommitAll(message, author); }
                catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException) { /* next commit picks it up */ }
                finally { _gitLock.Release(); }
            }
            done.SetResult();
        })
        { IsBackground = false, Name = "Exit commit" }.Start();
        return done.Task;
    }

    // ---- Sync ----

    bool CanSync() => HasRemote && !IsSyncing;

    [RelayCommand(CanExecute = nameof(CanSync))]
    Task Sync()
    {
        Perf.Command("sync");
        return SyncCoreAsync(quiet: false);
    }

    /// <summary>
    /// Commit, pull, push. Quiet (auto-sync) never pops dialogs: errors and conflicts only update <see cref="SyncStatus"/>.
    /// </summary>
    public async Task SyncCoreAsync(bool quiet)
    {
        if (Git is null || _session is null || IsSyncing || _resolving) return;
        if (!_session.IsSignedIn)
        {
            SyncStatus = "Sign in to sync";
            return;
        }
        IsSyncing = true;
        SyncResult? result = null;
        var pulled = false;
        try
        {
            await FlushCommitAsync();
            if (await IsUnpublishedBranchAsync())
            {
                SyncStatus = $"Local branch {CurrentBranch}: Publish branch to share it";
                return;
            }
            var credentials = await _session.GitCredentialsAsync();
            var author = _session.Author;
            try { result = await RunGitAsync(g => g.Sync(author, credentials)); }
            catch (GitAuthenticationException)
            {
                // The token was refused although it looked valid (revoked, server keys rotated): one forced refresh, one retry.
                var fresh = await _session.GitCredentialsAsync(forceRefresh: true);
                result = await RunGitAsync(g => g.Sync(author, fresh));
            }
            pulled = result.Pulled;
            IsReadOnly = false;
            SyncStatus = result.HasConflicts ? $"{result.Conflicts.Count} conflicting file(s): Sync to resolve" : $"Synced {DateTime.Now:t}";
        }
        catch (GitAuthenticationException)
        {
            _session.Expire();
            SyncStatus = "Session expired: sign in again";
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            SyncStatus = "Session expired: sign in again"; // the refresh itself was refused; the session already signed out
        }
        catch (GitPushRejectedException ex)
        {
            // A branch rule refused the push (main protected, another member's branch); the pull before it went through.
            pulled = true;
            SyncStatus = $"Pulled; push refused: {ex.Reason}";
        }
        catch (Exception ex) when (IsForbidden(ex))
        {
            // The merge already happened before the push was refused, so the pull went through.
            (IsReadOnly, pulled) = (true, true);
            SyncStatus = ReadOnlyStatus();
        }
        catch (Exception ex) when (ex is LibGit2SharpException or HttpRequestException or TaskCanceledException
                                       or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // git's transport errors say little ("failed to connect to 127.0.0.1: "): ask the server, which also sets the session status.
            var offline = ex is HttpRequestException { StatusCode: null } or TaskCanceledException
                          || (ex is LibGit2SharpException && !await _session.EnsureOnlineAsync());
            SyncStatus = offline && _session.Status.Length > 0 ? $"Sync failed: {_session.Status}" : $"Sync failed: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
        }

        if (result?.HasConflicts == true)
        {
            if (!quiet) await ResolveConflictsAsync(result.Conflicts);
        }
        else if (pulled) await ReloadFromDiskAsync();
    }

    static bool IsForbidden(Exception ex) => ex is LibGit2SharpException && ex.Message.Contains("403", StringComparison.Ordinal);

    /// <summary>The conflict window over a stopped merge. <paramref name="commitOnly"/>: a branch merge, committed without pushing. True once merged.</summary>
    async Task<bool> ResolveConflictsAsync(IReadOnlyList<string> conflicts, bool commitOnly = false)
    {
        var vm = new SyncConflictViewModel(this, _session!, conflicts) { CommitOnly = commitOnly };
        // Keeps auto-sync from completing the merge behind the dialog; the status bar keeps showing the conflicts meanwhile.
        _resolving = true;
        try { await Ui.ShowDialogAsync(vm); }
        finally { _resolving = false; }
        if (vm.Status.Length > 0) SyncStatus = vm.Status;
        if ((await RunGitAsync(g => g.Conflicts())).Count == 0) await ReloadFromDiskAsync();
        return vm.Merged;
    }

    // ---- Reload ----

    /// <summary>
    /// Re-reads the workspace (off the UI thread) after git changed files and reconciles it into the live model: items keep their
    /// identity, clean tabs refresh in place, dirty tabs get a conflict bar instead of being overwritten.
    /// <paramref name="force"/> replaces that item's tab even if it has unsaved edits (history restore). <paramref name="changed"/>:
    /// the workspace-relative files ('/') that are all that changed on disk since the live model was saved (a checkout's diff); the
    /// other items are taken as unchanged without comparing their content.
    /// </summary>
    static readonly Func<object, object> ShallowCopy = typeof(object).GetMethod("MemberwiseClone",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.CreateDelegate<Func<object, object>>();

    public async Task ReloadFromDiskAsync(Guid? force = null, IReadOnlyList<string>? changed = null)
    {
        HashSet<string>? changedFiles = changed is null ? null : new(changed.Select(p => Path.GetFullPath(Path.Combine(Workspace.Root, p))),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        Workspace fresh;
        HashSet<Guid>? unchanged;
        int seen;
        try
        {
            // A local edit during the read could be reverted by a stale copy: read again until none happened. The same goes for
            // the content comparison, which reads the live items on the pool (serializing 2,000 of them took 20-70 ms on this thread).
            do
            {
                seen = _mutations;
                var live = new Dictionary<Guid, TreeItem>(_items);
                (fresh, unchanged) = await Task.Run(() =>
                {
                    // Unchanged request files: a copy of the live request instead of a read and parse (the copy shares its
                    // sub-objects, which reconciling assigns back to the live item unchanged).
                    Dictionary<string, RequestItem>? byFile = changedFiles is null ? null
                        : live.Values.OfType<RequestItem>().ToDictionary(r => Path.GetFullPath(r.Path), changedFiles.Comparer);
                    var w = Store.Load(byFile is null ? null : file => !changedFiles!.Contains(file) && byFile.TryGetValue(Path.GetFullPath(file), out var r)
                        ? (RequestItem)ShallowCopy(r) : null);
                    try { return (w, (HashSet<Guid>?)UnchangedContent(live, w, changedFiles)); }
                    catch (InvalidOperationException) { return (w, null); } // a live list changed mid-read: that is a mutation, read again
                });
            } while (seen != _mutations || unchanged is null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            SyncStatus = $"Reload failed: {ex.Message}";
            return;
        }
        var t = Perf.Now;
        Reconcile(fresh, force, unchanged);
        Perf.Log("reload: reconcile (UI thread)", t);
    }

    // ---- History ----

    /// <summary>History of an item's file (request, folder, environment), or of the whole workspace when null.</summary>
    public async Task ShowHistoryAsync(object? item)
    {
        if (Git is null) return;
        var vm = new HistoryViewModel(this, RelativePathOf(item), item as TreeItem, item is EnvironmentModel e ? e.Name : null);
        _ = vm.LoadAsync();
        await Ui.ShowDialogAsync(vm);
    }
}
