using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;
using AvalonDock;
using AvalonDock.Controls;
using AvalonDock.Core;
using AvalonDock.Core.Serialization.Dto;
using AvalonDock.Layout;
using AvalonDock.Themes;
using AvalonDock.Themes.VS2013.Themes;
using PostFree.Core.Model;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;
using Wpf.Ui.Appearance;

namespace PostFree.Desktop.Views;

/// <summary>
/// The docking area: tabs are AvalonDock documents (bound to <c>Workspace.Tabs</c>, kept alive: no document virtualization),
/// tool panes are anchorables. Owns the VS2013 theme overrides, the tab context menu and layout persistence (anchorables only;
/// documents come back from the session).
/// </summary>
public partial class DockShell : UserControl
{
    public const string SidebarId = "sidebar", ConsoleId = "console";

    static readonly string LayoutPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PostFree", "layout.xml");

    public static IReadOnlyList<Shortcut> EmptyHints { get; } =
        [AppShortcuts.NewRequest, AppShortcuts.QuickOpen, AppShortcuts.CommandPalette, AppShortcuts.ToggleSidebar, AppShortcuts.CheatSheet];

    string? _defaultLayout;

    static DockShell()
    {
        DockGridRefresh.Register();
        // Dock tabs (documents and tool panes) are announced by their title, not as their layout model's type name.
        EventManager.RegisterClassHandler(typeof(TabItem), LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            if (s is TabItem { DataContext: LayoutContent } tab && !BindingOperations.IsDataBound(tab, AutomationProperties.NameProperty))
                tab.SetBinding(AutomationProperties.NameProperty, nameof(LayoutContent.Title));
        }));
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ShellAutomationPeer(this);

    /// <summary>
    /// AvalonDock's document pane (a <c>TabControlEx</c>) keeps each tab's content in its own holder rather than in the selected
    /// content presenter that UI Automation reads a tab's content from, so the open editors were invisible to screen readers and
    /// UI tests. This adds the shown documents' views under the shell.
    /// </summary>
    // NOTE: shown documents of the main window only; a floated document is still unreachable. Drop this once AvalonDock's
    // TabControlEx exposes its content to automation.
    sealed class ShellAutomationPeer(DockShell shell) : UserControlAutomationPeer(shell)
    {
        protected override List<AutomationPeer> GetChildrenCore()
        {
            var children = base.GetChildrenCore() ?? [];
            foreach (var doc in Shown<LayoutDocumentControl>(shell.Dock))
                if (FindChild<UserControl>(doc) is { } view && CreatePeerForElement(view) is { } peer && !children.Contains(peer)) children.Add(peer);
            return children;
        }

        static IEnumerable<T> Shown<T>(DependencyObject parent) where T : UIElement
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is UIElement { IsVisible: false }) continue;
                if (child is T found) yield return found;
                else foreach (var deeper in Shown<T>(child)) yield return deeper;
            }
        }
    }

    public DockShell()
    {
        InitializeComponent();
        Dock.LayoutItemTemplateSelector = new TabTemplateSelector(this);
        Dock.LayoutItemContainerStyleSelector = new DocumentStyleSelector();
        Dock.DocumentContextMenu = BuildDocumentMenu();
        Dock.PreviewMouseUp += Dock_PreviewMouseUp;
        ApplyTheme(ApplicationThemeManager.GetAppTheme());
        ApplicationThemeManager.Changed += (theme, _) => ApplyTheme(theme);
        DataContextChanged += OnDataContextChanged;
        // Warms the request editor's XAML (type and resource lookups) while idle, so the first tab opens as fast as later ones.
        Loaded += (_, _) => Dispatcher.InvokeAsync(() => { _ = new RequestView(); _ = new KeyValueGrid(); }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    MainViewModel? Main => DataContext as MainViewModel;

    void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // Anchorable content can float into its own window, where DataContext no longer inherits.
        Sidebar.DataContext = e.NewValue;
        ConsolePane.DataContext = e.NewValue;
        if (e.OldValue is MainViewModel old) old.ViewAction -= OnViewAction;
        if (e.NewValue is MainViewModel main)
        {
            main.ViewAction += OnViewAction;
            main.IsPanelVisible = IsPanelVisible;
        }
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

    // ---- Panels ----

    IEnumerable<LayoutAnchorable> Anchorables =>
        Dock.Layout.Descendents().OfType<LayoutAnchorable>().Concat(Dock.Layout.Hidden).Distinct();

    LayoutAnchorable? Anchorable(string id) => Anchorables.FirstOrDefault(a => a.ContentId == id);

    public bool IsPanelVisible(string id) => Anchorable(id) is { IsHidden: false };

    void TogglePanel(string id)
    {
        if (Anchorable(id) is not { } a) return;
        if (a.IsHidden) a.Show();
        else a.Hide();
    }

    void ShowPanel(string id)
    {
        if (Anchorable(id) is not { } a) return;
        if (a.IsHidden) a.Show();
        a.IsActive = true;
    }

    void FocusSidebarSearch()
    {
        ShowPanel(SidebarId);
        // After the pane (or auto-hide flyout) is laid out.
        Dispatcher.BeginInvoke(() => FindChild<TextBox>(Sidebar)?.Focus(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found && (child is not UIElement e || e.IsVisible)) return found;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    // ---- Layout persistence ----

    /// <summary>
    /// Remembers the built-in layout (for "Reset layout"), then applies the saved one if there is one. Call once, before the
    /// first layout pass, so the pane controls are created once, for the restored layout.
    /// </summary>
    public void RestoreLayout()
    {
        var t = Perf.Now;
        _defaultLayout = SaveLayoutText();
        if (File.Exists(LayoutPath))
        {
            try { LoadLayoutText(File.ReadAllText(LayoutPath)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or FormatException or XmlException)
            {
                LoadLayoutText(_defaultLayout); // unreadable: start from the default
            }
        }
        Perf.Log("dock layout restored", t);
    }

    public void SaveLayout()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LayoutPath)!);
            ViewModels.WorkspaceViewModel.WriteAtomic(LayoutPath, SaveLayoutText());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or XmlException) { /* layout is best effort */ }
    }

    void ResetLayout()
    {
        if (_defaultLayout is not null) LoadLayoutText(_defaultLayout);
    }

    string SaveLayoutText()
    {
        using var writer = new StringWriter();
        new XmlLayoutSerializer(Dock).Serialize(writer);
        return WithoutDocuments(writer.ToString());
    }

    /// <summary>
    /// Documents never go into the layout file: tabs come back from the session. A stored document would be restored as an
    /// empty placeholder tab.
    /// </summary>
    static string WithoutDocuments(string xml)
    {
        var doc = XDocument.Parse(xml);
        doc.Descendants("LayoutDocument").Remove();
        return doc.ToString();
    }

    void LoadLayoutText(string xml)
    {
        var serializer = new XmlLayoutSerializer(Dock);
        serializer.LayoutSerializationCallback += (_, e) => e.Content = e.Model.ContentId switch
        {
            SidebarId => Sidebar,
            ConsoleId => ConsolePane,
            _ => null, // documents: they come from Workspace.Tabs
        };
        using var reader = new StringReader(WithoutDocuments(xml));
        serializer.Deserialize(reader);
    }

    // ---- Theme ----

    DictionaryTheme? _theme;

    /// <summary>
    /// VS2013 light/dark with the chrome brushes replaced by the WPF-UI palette, so the dock sits on Mica like the rest.
    /// The theme object is set once and its brushes swapped in place: assigning a new theme re-templates the panes, which
    /// recreates every open document and loses the keep-alive content.
    /// </summary>
    void ApplyTheme(ApplicationTheme theme)
    {
        DictionaryTheme palette = theme == ApplicationTheme.Light ? new Vs2013LightTheme() : new Vs2013DarkTheme();
        var first = _theme is null;
        _theme ??= palette;
        var target = _theme.ThemeResourceDictionary;
        if (!first)
            foreach (var key in palette.ThemeResourceDictionary.Keys.Cast<object>().ToList()) target[key] = palette.ThemeResourceDictionary[key];
        foreach (var (key, resource) in BrushMap)
            if (resource is null) target[key] = Brushes.Transparent;
            else if (TryFindResource(resource) is Brush brush) target[key] = brush;
        if (TryFindResource("SystemAccentColor") is Color accent)
        {
            target[ResourceKeys.ControlAccentColorKey] = accent;
            target[ResourceKeys.ControlAccentBrushKey] = new SolidColorBrush(accent);
        }
        if (first) Dock.Theme = _theme;
    }

    /// <summary>VS2013 theme key → WPF-UI brush (null: transparent).</summary>
    static readonly (object Key, string? Resource)[] BrushMap =
    [
        (ResourceKeys.Background, null),
        (ResourceKeys.PanelBorderBrush, "DividerStrokeColorDefaultBrush"),
        (ResourceKeys.TabBackground, null),

        (ResourceKeys.DocumentWellTabSelectedActiveBackground, "CardBackgroundFillColorDefaultBrush"),
        (ResourceKeys.DocumentWellTabSelectedActiveText, "TextFillColorPrimaryBrush"),
        (ResourceKeys.DocumentWellTabSelectedInactiveBackground, "CardBackgroundFillColorDefaultBrush"),
        (ResourceKeys.DocumentWellTabSelectedInactiveText, "TextFillColorPrimaryBrush"),
        (ResourceKeys.DocumentWellTabUnselectedBackground, null),
        (ResourceKeys.DocumentWellTabUnselectedText, "TextFillColorSecondaryBrush"),
        (ResourceKeys.DocumentWellTabUnselectedHoveredBackground, "SubtleFillColorSecondaryBrush"),
        (ResourceKeys.DocumentWellTabUnselectedHoveredText, "TextFillColorPrimaryBrush"),
        (ResourceKeys.DocumentWellOverflowButtonDefaultGlyph, "TextFillColorSecondaryBrush"),
        (ResourceKeys.DocumentWellOverflowButtonHoveredBackground, "SubtleFillColorSecondaryBrush"),
        (ResourceKeys.DocumentWellOverflowButtonHoveredBorder, null),
        (ResourceKeys.DocumentWellOverflowButtonHoveredGlyph, "TextFillColorPrimaryBrush"),
        (ResourceKeys.DocumentWellOverflowButtonPressedBackground, "SubtleFillColorTertiaryBrush"),
        (ResourceKeys.DocumentWellOverflowButtonPressedBorder, null),
        (ResourceKeys.DocumentWellOverflowButtonPressedGlyph, "TextFillColorPrimaryBrush"),

        (ResourceKeys.ToolWindowCaptionActiveBackground, "SubtleFillColorSecondaryBrush"),
        (ResourceKeys.ToolWindowCaptionActiveGrip, null),
        (ResourceKeys.ToolWindowCaptionActiveText, "TextFillColorPrimaryBrush"),
        (ResourceKeys.ToolWindowCaptionInactiveBackground, null),
        (ResourceKeys.ToolWindowCaptionInactiveGrip, null),
        (ResourceKeys.ToolWindowCaptionInactiveText, "TextFillColorSecondaryBrush"),
        (ResourceKeys.ToolWindowCaptionButtonActiveGlyph, "TextFillColorSecondaryBrush"),
        (ResourceKeys.ToolWindowCaptionButtonActiveHoveredBackground, "SubtleFillColorTertiaryBrush"),
        (ResourceKeys.ToolWindowCaptionButtonActiveHoveredBorder, null),
        (ResourceKeys.ToolWindowCaptionButtonActiveHoveredGlyph, "TextFillColorPrimaryBrush"),
        (ResourceKeys.ToolWindowCaptionButtonActivePressedBackground, "SubtleFillColorSecondaryBrush"),
        (ResourceKeys.ToolWindowCaptionButtonActivePressedBorder, null),
        (ResourceKeys.ToolWindowCaptionButtonActivePressedGlyph, "TextFillColorPrimaryBrush"),
        (ResourceKeys.ToolWindowCaptionButtonInactiveGlyph, "TextFillColorTertiaryBrush"),
        (ResourceKeys.ToolWindowCaptionButtonInactiveHoveredBackground, "SubtleFillColorSecondaryBrush"),
        (ResourceKeys.ToolWindowCaptionButtonInactiveHoveredBorder, null),
        (ResourceKeys.ToolWindowCaptionButtonInactiveHoveredGlyph, "TextFillColorPrimaryBrush"),
        (ResourceKeys.ToolWindowCaptionButtonInactivePressedBackground, "SubtleFillColorTertiaryBrush"),
        (ResourceKeys.ToolWindowCaptionButtonInactivePressedBorder, null),
        (ResourceKeys.ToolWindowCaptionButtonInactivePressedGlyph, "TextFillColorPrimaryBrush"),
        (ResourceKeys.ToolWindowTabSelectedActiveBackground, "CardBackgroundFillColorDefaultBrush"),
        (ResourceKeys.ToolWindowTabSelectedActiveText, "TextFillColorPrimaryBrush"),
        (ResourceKeys.ToolWindowTabSelectedInactiveBackground, "CardBackgroundFillColorDefaultBrush"),
        (ResourceKeys.ToolWindowTabSelectedInactiveText, "TextFillColorPrimaryBrush"),
        (ResourceKeys.ToolWindowTabUnselectedBackground, null),
        (ResourceKeys.ToolWindowTabUnselectedText, "TextFillColorSecondaryBrush"),
        (ResourceKeys.ToolWindowTabUnselectedHoveredBackground, "SubtleFillColorSecondaryBrush"),
        (ResourceKeys.ToolWindowTabUnselectedHoveredText, "TextFillColorPrimaryBrush"),

        (ResourceKeys.AutoHideTabDefaultBackground, null),
        (ResourceKeys.AutoHideTabDefaultBorder, "DividerStrokeColorDefaultBrush"),
        (ResourceKeys.AutoHideTabDefaultText, "TextFillColorSecondaryBrush"),
        (ResourceKeys.AutoHideTabHoveredBackground, "SubtleFillColorSecondaryBrush"),
        (ResourceKeys.AutoHideTabHoveredBorder, "AccentFillColorDefaultBrush"),
        (ResourceKeys.AutoHideTabHoveredText, "TextFillColorPrimaryBrush"),

        (ResourceKeys.FloatingDocumentWindowBackground, "SolidBackgroundFillColorBaseBrush"),
        (ResourceKeys.FloatingDocumentWindowBorder, "SurfaceStrokeColorFlyoutBrush"),
        (ResourceKeys.FloatingToolWindowBackground, "SolidBackgroundFillColorBaseBrush"),
        (ResourceKeys.FloatingToolWindowBorder, "SurfaceStrokeColorFlyoutBrush"),
        (ResourceKeys.NavigatorWindowBackground, "SolidBackgroundFillColorBaseBrush"),
        (ResourceKeys.NavigatorWindowForeground, "TextFillColorPrimaryBrush"),
    ];

    // ---- Tabs ----

    /// <summary>Pinned tabs sit left of their pane: a newly pinned tab moves after the last pinned one, an unpinned one right of them.</summary>
    void PlacePinned(TabViewModel tab)
    {
        if (DocumentOf(tab) is not { Parent: LayoutDocumentPane pane } doc) return;
        var others = pane.Children.Where(c => c != doc).ToList();
        var target = others.Count(c => c.Content is TabViewModel { IsPinned: true });
        var from = pane.IndexOfChild(doc);
        if (from != target) pane.MoveChild(from, target);
        doc.IsActive = true;
    }

    LayoutDocument? DocumentOf(TabViewModel tab) =>
        Dock.Layout.Descendents().OfType<LayoutDocument>().FirstOrDefault(d => d.Content == tab);

    /// <summary>Middle-click on a tab closes it.</summary>
    void Dock_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        for (var d = e.OriginalSource as DependencyObject; d is not null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
        {
            if (d is not LayoutDocumentTabItem item) continue;
            if (item.Model?.Content is TabViewModel tab) tab.CloseCommand.Execute(null);
            e.Handled = true;
            return;
        }
    }

    void Header_ToolTipOpening(object sender, ToolTipEventArgs e)
    {
        var element = (FrameworkElement)sender;
        var tip = (element.DataContext as LayoutContent)?.Content switch
        {
            RequestTabViewModel r => $"{PathOf(r.ItemModel)}\n{r.Method} {r.Url}",
            FolderTabViewModel f => PathOf(f.ItemModel),
            EnvironmentsTabViewModel => "Environments",
            _ => null,
        };
        if (tip is null) e.Handled = true;
        else element.ToolTip = tip;
    }

    static string PathOf(TreeItem item) => string.Join(" / ", item.Chain().Select(i => i.Name));

    void Unpin_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LayoutContent { Content: TabViewModel tab }) Main?.TogglePinCommand.Execute(tab);
    }

    /// <summary>Tab context menu, filled each time it opens for the tab it was opened on.</summary>
    ContextMenu BuildDocumentMenu()
    {
        var menu = new ContextMenu();
        menu.Opened += (_, _) =>
        {
            menu.Items.Clear();
            var doc = menu.DataContext switch
            {
                LayoutItem item => item.LayoutElement as LayoutDocument,
                LayoutDocument d => d,
                _ => null,
            };
            if (Main is not { } main || doc?.Content is not TabViewModel tab) return;
            var siblings = (doc.Parent as LayoutDocumentPane)?.Children.Select(c => c.Content).OfType<TabViewModel>().ToList() ?? [tab];
            var all = main.Workspace?.Tabs.ToList() ?? [];
            void Add(string header, Shortcut? shortcut, Action action, bool enabled = true) =>
                menu.Items.Add(new MenuItem
                {
                    Header = header, InputGestureText = shortcut?.Keys ?? "", IsEnabled = enabled,
                    Command = new CommunityToolkit.Mvvm.Input.RelayCommand(action),
                });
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
            var layoutItem = Dock.GetLayoutItemFromModel(doc);
            Add("Split right", null, () => layoutItem?.NewVerticalTabGroupCommand.Execute(null), siblings.Count > 1);
            Add("Split down", null, () => layoutItem?.NewHorizontalTabGroupCommand.Execute(null), siblings.Count > 1);
            Add("Float", null, () => doc.Float());
        };
        return menu;
    }

    sealed class TabTemplateSelector(DockShell shell) : DataTemplateSelector
    {
        public override DataTemplate? SelectTemplate(object item, DependencyObject container) => item switch
        {
            RequestTabViewModel { Kind: RequestKind.WebSocket } => (DataTemplate)shell.Resources["WebSocketDocument"],
            RequestTabViewModel { Kind: RequestKind.Grpc } => (DataTemplate)shell.Resources["GrpcDocument"],
            RequestTabViewModel => (DataTemplate)shell.Resources["HttpDocument"],
            FolderTabViewModel => (DataTemplate)shell.Resources["FolderDocument"],
            EnvironmentsTabViewModel => (DataTemplate)shell.Resources["EnvironmentsDocument"],
            _ => null,
        };
    }

    /// <summary>Documents take title and close from the tab; AvalonDock's own close glyph is hidden (the header has one).</summary>
    sealed class DocumentStyleSelector : StyleSelector
    {
        static readonly Style Document = Create();

        static Style Create()
        {
            var style = new Style(typeof(LayoutDocumentItem));
            style.Setters.Add(new Setter(LayoutItem.TitleProperty, new Binding("Model.Title")));
            style.Setters.Add(new Setter(LayoutItem.CloseCommandProperty, new Binding("Model.CloseCommand")));
            style.Setters.Add(new Setter(LayoutItem.CanCloseProperty, false));
            style.Seal();
            return style;
        }

        public override Style? SelectStyle(object item, DependencyObject container) => item is TabViewModel ? Document : null;
    }
}

