using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Git;

namespace PostFree.Desktop.ViewModels;

/// <summary>A changed file in the Source Control pane: check it to include it in the next commit.</summary>
public sealed partial class SourceFileRow(ChangedFile file) : ObservableObject
{
    public ChangedFile File { get; private set; } = file;
    public string Path => File.Change.Path;
    public string Name => File.Name;
    public string Location => File.Location;
    public string Letter => File.Kind.ToString()[..1];
    public string Brush => File.Brush;
    public string Tip => File.Tip;

    /// <summary>"+3 −1"; empty when the counts weren't computed (very large change sets).</summary>
    public string Lines => File.Change is { Added: >= 0 } c ? $"+{c.Added} −{c.Deleted}" : "";

    [ObservableProperty] public partial bool IsChecked { get; set; } = true;

    internal void Update(ChangedFile file)
    {
        if (file.Equals(File)) return;
        File = file;
        OnPropertyChanged(string.Empty);
    }
}

/// <summary>
/// The Source Control pane (DataContext: <see cref="WorkspaceViewModel.SourceControl"/>): the branch against the server with Sync and
/// Fetch, an operation waiting for its conflicts, the uncommitted files with check boxes and line counts, the commit box (amend, undo
/// last commit), stashes, tags and the latest commits. Follows <see cref="WorkspaceViewModel.GitState"/>; stashes, tags and commits are
/// re-read only when the tip, the stash count or a tag changes.
/// </summary>
public sealed partial class SourceControlViewModel : ObservableObject
{
    const int RecentCount = 8;

    readonly WorkspaceViewModel _owner;
    string _suggested = "";
    (string? Tip, int Stashes)? _listed;

    public SourceControlViewModel(WorkspaceViewModel owner)
    {
        _owner = owner;
        owner.PropertyChanged += OnOwnerChanged;
        CommitMessage = _suggested = owner.SuggestedCommitMessage;
        if (owner.GitState is { } state) Apply(state);
    }

    public WorkspaceViewModel Workspace => _owner;

    public ObservableCollection<SourceFileRow> Files { get; } = [];
    public ObservableCollection<GitStash> Stashes { get; } = [];
    public ObservableCollection<GitTag> Tags { get; } = [];
    public ObservableCollection<GitCommitInfo> Recent { get; } = [];

