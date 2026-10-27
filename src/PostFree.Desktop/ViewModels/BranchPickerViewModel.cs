using System.Collections.ObjectModel;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Git;
using LibGit2SharpException = LibGit2Sharp.LibGit2SharpException;

namespace PostFree.Desktop.ViewModels;

public enum BranchEdit { None, New, Rename }

/// <summary>
/// The status bar's branch picker: search, local and remote branches with owner and ahead/behind, Switch, New, Rename, Delete,
/// Publish and Merge into current. Rename/Delete only for your own branches (a disabled button says why). Actions that open a
/// dialog or reload the workspace close the picker first (<see cref="CloseRequested"/>).
/// </summary>
public sealed partial class BranchPickerViewModel(IPullRequestSource source) : ObservableObject
{
    List<BranchRowViewModel> _all = [];
    BranchRowViewModel? _renaming;

    public IPullRequestSource Source => source;
    public ObservableCollection<BranchRowViewModel> Rows { get; } = [];
    public ObservableCollection<string> FromOptions { get; } = [];

    public string CurrentBranch => source.CurrentBranch;
    public bool IsServer => source.IsServer;

    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial BranchRowViewModel? Selected { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; private set; } = "";

    public bool HasError => Error.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditing), nameof(IsCreating), nameof(EditTitle), nameof(EditAction))]
    [NotifyCanExecuteChangedFor(nameof(CommitEditCommand))]
    public partial BranchEdit Edit { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitEditCommand))]
    public partial string EditName { get; set; } = "";

    [ObservableProperty] public partial string? EditFrom { get; set; }

    public bool IsEditing => Edit != BranchEdit.None;
    public bool IsCreating => Edit == BranchEdit.New;
    public string EditTitle => Edit == BranchEdit.Rename ? $"Rename {_renaming?.Name}" : "New branch";
    public string EditAction => Edit == BranchEdit.Rename ? "Rename" : "Create and switch";

    public event Action? CloseRequested;

    partial void OnSearchChanged(string value) => Filter();

    /// <summary>Git's list first (fast, local), then again once the server's owners and a fetch are in.</summary>
    public async Task LoadAsync()
    {
        Error = "";
        OnPropertyChanged(nameof(CurrentBranch));
        await RunAsync(async () => Apply(await source.BranchesAsync()));
        if (!source.IsServer) return;
        await RunAsync(async () =>
        {
            await source.RefreshAsync();
            Apply(await source.BranchesAsync());
        });
    }

    void Apply(IReadOnlyList<BranchInfo> branches)
    {
        _all = [.. branches.Select(b => new BranchRowViewModel(b, source))];
        FromOptions.Clear();
        foreach (var b in _all) FromOptions.Add(b.Name);
        Filter();
    }

    void Filter()
    {
        var keep = Selected?.Name;
        Rows.Clear();
        foreach (var r in _all.Where(r => r.Name.Contains(Search.Trim(), StringComparison.OrdinalIgnoreCase))) Rows.Add(r);
        Selected = Rows.FirstOrDefault(r => r.Name == keep) ?? Rows.FirstOrDefault();
    }

    [RelayCommand]
    async Task Switch(BranchRowViewModel? row)
    {
        if ((row ?? Selected) is not { IsCurrent: false } target) return;
        CloseRequested?.Invoke();
        await source.SwitchAsync(target.Name);
    }

    /// <summary>New branch, named after the search text when nothing matches it, from the current branch.</summary>
    [RelayCommand]
    void BeginNew()
    {
        _renaming = null;
        EditName = _all.Any(r => r.Name.Equals(Search.Trim(), StringComparison.OrdinalIgnoreCase)) ? "" : Search.Trim();
        EditFrom = CurrentBranch;
        Edit = BranchEdit.New;
    }

    [RelayCommand]
    void BeginRename(BranchRowViewModel? row)
    {
        if (row is not { CanRename: true }) return;
        _renaming = row;
        EditName = row.Name;
        Edit = BranchEdit.Rename;
    }

    [RelayCommand] void CancelEdit() => Edit = BranchEdit.None;

    bool CanCommitEdit() =>
        Edit != BranchEdit.None && EditName.Trim() is { Length: > 0 } name && !name.Any(char.IsWhiteSpace)
        && !_all.Any(r => r.Name == name && r != _renaming);

    [RelayCommand(CanExecute = nameof(CanCommitEdit))]
    async Task CommitEdit()
    {
        var name = EditName.Trim();
        if (Edit == BranchEdit.Rename)
        {
            var row = _renaming!;
            Edit = BranchEdit.None;
            if (name != row.Name && await source.RenameBranchAsync(row.Info, name)) await LoadAsync();
            return;
        }
        var from = EditFrom == CurrentBranch ? null : EditFrom;
        Edit = BranchEdit.None;
        CloseRequested?.Invoke();
        await source.CreateBranchAsync(name, from);
    }

    [RelayCommand]
    async Task Delete(BranchRowViewModel? row)
    {
        if (row is not { CanDelete: true }) return;
        CloseRequested?.Invoke();
        var where = row.IsPublished && source.IsServer ? " here and on the server" : "";
        if (await Ui.ConfirmAsync("Delete branch", $"Delete branch \"{row.Name}\"{where}? Commits only on it are lost.", "Delete", danger: true))
            await source.DeleteBranchAsync(row.Info);
    }

    [RelayCommand]
    async Task Publish(BranchRowViewModel? row)
    {
        if (row is not { CanPublish: true }) return;
        IsBusy = true;
        try
        {
            if (await source.PublishBranchAsync(row.Name)) await LoadAsync();
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    async Task Merge(BranchRowViewModel? row)
    {
        if (row is not { CanMerge: true }) return;
        CloseRequested?.Invoke();
        if (await Ui.ConfirmAsync("Merge branch", $"Merge \"{row.Name}\" into \"{CurrentBranch}\"? Conflicts open the conflict window.", "Merge"))
            await source.MergeIntoCurrentAsync(row.Name);
    }

    async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        try { await action(); }
        catch (Exception ex) when (ex is LibGit2SharpException or HttpRequestException or TaskCanceledException or InvalidOperationException
                                       or System.IO.IOException or UnauthorizedAccessException)
        {
            Error = source.IsServer && ex is HttpRequestException or TaskCanceledException ? $"Server: {ex.Message} (owners may be out of date)" : ex.Message;
        }
        finally { IsBusy = false; }
    }
}

