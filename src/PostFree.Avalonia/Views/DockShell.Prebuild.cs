using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dock.Model.Core;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Built tab views: at most <see cref="MaxBuiltTabs"/> are kept, the selected tab and the most recently used ones. A tab that falls
/// out of that window loses its view (its document card is emptied, so the view is detached and freed as when the tab closes); its
/// view-model and drafts stay, and the view is built again when the tab is shown.
/// Tabs opened without being shown (restored session tabs, tabs opened in a row, tabs opened in the background) get their view
/// built, styled and laid out while hidden, at idle priority and one tab per frame, so their first show only flips visibility; only
/// while the window has room. Dock keeps each document's content in a hidden host (CacheDocumentTabContent in App.axaml), and a
/// hidden control is never measured, so without this the whole view was built in the frame the tab was first shown.
/// </summary>
public sealed partial class DockShell
{
    /// <summary>A request view is ~8 MB managed (~500 visuals, mostly style instances); eight cover a working set of tabs without
    /// growing with every tab opened.</summary>
    const int MaxBuiltTabs = 8;

    readonly Queue<TabViewModel> _prebuild = new();
    bool _prebuilding;
    /// <summary>Tabs whose view is (or is about to be) built, most recently used first.</summary>
    readonly List<TabViewModel> _recent = [];
    /// <summary>Tab → the card Dock hosts its view in (the latest one built), so an evicted view can be put back.</summary>
    readonly Dictionary<TabViewModel, ContentControl> _cards = [];

    ContentControl DocumentCard(TabViewModel tab) => _cards[tab] = Card(new ContentControl { Content = View(tab) });

    /// <summary>The tab is shown: first in the window (its view back in its card if it was evicted); views past the window go, at idle.</summary>
    void Touch(TabViewModel? tab)
    {
        if (tab is null || _recent.Count > 0 && _recent[0] == tab) return;
        _recent.Remove(tab);
        _recent.Insert(0, tab);
        if (_cards.TryGetValue(tab, out var card) && card.Content is null) Rebuild(tab, card);
        if (_recent.Count > MaxBuiltTabs) Dispatcher.UIThread.Post(Evict, DispatcherPriority.ApplicationIdle);
    }

    /// <summary>
    /// An evicted tab shown again: the tab switch completes at once (its card shows its background), then the view is built and
    /// styled in one dispatcher step and laid out in the next, below input priority, as <see cref="Prebuild"/> does; its editor and
    /// response follow in their own steps (LazyContent). Done in the switch itself, build, styling and first layout were one 25-30 ms
    /// step, plus any GC the ~11 MB a rebuild allocates sets off.
    /// </summary>
    void Rebuild(TabViewModel tab, ContentControl card)
    {
        Dispatcher.UIThread.Post(() =>
        {
            // Closed, evicted again or put back meanwhile.
            if (card.Content is not null || !_recent.Contains(tab) || !_cards.TryGetValue(tab, out var current) || current != card) return;
            var view = View(tab);
            view.IsVisible = false; // styled now, templated and measured once shown
            card.Content = view;
            Dispatcher.UIThread.Post(() => view.IsVisible = true, DispatcherPriority.Background);
        }, DispatcherPriority.Background);
    }

    void Evict()
    {
        while (_recent.Count > MaxBuiltTabs)
        {
            var tab = _recent[^1];
            _recent.RemoveAt(_recent.Count - 1);
            if (!_views.Remove(tab, out var view) || view.Parent is not ContentControl card) continue;
            Ui.ForgetFocus(view); // as for a closed tab: a focus memory would keep the view alive
            card.Content = null;
        }
    }

    /// <summary>A closed tab (or one of a closed workspace): its view, card and place in the window go, with every focus memory still
    /// pointing into the view (<see cref="Ui.ForgetFocus"/>).</summary>
    void Forget(TabViewModel tab)
    {
        if (_views.Remove(tab, out var view)) Ui.ForgetFocus(view);
        _cards.Remove(tab);
        _recent.Remove(tab);
        _order.Remove(tab);
    }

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
            var at = _recent.IndexOf(tab);
            if (tab == _workspace?.SelectedTab || DocumentOf(tab) is not { } doc || _views.TryGetValue(tab, out var built) && built.Parent is not null
                || at >= MaxBuiltTabs || at < 0 && _recent.Count >= MaxBuiltTabs)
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
            if (at < 0) _recent.Add(tab);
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
