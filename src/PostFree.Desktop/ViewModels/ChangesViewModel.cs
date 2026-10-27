using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Git;
using PostFree.Core.Storage;
using LibGit2SharpException = LibGit2Sharp.LibGit2SharpException;

namespace PostFree.Desktop.ViewModels;

/// <summary>Where a changes browser gets its data: the changed files, and the old / new text of one (null = not on that side).</summary>
public sealed record ChangeSource(Func<Task<IReadOnlyList<FileChange>>> Files, Func<FileChange, Task<(string? Old, string? New)>> Texts);

/// <summary>A row of the changed-files list: the item's name (from the workspace) and where it lives.</summary>
public sealed record ChangedFile(FileChange Change, string Name, string Location)
{
    public FileChangeKind Kind => Change.Kind;
    public string Icon => Kind switch
    {
        FileChangeKind.Added => "DocumentAdd",
        FileChangeKind.Deleted => "DocumentDismiss",
        FileChangeKind.Renamed => "DocumentArrowRight",
        _ => "DocumentEdit",
    };
    /// <summary>Theme brush key for the icon.</summary>
    public string Brush => Kind switch
    {
        FileChangeKind.Added => "SystemFillColorSuccessBrush",
        FileChangeKind.Deleted => "SystemFillColorCriticalBrush",
        FileChangeKind.Renamed => "AccentTextFillColorPrimaryBrush",
        _ => "SystemFillColorCautionBrush",
    };
    public string Tip => Change.OldPath is { } old ? $"{Kind}: {old} → {Change.Path}" : $"{Kind}: {Change.Path}";
}

/// <summary>
/// The changes browser: changed files plus the <see cref="DiffViewModel"/> of the selected one. Used by the workspace history (a
/// commit vs its parent), Uncommitted changes (working tree vs HEAD), Compare branches and the pull request "Files changed" tab
/// (<see cref="CompareBranches"/>). Git runs off the UI thread; each result is applied once.
/// </summary>
public sealed partial class ChangesViewModel : ObservableObject
{
    ChangeSource _source;
    readonly Func<string, string?> _nameOf;
    readonly string? _select;
    readonly Func<string, string, ChangeSource>? _branchSource;
    int _loads;

    /// <param name="nameOf">Display name of a workspace-relative path (the item's name), null to derive it from the file name.</param>
    /// <param name="select">Path to select once loaded (blame → a commit's changes).</param>
    public ChangesViewModel(string title, ChangeSource source, Func<string, string?>? nameOf = null, string? select = null)
    {
        Title = title;
        _source = source;
        _nameOf = nameOf ?? (_ => null);
        _select = select;
    }

    ChangesViewModel(string title, ChangeSource source, Func<string, string?> nameOf, Func<string, string, ChangeSource> branchSource,
        string sourceBranch, string targetBranch) : this(title, source, nameOf)
    {
        _branchSource = branchSource;
        SourceBranch = sourceBranch;
        TargetBranch = targetBranch;
    }

