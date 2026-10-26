using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibGit2SharpException = LibGit2Sharp.LibGit2SharpException;
using PostFree.Core.Git;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.Views;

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
        try { return await Task.Run(() => operation(git)); }
        finally { _gitLock.Release(); }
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

    // NOTE: changes made in the last ~2s before the app closes are committed by the next commit or sync, not on exit.
    async Task FlushCommitAsync()
    {
        _commitDelay?.Cancel();
        if (Git is null || _session is null || _pendingChanges.Count == 0) return;
        var message = _pendingChanges.Count == 1
            ? _pendingChanges[0]
            : $"{_pendingChanges[0]} and {_pendingChanges.Count - 1} more\n\n{string.Join('\n', _pendingChanges.Select(m => "- " + m))}";
        _pendingChanges.Clear();
        var author = _session.Author;
        try
        {
            await RunGitAsync(g => g.CommitAll(message, author)); // null while mid-merge: nothing is committed
        }
        catch (Exception ex) when (ex is LibGit2SharpException or IOException or UnauthorizedAccessException)
        {
            SyncStatus = $"Auto-commit failed: {ex.Message}";
        }
    }

    // ---- Sync ----

    bool CanSync() => HasRemote && !IsSyncing;

    [RelayCommand(CanExecute = nameof(CanSync))]
    Task Sync() => SyncCoreAsync(quiet: false);

    /// <summary>
    /// Commit, pull, push. Quiet (auto-sync) never pops dialogs: errors and conflicts only update <see cref="SyncStatus"/>.
    /// </summary>
    public async Task SyncCoreAsync(bool quiet)
    {
        if (Git is null || _session is null || IsSyncing) return;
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
            var credentials = await _session.GitCredentialsAsync();
            var author = _session.Author;
            result = await RunGitAsync(g => g.Sync(author, credentials));
            pulled = result.Pulled;
            IsReadOnly = false;
            SyncStatus = result.HasConflicts ? $"{result.Conflicts.Count} conflicting file(s): Sync to resolve" : $"Synced {DateTime.Now:t}";
        }
        catch (Exception ex) when (IsForbidden(ex))
        {
            // The merge already happened before the push was refused, so the pull went through.
            (IsReadOnly, pulled) = (true, true);
            SyncStatus = "Read-only (viewer): pulled; local edits stay local";
        }
        catch (Exception ex) when (ex is LibGit2SharpException or HttpRequestException or TaskCanceledException
                                       or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            SyncStatus = $"Sync failed: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
        }

        if (result?.HasConflicts == true)
        {
            if (!quiet) await ResolveConflictsAsync(result.Conflicts);
        }
        else if (pulled) ReloadFromDisk();
    }

    static bool IsForbidden(Exception ex) => ex is LibGit2SharpException && ex.Message.Contains("403", StringComparison.Ordinal);

    async Task ResolveConflictsAsync(IReadOnlyList<string> conflicts)
    {
        var vm = new SyncConflictViewModel(this, _session!, conflicts);
        var window = new SyncConflictWindow { DataContext = vm, Owner = Application.Current.MainWindow };
        vm.CloseRequested += window.Close;
        IsSyncing = true; // keeps auto-sync from completing the merge behind the dialog
        try { window.ShowDialog(); }
        finally { IsSyncing = false; }
        if (vm.Status.Length > 0) SyncStatus = vm.Status;
        if ((await RunGitAsync(g => g.Conflicts())).Count == 0) ReloadFromDisk();
    }

    // ---- Reload ----

    /// <summary>
    /// Re-reads the workspace after git changed files: rebuilds the tree and re-binds clean tabs by item Id
    /// (closing those whose item is gone). <paramref name="force"/> re-binds that item's tab even if it has unsaved edits.
    /// </summary>
    // NOTE: tabs with unsaved edits stay bound to their pre-pull item; saving them overwrites the pulled version (last writer wins).
    public void ReloadFromDisk(Guid? force = null, Workspace? loaded = null)
    {
        Workspace fresh;
        try { fresh = loaded ?? Store.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            SyncStatus = $"Reload failed: {ex.Message}";
            return;
        }
        Workspace.Info = fresh.Info;
        Workspace.Collections.Clear();
        Workspace.Collections.AddRange(fresh.Collections);
        Workspace.Environments.Clear();
        Workspace.Environments.AddRange(fresh.Environments);
        Workspace.Monitors.Clear();
        Workspace.Monitors.AddRange(fresh.Monitors);
        OnPropertyChanged(nameof(Name));

        var byId = Workspace.AllItems().DistinctBy(i => i.Id).ToDictionary(i => i.Id);
        var selected = SelectedTab;
        for (var i = Tabs.Count - 1; i >= 0; i--)
        {
            var tab = Tabs[i];
            var id = (tab.Item as TreeItem)?.Id;
            if (tab.IsDirty && id != force) continue;
            TabViewModel? replacement = tab switch
            {
                RequestTabViewModel r => byId.GetValueOrDefault(id!.Value) is RequestItem item
                    ? new RequestTabViewModel(this, item) { Response = r.Response } : null,
                FolderTabViewModel => byId.GetValueOrDefault(id!.Value) is Folder folder ? new FolderTabViewModel(this, folder) : null,
                EnvironmentsTabViewModel => new EnvironmentsTabViewModel(this),
                _ => tab,
            };
            if (replacement is null) Tabs.RemoveAt(i);
            else if (replacement != tab) Tabs[i] = replacement;
            if (tab == selected) selected = replacement;
        }
        SelectedTab = selected is not null && Tabs.Contains(selected) ? selected : Tabs.FirstOrDefault();
        RebuildTree();
        RefreshEnvironments();
    }

    // ---- History ----

    public void ShowHistory(TreeItem? item)
    {
        if (Git is null) return;
        string? path = item switch
        {
            Folder f => Path.GetRelativePath(Workspace.Root, Path.Combine(f.Path, WorkspaceStore.FolderFile)),
            RequestItem r => Path.GetRelativePath(Workspace.Root, r.Path),
            _ => null,
        };
        var vm = new HistoryViewModel(this, path, item);
        _ = vm.LoadAsync();
        new HistoryWindow { DataContext = vm, Owner = Application.Current.MainWindow }.ShowDialog();
    }
}
