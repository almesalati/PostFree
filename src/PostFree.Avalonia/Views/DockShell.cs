using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Mvvm;
using Dock.Model.Mvvm.Controls;
using Dock.Serializer.SystemTextJson;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Core.Model;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;
using DockOrientation = Dock.Model.Core.Orientation;
using Path = System.IO.Path;

namespace PostFree.Desktop.Views;

/// <summary>
/// The docking area, as the WPF app's DockShell: the sidebar tool on the left, the documents (one per open tab, mirroring
/// <c>Workspace.Tabs</c>, the active one two-way with <c>SelectedTab</c>), and the console auto-hidden at the bottom (the response is
/// part of each request document, as in WPF's RequestView). DataContext: <see cref="MainViewModel"/>. Owns the tab headers and their
/// context menu and layout persistence in ApplicationData/PostFree/layout.json (tools only;
/// documents come back from the session).
/// </summary>
public sealed partial class DockShell : UserControl
{
    public const string SidebarId = MainViewModel.SidebarPanel, ConsoleId = MainViewModel.ConsolePanel, SourceControlId = MainViewModel.SourceControlPanel,
        ToolsPaneId = MainViewModel.ToolsPanel, NetworkPaneId = MainViewModel.NetworkPanel, DatabasesPaneId = MainViewModel.DatabasesPanel,
        BrokersPaneId = MainViewModel.BrokersPanel, ScriptsPaneId = MainViewModel.ScriptsPanel, HostsPaneId = MainViewModel.HostsPanel, ProxmoxPaneId = MainViewModel.ProxmoxPanel, AnsiblePaneId = MainViewModel.AnsiblePanel,
        DocumentsId = "documents";

    /// <summary>The panes that share the sidebar's tab strip, in order: id, title and icon (the strip shows the icon, and the title of
    /// the selected one; the others have it as a tooltip).</summary>
    static readonly (string Id, string Title, Symbol Icon)[] SidebarPanes =
    [
        (SidebarId, "Collections", Symbol.Box), (SourceControlId, "Source Control", Symbol.BranchFork),
        (ToolsPaneId, "Tools", Symbol.Wrench), (NetworkPaneId, "Network", Symbol.NetworkCheck), (DatabasesPaneId, "Databases", Symbol.Database),
        (BrokersPaneId, "Message brokers", Symbol.BranchFork), (ScriptsPaneId, "Scripts", Symbol.Code),
        (HostsPaneId, "Remote hosts", Symbol.ServerMultiple),
        (ProxmoxPaneId, "Proxmox VE", Symbol.Server),
        (AnsiblePaneId, "Ansible", Symbol.Flowchart),
    ];

    /// <summary><see cref="SidebarPanes"/> and the panes active plugins declare in their manifests. Reading them runs no plugin code.</summary>
    static IEnumerable<(string Id, string Title, Symbol Icon)> AllPanes => PluginService.Current is { Panes.Count: > 0 } plugins
        ? SidebarPanes.Concat(plugins.Panes.Select(p => (p.ToolId, p.Title, ShellMenu.Icon(p.Icon) ?? Symbol.PuzzlePiece)))
        : SidebarPanes;

    static readonly string LayoutPath = Path.Combine(Program.AppDataPath, "layout.json");

    static readonly DockSerializer Serializer = new();

    /// <summary>Auto-hidden console flyout height (DIP), and the least a stored one may be before it is reset.</summary>
    const double ConsoleHeight = 240, MinConsoleHeight = 100;

    public static IReadOnlyList<Shortcut> EmptyHints { get; } =
        [AppShortcuts.NewRequest, AppShortcuts.QuickOpen, AppShortcuts.CommandPalette, AppShortcuts.ToggleSidebar, AppShortcuts.CheatSheet];

    readonly ShellDockFactory _factory = new();
    readonly DockControl _dock = new() { InitializeLayout = true, InitializeFactory = true };
    /// <summary>Document → the tab it shows. Kept out of the model (Context) so the layout file never serializes a view-model.</summary>
    readonly Dictionary<IDockable, TabViewModel> _tabs = [];
    /// <summary>
    /// Tab → its built view. Dock rebuilds a document's content from the template on every activation; rebuilding a request view
    /// cost 300-500 ms per tab switch, re-hosting the kept one costs a layout pass. Dropped when the tab closes.
    /// </summary>
    readonly Dictionary<TabViewModel, DocumentChrome> _views = [];
    /// <summary>Dock tool id → the plugin's pane once it has shown.</summary>
    readonly Dictionary<string, PluginViewHost> _pluginPanes = [];
    MainViewModel? _main;
    WorkspaceViewModel? _workspace;
    SidebarView? _sidebarView;
    bool _syncing;

    public DockShell()
    {
        _dock.Factory = _factory;
        var notice = new FAInfoBar { Title = "Workspace", Severity = FAInfoBarSeverity.Warning, IsClosable = true, Margin = new Thickness(8, 4) };
        notice.Bind(FAInfoBar.MessageProperty, new ReflectionBinding("Workspace.Notice") { FallbackValue = "" });
        notice.Bind(FAInfoBar.IsOpenProperty, new ReflectionBinding("Workspace.HasNotice") { Mode = BindingMode.TwoWay, FallbackValue = false });
        DockPanel.SetDock(notice, Avalonia.Controls.Dock.Top);
        Content = new DockPanel { Children = { notice, _dock } };
        RegisterTemplates();
        _factory.ActiveDockableChanged += (_, e) => OnActiveDockable(e.Dockable);
        _factory.DockableClosed += (_, e) => OnDockableClosed(e.Dockable);
        DataContextChanged += (_, _) => Attach(DataContext as MainViewModel);
    }

    IRootDock? Root => _dock.Layout as IRootDock;

    /// <summary>Tests: the live layout.</summary>
    internal IRootDock? DockRoot => Root;
    internal IFactory DockFactory => _factory;

    // ---- View-model ----

    void Attach(MainViewModel? main)
    {
        if (_main == main) return;
        if (_main is { } old)
        {
            old.ViewAction -= OnViewAction;
            old.PropertyChanged -= OnMainChanged;
            old.IsPanelVisible = null;
        }
        _main = main;
        if (main is not null)
        {
            main.ViewAction += OnViewAction;
            main.PropertyChanged += OnMainChanged;
            main.IsPanelVisible = IsPanelVisible;
        }
        SetWorkspace(main?.Workspace);
    }

