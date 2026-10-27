using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Response pane of a request tab. Ties the tab's response to its request history (<see cref="ResponseViewModel.Attach"/>),
/// owns the response-scoped shortcuts (Shortcuts.Response.cs) and the menus that need the editor caret or tree selection.
/// </summary>
public partial class ResponseView : UserControl
{
    /// <summary>JSON tree value brushes, built from the editor's Syntax* palette colors so they follow the theme.</summary>
    internal const string JsonStringBrush = "JsonStringBrush", JsonNumberBrush = "JsonNumberBrush",
        JsonKeywordBrush = "JsonKeywordBrush", JsonKeyBrush = "JsonKeyBrush";

    RequestTabViewModel? _tab;

    public ResponseView()
    {
        foreach (var (brush, color) in new[] { (JsonStringBrush, "SyntaxString"), (JsonNumberBrush, "SyntaxNumber"),
                     (JsonKeywordBrush, "SyntaxKeyword"), (JsonKeyBrush, "SyntaxProperty") })
        {
            var b = new SolidColorBrush();
            b.Bind(SolidColorBrush.ColorProperty, this.GetResourceObservable(color));
            Resources[brush] = b;
        }
        InitializeComponent();
        DataContextChanged += (_, _) => Watch(IsLoaded ? DataContext as RequestTabViewModel : null);
        Loaded += (_, _) => Watch(DataContext as RequestTabViewModel);
        Unloaded += (_, _) => Watch(null); // the tab outlives evicted views: don't keep them alive through its event

        // Scoped to this view: they fire only while focus is inside the response (the sidebar has its own Ctrl+Shift+F).
        Shortcut("Ctrl+F", Find);
        Shortcut("Ctrl+Shift+F", OpenFilter);
        Shortcut("Ctrl+Alt+D1", () => ShowBody(ResponseViewModel.PrettyView));
        Shortcut("Ctrl+Alt+D2", () => ShowBody(ResponseViewModel.RawView));
        Shortcut("Ctrl+Alt+D3", () => ShowBody(ResponseViewModel.TreeView));
        Shortcut("Ctrl+Alt+D4", () => ShowBody(ResponseViewModel.PreviewView));
        Shortcut("Ctrl+Shift+H", ShowHistory);
        Shortcut("Ctrl+Shift+Y", () => Vm?.CopyBodyCommand.Execute(null));
        ShortcutText.Adapt(this);
    }

    void Shortcut(string gesture, Action action) => KeyBindings.Add(new KeyBinding { Gesture = KeyGesture.Parse(gesture), Command = new RelayCommand(action) });

