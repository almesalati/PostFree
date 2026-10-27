using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Response pane of a request tab. Ties the tab's response to its request history (<see cref="ResponseViewModel.Attach"/>),
/// owns the response-scoped shortcuts (Shortcuts.Response.cs) and the menus that need the editor caret or tree selection.
/// </summary>
public partial class ResponseView : UserControl
{
    RequestTabViewModel? _tab;

    public ResponseView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Watch(IsLoaded ? DataContext as RequestTabViewModel : null);
        Loaded += (_, _) => Watch(DataContext as RequestTabViewModel);
        Unloaded += (_, _) => Watch(null); // the tab outlives evicted views: don't keep them alive through its event

        // Scoped to this view: they fire only while focus is inside the response (the sidebar has its own Ctrl+Shift+F).
        Bind(Key.F, ModifierKeys.Control, Find);
        Bind(Key.F, ModifierKeys.Control | ModifierKeys.Shift, OpenFilter);
        Bind(Key.D1, ModifierKeys.Control | ModifierKeys.Alt, () => ShowBody(ResponseViewModel.PrettyView));
        Bind(Key.D2, ModifierKeys.Control | ModifierKeys.Alt, () => ShowBody(ResponseViewModel.RawView));
        Bind(Key.D3, ModifierKeys.Control | ModifierKeys.Alt, () => ShowBody(ResponseViewModel.TreeView));
        Bind(Key.D4, ModifierKeys.Control | ModifierKeys.Alt, () => ShowBody(ResponseViewModel.PreviewView));
        Bind(Key.H, ModifierKeys.Control | ModifierKeys.Shift, ShowHistory);
        Bind(Key.Y, ModifierKeys.Control | ModifierKeys.Shift, () => Vm?.CopyBodyCommand.Execute(null));
    }

    ResponseViewModel? Vm => _tab?.Response ?? (DataContext as RequestTabViewModel)?.Response;

    void Bind(Key key, ModifierKeys modifiers, Action action) => InputBindings.Add(new KeyBinding(new RelayCommand(action), key, modifiers));

    void Watch(RequestTabViewModel? tab)
    {
        if (_tab == tab) return;
        if (_tab is not null) _tab.PropertyChanged -= OnTabChanged;
        _tab = tab;
        if (_tab is null) return;
        _tab.PropertyChanged += OnTabChanged;
        AttachResponse();
    }

    void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RequestTabViewModel.Response)) AttachResponse();
    }

    void AttachResponse()
    {
        if (_tab is { Response: { } response }) response.Attach(_tab.Owner.Workspace.Root, _tab.ItemModel.Id);
    }

    // ---- Shortcuts ----

    void ShowBody(int view)
    {
        if (Vm is not { } vm) return;
        (vm.Section, vm.BodyView) = (ResponseViewModel.BodySection, view);
    }

    /// <summary>Ctrl+F: the find panel of the body editor in view (Pretty, its filter result, or Raw).</summary>
    void Find()
    {
        if (Vm is not { } vm) return;
        if (vm.Section != ResponseViewModel.BodySection || vm.BodyView is not (ResponseViewModel.PrettyView or ResponseViewModel.RawView))
            ShowBody(ResponseViewModel.PrettyView);
        Dispatcher.InvokeAsync(() =>
        {
            if (Named<CodeEditor>(vm.BodyView == ResponseViewModel.RawView ? "RawEditor" : vm.IsFiltered ? "FilterEditor" : "PrettyEditor") is not { } editor) return;
            editor.TextArea.Focus();
            ApplicationCommands.Find.Execute(null, editor.TextArea);
        }, DispatcherPriority.ContextIdle); // after a first-shown section is created (LazyContent) and laid out
    }

    void OpenFilter()
    {
        if (Vm is not { } vm || !vm.Shown.IsJson) return;
        (vm.Section, vm.BodyView, vm.IsFilterOpen) = (ResponseViewModel.BodySection, ResponseViewModel.PrettyView, true);
        Dispatcher.InvokeAsync(() => { if (Named<Wpf.Ui.Controls.TextBox>("FilterBox") is { } box) { box.Focus(); box.SelectAll(); } }, DispatcherPriority.ContextIdle);
    }

    /// <summary>An element of the response pane by name: the sections are created on first use (LazyContent), so null until then.</summary>
    T? Named<T>(string name) where T : FrameworkElement => LazyContent.Find<T>(this, name);

    void ShowHistory()
    {
        if (_tab is not null) _ = ResponseViewModel.ShowHistoryAsync(_tab);
    }

    void ShowHistory_Click(object sender, RoutedEventArgs e) => ShowHistory();

    // ---- Header bar ----

    void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_tab is not null) _tab.Response = null;
    }

    void More_Click(object sender, RoutedEventArgs e) => Open(((FrameworkElement)sender).ContextMenu, (UIElement)sender);

    static void Open(ContextMenu menu, UIElement target)
    {
        menu.PlacementTarget = target;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>"Latest ▾": the latest response and the recorded ones, newest first.</summary>
    async void HistoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || sender is not FrameworkElement { ContextMenu: { } historyMenu } historyButton) return;
        await vm.LoadHistoryAsync();
        historyMenu.Items.Clear();
        historyMenu.Items.Add(Item("Latest", vm.BackToLatestCommand, null, !vm.IsViewingHistory));
        foreach (var entry in vm.History.Where(h => !h.IsLatest))
            historyMenu.Items.Add(Item(entry.Summary, vm.ViewEntryCommand, entry, vm.Shown.HistoryAt == entry.Entry.At.LocalDateTime));
        if (vm.History.Count == 0) historyMenu.Items.Add(new MenuItem { Header = "No recorded responses yet", IsEnabled = false });
        historyMenu.Items.Add(new Separator());
        historyMenu.Items.Add(Item("Response history…", vm.ShowHistoryCommand, null, false));
        Open(historyMenu, historyButton);

        static MenuItem Item(string header, ICommand command, object? parameter, bool isChecked) =>
            new() { Header = header, Command = command, CommandParameter = parameter, IsChecked = isChecked };
    }

    /// <summary>JSONPath of the selected tree node, or of the value under the caret in Pretty.</summary>
    void CopyJsonPath_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (vm.BodyView == ResponseViewModel.TreeView && Named<ListBox>("JsonTree")?.SelectedItem is JsonTreeNode node)
            ResponseViewModel.Copy(node.Path);
        else if (vm.Shown.Language == "Json" && Named<CodeEditor>("PrettyEditor") is { Document: { } doc } pretty)
            ResponseViewModel.Copy(ResponseViewModel.JsonPathAt(doc.GetText(0, pretty.CaretOffset), pretty.CaretOffset));
    }

    // ---- Filter bar ----

    void FilterBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Vm?.RememberQuery();
        else if (e.Key == Key.Escape && Vm is { } vm) { vm.IsFilterOpen = false; Named<CodeEditor>("PrettyEditor")?.TextArea.Focus(); }
    }

    void FilterBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => Vm?.RememberQuery();
    void CopyResult_Click(object sender, RoutedEventArgs e) => Vm?.RememberQuery();
    void RecentButton_Click(object sender, RoutedEventArgs e) => Open(((FrameworkElement)sender).ContextMenu, (UIElement)sender);

    // ---- Tree ----

    /// <summary>Right / Left expand and collapse (Left on a collapsed row goes to its parent), Enter toggles.</summary>
    void JsonTree_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not ListBox { SelectedItem: JsonTreeNode node } tree) return;
        switch (e.Key)
        {
            case Key.Right when node.HasChildren && !node.IsExpanded: node.IsExpanded = true; break;
            case Key.Left when node.IsExpanded: node.IsExpanded = false; break;
            case Key.Left when node.Parent is { } parent:
                tree.SelectedItem = parent;
                tree.ScrollIntoView(parent);
                (tree.ItemContainerGenerator.ContainerFromItem(parent) as ListBoxItem)?.Focus();
                break;
            case Key.Enter when node.HasChildren: node.IsExpanded = !node.IsExpanded; break;
            default: return;
        }
        e.Handled = true;
    }

    void JsonTree_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: JsonTreeNode { HasChildren: true } node }) node.IsExpanded = !node.IsExpanded;
    }

    void TreeMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: JsonTreeNode node, Tag: string action }) return;
        switch (action)
        {
            case "value": ResponseViewModel.Copy(node.ValueText); break;
            case "key": ResponseViewModel.Copy(node.Key); break;
            case "path": ResponseViewModel.Copy(node.Path); break;
            case "filter": Vm?.FilterBy(node.Path); break;
            case "expand": node.ExpandAll(); break;
            case "collapse": node.CollapseAll(); break;
        }
    }
}
