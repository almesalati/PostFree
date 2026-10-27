using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.Views;
using Wpf.Ui.Controls;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// One entry of the shell's command registry: a menu path ("File/New/HTTP request", "-" as last segment = separator), the command,
/// its shortcut and icon. The menu bar, toolbar dropdowns, command palette and window KeyBindings are all built from this list.
/// </summary>
public sealed record ShellCommand(string Path, ICommand? Command, Shortcut? Shortcut = null, object? Parameter = null, SymbolRegular Icon = SymbolRegular.Empty)
{
    /// <summary>Checkable entries (theme, panels, pin): evaluated when the menu opens.</summary>
    public Func<bool>? IsChecked { get; init; }
    /// <summary>Dynamic submenu (recent workspaces), built when it opens.</summary>
    public Func<IEnumerable<ShellCommand>>? Items { get; init; }
    /// <summary>False for clipboard commands that only make sense with the editor focused.</summary>
    public bool InPalette { get; init; } = true;

    public bool IsSeparator => Command is null && Items is null;
    public string Title => Path[(Path.LastIndexOf('/') + 1)..];
    public string Menu => Path[..Math.Max(0, Path.LastIndexOf('/'))];
    public string Gesture => Shortcut?.Keys ?? "";
    /// <summary>"Title (Ctrl+N)" for tooltips.</summary>
    public string Tip => Shortcut is null ? Title : $"{Title} ({Shortcut.Keys})";
}

/// <summary>Things only the view can do (dock panels, focus, layout), requested by the shell commands.</summary>
public enum ShellViewAction { TogglePanel, ShowSidebar, FocusSidebarSearch, ResetLayout, Pinned, OpenSettings }

/// <summary>Shell commands: the registry, tabs (new/close/reopen/cycle/pin), palette, theme, density and zoom.</summary>
public sealed partial class MainViewModel
{
    const int MaxClosed = 20;

    readonly List<TabViewModel> _mru = [];
    readonly Stack<Guid?> _closed = new(); // item id; null = the environments tab
    List<TabViewModel>? _cycle;
    int _cycleIndex;

    public event Action<ShellViewAction, object?>? ViewAction;

    /// <summary>Set by the dock: is the anchorable with this content id showing?</summary>
    public Func<string, bool>? IsPanelVisible { get; set; }

    public CommandPaletteViewModel Palette => field ??= new(this);

    public IReadOnlyList<ShellCommand> Commands => field ??= BuildCommands();

    /// <summary>Commands with a shortcut, for <see cref="AppShortcuts.Bind"/>.</summary>
    public IEnumerable<(Shortcut, ICommand, object?)> ShortcutCommands =>
        Commands.Where(c => c is { Shortcut: not null, Command: not null }).Select(c => (c.Shortcut!, c.Command!, c.Parameter))
            .DistinctBy(c => c.Item1);

    public ShellCommand Find(string path) => Commands.First(c => c.Path == path);