    ResponseViewModel? Vm => _tab?.Response ?? (DataContext as RequestTabViewModel)?.Response;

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
        // After a first-shown section is created (LazyContent, Background priority) and laid out.
        Dispatcher.UIThread.Post(() =>
        {
            if (Named<CodeEditor>(vm.BodyView == ResponseViewModel.RawView ? "RawEditor" : vm.IsFiltered ? "FilterEditor" : "PrettyEditor") is not { } editor) return;
            editor.TextArea.Focus();
            AvaloniaEdit.ApplicationCommands.Find.Execute(null, editor.TextArea);
        }, DispatcherPriority.ContextIdle);
    }

    void OpenFilter()
    {
        if (Vm is not { } vm || !vm.Shown.IsJson) return;
        (vm.Section, vm.BodyView, vm.IsFilterOpen) = (ResponseViewModel.BodySection, ResponseViewModel.PrettyView, true);
        Dispatcher.UIThread.Post(() =>
        {
            if (Named<TextBox>("FilterBox") is not { } box) return;
            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.ContextIdle);
    }

    /// <summary>An element of the response pane by name: the sections are created on first use (LazyContent), so null until then.</summary>
    T? Named<T>(string name) where T : Control => LazyContent.Find<T>(this, name);

    void ShowHistory()
    {
        if (_tab is not null) _ = ResponseViewModel.ShowHistoryAsync(_tab);
    }

    void ShowHistory_Click(object? sender, RoutedEventArgs e) => ShowHistory();

    // ---- Header bar ----

    void Clear_Click(object? sender, RoutedEventArgs e)
    {
        if (_tab is not null) _tab.Response = null;
    }

    /// <summary>"Latest ▾": the latest response and the recorded ones, newest first.</summary>
    async void HistoryButton_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control { ContextMenu: { } menu } button) return;
        await vm.LoadHistoryAsync();
        menu.Items.Clear();
        menu.Items.Add(Item("Latest", vm.BackToLatestCommand, null, !vm.IsViewingHistory));
        foreach (var entry in vm.History.Where(h => !h.IsLatest))
            menu.Items.Add(Item(entry.Summary, vm.ViewEntryCommand, entry, vm.Shown.HistoryAt == entry.Entry.At.LocalDateTime));
        if (vm.History.Count == 0) menu.Items.Add(new MenuItem { Header = "No recorded responses yet", IsEnabled = false });
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "Response history…", Command = vm.ShowHistoryCommand, InputGesture = KeyGesture.Parse("Ctrl+Shift+H") });
        DropDown.Open(button);

        static MenuItem Item(string header, ICommand command, object? parameter, bool isChecked) =>
            new() { Header = header, Command = command, CommandParameter = parameter, ToggleType = MenuItemToggleType.Radio, IsChecked = isChecked };
    }

    /// <summary>JSONPath of the selected tree node, or of the value under the caret in Pretty.</summary>
    void CopyJsonPath_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (vm.BodyView == ResponseViewModel.TreeView && Named<ListBox>("JsonTree")?.SelectedItem is JsonTreeNode node)
            ResponseViewModel.Copy(node.Path);
        else if (vm.Shown.Language == "Json" && Named<CodeEditor>("PrettyEditor") is { Document: { } doc } pretty)
            ResponseViewModel.Copy(ResponseViewModel.JsonPathAt(doc.GetText(0, pretty.CaretOffset), pretty.CaretOffset));
    }

    // ---- Filter bar ----

    void FilterBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Vm?.RememberQuery();
        else if (e.Key == Key.Escape && Vm is { } vm)
        {
            vm.IsFilterOpen = false;
            Named<CodeEditor>("PrettyEditor")?.TextArea.Focus();
            e.Handled = true;
        }
    }

    void FilterBox_LostFocus(object? sender, RoutedEventArgs e) => Vm?.RememberQuery();
    void CopyResult_Click(object? sender, RoutedEventArgs e) => Vm?.RememberQuery();

    /// <summary>Recent queries, newest first, in the editor's monospace font.</summary>
    void RecentButton_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control { ContextMenu: { } menu } button) return;
        menu.Items.Clear();
        var mono = this.TryFindResource("MonoFont", out var font) ? font as FontFamily : null;
        foreach (var query in vm.RecentQueries)
        {
            var item = new MenuItem { Header = query, Command = vm.UseRecentQueryCommand, CommandParameter = query };
            if (mono is not null) item.FontFamily = mono;
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "No recent queries yet (Enter keeps one)", IsEnabled = false });
        DropDown.Open(button);
    }

    // ---- Headers ----

    void CopyHeaderRows_Click(object? sender, RoutedEventArgs e)
    {
        if (Named<DataGrid>("HeadersGrid") is not { SelectedItems: { } rows }) return;
        ResponseViewModel.Copy(string.Join("\n", rows.OfType<KeyValuePair<string, string>>().Select(h => $"{h.Key}: {h.Value}")));
    }

    // ---- Tree ----

    /// <summary>Right / Left expand and collapse (Left on a collapsed row goes to its parent), Enter toggles.</summary>
    void JsonTree_KeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not ListBox { SelectedItem: JsonTreeNode node } tree) return;
        switch (e.Key)
        {
            case Key.Right when node.HasChildren && !node.IsExpanded: node.IsExpanded = true; break;
            case Key.Left when node.IsExpanded: node.IsExpanded = false; break;
            case Key.Left when node.Parent is { } parent:
                tree.SelectedItem = parent;
                tree.ScrollIntoView(parent);
                tree.ContainerFromItem(parent)?.Focus();
                break;
            case Key.Enter when node.HasChildren: node.IsExpanded = !node.IsExpanded; break;
            default: return;
        }
        e.Handled = true;
    }

    void JsonTree_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: JsonTreeNode { HasChildren: true } node }) node.IsExpanded = !node.IsExpanded;
    }

    void TreeMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string action } || Named<ListBox>("JsonTree")?.SelectedItem is not JsonTreeNode node) return;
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
