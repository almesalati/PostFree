using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Sidebar glue: the collection picker, click-to-open, inline rename focus, tree keyboard (Shortcuts.Sidebar.cs), drag/drop with a
/// drop indicator, row context menus, section resizing, and Ctrl+Shift+F on the window.
/// </summary>
public partial class SidebarView : UserControl
{
    static readonly DataFormat<TreeNodeViewModel> NodeFormat = DataFormat.CreateInProcessFormat<TreeNodeViewModel>("PostFree.SidebarNode");
    static readonly DataFormat<Core.Model.EnvironmentModel[]> EnvironmentsFormat = DataFormat.CreateInProcessFormat<Core.Model.EnvironmentModel[]>("PostFree.SidebarEnvironments");
    PointerPressedEventArgs? _envPress;
    Point _envPressAt;
    SidebarEnvironment? _envDrag;

    /// <summary>Pointer within this many pixels of a row's top edge drops "before" it; elsewhere on a folder drops "into" it.</summary>
    const double BeforeEdge = 6;

    PointerPressedEventArgs? _press;
    Point _pressAt;
    TreeNodeViewModel? _dragNode;
    ListBoxItem? _dropTarget;
    MainViewModel? _main;
    SidebarViewModel? _sidebar;
    Window? _window;
    readonly KeyBinding _focusSearch;
    bool _pluginMenuAdded;

