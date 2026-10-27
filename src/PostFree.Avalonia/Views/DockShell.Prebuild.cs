using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dock.Model.Core;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Tabs opened without being shown (restored session tabs, tabs opened in a row, tabs opened in the background) get their view
/// built, styled and laid out while hidden, at idle priority and one tab per frame, so their first show only flips visibility.
/// Dock keeps each document's content in a hidden host (CacheDocumentTabContent in App.axaml), and a hidden control is never
/// measured, so without this the whole view was built in the frame the tab was first shown.
/// </summary>
public sealed partial class DockShell
{
    readonly Queue<TabViewModel> _prebuild = new();
    bool _prebuilding;

    void QueuePrebuild(TabViewModel tab)
    {
        _prebuild.Enqueue(tab);
        if (_prebuilding) return;
        _prebuilding = true;
        NextPrebuild();
    }

    /// <summary>After the next frame, at idle: so a burst of opens or a restored session never holds up input or rendering.</summary>
    void NextPrebuild()
    {
        if (TopLevel.GetTopLevel(this) is { } top) top.RequestAnimationFrame(_ => Dispatcher.UIThread.Post(Prebuild, DispatcherPriority.ApplicationIdle));
        else _prebuilding = false;
    }

    void Prebuild()
    {
        while (_prebuild.TryDequeue(out var tab))
        {
            if (tab == _workspace?.SelectedTab || DocumentOf(tab) is not { } doc || _views.TryGetValue(tab, out var built) && built.Parent is not null)
                continue;
            if (ShownSlot() is not var (host, constraint, rect))
            {
                // The selected tab isn't laid out yet (a session still restoring): try again next frame, for a while.
                if (++_prebuildWaits > 120) continue;
                _prebuild.Enqueue(tab);
                NextPrebuild();
                return;
            }
            _prebuildWaits = 0;
            // NOTE: only documents in the selected tab's dock are pre-built (the common case); a tab in another split or a floating
            // window is built when first shown, as before.
            var hidden = host.ContainerFromItem(doc)?.GetVisualDescendants().OfType<ContentControl>().FirstOrDefault(c => c.Name == CachedPresenter);
            if (hidden is null || hidden.Presenter?.Child is not null) continue;
            // Two dispatcher steps: build and style, then lay out.
            hidden.ApplyTemplate();
            hidden.Presenter?.UpdateChild();
            Dispatcher.UIThread.Post(() =>
            {
                hidden.Measure(constraint);
                hidden.Arrange(rect);
                NextPrebuild();
            }, DispatcherPriority.ApplicationIdle);
            return;
        }
        _prebuilding = false;
    }

    const string CachedPresenter = "PART_CachedContentPresenter";
    int _prebuildWaits;

    /// <summary>
    /// Dock's cached-content panel holding the selected tab's view, and the layout slot that view got: every document of the dock
    /// gets the same one, so a hidden one measured and arranged with it is not laid out again when shown.
    /// </summary>
    (ItemsControl Host, Avalonia.Size Constraint, Avalonia.Rect Rect)? ShownSlot()
    {
        if (_workspace?.SelectedTab is not { } selected || !_views.TryGetValue(selected, out var shown)) return null;
        ContentControl? active = null;
        foreach (var v in shown.GetVisualAncestors())
        {
            if (v is ContentControl { Name: CachedPresenter } c) active = c;
            else if (v is ItemsControl { Name: "PART_CachedContentHost" } host)
                return active is not null && LayoutInformation.GetPreviousMeasureConstraint(active) is { } constraint
                    && LayoutInformation.GetPreviousArrangeBounds(active) is { } rect ? (host, constraint, rect) : null;
        }
        return null;
    }
}
