using System.ComponentModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell side of realtime: one session while signed in with a server-linked workspace open.</summary>
public sealed partial class MainViewModel
{
    bool _realtimeHooked;

    /// <summary>Live session of the open workspace; null when signed out or the workspace isn't linked to the server.</summary>
    [ObservableProperty] public partial RealtimeSession? Realtime { get; private set; }

    partial void OnRealtimeChanged(RealtimeSession? value) => RealtimeSession.Current = value;

    void SwitchRealtime(WorkspaceViewModel? oldValue, WorkspaceViewModel? newValue)
    {
        if (!_realtimeHooked)
        {
            _realtimeHooked = true;
            session.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ServerSession.Me)) UpdateRealtime(); };
            // The process exit closes the socket anyway; leaving first just tells teammates sooner.
            if (Application.Current is { } app) app.Exit += (_, _) => _ = Realtime?.DisposeAsync();
        }
        if (oldValue is not null) oldValue.PropertyChanged -= OnRealtimeWorkspaceChanged;
        if (newValue is not null) newValue.PropertyChanged += OnRealtimeWorkspaceChanged;
        UpdateRealtime();
    }

    // Publishing links the open workspace and then sets HasRemote.
    void OnRealtimeWorkspaceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.HasRemote)) UpdateRealtime();
    }

    void UpdateRealtime()
    {
        var ws = Workspace;
        Guid? id = ws is not null && session.IsSignedIn
            && settings.ServerWorkspaces.TryGetValue(Path.GetFullPath(ws.Workspace.Root), out var linked) ? linked : null;
        if (Realtime is { } current && current.Owner == ws && current.WorkspaceId == id && current.Api == session.Client) return;
        if (Realtime is { } old)
        {
            Realtime = null;
            _ = old.DisposeAsync();
        }
        if (ws is not null && id is { } workspaceId && session.Client is { } client)
            Realtime = new RealtimeSession(ws, client, new Uri(session.ServerUrl.TrimEnd('/') + "/"), workspaceId,
                a => Application.Current?.Dispatcher.InvokeAsync(a));
    }
}
