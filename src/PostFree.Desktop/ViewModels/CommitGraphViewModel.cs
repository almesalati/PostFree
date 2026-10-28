using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Git;

namespace PostFree.Desktop.ViewModels;

/// <summary>A row of the history graph: the commit and its lanes (null while a search filters the list: lanes need every commit).</summary>
public sealed record GraphItem(GitGraphCommit Commit, GraphRow? Row)
{
    public string Tip => $"{Commit.ShortSha}  {Commit.Author} <{Commit.Email}>  {Commit.When:g}\n\n{Commit.Message}";
}

/// <summary>
/// Workspace history as a graph: every branch, origin branch and tag (or the current branch only), newest first, with lanes, ref
/// badges, search (message, author, sha, ref) and the selected commit's details and changed files. The commit actions (branch or tag
/// here, cherry-pick, revert, reset, compare with the working tree, copy sha) go through the workspace's serialized git steps.
/// </summary>
public sealed partial class CommitGraphViewModel(WorkspaceViewModel owner) : ObservableObject
{
    // NOTE: the newest 1,000 commits; a "load more" page is the upgrade if workspaces grow longer histories than that.
    const int Max = 1000;

    IReadOnlyList<GraphItem> _all = [];
    CancellationTokenSource? _search;

    public string Title => $"History: {owner.Name}";

