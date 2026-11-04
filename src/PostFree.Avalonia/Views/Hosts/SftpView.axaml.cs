using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Core.Ssh;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The SFTP file explorer. Double-click or Enter opens a folder or edits a file; Backspace goes up; F2 renames, Delete deletes,
/// F5 refreshes, Ctrl+L types a path. Files and folders dropped from the OS upload (onto a folder row: into it); files dragged out are
/// fetched to a temporary folder first, then handed to the drop target.
/// </summary>
public partial class SftpView : UserControl
{
    PointerPressedEventArgs? _press;
    Point _pressAt;
    bool _dragging;

    public SftpView()
    {
        InitializeComponent();
        List.AddHandler(KeyDownEvent, List_KeyDown, RoutingStrategies.Tunnel);
        List.DoubleTapped += (_, e) => { if (Row(e.Source) is { } r) _ = Vm?.OpenCommand.ExecuteAsync(r); };
        List.SelectionChanged += (_, _) => { if (Vm is { } vm) vm.Selection = [.. List.SelectedItems?.OfType<FileRow>() ?? []]; };
        List.ContextRequested += List_ContextRequested;
        List.AddHandler(PointerPressedEvent, List_PointerPressed, RoutingStrategies.Tunnel);
        List.AddHandler(PointerMovedEvent, List_PointerMoved, RoutingStrategies.Tunnel);
        List.AddHandler(PointerReleasedEvent, (_, _) => _press = null, RoutingStrategies.Tunnel);
        List.AddHandler(DragDrop.DragOverEvent, List_DragOver);
        List.AddHandler(DragDrop.DropEvent, List_Drop);
        Tree.AddHandler(TappedEvent, (_, e) =>
        {
            if (Folder(e.Source) is { } f && !e.Handled) _ = Vm?.OpenFolderCommand.ExecuteAsync(f);
        });
        CrumbBar.PointerPressed += (_, e) => { if (e.Source == CrumbBar) EditPath(); };
        PathBox.AddHandler(KeyDownEvent, PathBox_KeyDown, RoutingStrategies.Tunnel);
        PathBox.LostFocus += (_, _) => PathBox.IsVisible = false;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.L && e.KeyModifiers == KeyModifiers.Control) { EditPath(); e.Handled = true; }
            else if (e.Key == Key.F5) { _ = Vm?.RefreshCommand.ExecuteAsync(null); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
    }

    SftpTabViewModel? Vm => DataContext as SftpTabViewModel;

    static FileRow? Row(object? source) => ((source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true))?.DataContext as FileRow;

    static FolderNode? Folder(object? source) => ((source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true))?.DataContext as FolderNode;

