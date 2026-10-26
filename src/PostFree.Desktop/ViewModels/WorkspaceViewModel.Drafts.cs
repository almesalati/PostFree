using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Unsaved changes across the workspace: a live list of dirty tabs, Save all (one auto-commit), Discard, and the close prompt.
/// </summary>
public sealed partial class WorkspaceViewModel
{
    /// <summary>A UI-thread slice of Save all / Discard all yields to input and rendering after this long.</summary>
    const int SliceMs = 16;

    readonly ObservableCollection<TabViewModel> _dirty = [];
    readonly HashSet<TabViewModel> _tracked = [];
    readonly Dictionary<TabViewModel, DateTime> _dirtySince = [];

    /// <summary>Open tabs with unsaved edits, in the order they became dirty. Kept in sync from IsDirty notifications.</summary>
    public ReadOnlyObservableCollection<TabViewModel> DirtyTabs => field ??= StartDraftTracking();

    public int DirtyCount => DirtyTabs.Count;

    /// <summary>When the tab became dirty in this session; null for drafts restored from the session file.</summary>
    // NOTE: the time the tab first became dirty, not its latest keystroke; per-edit times would need a hook in every editor field.
    public DateTime? DirtySince(TabViewModel tab) => _dirtySince.TryGetValue(tab, out var at) ? at : null;

    ReadOnlyObservableCollection<TabViewModel> StartDraftTracking()
    {
        Tabs.CollectionChanged += OnTabsChangedForDrafts;
        _dirty.CollectionChanged += (_, _) => OnPropertyChanged(nameof(DirtyCount));
        foreach (var tab in Tabs) Track(tab);
        return new(_dirty);
    }

