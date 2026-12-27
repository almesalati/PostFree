using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Core.Sql;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The Databases pane. Click a chevron (or Right / Left) to expand or collapse a row; double-click or Enter: open (a saved query,
/// a SQL script of the library, a table's data, an object's properties) or expand; right click: the row's actions; drag a group, connection,
/// saved query or diagram onto a group (or empty space) to move it, and a SQL script or script folder onto a script folder. Ctrl or
/// Shift selects several: dragging one of them, or Move to on it, moves them all.
/// </summary>
public partial class DatabasesPaneView : UserControl
{
    static readonly DataFormat<DbNode[]> NodeFormat = DataFormat.CreateInProcessFormat<DbNode[]>("PostFree.DbNodes");
    PointerPressedEventArgs? _press;
    Point _pressAt;
    DbNode? _dragNode;
    ListBoxItem? _dropTarget;
    /// <summary>A drop this close to a group row's top edge places in front of it instead of into it.</summary>
    const double BeforeEdge = 6;

    public DatabasesPaneView()
    {
        InitializeComponent();
        List.AddHandler(KeyDownEvent, List_KeyDown, RoutingStrategies.Tunnel);
        List.DoubleTapped += (_, e) => { if (Node(e.Source) is { } n) _ = Vm?.ActivateCommand.ExecuteAsync(n); };
        List.ContextRequested += List_ContextRequested;
        List.SelectionChanged += (_, _) => { if (Vm is { } vm) vm.Selection = [.. List.SelectedItems?.OfType<DbNode>() ?? []]; };
        List.AddHandler(PointerPressedEvent, List_PointerPressed, RoutingStrategies.Tunnel);
        List.AddHandler(PointerMovedEvent, List_PointerMoved, RoutingStrategies.Tunnel);
        List.AddHandler(PointerReleasedEvent, (_, _) => (_press, _dragNode) = (null, null), RoutingStrategies.Tunnel);
        List.AddHandler(DragDrop.DragOverEvent, List_DragOver);
        List.AddHandler(DragDrop.DropEvent, List_Drop);
        List.AddHandler(DragDrop.DragLeaveEvent, (_, _) => ShowDrop(null, into: false));
    }

    DatabasesViewModel? Vm => DataContext as DatabasesViewModel;

    static DbNode? Node(object? source) => ((source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true))?.DataContext as DbNode;

    void Chevron_Tapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is DbNode node) _ = Vm?.ToggleCommand.ExecuteAsync(node);
        e.Handled = true;
    }

    void List_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || List.SelectedItem is not DbNode node) return;
        if (ShortcutKeys.Matches(AppShortcuts.SidebarOpen, e)) _ = vm.ActivateCommand.ExecuteAsync(node);
        else if (e.Key == Key.Right && node is { CanExpand: true, IsExpanded: false } || e.Key == Key.Left && node.IsExpanded) _ = vm.ToggleCommand.ExecuteAsync(node);
        else if (e.Key == Key.Left && node.Parent is { } parent) // as tree views do: Left on a leaf or a collapsed node goes to its parent
        {
            vm.Selected = parent;
            List.ScrollIntoView(parent);
        }
        else if (e.Key == Key.F2 && node.IsEditable) _ = vm.RenameCommand.ExecuteAsync(node);
        else if (e.Key == Key.Delete && node.IsEditable) _ = vm.DeleteCommand.ExecuteAsync(node);
        else return;
        e.Handled = true;
    }

    // ---- Context menu: the row's actions ----

    void List_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var node = Node(e.Source);
        if (node is not null && !(List.SelectedItems?.Contains(node) ?? false)) vm.Selected = node; // outside the selection: just that row
        var menu = new ContextMenu();
        void Add(string header, string icon, ICommand command, object? parameter = null) =>
            menu.Items.Add(new MenuItem
            {
                Header = header, Command = command, CommandParameter = parameter ?? node,
                Icon = new SymbolIcon { Symbol = Enum.TryParse<Symbol>(icon, out var s) ? s : Symbol.Circle, FontSize = 16 },
            });
        void Sep() { if (menu.Items.Count > 0 && menu.Items[^1] is not Separator) menu.Items.Add(new Separator()); }

        if (node?.HasConnection == true && node.Kind is not (DbNodeKind.Message or DbNodeKind.Query or DbNodeKind.Diagram))
        {
            Add("New query", "DocumentText", vm.NewQueryCommand);
            if (node.IsTableLike)
            {
                var statements = new MenuItem { Header = "New statement", Icon = new SymbolIcon { Symbol = Symbol.DocumentAdd, FontSize = 16 } };
                foreach (var (header, template) in ((string, SqlTemplate)[])[("SELECT", SqlTemplate.Select), ("SELECT count(*)", SqlTemplate.Count), ("INSERT", SqlTemplate.Insert), ("UPDATE", SqlTemplate.Update), ("DELETE", SqlTemplate.Delete)])
                    if (template < SqlTemplate.Insert || node.Object?.Kind == DbObjectKind.Table)
                        statements.Items.Add(new MenuItem { Header = header, Command = vm.TemplateCommand, CommandParameter = (node, template) });
                menu.Items.Add(statements);
            }
            if (vm.CurrentQuery is { } query)
            {
                if (node.Kind is DbNodeKind.Connection or DbNodeKind.Database && query.CanPickTarget) Add("Use in the current query", "PlugConnected", vm.UseInQueryCommand);
                if (node.Object is not null) Add("Insert name into the query", "TextAdd", vm.InsertNameCommand);
            }
            if (node.IsTableLike)
            {
                Add("View data", "TableSimple", vm.ViewDataCommand);
                Add("Properties", "Info", vm.PropertiesCommand);
                Add("Generate DDL", "Code", vm.GenerateDdlCommand);
            }
            else if (node.Kind is DbNodeKind.Object or DbNodeKind.Schema)
            {
                Add("Properties", "Info", vm.PropertiesCommand);
                Add("Generate DDL", "Code", vm.GenerateDdlCommand);
            }
            else if (node.Kind == DbNodeKind.Column) Add("Table properties", "Info", vm.PropertiesCommand);
            if (node.IsPostgres && node.Kind is DbNodeKind.Connection or DbNodeKind.Database) Add("Server dashboard", "DataLine", vm.DashboardCommand);
            if (node.CanDiagram) Add("Open diagram", "Organization", vm.OpenDiagramCommand);
            // A database's own actions: a PostgreSQL database row, or the connection (for SQLite it is the database).
            if (node.Kind is DbNodeKind.Connection or DbNodeKind.Database or DbNodeKind.Schema)
            {
                Sep();
                Add("New table…", "TableAdd", vm.NewTableCommand);
                if (node.IsPostgres && node.Kind != DbNodeKind.Schema) Add("New schema…", "FolderAdd", vm.NewSchemaCommand);
                if (node.IsPostgres && node.Kind == DbNodeKind.Connection) Add("New database…", "DatabaseLink", vm.NewDatabaseCommand);
            }
            if (node.Kind == DbNodeKind.Database || node is { Kind: DbNodeKind.Connection, IsPostgres: false })
            {
                var maintenance = new MenuItem { Header = "Maintenance", Icon = new SymbolIcon { Symbol = Symbol.Wrench, FontSize = 16 } };
                void Task(string header, ICommand command) => maintenance.Items.Add(new MenuItem { Header = header, Command = command, CommandParameter = node });
                Task("Vacuum", vm.VacuumCommand);
                Task("Analyze", vm.AnalyzeCommand);
                Task("Reindex", vm.ReindexCommand);
                if (!node.IsPostgres)
                {
                    Task("Integrity check", vm.IntegrityCheckCommand);
                    Task("Optimize", vm.OptimizeCommand);
                }
                menu.Items.Add(maintenance);
                if (!node.IsPostgres) Add("Back up file…", "Save", vm.BackUpFileCommand);
            }
            if (node.Kind is DbNodeKind.Connection or DbNodeKind.Database) Add("Copy connection URL", "Link", vm.CopyConnectionUrlCommand);
            Sep();
            Add("Refresh", "ArrowClockwise", vm.RefreshCommand);
            Add("Copy name", "Copy", vm.CopyNameCommand);
            if (node.Kind is DbNodeKind.Object or DbNodeKind.Schema) { Sep(); Add("Drop…", "Delete", vm.DropCommand); }
            if (node is { Kind: DbNodeKind.Database, IsPostgres: true }) { Sep(); Add("Drop database…", "Delete", vm.DropDatabaseCommand); }
        }
        if (node?.Kind is DbNodeKind.Query or DbNodeKind.Script) Add("Open", "DocumentText", vm.ActivateCommand);
        if (node?.Kind == DbNodeKind.Query) Add("Copy SQL", "Copy", vm.CopyQuerySqlCommand);
        if (node?.Kind == DbNodeKind.Diagram) Add("Open", "Organization", vm.ActivateCommand);
        if (node?.Kind == DbNodeKind.Connection)
        {
            Sep();
            Add("Edit connection…", "Edit", vm.EditConnectionCommand);
            Add("Duplicate connection", "DocumentCopy", vm.DuplicateConnectionCommand);
            Add(vm.IsPinned(node) ? "Unpin" : "Pin to top", "Pin", vm.TogglePinCommand);
        }
        var inLibrary = node?.ScriptPath is not null;
        if (inLibrary)
        {
            Sep();
            Add("New SQL script…", "DocumentAdd", vm.NewSqlScriptCommand);
            Add("New script folder…", "FolderAdd", vm.NewScriptFolderCommand);
        }
        if (node?.IsEditable == true)
        {
            Sep();
            var batch = vm.Batch(node);
            if (vm.MoveTargets(batch) is { Count: > 0 } targets)
            {
                var move = new MenuItem { Header = batch.Count > 1 ? $"Move {batch.Count} to" : "Move to", Icon = new SymbolIcon { Symbol = Symbol.FolderArrowRight, FontSize = 16 } };
                foreach (var (label, request) in targets) move.Items.Add(new MenuItem { Header = label, Command = vm.MoveToCommand, CommandParameter = request });
                menu.Items.Add(move);
            }
            Add(batch.Count > 1 ? $"Export {batch.Count}…" : "Export…", "FolderZip", vm.ExportItemsCommand);
            Add("Rename…", "Rename", vm.RenameCommand);
            Add("Delete…", "Delete", vm.DeleteCommand);
        }
        Sep();
        Add("New connection…", "DatabaseLink", vm.NewConnectionCommand);
        Add("New group…", "FolderAdd", vm.NewGroupCommand, node?.Kind == DbNodeKind.Group ? node : null);
        Add("New diagram…", "TableAdd", vm.NewDiagramCommand);
        if (!inLibrary) Add("New SQL script…", "DocumentAdd", vm.NewSqlScriptCommand, null);
        MenuKeys.Hint(menu, (node?.Kind is DbNodeKind.Query or DbNodeKind.Script or DbNodeKind.Diagram ? "Open" : "View data", "Enter"), ("Rename", "F2"), ("Delete", "Delete")).Open(List);
        e.Handled = true;
    }

    // ---- Drag a row onto a group or script folder ----

    void List_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        (_press, _dragNode) = (null, null);
        if (!e.GetCurrentPoint(List).Properties.IsLeftButtonPressed || Node(e.Source) is not { IsMovable: true } node) return;
        (_press, _pressAt, _dragNode) = (e, e.GetPosition(List), node);
    }

    async void List_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || _dragNode is not { } node) return;
        var delta = e.GetPosition(List) - _pressAt;
        if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
        (_press, _dragNode) = (null, null);
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(NodeFormat, Vm?.Batch(node).ToArray() ?? [node]));
        try { await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move); }
        finally { ShowDrop(null, into: false); }
    }

    /// <summary>
    /// Where a drop would land: groups and connections dropped on a connection go in front of it, on a group's top edge in front
    /// of the group; anything else moves into the group (or script folder) under the pointer; empty space is the top level.
    /// </summary>
    (ListBoxItem? Item, DbNode? Target, bool Before)? DropAt(DragEventArgs e)
    {
        if (Vm is not { } vm || e.DataTransfer.TryGetValue(NodeFormat) is not { } dragged) return null;
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        var target = item?.DataContext as DbNode;
        if (target is { Kind: DbNodeKind.Connection or DbNodeKind.Group } && (target.Kind == DbNodeKind.Connection || e.GetPosition(item!).Y < BeforeEdge)
            && vm.CanPlaceBefore(dragged, target))
            return (item, target, true);
        return vm.CanDrop(dragged, target) ? (target is null ? null : item, target, false) : null;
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
        if (Vm is not { } vm || drop is not { } d || e.DataTransfer.TryGetValue(NodeFormat) is not { } dragged) return;
        _ = d.Before ? vm.PlaceBeforeAsync(dragged, d.Target!) : vm.DropOnto(dragged, d.Target);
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
