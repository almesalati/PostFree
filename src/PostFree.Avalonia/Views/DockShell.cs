using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.Json;
using Avalonia;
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
/// context menu, the Dock theme brushes and layout persistence in ApplicationData/PostFree.Avalonia/layout.json (tools only;
/// documents come back from the session).
/// </summary>
public sealed class DockShell : UserControl
{
    public const string SidebarId = MainViewModel.SidebarPanel, ConsoleId = MainViewModel.ConsolePanel, DocumentsId = "documents";

    static readonly string LayoutPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Program.AppDataFolder, "layout.json");

    static readonly DockSerializer Serializer = new();

    public static IReadOnlyList<Shortcut> EmptyHints { get; } =
        [AppShortcuts.NewRequest, AppShortcuts.QuickOpen, AppShortcuts.CommandPalette, AppShortcuts.ToggleSidebar, AppShortcuts.CheatSheet];

    readonly ShellDockFactory _factory = new();
    readonly DockControl _dock = new() { InitializeLayout = true, InitializeFactory = true };
    /// <summary>Document → the tab it shows. Kept out of the model (Context) so the layout file never serializes a view-model.</summary>
    readonly Dictionary<IDockable, TabViewModel> _tabs = [];
    MainViewModel? _main;
    WorkspaceViewModel? _workspace;
    SidebarView? _sidebarView;
    bool _syncing;

    public DockShell()
    {
        _dock.Factory = _factory;
        var notice = new FAInfoBar { Title = "Workspace", Severity = FAInfoBarSeverity.Warning, IsClosable = true, Classes = { "shellNotice" } };
        notice.Bind(FAInfoBar.MessageProperty, new ReflectionBinding("Workspace.Notice") { FallbackValue = "" });
        notice.Bind(FAInfoBar.IsOpenProperty, new ReflectionBinding("Workspace.HasNotice") { Mode = BindingMode.TwoWay, FallbackValue = false });
        DockPanel.SetDock(notice, Avalonia.Controls.Dock.Top);
        Content = new DockPanel { Children = { notice, _dock } };
        ApplyDockBrushes();
        RegisterTemplates();
        _factory.ActiveDockableChanged += (_, e) => OnActiveDockable(e.Dockable);
        _factory.DockableClosed += (_, e) => OnDockableClosed(e.Dockable);
        DataContextChanged += (_, _) => Attach(DataContext as MainViewModel);
    }

    IRootDock? Root => _dock.Layout as IRootDock;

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
        }
        _workspace = workspace;
        if (workspace is not null)
        {
            workspace.Tabs.CollectionChanged += OnTabsChanged;
            workspace.PropertyChanged += OnWorkspaceChanged;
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
            foreach (var tab in _workspace?.Tabs ?? []) AddDocument(tab, -1);
        }
        finally { _syncing = false; }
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
                if (DocumentOf(tab) is { } doc) RemoveDocument(doc);
            var index = e.NewStartingIndex;
            foreach (TabViewModel tab in e.NewItems ?? Array.Empty<TabViewModel>()) AddDocument(tab, index < 0 ? -1 : index++);
        }
        finally { _syncing = false; }
        Select(_workspace?.SelectedTab);
    }

    void OnWorkspaceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.SelectedTab)) Select(_workspace?.SelectedTab);
    }

    void AddDocument(TabViewModel tab, int index)
    {
        if (Root is not { } root || Find(root, DocumentsId) is not IDock documents) return;
        // The header has its own close button (which asks about unsaved edits); Dock's close glyph stays hidden.
        var doc = new Document { Id = "tab", Title = tab.Title, CanClose = false };
        _tabs[doc] = tab;
        if (index >= 0 && index <= (documents.VisibleDockables?.Count ?? 0)) _factory.InsertDockable(documents, doc, index);
        else _factory.AddDockable(documents, doc);
    }

    void RemoveDocument(IDockable doc)
    {
        _tabs.Remove(doc);
        if (doc.Owner is not null) _factory.RemoveDockable(doc, collapse: true);
    }

    IDockable? DocumentOf(TabViewModel? tab) => tab is null ? null : _tabs.FirstOrDefault(p => p.Value == tab).Key;

    void Select(TabViewModel? tab)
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
            ConsoleId => Host("Workspace.SelectedTab.Response", ConsoleTemplate),
            _ => null,
        }));
        app.DataTemplates.Add(new FuncDataTemplate<Document>((doc, _) =>
            doc is not null && _tabs.TryGetValue(doc, out var tab) ? Card(new ContentControl { Content = new DocumentChrome { DataContext = tab } }) : null));
        // Tab headers: badge, title, dirty dot, close / pin (Views/ShellStyles.axaml shows one of them per state).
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
        var host = new ContentControl { ContentTemplate = template, Classes = { "paneHost" } };
        host.Bind(DataContextProperty, this.GetObservable(DataContextProperty));
        host.Bind(ContentControl.ContentProperty, new ReflectionBinding(path) { FallbackValue = null });
        return Card(host);
    }

    static T Card<T>(T control) where T : ContentControl
    {
        control.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        control.VerticalContentAlignment = VerticalAlignment.Stretch;
        control.Bind(TemplatedControl.BackgroundProperty, control.GetResourceObservable("CardBackgroundFillColorDefaultBrush"));
        return control;
    }

    /// <summary>The console pane: the selected request's script console (its response), or a hint.</summary>
    static readonly IDataTemplate ConsoleTemplate = new FuncDataTemplate<ResponseViewModel?>((response, _) =>
    {
        var list = new ListBox { Classes = { "consoleList" } };
        list.Bind(ItemsControl.ItemsSourceProperty, new ReflectionBinding(nameof(ResponseViewModel.ConsoleLines)));
        list.ItemTemplate = new FuncDataTemplate<ConsoleLine>((line, _) => new TextBlock { Text = line?.Text, Classes = { "monoText", "consoleLine", line?.Level ?? "" } });
        var hint = new TextBlock { Text = "Script console output of the active request shows here after a send.", Classes = { "hintText", "paneHint" } };
        hint.Bind(IsVisibleProperty, new ReflectionBinding("ConsoleLines.Count") { Converter = new FuncValueConverter<int, bool>(n => n == 0), FallbackValue = true });
        return new Panel { Children = { list, hint } };
    }, supportsRecycling: true);

    static Control EmptyHintsView(IReadOnlyList<Shortcut> shortcuts)
    {
        var rows = new StackPanel { Classes = { "emptyHints" }, IsHitTestVisible = false };
        rows.Children.Add(new SymbolIcon { Symbol = Symbol.Send, Classes = { "heroIcon" } });
        foreach (var s in shortcuts)
        {
            var row = new Grid { ColumnDefinitions = new("*,*"), Classes = { "emptyHintRow" } };
            row.Children.Add(new TextBlock { Text = s.Action, Classes = { "emptyHintAction" } });
            var keys = new Border { Classes = { "keyCap" }, Child = new TextBlock { Text = s.Keys } };
            Grid.SetColumn(keys, 1);
            row.Children.Add(keys);
            rows.Children.Add(row);
        }
        return rows;
    }

    /// <summary>Tab header. Classes carry the state (dirty, pinned); ShellStyles.axaml picks dot, close or pin from them and :selected.</summary>
    Control Header(IDockable? doc)
    {
        if (doc is null || !_tabs.TryGetValue(doc, out var tab)) return new TextBlock { Text = doc?.Title };
        var root = new Grid { ColumnDefinitions = new("Auto,*,Auto,Auto"), Classes = { "docTab" }, Background = Brushes.Transparent };
        Control? badge = tab switch
        {
            RequestTabViewModel r => MethodBadge(r),
            FolderTabViewModel => new SymbolIcon { Symbol = Symbol.Folder, Classes = { "tabIcon" } },
            EnvironmentsTabViewModel => new SymbolIcon { Symbol = Symbol.Globe, Classes = { "tabIcon" } },
            _ => null,
        };
        if (badge is not null) root.Children.Add(badge);
        var title = new TextBlock { Classes = { "tabTitle" } };
        title.Bind(TextBlock.TextProperty, new ReflectionBinding(nameof(TabViewModel.Title)) { Source = tab });
        Grid.SetColumn(title, 1);
        root.Children.Add(title);
        var avatars = new PresenceAvatars { ItemId = (tab.Item as TreeItem)?.Id, Classes = { "tabPresence" } };
        Grid.SetColumn(avatars, 2);
        root.Children.Add(avatars);
        var close = new Button { Classes = { "tabButton", "tabClose" }, Content = new SymbolIcon { Symbol = Symbol.Dismiss }, Command = tab.CloseCommand };
        ToolTip.SetTip(close, $"Close ({AppShortcuts.CloseTab.Keys})");
        var pin = new Button { Classes = { "tabButton", "tabPin" }, Content = new SymbolIcon { Symbol = Symbol.Pin }, Command = _main?.TogglePinCommand, CommandParameter = tab };
        ToolTip.SetTip(pin, "Pinned: click to unpin");
        var state = new Panel { Classes = { "tabState" }, Children = { new Ellipse { Classes = { "dirtyDot" } }, close, pin } };
        Grid.SetColumn(state, 3);
        root.Children.Add(state);
        ToolTip.SetTip(root, tab switch
        {
            RequestTabViewModel r => $"{PathOf(r.ItemModel)}\n{r.Method} {r.Url}",
            FolderTabViewModel f => PathOf(f.ItemModel),
            _ => tab.Title,
        });

        void Sync(object? s, PropertyChangedEventArgs? e)
        {
            root.Classes.Set("dirty", tab.IsDirty);
            root.Classes.Set("pinned", tab.IsPinned);
            if (e?.PropertyName == nameof(TabViewModel.Title)) doc.Title = tab.Title; // floating window titles, selector
        }
        Sync(null, null);
        root.AttachedToVisualTree += (_, _) => { tab.PropertyChanged += Sync; Sync(null, null); };
        root.DetachedFromVisualTree += (_, _) => tab.PropertyChanged -= Sync;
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
        var badge = new ContentControl { Classes = { "methodBadge", "tabBadge" } };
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

    static string PathOf(TreeItem item) => string.Join(" / ", item.Chain().Select(i => i.Name));

    /// <summary>Tab context menu, filled each time it opens, as WPF's.</summary>
    void FillTabMenu(ContextMenu menu, IDockable doc, TabViewModel tab)
    {
        menu.Items.Clear();
        if (_main is not { } main) return;
        var siblings = (doc.Owner as IDock)?.VisibleDockables?.Where(_tabs.ContainsKey).Select(d => _tabs[d]).ToList() ?? [tab];
        var all = main.Workspace?.Tabs.ToList() ?? [];
        void Add(string header, Shortcut? shortcut, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = new TextBlock { Text = header }, IsEnabled = enabled, Command = new RelayCommand(action) };
            if (shortcut is not null && ShellMenu.Gestures(shortcut).FirstOrDefault() is { } gesture) item.InputGesture = gesture;
            menu.Items.Add(item);
        }
        Add("Close", AppShortcuts.CloseTab, () => tab.CloseCommand.Execute(null));
        Add("Close others", null, () => _ = main.CloseTabsAsync(siblings.Where(t => t != tab && !t.IsPinned)));
        Add("Close to the right", null, () => _ = main.CloseTabsAsync(siblings.Skip(siblings.IndexOf(tab) + 1).Where(t => !t.IsPinned)),
            siblings.IndexOf(tab) < siblings.Count - 1);
        Add("Close all", null, () => _ = main.CloseTabsAsync(all.Where(t => !t.IsPinned)));
        Add("Close saved", null, () => _ = main.CloseTabsAsync(all.Where(t => !t.IsDirty && !t.IsPinned)));
        menu.Items.Add(new Separator());
        Add(tab.IsPinned ? "Unpin tab" : "Pin tab", null, () => main.TogglePinCommand.Execute(tab));
        Add("Duplicate", null, () => main.DuplicateTabCommand.Execute(tab), tab.Item is TreeItem);
        Add("Reveal in sidebar", null, () => main.RevealInSidebarCommand.Execute(tab), tab.Item is TreeItem);
        Add("Copy URL", null, () => main.CopyUrlCommand.Execute(tab), tab is RequestTabViewModel);
        menu.Items.Add(new Separator());
        Add("Split right", null, () => _factory.NewHorizontalDocumentDock(doc), siblings.Count > 1);
        Add("Split down", null, () => _factory.NewVerticalDocumentDock(doc), siblings.Count > 1);
        Add("Float", null, () => _factory.FloatDockable(doc));
    }

    // ---- Panels ----

    /// <summary>Docked, floating or auto-hidden: anything but hidden.</summary>
    public bool IsPanelVisible(string id) => Root is { } root && root.HiddenDockables?.Any(d => d.Id == id) != true;

    public void TogglePanel(string id)
    {
        if (Root is not { } root) return;
        if (!IsPanelVisible(id)) _factory.RestoreDockable(id);
        else if (Find(root, id) is { } panel) _factory.HideDockable(panel);
    }

    void ShowPanel(string id)
    {
        if (Root is not { } root) return;
        if (!IsPanelVisible(id)) _factory.RestoreDockable(id);
        if (Find(root, id) is { } panel)
        {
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
        _dock.Layout = root;
        // As in WPF, the console starts auto-hidden at the bottom edge.
        if (saved is null && Find(root, ConsoleId) is { } console) _factory.PinDockable(console);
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

    static IDockable? Find(IDockable dockable, string id)
    {
        if (dockable.Id == id) return dockable;
        IEnumerable<IDockable> children = dockable is IDock dock ? dock.VisibleDockables ?? [] : [];
        if (dockable is IRootDock root)
            children = children.Concat(root.HiddenDockables ?? []).Concat(root.BottomPinnedDockables ?? []).Concat(root.LeftPinnedDockables ?? [])
                .Concat(root.RightPinnedDockables ?? []).Concat(root.TopPinnedDockables ?? [])
                .Concat(root.Windows?.Select(w => w.Layout).OfType<IDockable>() ?? []);
        foreach (var child in children)
            if (Find(child, id) is { } found) return found;
        return null;
    }

    sealed class ShellDockFactory : Factory
    {
        public ShellDockFactory() => DefaultHostWindowLocator = () => new HostWindow();

        /// <summary>The built-in layout ("Reset layout"): sidebar | documents over a bottom console dock.</summary>
        public override IRootDock CreateLayout()
        {
            var sidebar = new Tool { Id = SidebarId, Title = "Collections", CanClose = false };
            var console = new Tool { Id = ConsoleId, Title = "Console", CanClose = false };
            var left = new ToolDock
            {
                Id = "left", Proportion = 0.22, Alignment = Alignment.Left,
                VisibleDockables = CreateList<IDockable>(sidebar), ActiveDockable = sidebar,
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

    // ---- Theme ----

    /// <summary>
    /// Dock.Avalonia.Themes.Fluent draws with the built-in Fluent theme's colours (RegionColor, SystemBaseHighColor, …), which
    /// FluentAvalonia doesn't define. Its semantic brushes are re-pointed at the WinUI brushes, per theme variant, as the WPF
    /// DockShell does for AvalonDock's VS2013 theme: the dock sits on the window backdrop, panes on the card layer.
    /// </summary>
    static void ApplyDockBrushes()
    {
        if (Application.Current is not { } app || app.Resources.MergedDictionaries.OfType<ResourceDictionary>().Any(d => d.ContainsKey(DockBrushesMarker))) return;
        var dock = new ResourceDictionary { [DockBrushesMarker] = true };
        foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var themed = new ResourceDictionary();
            foreach (var (key, resource) in BrushMap)
                if (resource is null) themed[key] = Brushes.Transparent;
                else if (app.TryGetResource(resource, variant, out var brush)) themed[key] = brush;
            dock.ThemeDictionaries[variant] = themed;
        }
        app.Resources.MergedDictionaries.Add(dock);
    }

    const string DockBrushesMarker = "PostFree.DockBrushes";

    /// <summary>Dock theme brush → WinUI brush (null: transparent).</summary>
    static readonly (string Key, string? Resource)[] BrushMap =
    [
        ("DockThemeBackgroundBrush", null),
        ("DockSurfaceWorkbenchBrush", null),
        // Pane surfaces stay transparent: the slot hosts paint the card layer themselves (as WPF's DocumentChrome and console
        // pane), so it is never stacked twice (the sidebar sits on both the sidebar and the panel surface).
        ("DockSurfaceSidebarBrush", null),
        ("DockSurfacePanelBrush", null),
        ("DockSurfaceEditorBrush", null),
        ("DockSurfaceHeaderBrush", null),
        ("DockSurfaceHeaderActiveBrush", "SubtleFillColorSecondaryBrush"),
        ("DockThemeForegroundBrush", "TextFillColorPrimaryBrush"),
        ("DockThemeControlBackgroundBrush", "ControlFillColorDefaultBrush"),
        ("DockThemeBorderLowBrush", "DividerStrokeColorDefaultBrush"),
        ("DockBorderSubtleBrush", "DividerStrokeColorDefaultBrush"),
        ("DockBorderStrongBrush", "ControlStrokeColorDefaultBrush"),
        ("DockSeparatorBrush", "DividerStrokeColorDefaultBrush"),
        ("DockDocumentContentBorderBrush", "DividerStrokeColorDefaultBrush"),

        ("DockThemeAccentBrush", "AccentFillColorDefaultBrush"),
        ("DockApplicationAccentBrushLow", "AccentFillColorTertiaryBrush"),
        ("DockApplicationAccentBrushMed", "AccentFillColorSecondaryBrush"),
        ("DockApplicationAccentBrushHigh", "AccentFillColorDefaultBrush"),
        ("DockApplicationAccentBrushIndicator", "AccentFillColorDefaultBrush"),
        ("DockApplicationAccentForegroundBrush", "TextOnAccentFillColorPrimaryBrush"),
        ("DockTargetIndicatorBrush", "AccentFillColorDefaultBrush"),
        ("DockSelectorOverlayBackdropBrush", "SmokeFillColorDefaultBrush"),

        ("DockTabBackgroundBrush", null),
        ("DockTabForegroundBrush", "TextFillColorSecondaryBrush"),
        ("DockTabHoverBackgroundBrush", "SubtleFillColorSecondaryBrush"),
        ("DockTabActiveBackgroundBrush", "CardBackgroundFillColorDefaultBrush"),
        ("DockTabActiveForegroundBrush", "TextFillColorPrimaryBrush"),
        ("DockTabSelectedForegroundBrush", "TextFillColorPrimaryBrush"),
        ("DockTabActiveIndicatorBrush", "AccentFillColorDefaultBrush"),
        ("DockTabCloseHoverBackgroundBrush", "SubtleFillColorTertiaryBrush"),
        ("DockDocumentTabStripBackgroundBrush", null),
        ("DockDocumentTabSelectedForegroundBrush", "TextFillColorPrimaryBrush"),
        ("DockDocumentTabPointerOverForegroundBrush", "TextFillColorPrimaryBrush"),
        ("DockDocumentTabCloseSelectedForegroundBrush", "TextFillColorPrimaryBrush"),
        ("DockDocumentTabClosePointerOverForegroundBrush", "TextFillColorPrimaryBrush"),

        ("DockSplitterIdleBrush", null),
        ("DockSplitterHoverBrush", "ControlStrokeColorDefaultBrush"),
        ("DockSplitterDragBrush", "AccentFillColorDefaultBrush"),

        ("DockChromeGripBrush", null),
        ("DockToolChromeIconBrush", "TextFillColorSecondaryBrush"),
        ("DockChromeButtonForegroundBrush", "TextFillColorSecondaryBrush"),
        ("DockChromeButtonHoverBackgroundBrush", "SubtleFillColorSecondaryBrush"),
        ("DockChromeButtonPressedBackgroundBrush", "SubtleFillColorTertiaryBrush"),
        ("DockChromeButtonDangerHoverBrush", "SystemFillColorCriticalBrush"),

        ("DockWindowChromeBackgroundBrush", "SolidBackgroundFillColorBaseBrush"),
        ("DockWindowChromeTitleBarBackgroundBrush", "SolidBackgroundFillColorBaseBrush"),
        ("DockWindowChromeBorderBrush", "SurfaceStrokeColorFlyoutBrush"),
        ("DockWindowChromeForegroundBrush", "TextFillColorPrimaryBrush"),
    ];
}
