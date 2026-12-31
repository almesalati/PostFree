using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Dock.Avalonia.Controls;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Core.Model;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The document tab strip: which folder tells two tabs of one name apart, the buttons at its end, and scrolling to the selected tab.</summary>
public sealed partial class DockShell
{
    void AddTabStripStyle(Application app) => app.Styles.Add(new Style(x => x.OfType<DocumentTabStrip>())
    {
        Setters =
        {
            new Setter(TabStripReveal.EnabledProperty, true),
            new Setter(DocumentTabStrip.RightContentProperty, "actions"), // anything: the template shows only with content
            new Setter(DocumentTabStrip.RightContentTemplateProperty, new FuncDataTemplate<object>((_, _) => StripActions())),
        },
    });

    StackPanel StripActions()
    {
        var add = new Button { Theme = AppThemes.Get("TabStripButtonTheme"), Content = new SymbolIcon { Symbol = Symbol.Add, Theme = AppThemes.Get("InlineIconTheme") }, Command = new RelayCommand(() => _main?.NewRequestCommand.Execute(RequestKind.Http)) };
        add.Bind(ToolTip.TipProperty, ShortcutKeys.TextBinding(AppShortcuts.NewRequest, "New request"));
        AutomationProperties.SetName(add, "New request");
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        menu.Opening += (_, _) => FillTabList(menu);
        var list = new Button { Theme = AppThemes.Get("TabStripButtonTheme"), Content = new SymbolIcon { Symbol = Symbol.ChevronDown, Theme = AppThemes.Get("InlineIconTheme") }, Flyout = menu };
        ToolTip.SetTip(list, "Open tabs");
        AutomationProperties.SetName(list, "Open tabs");
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { add, list } };
    }

    void FillTabList(MenuFlyout menu)
    {
        menu.Items.Clear();
        foreach (var tab in _workspace?.Tabs ?? [])
        {
            var text = new StackPanel { Orientation = Orientation.Horizontal };
            if (tab is RequestTabViewModel r) text.Children.Add(MethodBadge(r));
            text.Children.Add(new TextBlock { Text = tab.Title, Theme = AppThemes.Get("TabTitleTheme") });
            if (tab.TitleHint.Length > 0) text.Children.Add(new TextBlock { Text = tab.TitleHint, Theme = AppThemes.Get("TabHintTheme") });
            if (tab.Item is TreeItem item && !_workspace!.IsTabShown(tab)) text.Children.Add(new TextBlock { Text = item.Collection.Name, Theme = AppThemes.Get("TabHintTheme") });
            if (tab.IsDirty) text.Children.Add(new TextBlock { Text = "unsaved", Theme = AppThemes.Get("TabHintTheme") });
            menu.Items.Add(new MenuItem
            {
                Header = text, ToggleType = MenuItemToggleType.Radio, IsChecked = tab == _workspace!.SelectedTab,
                Command = new RelayCommand(() => { if (_workspace is { } ws && ws.Tabs.Contains(tab)) ws.SelectedTab = tab; }),
            });
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "No open tabs", IsEnabled = false });
    }

    /// <summary>Tabs of the same name get the nearest folder whose name differs between them as <see cref="TabViewModel.TitleHint"/>; the others none.</summary>
    internal static void AssignHints(IEnumerable<TabViewModel> tabs)
    {
        foreach (var same in tabs.GroupBy(t => t.Title))
        {
            // From the parent up.
            var folders = same.Select(t => (Tab: t, Up: t.Item is TreeItem { Parent: { } parent } ? parent.Chain().Select(f => f.Name).Reverse().ToList() : [])).ToList();
            var level = folders.Count < 2 ? -1 : Enumerable.Range(0, folders.Max(f => f.Up.Count)).Append(-1)
                .First(i => i < 0 || folders.Select(f => f.Up.ElementAtOrDefault(i)).Distinct().Count() > 1);
            foreach (var (tab, up) in folders) tab.TitleHint = level >= 0 && level < up.Count ? up[level] : "";
        }
    }
}

/// <summary>Keeps the selected tab of a strip in sight, also when the strip gets narrower, with a short slide in place of a jump.</summary>
public static class TabStripReveal
{
    static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(160);
    /// <summary>What stays visible of the neighbour, so it shows that there is more.</summary>
    const double Peek = 32;

    public static readonly AttachedProperty<bool> EnabledProperty = AvaloniaProperty.RegisterAttached<DocumentTabStrip, bool>("Enabled", typeof(TabStripReveal));

    static TabStripReveal() => EnabledProperty.Changed.AddClassHandler<DocumentTabStrip>((strip, e) =>
    {
        strip.SelectionChanged -= OnSelection;
        strip.SizeChanged -= OnSize;
        if (e.NewValue is not true) return;
        strip.AutoScrollToSelectedItem = false; // it jumps
        strip.SelectionChanged += OnSelection;
        strip.SizeChanged += OnSize;
    });

    static void OnSelection(object? sender, SelectionChangedEventArgs e) => Reveal((DocumentTabStrip)sender!, slide: true);

    static void OnSize(object? sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) Reveal((DocumentTabStrip)sender!, slide: false);
    }

    /// <param name="again">Look once more after this scroll: it can show an arrow button, which takes room from the tabs.</param>
    static void Reveal(DocumentTabStrip strip, bool slide, bool again = true) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        // After layout: a tab that was just added has no place before.
        if (TopLevel.GetTopLevel(strip) is not { } top || strip.SelectedIndex < 0 || strip.ContainerFromIndex(strip.SelectedIndex) is not { } item) return;
        if (strip.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is not { } scroll) return;
        double from = scroll.Offset.X, view = scroll.Viewport.Width, max = Math.Max(0, scroll.Extent.Width - view);
        var to = item.Bounds.Left - Peek < from ? item.Bounds.Left - Peek : item.Bounds.Right + Peek > from + view ? Math.Min(item.Bounds.Right + Peek - view, item.Bounds.Left) : from;
        to = Math.Clamp(to, 0, max);
        if (Math.Abs(to - from) < 1) return;
        if (!slide)
        {
            scroll.Offset = scroll.Offset.WithX(to);
            if (again) Reveal(strip, slide: false, again: false);
            return;
        }
        TimeSpan? start = null;
        var last = from;
        void Step(TimeSpan now)
        {
            start ??= now;
            if (Math.Abs(scroll.Offset.X - last) > 1) return; // the user scrolls, or a newer slide runs
            var t = Math.Min(1, (now - start.Value) / Duration);
            scroll.Offset = scroll.Offset.WithX(from + (to - from) * new CubicEaseOut().Ease(t));
            last = scroll.Offset.X;
            if (t < 1) top.RequestAnimationFrame(Step);
            else if (again) Reveal(strip, slide: true, again: false);
        }
        top.RequestAnimationFrame(Step);
    }, Avalonia.Threading.DispatcherPriority.Background);
}