    void OnTabsChangedForDrafts(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var tab in _tracked.Where(t => !Tabs.Contains(t)).ToList()) Untrack(tab);
            foreach (var tab in Tabs) Track(tab);
            return;
        }
        foreach (TabViewModel tab in e.OldItems ?? Array.Empty<TabViewModel>()) Untrack(tab);
        foreach (TabViewModel tab in e.NewItems ?? Array.Empty<TabViewModel>()) Track(tab);
    }

    void Track(TabViewModel tab)
    {
        if (!_tracked.Add(tab)) return;
        tab.PropertyChanged += OnTabDirtyChanged;
        if (tab.IsDirty) _dirty.Add(tab); // restored draft: edit time unknown
    }

    void Untrack(TabViewModel tab)
    {
        if (!_tracked.Remove(tab)) return;
        tab.PropertyChanged -= OnTabDirtyChanged;
        _dirty.Remove(tab);
        _dirtySince.Remove(tab);
    }

    void OnTabDirtyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TabViewModel.IsDirty) || sender is not TabViewModel tab) return;
        if (tab.IsDirty)
        {
            if (_dirty.Contains(tab)) return;
            _dirtySince[tab] = DateTime.Now;
            _dirty.Add(tab);
        }
        else
        {
            _dirty.Remove(tab);
            _dirtySince.Remove(tab);
        }
    }

    // ---- Save ----

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveAllCommand), nameof(DiscardAllCommand))]
    public partial bool IsSavingAll { get; private set; }

    bool CanSaveAll() => !IsSavingAll;

    /// <summary>Ctrl+Alt+S.</summary>
    [RelayCommand(CanExecute = nameof(CanSaveAll))]
    Task SaveAll() => SaveAllAsync();

    /// <summary>
    /// Saves every dirty tab (or just <paramref name="only"/>) and queues a single auto-commit "Save N items". Returns how many were saved.
    /// Request and folder files are written on the thread pool first (through <see cref="WorkspaceStore"/>); each tab's own
    /// <see cref="TabViewModel.Save"/> then runs on the UI thread in short slices, so the model, the tree, other tabs and the
    /// realtime broadcast all go through the usual funnel while the store skips the bytes already on disk.
    /// </summary>
    public async Task<int> SaveAllAsync(IEnumerable<TabViewModel>? only = null)
    {
        var tabs = (only ?? DirtyTabs).Where(t => t.IsDirty).ToList();
        if (tabs.Count == 0 || IsSavingAll) return 0;
        IsSavingAll = true;
        var t = Perf.Now;
        var pendingBefore = _pendingChanges.ToHashSet();
        var saved = 0;
        List<string> errors = [];
        try
        {
            var writes = tabs.Select(PrepareWrite).OfType<Action>().ToList();
            _mutations++; // a reload racing the pool writes re-reads instead of applying a half-written state
            await Task.Run(() =>
            {
                foreach (var write in writes)
                {
                    try { write(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the UI-thread save below retries and reports it */ }
                }
            });

            var slice = Stopwatch.StartNew();
            foreach (var tab in tabs)
            {
                if (slice.ElapsedMilliseconds > SliceMs)
                {
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    slice.Restart();
                }
                if (!tab.IsDirty || !Tabs.Contains(tab)) continue; // saved or closed meanwhile
                try
                {
                    tab.Save();
                    saved++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    errors.Add($"{tab.Title}: {ex.Message}");
                }
            }
        }
        finally
        {
            // Each Save queued its own "Update X"; fold this batch into one commit message.
            _pendingChanges.RemoveAll(m => !pendingBefore.Contains(m));
            if (saved > 0) Changed($"Save {saved} item{(saved == 1 ? "" : "s")}");
            IsSavingAll = false;
            Perf.Log($"save all ({saved})", t);
        }
        if (errors.Count > 0) await Dialogs.ErrorAsync($"Some items could not be saved:\n{string.Join('\n', errors)}");
        return saved;
    }

    /// <summary>
    /// Snapshot of what <see cref="TabViewModel.Save"/> will write, taken on the UI thread, written later on the pool.
    /// Null when the tab's save can't be done ahead (environments, items deleted remotely).
    /// </summary>
    // NOTE: a Ctrl+S or delete of the same item while the pool writes (~1 ms per file) can race it (a moved item is skipped by the
    // path check); closing that gap needs a per-path lock in the store.
    Action? PrepareWrite(TabViewModel tab)
    {
        if (tab.Remote == RemoteState.Deleted) return null; // saved as a new item on the UI thread
        switch (tab)
        {
            case RequestTabViewModel r:
                var (request, live) = (r.BuildRequest(), r.ItemModel);
                return () => { if (request.Path == live.Path) Store.Save(request); };
            case FolderTabViewModel f when f.DraftJson() is { } json:
                var (path, folderItem) = (f.ItemModel.Path, f.ItemModel);
                return () =>
                {
                    if (path != folderItem.Path) return;
                    var folder = JsonSerializer.Deserialize<Folder>(json, WorkspaceStore.Json)!;
                    folder.Path = path;
                    Store.Save(folder);
                };
            default:
                return null;
        }
    }

    // ---- Discard ----

    /// <summary>Reverts one tab to its saved state. A tab whose item was deleted remotely has nothing to revert to and closes.</summary>
    [RelayCommand]
    public void Discard(TabViewModel? tab)
    {
        if (tab is null || !tab.IsDirty) return;
        switch (tab)
        {
            case { Remote: RemoteState.Deleted }:
                Tabs.Remove(tab);
                break;
            case EnvironmentsTabViewModel env:
                env.IsDirty = false;
                env.ReloadIfClean();
                break;
            default:
                tab.Reload();
                break;
        }
    }

    /// <summary>Reverts every dirty tab, no confirmation (the command asks first).</summary>
    public void DiscardAll()
    {
        foreach (var tab in DirtyTabs.ToList()) Discard(tab);
    }

    /// <summary>DiscardAllCommand: <see cref="DiscardAll"/> after a confirmation.</summary>
    [RelayCommand(CanExecute = nameof(CanSaveAll))]
    async Task DiscardAllAsync()
    {
        var n = DirtyCount;
        if (n == 0) return;
        if (await Dialogs.ConfirmAsync("Discard all changes",
                $"Discard unsaved changes in {n} tab{(n == 1 ? "" : "s")}? This cannot be undone.", "Discard all"))
            DiscardAll();
    }

    // ---- Close prompt ----

    /// <summary>
    /// Before closing the window or switching workspace. True: go ahead (nothing dirty, the user saved, or chose Don't save, in which
    /// case request and folder edits stay as session drafts). False: the user cancelled or a save failed.
    /// </summary>
    public async Task<bool> ConfirmCloseAsync()
    {
        if (DirtyCount == 0) return true;
        var vm = new UnsavedChangesViewModel(this, checkable: true);
        switch (UnsavedChangesDialog.Ask(vm))
        {
            case CloseChoice.DontSave:
                return true;
            case CloseChoice.Save:
                var selected = vm.Rows.Where(r => r.IsChecked).Select(r => r.Tab).ToList();
                await SaveAllAsync(selected);
                return selected.All(t => !t.IsDirty);
            default:
                return false;
        }
    }

    // ---- Unsaved changes panel ----

    /// <summary>Raised by Ctrl+Alt+U. With no handler (shell not docking the panel), the panel opens in its own window.</summary>
    public event Action<WorkspaceViewModel>? UnsavedChangesRequested;

    [RelayCommand]
    void ShowUnsavedChanges()
    {
        if (UnsavedChangesRequested is { } handler) handler(this);
        else UnsavedChangesView.ShowWindow(this);
    }

    /// <summary>
    /// Adds the drafts shortcuts (<see cref="AppShortcuts.Drafts"/>) to <paramref name="window"/>; they act on whatever
    /// <paramref name="current"/> returns, so they follow workspace switches. Shell: <c>WorkspaceViewModel.AttachDraftShortcuts(this, () => vm.Workspace);</c>
    /// </summary>
    public static void AttachDraftShortcuts(Window window, Func<WorkspaceViewModel?> current)
    {
        window.InputBindings.Add(new KeyBinding(new RelayCommand(() => current()?.SaveAllCommand.Execute(null)), Key.S, ModifierKeys.Control | ModifierKeys.Alt));
        window.InputBindings.Add(new KeyBinding(new RelayCommand(() => current()?.ShowUnsavedChangesCommand.Execute(null)), Key.U, ModifierKeys.Control | ModifierKeys.Alt));
    }
}
