using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Git;
using PostFree.Core.Model;
using LibGit2SharpException = LibGit2Sharp.LibGit2SharpException;

namespace PostFree.Desktop.ViewModels;

/// <summary>Commits touching one item file (or the whole workspace when <paramref name="path"/> is null), with restore.</summary>
public sealed partial class HistoryViewModel(WorkspaceViewModel owner, string? path, TreeItem? item) : ObservableObject
{
    public string Title { get; } = item is null ? $"History: {owner.Name}" : $"History: {item.Name}";
    public bool IsFileHistory => path is not null;

    public ObservableCollection<GitCommitInfo> Commits { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestoreCommand))]
    public partial GitCommitInfo? SelectedCommit { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestoreCommand))]
    public partial string? Content { get; set; }

    [ObservableProperty] public partial string Status { get; set; } = "";

    public async Task LoadAsync()
    {
        try
        {
            foreach (var c in await owner.RunGitAsync(g => g.History(path, 200))) Commits.Add(c);
            if (Commits.Count == 0) Status = "No commits yet.";
        }
        catch (Exception ex) when (ex is LibGit2SharpException or InvalidOperationException or IOException)
        {
            Status = ex.Message;
        }
    }

    async partial void OnSelectedCommitChanged(GitCommitInfo? value)
    {
        if (value is null) { Content = null; return; }
        if (path is null) { Content = $"{value.Sha}\n{value.Author}, {value.When:g}\n\n{value.Message}"; return; }
        // NOTE: looks the file up by its current path; versions from before a rename/move show as missing.
        try
        {
            var text = await owner.RunGitAsync(g => g.FileAt(value.Sha, path));
            if (SelectedCommit != value) return;
            Content = text;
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
            owner.Changed($"Restore {item?.Name} to {commit.Sha[..7]}");
            Status = $"Restored the version from {commit.When:g}.";
        }
        catch (Exception ex) when (ex is LibGit2SharpException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
    }
}