    [ObservableProperty] public partial string Branch { get; private set; } = "";
    [ObservableProperty] public partial string SyncSummary { get; private set; } = "";
    [ObservableProperty] public partial string? Operation { get; private set; }
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitCommand), nameof(UndoCommand))]
    public partial bool IsBusy { get; private set; }

    public string FilesHeader => Files.Count switch { 0 => "Changes", 1 => "Changes (1)", var n => $"Changes ({n:N0})" };
    public bool HasFiles => Files.Count > 0;
    public string OperationText => Operation is null ? "" : $"{Operation switch { "CherryPick" => "Cherry-pick", var o => o }} in progress: resolve the conflicts or abort.";

    /// <summary>Header check box: all, none, or some (null) of the files.</summary>
    public bool? AllChecked
    {
        get => Files.Count == 0 ? false : Files.All(f => f.IsChecked) ? true : Files.Any(f => f.IsChecked) ? null : false;
        set
        {
            foreach (var f in Files) f.IsChecked = value != false;
            OnPropertyChanged();
        }
    }

    /// <summary>Prefilled with what auto-commit would have said; follows the changes until edited.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitCommand))]
    public partial string CommitMessage { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitCommand))]
    public partial bool Amend { get; set; }

    partial void OnAmendChanged(bool value)
    {
        // Amend starts from the last commit's message, as git does.
        if (value && Recent.Count > 0 && (CommitMessage.Length == 0 || CommitMessage == _suggested)) CommitMessage = Recent[0].Message;
        else if (!value && Recent.Count > 0 && CommitMessage == Recent[0].Message) CommitMessage = _suggested;
    }

    void OnOwnerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.GitState) && _owner.GitState is { } state) Apply(state);
        else if (e.PropertyName is nameof(WorkspaceViewModel.AutoCommit)) CommitCommand.NotifyCanExecuteChanged();
    }

    void Apply(GitWorkingState state)
    {
        Branch = state.Branch;
        SyncSummary = state.Upstream is null ? _owner.HasRemote ? "Not published" : "Local only"
            : (state.Ahead, state.Behind) switch
            {
                (0, 0) => "Up to date",
                (var a, 0) => $"{a} to push",
                (0, var b) => $"{b} to pull",
                var (a, b) => $"{a} to push, {b} to pull",
            };
        Operation = state.Operation;
        OnPropertyChanged(nameof(OperationText));

        // Rows keep their instance (and check state) by path; new files come in checked.
        var names = _owner.ItemNameLookup();
        var byPath = Files.ToDictionary(f => f.Path);
        var rows = new List<SourceFileRow>(state.Uncommitted.Count);
        foreach (var change in state.Uncommitted)
        {
            var file = new ChangedFile(change, names(change.Path) ?? ChangesViewModel.FallbackName(change.Path), WorkspaceViewModel.LocationOf(change.Path));
            if (byPath.TryGetValue(change.Path, out var row)) row.Update(file);
            else
            {
                row = new SourceFileRow(file);
                row.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(SourceFileRow.IsChecked)) Checked();
                };
            }
            rows.Add(row);
        }
        if (!rows.SequenceEqual(Files))
        {
            Files.Clear();
            foreach (var row in rows) Files.Add(row);
        }
        Checked();
        OnPropertyChanged(nameof(FilesHeader));
        OnPropertyChanged(nameof(HasFiles));
        if (CommitMessage == _suggested) CommitMessage = _suggested = _owner.SuggestedCommitMessage;

        if (_listed != (state.Tip, state.Stashes))
        {
            _listed = (state.Tip, state.Stashes);
            _ = LoadListsAsync();
        }
    }

    void Checked()
    {
        OnPropertyChanged(nameof(AllChecked));
        CommitCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Stashes, tags and the latest commits, read on the pool in one git step.</summary>
    async Task LoadListsAsync()
    {
        try
        {
            var (stashes, tags, recent) = await _owner.RunGitAsync(g => (g.Stashes(), g.Tags(), g.History(null, RecentCount)));
            Replace(Stashes, stashes);
            Replace(Tags, tags);
            Replace(Recent, recent);
            UndoCommand.NotifyCanExecuteChanged();
        }
        catch (Exception ex) when (ChangesViewModel.IsGitError(ex)) { /* the lists stay; the next state change retries */ }

        static void Replace<T>(ObservableCollection<T> target, IReadOnlyList<T> items)
        {
            if (target.SequenceEqual(items)) return;
            target.Clear();
            foreach (var item in items) target.Add(item);
        }
    }

    async Task RunAsync(Func<Task> step)
    {
        IsBusy = true;
        try { await step(); }
        finally { IsBusy = false; }
    }

    // ---- Commit ----

    bool CanCommit() => !IsBusy && !string.IsNullOrWhiteSpace(CommitMessage) && (Amend || Files.Any(f => f.IsChecked));

    /// <summary>Commits the checked files (Ctrl+Enter); with Amend, replaces the last commit.</summary>
    [RelayCommand(CanExecute = nameof(CanCommit))]
    Task Commit() => RunAsync(async () =>
    {
        if (!await _owner.CommitFilesAsync([.. Files.Where(f => f.IsChecked).SelectMany(f => (string?[])[f.Path, f.File.Change.OldPath]).OfType<string>()],
                CommitMessage.Trim(), Amend))
            return;
        Amend = false;
        CommitMessage = _suggested = _owner.SuggestedCommitMessage;
    });

    bool CanUndo() => !IsBusy && !_owner.AutoCommit && Recent.Count > 1;

    /// <summary>Takes the last commit back; its message goes into the commit box. Auto-commit off only.</summary>
    [RelayCommand(CanExecute = nameof(CanUndo))]
    Task Undo() => RunAsync(async () =>
    {
        if (await _owner.UndoLastCommitAsync() is { } undone) CommitMessage = undone.Message;
    });

    [RelayCommand] void OpenFile(SourceFileRow? row) => _owner.ShowUncommittedChanges(row?.Path);

    [RelayCommand]
    async Task Discard(SourceFileRow? row)
    {
        List<SourceFileRow> rows = row is null ? [.. Files.Where(f => f.IsChecked)] : [row];
        if (rows.Count == 0) return;
        var what = rows.Count == 1 ? $"the changes to \"{rows[0].Name}\" ({rows[0].Path})" : $"the changes to {rows.Count} files";
        if (!await Ui.ConfirmAsync("Discard changes", $"Discard {what}? They were never committed, so this can't be undone.", "Discard", danger: true)) return;
        await RunAsync(() => _owner.DiscardAsync([.. rows.Select(r => r.File.Change)]));
    }

    [RelayCommand]
    Task Fetch() => RunAsync(async () =>
    {
        try { await _owner.FetchAsync(); }
        catch (Exception ex) when (ChangesViewModel.IsGitError(ex) || ex is System.Net.Http.HttpRequestException or TaskCanceledException)
        {
            await Ui.AlertAsync("Fetch", ex.Message);
        }
    });

    [RelayCommand] void ShowGraph() => _owner.ShowGraph();
    [RelayCommand] void ShowCommit(GitCommitInfo? commit) { if (commit is not null) _owner.ShowCommitChanges(commit); }
    [RelayCommand] Task Resolve() => _owner.ResolvePendingOperationAsync();
    [RelayCommand] Task Abort() => _owner.AbortPendingOperationAsync();

    // ---- Stashes ----

    [RelayCommand]
    async Task Stash()
    {
        if (await Ui.InputAsync("Stash changes", "Puts every uncommitted change aside (new files too) and cleans the working tree.",
                "Message (optional)", "", "Stash") is not { } message)
            return;
        await RunAsync(() => _owner.StashAsync(message));
    }

    [RelayCommand] Task ApplyStash(GitStash? stash) => stash is null ? Task.CompletedTask : RunAsync(() => _owner.ApplyStashAsync(stash.Index, drop: false));
    [RelayCommand] Task PopStash(GitStash? stash) => stash is null ? Task.CompletedTask : RunAsync(() => _owner.ApplyStashAsync(stash.Index, drop: true));
    [RelayCommand] void ShowStash(GitStash? stash) { if (stash is not null) _owner.ShowStashChanges(stash); }

    [RelayCommand]
    async Task DropStash(GitStash? stash)
    {
        if (stash is null || !await Ui.ConfirmAsync("Drop stash", $"Delete \"{stash.Message}\"? Its changes are lost.", "Drop", danger: true)) return;
        await RunAsync(() => _owner.DropStashAsync(stash.Index));
    }

    // ---- Tags ----

    [RelayCommand] Task NewTag() => NewTagAsync(_owner, null, async () => await LoadListsAsync());

    /// <summary>Asks for a name (and an optional message: an annotated tag) and tags <paramref name="sha"/> (null: the last commit).</summary>
    internal static async Task NewTagAsync(WorkspaceViewModel owner, string? sha, Func<Task> done)
    {
        if (await Ui.InputAsync("New tag", sha is null ? "Tags the last commit." : $"Tags commit {sha[..7]}.", "v1.0.0", "", "Create") is not { Length: > 0 } name) return;
        name = name.Trim();
        if (name.Any(char.IsWhiteSpace))
        {
            await Ui.AlertAsync("New tag", "A tag name can't contain spaces.");
            return;
        }
        var message = await Ui.InputAsync("New tag", "A message makes it an annotated tag (who tagged it, when and why). Leave it empty for a plain tag.",
            "Message (optional)", "", "Create");
        if (message is null) return;
        if (await owner.CreateTagAsync(name, sha, message)) await done();
    }

    [RelayCommand]
    Task PushTag(GitTag? tag) => tag is null ? Task.CompletedTask : RunAsync(() => _owner.PushTagAsync(tag.Name));

    [RelayCommand]
    async Task DeleteTag(GitTag? tag)
    {
        if (tag is null) return;
        bool? choice = _owner.HasRemote
            ? await Ui.ChooseAsync("Delete tag", $"Delete tag \"{tag.Name}\" here only, or here and on the server?", "Here and on the server", "Here only")
            : await Ui.ConfirmAsync("Delete tag", $"Delete tag \"{tag.Name}\"?", "Delete", danger: true) ? false : null;
        if (choice is null) return;
        await RunAsync(async () =>
        {
            if (await _owner.DeleteTagAsync(tag.Name, onServer: choice == true)) await LoadListsAsync();
        });
    }
}
