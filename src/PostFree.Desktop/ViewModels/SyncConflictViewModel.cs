using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibGit2SharpException = LibGit2Sharp.LibGit2SharpException;

namespace PostFree.Desktop.ViewModels;

/// <summary>Mid-merge conflict resolution: pick a side per file, then complete (commit + push) or abort the merge.</summary>
public sealed partial class SyncConflictViewModel(WorkspaceViewModel owner, ServerSession session, IReadOnlyList<string> conflicts) : ObservableObject, ICloseable
{
    public ObservableCollection<string> Files { get; } = [.. conflicts];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(KeepMineCommand), nameof(TakeTheirsCommand), nameof(MergeManuallyCommand))]
    public partial string? SelectedFile { get; set; }

    [ObservableProperty] public partial string Mine { get; set; } = "";
    [ObservableProperty] public partial string Theirs { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(KeepMineCommand), nameof(TakeTheirsCommand), nameof(MergeManuallyCommand), nameof(CompleteMergeCommand), nameof(AbortCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty] public partial string Error { get; set; } = "";

    /// <summary>Outcome for the workspace status line.</summary>
    public string Status { get; private set; } = "";

    /// <summary>A merge between branches: Complete commits it without syncing.</summary>
    public bool CommitOnly { get; init; }

    /// <summary>Completed (not aborted).</summary>
    public bool Merged { get; private set; }

    public event Action? CloseRequested;

    async partial void OnSelectedFileChanged(string? value)
    {
        if (value is null) { (Mine, Theirs) = ("", ""); return; }
        await RunAsync(async () =>
        {
            var (mine, theirs) = await owner.RunGitAsync(g => (g.FileAt("HEAD", value), g.FileAt("MERGE_HEAD", value)));
            if (SelectedFile == value) (Mine, Theirs) = (mine ?? "(deleted locally)", theirs ?? "(deleted on the server)");
        });
    }

    bool CanResolve() => SelectedFile is not null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanResolve))]
    Task KeepMine() => ResolveAsync(keepMine: true);

    [RelayCommand(CanExecute = nameof(CanResolve))]
    Task TakeTheirs() => ResolveAsync(keepMine: false);

    async Task ResolveAsync(bool keepMine)
    {
        var file = SelectedFile!;
        await RunAsync(async () =>
        {
            await owner.RunGitAsync(g => { g.ResolveConflict(file, keepMine); return true; });
            Resolved(file);
        });
    }

    /// <summary>Opens the three-way merge editor; saving there resolves the file.</summary>
    [RelayCommand(CanExecute = nameof(CanResolve))]
    async Task MergeManually()
    {
        var file = SelectedFile!;
        MergeViewModel? merge = null;
        await RunAsync(async () => merge = await MergeViewModel.ForConflictAsync(owner, file));
        if (merge is null) return;
        await Ui.ShowDialogAsync(merge);
        if (merge.Saved) Resolved(file);
    }

    void Resolved(string file)
    {
        Files.Remove(file);
        SelectedFile = Files.FirstOrDefault();
        CompleteMergeCommand.NotifyCanExecuteChanged();
    }

    bool CanComplete() => Files.Count == 0 && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanComplete))]
    Task CompleteMerge() => RunAsync(async () =>
    {
        var author = session.Author;
        var credentials = CommitOnly ? null : await session.GitCredentialsAsync();
        var left = CommitOnly ? await owner.RunGitAsync(g => g.CommitMerge(author))
            : (await owner.RunGitAsync(g => g.CompleteMerge(author, credentials))).Conflicts;
        if (left.Count > 0)
        {
            // Someone pushed conflicting changes meanwhile: resolve the new round.
            foreach (var f in left) Files.Add(f);
            SelectedFile = Files.FirstOrDefault();
            Error = "New conflicting changes arrived; resolve them too.";
            return;
        }
        Merged = true;
        if (!CommitOnly) Status = $"Merged and synced {DateTime.Now:t}";
        CloseRequested?.Invoke();
    });

    bool CanAbort() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanAbort))]
    Task Abort() => RunAsync(async () =>
    {
        await owner.RunGitAsync(g => { g.AbortMerge(); return true; });
        if (!CommitOnly) Status = "Merge aborted: local version kept, not synced";
        CloseRequested?.Invoke();
    });

    async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        Error = "";
        try { await action(); }
        catch (Exception ex) when (ex is LibGit2SharpException or HttpRequestException or TaskCanceledException
                                       or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Error = ex.Message;
        }
        finally { IsBusy = false; }
    }
}
