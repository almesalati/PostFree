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

/// <summary>The Ansible pane: double-click or Enter opens, F2 renames, Delete deletes, right click: actions; a role dragged onto a
/// playbook joins its first play.</summary>
public partial class AnsiblePaneView : UserControl
{
    static readonly DataFormat<AnsibleNode> NodeFormat = DataFormat.CreateInProcessFormat<AnsibleNode>("PostFree.AnsibleNode");
    PointerPressedEventArgs? _press;
    Point _pressAt;
    AnsibleNode? _dragNode;

    public AnsiblePaneView()
    {
        InitializeComponent();
        Tree.AddHandler(KeyDownEvent, Tree_KeyDown, RoutingStrategies.Tunnel);
        Tree.DoubleTapped += (_, e) =>
        {
            if (Node(e.Source) is not { IsSection: false } n) return;
            _ = Vm?.OpenCommand.ExecuteAsync(n);
            e.Handled = true;
        };
        Tree.ContextRequested += Tree_ContextRequested;
        Tree.AddHandler(PointerPressedEvent, Tree_PointerPressed, RoutingStrategies.Tunnel);
        Tree.AddHandler(PointerMovedEvent, Tree_PointerMoved, RoutingStrategies.Tunnel);
        Tree.AddHandler(PointerReleasedEvent, (_, _) => (_press, _dragNode) = (null, null), RoutingStrategies.Tunnel);
        Tree.AddHandler(DragDrop.DragOverEvent, Tree_DragOver);
        Tree.AddHandler(DragDrop.DropEvent, Tree_Drop);
    }

    AnsibleViewModel? Vm => DataContext as AnsibleViewModel;

    static AnsibleNode? Node(object? source) => ((source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true))?.DataContext as AnsibleNode;

    void Tree_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || Tree.SelectedItem is not AnsibleNode n) return;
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
        if (node is not null) vm.Selected = node;
        var menu = new ContextMenu();
        void Add(string header, Symbol icon, ICommand command) =>
            menu.Items.Add(new MenuItem { Header = header, Command = command, CommandParameter = node, Icon = new SymbolIcon { Symbol = icon, Theme = AppThemes.Get("InlineIconTheme") } });
        if (node is { IsSection: false })
        {
            Add("Open", Symbol.Open, vm.OpenCommand);
            if (node.IsPlaybook)
            {
                Add("Run…", Symbol.Play, vm.RunCommand);
                Add("Export as zip…", Symbol.FolderZip, vm.ExportCommand);
            }
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(new MenuItem { Header = "New playbook…", Command = vm.NewPlaybookCommand, Icon = new SymbolIcon { Symbol = Symbol.DocumentBulletList, Theme = AppThemes.Get("InlineIconTheme") } });
        menu.Items.Add(new MenuItem { Header = "New inventory…", Command = vm.NewInventoryCommand, Icon = new SymbolIcon { Symbol = Symbol.ServerMultiple, Theme = AppThemes.Get("InlineIconTheme") } });
        menu.Items.Add(new MenuItem { Header = "New role…", Command = vm.NewRoleCommand, Icon = new SymbolIcon { Symbol = Symbol.PuzzlePiece, Theme = AppThemes.Get("InlineIconTheme") } });
        menu.Items.Add(new MenuItem { Header = "Import YAML…", Command = vm.ImportCommand, Icon = new SymbolIcon { Symbol = Symbol.ArrowImport, Theme = AppThemes.Get("InlineIconTheme") } });
        if (node is { IsSection: false })
        {
            menu.Items.Add(new Separator());
            Add("Rename…", Symbol.Rename, vm.RenameCommand);
            Add("Delete…", Symbol.Delete, vm.DeleteCommand);
        }
        menu.Open(Tree);
        e.Handled = true;
    }

    // ---- Drag a role onto a playbook ----

    void Tree_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        (_press, _dragNode) = (null, null);
        if (!e.GetCurrentPoint(Tree).Properties.IsLeftButtonPressed || e.ClickCount > 1 || Node(e.Source) is not { IsRole: true } node) return;
        (_press, _pressAt, _dragNode) = (e, e.GetPosition(Tree), node);
    }

    async void Tree_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || _dragNode is not { } node) return;
        var delta = e.GetPosition(Tree) - _pressAt;
        if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
        (_press, _dragNode) = (null, null);
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(NodeFormat, node));
        await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy);
    }

    void Tree_DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.TryGetValue(NodeFormat) is { } dragged && AnsibleViewModel.CanMove(dragged, Node(e.Source)) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void Tree_Drop(object? sender, DragEventArgs e)
    {
        if (Vm is not { } vm || e.DataTransfer.TryGetValue(NodeFormat) is not { } dragged) return;
        _ = vm.MoveAsync(dragged, Node(e.Source));
        e.Handled = true;
    }
}
