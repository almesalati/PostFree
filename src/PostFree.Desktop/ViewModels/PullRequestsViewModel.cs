using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Git;
using PostFree.Core.Server;
using LibGit2SharpException = LibGit2Sharp.LibGit2SharpException;

namespace PostFree.Desktop.ViewModels;

public enum PullRequestScope { Everyone, Mine, ReviewRequested }

/// <summary>Shared busy/error plumbing of the pull request view-models: failures become <see cref="Error"/>, never a crash.</summary>
public abstract partial class PullRequestViewModelBase : ObservableObject
{
    [ObservableProperty] public partial bool IsBusy { get; protected set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; set; } = "";

    public bool HasError
    {
        get => Error.Length > 0;
        set { if (!value) Error = ""; }
    }

    protected async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        Error = "";
        try { await action(); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or LibGit2SharpException or InvalidOperationException
                                       or IOException or UnauthorizedAccessException or KeyNotFoundException or ArgumentException)
        {
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
            Busy();
        }
    }

    /// <summary>After each action: re-evaluate commands that depend on <see cref="IsBusy"/>.</summary>
    protected virtual void Busy() { }
}

/// <summary>One pull request in the list.</summary>
public sealed record PullRequestRow(PullRequestDto Pr)
{
    public int Number => Pr.Number;
    public string Title => Pr.Title;
    public string Branches => $"{Pr.SourceBranch} → {Pr.TargetBranch}";
    public string Initials => Peer.InitialsOf(Pr.AuthorName);
    public string Color => Peer.ColorOf(Pr.AuthorId);
    public bool IsOpen => Pr.State == PullRequestState.Open;
    public bool IsMerged => Pr.State == PullRequestState.Merged;
    public bool IsClosed => Pr.State == PullRequestState.Closed;
    public string StateText => Pr.State.ToString();
    public bool HasComments => Pr.CommentCount > 0;

    public string Meta => Pr.State switch
    {
        PullRequestState.Merged => $"#{Pr.Number} by {Pr.AuthorName}, merged {Ago(Pr.MergedAt ?? Pr.UpdatedAt)}",
        PullRequestState.Closed => $"#{Pr.Number} by {Pr.AuthorName}, closed {Ago(Pr.UpdatedAt)}",
        _ => $"#{Pr.Number} opened {Ago(Pr.CreatedAt)} by {Pr.AuthorName}",
    };

    internal static string Ago(DateTimeOffset at) => MainViewModel.Ago(at.LocalDateTime);
}

/// <summary>One comment in a pull request's conversation.</summary>
public sealed record PullRequestCommentRow(PullRequestCommentDto Comment)
{
    public string AuthorName => Comment.AuthorName;
    public string Body => Comment.Body;
    public string Initials => Peer.InitialsOf(Comment.AuthorName);
    public string Color => Peer.ColorOf(Comment.AuthorId);
    public string When => PullRequestRow.Ago(Comment.At);
}

/// <summary>
/// The Pull requests window: list with state/scope filters (review requested = targets you own), the selected one's detail, and
/// New pull request. Follows <see cref="IPullRequestSource.PullRequestChanged"/>, so teammates' (or local) changes update in place.
/// </summary>
public sealed partial class PullRequestsViewModel : PullRequestViewModelBase, IDisposable
{
    readonly IPullRequestSource _source;
    List<PullRequestDto> _all = [];

    public PullRequestsViewModel(IPullRequestSource source)
    {
        _source = source;
        source.PullRequestChanged += OnChanged;
    }

    public IPullRequestSource Source => _source;
    public ObservableCollection<PullRequestRow> Items { get; } = [];
    public static string[] Scopes { get; } = ["Everyone", "Created by me", "Review requested (targets I own)"];

