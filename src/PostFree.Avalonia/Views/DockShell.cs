using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Mvvm;
using Dock.Model.Mvvm.Controls;
using Dock.Serializer.SystemTextJson;
using DockOrientation = Dock.Model.Core.Orientation;

namespace PostFree.Desktop.Views;

/// <summary>Placeholder content of a pane slot (rendered as hint text) until the real view-model goes in.</summary>
public sealed record PanePlaceholder(string Text);

/// <summary>
/// The docking area, as the WPF app's DockShell: a sidebar tool on the left, the request documents, and the console auto-hidden
/// at the bottom (the response is part of each request document, as in WPF's RequestView). Owns the Dock theme brushes and
/// layout persistence in ApplicationData/PostFree.Avalonia/layout.json (tools only; documents come back from the session).
/// </summary>
// NOTE: pane content is placeholder. Planned bindings once MainViewModel is linked (MainWindow sets DataContext = MainViewModel):
// SidebarContent and ConsoleContent take view-models (the main view-model / the selected tab's response console), rendered by
// DataTemplates; documents mirror Workspace.Tabs (one Document per TabViewModel, Context = the tab, a template per tab kind as
// WPF's TabTemplateSelector), with the factory's active-dockable change feeding SelectedTab; MainViewModel.ViewAction calls
// TogglePanel / ResetLayout, and MainViewModel.IsPanelVisible = IsPanelVisible.
public sealed class DockShell : UserControl
{
    public const string SidebarId = "sidebar", ConsoleId = "console", DocumentsId = "documents";

    static readonly string LayoutPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Program.AppDataFolder, "layout.json");

    static readonly DockSerializer Serializer = new();

    public static readonly StyledProperty<object?> SidebarContentProperty =
        AvaloniaProperty.Register<DockShell, object?>(nameof(SidebarContent), new PanePlaceholder("Collections: the sidebar goes here."));

    public static readonly StyledProperty<object?> ConsoleContentProperty =
        AvaloniaProperty.Register<DockShell, object?>(nameof(ConsoleContent),
            new PanePlaceholder("Script console output of the active request shows here after a send."));

    /// <summary>Sidebar pane content (a view-model with a DataTemplate, or a placeholder).</summary>
    public object? SidebarContent { get => GetValue(SidebarContentProperty); set => SetValue(SidebarContentProperty, value); }

    /// <summary>Console pane content (a view-model with a DataTemplate, or a placeholder).</summary>
    public object? ConsoleContent { get => GetValue(ConsoleContentProperty); set => SetValue(ConsoleContentProperty, value); }

    readonly ShellDockFactory _factory = new();
    readonly DockControl _dock = new() { InitializeLayout = true, InitializeFactory = true };

    public DockShell()
    {
        _dock.Factory = _factory;
        Content = _dock;
        ApplyDockBrushes();
        RegisterTemplates();
    }

    IRootDock? Root => _dock.Layout as IRootDock;

    // ---- Content ----

    /// <summary>
    /// Pane content by dockable: a fresh host per template build, bound to the slot, so Dock can re-host a pane (floating window,
    /// drag preview, restored layout) without a control ending up with two parents.
    /// </summary>
    // NOTE: registered on the Application, not on this control, so floating windows (their own visual roots) find them too.
    // That assumes one DockShell per process, as the WPF app has; per-window templates are needed if a second main window comes.
    void RegisterTemplates()
    {
        if (Application.Current is not { } app) return;
        app.DataTemplates.Add(new FuncDataTemplate<Tool>((tool, _) => tool?.Id switch
        {
            SidebarId => Host(SidebarContentProperty),
            ConsoleId => Host(ConsoleContentProperty),
            _ => null,
        }));
        app.DataTemplates.Add(new FuncDataTemplate<Document>((_, _) => RequestPlaceholder()));
        app.DataTemplates.Add(new FuncDataTemplate<PanePlaceholder>((p, _) =>
            new TextBlock { Text = p?.Text, Classes = { "hintText" }, Margin = new(12) }));
    }

    const string CardBrush = "CardBackgroundFillColorDefaultBrush";

    ContentControl Host(StyledProperty<object?> slot)
    {
        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        host.Bind(ContentControl.ContentProperty, this.GetObservable(slot));
        host.Bind(BackgroundProperty, host.GetResourceObservable(CardBrush));
        return host;
    }

    /// <summary>A request document: request above response with a splitter, as WPF's RequestView (SplitPane).</summary>
    // NOTE: replaced by the per-kind document templates (RequestView, WebSocketView, GrpcView, FolderView, EnvironmentsView).
    static Grid RequestPlaceholder()
    {
        var grid = new Grid { RowDefinitions = new("*,Auto,*") };
        grid.Bind(Panel.BackgroundProperty, grid.GetResourceObservable(CardBrush));
        grid.Children.Add(new TextBlock { Text = "Request: URL bar, params, headers, body.", Classes = { "hintText" }, Margin = new(12) });
        var splitter = new GridSplitter { Height = 5, Background = Brushes.Transparent, ResizeDirection = Avalonia.Controls.GridResizeDirection.Rows };
        Grid.SetRow(splitter, 1);
        grid.Children.Add(splitter);
        var response = new Border { BorderThickness = new(0, 1, 0, 0), Child = new TextBlock { Text = "Response: body, headers, cookies, tests.", Classes = { "hintText" }, Margin = new(12) } };
        response.Bind(Border.BorderBrushProperty, response.GetResourceObservable("DividerStrokeColorDefaultBrush"));
        Grid.SetRow(response, 2);
        grid.Children.Add(response);
        return grid;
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
            return root is not null && Contains(root, SidebarId) && Contains(root, ConsoleId) && Contains(root, DocumentsId) ? root : null;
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
        // NOTE: only the main document dock is reset; a document saved in a floating window or a split-off document dock comes back
        // as a placeholder. Strip every IDocument from the saved tree once real tabs are bound.
        if (Find(root, DocumentsId) is IDocumentDock documents)
        {
            var doc = new Document { Id = "request", Title = "New request" };
            documents.VisibleDockables = _factory.CreateList<IDockable>(doc);
            documents.ActiveDockable = doc;
        }
        _dock.Layout = root;
        // As in WPF, the console starts auto-hidden at the bottom edge.
        if (saved is null && Find(root, ConsoleId) is { } console) _factory.PinDockable(console);
    }

    static bool Contains(IDockable root, string id) => Find(root, id) is not null;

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
                EmptyContent = new PanePlaceholder("No open requests. New request: Ctrl+N; quick open: Ctrl+P."),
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