/// <summary>Only tabs flow back into <c>SelectedTab</c>; activating a tool pane leaves the selected tab alone.</summary>
public sealed class ActiveTabConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value;
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is TabViewModel ? value : Binding.DoNothing;
}

/// <summary>(Kind, Method) → badge text: GET/POST/…, DEL, WS, GQL, gRPC.</summary>
public sealed class TabBadgeConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values is [RequestKind kind, string method] ? Badge(kind, method) : "";

    public static string Badge(RequestKind kind, string method) => kind switch
    {
        RequestKind.WebSocket => "WS",
        RequestKind.GraphQL => "GQL",
        RequestKind.Grpc => "gRPC",
        _ => method.Equals("DELETE", StringComparison.OrdinalIgnoreCase) ? "DEL" : method.ToUpperInvariant(),
    };

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>AvalonDock's layout DTOs as XML (the DTOs carry the XmlSerializer attributes).</summary>
public sealed class XmlLayoutSerializer(DockingManager manager) : LayoutSerializerBase(manager)
{
    static readonly Lazy<XmlSerializer> Xml = new(() => new XmlSerializer(typeof(LayoutRootDto)));

    /// <summary>Builds the XmlSerializer off the UI thread at startup; it costs tens of ms the first time.</summary>
    public static void Preload() => Task.Run(() => Xml.Value);

    protected override void SerializeCore(Stream stream, LayoutRootDto dto) => Xml.Value.Serialize(stream, dto);

    protected override LayoutRootDto DeserializeCore(Stream stream) =>
        Xml.Value.Deserialize(stream) as LayoutRootDto ?? throw new InvalidOperationException("Empty layout file.");
}