    List<ShellCommand> BuildCommands()
    {
        ShellCommand Sep(string menu) => new($"{menu}/-", null);
        return
        [
            new("File/New/HTTP request", NewRequestCommand, AppShortcuts.NewRequest, RequestKind.Http, SymbolRegular.Globe24),
            new("File/New/GraphQL request", NewRequestCommand, null, RequestKind.GraphQL, SymbolRegular.DataUsage24),
            new("File/New/WebSocket", NewRequestCommand, null, RequestKind.WebSocket, SymbolRegular.PlugConnected24),
            new("File/New/gRPC request", NewRequestCommand, null, RequestKind.Grpc, SymbolRegular.Flow20),
            Sep("File/New"),
            new("File/New/Collection", NewCollectionCommand, AppShortcuts.NewCollection, null, SymbolRegular.Album24),
            new("File/New/Folder", NewFolderCommand, null, null, SymbolRegular.FolderAdd24),
            new("File/New/Environment", NewEnvironmentCommand, null, null, SymbolRegular.Globe24),
            Sep("File"),
            new("File/New workspace…", NewWorkspaceCommand, null, null, SymbolRegular.FolderAdd24),
            new("File/Open workspace folder…", OpenWorkspaceCommand, null, null, SymbolRegular.FolderOpen24),
            new("File/Open recent", null) { Items = RecentCommands },
            new("File/Server workspaces…", OpenServerWorkspacesCommand, null, null, SymbolRegular.CloudSync24),
            Sep("File"),
            new("File/Import Postman collection or environment…", ImportCommand, null, null, SymbolRegular.ArrowImport24),
            Sep("File"),
            new("File/Save", SaveCommand, AppShortcuts.Save, null, SymbolRegular.Save24),
            new("File/Save all", SaveAllCommand, null, null, SymbolRegular.SaveMultiple24),
            Sep("File"),
            new("File/Close tab", CloseTabCommand, AppShortcuts.CloseTab, null, SymbolRegular.Dismiss24),
            new("File/Close all tabs", CloseAllTabsCommand),
            new("File/Reopen closed tab", ReopenClosedTabCommand, AppShortcuts.ReopenTab, null, SymbolRegular.ArrowUndo24),
            new("File/Next tab", CycleTabCommand, AppShortcuts.NextTab, false) { InPalette = false },
            new("File/Previous tab", CycleTabCommand, AppShortcuts.PreviousTab, true) { InPalette = false },
            Sep("File"),
            new("File/Exit", ExitCommand),

            new("Edit/Undo", ApplicationCommands.Undo, null, null, SymbolRegular.ArrowUndo24) { InPalette = false },
            new("Edit/Redo", ApplicationCommands.Redo, null, null, SymbolRegular.ArrowRedo24) { InPalette = false },
            Sep("Edit"),
            new("Edit/Cut", ApplicationCommands.Cut, null, null, SymbolRegular.Cut24) { InPalette = false },
            new("Edit/Copy", ApplicationCommands.Copy, null, null, SymbolRegular.Copy24) { InPalette = false },
            new("Edit/Paste", ApplicationCommands.Paste, null, null, SymbolRegular.ClipboardPaste24) { InPalette = false },
            new("Edit/Select all", ApplicationCommands.SelectAll) { InPalette = false },
            Sep("Edit"),
            new("Edit/Find in sidebar", FocusSidebarSearchCommand, AppShortcuts.FocusSidebarSearch, null, SymbolRegular.Search24),

            new("View/Command palette…", OpenPaletteCommand, AppShortcuts.CommandPalette, PaletteMode.Commands, SymbolRegular.Code24),
            new("View/Quick open…", OpenPaletteCommand, AppShortcuts.QuickOpen, PaletteMode.Requests, SymbolRegular.Search24),
            Sep("View"),
            new("View/Panels/Sidebar", TogglePanelCommand, AppShortcuts.ToggleSidebar, DockShell.SidebarId, SymbolRegular.PanelLeft24)
                { IsChecked = () => IsPanelVisible?.Invoke(DockShell.SidebarId) == true },
            new("View/Panels/Console", TogglePanelCommand, null, DockShell.ConsoleId, SymbolRegular.WindowConsole20)
                { IsChecked = () => IsPanelVisible?.Invoke(DockShell.ConsoleId) == true },
            new("View/Theme/System", SetThemeCommand, null, "System") { IsChecked = () => settings.Theme == "System" },
            new("View/Theme/Light", SetThemeCommand, null, "Light") { IsChecked = () => settings.Theme == "Light" },
            new("View/Theme/Dark", SetThemeCommand, null, "Dark") { IsChecked = () => settings.Theme == "Dark" },
            // NOTE: density is session-only until the app-wide density API is in this tree; at merge these two become
            // new("View/Density/Compact", Themes.ThemeResources.SetDensityCommand, null, Themes.Density.Compact) { IsChecked = () => Themes.ThemeResources.Density == Themes.Density.Compact },
            // new("View/Density/Comfortable", Themes.ThemeResources.SetDensityCommand, null, Themes.Density.Comfortable) { IsChecked = () => Themes.ThemeResources.Density == Themes.Density.Comfortable },
            // and the Density property / SetDensity command below go away.
            new("View/Density/Compact", SetDensityCommand, null, "Compact") { IsChecked = () => Density == "Compact" },
            new("View/Density/Comfortable", SetDensityCommand, null, "Comfortable") { IsChecked = () => Density == "Comfortable" },
            Sep("View"),
            new("View/Zoom in", ZoomStepCommand, AppShortcuts.ZoomIn, 1, SymbolRegular.ZoomIn24),
            new("View/Zoom out", ZoomStepCommand, AppShortcuts.ZoomOut, -1, SymbolRegular.ZoomOut24),
            new("View/Reset zoom", ZoomStepCommand, AppShortcuts.ZoomReset, 0),
            Sep("View"),
            new("View/Reset layout", ResetLayoutCommand, null, null, SymbolRegular.ArrowCounterclockwise24),

            new("Request/Send", SendCommand, AppShortcuts.Send, null, SymbolRegular.Send24),
            Sep("Request"),
            new("Request/Duplicate", DuplicateTabCommand, null, null, SymbolRegular.DocumentCopy24),
            new("Request/Copy URL", CopyUrlCommand, null, null, SymbolRegular.Link24),
            new("Request/Reveal in sidebar", RevealInSidebarCommand, null, null, SymbolRegular.PanelLeft24),
            new("Request/Pin tab", TogglePinCommand, null, null, SymbolRegular.Pin24) { IsChecked = () => Workspace?.SelectedTab?.IsPinned == true },
            new("Request/Go to tab 1…9", GoToTabCommand, AppShortcuts.GoToTab, 1) { InPalette = false },
            Sep("Request"),
            new("Request/Run collection…", RunCollectionCommand, null, null, SymbolRegular.Play24),
            new("Request/Request history…", ItemHistoryCommand, null, null, SymbolRegular.History24),

            new("Workspace/Switch environment…", OpenPaletteCommand, AppShortcuts.SwitchEnvironment, PaletteMode.Environments, SymbolRegular.Globe24),
            new("Workspace/Environments", OpenEnvironmentsCommand, null, null, SymbolRegular.Globe24),
            new("Workspace/Cookies…", OpenCookiesCommand, null, null, SymbolRegular.Cookies24),
            new("Workspace/Mocks…", OpenMocksCommand, null, null, SymbolRegular.Server24),
            new("Workspace/Monitors…", OpenMonitorsCommand, null, null, SymbolRegular.Pulse24),
            Sep("Workspace"),
            new("Workspace/Sync", SyncNowCommand, AppShortcuts.Sync, null, SymbolRegular.ArrowSync24),
            new("Workspace/History…", ShowWorkspaceHistoryCommand, null, null, SymbolRegular.History24),
            new("Workspace/Server workspaces…", OpenServerWorkspacesCommand, null, null, SymbolRegular.CloudSync24),
            Sep("Workspace"),
            new("Workspace/Sign in…", SignInCommand, null, null, SymbolRegular.Person24),
            new("Workspace/Sign out", SignOutCommand, null, null, SymbolRegular.SignOut24),

            new("Help/Keyboard shortcuts", ShowCheatSheetCommand, AppShortcuts.CheatSheet, null, SymbolRegular.Keyboard24),
            new("Help/Settings", OpenSettingsCommand, AppShortcuts.Settings, null, SymbolRegular.Settings24),
            Sep("Help"),
            new("Help/About PostFree", AboutCommand, null, null, SymbolRegular.Info24),
        ];
    }

