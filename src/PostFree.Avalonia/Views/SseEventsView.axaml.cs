using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class SseEventsView : UserControl
{
    SseRows? _rows;
    bool _followQueued;

    public SseEventsView()
    {
        InitializeComponent();
        ShortcutText.Adapt(this);
    }

    // Subscribed only while shown, so the tab's view-model never holds a discarded view.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Hook();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Unhook();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (!this.IsAttachedToVisualTree()) return;
        Unhook();
        Hook();
    }

    void Hook()
    {
        _rows = (DataContext as RequestTabViewModel)?.SseEvents;
        if (_rows is not null) _rows.CollectionChanged += OnRowsChanged;
    }

    void Unhook()
    {
        if (_rows is not null) _rows.CollectionChanged -= OnRowsChanged;
        _rows = null;
    }

    /// <summary>A batch arrived: keep the newest row in view if the list was showing the end (one scroll per batch, after layout).</summary>
    void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || _followQueued || List.FindDescendantOfType<ScrollViewer>() is not { } sv) return;
        if (sv.Offset.Y + sv.Viewport.Height < sv.Extent.Height - 4) return; // scrolled up to read: stay there
        _followQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _followQueued = false;
            if (List.ItemCount > 0) List.ScrollIntoView(List.ItemCount - 1);
        }, DispatcherPriority.Background);
    }
}
