using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell side of collaboration: account, server workspaces, auto-sync, workspace history.</summary>
public sealed partial class MainViewModel
{
    static readonly TimeSpan AutoSyncInterval = TimeSpan.FromSeconds(60);

    DispatcherTimer? _autoSync;

    public ServerSession Session => session;

    /// <summary>Resumes the saved session in the background and starts auto-sync. Never blocks or throws.</summary>
    public async Task StartServerAsync()
    {
        HookSession();
        _autoSync = new DispatcherTimer { Interval = AutoSyncInterval };
        _autoSync.Tick += async (_, _) => await AutoSyncAsync();
        _autoSync.Start();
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
        var vm = new ServerSignInViewModel(session);
        var window = new ServerSignInWindow { DataContext = vm, Owner = Application.Current.MainWindow };
        vm.CloseRequested += window.Close;
        window.ShowDialog();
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
        var window = new ServerWorkspacesWindow { DataContext = vm, Owner = Application.Current.MainWindow };
        vm.CloseRequested += window.Close;
        _ = vm.RefreshCommand.ExecuteAsync(null);
        window.ShowDialog();
    }

    [RelayCommand]
    void ShowWorkspaceHistory() => Workspace?.ShowHistory(null);
}
