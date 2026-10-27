using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using PostFree.Core.Storage;
using PostFree.Desktop.Views;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell: workspace switching, recents, theme, and window-level shortcuts.</summary>
public sealed partial class MainViewModel(AppSettings settings, ServerSession session) : ObservableObject
{
    bool _switching;

    public ObservableCollection<string> RecentWorkspaces { get; } = [.. settings.RecentWorkspaces];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWorkspace))]
    public partial WorkspaceViewModel? Workspace { get; set; }

    public bool HasWorkspace => Workspace is not null;
    [ObservableProperty] public partial string? SelectedRecent { get; set; }

    /// <summary>Reopens the most recent workspace that still exists.</summary>
    public void OpenLastWorkspace()
    {
        var last = Environment.GetCommandLineArgs().Skip(1).Where(a => !a.StartsWith("--", StringComparison.Ordinal))
            .Concat(settings.RecentWorkspaces).FirstOrDefault(r => File.Exists(Path.Combine(r, WorkspaceStore.WorkspaceFile)));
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
        var dlg = new OpenFolderDialog { Title = "Choose a folder for the new workspace" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            WorkspaceStore.Create(dlg.FolderName, Path.GetFileName(dlg.FolderName.TrimEnd(Path.DirectorySeparatorChar)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.ErrorAsync(ex.Message);
            return;
        }
        await LoadAsync(dlg.FolderName);
    }

    [RelayCommand]
    async Task OpenWorkspace()
    {
        var dlg = new OpenFolderDialog { Title = "Open a PostFree workspace folder" };
        if (dlg.ShowDialog() != true) return;
        if (!File.Exists(Path.Combine(dlg.FolderName, WorkspaceStore.WorkspaceFile)))
        {
            await Dialogs.ErrorAsync($"\"{dlg.FolderName}\" is not a PostFree workspace (no {WorkspaceStore.WorkspaceFile}). Use \"New workspace\" to create one there.");
            return;
        }
        await LoadAsync(dlg.FolderName);
    }

    /// <summary>"Opening workspace…" overlay while files are read off the UI thread.</summary>
    [ObservableProperty] public partial string? LoadingText { get; private set; }

    /// <summary>Opens a workspace: files are read on the pool, the view-models built here. Unsaved tabs of the previous one stay as session drafts.</summary>
    async Task LoadAsync(string root)
    {
        LoadingText = $"Opening {Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar))}…";
        try
        {
            var loaded = await Task.Run(() => WorkspaceViewModel.Load(root));
            var t = Perf.Now;
            var next = new WorkspaceViewModel(loaded);
            Perf.Log("workspace view-models built", t);
            Workspace?.Close();
            Workspace = next;
            _ = Workspace.AttachGitAsync(session);
            settings.AddRecent(Workspace.Workspace.Root);
            _ = Perf.OnWorkspaceInteractiveAsync(this);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            await Dialogs.ErrorAsync($"Could not open workspace: {ex.Message}");
        }
        finally
        {
            LoadingText = null;
        }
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
    [RelayCommand] void Save() => Workspace?.SelectedTab?.Save();

    /// <summary>Ctrl+Enter.</summary>
    [RelayCommand]
    void Send() => (Workspace?.SelectedTab as RequestTabViewModel)?.ExecutePrimary();

    /// <summary>Window closing: persist everything synchronously.</summary>
    public void Shutdown()
    {
        Workspace?.Close();
        settings.Save();
    }

    [RelayCommand]
    void OpenCookies()
    {
        if (Workspace is null) return;
        new CookieManagerWindow { DataContext = new CookieManagerViewModel(Workspace.Engine.Cookies, Workspace.SaveCookies), Owner = Application.Current.MainWindow }.ShowDialog();
    }

    /// <summary>Without a workspace (welcome screen) this creates one first.</summary>
    [RelayCommand]
    async Task Import()
    {
        if (Workspace is null) await NewWorkspace();
        if (Workspace is not null) await Workspace.ImportAsync();
    }
    [RelayCommand]
    void OpenMocks()
    {
        if (Workspace is null) return;
        var mocks = Workspace.GetMocks();
        HookMocks(mocks);
        MockServerWindow.ShowFor(mocks);
    }

    // ---- Theme ----

    public string ThemeLabel => $"Theme: {settings.Theme} (click for {NextTheme(settings.Theme)})";

    static string NextTheme(string theme) => theme switch { "System" => "Light", "Light" => "Dark", _ => "System" };

    /// <summary>
    /// Before the first window exists, so nothing has to re-style: switches WPF-UI's theme dictionary only if App.xaml merged
    /// another one (applying always replaces it), and takes the system accent color.
    /// </summary>
    public static void ApplyStartupTheme(string theme)
    {
        var target = Explicit(theme) ?? ApplicationThemeManager.GetSystemTheme() switch
        {
            SystemTheme.Dark or SystemTheme.CapturedMotion or SystemTheme.Glow => ApplicationTheme.Dark,
            SystemTheme.HC1 or SystemTheme.HC2 or SystemTheme.HCBlack or SystemTheme.HCWhite => ApplicationTheme.HighContrast,
            _ => ApplicationTheme.Light,
        };
        if (ApplicationThemeManager.GetAppTheme() == target)
            ApplicationAccentColorManager.Apply(ApplicationAccentColorManager.GetColorizationColor(), target);
        else ApplicationThemeManager.Apply(target, WindowBackdropType.Mica);
    }

    /// <summary>Once the window is loaded: follow system theme changes (the theme itself is already applied).</summary>
    public void WatchSystemTheme(Window window)
    {
        if (Explicit(settings.Theme) is null) SystemThemeWatcher.Watch(window, WindowBackdropType.Mica);
    }

    static ApplicationTheme? Explicit(string theme) =>
        Enum.TryParse<ApplicationTheme>(theme, out var t) && t is ApplicationTheme.Light or ApplicationTheme.Dark ? t : null;

    static void ApplyTheme(Window window, string theme)
    {
        if (Explicit(theme) is { } t)
        {
            SystemThemeWatcher.UnWatch(window);
            ApplicationThemeManager.Apply(t, WindowBackdropType.Mica);
        }
        else
        {
            ApplicationThemeManager.ApplySystemTheme();
            SystemThemeWatcher.Watch(window, WindowBackdropType.Mica);
        }
    }

    /// <summary>Cycles System → Light → Dark → System.</summary>
    [RelayCommand]
    void ToggleTheme()
    {
        settings.Theme = NextTheme(settings.Theme);
        if (Application.Current.MainWindow is { } w) ApplyTheme(w, settings.Theme);
        settings.Save();
        OnPropertyChanged(nameof(ThemeLabel));
    }
}