    /// <summary>0 Open, 1 Merged, 2 Closed (the filter tabs).</summary>
    [ObservableProperty] public partial int StateIndex { get; set; }
    [ObservableProperty] public partial int ScopeIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetail))]
    public partial PullRequestDetailViewModel? Detail { get; private set; }

    [ObservableProperty] public partial PullRequestRow? Selected { get; set; }

    public bool HasDetail => Detail is not null;
    public string OpenLabel => Label(PullRequestState.Open);
    public string MergedLabel => Label(PullRequestState.Merged);
    public string ClosedLabel => Label(PullRequestState.Closed);
    public string EmptyText => _all.Count == 0
        ? "No pull requests yet. Create a branch, commit to it, then choose New pull request to propose merging it."
        : "No pull requests match these filters.";

    string Label(PullRequestState state) => $"{state} {_all.Count(p => p.State == state)}";

    PullRequestState State => (PullRequestState)StateIndex;
    PullRequestScope Scope => (PullRequestScope)ScopeIndex;

    partial void OnStateIndexChanged(int value) => Filter();
    partial void OnScopeIndexChanged(int value) => Filter();

    partial void OnSelectedChanged(PullRequestRow? value)
    {
        if (value is null) return; // keeps the detail while a filter hides its row
        if (Detail?.Pr.Number == value.Number) return;
        Detail = new PullRequestDetailViewModel(_source, value.Pr);
        _ = Detail.LoadAsync();
    }

    [RelayCommand]
    Task Refresh() => RunAsync(async () =>
    {
        _all = [.. await _source.ListAsync()];
        Filter();
    });

    void Filter()
    {
        var me = _source.MeId;
        var keep = Selected?.Number ?? Detail?.Pr.Number;
        Items.Clear();
        foreach (var pr in _all.Where(p => p.State == State && Scope switch
                 {
                     PullRequestScope.Mine => p.AuthorId == me,
                     PullRequestScope.ReviewRequested => _source.Owns(p.TargetBranch),
                     _ => true,
                 }).OrderByDescending(p => p.UpdatedAt))
            Items.Add(new PullRequestRow(pr));
        Selected = Items.FirstOrDefault(r => r.Number == keep) ?? Items.FirstOrDefault();
        foreach (var p in new[] { nameof(OpenLabel), nameof(MergedLabel), nameof(ClosedLabel), nameof(EmptyText) }) OnPropertyChanged(p);
    }

    /// <summary>Hub event or a local change: replace (or add) the row, refresh the open detail.</summary>
    void OnChanged(PullRequestDto pr)
    {
        var at = _all.FindIndex(p => p.Number == pr.Number);
        if (at >= 0) _all[at] = pr;
        else _all.Add(pr);
        Filter();
        if (Detail?.Pr.Number == pr.Number) Detail.Apply(pr);
    }

    [RelayCommand]
    async Task New()
    {
        var vm = new NewPullRequestViewModel(_source);
        _ = vm.LoadAsync();
        await Ui.ShowDialogAsync(vm);
        if (vm.Created is not { } created) return;
        StateIndex = 0;
        Selected = Items.FirstOrDefault(r => r.Number == created.Number);
    }

    public void Dispose() => _source.PullRequestChanged -= OnChanged;
}

/// <summary>
/// One pull request: Conversation (description, comments, close/reopen, merge panel), Commits and Files changed (loaded when
/// their tab is first shown). The merge panel previews the merge; only the target branch's owner merges, and the author can
/// update a conflicting branch (target merged into source through the conflict window, then pushed).
/// </summary>
public sealed partial class PullRequestDetailViewModel(IPullRequestSource source, PullRequestDto pr) : PullRequestViewModelBase
{
    bool _commitsLoaded, _filesLoaded;

