using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The Console panel. DataContext: the workspace's <see cref="ConsoleViewModel"/>. Follows new entries while the list is
/// scrolled to its end, as a terminal does; scrolled up, it stays put.</summary>
public partial class ConsoleView : UserControl
{
    ConsoleViewModel? _vm;
    bool _scrollQueued;

    public ConsoleView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.Visible.CollectionChanged -= OnEntriesChanged;
        _vm = DataContext as ConsoleViewModel;
        if (_vm is not null) _vm.Visible.CollectionChanged += OnEntriesChanged;
    }

    void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || _scrollQueued || List.Scroll is not { } scroll) return;
        // At the end (or nothing to scroll yet) before this batch: follow it. One scroll per batch, after its layout.
        if (scroll.Offset.Y + scroll.Viewport.Height < scroll.Extent.Height - 4) return;
        _scrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollQueued = false;
            if (_vm is { Visible.Count: > 0 } vm) List.ScrollIntoView(vm.Visible.Count - 1);
        }, DispatcherPriority.Background);
    }

    void Entry_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: ConsoleEntry entry }) entry.ToggleExpandedCommand.Execute(null);
    }
}
