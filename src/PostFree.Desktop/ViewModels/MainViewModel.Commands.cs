using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;
using PostFree.Desktop.Shortcuts;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// One entry of the shell's command registry: a menu path ("File/New/HTTP request", "-" as last segment = separator), the command,
/// its shortcut and icon (a Fluent System Icons name such as "Globe24"; each app maps it to its icon control). The menu bar, toolbar dropdowns, command palette and window KeyBindings are all built from this list.
/// </summary>
public sealed record ShellCommand(string Path, ICommand? Command, Shortcut? Shortcut = null, object? Parameter = null, string? Icon = null)
{
    /// <summary>Checkable entries (theme, panels, pin): evaluated when the menu opens.</summary>
    public Func<bool>? IsChecked { get; init; }
    /// <summary>Dynamic submenu (recent workspaces), built when it opens.</summary>
    public Func<IEnumerable<ShellCommand>>? Items { get; init; }
    /// <summary>False for clipboard commands that only make sense with the editor focused.</summary>
    public bool InPalette { get; init; } = true;
    /// <summary>False for palette-only entries (each developer tool).</summary>
    public bool InMenu { get; init; } = true;
    /// <summary>Role-gated entries (server administration): evaluated when the menu or palette opens; null = always shown.</summary>
    public Func<bool>? IsVisible { get; init; }

    public bool IsSeparator => Command is null && Items is null;
    public string Title => Path[(Path.LastIndexOf('/') + 1)..];
    public string Menu => Path[..Math.Max(0, Path.LastIndexOf('/'))];
    public string Gesture => Shortcut?.Keys ?? "";
    /// <summary>"Title (Ctrl+N)" for tooltips.</summary>
    public string Tip => Shortcut is null ? Title : $"{Title} ({Shortcut.Keys})";
}

/// <summary>Things only the view can do (dock panels, focus, layout), requested by the shell commands.</summary>
/// <summary><see cref="BranchPicker"/>: the status bar's branch picker; its argument is true to start on New branch.</summary>
public enum ShellViewAction { TogglePanel, ShowSidebar, FocusSidebarSearch, ResetLayout, Pinned, ShowCheatSheet, BranchPicker }

/// <summary>Shell commands: the registry, tabs (new/close/reopen/cycle/pin), palette, theme, density and zoom.</summary>
public sealed partial class MainViewModel
{
    const int MaxClosed = 20;

    /// <summary>Dock content ids of the tool panels (<see cref="ShellViewAction.TogglePanel"/>).</summary>
    public const string SidebarPanel = "sidebar", ConsolePanel = "console", SourceControlPanel = "sourcecontrol", ToolsPanel = "toolspane",
        NetworkPanel = "networkpane";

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
        Commands.Where(c => c is { Shortcut: not null, Command: not null }).Select(c => (c.Shortcut!, CommandPaletteViewModel.Tracked(c), c.Parameter))
            .DistinctBy(c => c.Item1);

    public ShellCommand Find(string path) => Commands.First(c => c.Path == path);

    /// <summary>Registry path of the Preferences entry (the macOS app menu shows it instead of the File menu).</summary>
    public const string PreferencesPath = "File/Preferences…";

    public PreferencesViewModel Preferences => field ??= new(this, settings);

