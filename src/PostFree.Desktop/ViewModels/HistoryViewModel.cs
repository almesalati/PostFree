using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Git;
using PostFree.Core.Model;
using LibGit2SharpException = LibGit2Sharp.LibGit2SharpException;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Commits touching one item file (or the whole workspace when <paramref name="path"/> is null), with restore. Workspace: the selected
/// commit's changes (<see cref="Changes"/>). File: the selected version diffed against the one before it, or against the current file
/// (<see cref="AgainstCurrent"/>, "Compare with…").
/// </summary>
public sealed partial class HistoryViewModel(WorkspaceViewModel owner, string? path, TreeItem? item, string? name = null) : ObservableObject
{
    string ItemName => name ?? item?.Name ?? path ?? "";

    public string Title => path is null ? $"History: {owner.Name}" : AgainstCurrent ? $"Compare {ItemName} with…" : $"History: {ItemName}";
    public bool IsFileHistory => path is not null;

    public ObservableCollection<GitCommitInfo> Commits { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestoreCommand))]
    public partial GitCommitInfo? SelectedCommit { get; set; }

    /// <summary>The file at the selected commit (what Restore writes back).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestoreCommand))]
    public partial string? Content { get; set; }

    /// <summary>File history: the selected version's diff.</summary>
    [ObservableProperty] public partial DiffViewModel? Diff { get; private set; }

    /// <summary>Workspace history: the selected commit's changed files.</summary>
    [ObservableProperty] public partial ChangesViewModel? Changes { get; private set; }

    /// <summary>File history: diff the selected version against the current file instead of the version before it.</summary>
    [ObservableProperty] public partial bool AgainstCurrent { get; set; }

    [ObservableProperty] public partial string Status { get; set; } = "";

    public async Task LoadAsync()
    {
        try
        {
            foreach (var c in await owner.RunGitAsync(g => g.History(path, 200))) Commits.Add(c);
            if (Commits.Count == 0) Status = "No commits yet.";
            else SelectedCommit ??= Commits[0];
        }
        catch (Exception ex) when (ex is LibGit2SharpException or InvalidOperationException or IOException)
        {
            Status = ex.Message;
        }
    }

    partial void OnAgainstCurrentChanged(bool value) => _ = ShowAsync(SelectedCommit);

    partial void OnSelectedCommitChanged(GitCommitInfo? value) => _ = ShowAsync(value);

    async Task ShowAsync(GitCommitInfo? value)
    {
        if (value is null) { (Content, Diff, Changes) = (null, null, null); return; }
        if (path is null)
        {
            var changes = ChangesViewModel.ForCommit(owner, value);
            Changes = changes;
            await changes.LoadAsync();
            return;
        }
        // NOTE: looks the file up by its current path; versions from before a rename/move show as missing.
        try
        {
            var index = Commits.IndexOf(value);
            var previous = index + 1 < Commits.Count ? Commits[index + 1].Sha : null;
            var against = AgainstCurrent;
            var (text, other) = await owner.RunGitAsync(g =>
            {
                var at = g.FileAt(value.Sha, path);
                string? other;
                if (against)
                {
                    var full = Path.Combine(g.Root, path);
                    other = File.Exists(full) ? File.ReadAllText(full) : null;
                }
                else other = previous is null ? null : g.FileAt(previous, path);
                return (at, other);
            });
            var diff = await Task.Run(() => against ? DiffViewModel.Build(text, other, path) : DiffViewModel.Build(other, text, path));
            if (SelectedCommit != value || AgainstCurrent != against) return;
            (Content, Diff) = (text, diff);
            Status = text is null ? "This file did not exist at this path in that version." : "";
        }
        catch (Exception ex) when (ex is LibGit2SharpException or InvalidOperationException or IOException)
        {
            Status = ex.Message;
        }
    }

    bool CanRestore() => path is not null && SelectedCommit is not null && Content is not null;

    [RelayCommand(CanExecute = nameof(CanRestore))]
    async Task Restore()
    {
        var commit = SelectedCommit!;
        try
        {
            await owner.RunGitAsync(g => { g.Restore(commit.Sha, path!); return true; });
            await owner.ReloadFromDiskAsync(force: item?.Id);
            if (item is not null && owner.Workspace.AllItems().FirstOrDefault(i => i.Id == item.Id) is { } restored) owner.Open(restored);
            owner.Changed($"Restore {ItemName} to {commit.Sha[..7]}");
            Status = $"Restored the version from {commit.When:g}.";
            if (AgainstCurrent) await ShowAsync(commit);
        }
        catch (Exception ex) when (ex is LibGit2SharpException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
    }
}