    IEnumerable<ShellCommand> RecentCommands() =>
        RecentWorkspaces.Select(r => new ShellCommand($"File/Open recent/{r}", OpenRecentCommand, null, r));

    // ---- New ----

    /// <summary>Where "new" goes: the selected tree folder (or the request's folder), else the active tab's folder, else the first collection.</summary>
    Folder? TargetFolder()
    {
        if (Workspace is not { } ws) return null;
        var selected = ws.Roots.SelectMany(r => r.SelfAndDescendants()).FirstOrDefault(n => n.IsSelected)?.Item
                       ?? ws.SelectedTab?.Item as TreeItem;
        return selected as Folder ?? selected?.Parent ?? ws.Workspace.Collections.FirstOrDefault();
    }

    [RelayCommand]
    void NewRequest(RequestKind kind)
    {
        if (Workspace is not { } ws) return;
        if (TargetFolder() is null) ws.NewCollection();
        if (TargetFolder() is { } folder) ws.NewRequest(folder, kind);
    }

    [RelayCommand]
    void NewFolder()
    {
        if (Workspace is not { } ws) return;
        if (TargetFolder() is { } folder) ws.NewFolder(folder);
        else ws.NewCollection();
    }

    [RelayCommand]
    void NewEnvironment()
    {
        if (Workspace is not { } ws) return;
        ws.OpenEnvironments();
        (ws.SelectedTab as EnvironmentsTabViewModel)?.CreateCommand.Execute(null);
    }

    [RelayCommand] Task OpenRecent(string root) => LoadAsync(root);

    // ---- Tabs ----

