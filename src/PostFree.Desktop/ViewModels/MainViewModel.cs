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
        var last = settings.RecentWorkspaces.FirstOrDefault(r => File.Exists(Path.Combine(r, WorkspaceStore.WorkspaceFile)));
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

    async Task LoadAsync(string root)
    {
        if (Workspace?.Tabs.Any(t => t.IsDirty) == true
            && !await Dialogs.ConfirmAsync("Unsaved changes", "Switching workspaces discards unsaved changes in open tabs.", "Discard"))
        {
            SyncRecentSelection();
            return;
        }
        try
        {
            var next = new WorkspaceViewModel(new WorkspaceStore(root).Load());
            Workspace?.Close();
            Workspace = next;
            _ = Workspace.AttachGitAsync(session);
            settings.AddRecent(Workspace.Workspace.Root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            await Dialogs.ErrorAsync($"Could not open workspace: {ex.Message}");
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

    [RelayCommand]
    void Send()
    {
        if (Workspace?.SelectedTab is RequestTabViewModel tab) tab.SendCommand.Execute(null);
    }

    [RelayCommand]
    void OpenCookies()
    {
        if (Workspace is null) return;
        new CookieManagerWindow { DataContext = new CookieManagerViewModel(Workspace.Engine.Cookies, Workspace.SaveCookies), Owner = Application.Current.MainWindow }.ShowDialog();
    }

    [RelayCommand] async Task Import() { if (Workspace is not null) await Workspace.ImportAsync(); }
    [RelayCommand] void OpenMocks() { if (Workspace is not null) MockServerWindow.ShowFor(Workspace.GetMocks()); }

    // ---- Theme ----

    public void ApplyStartupTheme(Window window)
    {
        if (Enum.TryParse<ApplicationTheme>(settings.Theme, out var theme) && theme is ApplicationTheme.Light or ApplicationTheme.Dark)
            ApplicationThemeManager.Apply(theme, WindowBackdropType.Mica);
        else
        {
            ApplicationThemeManager.ApplySystemTheme();
            SystemThemeWatcher.Watch(window, WindowBackdropType.Mica);
        }
    }

    [RelayCommand]
    void ToggleTheme()
    {
        var next = ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark ? ApplicationTheme.Light : ApplicationTheme.Dark;
        if (Application.Current.MainWindow is { } w) SystemThemeWatcher.UnWatch(w);
        ApplicationThemeManager.Apply(next, WindowBackdropType.Mica);
        settings.Theme = next.ToString();
        settings.Save();
    }
}
