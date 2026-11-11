using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The Message brokers pane: brokers in their groups. Double-click or Enter opens a broker (or opens / closes a group), Right / Left
/// open and close a group, F2 / Delete edit (rename) or delete, right click: the row's actions; drag a broker or group onto a group
/// (or empty space) to move it, or onto a broker (a group's top edge) to put it in front of that row. Ctrl or Shift selects several: dragging one of them, or Move to on it, moves them all.
/// </summary>
public partial class BrokersPaneView : UserControl
{
    static readonly DataFormat<BrokerRow[]> RowFormat = DataFormat.CreateInProcessFormat<BrokerRow[]>("PostFree.BrokerRows");
    PointerPressedEventArgs? _press;
    Point _pressAt;
    BrokerRow? _dragRow;
    ListBoxItem? _dropTarget;
    /// <summary>A drop this close to a group row's top edge places in front of it instead of into it.</summary>
    const double BeforeEdge = 6;

    public BrokersPaneView()
    {
        InitializeComponent();
        List.AddHandler(KeyDownEvent, List_KeyDown, RoutingStrategies.Tunnel);
        List.DoubleTapped += (_, e) => { if (Row(e.Source) is { } r) Activate(r); };
        List.ContextRequested += List_ContextRequested;
        List.SelectionChanged += (_, _) => { if (Vm is { } vm) vm.Selection = [.. List.SelectedItems?.OfType<BrokerRow>() ?? []]; };
        List.AddHandler(PointerPressedEvent, List_PointerPressed, RoutingStrategies.Tunnel);
        List.AddHandler(PointerMovedEvent, List_PointerMoved, RoutingStrategies.Tunnel);
        List.AddHandler(PointerReleasedEvent, (_, _) => (_press, _dragRow) = (null, null), RoutingStrategies.Tunnel);
        List.AddHandler(DragDrop.DragOverEvent, List_DragOver);
        List.AddHandler(DragDrop.DropEvent, List_Drop);
        List.AddHandler(DragDrop.DragLeaveEvent, (_, _) => ShowDrop(null, into: false));
    }

    BrokersViewModel? Vm => DataContext as BrokersViewModel;

    static BrokerRow? Row(object? source) => ((source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true))?.DataContext as BrokerRow;

    void Activate(BrokerRow row)
    {
        if (row.Broker is { } b) Vm?.OpenCommand.Execute(b);
        else Vm?.ToggleCommand.Execute(row);
    }