    public IPullRequestSource Source => source;
    public ObservableCollection<PullRequestCommentRow> Comments { get; } = [];
    public ObservableCollection<GitCommitInfo> Commits { get; } = [];
    /// <summary>Files changed: the shared changes browser, created when the tab is first shown.</summary>
    [ObservableProperty] public partial ChangesViewModel? Changes { get; private set; }
    public ObservableCollection<string> Conflicts { get; } = [];
    /// <summary>Labels of <see cref="MergeStrategy"/>, in its order (<see cref="StrategyIndex"/>).</summary>
    public static string[] Strategies { get; } = ["Merge commit", "Squash and merge"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Row), nameof(IsOpen), nameof(IsAuthor), nameof(CanCloseOrReopen), nameof(CanMerge), nameof(MergeTip),
        nameof(CanUpdateBranch), nameof(CanDeleteSource), nameof(DiffFrom), nameof(DiffTo), nameof(PreviewText), nameof(HasDescription))]
    [NotifyCanExecuteChangedFor(nameof(MergeCommand), nameof(CloseCommand), nameof(ReopenCommand), nameof(UpdateBranchCommand))]
    public partial PullRequestDto Pr { get; private set; } = pr;

    public PullRequestRow Row => new(Pr);
    public bool IsOpen => Pr.State == PullRequestState.Open;
    public bool IsAuthor => Pr.AuthorId == source.MeId;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Pr.Description);
    public bool CanCloseOrReopen => IsAuthor || source.Owns(Pr.TargetBranch);
    public bool CanSquash => source.CanSquash;
    public bool CanDeleteSource => source.Owns(Pr.SourceBranch) && Pr.SourceBranch != WorkspaceViewModel.DefaultBranch;

    /// <summary>The revisions the changes browser compares.</summary>
    public string DiffFrom => source.DiffRange(Pr).From;
    public string DiffTo => source.DiffRange(Pr).To;

    /// <summary>0 Conversation, 1 Commits, 2 Files changed.</summary>
    [ObservableProperty] public partial int Tab { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewText), nameof(HasConflicts), nameof(CanMerge), nameof(MergeTip), nameof(CanUpdateBranch))]
    [NotifyCanExecuteChangedFor(nameof(MergeCommand), nameof(UpdateBranchCommand))]
    public partial MergePreview? Preview { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommentCommand))]
    public partial string NewComment { get; set; } = "";

    [ObservableProperty] public partial int StrategyIndex { get; set; }

    public MergeStrategy Strategy
    {
        get => (MergeStrategy)StrategyIndex;
        set => StrategyIndex = (int)value;
    }
    [ObservableProperty] public partial bool DeleteSource { get; set; }

    public bool HasConflicts => Preview?.HasConflicts == true;

    public string PreviewText => Pr.State switch
    {
        PullRequestState.Merged => $"Merged by {Pr.MergedByName} {PullRequestRow.Ago(Pr.MergedAt ?? Pr.UpdatedAt)}",
        PullRequestState.Closed => "Closed without merging",
        _ => Preview switch
        {
            null => "Checking whether it can be merged…",
            { UpToDate: true } => $"{Pr.TargetBranch} already has everything from {Pr.SourceBranch}",
            { HasConflicts: true } p => $"{p.Conflicts.Count} conflicting file(s): update the branch to resolve them",
            { CanFastForward: true } => "No conflicts: merges cleanly (fast-forward possible)",
            _ => "No conflicts: merges cleanly",
        },
    };

    public bool CanMerge => IsOpen && !IsBusy && source.Owns(Pr.TargetBranch) && Preview is { UpToDate: false, HasConflicts: false };

    public string MergeTip =>
        !source.Owns(Pr.TargetBranch) ? $"Only the owner of {Pr.TargetBranch} can merge"
        : Preview is { HasConflicts: true } ? "Resolve the conflicts first"
        : Preview is { UpToDate: true } ? "Nothing to merge"
        : $"Merge {Pr.SourceBranch} into {Pr.TargetBranch}";

    public bool CanUpdateBranch => IsOpen && !IsBusy && IsAuthor && HasConflicts;

    protected override void Busy()
    {
        OnPropertyChanged(nameof(CanMerge));
        OnPropertyChanged(nameof(CanUpdateBranch));
        MergeCommand.NotifyCanExecuteChanged();
        UpdateBranchCommand.NotifyCanExecuteChanged();
        AddCommentCommand.NotifyCanExecuteChanged();
    }

    public async Task LoadAsync()
    {
        await RunAsync(async () =>
        {
            var comments = await source.CommentsAsync(Pr.Number);
            Comments.Clear();
            foreach (var c in comments) Comments.Add(new(c));
        });
        if (IsOpen) await RefreshPreview();
    }

    /// <summary>A newer copy from the hub or the list: comments and the preview follow when they changed.</summary>
    public void Apply(PullRequestDto fresh)
    {
        var old = Pr;
        Pr = fresh;
        if (old.CommentCount == fresh.CommentCount && old.State == fresh.State && old.UpdatedAt == fresh.UpdatedAt) return;
        _ = LoadAsync();
        (_commitsLoaded, _filesLoaded) = (false, false);
        OnTabChanged(Tab);
    }

    partial void OnTabChanged(int value)
    {
        if (value == 1 && !_commitsLoaded) _ = LoadCommitsAsync();
        if (value == 2 && !_filesLoaded) _ = LoadFilesAsync();
    }

    Task LoadCommitsAsync() => RunAsync(async () =>
    {
        _commitsLoaded = true;
        var commits = await source.CommitsAsync(Pr);
        Commits.Clear();
        foreach (var c in commits) Commits.Add(c);
    });

    Task LoadFilesAsync() => RunAsync(async () =>
    {
        _filesLoaded = true;
        Changes = source.Changes(Pr);
        await Changes.LoadAsync();
    });

    [RelayCommand]
    Task RefreshPreview() => RunAsync(async () =>
    {
        Preview = null;
        var preview = await source.PreviewAsync(Pr);
        Conflicts.Clear();
        foreach (var c in preview.Conflicts) Conflicts.Add(c);
        Preview = preview;
    });

    bool CanAddComment() => NewComment.Trim().Length > 0 && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanAddComment))]
    Task AddComment() => RunAsync(async () =>
    {
        var comment = await source.AddCommentAsync(Pr.Number, NewComment.Trim());
        if (Comments.All(c => c.Comment.Id != comment.Id)) Comments.Add(new(comment));
        NewComment = "";
    });

    bool CanClose() => IsOpen && CanCloseOrReopen;
    bool CanReopen() => Pr.State == PullRequestState.Closed && CanCloseOrReopen;

    [RelayCommand(CanExecute = nameof(CanClose))]
    Task Close() => RunAsync(async () => Pr = await source.UpdateAsync(Pr.Number, new(State: PullRequestState.Closed)));

    [RelayCommand(CanExecute = nameof(CanReopen))]
    Task Reopen() => RunAsync(async () => Pr = await source.UpdateAsync(Pr.Number, new(State: PullRequestState.Open)));

    [RelayCommand(CanExecute = nameof(CanMerge))]
    async Task Merge()
    {
        var conflict = false;
        await RunAsync(async () =>
        {
            try
            {
                if (await source.MergeAsync(Pr, new(CanSquash ? Strategy : MergeStrategy.MergeCommit, DeleteSource && CanDeleteSource)) is { } merged)
                    Pr = merged;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
            {
                conflict = true;
                throw new InvalidOperationException($"Not merged: {ex.Message}", ex);
            }
        });
        if (conflict) await RefreshPreview();
    }

    [RelayCommand(CanExecute = nameof(CanUpdateBranch))]
    async Task UpdateBranch()
    {
        var updated = false;
        await RunAsync(async () => updated = await source.UpdateBranchAsync(Pr));
        if (updated) await RefreshPreview();
    }
}