    List<ShellCommand> BuildCommands()
    {
        ShellCommand Sep(string menu) => new($"{menu}/-", null);
        return
        [
            new("File/New/HTTP request", NewRequestCommand, AppShortcuts.NewRequest, RequestKind.Http, "Globe24"),
            new("File/New/GraphQL request", NewRequestCommand, null, RequestKind.GraphQL, "DataUsage24"),
            new("File/New/WebSocket", NewRequestCommand, null, RequestKind.WebSocket, "PlugConnected24"),
            new("File/New/gRPC request", NewRequestCommand, null, RequestKind.Grpc, "Flow20"),
            new("File/New/Server-sent events (SSE)", NewRequestCommand, null, RequestKind.Sse, "Rss24"),
            new("File/New/Socket.IO", NewRequestCommand, null, RequestKind.SocketIo, "ArrowSwap24"),
            new("File/New/MQTT", NewRequestCommand, null, RequestKind.Mqtt, "Router24"),
            Sep("File/New"),
            new("File/New/Collection", NewCollectionCommand, AppShortcuts.NewCollection, null, "Album24"),
            new("File/New/Folder", NewFolderCommand, null, null, "FolderAdd24"),
            new("File/New/Environment", NewEnvironmentCommand, null, null, "Globe24"),
            Sep("File"),
            new("File/New workspace…", NewWorkspaceCommand, null, null, "FolderAdd24"),
            new("File/Open workspace folder…", OpenWorkspaceCommand, null, null, "FolderOpen24"),
            new("File/Open recent", null) { Items = RecentCommands },
            new("File/Server workspaces…", OpenServerWorkspacesCommand, null, null, "CloudSync24"),
            Sep("File"),
            new("File/Import… (Postman, Insomnia, OpenAPI, cURL)", ImportCommand, null, null, "ArrowImport24"),
            new("File/Export…", ExportCommand, null, null, "Share24"),
            new("File/Export workspace as a bundle…", ExportWorkspaceBundleCommand, null, null, "FolderZip24"),
            Sep("File"),
            new("File/Save", SaveCommand, AppShortcuts.Save, null, "Save24"),
            new("File/Save all", SaveAllCommand, AppShortcuts.SaveAll, null, "SaveMultiple24"),
            new("File/Unsaved changes…", ShowUnsavedChangesCommand, AppShortcuts.ShowUnsaved, null, "DocumentEdit24"),
            Sep("File"),
            new("File/Close tab", CloseTabCommand, AppShortcuts.CloseTab, null, "Dismiss24"),
            new("File/Close all tabs", CloseAllTabsCommand),
            new("File/Reopen closed tab", ReopenClosedTabCommand, AppShortcuts.ReopenTab, null, "ArrowUndo24"),
            new("File/Next tab", CycleTabCommand, AppShortcuts.NextTab, false) { InPalette = false },
            new("File/Previous tab", CycleTabCommand, AppShortcuts.PreviousTab, true) { InPalette = false },
            new("File/Next tab in order", StepTabCommand, AppShortcuts.NextTabInOrder, 1, "ArrowRight24"),
            new("File/Previous tab in order", StepTabCommand, AppShortcuts.PreviousTabInOrder, -1, "ArrowLeft24"),
            Sep("File"),
            new(PreferencesPath, OpenPreferencesCommand, AppShortcuts.Preferences, null, "Settings24"),
            Sep("File"),
            new("File/Exit", ExitCommand),

            new("Edit/Undo", Ui.EditCommand("Undo"), null, null, "ArrowUndo24") { InPalette = false },
            new("Edit/Redo", Ui.EditCommand("Redo"), null, null, "ArrowRedo24") { InPalette = false },
            Sep("Edit"),
            new("Edit/Cut", Ui.EditCommand("Cut"), null, null, "Cut24") { InPalette = false },
            new("Edit/Copy", Ui.EditCommand("Copy"), null, null, "Copy24") { InPalette = false },
            new("Edit/Paste", Ui.EditCommand("Paste"), null, null, "ClipboardPaste24") { InPalette = false },
            new("Edit/Select all", Ui.EditCommand("SelectAll")) { InPalette = false },
            Sep("Edit"),
            new("Edit/Find in sidebar", FocusSidebarSearchCommand, AppShortcuts.FocusSidebarSearch, null, "Search24"),

            new("View/Command palette…", OpenPaletteCommand, AppShortcuts.CommandPalette, PaletteMode.Commands, "Code24"),
            new("View/Quick open…", OpenPaletteCommand, AppShortcuts.QuickOpen, PaletteMode.Requests, "Search24"),
            Sep("View"),
            new("View/Panels/Sidebar", TogglePanelCommand, AppShortcuts.ToggleSidebar, SidebarPanel, "PanelLeft24")
                { IsChecked = () => IsPanelVisible?.Invoke(SidebarPanel) == true },
            new("View/Panels/Console", TogglePanelCommand, null, ConsolePanel, "WindowConsole20")
                { IsChecked = () => IsPanelVisible?.Invoke(ConsolePanel) == true },
            new("View/Panels/Source control", TogglePanelCommand, AppShortcuts.SourceControl, SourceControlPanel, "BranchFork24")
                { IsChecked = () => IsPanelVisible?.Invoke(SourceControlPanel) == true },
            new("View/Panels/Developer tools", TogglePanelCommand, null, ToolsPanel, "Wrench24")
                { IsChecked = () => IsPanelVisible?.Invoke(ToolsPanel) == true },
            new("View/Panels/Network", TogglePanelCommand, null, NetworkPanel, "NetworkCheck24")
                { IsChecked = () => IsPanelVisible?.Invoke(NetworkPanel) == true },
            new("View/Panels/Databases", TogglePanelCommand, AppShortcuts.Databases, DatabasesPanel, "DatabaseSearch24")
                { IsChecked = () => IsPanelVisible?.Invoke(DatabasesPanel) == true },
            new("View/Panels/Message brokers", TogglePanelCommand, AppShortcuts.Brokers, BrokersPanel, "BranchFork24")
                { IsChecked = () => IsPanelVisible?.Invoke(BrokersPanel) == true },
            new("View/Panels/Proxmox VE", TogglePanelCommand, AppShortcuts.Proxmox, ProxmoxPanel, "Server24")
                { IsChecked = () => IsPanelVisible?.Invoke(ProxmoxPanel) == true },
            new("View/Panels/Scripts", TogglePanelCommand, AppShortcuts.Scripts, ScriptsPanel, "Code24")
                { IsChecked = () => IsPanelVisible?.Invoke(ScriptsPanel) == true },
            new("View/Panels/Remote hosts", TogglePanelCommand, AppShortcuts.Hosts, HostsPanel, "ServerMultiple24")
                { IsChecked = () => IsPanelVisible?.Invoke(HostsPanel) == true },
            new("View/Panels/Ansible", TogglePanelCommand, AppShortcuts.Ansible, AnsiblePanel, "Flowchart24")
                { IsChecked = () => IsPanelVisible?.Invoke(AnsiblePanel) == true },
            new("View/Theme/System", SetThemeCommand, null, "System") { IsChecked = () => settings.Theme == "System" },
            new("View/Theme/Light", SetThemeCommand, null, "Light") { IsChecked = () => settings.Theme == "Light" },
            new("View/Theme/Dark", SetThemeCommand, null, "Dark") { IsChecked = () => settings.Theme == "Dark" },
            new("View/Density/Compact", SetDensityCommand, null, Density.Compact) { IsChecked = () => settings.Density == Density.Compact },
            new("View/Density/Comfortable", SetDensityCommand, null, Density.Comfortable) { IsChecked = () => settings.Density == Density.Comfortable },
            new("View/Request beside response", RequestLayout.ToggleCommand, AppShortcuts.ToggleResponseLayout, null, "SplitVertical24")
                { IsChecked = () => RequestLayout.Current.IsSideBySide },
            Sep("View"),
            new("View/Zoom in", ZoomStepCommand, AppShortcuts.ZoomIn, 1, "ZoomIn24"),
            new("View/Zoom out", ZoomStepCommand, AppShortcuts.ZoomOut, -1, "ZoomOut24"),
            new("View/Reset zoom", ZoomStepCommand, AppShortcuts.ZoomReset, 0),
            Sep("View"),
            new("View/Reset layout", ResetLayoutCommand, null, null, "ArrowCounterclockwise24"),

            new("Request/Send", SendCommand, AppShortcuts.Send, null, "Send24"),
            Sep("Request"),
            new("Request/Duplicate", DuplicateTabCommand, null, null, "DocumentCopy24"),
            new("Request/Copy URL", CopyUrlCommand, null, null, "Link24"),
            new("Request/Reveal in sidebar", RevealInSidebarCommand, null, null, "PanelLeft24"),
            new("Request/Pin tab", TogglePinCommand, null, null, "Pin24") { IsChecked = () => Workspace?.SelectedTab?.IsPinned == true },
            new("Request/Go to tab 1…9", GoToTabCommand, AppShortcuts.GoToTab, 1) { InPalette = false },
            Sep("Request"),
            new("Request/Run collection…", RunCollectionCommand, null, null, "Play24"),
            new("Request/Request history…", ItemHistoryCommand, null, null, "History24"),
            new("Request/Compare with…", CompareWithCommand, null, null, "BranchCompare24"),
            new("Request/Blame", BlameCommand, null, null, "PersonClock24"),

            new("Workspace/Home", OpenHomeCommand, AppShortcuts.WorkspaceHome, null, "Home24"),
            new("Workspace/All workspaces", OpenWorkspacesHomeCommand, null, null, "Grid24"),
            Sep("Workspace"),
            new("Workspace/Switch environment…", OpenPaletteCommand, AppShortcuts.SwitchEnvironment, PaletteMode.Environments, "Globe24"),
            new("Workspace/Switch collection…", OpenPaletteCommand, null, PaletteMode.Collections, "Album24"),
            new("Workspace/Next collection", CycleCollectionCommand, AppShortcuts.NextCollection, 1, "ArrowDown24"),
            new("Workspace/Previous collection", CycleCollectionCommand, AppShortcuts.PreviousCollection, -1, "ArrowUp24"),
            new("Workspace/Sidebar follows the active tab", ToggleSidebarFollowsTabCommand) { IsChecked = () => settings.SidebarFollowsTab },
            new("Workspace/Environments", OpenEnvironmentsCommand, null, null, "Globe24"),
            new("Workspace/Check variables…", CheckVariablesCommand, null, null, "BracesVariable24"),
            new("Workspace/Cookies…", OpenCookiesCommand, null, null, "Cookies24"),
            new("Workspace/Mocks…", OpenMocksCommand, null, null, "Server24"),
            new("Workspace/Monitors…", OpenMonitorsCommand, null, null, "Pulse24"),
            new("Workspace/Infrastructure/Inventory", OpenInfrastructureCommand, null, InfraView.Home, "Server24"),
            new("Workspace/Infrastructure/Rack view", OpenInfrastructureCommand, null, InfraView.Rack, "ServerMultiple24"),
            new("Workspace/Infrastructure/Relationship map", OpenInfrastructureCommand, null, InfraView.Map, "Organization24"),
            new("Workspace/Infrastructure/Validation issues", OpenInfrastructureCommand, null, InfraView.Issues, "Warning24"),
            new("Workspace/Infrastructure/Check all services", CheckAllServicesCommand, null, null, "HeartPulse24"),
            new("Workspace/Databases/New query", NewSqlQueryCommand, AppShortcuts.NewSqlQuery, null, "DocumentText24"),
            new("Workspace/Databases/New connection…", NewDbConnectionCommand, null, null, "DatabaseLink24"),
            new("Workspace/Databases/New group…", NewDbGroupCommand, null, null, "FolderAdd24"),
            new("Workspace/Databases/Server dashboard", OpenDbDashboardCommand, null, null, "DataLine24"),
            new("Workspace/Databases/Open diagram", OpenDbDiagramCommand, null, null, "Organization24"),
            new("Workspace/Databases/New diagram…", NewDbDiagramCommand, null, null, "TableAdd24"),
            new("Workspace/Databases/Explorer", TogglePanelCommand, null, DatabasesPanel, "DatabaseSearch24"),
            new("Workspace/Message brokers/New broker…", NewBrokerCommand, null, null, "Add24"),
            new("Workspace/Message brokers/Open broker", OpenBrokerCommand, null, null, "BranchFork24"),
            new("Workspace/Message brokers/Brokers pane", TogglePanelCommand, null, BrokersPanel, "BranchFork24"),
            new("Workspace/Proxmox VE/New connection…", NewProxmoxConnectionCommand, null, null, "Add24"),
            new("Workspace/Proxmox VE/Proxmox pane", TogglePanelCommand, null, ProxmoxPanel, "Server24"),
            new("Workspace/Scripts/New script…", NewLibraryScriptCommand, null, null, "Code24"),
            new("Workspace/Scripts/New SQL script…", NewLibrarySqlScriptCommand, null, null, "DocumentText24"),
            new("Workspace/Scripts/New folder…", NewLibraryFolderCommand, null, null, "FolderAdd24"),
            new("Workspace/Scripts/Scripts pane", TogglePanelCommand, null, ScriptsPanel, "Code24"),
            new("Workspace/Remote hosts/New host…", NewHostCommand, null, null, "Add24"),
            new("Workspace/Remote hosts/New folder…", NewHostFolderCommand, null, null, "FolderAdd24"),
            new("Workspace/Remote hosts/Import from ~/.ssh/config", ImportSshConfigCommand, null, null, "ArrowImport24"),
            new("Workspace/Remote hosts/Import from the inventory", ImportInfraHostsCommand, null, null, "ArrowImport24"),
            new("Workspace/Remote hosts/Hosts pane", TogglePanelCommand, null, HostsPanel, "ServerMultiple24"),
            new("Workspace/Remote hosts/Hosts table", OpenHostsTableCommand, null, null, "Table24"),
            new("Workspace/Ansible/New playbook…", NewAnsiblePlaybookCommand, null, null, "DocumentBulletList24"),
            new("Workspace/Ansible/New inventory…", NewAnsibleInventoryCommand, null, null, "ServerMultiple24"),
            new("Workspace/Ansible/New role…", NewAnsibleRoleCommand, null, null, "PuzzlePiece24"),
            new("Workspace/Ansible/Import playbook or inventory…", ImportAnsibleCommand, null, null, "ArrowImport24"),
            new("Workspace/Ansible/Add samples", AddAnsibleSamplesCommand, null, null, "BookOpen24"),
            new("Workspace/Ansible/Run playbook", RunAnsiblePlaybookCommand, AppShortcuts.RunAnsible, null, "Play24"),
            new("Workspace/Ansible/Ansible pane", TogglePanelCommand, null, AnsiblePanel, "Flowchart24"),
            Sep("Workspace"),
            new("Workspace/Sync", SyncNowCommand, AppShortcuts.Sync, null, "ArrowSync24"),
            new("Workspace/History…", ShowWorkspaceHistoryCommand, null, null, "History24"),
            new("Workspace/Source control", TogglePanelCommand, null, SourceControlPanel, "BranchFork24"),
            new("Workspace/Branches/Switch branch…", SwitchBranchCommand, AppShortcuts.SwitchBranch, null, "BranchFork24"),
            new("Workspace/Branches/New branch…", NewBranchCommand, AppShortcuts.NewBranch, null, "Add24"),
            new("Workspace/Pull requests…", OpenPullRequestsCommand, AppShortcuts.PullRequests, null, "BranchCompare24"),
            new("Workspace/New pull request…", NewPullRequestCommand, null, null, "BranchCompare24"),
            new("Workspace/Commit…", ShowUncommittedChangesCommand, null, null, "Checkmark24"),
            new("Workspace/Uncommitted changes…", ShowUncommittedChangesCommand, null, null, "DocumentEdit24"),
            new("Workspace/Compare branches…", CompareBranchesCommand, null, null, "BranchCompare24"),
            new("Workspace/Server workspaces…", OpenServerWorkspacesCommand, null, null, "CloudSync24"),
            new("Workspace/Server administration…", OpenServerAdminCommand, null, null, "ShieldPerson24") { IsVisible = IsServerAdmin },
            Sep("Workspace"),
            new("Workspace/Sign in…", SignInCommand, null, null, "Person24"),
            new("Workspace/Sign out", SignOutCommand, null, null, "SignOut24"),

            new("Tools/Developer tools", OpenToolsCommand, AppShortcuts.DeveloperTools, null, "Wrench24"),
            new("Tools/Assistant", OpenAssistantCommand, null, null, "Sparkle24"),
            new("Tools/Explain the response with the assistant", ExplainWithAssistantCommand, null, null, "Lightbulb24"),
            .. NetworkCommands(),
            .. TerminalCommands(),
            new("Tools/Remote desktop…", RemoteDesktopCommand, AppShortcuts.RemoteDesktop, null, "Desktop24"),
            new("Tools/VNC viewer…", VncViewerCommand, AppShortcuts.VncViewer, null, "DesktopCursor24"),
            new("Tools/Extensions…", OpenExtensionsCommand, null, null, "PuzzlePiece24"),

            // Every tool in the palette, listed when it opens: the catalog (and its tables) never loads at startup.
            new("Tools/Developer tools/All", null) { InMenu = false, Items = () => Core.Tools.ToolCatalog.All
                .Select(t => new ShellCommand($"Tools/Developer tools/{t.Category}: {t.Name.Replace('/', '∕')}" /* paths split on '/' */, OpenToolsCommand, null, t.Id, Core.Tools.ToolCatalog.CategoryIcon(t.Category))) },

            new("Help/Keyboard shortcuts", ShowCheatSheetCommand, AppShortcuts.CheatSheet, null, "Keyboard24"),
            new("Help/Add sample requests", AddSamplesCommand, null, null, "BookOpen24"),
            new("Help/Add Ansible samples", AddAnsibleSamplesCommand, null, null, "BookOpen24"),
            Sep("Help"),
            new("Help/About PostFree", AboutCommand, null, null, "Info24"),
        ];
    }