    void Chevron_Tapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is BrokerRow { IsGroup: true } row) Vm?.ToggleCommand.Execute(row);
        e.Handled = true;
    }

    void List_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || List.SelectedItem is not BrokerRow row) return;
        if (ShortcutKeys.Matches(AppShortcuts.SidebarOpen, e)) Activate(row);
        else if (row.IsGroup && (e.Key == Key.Right && !row.IsExpanded || e.Key == Key.Left && row.IsExpanded)) vm.ToggleCommand.Execute(row);
        else if (e.Key == Key.Left && row.Parent is { } parent) vm.SelectedRow = vm.Rows.FirstOrDefault(r => r.Id == parent.Id);
        else if (e.Key == Key.F2) _ = row.IsGroup ? vm.RenameGroupCommand.ExecuteAsync(row) : vm.EditCommand.ExecuteAsync(row.Broker);
        else if (e.Key == Key.Delete) _ = row.IsGroup ? vm.DeleteGroupCommand.ExecuteAsync(row) : vm.DeleteCommand.ExecuteAsync(row.Broker);
        else return;
        e.Handled = true;
    }

    void List_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var row = Row(e.Source);
        if (row is not null && !(List.SelectedItems?.Contains(row) ?? false)) vm.SelectedRow = row; // right-click outside the selection: just that row
        var menu = new ContextMenu();
        void Add(string header, Symbol icon, ICommand command, object? parameter) =>
            menu.Items.Add(new MenuItem { Header = header, Command = command, CommandParameter = parameter, Icon = new SymbolIcon { Symbol = icon, Theme = AppThemes.Get("InlineIconTheme") } });
        if (row?.Broker is { } broker)
        {
            Add("Open", Symbol.Open, vm.OpenCommand, broker);
            Add("Edit…", Symbol.Edit, vm.EditCommand, broker);
            Add("Copy API URL", Symbol.Link, vm.CopyApiUrlCommand, broker);
            Add(vm.IsPinned(broker) ? "Unpin" : "Pin to top", Symbol.Pin, vm.TogglePinCommand, broker);
            menu.Items.Add(new Separator());
        }
        if (row is not null)
        {
            var batch = vm.Batch(row);
            if (vm.MoveTargets(batch) is { Count: > 0 } targets)
            {
                var move = new MenuItem { Header = batch.Count > 1 ? $"Move {batch.Count} to" : "Move to", Icon = new SymbolIcon { Symbol = Symbol.FolderArrowRight, Theme = AppThemes.Get("InlineIconTheme") } };
                foreach (var (label, request) in targets) move.Items.Add(new MenuItem { Header = label, Command = vm.MoveToCommand, CommandParameter = request });
                menu.Items.Add(move);
            }
            if (row.IsGroup)
            {
                Add("Defaults for new brokers…", Symbol.Settings, vm.GroupDefaultsCommand, row);
                Add("Rename…", Symbol.Rename, vm.RenameGroupCommand, row);
            }
            Add(batch.Count > 1 ? $"Export {batch.Count}…" : "Export…", Symbol.FolderZip, vm.ExportItemsCommand, row);
            Add("Delete…", Symbol.Delete, row.IsGroup ? vm.DeleteGroupCommand : vm.DeleteCommand, row.IsGroup ? row : row.Broker);
            menu.Items.Add(new Separator());
        }
        Add(row is null ? "New broker…" : "New broker here…", Symbol.Add, vm.NewInCommand, row);
        Add(row is null ? "New group…" : "New group here…", Symbol.FolderAdd, vm.NewGroupCommand, row);
        MenuKeys.Hint(menu, ("Open", "Enter"), ("Edit", "F2"), ("Rename", "F2"), ("Delete", "Delete")).Open(List);
        e.Handled = true;
    }

    // ---- Drag a broker or group onto a group ----

    void List_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        (_press, _dragRow) = (null, null);
        if (!e.GetCurrentPoint(List).Properties.IsLeftButtonPressed || Row(e.Source) is not { } row) return;
        (_press, _pressAt, _dragRow) = (e, e.GetPosition(List), row);
    }

    async void List_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || _dragRow is not { } row) return;
        var delta = e.GetPosition(List) - _pressAt;
        if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
        (_press, _dragRow) = (null, null);
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(RowFormat, Vm?.Batch(row).ToArray() ?? [row]));
        try { await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move); }
        finally { ShowDrop(null, into: false); }
    }

    /// <summary>
    /// Where a drop would land: a broker row places in front of it; a group row's top edge in front of the group, the rest into it;
    /// empty space is the top level. Null when it would move nothing.
    /// </summary>
    (ListBoxItem? Item, BrokerRow? Target, bool Before)? DropAt(DragEventArgs e)
    {
        if (Vm is not { } vm || e.DataTransfer.TryGetValue(RowFormat) is not { } dragged) return null;
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item?.DataContext is not BrokerRow target) return vm.CanDrop(dragged, null) ? (null, null, false) : null;
        var before = target.Broker is not null || e.GetPosition(item).Y < BeforeEdge;
        return (before ? vm.CanPlaceBefore(dragged, target) : vm.CanDrop(dragged, target)) ? (item, target, before) : null;
    }

    void List_DragOver(object? sender, DragEventArgs e)
    {
        var drop = DropAt(e);
        e.DragEffects = drop is null ? DragDropEffects.None : DragDropEffects.Move;
        ShowDrop(drop?.Item, into: drop is { Before: false });
        e.Handled = true;
    }

    void List_Drop(object? sender, DragEventArgs e)
    {
        var drop = DropAt(e);
        ShowDrop(null, into: false);
        if (Vm is not { } vm || drop is not { } d || e.DataTransfer.TryGetValue(RowFormat) is not { } dragged) return;
        _ = vm.DropOnto(dragged, d.Target, d.Before);
        e.Handled = true;
    }

    /// <summary>Drop indicator: an accent line on top of the row ("before") or an accent outline on it ("into").</summary>
    void ShowDrop(ListBoxItem? item, bool into)
    {
        if (_dropTarget is not null)
        {
            _dropTarget.Classes.Remove("dropBefore");
            _dropTarget.Classes.Remove("dropInto");
        }
        _dropTarget = item;
        item?.Classes.Add(into ? "dropInto" : "dropBefore");
    }
}
