using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Core.Ssh;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The SFTP file explorer. Double-click or Enter opens a folder or edits a file; Backspace / Alt+Up go up, Alt+Left / Alt+Right (and
/// the mouse's back and forward buttons) walk the history; F2 renames, F6 moves, F7 makes a folder, Delete deletes, Alt+Enter sets
/// permissions, Ctrl+Shift+C copies paths, F5 refreshes, Ctrl+L types a path, Ctrl+F (or typing in the list) filters, Ctrl+H shows dot
/// files, Ctrl+D bookmarks the folder. Files and folders dropped from the OS upload (onto a folder row: into it); files dragged out are
/// fetched to a temporary folder first, then handed to the drop target.
/// </summary>
public partial class SftpView : UserControl
{
    PointerPressedEventArgs? _press;
    Point _pressAt;
    bool _dragging;
    SftpTabViewModel? _vm;
    bool _listFocused; // the last focus inside this view was in the list
    string? _shownPath; // the folder of the rows shown last

    public SftpView()
    {
        InitializeComponent();
        List.AddHandler(KeyDownEvent, List_KeyDown, RoutingStrategies.Tunnel);
        List.AddHandler(TextInputEvent, List_TextInput, RoutingStrategies.Tunnel);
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
        CrumbBar.PointerPressed += (_, e) => { if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is null) EditPath(); };
        PathBox.AddHandler(KeyDownEvent, PathBox_KeyDown, RoutingStrategies.Tunnel);
        PathBox.LostFocus += (_, _) => PathBox.IsVisible = false;
        FilterBox.AddHandler(KeyDownEvent, FilterBox_KeyDown, RoutingStrategies.Tunnel);
        BookmarksButton.Click += (_, _) => { if (Vm is not null) BookmarksMenu().Open(BookmarksButton); };
        AddHandler(KeyDownEvent, View_KeyDown, RoutingStrategies.Tunnel);
        AddHandler(GotFocusEvent, (_, _) => _listFocused = List.IsKeyboardFocusWithin);
        // The mouse's back and forward buttons walk the history, as in a browser or a file manager.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
            if (kind == PointerUpdateKind.XButton1Pressed) _ = Vm?.BackCommand.ExecuteAsync(null);
            else if (kind == PointerUpdateKind.XButton2Pressed) _ = Vm?.ForwardCommand.ExecuteAsync(null);
            else return;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    SftpTabViewModel? Vm => DataContext as SftpTabViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is { } old)
        {
            old.RowsShown -= OnRowsShown;
            old.PropertyChanged -= OnVmChanged;
        }
        if ((_vm = Vm) is { } vm)
        {
            vm.RowsShown += OnRowsShown;
            vm.PropertyChanged += OnVmChanged;
        }
    }

    void OnVmChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // A long path keeps its end (the current folder) in view.
        if (e.PropertyName == nameof(SftpTabViewModel.Crumbs)) Dispatcher.UIThread.Post(() => CrumbScroll.ScrollToEnd(), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// A new listing: selects the rows the view-model kept (the selection before a refresh, the folder just left after Up or Back) and
    /// scrolls to the first (a new folder without one starts at the top; a refresh keeps the scroll); with the list focused, focus moves
    /// there so the arrow keys carry on.
    /// </summary>
    void OnRowsShown(IReadOnlyList<FileRow> rows, int[] picked) => Dispatcher.UIThread.Post(() =>
    {
        if (!ReferenceEquals(List.ItemsSource, rows) || Vm is not { } vm) return; // a newer listing is on its way
        var newFolder = vm.CurrentPath != _shownPath;
        _shownPath = vm.CurrentPath;
        var focused = ListHasFocus();
        var selection = List.Selection;
        selection.BeginBatchUpdate();
        try
        {
            selection.Clear();
            foreach (var i in picked) selection.Select(i);
        }
        finally { selection.EndBatchUpdate(); }
        if (rows.Count == 0) return;
        var target = picked.Length > 0 ? picked[0] : newFolder ? 0 : -1;
        if (target >= 0) List.ScrollIntoView(target);
        if (focused && (target >= 0 || !List.IsKeyboardFocusWithin)) List.ContainerFromIndex(Math.Max(target, 0))?.Focus();
    }, DispatcherPriority.Loaded);

    /// <summary>The keyboard is in the list, or was until a new listing took its focused row away (the focus is then nowhere).</summary>
    bool ListHasFocus() =>
        List.IsKeyboardFocusWithin || _listFocused && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is null or TopLevel;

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

    /// <summary>Keyboard focus to the list (its items take focus, not the list): the selected row, else the first (selected too when <paramref name="selectFirst"/>).</summary>
    void FocusList(bool selectFirst = true)
    {
        if (selectFirst && List.SelectedIndex < 0 && List.ItemCount > 0) List.SelectedIndex = 0;
        List.ContainerFromIndex(Math.Max(0, List.SelectedIndex))?.Focus();
    }

    void PathBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = Vm?.GoToCommand.ExecuteAsync(PathBox.Text);
            PathBox.IsVisible = false;
            FocusList(selectFirst: false);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (Vm is { } vm) vm.PathText = vm.CurrentPath;
            PathBox.IsVisible = false;
            FocusList(selectFirst: false);
            e.Handled = true;
        }
    }

    void FilterBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.Escape)
        {
            // Esc clears the filter; on an empty one it goes back to the list.
            if (vm.Filter.Length > 0) vm.Filter = "";
            else FocusList();
        }
        else if (e.Key is Key.Enter or Key.Down) FocusList();
        else return;
        e.Handled = true;
    }

    /// <summary>Type-to-filter: a printable key typed in the list goes to the filter box.</summary>
    void List_TextInput(object? sender, TextInputEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Text) || e.Text.Any(char.IsControl) || Vm is not { } vm) return;
        vm.Filter += e.Text;
        FilterBox.Focus();
        FilterBox.CaretIndex = vm.Filter.Length;
        e.Handled = true;
    }

    /// <summary>The keys that work anywhere in the explorer (the list, the tree, the boxes).</summary>
    void View_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        var command = ShortcutKeys.CommandModifier;
        var inText = e.Source is TextBox;
        switch (e.Key, e.KeyModifiers)
        {
            case (Key.L, var m) when m == command: EditPath(); break;
            case (Key.F, var m) when m == command:
                FilterBox.Focus();
                FilterBox.SelectAll();
                break;
            case (Key.H, var m) when m == command: vm.ShowHidden = !vm.ShowHidden; break;
            case (Key.D, var m) when m == command: vm.ToggleBookmarkCommand.Execute(null); break;
            case (Key.F5, KeyModifiers.None): _ = vm.RefreshCommand.ExecuteAsync(null); break;
            case (Key.F7, KeyModifiers.None): _ = vm.NewFolderCommand.ExecuteAsync(null); break;
            case (Key.Left, KeyModifiers.Alt) when !inText: _ = vm.BackCommand.ExecuteAsync(null); break;
            case (Key.Right, KeyModifiers.Alt) when !inText: _ = vm.ForwardCommand.ExecuteAsync(null); break;
            case (Key.Up, KeyModifiers.Alt) when !inText: _ = vm.UpCommand.ExecuteAsync(null); break;
            default: return;
        }
        e.Handled = true;
    }

    void List_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        var row = List.SelectedItem as FileRow;
        var any = vm.Selection.Count > 0;
        if (ShortcutKeys.Matches(AppShortcuts.SidebarOpen, e) && row is not null) _ = vm.OpenCommand.ExecuteAsync(row);
        else if (e.Key == Key.Back && e.KeyModifiers == KeyModifiers.None) _ = vm.UpCommand.ExecuteAsync(null);
        else if (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None && row is not null) _ = vm.RenameCommand.ExecuteAsync(row);
        else if (e.Key == Key.F6 && e.KeyModifiers == KeyModifiers.None && any) _ = vm.MoveCommand.ExecuteAsync(null);
        else if (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None && any) _ = vm.DeleteCommand.ExecuteAsync(null);
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Alt && any) _ = vm.ChmodCommand.ExecuteAsync(null);
        else if (e.Key == Key.C && e.KeyModifiers == (ShortcutKeys.CommandModifier | KeyModifiers.Shift)) _ = vm.CopyPathCommand.ExecuteAsync(null);
        else return;
        e.Handled = true;
    }

    static MenuItem Item(string header, Symbol icon, ICommand command, object? parameter) => new()
    {
        Header = header, Command = command, CommandParameter = parameter, Icon = new SymbolIcon { Symbol = icon, FontSize = 16 },
    };

    void List_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is null) return;
        var row = Row(e.Source);
        if (row is not null && !List.SelectedItems!.Contains(row)) List.SelectedItem = row;
        MenuFor(row).Open(List);
        e.Handled = true;
    }

    /// <summary>The list's menu: on <paramref name="row"/> (and the rest of the selection), or on empty space for null.</summary>
    internal ContextMenu MenuFor(FileRow? row)
    {
        var vm = Vm!;
        var menu = new ContextMenu();
        if (row is not null)
        {
            var many = vm.Selection.Count > 1;
            if (!many) menu.Items.Add(Item(row.IsDirectory ? "Open" : "Edit", row.IsDirectory ? Symbol.FolderOpen : Symbol.Edit, vm.OpenCommand, row));
            menu.Items.Add(Item(many ? $"Download {vm.Selection.Count} items…" : "Download…", Symbol.ArrowDownload, vm.DownloadCommand, row));
            menu.Items.Add(new Separator());
            if (!many) menu.Items.Add(Item("Rename…", Symbol.Rename, vm.RenameCommand, row));
            menu.Items.Add(Item("Move to…", Symbol.FolderArrowRight, vm.MoveCommand, row));
            menu.Items.Add(Item("Permissions…", Symbol.LockClosed, vm.ChmodCommand, row));
            menu.Items.Add(Item(many ? "Copy paths" : "Copy path", Symbol.Copy, vm.CopyPathCommand, row));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item(many ? $"Delete {vm.Selection.Count} items…" : "Delete…", Symbol.Delete, vm.DeleteCommand, row));
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(Item("New folder…", Symbol.FolderAdd, vm.NewFolderCommand, null));
        menu.Items.Add(Item("New file…", Symbol.DocumentAdd, vm.NewFileCommand, null));
        menu.Items.Add(Item("Upload files…", Symbol.ArrowUpload, vm.UploadCommand, null));
        menu.Items.Add(Item("Open terminal here", Symbol.WindowConsole, vm.OpenTerminalHereCommand, null));
        menu.Items.Add(Item("Refresh", Symbol.ArrowClockwise, vm.RefreshCommand, null));
        return MenuKeys.Hint(menu, ("Open", "Enter"), ("Edit", "Enter"), ("Rename", "F2"), ("Move", "F6"), ("Permissions", "Alt+Enter"), ("Copy path", "Ctrl+Shift+C"),
            ("Delete", "Delete"), ("New folder", "F7"), ("Refresh", "F5"));
    }

    /// <summary>The star button's menu: bookmark (or un-bookmark) this folder, the host's bookmarks, the folders opened in this tab.</summary>
    internal ContextMenu BookmarksMenu()
    {
        var vm = Vm!;
        var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };
        var toggle = Item(vm.IsBookmarked ? "Remove this folder's bookmark" : "Bookmark this folder", vm.IsBookmarked ? Symbol.StarOff : Symbol.StarAdd, vm.ToggleBookmarkCommand, null);
        toggle.InputGesture = new KeyGesture(Key.D, ShortcutKeys.CommandModifier);
        menu.Items.Add(toggle);
        void Section(string title, IReadOnlyList<string> paths, Symbol icon)
        {
            if (paths.Count == 0) return;
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = title, IsEnabled = false });
            foreach (var p in paths)
            {
                var item = Item(p, icon, vm.GoToCommand, p);
                item.IsEnabled = p != vm.CurrentPath;
                menu.Items.Add(item);
            }
        }
        Section("Bookmarks", vm.Bookmarks, Symbol.Star);
        Section("Recent", vm.RecentFolders, Symbol.History);
        return menu;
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
