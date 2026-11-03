using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Core.Infra;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class InfraRackView : UserControl
{
    PointerPressedEventArgs? _press;
    Point _pressAt;
    HardwareItem? _dragItem;

    public InfraRackView()
    {
        InitializeComponent();
        // Unracked hardware drags onto a rack unit (InfraRackControl takes the drop); the list's own press handling selects.
        Unracked.AddHandler(PointerPressedEvent, Unracked_PointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        Unracked.AddHandler(PointerMovedEvent, Unracked_PointerMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        Unracked.AddHandler(PointerReleasedEvent, (_, _) => (_press, _dragItem) = (null, null), RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    void Unracked_Tapped(object? sender, TappedEventArgs e)
    {
        if (InfraHomeView.RowAt<InfraRow>(e) is { } row && DataContext is InfraRackViewModel vm) vm.OpenItem(row.Item);
    }

    void Unracked_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(Unracked).Properties.IsLeftButtonPressed) return;
        _dragItem = (e.Source as Control)?.DataContext is InfraRow { Item: HardwareItem h } ? h : null;
        (_press, _pressAt) = (e, e.GetPosition(Unracked));
    }

    async void Unracked_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || _dragItem is not { } item) return;
        var delta = e.GetPosition(Unracked) - _pressAt;
        if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
        (_press, _dragItem) = (null, null);
        await InfraRackControl.DragAsync(press, item);
    }
}
