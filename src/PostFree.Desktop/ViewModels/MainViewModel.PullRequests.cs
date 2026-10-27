using System.IO;
using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell side of branches and pull requests: picks the workspace's source (server or local) and opens the views.</summary>
public sealed partial class MainViewModel
{
    PullRequestsViewModel? _pullRequests;

    /// <summary>
    /// After the workspace, the account or the realtime session changed: a server-linked workspace gets the server's pull requests
    /// (none while signed out), any other the local store.
    /// </summary>
    void UpdatePullRequestSource()
    {
        if (Workspace is not { } ws) return;
        var linked = settings.ServerWorkspaces.ContainsKey(Path.GetFullPath(ws.Workspace.Root));
        IPullRequestSource? next = Realtime is { } realtime
            ? ws.PullRequests is ServerPullRequestSource s && s.Realtime == realtime ? s : new ServerPullRequestSource(ws, realtime, session)
            : linked ? null
            : ws.PullRequests as LocalPullRequestSource ?? new LocalPullRequestSource(ws, settings);
        if (ReferenceEquals(next, ws.PullRequests)) return;
        (ws.PullRequests as IDisposable)?.Dispose();
        ws.PullRequests = next;
        ClosePullRequests();
    }

    void ClosePullRequests()
    {
        if (_pullRequests is not { } open) return;
        _pullRequests = null;
        open.Dispose();
        Ui.Close(open);
    }

    async Task<PullRequestsViewModel?> ShowPullRequestsAsync()
    {
        if (Workspace is null) return null;
        if (Workspace.PullRequests is not { } source)
        {
            await Ui.AlertAsync("Pull requests", "Sign in to see the pull requests of this server workspace.");
            return null;
        }
        if (_pullRequests is null)
        {
            var vm = _pullRequests = new PullRequestsViewModel(source);
            _ = vm.RefreshCommand.ExecuteAsync(null);
            Ui.Show(vm, () =>
            {
                vm.Dispose();
                if (_pullRequests == vm) _pullRequests = null;
            });
        }
        else Ui.Show(_pullRequests);
        return _pullRequests;
    }

    [RelayCommand] Task OpenPullRequests() => ShowPullRequestsAsync();

    [RelayCommand]
    async Task NewPullRequest()
    {
        if (await ShowPullRequestsAsync() is { } vm) await vm.NewCommand.ExecuteAsync(null);
    }

    /// <summary>Opens the status bar's branch picker (searching; <c>true</c>: on New branch).</summary>
    [RelayCommand] void SwitchBranch() => ViewAction?.Invoke(ShellViewAction.BranchPicker, false);

    [RelayCommand] void NewBranch() => ViewAction?.Invoke(ShellViewAction.BranchPicker, true);
}