    void Chevron_Tapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is FolderNode node) _ = Vm?.ToggleFolderCommand.ExecuteAsync(node);
        e.Handled = true;
    }

    void EditPath()
    {
        PathBox.IsVisible = true;
        PathBox.Focus();
        PathBox.SelectAll();
    }

    void PathBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = Vm?.GoToCommand.ExecuteAsync(PathBox.Text);
            PathBox.IsVisible = false;
            List.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (Vm is { } vm) vm.PathText = vm.CurrentPath;
            PathBox.IsVisible = false;
            List.Focus();
            e.Handled = true;
        }
    }

    void List_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        var row = List.SelectedItem as FileRow;
        if (ShortcutKeys.Matches(AppShortcuts.SidebarOpen, e) && row is not null) _ = vm.OpenCommand.ExecuteAsync(row);
        else if (e.Key == Key.Back && e.KeyModifiers == KeyModifiers.None) _ = vm.UpCommand.ExecuteAsync(null);
        else if (e.Key == Key.F2 && row is not null) _ = vm.RenameCommand.ExecuteAsync(row);
        else if (e.Key == Key.Delete && row is not null) _ = vm.DeleteCommand.ExecuteAsync(row);
        else return;
        e.Handled = true;
    }

    static MenuItem Item(string header, Symbol icon, ICommand command, object? parameter) => new()
    {
        Header = header, Command = command, CommandParameter = parameter, Icon = new SymbolIcon { Symbol = icon, FontSize = 16 },
    };

    void List_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var row = Row(e.Source);
        if (row is not null && !List.SelectedItems!.Contains(row)) List.SelectedItem = row;
        var menu = new ContextMenu();
        if (row is not null)
        {
            var many = vm.Selection.Count > 1;
            if (!many) menu.Items.Add(Item(row.IsDirectory ? "Open" : "Edit", row.IsDirectory ? Symbol.FolderOpen : Symbol.Edit, vm.OpenCommand, row));
            menu.Items.Add(Item(many ? $"Download {vm.Selection.Count} items…" : "Download…", Symbol.ArrowDownload, vm.DownloadCommand, row));
            menu.Items.Add(new Separator());
            if (!many) menu.Items.Add(Item("Rename…", Symbol.Rename, vm.RenameCommand, row));
            menu.Items.Add(Item("Permissions…", Symbol.LockClosed, vm.ChmodCommand, row));
            menu.Items.Add(Item(many ? "Copy paths" : "Copy path", Symbol.Copy, vm.CopyPathCommand, row));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item(many ? $"Delete {vm.Selection.Count} items…" : "Delete…", Symbol.Delete, vm.DeleteCommand, row));
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(Item("New folder…", Symbol.FolderAdd, vm.NewFolderCommand, null));
        menu.Items.Add(Item("New file…", Symbol.DocumentAdd, vm.NewFileCommand, null));
        menu.Items.Add(Item("Upload files…", Symbol.ArrowUpload, vm.UploadCommand, null));
        menu.Items.Add(Item("Refresh", Symbol.ArrowClockwise, vm.RefreshCommand, null));
        menu.Open(List);
        e.Handled = true;
    }

    // ---- Drop from the OS: upload ----

    void List_DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = !_dragging && e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    async void List_Drop(object? sender, DragEventArgs e)
    {
        if (Vm is not { } vm || _dragging || e.DataTransfer.TryGetFiles() is not { } items) return;
        e.Handled = true;
        var paths = items.Select(i => i.TryGetLocalPath()).OfType<string>().ToList();
        var into = Row(e.Source) is { IsDirectory: true } folder ? folder.Entry.Path : null;
        if (paths.Count > 0) await vm.UploadAsync(paths, into);
    }

    // ---- Drag out to the OS: download first, then drag the local copies ----

    void List_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _press = null;
        if (!e.GetCurrentPoint(List).Properties.IsLeftButtonPressed || Row(e.Source) is null) return;
        (_press, _pressAt) = (e, e.GetPosition(List));
    }

    async void List_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || Vm is not { } vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var delta = e.GetPosition(List) - _pressAt;
        if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6) return;
        _press = null;
        // NOTE: the OS drop target pulls finished files only, so small files are fetched before the drag starts (the pointer is held
        // meanwhile); folders and selections over SftpTabViewModel.DragOutLimit use Download. Upgrade path: a virtual-file drag
        // (Windows FileContents streams, macOS file promises) that streams while the drop runs.
        if (vm.StageForDrag(vm.Selection) is not { } staged) return;
        _dragging = true;
        try
        {
            await Task.WhenAll(staged.Jobs.Select(j => WaitForAsync(j)));
            if (staged.Jobs.Any(j => j.State != TransferState.Done)) return;
            var data = new DataTransfer();
            foreach (var path in staged.Paths)
                if (await storage.TryGetFileFromPathAsync(path) is { } file) data.Add(DataTransferItem.CreateFile(file));
            await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy);
        }
        finally { _dragging = false; }
    }

    static async Task WaitForAsync(TransferJob job)
    {
        while (!job.IsFinished) await Task.Delay(30);
    }
}