    void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Workspace)) SetWorkspace(_main?.Workspace);
    }

    void OnViewAction(ShellViewAction action, object? arg)
    {
        switch (action)
        {
            case ShellViewAction.TogglePanel: TogglePanel((string)arg!); break;
            case ShellViewAction.ShowSidebar: ShowPanel(SidebarId); break;
            case ShellViewAction.FocusSidebarSearch: FocusSidebarSearch(); break;
            case ShellViewAction.ResetLayout: ResetLayout(); break;
            case ShellViewAction.Pinned: PlacePinned((TabViewModel)arg!); break;
        }
    }

    // ---- Documents ↔ Workspace.Tabs ----

    void SetWorkspace(WorkspaceViewModel? workspace)
    {
        if (_workspace is { } old)
        {
            old.Tabs.CollectionChanged -= OnTabsChanged;
            old.PropertyChanged -= OnWorkspaceChanged;
            old.Sidebar.ShownTabsChanged -= SyncShown;
        }
        _workspace = workspace;
        _order.Clear();
        if (workspace is not null)
        {
            workspace.Tabs.CollectionChanged += OnTabsChanged;
            workspace.PropertyChanged += OnWorkspaceChanged;
            workspace.Sidebar.ShownTabsChanged += SyncShown;
        }
        RebuildDocuments();
    }

    /// <summary>One document per tab, in tab order, in the main document dock; then the selected one is activated.</summary>
    void RebuildDocuments()
    {
        if (Root is null) return;
        _syncing = true;
        try
        {
            foreach (var doc in _tabs.Keys.ToList()) RemoveDocument(doc);
            foreach (var tab in _views.Keys.Concat(_cards.Keys).Where(t => _workspace?.Tabs.Contains(t) != true).ToList()) Forget(tab);
            foreach (var tab in _workspace?.ShownTabs ?? []) AddDocument(tab, -1);
        }
        finally { _syncing = false; }
        AssignHints(_workspace?.Tabs ?? []);
        Select(_workspace?.SelectedTab);
    }

    void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is NotifyCollectionChangedAction.Reset or NotifyCollectionChangedAction.Move)
        {
            RebuildDocuments();
            return;
        }
        _syncing = true;
        try
        {
            foreach (TabViewModel tab in e.OldItems ?? Array.Empty<TabViewModel>())
            {
                Forget(tab);
                if (DocumentOf(tab) is { } doc) RemoveDocument(doc);
            }
            var index = e.NewStartingIndex;
            var scoped = _workspace?.Sidebar.ScopeTabs == true; // tab indexes count hidden tabs: new ones go last
            foreach (TabViewModel tab in e.NewItems ?? Array.Empty<TabViewModel>())
                if (_workspace?.IsTabShown(tab) == true) AddDocument(tab, index < 0 || scoped ? -1 : index++);
        }
        finally { _syncing = false; }
        AssignHints(_workspace?.Tabs ?? []);
        Select(_workspace?.SelectedTab);
    }

    void OnWorkspaceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.SelectedTab)) Select(_workspace?.SelectedTab);
    }

    /// <summary>Every tab, hidden ones included, in the order the user has them in the strip: where a hidden one comes back.</summary>
    readonly List<TabViewModel> _order = [];

    /// <summary>Documents for the tabs the scope shows now (<see cref="SidebarViewModel.ScopeTabs"/>) and none for the others, whose
    /// built views stay in the window of recent ones.</summary>
    // NOTE: a hidden tab comes back in the main dock, also from a split or a floating window; remember its dock if that is missed.
    void SyncShown()
    {
        if (_syncing || Root is null || _workspace is not { } ws) return;
        var hide = _tabs.Where(p => !ws.IsTabShown(p.Value)).ToList();
        var show = ws.ShownTabs.Except(_tabs.Values).ToList();
        if (hide.Count + show.Count == 0) return;
        _syncing = true;
        try
        {
            UpdateOrder(ws);
            foreach (var (doc, _) in hide) RemoveDocument(doc);
            foreach (var tab in show)
            {
                var place = _order.IndexOf(tab);
                AddDocument(tab, Strip().Count(t => _order.IndexOf(t) < place));
            }
        }
        finally { _syncing = false; }
        Activate(ws.SelectedTab);
    }

    List<TabViewModel> Strip() => Root is { } root && Find(root, DocumentsId) is IDock { VisibleDockables: { } docs } ? [.. docs.Where(_tabs.ContainsKey).Select(d => _tabs[d])] : [];

    /// <summary>Tabs dragged or pinned since: the strip's tabs take their places in its order, the hidden ones keep theirs.</summary>
    void UpdateOrder(WorkspaceViewModel ws)
    {
        _order.RemoveAll(t => !ws.Tabs.Contains(t));
        _order.AddRange(ws.Tabs.Except(_order).ToList());
        var strip = Strip();
        var places = strip.Select(t => _order.IndexOf(t)).Where(i => i >= 0).Order().ToList();
        foreach (var (at, tab) in places.Zip(strip.Where(_order.Contains).ToList())) _order[at] = tab;
    }

    void AddDocument(TabViewModel tab, int index)
    {
        if (Root is not { } root || Find(root, DocumentsId) is not IDock documents) return;
        // The header has its own close button (which asks about unsaved edits); Dock's close glyph stays hidden.
        var doc = new Document { Id = "tab", Title = tab.Title, CanClose = false };
        _tabs[doc] = tab;
        if (index >= 0 && index <= (documents.VisibleDockables?.Count ?? 0)) _factory.InsertDockable(documents, doc, index);
        else _factory.AddDockable(documents, doc);
        // A plugin's tab builds nothing until it shows: building it hidden would activate the plugin.
        if (tab is not PluginDocumentTabViewModel) QueuePrebuild(tab);
    }

    void RemoveDocument(IDockable doc)
    {
        _tabs.Remove(doc);
        if (doc.Owner is not null) _factory.RemoveDockable(doc, collapse: true);
    }

    IDockable? DocumentOf(TabViewModel? tab) => tab is null ? null : _tabs.FirstOrDefault(p => p.Value == tab).Key;

    void Select(TabViewModel? tab)
    {
        Touch(tab);
        if (_workspace?.Sidebar.ScopeTabs == true) SyncShown(); // it may come from outside the scope
        Activate(tab);
    }

    void Activate(TabViewModel? tab)
    {
        if (_syncing || DocumentOf(tab) is not { } doc) return;
        _syncing = true;
        try
        {
            _factory.SetActiveDockable(doc);
            if (doc.Owner is IDock owner) _factory.SetFocusedDockable(owner, doc);
        }
        finally { _syncing = false; }
    }

    /// <summary>Only documents flow back into <c>SelectedTab</c>; activating a tool pane leaves the selected tab alone.</summary>
    void OnActiveDockable(IDockable? dockable)
    {
        if (_syncing || dockable is null || _workspace is null || !_tabs.TryGetValue(dockable, out var tab)) return;
        if (_workspace.SelectedTab != tab) _workspace.SelectedTab = tab;
    }

    /// <summary>A document closed from Dock itself (a floating window's close button): closes the tab, which may ask first.</summary>
    void OnDockableClosed(IDockable? dockable)
    {
        if (_syncing || dockable is null || !_tabs.Remove(dockable, out var tab)) return;
        _ = CloseFromDockAsync(tab);
    }

    async Task CloseFromDockAsync(TabViewModel tab)
    {
        if (_workspace is not { } ws || !ws.Tabs.Contains(tab)) return;
        await ws.CloseTabAsync(tab);
        if (ws.Tabs.Contains(tab) && DocumentOf(tab) is null) AddDocument(tab, -1); // cancelled: show it again
    }

    /// <summary>Pinned tabs sit left in their dock: a newly pinned tab moves after the last pinned one, an unpinned one right of them.</summary>
    void PlacePinned(TabViewModel tab)
    {
        if (DocumentOf(tab) is not { Owner: IDock { VisibleDockables: { } siblings } dock } doc) return;
        var target = siblings.Count(d => d != doc && _tabs.TryGetValue(d, out var t) && t.IsPinned);
        if (siblings.IndexOf(doc) != target && target < siblings.Count) _factory.MoveDockable(dock, doc, siblings[target]);
        Select(tab);
    }

    // ---- Content and headers ----

    /// <summary>
    /// Pane content by dockable: a fresh host per template build, bound to the shell's view-model, so Dock can re-host a pane
    /// (floating window, drag preview, restored layout) without a control ending up with two parents. Views come from
    /// <see cref="ViewMap"/>.
    /// </summary>
    // NOTE: registered on the Application, not on this control, so floating windows (their own visual roots) find them too.
    // That assumes one DockShell per process, as the WPF app has; per-window templates are needed if a second main window comes.
    void RegisterTemplates()
    {
        if (Application.Current is not { } app) return;
        app.DataTemplates.Add(new FuncDataTemplate<Tool>((tool, _) => tool?.Id switch
        {
            SidebarId => Sidebar(),
            ConsoleId => Host("Workspace.Console", ConsoleTemplate),
            SourceControlId => Host("Workspace.SourceControl", SourceControlTemplate),
            ToolsPaneId => Host(nameof(MainViewModel.ToolsPane), ToolsPaneTemplate),
            NetworkPaneId => Host(nameof(MainViewModel.NetworkPane), NetworkPaneTemplate),
            DatabasesPaneId => Host("Workspace.Databases", DatabasesPaneTemplate),
            BrokersPaneId => Host("Workspace.Brokers", BrokersPaneTemplate),
            ScriptsPaneId => Host("Workspace.Scripts", ScriptsPaneTemplate),
            HostsPaneId => Host("Workspace.Hosts", HostsPaneTemplate),
            ProxmoxPaneId => Host("Workspace.Proxmox", ProxmoxPaneTemplate),
            AnsiblePaneId => Host("Workspace.Ansible", AnsiblePaneTemplate),
            { } id when id.StartsWith(PluginService.ContributionPrefix, StringComparison.Ordinal) => PluginPane(id),
            _ => null,
        }));
        // Tool tab headers: the pane's icon alone (its title is the pane's own header above; with ten panes even the selected one's
        // title pushed icons out of a 300 px sidebar).
        app.Styles.Add(new Style(x => x.OfType<ToolControl>())
        {
            Setters = { new Setter(ToolControl.HeaderTemplateProperty, new FuncDataTemplate<IDockable>((tool, _) => ToolHeader(tool))) },
        });
        AddTabStripStyle(app);
        app.DataTemplates.Add(new FuncDataTemplate<Document>((doc, _) =>
            doc is not null && _tabs.TryGetValue(doc, out var tab) ? DocumentCard(tab) : null));
        // Tab headers: badge, title, dirty dot, close / pin (Themes/Shell.axaml shows one of them per state).
        app.Styles.Add(new Style(x => x.OfType<DocumentControl>())
        {
            Setters =
            {
                new Setter(DocumentControl.HeaderTemplateProperty, new FuncDataTemplate<IDockable>((doc, _) => Header(doc))),
                // Empty document area: what to do next, in place of Dock's "No documents open".
                new Setter(DocumentControl.EmptyContentTemplateProperty, new FuncDataTemplate<object>((_, _) => EmptyHintsView(EmptyHints))),
            },
        });
    }

    /// <summary>The tab's kept view, taken out of the card that showed it last (a control has one parent).</summary>
    // NOTE: two simultaneous hosts of one document (a drag preview of its content) would leave the older card empty until the
    // tab is shown again; Dock's previews show the header only. A per-host clone would be needed if that changes.
    DocumentChrome View(TabViewModel tab)
    {
        if (!_views.TryGetValue(tab, out var view)) _views[tab] = view = new DocumentChrome(ViewMap.Create(tab)) { DataContext = tab };
        else if (view.Parent is ContentControl previous) previous.Content = null;
        return view;
    }

    /// <summary>The sidebar pane: SidebarView on the shell's view-model (a new one per re-host; the last one gets focus requests).</summary>
    ContentControl Sidebar()
    {
        var view = new SidebarView();
        view.Bind(DataContextProperty, this.GetObservable(DataContextProperty));
        _sidebarView = view;
        return Card(new ContentControl { Content = view });
    }

    /// <summary>A pane: its content bound to <paramref name="path"/> on the shell's view-model.</summary>
    ContentControl Host(string path, IDataTemplate? template)
    {
        var host = new ContentControl { ContentTemplate = template };
        host.Bind(DataContextProperty, this.GetObservable(DataContextProperty));
        host.Bind(ContentControl.ContentProperty, new ReflectionBinding(path) { FallbackValue = null });
        return Card(host);
    }

    /// <summary>A plugin's pane. Its view is built once, the first time the pane shows, and moves to whichever host Dock builds next (a floating window, a restored layout):
    /// a fresh card per template build, as for documents.</summary>
    ContentControl? PluginPane(string toolId)
    {
        if (PluginService.Current?.Panes.FirstOrDefault(p => p.ToolId == toolId) is not { } pane) return null;
        if (!_pluginPanes.TryGetValue(toolId, out var view))
            _pluginPanes[toolId] = view = new PluginViewHost(pane.PluginId, $"Pane '{pane.PaneId}'", a => a.Panes.GetValueOrDefault(pane.PaneId));
        else if (view.Parent is ContentControl previous) previous.Content = null;
        return Card(new ContentControl { Content = view });
    }

    static T Card<T>(T control) where T : ContentControl
    {
        control.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        control.VerticalContentAlignment = VerticalAlignment.Stretch;
        control.Bind(TemplatedControl.BackgroundProperty, control.GetResourceObservable("CardBackgroundFillColorDefaultBrush"));
        return control;
    }

    /// <summary>The Source Control pane of the open workspace.</summary>
    static readonly IDataTemplate SourceControlTemplate = new FuncDataTemplate<SourceControlViewModel?>((_, _) => new SourceControlView(), supportsRecycling: true);

    /// <summary>The sidebar's Developer tools and Network panes (app-wide, built the first time they show).</summary>
    static readonly IDataTemplate ToolsPaneTemplate = new FuncDataTemplate<ToolsPaneViewModel?>((_, _) => new ToolsPaneView(), supportsRecycling: true);
    static readonly IDataTemplate NetworkPaneTemplate = new FuncDataTemplate<NetworkPaneViewModel?>((_, _) => new NetworkPaneView(), supportsRecycling: true);

    /// <summary>The workspace's Databases pane (explorer).</summary>
    static readonly IDataTemplate DatabasesPaneTemplate = new FuncDataTemplate<DatabasesViewModel?>((_, _) => new DatabasesPaneView(), supportsRecycling: true);

    /// <summary>The workspace's Message brokers pane.</summary>
    static readonly IDataTemplate BrokersPaneTemplate = new FuncDataTemplate<BrokersViewModel?>((_, _) => new BrokersPaneView(), supportsRecycling: true);

    /// <summary>The workspace's Ansible pane (playbooks, inventories, roles).</summary>
    static readonly IDataTemplate AnsiblePaneTemplate = new FuncDataTemplate<AnsibleViewModel?>((_, _) => new AnsiblePaneView(), supportsRecycling: true);

    /// <summary>The workspace's Scripts pane (the script library).</summary>
    static readonly IDataTemplate ScriptsPaneTemplate = new FuncDataTemplate<ScriptLibraryViewModel?>((_, _) => new ScriptsPaneView(), supportsRecycling: true);
    /// <summary>The workspace's Remote hosts pane.</summary>
    static readonly IDataTemplate HostsPaneTemplate = new FuncDataTemplate<HostsViewModel?>((_, _) => new HostsPaneView(), supportsRecycling: true);
    /// <summary>The workspace's Proxmox VE pane.</summary>
    static readonly IDataTemplate ProxmoxPaneTemplate = new FuncDataTemplate<ProxmoxViewModel?>((_, _) => new ProxmoxPaneView(), supportsRecycling: true);

    /// <summary>A tool pane's tab header: its icon, with the title beside it only while the tab is selected; always as the tooltip.</summary>
    static Control ToolHeader(IDockable? tool)
    {
        var pane = AllPanes.FirstOrDefault(p => p.Id == tool?.Id);
        if (pane.Id is null) return new TextBlock { Text = tool?.Title, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }; // the console, and any other tool
        var icon = new SymbolIcon { Symbol = pane.Icon, Theme = AppThemes.Get("InlineIconTheme") };
        var root = new Border { Background = Brushes.Transparent, Child = icon };
        ToolTip.SetTip(root, tool!.Title);
        AutomationProperties.SetName(root, tool.Title);
        return root;
    }

    /// <summary>The console pane: the workspace's console (every send of the session).</summary>
    static readonly IDataTemplate ConsoleTemplate = new FuncDataTemplate<ConsoleViewModel?>((_, _) => new ConsoleView(), supportsRecycling: true);

    static Control EmptyHintsView(IReadOnlyList<Shortcut> shortcuts)
    {
        var rows = new StackPanel { Theme = AppThemes.Get("EmptyHintsTheme"), IsHitTestVisible = false };
        rows.Children.Add(new SymbolIcon { Symbol = Symbol.Send, Theme = AppThemes.Get("HeroIconTheme") });
        foreach (var s in shortcuts)
        {
            var row = new Grid { ColumnDefinitions = new("*,*"), Theme = AppThemes.Get("EmptyHintRowTheme") };
            row.Children.Add(new TextBlock { Text = s.Action, Theme = AppThemes.Get("EmptyHintActionTheme") });
            var text = new TextBlock { Theme = AppThemes.Get("KeyCapTextTheme") };
            text.Bind(TextBlock.TextProperty, ShortcutKeys.TextBinding(s, ""));
            var keys = new Border { Theme = AppThemes.Get("KeyCapTheme"), Child = text };
            Grid.SetColumn(keys, 1);
            row.Children.Add(keys);
            rows.Children.Add(row);
        }
        return rows;
    }

    /// <summary>Tab header: badge or icon, title, then one of dirty dot / close / pin, from the tab's state and its strip item's hover and selection.</summary>
    Control Header(IDockable? doc)
    {
        if (doc is null || !_tabs.TryGetValue(doc, out var tab)) return new TextBlock { Text = doc?.Title };
        var root = new Grid { ColumnDefinitions = new("Auto,*,Auto,Auto,Auto"), Background = Brushes.Transparent };
        Control? badge = tab switch
        {
            RequestTabViewModel r => MethodBadge(r),
            FolderTabViewModel => new SymbolIcon { Symbol = Symbol.Folder, Theme = AppThemes.Get("TabIconTheme") },
            EnvironmentsTabViewModel => new SymbolIcon { Symbol = Symbol.BracesVariable, Theme = AppThemes.Get("TabIconTheme") },
            WorkspaceHomeViewModel => new SymbolIcon { Symbol = Symbol.Home, Theme = AppThemes.Get("TabIconTheme") },
            InfraTabViewModel => new SymbolIcon { Symbol = Symbol.Server, Theme = AppThemes.Get("TabIconTheme") },
            ToolsTabViewModel => new SymbolIcon { Symbol = Symbol.Wrench, Theme = AppThemes.Get("TabIconTheme") },
            AssistantTabViewModel => new SymbolIcon { Symbol = Symbol.Sparkle, Theme = AppThemes.Get("TabIconTheme") },
            PluginDocumentTabViewModel p => new SymbolIcon { Symbol = ShellMenu.Icon(p.Icon) ?? Symbol.PuzzlePiece, Theme = AppThemes.Get("TabIconTheme") },
            NetworkTabViewModel n => new SymbolIcon { Symbol = ShellMenu.Icon(n.Icon) ?? Symbol.Globe, Theme = AppThemes.Get("TabIconTheme") },
            DbTabViewModel d => new SymbolIcon { Symbol = ShellMenu.Icon(d.Icon) ?? Symbol.Database, Theme = AppThemes.Get("TabIconTheme") },
            BrokerTabBase b => new SymbolIcon { Symbol = ShellMenu.Icon(b.Icon) ?? Symbol.BranchFork, Theme = AppThemes.Get("TabIconTheme") },
            ScriptFileTabViewModel => new SymbolIcon { Symbol = Symbol.Code, Theme = AppThemes.Get("TabIconTheme") },
            TerminalTabViewModel => new SymbolIcon { Symbol = Symbol.WindowConsole, Theme = AppThemes.Get("TabIconTheme") },
            RdpTabViewModel => new SymbolIcon { Symbol = Symbol.Desktop, Theme = AppThemes.Get("TabIconTheme") },
            VncTabViewModel => new SymbolIcon { Symbol = Symbol.DesktopCursor, Theme = AppThemes.Get("TabIconTheme") },
            AnsibleTabViewModel a => new SymbolIcon { Symbol = ShellMenu.Icon(a.Icon) ?? Symbol.Flowchart, Theme = AppThemes.Get("TabIconTheme") },
            AnsibleRunTabViewModel r => new SymbolIcon { Symbol = ShellMenu.Icon(r.Icon) ?? Symbol.Play, Theme = AppThemes.Get("TabIconTheme") },
            ServerTabViewModel => new SymbolIcon { Symbol = Symbol.Server, Theme = AppThemes.Get("TabIconTheme") },
            RemoteLogsTabViewModel => new SymbolIcon { Symbol = Symbol.TextBulletListSquare, Theme = AppThemes.Get("TabIconTheme") },
            SftpTabViewModel => new SymbolIcon { Symbol = Symbol.FolderOpen, Theme = AppThemes.Get("TabIconTheme") },
            RemoteFileTabViewModel => new SymbolIcon { Symbol = Symbol.DocumentEdit, Theme = AppThemes.Get("TabIconTheme") },
            BroadcastTabViewModel => new SymbolIcon { Symbol = Symbol.ServerMultiple, Theme = AppThemes.Get("TabIconTheme") },
            HostsTableTabViewModel => new SymbolIcon { Symbol = Symbol.Table, Theme = AppThemes.Get("TabIconTheme") },
            PveGuestTabViewModel => new SymbolIcon { Symbol = Symbol.Desktop, Theme = AppThemes.Get("TabIconTheme") },
            PveNodeTabViewModel => new SymbolIcon { Symbol = Symbol.Server, Theme = AppThemes.Get("TabIconTheme") },
            PveCloudProfileTabViewModel => new SymbolIcon { Symbol = Symbol.CloudArrowUp, Theme = AppThemes.Get("TabIconTheme") },
            PveClusterTabViewModel => new SymbolIcon { Symbol = Symbol.BuildingMultiple, Theme = AppThemes.Get("TabIconTheme") },
            PbsTabViewModel => new SymbolIcon { Symbol = Symbol.Archive, Theme = AppThemes.Get("TabIconTheme") },
            PveTopologyTabViewModel => new SymbolIcon { Symbol = Symbol.Organization, Theme = AppThemes.Get("TabIconTheme") },
            _ => null,
        };
        if (badge is not null) root.Children.Add(badge);
        var title = new TextBlock { Theme = AppThemes.Get("TabTitleTheme") };
        title.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(TabViewModel.Title)) { Source = tab });
        Grid.SetColumn(title, 1);
        root.Children.Add(title);
        var hint = new TextBlock { Theme = AppThemes.Get("TabHintTheme") };
        hint.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(TabViewModel.TitleHint)) { Source = tab });
        hint.Bind(IsVisibleProperty, new ReflectionBinding(nameof(TabViewModel.TitleHint)) { Source = tab, Converter = StringConverters.IsNotNullOrEmpty });
        Grid.SetColumn(hint, 2);
        root.Children.Add(hint);
        var avatars = new PresenceAvatars { ItemId = (tab.Item as TreeItem)?.Id, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(avatars, 3);
        root.Children.Add(avatars);
        var close = new Button { Theme = AppThemes.Get("TabButtonTheme"), Content = new SymbolIcon { Symbol = Symbol.Dismiss, FontSize = 12 }, Command = tab.CloseCommand };
        close.Bind(ToolTip.TipProperty, ShortcutKeys.TextBinding(AppShortcuts.CloseTab, "Close"));
        var pin = new Button { Theme = AppThemes.Get("TabButtonTheme"), Content = new SymbolIcon { Symbol = Symbol.Pin, FontSize = 12 }, Command = _main?.TogglePinCommand, CommandParameter = tab };
        ToolTip.SetTip(pin, "Pinned: click to unpin");
        var dot = new Ellipse { Theme = AppThemes.Get("DirtyDotTheme") };
        var state = new Panel { Theme = AppThemes.Get("TabStateTheme"), Children = { dot, close, pin } };
        Grid.SetColumn(state, 4);
        root.Children.Add(state);
        // Requests and folders: a card built as it opens, so it shows the current method, URL and state; other tabs: the title.
        ToolTip.SetTip(root, tab.Title);
        if (tab is RequestTabViewModel or FolderTabViewModel)
            ToolTip.AddToolTipOpeningHandler(root, (_, _) => ToolTip.SetTip(root, TabTip(tab)));

        ListBoxItem? item = null; // the strip item: its hover and selection pick the state too
        // Pinned: the pin. Otherwise close while hovered, or while selected unless dirty; else the dirty dot (hidden on hover).
        void ShowState()
        {
            bool hover = item?.IsPointerOver == true, selected = item?.IsSelected == true;
            pin.IsVisible = tab.IsPinned;
            close.IsVisible = !tab.IsPinned && (hover || selected && !tab.IsDirty);
            dot.IsVisible = !tab.IsPinned && !hover && tab.IsDirty;
        }
        void Sync(object? s, PropertyChangedEventArgs? e)
        {
            ShowState();
            if (e?.PropertyName == nameof(TabViewModel.Title)) {
                doc.Title = tab.Title; // floating window titles, selector
                AssignHints(_workspace?.Tabs ?? []);
            }
        }
        void ItemChanged(object? s, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == InputElement.IsPointerOverProperty || e.Property == ListBoxItem.IsSelectedProperty) ShowState();
        }
        Sync(null, null);
        root.AttachedToVisualTree += (_, _) =>
        {
            tab.PropertyChanged += Sync;
            item = root.FindAncestorOfType<ListBoxItem>();
            if (item is not null) item.PropertyChanged += ItemChanged;
            Sync(null, null);
        };
        root.DetachedFromVisualTree += (_, _) =>
        {
            tab.PropertyChanged -= Sync;
            if (item is not null) item.PropertyChanged -= ItemChanged;
            item = null;
        };
        // Middle-click closes, as in WPF and browsers.
        root.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Middle) return;
            tab.CloseCommand.Execute(null);
            e.Handled = true;
        };
        var menu = new ContextMenu();
        menu.Opening += (_, _) => FillTabMenu(menu, doc, tab);
        root.ContextMenu = menu;
        return root;
    }

    static ContentControl MethodBadge(RequestTabViewModel r)
    {
        var badge = new ContentControl { Theme = AppThemes.Get("MethodBadgeTheme"), MinWidth = 0, Margin = new Thickness(0, 0, 6, 0) };
        var text = new ReflectionBinding(nameof(RequestTabViewModel.Method)) { Source = r, Converter = new FuncValueConverter<string?, string>(m => CommandPaletteViewModel.Badge(r.Kind, m ?? "")) };
        badge.Bind(ContentControl.ContentProperty, text);
        badge.Bind(Converters.ThemeBrush.ForegroundProperty, new ReflectionBinding(nameof(RequestTabViewModel.Method))
        {
            Source = r,
            Converter = new FuncValueConverter<string?, string?>(m => MethodBrushes.Convert(CommandPaletteViewModel.Badge(r.Kind, m ?? ""), typeof(string), null, System.Globalization.CultureInfo.InvariantCulture) as string),
        });
        return badge;
    }

    static readonly Converters.MethodBrushConverter MethodBrushes = new();

    /// <summary>
    /// A request's or folder's hover card: method and name, the folders it sits in, the URL as written and, when it has variables,
    /// as it would be sent with the active environment (secrets masked), then unsaved / pinned. Wraps at a readable width.
    /// </summary>
    internal static Control TabTip(TabViewModel tab)
    {
        var card = new StackPanel { Spacing = 4, MaxWidth = 520 };
        var head = new DockPanel();
        if (tab is RequestTabViewModel badged)
        {
            var badge = MethodBadge(badged);
            badge.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(badge, Avalonia.Controls.Dock.Left);
            head.Children.Add(badge);
        }
        head.Children.Add(new TextBlock { Text = tab.Title, Theme = AppThemes.Get("BodyStrongTextTheme"), TextWrapping = TextWrapping.Wrap });
        card.Children.Add(head);
        if (tab.Item is TreeItem { Parent: not null } item)
            card.Children.Add(new TextBlock { Text = string.Join("  ›  ", item.Chain().SkipLast(1).Select(i => i.Name)), Theme = AppThemes.Get("HintTextTheme") });
        if (tab is RequestTabViewModel { Url.Length: > 0 } r)
        {
            card.Children.Add(new TextBlock { Text = r.Url, Theme = AppThemes.Get("MonoTextTheme"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
            if (r.Url.Contains("{{", StringComparison.Ordinal)
                && VariableMenu.Masked(VariableMenu.Context(r), VariableMenu.EnvironmentOf(r).Secrets).Resolve(r.Url) is var sent && sent != r.Url)
                card.Children.Add(new TextBlock { Text = "→ " + sent, Theme = AppThemes.Get("MonoHintTextTheme") });
        }
        var state = string.Join(" · ", new[] { tab.IsDirty ? "Unsaved changes" : null, tab.IsPinned ? "Pinned" : null }.OfType<string>());
        if (state.Length > 0) card.Children.Add(new TextBlock { Text = state, Theme = AppThemes.Get("CaptionTextTheme"), Margin = new Thickness(0, 4, 0, 0) });
        return card;
    }

    /// <summary>Tab context menu, filled each time it opens, as WPF's.</summary>
    void FillTabMenu(ContextMenu menu, IDockable doc, TabViewModel tab)
    {
        menu.Items.Clear();
        if (_main is not { } main) return;
        var siblings = (doc.Owner as IDock)?.VisibleDockables?.Where(_tabs.ContainsKey).Select(d => _tabs[d]).ToList() ?? [tab];
        var all = main.Workspace?.ShownTabs.ToList() ?? [];
        // What doesn't apply to this tab is left out rather than greyed (a terminal has no URL, a workspace without git no history).
        void Add(string header, Symbol icon, Shortcut? shortcut, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = new TextBlock { Text = header }, IsEnabled = enabled, Command = new RelayCommand(action), Icon = new SymbolIcon { Symbol = icon, FontSize = 16 } };
            if (shortcut is not null) item.InputGesture = ShortcutKeys.Gesture(shortcut);
            menu.Items.Add(item);
        }
        void Sep() { if (menu.Items.Count > 0 && menu.Items[^1] is not Separator) menu.Items.Add(new Separator()); }
        var right = siblings.IndexOf(tab) < siblings.Count - 1;
        Add("Close", Symbol.Dismiss, AppShortcuts.CloseTab, () => tab.CloseCommand.Execute(null));
        Add("Close others", Symbol.DismissSquareMultiple, null, () => _ = main.CloseTabsAsync(siblings.Where(t => t != tab && !t.IsPinned)), siblings.Count > 1);
        if (right) Add("Close to the right", Symbol.ArrowRight, null, () => _ = main.CloseTabsAsync(siblings.Skip(siblings.IndexOf(tab) + 1).Where(t => !t.IsPinned)));
        Add("Close all", Symbol.DismissCircle, null, () => _ = main.CloseTabsAsync(all.Where(t => !t.IsPinned)));
        if (all.Any(t => t.IsDirty)) Add("Close saved", Symbol.Save, null, () => _ = main.CloseTabsAsync(all.Where(t => !t.IsDirty && !t.IsPinned)));
        Add("Reopen closed tab", Symbol.ArrowUndo, AppShortcuts.ReopenTab, () => main.ReopenClosedTabCommand.Execute(null));
        Sep();
        Add(tab.IsPinned ? "Unpin tab" : "Pin tab", tab.IsPinned ? Symbol.PinOff : Symbol.Pin, null, () => main.TogglePinCommand.Execute(tab));
        if (tab.IsDirty) Add("Save", Symbol.Save, AppShortcuts.Save, () => tab.SaveCommand.Execute(null));
        if (tab is SqlQueryTabViewModel sql)
        {
            Add("New query on this connection", Symbol.DocumentAdd, null, () => sql.NewQueryHereCommand.Execute(null), sql.Connection is not null);
            Add("Save as new query…", Symbol.SaveCopy, null, () => sql.SaveQueryAsCommand.Execute(null));
        }
        if (tab.Item is TreeItem)
        {
            Add("Duplicate", Symbol.DocumentCopy, null, () => main.DuplicateTabCommand.Execute(tab));
            Add("Reveal in sidebar", Symbol.LocationArrow, null, () => main.RevealInSidebarCommand.Execute(tab));
        }
        if (tab is RequestTabViewModel) Add("Copy URL", Symbol.Link, null, () => main.CopyUrlCommand.Execute(tab));
        var item = WorkspaceViewModel.ItemOf(tab);
        if (main.Workspace?.Git is not null && item is not null)
        {
            Sep();
            Add("History…", Symbol.History, null, () => _ = main.Workspace?.ShowHistoryAsync(item));
            Add("Compare with…", Symbol.BranchCompare, null, () => main.CompareWithCommand.Execute(tab));
            Add("Blame", Symbol.PersonClock, null, () => main.BlameCommand.Execute(tab));
        }
        Sep();
        if (siblings.Count > 1)
        {
            Add("Split right", Symbol.SplitVertical, null, () => _factory.NewHorizontalDocumentDock(doc));
            Add("Split down", Symbol.SplitHorizontal, null, () => _factory.NewVerticalDocumentDock(doc));
        }
        Add("Float", Symbol.WindowNew, null, () => _factory.FloatDockable(doc));
    }

    // ---- Panels ----

    /// <summary>Docked, floating or auto-hidden: anything but hidden.</summary>
    public bool IsPanelVisible(string id) => Root is { } root && root.HiddenDockables?.Any(d => d.Id == id) != true;

    /// <summary>An auto-hidden panel (the console by default) opens or closes its flyout; hiding it would drop even its edge tab.</summary>
    public void TogglePanel(string id)
    {
        if (Root is not { } root) return;
        if (!IsPanelVisible(id)) ShowPanel(id);
        else if (Find(root, id) is { } panel)
        {
            if (_factory.IsDockablePinned(panel, root)) _factory.TogglePreviewPinnedDockable(panel);
            else if (panel.Owner is IDock { ActiveDockable: { } active } && active != panel) ShowPanel(id); // a tab behind another: bring it forward
            else _factory.HideDockable(panel);
        }
    }

    void ShowPanel(string id)
    {
        if (Root is not { } root) return;
        if (!IsPanelVisible(id)) _factory.RestoreDockable(id);
        if (Find(root, id) is { } panel)
        {
            if (_factory.IsDockablePinned(panel, root)) _factory.PreviewPinnedDockable(panel);
            _factory.SetActiveDockable(panel);
            if (panel.Owner is IDock owner) _factory.SetFocusedDockable(owner, panel);
        }
    }

    void FocusSidebarSearch()
    {
        ShowPanel(SidebarId);
        // After the pane (or auto-hide flyout) is laid out.
        Dispatcher.UIThread.Post(() => _sidebarView?.FocusSearch(), DispatcherPriority.Loaded);
    }

    public void ResetLayout() => Apply(null);

    // ---- Layout persistence ----

    /// <summary>Applies the saved layout (read and parsed off the UI thread), or the built-in one if there is none or it is unreadable.</summary>
    public async Task RestoreLayoutAsync()
    {
        var t = Perf.Now;
        Apply(await Task.Run(Load));
        Perf.Log("dock layout restored", t);
        // The serializer builds its type metadata on first use: ~150-250 ms, which SaveLayoutAsync (closing, switching workspace)
        // would otherwise pay on the UI thread. Build it now on the pool, over a fresh layout no one else touches.
        var warm = _factory.CreateLayout();
        _ = Task.Run(() => Serializer.Serialize(warm));
    }

    static IRootDock? Load()
    {
        try
        {
            if (!File.Exists(LayoutPath)) return null;
            var root = Serializer.Deserialize<IRootDock>(File.ReadAllText(LayoutPath));
            // A layout from an older build that lost a pane: start over rather than show a shell without it.
            return root is not null && Find(root, SidebarId) is not null && Find(root, ConsoleId) is not null && Find(root, DocumentsId) is IDocumentDock ? root : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Serializes on the UI thread (the live model), writes on the pool: temp file + rename, so a crash never leaves a torn file.</summary>
    public async Task SaveLayoutAsync()
    {
        if (Root is not { } root) return;
        var json = Serializer.Serialize(root);
        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LayoutPath)!);
                File.WriteAllText(LayoutPath + ".tmp", json);
                File.Move(LayoutPath + ".tmp", LayoutPath, overwrite: true);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* layout is best effort */ }
    }

    void Apply(IRootDock? saved)
    {
        var root = saved ?? _factory.CreateLayout();
        // Documents never come from the layout file: tabs come back from the session.
        StripDocuments(root);
        _tabs.Clear();
        // A layout saved before a sidebar pane existed: add it as a tab next to the sidebar.
        // Also a plugin enabled since the layout was saved.
        foreach (var (id, title, _) in AllPanes)
            if (Find(root, id) is { } known) known.Title = title; // a plugin update can rename its pane
            else if (Find(root, SidebarId) is { Owner: IDock sidebarDock })
                sidebarDock.VisibleDockables?.Add(new Tool { Id = id, Title = title, CanClose = false, Owner = sidebarDock, Factory = _factory });
        _dock.Layout = root;
        RemoveGonePluginPanes(root);
        if (Find(root, ConsoleId) is { } console)
        {
            // As in WPF, the console starts auto-hidden at the bottom edge.
            if (saved is null) _factory.PinDockable(console);
            // Pinned bounds are not in the layout file, and Dock sizes a pane without them from its content: the near-empty console
            // would open as a 50px header strip over the sidebar's last rows. Give its auto-hide flyout a real height.
            console.GetPinnedBounds(out var x, out var y, out var width, out var height);
            if (!(height >= MinConsoleHeight)) console.SetPinnedBounds(x, y, width, ConsoleHeight);
        }
        RebuildDocuments();
    }

    /// <summary>Removes every document from the (not yet attached) layout, including split-off docks and floating windows.</summary>
    // NOTE: an emptied split-off document dock or floating window stays in the layout until the user closes it; collapse them here
    // if that shows up in practice.
    static void StripDocuments(IDockable dockable)
    {
        if (dockable is IDock { VisibleDockables: { } children } dock)
        {
            // Tools implement IDocument too (they can dock as documents): strip documents proper only.
            foreach (var doc in children.Where(IsDocument).ToList()) children.Remove(doc);
            if (dock.ActiveDockable is { } active && IsDocument(active)) dock.ActiveDockable = null;
            foreach (var child in children.ToList()) StripDocuments(child);
        }
        if (dockable is IRootDock root)
            foreach (var window in root.Windows ?? [])
                if (window.Layout is { } layout) StripDocuments(layout);
    }

    static bool IsDocument(IDockable dockable) => dockable is IDocument and not ITool;

    static IEnumerable<IDockable> ChildrenOf(IDockable dockable)
    {
        IEnumerable<IDockable> children = dockable is IDock dock ? dock.VisibleDockables ?? [] : [];
        return dockable is IRootDock root
            ? children.Concat(root.HiddenDockables ?? []).Concat(root.BottomPinnedDockables ?? []).Concat(root.LeftPinnedDockables ?? [])
                .Concat(root.RightPinnedDockables ?? []).Concat(root.TopPinnedDockables ?? [])
                .Concat(root.Windows?.Select(w => w.Layout).OfType<IDockable>() ?? [])
            : children;
    }

    internal static IDockable? Find(IDockable dockable, string id)
    {
        if (dockable.Id == id) return dockable;
        foreach (var child in ChildrenOf(dockable))
            if (Find(child, id) is { } found) return found;
        return null;
    }

    /// <summary>Panes in a saved layout whose plugin is disabled, uninstalled or off in safe mode: they go, and whatever only held them collapses.</summary>
    // NOTE: the layout saved at exit then no longer mentions them, so a plugin enabled again comes back as a tab next to the sidebar rather than where it was.
    // Keeping the place would need the layout to hold panes the shell can't host; a side list of gone panes' places would do it.
    void RemoveGonePluginPanes(IRootDock root)
    {
        List<IDockable> gone = [];
        void Collect(IDockable dockable)
        {
            foreach (var child in ChildrenOf(dockable))
            {
                if (child.Id?.StartsWith(PluginService.ContributionPrefix, StringComparison.Ordinal) == true && PluginService.Current?.Panes.Any(p => p.ToolId == child.Id) != true) gone.Add(child);
                else Collect(child);
            }
        }
        Collect(root);
        foreach (var pane in gone)
        {
            // Hidden and pinned lists have their own removal; everything else is a plain child of a dock.
            if (root.HiddenDockables?.Remove(pane) == true || root.LeftPinnedDockables?.Remove(pane) == true || root.RightPinnedDockables?.Remove(pane) == true
                || root.TopPinnedDockables?.Remove(pane) == true || root.BottomPinnedDockables?.Remove(pane) == true) continue;
            if (pane.Owner is IDock owner && owner.ActiveDockable == pane) owner.ActiveDockable = owner.VisibleDockables?.FirstOrDefault(d => d != pane);
            _factory.RemoveDockable(pane, collapse: true);
        }
    }

    sealed class ShellDockFactory : Factory
    {
        public ShellDockFactory() => DefaultHostWindowLocator = () => new HostWindow();

        /// <summary>The built-in layout ("Reset layout"): sidebar | documents over a bottom console dock.</summary>
        public override IRootDock CreateLayout()
        {
            var panes = AllPanes.Select(p => (IDockable)new Tool { Id = p.Id, Title = p.Title, CanClose = false }).ToArray();
            var console = new Tool { Id = ConsoleId, Title = "Console", CanClose = false };
            var left = new ToolDock
            {
                Id = "left", Proportion = 0.22, Alignment = Alignment.Left,
                VisibleDockables = CreateList(panes), ActiveDockable = panes[0],
            };
            var bottom = new ToolDock
            {
                Id = "bottom", Proportion = 0.25, Alignment = Alignment.Bottom,
                VisibleDockables = CreateList<IDockable>(console), ActiveDockable = console,
            };
            var documents = new DocumentDock
            {
                Id = DocumentsId, IsCollapsable = false, CanCreateDocument = false,
                VisibleDockables = CreateList<IDockable>(),
            };
            var right = new ProportionalDock
            {
                Id = "main", Orientation = DockOrientation.Vertical,
                VisibleDockables = CreateList<IDockable>(documents, new ProportionalDockSplitter(), bottom), ActiveDockable = documents,
            };
            var body = new ProportionalDock
            {
                Id = "body", Orientation = DockOrientation.Horizontal,
                VisibleDockables = CreateList<IDockable>(left, new ProportionalDockSplitter(), right), ActiveDockable = right,
            };
            var root = CreateRootDock();
            root.Id = "root";
            root.IsCollapsable = false;
            root.VisibleDockables = CreateList<IDockable>(body);
            root.ActiveDockable = root.DefaultDockable = body;
            return root;
        }
    }
}