    [RelayCommand]
    void SaveAll()
    {
        foreach (var tab in Workspace?.Tabs.Where(t => t.IsDirty).ToList() ?? []) tab.Save();
    }

    [RelayCommand]
    async Task CloseTab()
    {
        if (Workspace is { SelectedTab: { } tab } ws) await ws.CloseTabAsync(tab);
    }

    [RelayCommand] Task CloseAllTabs() => CloseTabsAsync(Workspace?.Tabs.Where(t => !t.IsPinned) ?? []);

    /// <summary>Closes each tab in turn (unsaved ones ask); stops at the first Cancel.</summary>
    public async Task CloseTabsAsync(IEnumerable<TabViewModel> tabs)
    {
        if (Workspace is not { } ws) return;
        foreach (var tab in tabs.ToList())
        {
            await ws.CloseTabAsync(tab);
            if (ws.Tabs.Contains(tab)) return;
        }
    }

    [RelayCommand]
    void ReopenClosedTab()
    {
        if (Workspace is not { } ws) return;
        while (_closed.TryPop(out var id))
        {
            if (id is null) { ws.OpenEnvironments(); return; }
            if (ws.FindItem(id.Value) is { } item && ws.Tabs.All(t => t.Item != item)) { ws.Open(item); return; }
        }
    }

    /// <summary>Ctrl+Tab / Ctrl+Shift+Tab: steps through tabs in most-recently-used order while Ctrl is held (<see cref="EndTabCycle"/> on release).</summary>
    [RelayCommand]
    void CycleTab(bool back)
    {
        if (Workspace is not { } ws || ws.Tabs.Count < 2) return;
        if (_cycle is null)
        {
            _cycle = [.. _mru.Where(ws.Tabs.Contains), .. ws.Tabs.Where(t => !_mru.Contains(t))];
            _cycleIndex = Math.Max(0, _cycle.IndexOf(ws.SelectedTab!));
        }
        _cycleIndex = (_cycleIndex + (back ? -1 : 1) + _cycle.Count) % _cycle.Count;
        ws.SelectedTab = _cycle[_cycleIndex];
    }

    public void EndTabCycle()
    {
        if (_cycle is null) return;
        _cycle = null;
        Touch(Workspace?.SelectedTab);
    }

    /// <summary>Ctrl+1…8: that tab; Ctrl+9: the last one.</summary>
    [RelayCommand]
    void GoToTab(int number)
    {
        if (Workspace is not { Tabs.Count: > 0 } ws) return;
        ws.SelectedTab = ws.Tabs[number >= 9 ? ws.Tabs.Count - 1 : Math.Min(number, ws.Tabs.Count) - 1];
    }

    TabViewModel? TabOrSelected(TabViewModel? tab) => tab ?? Workspace?.SelectedTab;

    [RelayCommand]
    void TogglePin(TabViewModel? tab)
    {
        if (TabOrSelected(tab) is not { } t) return;
        t.IsPinned = !t.IsPinned;
        ViewAction?.Invoke(ShellViewAction.Pinned, t);
    }

    /// <summary>Duplicates the saved item behind the tab and opens the copy.</summary>
    [RelayCommand]
    void DuplicateTab(TabViewModel? tab)
    {
        if (Workspace is not { } ws || TabOrSelected(tab)?.Item is not TreeItem item) return;
        var before = ws.Workspace.AllItems().Select(i => i.Id).ToHashSet();
        ws.Duplicate(item);
        if (ws.Workspace.AllItems().FirstOrDefault(i => !before.Contains(i.Id) && i.GetType() == item.GetType()) is { } copy) ws.Open(copy);
    }

    [RelayCommand]
    void CopyUrl(TabViewModel? tab)
    {
        if (TabOrSelected(tab) is RequestTabViewModel { Url.Length: > 0 } r) Clipboard.SetText(r.Url);
    }

    [RelayCommand]
    void RevealInSidebar(TabViewModel? tab)
    {
        if (Workspace is not { } ws || TabOrSelected(tab)?.Item is not TreeItem item) return;
        ws.RebuildTree(item);
        if (ws.FindNode(item) is { } node) node.IsSelected = true;
        ViewAction?.Invoke(ShellViewAction.ShowSidebar, null);
    }

    [RelayCommand]
    void RunCollection()
    {
        if (Workspace is { } ws && TargetFolder() is { } folder) CollectionRunnerWindow.Open(ws, folder.Collection);
    }