    public string Title { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitCommand))]
    public partial IReadOnlyList<ChangedFile> Files { get; private set; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DiscardCommand))]
    public partial ChangedFile? SelectedFile { get; set; }
    [ObservableProperty] public partial DiffViewModel? Diff { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial bool IsLoading { get; private set; }

    // ---- Compare branches (pickers shown when BranchChoices is set) ----

    [ObservableProperty] public partial IReadOnlyList<string>? BranchChoices { get; private set; }
    [ObservableProperty] public partial string? SourceBranch { get; set; }
    [ObservableProperty] public partial string? TargetBranch { get; set; }

    partial void OnSourceBranchChanged(string? value) => BranchesChanged();
    partial void OnTargetBranchChanged(string? value) => BranchesChanged();

    void BranchesChanged()
    {
        if (_branchSource is null || BranchChoices is null || SourceBranch is null || TargetBranch is null) return;
        _source = _branchSource(SourceBranch, TargetBranch);
        _ = LoadAsync();
    }

    /// <summary>Loads (or reloads: unchanged rows keep their instance and the selection stays, its diff re-read) the changed files.</summary>
    public async Task LoadAsync()
    {
        var load = ++_loads;
        IsLoading = true;
        Status = "Loading changes…";
        try
        {
            var t = Perf.Now;
            var changes = await _source.Files();
            var previous = Files.ToHashSet();
            var files = await Task.Run(() => changes.Select(c => Row(c) is var row && previous.TryGetValue(row, out var same) ? same : row).ToList());
            if (load != _loads) return;
            Files = files;
            Status = files.Count == 0 ? "No changes." : files.Count == 1 ? "1 changed file" : $"{files.Count:N0} changed files";
            var selected = files.FirstOrDefault(f => f.Equals(SelectedFile)) ?? files.FirstOrDefault(f => f.Change.Path == _select) ?? files.FirstOrDefault();
            if (selected is not null && ReferenceEquals(selected, SelectedFile)) _ = ShowDiffAsync(selected); // same file: its text may have changed
            else SelectedFile = selected;
            if (Workspace is { } ws && CommitMessage == _suggested) CommitMessage = _suggested = ws.SuggestedCommitMessage; // not edited: follow the changes
            _ = Perf.Rendered($"change list ({files.Count:N0} files) → rendered", t);
        }
        catch (Exception ex) when (IsGitError(ex))
        {
            if (load == _loads) (Files, Status) = ([], ex.Message);
        }
        finally
        {
            if (load == _loads) IsLoading = false;
        }
    }

    // ---- Commit area (Uncommitted changes only) ----

    string _suggested = "";

    /// <summary>The workspace whose working tree this lists (Uncommitted changes); null for history and compare views.</summary>
    public WorkspaceViewModel? Workspace { get; private init; }

    public bool CanCommit => Workspace is not null;

    /// <summary>Prefilled with what auto-commit would have said; follows the changes until edited.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitCommand))]
    public partial string CommitMessage { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitCommand), nameof(DiscardCommand))]
    public partial bool IsBusy { get; private set; }

    bool CanCommitNow() => Workspace is not null && !IsBusy && Files.Count > 0 && !string.IsNullOrWhiteSpace(CommitMessage);

    /// <summary>Commits the whole working tree with <see cref="CommitMessage"/> (Ctrl+Enter); the list reloads through the workspace.</summary>
    [RelayCommand(CanExecute = nameof(CanCommitNow))]
    async Task Commit()
    {
        IsBusy = true;
        try
        {
            if (await Workspace!.CommitAsync(CommitMessage.Trim())) CommitMessage = _suggested = Workspace.SuggestedCommitMessage;
        }
        finally { IsBusy = false; }
    }

    bool CanDiscard() => Workspace is not null && !IsBusy && SelectedFile is not null;

    /// <summary>Brings the selected file back to the last commit, after a confirmation (its changes were never committed).</summary>
    [RelayCommand(CanExecute = nameof(CanDiscard))]
    async Task Discard()
    {
        if (SelectedFile is not { } file || !await Ui.ConfirmAsync("Discard changes",
                $"Discard the changes to \"{file.Name}\" ({file.Change.Path})? They were never committed, so this can't be undone.", "Discard", danger: true))
            return;
        IsBusy = true;
        try { await Workspace!.DiscardAsync([file.Change]); }
        finally { IsBusy = false; }
    }

    /// <summary>Loads the branch list for the pickers (Compare branches from the palette).</summary>
    internal async Task LoadBranchesAsync(WorkspaceViewModel owner)
    {
        try { BranchChoices = [.. (await owner.RunGitAsync(g => g.Branches())).Select(b => b.Name)]; }
        catch (Exception ex) when (IsGitError(ex)) { Status = ex.Message; }
    }

    ChangedFile Row(FileChange change)
    {
        var name = _nameOf(change.Path) ?? (change.OldPath is { } old ? _nameOf(old) : null) ?? FallbackName(change.Path);
        var dir = Path.GetDirectoryName(change.Path)?.Replace('\\', '/') ?? "";
        if (Path.GetFileName(change.Path) == WorkspaceStore.FolderFile) dir = Path.GetDirectoryName(dir)?.Replace('\\', '/') ?? "";
        return new(change, name, dir);
    }

    /// <summary>"users/get-user.req.json" → "get-user"; a folder file → its folder's name.</summary>
    internal static string FallbackName(string path)
    {
        var file = Path.GetFileName(path);
        if (file == WorkspaceStore.FolderFile) return Path.GetFileName(Path.GetDirectoryName(path)) ?? file;
        if (file == WorkspaceStore.WorkspaceFile) return "Workspace settings";
        foreach (var ext in (string[])[WorkspaceStore.RequestExt, WorkspaceStore.EnvExt, WorkspaceStore.MonitorExt])
            if (file.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return file[..^ext.Length];
        return file;
    }

    partial void OnSelectedFileChanged(ChangedFile? value) => _ = ShowDiffAsync(value);

    async Task ShowDiffAsync(ChangedFile? value)
    {
        if (value is null) { Diff = null; return; }
        try
        {
            var t = Perf.Now;
            var (old, @new) = await _source.Texts(value.Change);
            if (SelectedFile != value) return;
            var diff = await Task.Run(() => DiffViewModel.Build(old, @new, value.Change.Path));
            if (SelectedFile != value) return;
            Diff = diff;
            _ = Perf.Rendered($"file diff ({diff.Rows.Count:N0} rows) → rendered", t);
        }
        catch (Exception ex) when (IsGitError(ex))
        {
            if (SelectedFile == value) Status = ex.Message;
        }
    }

    /// <summary>Git and file errors shown as status text (ArgumentException: an unknown revision, e.g. the first commit's parent).</summary>
    internal static bool IsGitError(Exception ex) =>
        ex is LibGit2SharpException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException;

    // ---- Sources ----

    /// <summary>
    /// Files changed from <paramref name="from"/> to <paramref name="to"/> (null = the working tree) with their texts at both ends.
    /// <paramref name="mergeBase"/>: what <paramref name="to"/> brings in since it left <paramref name="from"/> (a pull request).
    /// </summary>
    public static ChangeSource Revisions(WorkspaceViewModel owner, string from, string? to, bool mergeBase = false)
    {
        string? oldRevision = mergeBase ? null : from;
        return new(
            () => owner.RunGitAsync(g => g.Diff(from, to, mergeBase)),
            change => owner.RunGitAsync(g =>
            {
                oldRevision ??= g.MergeBase(from, to ?? "HEAD") ?? from; // what the merge base diff compared against
                var old = change.Kind == FileChangeKind.Added ? null : g.FileAt(oldRevision, change.OldPath ?? change.Path);
                var full = Path.Combine(g.Root, change.Path);
                var @new = change.Kind == FileChangeKind.Deleted ? null
                    : to is null ? (File.Exists(full) ? File.ReadAllText(full) : null)
                    : g.FileAt(to, change.Path);
                return (old, @new);
            }));
    }

    /// <summary>A commit against its first parent.</summary>
    public static ChangesViewModel ForCommit(WorkspaceViewModel owner, GitCommitInfo commit, string? select = null)
    {
        var source = Revisions(owner, commit.Sha + "^", commit.Sha);
        var files = source.Files;
        source = source with
        {
            Files = async () =>
            {
                try { return await files(); }
                catch (ArgumentException) { throw new InvalidOperationException("This is the first commit: there is no parent to compare with."); }
            },
        };
        return new($"{commit.Sha[..Math.Min(7, commit.Sha.Length)]} {FirstLine(commit.Message)}", source, owner.ItemNameLookup(), select);
    }

    /// <summary>Working tree vs HEAD, with the commit area.</summary>
    public static ChangesViewModel Uncommitted(WorkspaceViewModel owner) =>
        new("Uncommitted changes", Revisions(owner, "HEAD", null), owner.ItemNameLookup())
        {
            Workspace = owner,
            CommitMessage = owner.SuggestedCommitMessage,
            _suggested = owner.SuggestedCommitMessage,
        };

    /// <summary>
    /// What merging <paramref name="source"/> into <paramref name="target"/> brings in (merge-base diff): Compare branches and the pull
    /// request "Files changed" tab. <paramref name="pickBranches"/>: show branch pickers (call <see cref="LoadBranchesAsync"/>).
    /// </summary>
    public static ChangesViewModel CompareBranches(WorkspaceViewModel owner, string source, string target, bool pickBranches = false)
    {
        ChangeSource Source(string s, string t) => Revisions(owner, t, s, mergeBase: true);
        var title = $"{source} → {target}";
        return pickBranches
            ? new("Compare branches", Source(source, target), owner.ItemNameLookup(), Source, source, target)
            : new(title, Source(source, target), owner.ItemNameLookup());
    }

    internal static string FirstLine(string message) => message.AsSpan().TrimStart() is var m && m.IndexOf('\n') is var nl and >= 0 ? m[..nl].ToString() : m.ToString();
}