    IEnumerable<ShellCommand> RecentCommands() =>
        RecentWorkspaces.Take(10).Select(r => new ShellCommand($"File/Open recent/{r}", OpenRecentCommand, null, r));

    // ---- New ----

    /// <summary>Where "new" goes: the selected sidebar row's folder, else the collection the sidebar shows, else the active tab's folder, else the first collection.</summary>
    Folder? TargetFolder()
    {
        if (Workspace is not { } ws) return null;
        if ((ws.Sidebar.Selected?.TargetFolder ?? ws.Sidebar.ActiveFolder) is { } shown) return shown;
        var tab = ws.SelectedTab?.Item as TreeItem;
        return tab as Folder ?? tab?.Parent ?? ws.Workspace.Collections.FirstOrDefault();
    }

    [RelayCommand(AllowConcurrentExecutions = true)] // creates queue behind each other (WorkspaceViewModel.CreateAsync)
    async Task NewRequest(RequestKind kind)
    {
        if (Workspace is not { } ws) return;
        if ((TargetFolder() ?? await ws.NewCollectionAsync()) is { } folder) await ws.NewRequestAsync(folder, kind);
    }

    /// <summary>A new HTTP request (where "new" goes) filled from <paramref name="parsed"/>, e.g. an assistant's cURL reply.</summary>
    internal async Task NewRequestFromAsync(RequestItem parsed)
    {
        if (Workspace is not { } ws || (TargetFolder() ?? await ws.NewCollectionAsync()) is not { } folder) return;
        if (await ws.NewRequestAsync(folder, RequestKind.Http) is { } created && ws.SelectedTab is RequestTabViewModel tab && ReferenceEquals(tab.Item, created))
            tab.ApplyImported(parsed);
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

    /// <summary>Off-thread writes, one auto-commit (see WorkspaceViewModel.Drafts).</summary>
    [RelayCommand]
    async Task SaveAll()
    {
        if (Workspace is { } ws) await ws.SaveAllAsync();
    }

    [RelayCommand] void ShowUnsavedChanges() => Workspace?.ShowUnsavedChangesCommand.Execute(null);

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

    /// <summary>Ctrl+PageDown / Ctrl+PageUp: the tab after / before the selected one in tab order, wrapping around.</summary>
    [RelayCommand]
    void StepTab(int step)
    {
        if (Workspace is not { Tabs.Count: > 1 } ws) return;
        var at = ws.SelectedTab is { } t ? ws.Tabs.IndexOf(t) : -1;
        ws.SelectedTab = ws.Tabs[((at + step) % ws.Tabs.Count + ws.Tabs.Count) % ws.Tabs.Count];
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
    async Task CopyUrl(TabViewModel? tab)
    {
        if (TabOrSelected(tab) is RequestTabViewModel { Url.Length: > 0 } r) await Ui.CopyTextAsync(r.Url);
    }

    /// <summary>Also switches the sidebar to the item's collection.</summary>
    [RelayCommand]
    void RevealInSidebar(TabViewModel? tab)
    {
        if (Workspace is not { } ws || TabOrSelected(tab)?.Item is not TreeItem item) return;
        _ = ws.Sidebar.RevealAsync(item);
        ViewAction?.Invoke(ShellViewAction.ShowSidebar, null);
    }

    [RelayCommand] void CycleCollection(int delta) => Workspace?.Sidebar.CycleCollection(delta);

    [RelayCommand]
    void ToggleSidebarFollowsTab()
    {
        if (Workspace is { } ws) ws.Sidebar.FollowActiveTab = !settings.SidebarFollowsTab;
        else
        {
            settings.SidebarFollowsTab = !settings.SidebarFollowsTab;
            settings.Save();
        }
    }

    /// <summary>Missing and unused variables with an environment.</summary>
    [RelayCommand] void CheckVariables() { if (Workspace is { } ws) VariablesCheckViewModel.Open(ws); }

    /// <summary>Everything shareable in the workspace as one PostFree bundle (a zip another workspace imports).</summary>
    [RelayCommand] Task ExportWorkspaceBundle() => Workspace?.ExportWorkspaceBundleAsync() ?? Task.CompletedTask;

    /// <summary>The Export dialog, with the sidebar's selected item checked.</summary>
    [RelayCommand]
    void Export()
    {
        if (Workspace is { } ws) ExportViewModel.Open(ws, ws.Sidebar.Selected?.Item);
    }

    [RelayCommand]
    void RunCollection()
    {
        if (Workspace is { } ws && TargetFolder() is { } folder) CollectionRunnerViewModel.Open(ws, folder.Collection);
    }

    [RelayCommand]
    async Task ItemHistory()
    {
        if (WorkspaceViewModel.ItemOf(Workspace?.SelectedTab) is { } item) await Workspace!.ShowHistoryAsync(item);
    }

    /// <summary>The open request / folder / environment against another version of its file.</summary>
    [RelayCommand]
    Task CompareWith(TabViewModel? tab = null) => Workspace?.CompareWithAsync(WorkspaceViewModel.ItemOf(tab ?? Workspace.SelectedTab)) ?? Task.CompletedTask;

    [RelayCommand]
    void Blame(TabViewModel? tab = null) => Workspace?.ShowBlame(WorkspaceViewModel.ItemOf(tab ?? Workspace.SelectedTab));

    [RelayCommand] void ShowUncommittedChanges() => Workspace?.ShowUncommittedChanges();

    [RelayCommand] Task CompareBranches() => Workspace?.CompareBranchesAsync() ?? Task.CompletedTask;

    [RelayCommand]
    void SyncNow()
    {
        if (Workspace?.SyncCommand is { } sync && sync.CanExecute(null)) sync.Execute(null);
    }

    [RelayCommand] void Exit() => Ui.CloseMainWindow();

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
    /// <summary>The Developer tools tab of the open workspace; with a tool id, that tool selected.</summary>
    [RelayCommand]
    void OpenTools(string? toolId)
    {
        if (Workspace?.OpenTools() is not { } tab || toolId is null) return;
        if (tab.Tools.Tools.FirstOrDefault(t => t.Tool.Id == toolId) is { } item)
        {
            tab.Tools.Search = "";
            tab.Tools.Mode = ToolsViewModel.ToolMode;
            tab.Tools.Selected = item;
        }
    }

    /// <summary>"Open in Developer tools" on selected text: the tool that recognizes it, else the last one used.</summary>
    public void OpenToolsWith(string text) => Workspace?.OpenTools().Tools.OpenWith(text);

    /// <summary>The optional assistant (one window, its chat kept for the session).</summary>
    public AssistantViewModel Assistant => field ??= new(this, settings);

    [RelayCommand] void OpenAssistant() => Workspace?.OpenAssistant(Assistant);

    [RelayCommand]
    void ExplainWithAssistant()
    {
        // The request tab, not the Assistant tab about to be selected, is what gets explained.
        if (Workspace is not { } ws) return;
        var task = Assistant.Explain();
        ws.OpenAssistant(Assistant);
        _ = task;
    }

    /// <summary>The Preferences window (modeless, one instance): Ctrl+,, File menu, macOS app menu, toolbar, palette.</summary>
    [RelayCommand] void OpenPreferences() => Ui.Show(Preferences);
    [RelayCommand] void ShowCheatSheet() => ViewAction?.Invoke(ShellViewAction.ShowCheatSheet, null);

    [RelayCommand]
    async Task About()
    {
        var version = typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "";
        if (!await Ui.ConfirmAsync("About PostFree",
                $"PostFree {version}\nOffline-first API client: collections in git, optional collaboration server.\n\n" +
                "Copyright (c) 2026 Almesalati. Free and open source under the MIT License.",
                primary: "Licenses", close: "Close"))
            return;
        // The license and third-party notices are embedded (the portable exe ships alone): written out and opened in the
        // system's text viewer.
        var path = await Task.Run(() =>
        {
            var file = Path.Combine(Ui.AppDataPath, "PostFree licenses.txt");
            Directory.CreateDirectory(Ui.AppDataPath);
            using var output = File.Create(file);
            foreach (var name in (string[])["LICENSE", "THIRD-PARTY-NOTICES.txt"])
            {
                using var resource = typeof(MainViewModel).Assembly.GetManifestResourceStream(name)!;
                resource.CopyTo(output);
                output.WriteByte((byte)'\n');
            }
            return file;
        });
        await Ui.OpenFileAsync(path);
    }

    // ---- Theme, density, zoom ----

    public string Theme => settings.Theme;

    [RelayCommand]
    void SetTheme(string theme)
    {
        settings.Theme = theme;
        Ui.ApplyTheme(theme);
        settings.Save();
        OnPropertyChanged(nameof(ThemeLabel));
        OnPropertyChanged(nameof(Theme));
    }

    [RelayCommand]
    void SetDensity(Density density)
    {
        settings.Density = density;
        Ui.SetDensity(density);
        settings.Save();
    }

    /// <summary>UI scale (LayoutTransform on the window content), 0.7 to 2.</summary>
    [ObservableProperty] public partial double Zoom { get; private set; } = 1;

    /// <summary>+1 in, -1 out, 0 reset.</summary>
    [RelayCommand]
    void ZoomStep(int step) => Zoom = step == 0 ? 1 : Math.Clamp(Math.Round(Zoom + step * 0.1, 1), 0.7, 2);
}
