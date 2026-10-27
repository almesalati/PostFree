using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell side of collaboration: account, server workspaces, auto-sync, workspace history.</summary>
public sealed partial class MainViewModel
{
    static readonly TimeSpan AutoSyncInterval = TimeSpan.FromSeconds(60);

    IDisposable? _autoSync;

    public ServerSession Session => session;

    /// <summary>Resumes the saved session in the background and starts auto-sync. Never blocks or throws.</summary>
    public async Task StartServerAsync()
    {
        HookSession();
        _autoSync = Ui.StartTimer(AutoSyncInterval, () => _ = AutoSyncAsync());
        await session.StartAsync();
    }

    async Task AutoSyncAsync()
    {
        if (!session.IsSignedIn || Workspace is not { HasRemote: true, IsSyncing: false } ws) return;
        if (session.IsOnline || await session.EnsureOnlineAsync()) await ws.SyncCoreAsync(quiet: true);
    }

    internal Task OpenWorkspaceAsync(string root) => LoadAsync(root);

    [RelayCommand]
    async Task SignIn()
    {
        await Ui.ShowDialogAsync(new ServerSignInViewModel(session));
        if (session.IsSignedIn && Workspace is { HasRemote: true } ws) await ws.SyncCoreAsync(quiet: true);
    }

    [RelayCommand]
    void SignOut() => session.SignOut();

    [RelayCommand]
    async Task OpenServerWorkspaces()
    {
        if (!session.IsSignedIn) await SignIn();
        if (!session.IsSignedIn) return;
        var vm = new ServerWorkspacesViewModel(this, session, settings);
        _ = vm.RefreshCommand.ExecuteAsync(null);
        await Ui.ShowDialogAsync(vm);
    }

    [RelayCommand]
    Task ShowWorkspaceHistory() => Workspace?.ShowHistoryAsync(null) ?? Task.CompletedTask;
}
