using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// A task list and the selected task's form: keys (Insert, Delete, Ctrl+D, Alt+Up / Alt+Down), drag to reorder, and the module
/// picker (focused when it opens; Enter picks, Esc closes, Down moves into the results).
/// </summary>
public partial class AnsibleTaskListView : UserControl
{
    static readonly DataFormat<AnsibleTaskRow> RowFormat = DataFormat.CreateInProcessFormat<AnsibleTaskRow>("PostFree.AnsibleTaskRow");
    PointerPressedEventArgs? _press;
    Point _pressAt;
    AnsibleTaskRow? _dragRow;
    AnsibleModulePickerViewModel? _picker;

    public AnsibleTaskListView()
    {
        InitializeComponent();
        Rows.AddHandler(KeyDownEvent, Rows_KeyDown, RoutingStrategies.Tunnel);
        Rows.AddHandler(PointerPressedEvent, Rows_PointerPressed, RoutingStrategies.Tunnel);
        Rows.AddHandler(PointerMovedEvent, Rows_PointerMoved, RoutingStrategies.Tunnel);
        Rows.AddHandler(PointerReleasedEvent, (_, _) => (_press, _dragRow) = (null, null), RoutingStrategies.Tunnel);
        Rows.AddHandler(DragDrop.DragOverEvent, Rows_DragOver);
        Rows.AddHandler(DragDrop.DropEvent, Rows_Drop);
        PickerQuery.AddHandler(KeyDownEvent, Picker_KeyDown, RoutingStrategies.Tunnel);
        PickerList.AddHandler(KeyDownEvent, Picker_KeyDown, RoutingStrategies.Tunnel);
        PickerList.DoubleTapped += (_, _) => Vm?.Picker.Pick(null);
        DataContextChanged += (_, _) => Watch(Vm?.Picker);
    }

    AnsibleTaskListViewModel? Vm => DataContext as AnsibleTaskListViewModel;

    void Watch(AnsibleModulePickerViewModel? picker)
    {
        if (_picker is not null) _picker.PropertyChanged -= PickerChanged;
        _picker = picker;
        if (picker is not null) picker.PropertyChanged += PickerChanged;
    }

    void PickerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AnsibleModulePickerViewModel.IsOpen)) return;
        if (_picker?.IsOpen == true) Dispatcher.UIThread.Post(() => PickerQuery.Focus(), DispatcherPriority.Loaded);
        else Rows.Focus();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Watch(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Watch(Vm?.Picker);
    }

    void Picker_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm?.Picker is not { } picker) return;
        switch (e.Key)
        {
            case Key.Enter: picker.Pick(null); break;
            case Key.Escape: picker.Cancel(); break;
            case Key.Down when sender == PickerQuery:
                PickerList.Focus();
                if (PickerList.SelectedIndex < 0 && picker.Results.Count > 0) PickerList.SelectedIndex = 0;
                break;
            default: return;
        }
        e.Handled = true;
    }

    void Rows_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.Insert) vm.AddTaskCommand.Execute(null);
        else if (e.Key == Key.Delete) vm.DeleteCommand.Execute(null);
        else if (e.Key == Key.D && e.KeyModifiers == KeyModifiers.Control) vm.DuplicateCommand.Execute(null);
        else if (e.Key == Key.Up && e.KeyModifiers == KeyModifiers.Alt) vm.MoveUpCommand.Execute(null);
        else if (e.Key == Key.Down && e.KeyModifiers == KeyModifiers.Alt) vm.MoveDownCommand.Execute(null);
        else return;
        e.Handled = true;
    }

    static AnsibleTaskRow? Row(object? source) => ((source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true))?.DataContext as AnsibleTaskRow;

    void Rows_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        (_press, _dragRow) = (null, null);
        if (!e.GetCurrentPoint(Rows).Properties.IsLeftButtonPressed || e.ClickCount > 1 || Row(e.Source) is not { IsHeader: false } row) return;
        (_press, _pressAt, _dragRow) = (e, e.GetPosition(Rows), row);
    }

    async void Rows_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || _dragRow is not { } row) return;
        var delta = e.GetPosition(Rows) - _pressAt;
        if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
        (_press, _dragRow) = (null, null);
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(RowFormat, row));
        await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move);
    }

    void Rows_DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.TryGetValue(RowFormat) is { } dragged && Vm?.Rows.Contains(dragged) == true && AnsibleTaskListViewModel.CanMove(dragged, Row(e.Source))
            ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    void Rows_Drop(object? sender, DragEventArgs e)
    {
        if (Vm is not { } vm || e.DataTransfer.TryGetValue(RowFormat) is not { } dragged || !vm.Rows.Contains(dragged)) return;
        vm.Move(dragged, Row(e.Source));
        e.Handled = true;
    }
}
