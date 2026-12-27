using System.IO;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>Diff, blame and compare windows for the workspace's git history.</summary>
public sealed partial class WorkspaceViewModel
{
    /// <summary>Workspace-relative file of a request, folder or environment (forward slashes); null for anything else.</summary>
    public string? RelativePathOf(object? item) => item switch
    {
        Folder f => Relative(Path.Combine(f.Path, WorkspaceStore.FolderFile)),
        RequestItem r => Relative(r.Path),
        EnvironmentModel e when e.Path.Length > 0 => Relative(e.Path),
        _ => null,
    };

    string Relative(string full) => Path.GetRelativePath(Workspace.Root, full).Replace('\\', '/');

    /// <summary>Path → item name for every file of the workspace as it is now; built on the UI thread, safe to read anywhere after.</summary>
    public Func<string, string?> ItemNameLookup()
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [WorkspaceStore.WorkspaceFile] = $"{Name} (workspace)" };
        foreach (var item in Workspace.AllItems())
            if (RelativePathOf(item) is { } path) names[path] = item.Name;
        foreach (var env in Workspace.Environments)
            if (RelativePathOf(env) is { } path) names[path] = env.Name;
        foreach (var monitor in Workspace.Monitors)
            if (monitor.Path.Length > 0) names[Relative(monitor.Path)] = monitor.Name;
        return path => names.GetValueOrDefault(path.Replace('\\', '/'));
    }

    void ShowChanges(ChangesViewModel vm)
    {
        Ui.Show(vm);
        _ = vm.LoadAsync();
    }

    ChangesViewModel? _uncommitted;

    /// <summary>The Uncommitted changes window with its commit area (one per workspace: shown again it comes forward). While open it
    /// reloads after every <see cref="WorkingTreeChanged"/>. <paramref name="select"/>: the file to show (the Source Control pane).</summary>
    public void ShowUncommittedChanges(string? select = null)
    {
        if (Git is null) return;
        if (_uncommitted is { } open)
        {
            if (select is not null && open.Files.FirstOrDefault(f => f.Change.Path == select) is { } file) open.SelectedFile = file;
            Ui.Show(open);
            return;
        }
        var vm = _uncommitted = ChangesViewModel.Uncommitted(this, select);
        void Reload() => _ = vm.LoadAsync();
        WorkingTreeChanged += Reload;
        Ui.Show(vm, () =>
        {
            WorkingTreeChanged -= Reload;
            _uncommitted = null;
        });
        _ = vm.LoadAsync();
    }

    public void ShowCommitChanges(Core.Git.GitCommitInfo commit, string? select = null)
    {
        if (Git is not null) ShowChanges(ChangesViewModel.ForCommit(this, commit, select));
    }

    /// <summary>Compare branches with pickers, starting from the current branch against main.</summary>
    public async Task CompareBranchesAsync()
    {
        if (Git is null) return;
        string current;
        try { current = await RunGitAsync(g => g.CurrentBranch); }
        catch (Exception ex) when (ChangesViewModel.IsGitError(ex)) { SyncStatus = ex.Message; return; }
        var vm = ChangesViewModel.CompareBranches(this, current, "main", pickBranches: true);
        await vm.LoadBranchesAsync(this);
        ShowChanges(vm);
    }

    /// <summary>The item (request, folder, environment) a tab shows, for blame / compare / history.</summary>
    public static object? ItemOf(TabViewModel? tab) => tab switch
    {
        EnvironmentsTabViewModel { Current: PlainVariablesViewModel { Collection: { } c } } => c,
        EnvironmentsTabViewModel e => e.Selected?.Model,
        _ => tab?.Item as TreeItem,
    };

    static string NameOf(object item) => item switch { TreeItem t => t.Name, EnvironmentModel e => e.Name, _ => "" };

    public void ShowBlame(object? item)
    {
        if (Git is null || RelativePathOf(item) is not { } path) return;
        var vm = new BlameViewModel(this, path, NameOf(item!));
        Ui.Show(vm);
        _ = vm.LoadAsync();
    }

    /// <summary>"Compare with…": the file's history, each version diffed against the current file.</summary>
    public async Task CompareWithAsync(object? item)
    {
        if (Git is null || RelativePathOf(item) is not { } path) return;
        var vm = new HistoryViewModel(this, path, item as TreeItem, NameOf(item!)) { AgainstCurrent = true };
        _ = vm.LoadAsync();
        await Ui.ShowDialogAsync(vm);
    }
}
