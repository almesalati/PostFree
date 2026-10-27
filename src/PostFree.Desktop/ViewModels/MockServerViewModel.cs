using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Mocks;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>Serves one collection's saved examples on localhost. Lives as long as the workspace, so the server survives closing the dialog.</summary>
public sealed partial class MockServerViewModel : ObservableObject, IRecipient<WorkspaceChanged>
{
    readonly WorkspaceViewModel owner;
    LocalMockServer? _server;

    public MockServerViewModel(WorkspaceViewModel owner)
    {
        this.owner = owner;
        WeakReferenceMessenger.Default.Register(this);
    }

    /// <summary>Rebuild the matcher only when the served collection changed (it's precomputed, so reuse it otherwise).</summary>
    public void Receive(WorkspaceChanged m)
    {
        if (m.Workspace != owner || Collection is null) return;
        if (m.Kind == ChangeKind.Deleted && m.Item == Collection) { Stop(); Collection = null; return; }
        if (m.Kind == ChangeKind.Reloaded || (m.Item is TreeItem t && t.Collection == Collection)) Refresh();
    }

    /// <summary>Snapshot of the workspace's collections; refreshed each time the dialog opens.</summary>
    [ObservableProperty] public partial IReadOnlyList<Folder> Collections { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    public partial Folder? Collection { get; set; }

    [ObservableProperty] public partial int Port { get; set; } = 4010;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Url), nameof(Status), nameof(CanEdit))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(CopyUrlCommand))]
    public partial bool IsRunning { get; private set; }

    public bool CanEdit => !IsRunning;

    public string Url => _server?.BaseUrl ?? "";
    public string Status => IsRunning ? $"Serving \"{Collection?.Name}\"" : "Stopped";

    /// <summary>Shows the dialog modally with a fresh snapshot of the collections.</summary>
    public async Task ShowAsync()
    {
        Collections = [.. owner.Workspace.Collections];
        if (Collection is null || !Collections.Contains(Collection)) Collection = Collections.FirstOrDefault();
        await Ui.ShowDialogAsync(this);
    }

    /// <summary>Rebuilds the matcher from the (saved) collection model so newly saved examples are served.</summary>
    public void Refresh()
    {
        if (_server is not null && Collection is not null) _server.Matcher = new MockMatcher(Collection);
    }

    bool CanStart => !IsRunning && Collection is not null;

    [RelayCommand(CanExecute = nameof(CanStart))]
    async Task Start()
    {
        if (Collection is null) return;
        var server = new LocalMockServer(new MockMatcher(Collection), Port);
        try
        {
            server.Start();
        }
        catch (Exception ex) when (ex is HttpListenerException or ArgumentException)
        {
            await Ui.AlertAsync("PostFree", $"Could not start the mock server on port {Port}: {ex.Message}");
            return;
        }
        _server = server;
        IsRunning = true;
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Stop()
    {
        _server?.Stop();
        _server = null;
        IsRunning = false;
    }

    partial void OnCollectionChanged(Folder? value) => Refresh();

    [RelayCommand(CanExecute = nameof(IsRunning))]
    Task CopyUrl() => Ui.CopyTextAsync(Url);
}