    [RelayCommand]
    void ItemHistory()
    {
        if (Workspace?.SelectedTab?.Item is TreeItem item) Workspace.ShowHistory(item);
    }

    [RelayCommand]
    void SyncNow()
    {
        if (Workspace?.SyncCommand is { } sync && sync.CanExecute(null)) sync.Execute(null);
    }

    [RelayCommand] void Exit() => Application.Current.MainWindow?.Close();

    /// <summary>Keeps the MRU order and the reopen stack in step with the workspace's tabs.</summary>
    void TrackTabs(WorkspaceViewModel? oldValue, WorkspaceViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.Tabs.CollectionChanged -= OnTabsChanged;
            oldValue.PropertyChanged -= OnWorkspaceProperty;
        }
        _mru.Clear();
        _closed.Clear();
        _cycle = null;
        if (newValue is null) return;
        newValue.Tabs.CollectionChanged += OnTabsChanged;
        newValue.PropertyChanged += OnWorkspaceProperty;
        Touch(newValue.SelectedTab);
    }

    void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (TabViewModel tab in e.OldItems ?? Array.Empty<TabViewModel>())
        {
            _mru.Remove(tab);
            if (e.Action != NotifyCollectionChangedAction.Remove) continue;
            _closed.Push(tab is EnvironmentsTabViewModel ? null : (tab.Item as TreeItem)?.Id ?? Guid.Empty);
            if (_closed.Count > MaxClosed) { var keep = _closed.Take(MaxClosed).Reverse().ToList(); _closed.Clear(); keep.ForEach(_closed.Push); }
        }
    }

    void OnWorkspaceProperty(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.SelectedTab) && _cycle is null) Touch(Workspace?.SelectedTab);
        OnWorkspaceStatusChanged(e.PropertyName);
    }

    void Touch(TabViewModel? tab)
    {
        if (tab is null) return;
        _mru.Remove(tab);
        _mru.Insert(0, tab);
    }

    /// <summary>Open tabs, most recently used first (quick open lists them before the rest).</summary>
    public IReadOnlyList<TabViewModel> RecentTabs => _mru;

    // ---- Palette, panels, cheat sheet ----

    [RelayCommand]
    void OpenPalette(PaletteMode mode) => Palette.Open(mode);

    [RelayCommand] void TogglePanel(string id) => ViewAction?.Invoke(ShellViewAction.TogglePanel, id);
    [RelayCommand] void FocusSidebarSearch() => ViewAction?.Invoke(ShellViewAction.FocusSidebarSearch, null);
    [RelayCommand] void ResetLayout() => ViewAction?.Invoke(ShellViewAction.ResetLayout, null);
    [RelayCommand] void OpenSettings() => ViewAction?.Invoke(ShellViewAction.OpenSettings, null);
    [RelayCommand] void ShowCheatSheet() => ShellCheatSheetWindow.ShowSingle();

    [RelayCommand]
    async Task About()
    {
        var version = typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "";
        await new Wpf.Ui.Controls.MessageBox
        {
            Title = "About PostFree",
            Content = $"PostFree {version}\nOffline-first API client: collections in git, optional collaboration server.",
            CloseButtonText = "OK",
            Owner = Application.Current.MainWindow,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        }.ShowDialogAsync();
    }

    // ---- Theme, density, zoom ----

    public string Theme => settings.Theme;

    [RelayCommand]
    void SetTheme(string theme)
    {
        settings.Theme = theme;
        if (Application.Current.MainWindow is { } w) ApplyTheme(w, theme);
        settings.Save();
        OnPropertyChanged(nameof(ThemeLabel));
        OnPropertyChanged(nameof(Theme));
    }

    /// <summary>"Compact" or "Comfortable" (see the NOTE on the View/Density registry entries).</summary>
    [ObservableProperty] public partial string Density { get; private set; } = "Compact";

    [RelayCommand] void SetDensity(string density) => Density = density;

    /// <summary>UI scale (LayoutTransform on the window content), 0.7 to 2.</summary>
    [ObservableProperty] public partial double Zoom { get; private set; } = 1;

    /// <summary>+1 in, -1 out, 0 reset.</summary>
    [RelayCommand]
    void ZoomStep(int step) => Zoom = step == 0 ? 1 : Math.Clamp(Math.Round(Zoom + step * 0.1, 1), 0.7, 2);
}