    [ObservableProperty] public partial IReadOnlyList<GraphItem> Items { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(CopyShaCommand), nameof(NewBranchHereCommand), nameof(NewTagHereCommand), nameof(CherryPickCommand),
        nameof(RevertCommand), nameof(ResetKeepCommand), nameof(ResetDiscardCommand), nameof(CompareWithWorkingTreeCommand))]
    public partial GraphItem? Selected { get; set; }

    public bool HasSelection => Selected is not null;

    [ObservableProperty] public partial ChangesViewModel? Changes { get; private set; }
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial bool CurrentBranchOnly { get; set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";

    public async Task LoadAsync()
    {
        var keep = Selected?.Commit.Sha;
        var only = CurrentBranchOnly;
        try
        {
            var t = Perf.Now;
            var items = await owner.RunGitAsync(g =>
            {
                var commits = g.Graph(Max, only ? "HEAD" : null);
                var rows = GraphLayout.Layout(commits);
                return commits.Select((c, i) => new GraphItem(c, rows[i])).ToList();
            });
            _all = items;
            Status = items.Count == 0 ? "No commits yet." : items.Count >= Max ? $"Newest {Max:N0} commits" : $"{items.Count:N0} commits";
            ApplySearch();
            Selected = Items.FirstOrDefault(i => i.Commit.Sha == keep) ?? Items.FirstOrDefault();
            _ = Perf.Rendered($"history graph ({items.Count:N0} commits) → rendered", t);
        }
        catch (Exception ex) when (ChangesViewModel.IsGitError(ex))
        {
            Status = ex.Message;
        }
    }

    partial void OnCurrentBranchOnlyChanged(bool value) => _ = LoadAsync();

    partial void OnSearchChanged(string value)
    {
        _search?.Cancel();
        _search = new();
        _ = DebouncedSearchAsync(_search.Token);
    }

    async Task DebouncedSearchAsync(CancellationToken ct)
    {
        try { await Task.Delay(150, ct); }
        catch (OperationCanceledException) { return; }
        ApplySearch();
    }

    void ApplySearch()
    {
        var query = Search.Trim();
        if (query.Length == 0)
        {
            Items = _all;
            return;
        }
        // Lanes describe the whole history; a filtered list shows plain rows.
        Items = [.. _all.Where(i => Matches(i.Commit, query)).Select(i => i with { Row = null })];
        if (Selected is { } s && !Items.Any(i => i.Commit.Sha == s.Commit.Sha)) Selected = Items.FirstOrDefault();
    }

    static bool Matches(GitGraphCommit c, string query) =>
        c.Message.Contains(query, StringComparison.OrdinalIgnoreCase) || c.Author.Contains(query, StringComparison.OrdinalIgnoreCase)
        || c.Email.Contains(query, StringComparison.OrdinalIgnoreCase) || c.Sha.StartsWith(query, StringComparison.OrdinalIgnoreCase)
        || c.Refs.Any(r => r.Contains(query, StringComparison.OrdinalIgnoreCase));

    partial void OnSelectedChanged(GraphItem? value)
    {
        if (value is null)
        {
            Changes = null;
            return;
        }
        var c = value.Commit;
        var changes = ChangesViewModel.ForCommit(owner, new GitCommitInfo(c.Sha, c.Message, c.Author, c.When));
        Changes = changes;
        _ = changes.LoadAsync();
    }

    bool Has() => Selected is not null;
    string Sha => Selected!.Commit.Sha;

    [RelayCommand(CanExecute = nameof(Has))] Task CopySha() => Ui.CopyTextAsync(Sha);

    [RelayCommand(CanExecute = nameof(Has))]
    async Task NewBranchHere()
    {
        if (await Ui.InputAsync("New branch", $"Creates a branch at {Selected!.Commit.ShortSha} and switches to it.", "feature/my-change", "", "Create and switch")
            is not { Length: > 0 } name)
            return;
        if (name.Trim().Any(char.IsWhiteSpace))
        {
            await Ui.AlertAsync("New branch", "A branch name can't contain spaces.");
            return;
        }
        if (await owner.CreateBranchAsync(name.Trim(), Sha)) await LoadAsync();
    }

    [RelayCommand(CanExecute = nameof(Has))] Task NewTagHere() => SourceControlViewModel.NewTagAsync(owner, Sha, LoadAsync);

    [RelayCommand(CanExecute = nameof(Has))]
    async Task CherryPick()
    {
        if (!await Ui.ConfirmAsync("Cherry-pick", $"Apply \"{Selected!.Commit.Summary}\" to {owner.CurrentBranch} as a new commit?", "Cherry-pick")) return;
        if (await owner.CherryPickAsync(Sha)) await LoadAsync();
    }

    [RelayCommand(CanExecute = nameof(Has))]
    async Task Revert()
    {
        if (!await Ui.ConfirmAsync("Revert", $"Add a commit on {owner.CurrentBranch} that undoes \"{Selected!.Commit.Summary}\"?", "Revert")) return;
        if (await owner.RevertAsync(Sha)) await LoadAsync();
    }

    [RelayCommand(CanExecute = nameof(Has))]
    Task ResetKeep() => ResetAsync(GitResetMode.KeepChanges,
        "Commits after it leave the branch; what they changed stays in the folder as uncommitted changes.");

    [RelayCommand(CanExecute = nameof(Has))]
    Task ResetDiscard() => ResetAsync(GitResetMode.DiscardChanges,
        "Commits after it leave the branch and the folder becomes that commit: their changes and any uncommitted changes are lost.");

    async Task ResetAsync(GitResetMode mode, string effect)
    {
        var c = Selected!.Commit;
        var synced = owner.HasRemote && owner.GitState?.Upstream is not null
            ? " Commits already synced come back with the next sync; use Revert to undo those."
            : "";
        if (!await Ui.ConfirmAsync("Reset branch", $"Move {owner.CurrentBranch} back to {c.ShortSha} \"{c.Summary}\"? {effect}{synced}",
                mode == GitResetMode.DiscardChanges ? "Reset and discard" : "Reset", danger: mode == GitResetMode.DiscardChanges))
            return;
        if (await owner.ResetToAsync(c.Sha, mode)) await LoadAsync();
    }

    [RelayCommand(CanExecute = nameof(Has))]
    void CompareWithWorkingTree()
    {
        var c = Selected!.Commit;
        var vm = new ChangesViewModel($"{c.ShortSha} → now", ChangesViewModel.Revisions(owner, c.Sha, null), owner.ItemNameLookup());
        Ui.Show(vm);
        _ = vm.LoadAsync();
    }

    [RelayCommand] Task Refresh() => LoadAsync();
}