    public SidebarView()
    {
        InitializeComponent();
        _focusSearch = new KeyBinding { Command = new RelayCommand(FocusSearch) };
        ShortcutKeys.Bind(_focusSearch, AppShortcuts.FocusSidebarSearch);

        // Tunnel: these run before the TextBox / ListBox handle the keys and pointer themselves.
        SearchBox.AddHandler(KeyDownEvent, SearchBox_KeyDown, RoutingStrategies.Tunnel);
        Tree.AddHandler(KeyDownEvent, Tree_KeyDown, RoutingStrategies.Tunnel);
        EnvironmentList.AddHandler(KeyDownEvent, EnvironmentList_KeyDown, RoutingStrategies.Tunnel);
        Tree.AddHandler(PointerPressedEvent, Tree_PointerPressed, RoutingStrategies.Tunnel);
        Tree.AddHandler(PointerMovedEvent, Tree_PointerMoved, RoutingStrategies.Tunnel);
        Tree.AddHandler(PointerReleasedEvent, (_, _) => EndPress(), RoutingStrategies.Tunnel);
        Tree.AddHandler(DragDrop.DragOverEvent, Tree_DragOver);
        Tree.AddHandler(DragDrop.DragLeaveEvent, (_, _) => ShowDrop(null, into: false));
        Tree.AddHandler(DragDrop.DropEvent, Tree_Drop);
        Tree.ContextRequested += Tree_ContextRequested;
        EnvironmentList.ContextRequested += EnvironmentList_ContextRequested;
        EnvironmentList.SelectionChanged += (_, _) =>
        {
            if (_sidebar is { } sidebar) sidebar.EnvironmentSelection = [.. EnvironmentList.SelectedItems?.OfType<SidebarEnvironment>() ?? []];
        };
        // Drag environments onto a folder row, an environment in a folder, or empty space (the top).
        EnvironmentList.AddHandler(PointerPressedEvent, (_, e) =>
        {
            (_envPress, _envDrag) = (null, null);
            if (!e.GetCurrentPoint(EnvironmentList).Properties.IsLeftButtonPressed || e.Source is TextBox) return;
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is SidebarEnvironment { IsEditing: false } env)
                (_envPress, _envPressAt, _envDrag) = (e, e.GetPosition(EnvironmentList), env);
        }, RoutingStrategies.Tunnel);
        EnvironmentList.AddHandler(PointerMovedEvent, async (_, e) =>
        {
            if (_envPress is not { } press || _envDrag is not { } env || _sidebar is not { } sidebar) return;
            var delta = e.GetPosition(EnvironmentList) - _envPressAt;
            if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
            (_envPress, _envDrag) = (null, null);
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(EnvironmentsFormat, sidebar.EnvironmentBatch(env).ToArray()));
            await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move);
        }, RoutingStrategies.Tunnel);
        EnvironmentList.AddHandler(PointerReleasedEvent, (_, _) => (_envPress, _envDrag) = (null, null), RoutingStrategies.Tunnel);
        EnvironmentList.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = e.DataTransfer.TryGetValue(EnvironmentsFormat) is { } envs && SidebarViewModel.CanDropEnvironments(envs, EnvironmentRow(e.Source))
                ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        });
        EnvironmentList.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (_sidebar is { } sidebar && e.DataTransfer.TryGetValue(EnvironmentsFormat) is { } envs) sidebar.DropEnvironments(envs, EnvironmentRow(e.Source));
            e.Handled = true;
        });
        CollectionButton.ContextRequested += CollectionButton_ContextRequested;
        CollectionButton.AddHandler(DragDrop.DragOverEvent, CollectionButton_DragOver);
        CollectionButton.AddHandler(DragDrop.DropEvent, CollectionButton_Drop);
        CollectionButton.AddHandler(DragDrop.DragLeaveEvent, (_, _) => CollectionButton.Classes.Remove("dropInto"));
        PickerSearch.AddHandler(KeyDownEvent, Picker_KeyDown, RoutingStrategies.Tunnel);
        PickerList.AddHandler(KeyDownEvent, Picker_KeyDown, RoutingStrategies.Tunnel);
    }

    WorkspaceViewModel? Workspace => _main?.Workspace;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window is not null && !_window.KeyBindings.Contains(_focusSearch)) _window.KeyBindings.Add(_focusSearch);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _window?.KeyBindings.Remove(_focusSearch);
        _window = null;
    }

    /// <summary>Follows workspace switches so reveal requests reach this view.</summary>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_main is not null) _main.PropertyChanged -= OnMainChanged;
        _main = DataContext as MainViewModel;
        if (_main is not null) _main.PropertyChanged += OnMainChanged;
        Attach();
    }

    void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Workspace)) Attach();
    }

    void Attach()
    {
        if (_sidebar is not null)
        {
            _sidebar.RevealRequested -= Reveal;
            _sidebar.FollowedTab -= ShowFollowed;
        }
        _sidebar = Workspace?.Sidebar;
        if (_sidebar is null) return;
        _sidebar.RevealRequested += Reveal;
        _sidebar.FollowedTab += ShowFollowed;
    }

    /// <summary>The active tab's row: selected and in view, without the focus (it's in the tab). Under a collapsed folder: no row is selected.</summary>
    // At idle priority, a step of its own: scrolling far re-binds a viewport of rows, which must not hold up the tab being shown.
    void ShowFollowed(TreeNodeViewModel node) => Dispatcher.UIThread.Post(() =>
    {
        if (!node.IsSelected) return; // another row was picked, or another tab, meanwhile
        Tree.SelectedIndex = IndexOf(node);
        ScrollIntoView(node);
    }, DispatcherPriority.ApplicationIdle);

    public void FocusSearch()
    {
        SearchBox.Focus(NavigationMethod.Tab);
        SearchBox.SelectAll();
    }

    /// <summary>
    /// After the next frame's layout (so new rows are in the list's extent): selects the row, scrolls it just into view if it isn't,
    /// and focuses it (a row in rename mode focuses its own box). ListBox.ScrollIntoView (and AutoScrollToSelectedItem, off in the
    /// XAML) on a row that isn't realized yet runs up to two synchronous layouts of the whole window and re-realizes every row,
    /// 50-300 ms with a just-opened tab; a computed offset scrolls in the next frame and realizes only the rows that come into view.
    /// </summary>
    void Reveal(TreeNodeViewModel node) => AfterLayout(() =>
    {
        SelectRow(node);
        ScrollIntoView(node);
        if (node.IsEditing) return;
        if (ContainerOf(node) is { } row) row.Focus(NavigationMethod.Directional);
        else AfterLayout(() => ContainerOf(node)?.Focus(NavigationMethod.Directional));
    });

    /// <summary>The list's items are row slots (SidebarRows): these map a node to its slot and container, and back.</summary>
    int IndexOf(TreeNodeViewModel node) => _sidebar?.Rows.IndexOf(node) ?? -1;

    Control? ContainerOf(TreeNodeViewModel node) => IndexOf(node) is var i and >= 0 ? Tree.ContainerFromIndex(i) : null;

    void SelectRow(TreeNodeViewModel node)
    {
        if (IndexOf(node) is var i and >= 0) Tree.SelectedIndex = i;
    }

    TreeNodeViewModel? SelectedNode => (Tree.SelectedItem as SidebarRow)?.Node;

    static TreeNodeViewModel? NodeFrom(ListBoxItem? item) => (item?.DataContext as SidebarRow)?.Node;

    void AfterLayout(Action action) =>
        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ => Dispatcher.UIThread.Post(action, DispatcherPriority.Render));

    /// <summary>Moves the list's scroll offset by the least amount that shows the whole row; nothing if it is already visible.</summary>
    // NOTE: assumes rows of one height (one template, the RowHeight token); variable-height rows would need the panel's own
    // estimate (ListBox.ScrollIntoView) again.
    void ScrollIntoView(TreeNodeViewModel node)
    {
        var index = IndexOf(node);
        if (index < 0) return;
        if (Tree.Scroll is not ScrollViewer viewer || Tree.GetRealizedContainers().FirstOrDefault() is not { } sample
            || sample.TranslatePoint(default, viewer) is not { } at)
        {
            Tree.ScrollIntoView(index);
            return;
        }
        var height = sample.Bounds.Height;
        var top = at.Y + (index - Tree.IndexFromContainer(sample)) * height;
        var dy = top < 0 ? top : Math.Max(0, top + height - viewer.Viewport.Height);
        if (dy == 0) return;
        // Scrolling straight to the end of the list before its last row is realized makes the panel re-anchor on that row and
        // recycle every realized row (VirtualizingStackPanel treats it as a jump to the end). Stop 1 px short, let that layout
        // realize the row, then take the last pixel.
        var atEnd = index == Tree.ItemCount - 1 && dy > 1;
        viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y + (atEnd ? dy - 1 : dy));
        if (atEnd) AfterLayout(() => viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y + 1));
    }

    void Select(TreeNodeViewModel? node)
    {
        if (node is null) return;
        SelectRow(node);
        Reveal(node);
    }

    // ---- Mouse ----

    /// <summary>Click a request: open it. Click a folder: expand/collapse (double-click also opens its settings).</summary>
    void Node_Tapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not TreeNodeViewModel { IsEditing: false } node) return;
        if (node.IsFolder) node.IsExpanded = !node.IsExpanded;
        else node.OpenCommand.Execute(null);
    }

    static SidebarEnvironmentRow? EnvironmentRow(object? source) =>
        (source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as SidebarEnvironmentRow;

    void EnvironmentFolder_Tapped(object? sender, TappedEventArgs e) =>
        ((sender as Control)?.DataContext as SidebarEnvironmentFolder)?.ToggleCommand.Execute(null);

    void Environment_Tapped(object? sender, TappedEventArgs e)
    {
        if (FromButton(e)) return; // the active-environment toggle
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Meta)) != 0) return; // building a selection
        if ((sender as Control)?.DataContext is SidebarEnvironment { IsEditing: false } env) env.EditCommand.Execute(null);
    }

    void History_Tapped(object? sender, TappedEventArgs e) =>
        _sidebar?.OpenHistoryCommand.Execute((sender as Control)?.DataContext as SidebarHistoryEntry);

    void Monitor_Tapped(object? sender, TappedEventArgs e) =>
        _sidebar?.OpenMonitorCommand.Execute((sender as Control)?.DataContext as SidebarMonitor);

    static bool FromButton(RoutedEventArgs e) => (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null;

    void ClearAll_Click(object? sender, RoutedEventArgs e)
    {
        _sidebar?.ClearFiltersCommand.Execute(null);
        if (Workspace is { } ws) ws.SearchText = "";
    }

    // ---- Collection picker ----

    void PickerFlyout_Opened(object? sender, EventArgs e)
    {
        if (_sidebar is not { } sidebar) return;
        sidebar.CollectionQuery = "";
        sidebar.RefreshCollectionChoices();
        PickerList.SelectedItem = sidebar.CollectionChoices.FirstOrDefault(c => c.IsActive);
        Dispatcher.UIThread.Post(() => PickerSearch.Focus(NavigationMethod.Tab), DispatcherPriority.Input);
    }

    void Choice_Tapped(object? sender, TappedEventArgs e) => Choose((sender as Control)?.DataContext as SidebarCollection);

    void Choose(SidebarCollection? choice)
    {
        if (choice is null) return;
        PickerButton.Flyout?.Hide();
        _sidebar?.SelectCollection(choice.Model);
    }

    void AllCollections_Click(object? sender, RoutedEventArgs e)
    {
        PickerButton.Flyout?.Hide();
        _sidebar?.SelectCollection(null);
    }

    void NewCollection_Click(object? sender, RoutedEventArgs e)
    {
        PickerButton.Flyout?.Hide();
        _sidebar?.NewCollectionCommand.Execute(null);
    }

    /// <summary>Picker keys: Up / Down move through the list (also from the search box), Enter picks.</summary>
    void Picker_KeyDown(object? sender, KeyEventArgs e)
    {
        if (_sidebar is not { CollectionChoices: { Count: > 0 } choices } || e.KeyModifiers != KeyModifiers.None) return;
        var at = PickerList.SelectedItem is SidebarCollection c ? IndexOf(choices, c) : -1;
        switch (e.Key)
        {
            case Key.Enter: Choose(at >= 0 ? choices[at] : choices[0]); break;
            case Key.Down: PickerList.SelectedItem = choices[Math.Min(at + 1, choices.Count - 1)]; break;
            case Key.Up: PickerList.SelectedItem = choices[Math.Max(at - 1, 0)]; break;
            default: return;
        }
        if (PickerList.SelectedItem is { } item) PickerList.ScrollIntoView(item);
        e.Handled = true;
    }

    static int IndexOf(IReadOnlyList<SidebarCollection> list, SidebarCollection item)
    {
        for (var i = 0; i < list.Count; i++) if (list[i] == item) return i;
        return -1;
    }

    /// <summary>The active collection's row is the picker: right-click it for the collection's menu.</summary>
    void CollectionButton_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_sidebar is { ShowAll: false, ActiveCollection: { } root }) OpenMenu("CollectionMenu", root, CollectionButton);
        e.Handled = true;
    }

    /// <summary>
    /// Dropping on the picker moves the item to the top level of the collection it names. When it shows "All collections" there is
    /// no such collection: no indicator, no move.
    /// </summary>
    void CollectionButton_DragOver(object? sender, DragEventArgs e)
    {
        var drop = IntoActive(e);
        e.DragEffects = drop is null ? DragDropEffects.None : DragDropEffects.Move;
        CollectionButton.Classes.Set("dropInto", drop is not null);
        e.Handled = true;
    }

    void CollectionButton_Drop(object? sender, DragEventArgs e)
    {
        CollectionButton.Classes.Remove("dropInto");
        if (IntoActive(e) is not { } drop) return;
        Workspace?.Drop(drop.Source.Item, drop.Target.Item, before: false);
        e.Handled = true;
    }

    /// <summary>A dragged folder or request, and the collection the picker names (null when it shows "All collections").</summary>
    (TreeNodeViewModel Source, TreeNodeViewModel Target)? IntoActive(DragEventArgs e) =>
        e.DataTransfer.TryGetValue(NodeFormat) is { IsCollection: false } source && _sidebar is { ShowAll: false, ActiveCollection: { } root }
            ? (source, root) : null;

    // ---- Context menus ----

    void Tree_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (ContainerFrom(e.Source) is { } item && NodeFrom(item) is { } node)
        {
            SelectRow(node);
            if (node.IsRequest) AddPluginMenuItems();
            OpenMenu(node.Kind switch { "collection" => "CollectionMenu", "folder" => "FolderMenu", _ => "RequestMenu" }, node, item);
        }
        else OpenMenu("TreeMenu", _main, Tree);
        e.Handled = true;
    }

    /// <summary>Plugins' entries, one submenu per plugin under a separator, added the first time the shared request menu opens. From manifests: the plugin activates only when an entry is chosen.</summary>
    internal void AddPluginMenuItems()
    {
        if (_pluginMenuAdded || PluginService.Current is not { RequestMenuItems.Count: > 0 } service) return;
        if (!Resources.TryGetResource("RequestMenu", null, out var resource) || resource is not ContextMenu menu) return;
        _pluginMenuAdded = true;
        menu.Items.Add(new Separator());
        foreach (var plugin in service.RequestMenuItems.GroupBy(i => i.PluginId))
        {
            var group = new MenuItem { Header = new TextBlock { Text = plugin.First().PluginName }, Icon = ShellMenu.IconControl(MainViewModel.DefaultPluginIcon) };
            foreach (var entry in plugin)
                group.Items.Add(new MenuItem
                {
                    Header = new TextBlock { Text = entry.Title }, // a TextBlock keeps underscores literal
                    Icon = ShellMenu.IconControl(entry.Icon),
                    Command = new RelayCommand(() =>
                    {
                        if (menu.DataContext is TreeNodeViewModel { Item: PostFree.Core.Model.RequestItem request }) _ = service.RunRequestMenuItemAsync(entry, request);
                    }),
                });
            menu.Items.Add(group);
        }
    }

    void EnvironmentList_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (ContainerFrom(e.Source) is not { DataContext: SidebarEnvironmentRow row } item) return;
        if (!(EnvironmentList.SelectedItems?.Contains(row) ?? false)) EnvironmentList.SelectedItem = row; // outside the selection: just that row
        OpenMenu(row is SidebarEnvironmentFolder ? "EnvironmentFolderMenu" : "EnvironmentMenu", row, item);
        e.Handled = true;
    }

    /// <summary>One shared menu per row kind (in the resources) instead of a menu per row.</summary>
    void OpenMenu(string key, object? dataContext, Control target)
    {
        if (!this.TryFindResource(key, out var resource) || resource is not ContextMenu menu) return; // its resources, or NodeMenus.axaml
        menu.DataContext = dataContext;
        menu.Open(target);
    }

    // ---- Rename ----

    void RenameBox_PropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty && e.NewValue is true && sender is TextBox box) FocusRename(box);
    }

    /// <summary>A row realized already editing (a new collection or request) shows its box from the start: no IsVisible change.</summary>
    void RenameBox_Loaded(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { IsVisible: true } box) FocusRename(box);
    }

    static void FocusRename(TextBox box) =>
        Dispatcher.UIThread.Post(() =>
        {
            box.Focus(NavigationMethod.Tab);
            box.SelectAll();
        }, DispatcherPriority.Input);

    void RenameBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None) return;
        var command = (e.Key, (sender as Control)?.DataContext) switch
        {
            (Key.Enter, TreeNodeViewModel n) => n.CommitRenameCommand,
            (Key.Escape, TreeNodeViewModel n) => n.CancelRenameCommand,
            (Key.Enter, SidebarEnvironment env) => env.CommitRenameCommand,
            (Key.Escape, SidebarEnvironment env) => env.CancelRenameCommand,
            _ => null,
        };
        if (command is null) return;
        command.Execute(null);
        e.Handled = true;
    }

    void RenameBox_LostFocus(object? sender, RoutedEventArgs e)
    {
        switch ((sender as Control)?.DataContext)
        {
            case TreeNodeViewModel node: node.CommitRenameCommand.Execute(null); break;
            case SidebarEnvironment env: env.CommitRenameCommand.Execute(null); break;
        }
    }

    // ---- Keyboard (listed in Shortcuts.Sidebar.cs) ----

    void SearchBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Workspace is { SearchText.Length: > 0 } ws)
        {
            ws.SearchText = "";
            e.Handled = true;
        }
        else if (e.Key == Key.Down && _sidebar is { Rows.Count: > 0 } sidebar)
        {
            Select(SelectedNode ?? sidebar.Rows[0].Node);
            e.Handled = true;
        }
    }

    void Tree_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Workspace is not { } ws || _sidebar is not { } sidebar) return;
        var mods = e.KeyModifiers;
        bool Is(Shortcut shortcut) => ShortcutKeys.Matches(shortcut, e);
        if (SelectedNode is not { } node)
        {
            if (Is(AppShortcuts.SidebarPaste))
            {
                sidebar.Paste(null);
                e.Handled = true;
            }
            return;
        }
        if (node.IsEditing || e.Source is TextBox) return;
        switch (e.Key)
        {
            case var _ when Is(AppShortcuts.SidebarOpen): node.OpenCommand.Execute(null); break;
            case var _ when Is(AppShortcuts.SidebarOpenAndSend):
                if (!node.IsRequest) return;
                node.SendCommand.Execute(null);
                break;
            case var _ when Is(AppShortcuts.SidebarRename): node.BeginRenameCommand.Execute(null); break;
            case var _ when Is(AppShortcuts.SidebarDelete): node.DeleteCommand.Execute(null); break;
            case var _ when Is(AppShortcuts.SidebarDuplicate): node.DuplicateCommand.Execute(null); break;
            case var _ when Is(AppShortcuts.SidebarCopy): sidebar.Copy(node); break;
            case var _ when Is(AppShortcuts.SidebarPaste): sidebar.Paste(node); break;
            case Key.Up or Key.Down when mods == KeyModifiers.Alt:
                ws.MoveSibling(node.Item, e.Key == Key.Up ? -1 : 1);
                _ = sidebar.RevealAsync(node.Item);
                break;
            case Key.Right when mods == KeyModifiers.None && node.IsFolder:
                if (!node.IsExpanded) node.IsExpanded = true;
                else if (Next(sidebar, node) is { } child && child.Depth > node.Depth) Select(child);
                break;
            case Key.Left when mods == KeyModifiers.None:
                if (node.IsFolder && node.IsExpanded) node.IsExpanded = false;
                else if (node.Item.Parent is { } parent && ws.FindNode(parent) is { } up && sidebar.Rows.IndexOf(up) >= 0) Select(up);
                break;
            case Key.Multiply:
            case Key.D8 when mods == KeyModifiers.Shift:
                sidebar.SetExpanded(node, true);
                break;
            case Key.Escape when mods == KeyModifiers.None && ws.SearchText.Length > 0: ws.SearchText = ""; break;
            default: return;
        }
        e.Handled = true;
    }

    static TreeNodeViewModel? Next(SidebarViewModel sidebar, TreeNodeViewModel node) =>
        sidebar.Rows.IndexOf(node) is var i and >= 0 && i + 1 < sidebar.Rows.Count ? sidebar.Rows[i + 1].Node : null;

    void EnvironmentList_KeyDown(object? sender, KeyEventArgs e)
    {
        if (EnvironmentList.SelectedItem is SidebarEnvironmentFolder folder && e.Source is not TextBox)
        {
            if (ShortcutKeys.Matches(AppShortcuts.SidebarOpen, e) || e.Key == Key.Right && !folder.IsExpanded || e.Key == Key.Left && folder.IsExpanded)
                folder.ToggleCommand.Execute(null);
            else if (ShortcutKeys.Matches(AppShortcuts.SidebarRename, e)) folder.RenameCommand.Execute(null);
            else return;
            e.Handled = true;
            return;
        }
        if (EnvironmentList.SelectedItem is not SidebarEnvironment { IsEditing: false } env || e.Source is TextBox) return;
        if (ShortcutKeys.Matches(AppShortcuts.SidebarOpen, e)) env.EditCommand.Execute(null);
        else if (ShortcutKeys.Matches(AppShortcuts.SidebarRename, e)) env.BeginRenameCommand.Execute(null);
        else if (ShortcutKeys.Matches(AppShortcuts.SidebarDelete, e)) env.DeleteCommand.Execute(null);
        else if (ShortcutKeys.Matches(AppShortcuts.SidebarDuplicate, e)) env.DuplicateCommand.Execute(null);
        else return;
        e.Handled = true;
    }

    // ---- Section resizing ----

    void SectionGrip_DragDelta(object? sender, VectorEventArgs e)
    {
        if ((sender as Control)?.Tag is SidebarSection section)
            section.Height = Math.Clamp(section.Height - e.Vector.Y, SidebarSection.MinHeight, SidebarSection.MaxHeight);
    }

    void SectionGrip_DragCompleted(object? sender, VectorEventArgs e) => ((sender as Control)?.Tag as SidebarSection)?.Save();

    // ---- Drag / drop ----

    void Tree_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        EndPress();
        if (!e.GetCurrentPoint(Tree).Properties.IsLeftButtonPressed) return;
        _press = e;
        _pressAt = e.GetPosition(Tree);
        _dragNode = NodeFrom(ContainerFrom(e.Source));
        if (e.ClickCount == 2 && _dragNode is { IsFolder: true, IsEditing: false } folder) folder.OpenCommand.Execute(null);
    }

    void EndPress()
    {
        _press = null;
        _dragNode = null;
    }

    async void Tree_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || _dragNode is not { IsEditing: false } node) return;
        if (!e.GetCurrentPoint(Tree).Properties.IsLeftButtonPressed)
        {
            EndPress();
            return;
        }
        var delta = e.GetPosition(Tree) - _pressAt;
        var slop = Application.Current?.PlatformSettings?.GetTapSize(e.Pointer.Type) ?? new Size(4, 4);
        if (Math.Abs(delta.X) <= slop.Width && Math.Abs(delta.Y) <= slop.Height) return;
        EndPress();
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(NodeFormat, node));
        try
        {
            await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move);
        }
        finally
        {
            ShowDrop(null, into: false);
        }
    }

    /// <summary>
    /// Where a drop on the row under the pointer would land: null if nowhere, else "into" the folder or "before" the row.
    /// Below the last row of a single collection: into that collection's top level (no row to mark).
    /// </summary>
    (TreeNodeViewModel Source, ListBoxItem? Item, TreeNodeViewModel Target, bool Before)? DropAt(DragEventArgs e)
    {
        if (ContainerFrom(e.Source) is null && IntoActive(e) is { } empty) return (empty.Source, null, empty.Target, false);
        if (e.DataTransfer.TryGetValue(NodeFormat) is not { } source
            || ContainerFrom(e.Source) is not { } item
            || NodeFrom(item) is not { } target
            || target == source)
            return null;
        // Top edge of a row = "place before"; anywhere else on a folder = "move into" (WorkspaceViewModel.Drop).
        var before = e.GetPosition(item).Y < BeforeEdge || !target.IsFolder;
        // Collections only reorder among themselves; nothing else goes before a collection.
        if (source.IsCollection != target.IsCollection && (source.IsCollection || before)) return null;
        return (source, item, target, before);
    }

    void Tree_DragOver(object? sender, DragEventArgs e)
    {
        var drop = DropAt(e);
        e.DragEffects = drop is null ? DragDropEffects.None : DragDropEffects.Move;
        ShowDrop(drop?.Item, into: drop is { Before: false });
        e.Handled = true;
    }

    void Tree_Drop(object? sender, DragEventArgs e)
    {
        var drop = DropAt(e);
        ShowDrop(null, into: false);
        if (drop is not { } d) return;
        Workspace?.Drop(d.Source.Item, d.Target.Item, d.Before);
        e.Handled = true;
    }

    /// <summary>Drop indicator: an accent line on top of the row ("before") or an accent outline on the folder ("into").</summary>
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

    static ListBoxItem? ContainerFrom(object? source) => (source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
}
