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

/// <summary>The Scripts pane: double-click or Enter opens a script (or a folder), F2 renames, Delete deletes, right click: its actions.
/// Drag a script or folder onto a folder (or a file in it) to move it there; onto the empty space below the tree for the top.</summary>
public partial class ScriptsPaneView : UserControl
{
    static readonly DataFormat<ScriptNode[]> NodeFormat = DataFormat.CreateInProcessFormat<ScriptNode[]>("PostFree.ScriptNodes");
    PointerPressedEventArgs? _press;
    Point _pressAt;
    ScriptNode? _dragNode;

    public ScriptsPaneView()
    {
        InitializeComponent();
        Tree.AddHandler(KeyDownEvent, Tree_KeyDown, RoutingStrategies.Tunnel);
        Tree.DoubleTapped += (_, e) =>
        {
            if (Node(e.Source) is not { IsFolder: false } n) return; // a folder's double-click toggles it already
            _ = Vm?.OpenCommand.ExecuteAsync(n);
            e.Handled = true;
        };
        Tree.ContextRequested += Tree_ContextRequested;
        Tree.SelectionChanged += (_, _) => { if (Vm is { } vm) vm.Selection = [.. Tree.SelectedItems.OfType<ScriptNode>()]; };
        Tree.AddHandler(PointerPressedEvent, Tree_PointerPressed, RoutingStrategies.Tunnel);
        Tree.AddHandler(PointerMovedEvent, Tree_PointerMoved, RoutingStrategies.Tunnel);
        Tree.AddHandler(PointerReleasedEvent, (_, _) => (_press, _dragNode) = (null, null), RoutingStrategies.Tunnel);
        Tree.AddHandler(DragDrop.DragOverEvent, Tree_DragOver);
        Tree.AddHandler(DragDrop.DropEvent, Tree_Drop);
    }

    ScriptLibraryViewModel? Vm => DataContext as ScriptLibraryViewModel;

    static ScriptNode? Node(object? source) => ((source as Avalonia.Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true))?.DataContext as ScriptNode;

    void Tree_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || Tree.SelectedItem is not ScriptNode n) return;
        if (ShortcutKeys.Matches(AppShortcuts.SidebarOpen, e)) _ = vm.OpenCommand.ExecuteAsync(n);
        else if (e.Key == Key.F2) _ = vm.RenameCommand.ExecuteAsync(n);
        else if (e.Key == Key.Delete) _ = vm.DeleteCommand.ExecuteAsync(n);
        else return;
        e.Handled = true;
    }

    void Tree_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var node = Node(e.Source);
        if (node is not null && !Tree.SelectedItems.Contains(node)) vm.Selected = node; // outside the selection: just that row
        var menu = new ContextMenu();
        void Add(string header, Symbol icon, ICommand command) =>
            menu.Items.Add(new MenuItem { Header = header, Command = command, CommandParameter = node, Icon = new SymbolIcon { Symbol = icon, Theme = AppThemes.Get("InlineIconTheme") } });
        if (node is { IsFolder: false })
        {
            Add(node.IsSql ? "Open in a query tab" : "Open", Symbol.Open, vm.OpenCommand);
            if (node.IsJs) Add("Copy require(…)", Symbol.Copy, vm.CopyRequireCommand);
            menu.Items.Add(new Separator());
        }
        Add("New script…", Symbol.Code, vm.NewScriptCommand);
        Add("New SQL script…", Symbol.DocumentText, vm.NewSqlScriptCommand);
        Add("New folder…", Symbol.FolderAdd, vm.NewFolderCommand);
        if (node is not null)
        {
            menu.Items.Add(new Separator());
            Add("Rename…", Symbol.Rename, vm.RenameCommand);
            Add(vm.Batch(node).Count is var n and > 1 ? $"Move {n} to folder…" : "Move to folder…", Symbol.FolderArrowRight, vm.MoveToCommand);
            Add("Delete…", Symbol.Delete, vm.DeleteCommand);
        }
        MenuKeys.Hint(menu, ("Open", "Enter"), ("Rename", "F2"), ("Delete", "Delete")).Open(Tree);
        e.Handled = true;
    }

    // ---- Drag a script or folder onto a folder ----

    void Tree_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        (_press, _dragNode) = (null, null);
        if (!e.GetCurrentPoint(Tree).Properties.IsLeftButtonPressed || e.ClickCount > 1 || Node(e.Source) is not { } node) return;
        (_press, _pressAt, _dragNode) = (e, e.GetPosition(Tree), node);
    }

    async void Tree_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || _dragNode is not { } node) return;
        var delta = e.GetPosition(Tree) - _pressAt;
        if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
        (_press, _dragNode) = (null, null);
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(NodeFormat, Vm?.Batch(node).ToArray() ?? [node]));
        await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move);
    }

    void Tree_DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.TryGetValue(NodeFormat) is { } dragged && ScriptLibraryViewModel.CanMove(dragged, Node(e.Source))
            ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    void Tree_Drop(object? sender, DragEventArgs e)
    {
        if (Vm is not { } vm || e.DataTransfer.TryGetValue(NodeFormat) is not { } dragged) return;
        _ = vm.MoveAsync(dragged, Node(e.Source));
        e.Handled = true;
    }
}