/// <summary>
/// New pull request: source (default: the current branch), target (default main), title from the source's last commit. In server
/// mode the source has to be published first (Publish here).
/// </summary>
public sealed partial class NewPullRequestViewModel(IPullRequestSource source) : PullRequestViewModelBase, ICloseable
{
    IReadOnlyList<BranchInfo> _branches = [];
    bool _autoTitle = true, _settingTitle;

    public ObservableCollection<string> Branches { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsPublish))]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand), nameof(PublishCommand))]
    public partial string? SourceBranch { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    public partial string? TargetBranch { get; set; } = WorkspaceViewModel.DefaultBranch;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    public partial string Title { get; set; } = "";

    [ObservableProperty] public partial string Description { get; set; } = "";

    /// <summary>Server mode: the source exists only here.</summary>
    public bool NeedsPublish => source.IsServer && _branches.FirstOrDefault(b => b.Name == SourceBranch) is { IsRemoteOnly: false, Upstream: null };

    public PullRequestDto? Created { get; private set; }

    public event Action? CloseRequested;

    public Task LoadAsync() => RunAsync(async () =>
    {
        _branches = await source.BranchesAsync();
        (SourceBranch, TargetBranch) = (null, null); // re-set after the list fills, so the boxes show them
        Branches.Clear();
        foreach (var b in _branches) Branches.Add(b.Name);
        SourceBranch = source.CurrentBranch;
        const string main = WorkspaceViewModel.DefaultBranch;
        TargetBranch = SourceBranch != main && Branches.Contains(main) ? main : Branches.FirstOrDefault(b => b != SourceBranch);
    });

    partial void OnTitleChanged(string value)
    {
        if (!_settingTitle) _autoTitle = value.Length == 0;
    }

    async partial void OnSourceBranchChanged(string? value)
    {
        if (value is null || !_autoTitle) return;
        string? message = null;
        await RunAsync(async () => message = await source.LastCommitMessageAsync(value));
        if (SourceBranch != value || !_autoTitle || message is null) return;
        _settingTitle = true;
        Title = message;
        _settingTitle = false;
    }

    protected override void Busy()
    {
        CreateCommand.NotifyCanExecuteChanged();
        PublishCommand.NotifyCanExecuteChanged();
    }

    bool CanCreate() => !IsBusy && !NeedsPublish && Title.Trim().Length > 0 && SourceBranch is { } s && TargetBranch is { } t && s != t;

    [RelayCommand(CanExecute = nameof(CanCreate))]
    Task Create() => RunAsync(async () =>
    {
        Created = await source.CreateAsync(new(Title.Trim(), Description.Trim() is { Length: > 0 } d ? d : null, SourceBranch!, TargetBranch!));
        CloseRequested?.Invoke();
    });

    bool CanPublish() => NeedsPublish && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanPublish))]
    Task Publish() => RunAsync(async () =>
    {
        if (!await source.PublishBranchAsync(SourceBranch!)) return;
        _branches = await source.BranchesAsync();
        OnPropertyChanged(nameof(NeedsPublish));
    });
}