/// <summary>One branch in the picker, with what you may do to it and why not.</summary>
public sealed class BranchRowViewModel(BranchInfo info, IPullRequestSource source)
{
    public BranchInfo Info => info;
    public string Name => info.Name;
    public bool IsCurrent => info.IsCurrent;
    public bool IsRemoteOnly => info.IsRemoteOnly;
    public bool IsLocal => !info.IsCurrent && !info.IsRemoteOnly;
    public bool IsPublished => info.IsRemoteOnly || info.Upstream is not null;
    bool IsDefault => Name == WorkspaceViewModel.DefaultBranch;

    public string Owner => source.OwnerName(Name) is { } owner ? owner : "";

    /// <summary>"on server", "↑2 ↓1", "not published" (server mode).</summary>
    public string Detail =>
        info.IsRemoteOnly ? "on server"
        : string.Join(" ", new[]
        {
            info.Ahead > 0 ? $"↑{info.Ahead}" : null,
            info.Behind > 0 ? $"↓{info.Behind}" : null,
            source.IsServer && info.Upstream is null ? "not published" : null,
        }.OfType<string>());

    public string Tip => $"{Name}{(Owner.Length > 0 ? $"\nOwner: {Owner}" : "")}{(info.TipAuthor is { } a ? $"\nLast commit by {a}{(info.TipWhen is { } w ? $", {MainViewModel.Ago(w.LocalDateTime)}" : "")}" : "")}";

    string NotYours => $"Only {(Owner.Length > 0 ? Owner : "its owner")} can";

    public bool CanRename => !IsDefault && !IsRemoteOnly && source.Owns(Name);
    public string RenameTip => IsDefault ? "main can't be renamed" : IsRemoteOnly ? "Switch to it first" : CanRename ? "Rename" : $"{NotYours} rename this branch";

    public bool CanDelete => !IsDefault && !IsCurrent && source.Owns(Name);
    public string DeleteTip => IsDefault ? "main can't be deleted" : IsCurrent ? "Switch to another branch to delete this one"
        : CanDelete ? "Delete" : $"{NotYours} delete this branch";

    public bool CanPublish => source.IsServer && !IsPublished && source.Owns(Name);
    public bool ShowPublish => source.IsServer && !IsPublished;

    public bool CanMerge => !IsCurrent && source.CanPushTo(source.CurrentBranch);
    public string MergeTip => IsCurrent ? "" : CanMerge ? $"Merge into {source.CurrentBranch}"
        : source.CurrentBranch == WorkspaceViewModel.DefaultBranch && source.RequirePullRequests
            ? "main takes changes through pull requests only" : $"You can't push to {source.CurrentBranch}";
}
