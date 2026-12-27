using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell: workspace switching, recents, theme, and window-level shortcuts.</summary>
public sealed partial class MainViewModel(AppSettings settings, ServerSession session) : ObservableObject
{
    bool _switching;
    (string Root, Task Done)? _closing; // the last workspace closed: its exit commit and lock release

    public ObservableCollection<string> RecentWorkspaces { get; } = [.. settings.RecentWorkspaces];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWorkspace))]
    [NotifyPropertyChangedFor(nameof(ShowWorkspacesHome))]
    public partial WorkspaceViewModel? Workspace { get; set; }

    public bool HasWorkspace => Workspace is not null;

    /// <summary>The workspaces home is shown over the open workspace (File > All workspaces).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWorkspacesHome))]
    public partial bool ShowWorkspaces { get; set; }

    /// <summary>The workspaces home is the page: no workspace is open, or the user asked for it.</summary>
    public bool ShowWorkspacesHome => !HasWorkspace || ShowWorkspaces;

    public WorkspacesHomeViewModel WorkspacesHome => field ??= new(this, settings);

    [RelayCommand]
    void OpenWorkspacesHome()
    {
        ShowWorkspaces = true;
        _ = WorkspacesHome.RefreshAsync();
    }

    /// <summary>Back from the workspaces home to the open workspace.</summary>
    [RelayCommand] void CloseWorkspacesHome() => ShowWorkspaces = false;

    /// <summary>A workspaces-home card: opens that workspace (or returns to it) on its collections home.</summary>
    public async Task OpenWorkspaceHomeAsync(string root)
    {
        if (Workspace is not { } current || !SameRoot(current.Workspace.Root, root)) await LoadAsync(root);
        if (Workspace is { } ws && SameRoot(ws.Workspace.Root, root))
        {
            ws.OpenHome();
            ShowWorkspaces = false;
        }
    }
    [ObservableProperty] public partial string? SelectedRecent { get; set; }

    /// <summary>At startup: the workspace given on the command line, else the most recent one that still exists (<see cref="Preferences.ReopenLastWorkspace"/>).</summary>
    public void OpenLastWorkspace()
    {
        var last = PluginService.PositionalArguments(Environment.GetCommandLineArgs()[1..])
            .Concat(settings.Preferences.ReopenLastWorkspace ? settings.RecentWorkspaces : []).FirstOrDefault(r => File.Exists(Path.Combine(r, WorkspaceStore.WorkspaceFile)));
        if (last is not null) _ = LoadAsync(last);
    }

    partial void OnSelectedRecentChanged(string? value)
    {
        if (!_switching && value is not null && !string.Equals(value, Workspace?.Workspace.Root, StringComparison.OrdinalIgnoreCase))
            _ = LoadAsync(value);
    }

    [RelayCommand]
    async Task NewWorkspace()
    {
        if (await Ui.PickFolderAsync("Choose a folder for the new workspace") is not { } folder) return;
        try
        {
            WorkspaceStore.Create(folder, Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Ui.AlertAsync("PostFree", ex.Message);
            return;
        }
        await LoadAsync(folder);
    }

    [RelayCommand]
    async Task OpenWorkspace()
    {
        if (await Ui.PickFolderAsync("Open a PostFree workspace folder") is not { } folder) return;
        if (!File.Exists(Path.Combine(folder, WorkspaceStore.WorkspaceFile)))
        {
            await Ui.AlertAsync("PostFree", $"\"{folder}\" is not a PostFree workspace (no {WorkspaceStore.WorkspaceFile}). Use \"New workspace\" to create one there.");
            return;
        }
        await LoadAsync(folder);
    }

    /// <summary>"Opening workspace…" overlay while files are read off the UI thread.</summary>
    [ObservableProperty] public partial string? LoadingText { get; private set; }

    static bool SameRoot(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Opens a workspace: files are read and the workspace lock taken on the pool, the view-models built here. Unsaved tabs of the
    /// previous one stay as session drafts. A workspace open in this or another window (or the other app) is not opened again.
    /// </summary>
    async Task LoadAsync(string root)
    {
        var name = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar));
        if (Workspace is { } current && SameRoot(current.Workspace.Root, root))
        {
            await Ui.AlertAsync("PostFree", $"\"{name}\" is already open.");
            return;
        }
        LoadingText = $"Opening {name}…";
        IDisposable? openLock = null;
        try
        {
            // Switching back right away: the previous close may still be committing and holding the lock.
            if (_closing is { } closing && SameRoot(closing.Root, root)) await closing.Done;
            (var loaded, openLock) = await Task.Run(() => (WorkspaceViewModel.Load(root), WorkspaceLock.TryAcquire(root)));
            if (openLock is null)
            {
                LoadingText = null;
                await Ui.AlertAsync("PostFree", $"\"{name}\" is open in another window.");
                return;
            }
            var t = Perf.Now;
            var next = new WorkspaceViewModel(loaded) { OpenLock = openLock };
            openLock = null;
            if (next.Tabs.Count == 0) next.OpenHome(); // nothing restored: the home page, not an empty document area
            Perf.Log("workspace view-models built", t);
            await Ui.YieldAsync(); // building and binding are each a UI-thread step of their own
            if (Workspace is { } previous) _closing = (previous.Workspace.Root, previous.CloseAsync());
            Workspace = next;
            ShowWorkspaces = false;
            _ = Workspace.AttachGitAsync(session);
            settings.AddRecent(Workspace.Workspace.Root);
            _ = Perf.OnWorkspaceInteractiveAsync(this);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            await Ui.AlertAsync("PostFree", $"Could not open workspace: {ex.Message}");
        }
        finally
        {
            openLock?.Dispose();
            LoadingText = null;
        }
        RefreshRecents();
    }

    /// <summary>Recent workspaces (menu, picker) from the settings again.</summary>
    internal void RefreshRecents()
    {
        RecentWorkspaces.Clear();
        foreach (var r in settings.RecentWorkspaces) RecentWorkspaces.Add(r);
        SyncRecentSelection();
    }

    void SyncRecentSelection()
    {
        _switching = true;
        SelectedRecent = RecentWorkspaces.FirstOrDefault(r => string.Equals(r, Workspace?.Workspace.Root, StringComparison.OrdinalIgnoreCase));
        _switching = false;
    }

    [RelayCommand] void NewCollection() => Workspace?.NewCollection();
    [RelayCommand] void OpenEnvironments() => Workspace?.OpenEnvironments();
    [RelayCommand] void OpenHome() => Workspace?.OpenHome();
    [RelayCommand] Task AddSamples() => Workspace?.AddSamplesAsync() ?? Task.CompletedTask;
    [RelayCommand] void Save() => Workspace?.SelectedTab?.Save();

    /// <summary>Ctrl+Enter.</summary>
    [RelayCommand]
    void Send() => (Workspace?.SelectedTab as RequestTabViewModel)?.ExecutePrimary();

    /// <summary>Window closing: persist everything synchronously.</summary>
    public void Shutdown()
    {
        Workspace?.Close();
        Workspace?.FlushLocalNow();
        PluginService.Current?.Runtime.NotifyShutdown(); // an activation cut short by exiting is not a crash
        settings.Flush(); // the process ends next: wait for the write
    }

    [RelayCommand]
    async Task OpenCookies()
    {
        if (Workspace is null) return;
        await Ui.ShowDialogAsync(new CookieManagerViewModel(Workspace.Engine.Cookies, Workspace.SaveCookies));
    }

    /// <summary>Without a workspace (welcome screen) this creates one first.</summary>
    [RelayCommand]
    async Task Import()
    {
        if (Workspace is null) await NewWorkspace();
        if (Workspace is not null) await Workspace.ImportAsync();
    }
    [RelayCommand]
    async Task OpenMocks()
    {
        if (Workspace is null) return;
        var mocks = Workspace.GetMocks();
        HookMocks(mocks);
        await mocks.ShowAsync();
    }

    // ---- Theme ----

    public string ThemeLabel => $"Theme: {settings.Theme} (click for {NextTheme(settings.Theme)})";

    static string NextTheme(string theme) => theme switch { "System" => "Light", "Light" => "Dark", _ => "System" };

    /// <summary>Cycles System → Light → Dark → System.</summary>
    [RelayCommand]
    void ToggleTheme()
    {
        settings.Theme = NextTheme(settings.Theme);
        Ui.ApplyTheme(settings.Theme);
        settings.Save();
        OnPropertyChanged(nameof(ThemeLabel));
    }
}
