using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using AvalonDock.Controls;
using AvalonDock.Layout;

namespace PostFree.Desktop.Views;

/// <summary>
/// AvalonDock 5.0.1 rebuilds a pane grid (<c>LayoutGridControl.UpdateChildren</c>: every child detached and re-attached) when an
/// element is added anywhere below it, so each new tab re-parented the whole document area: every open document re-walked its
/// resources and re-applied its templates, a cost that grew with the number of open tabs. This keeps the rebuild for changes to
/// the grid's own children (docking, splitting, closing a pane) and drops it when only a descendant changed.
/// </summary>
// NOTE: wraps a private handler of AvalonDock (the ChildrenTreeChanged backing field); if a version renames it this silently
// does nothing and the old behavior returns. Drop it once AvalonDock only refreshes on direct child changes.
public static class DockGridRefresh
{
    static readonly FieldInfo? Handlers = typeof(LayoutGroupBase).GetField(nameof(LayoutGroupBase.ChildrenTreeChanged), BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>Hooks every pane grid as it loads (idempotent: a wrapped handler is never wrapped again).</summary>
    public static void Register()
    {
        foreach (var type in new[] { typeof(LayoutPanelControl), typeof(LayoutDocumentPaneGroupControl), typeof(LayoutAnchorablePaneGroupControl) })
            EventManager.RegisterClassHandler(type, FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => Wrap((Panel)s)));
    }

    static void Wrap(Panel grid)
    {
        if (grid is not ILayoutControl { Model: LayoutGroupBase model } || Handlers?.GetValue(model) is not EventHandler<ChildrenTreeChangedEventArgs> all) return;
        foreach (var handler in all.GetInvocationList().Cast<EventHandler<ChildrenTreeChangedEventArgs>>())
        {
            if (handler.Target != grid) continue;
            model.ChildrenTreeChanged -= handler;
            model.ChildrenTreeChanged += (s, e) => { if (OwnChildrenChanged(grid, (ILayoutContainer)model)) handler(s, e); };
        }
    }

    static bool OwnChildrenChanged(Panel grid, ILayoutContainer model) =>
        !grid.Children.OfType<ILayoutControl>().Select(c => c.Model).SequenceEqual(model.Children);
}
