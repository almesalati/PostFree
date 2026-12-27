using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Response pane of a request tab. Ties the tab's response to its request history (<see cref="ResponseViewModel.Attach"/>),
/// owns the response-scoped shortcuts (Shortcuts.Response.cs) and the menus that need the editor caret or tree selection.
/// </summary>
public partial class ResponseView : UserControl
{
    /// <summary>JSON tree value brush keys (Themes/Colors.axaml: the editor's syntax colours per theme).</summary>
    internal const string JsonStringBrush = "JsonStringBrush", JsonNumberBrush = "JsonNumberBrush",
        JsonKeywordBrush = "JsonKeywordBrush", JsonKeyBrush = "JsonKeyBrush";

    RequestTabViewModel? _tab;

    public ResponseView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Watch(IsLoaded ? DataContext as RequestTabViewModel : null);
        Loaded += (_, _) => Watch(DataContext as RequestTabViewModel);
        Unloaded += (_, _) => Watch(null); // the tab outlives evicted views: don't keep them alive through its event

        // Scoped to this view: they fire only while focus is inside the response (the sidebar has its own Ctrl+Shift+F).
        Shortcut(AppShortcuts.ResponseFind, Find);
        Shortcut(AppShortcuts.ResponseFilter, OpenFilter);
        Shortcut(AppShortcuts.ResponsePretty, () => ShowBody(ResponseViewModel.PrettyView));
        Shortcut(AppShortcuts.ResponseRaw, () => ShowBody(ResponseViewModel.RawView));
        Shortcut(AppShortcuts.ResponseTree, () => ShowBody(ResponseViewModel.TreeView));
        Shortcut(AppShortcuts.ResponsePreview, () => ShowBody(ResponseViewModel.PreviewView));
        Shortcut(AppShortcuts.ResponseVisualize, () => ShowBody(ResponseViewModel.VisualizeView));
        Shortcut(AppShortcuts.ResponseHistory, ShowHistory);
        Shortcut(AppShortcuts.ResponseCopyBody, () => Vm?.CopyBodyCommand.Execute(null));
        ShortcutText.Adapt(this);
    }

    void Shortcut(Shortcut shortcut, Action action)
    {
        var binding = new KeyBinding { Command = new RelayCommand(action) };
        ShortcutKeys.Bind(binding, shortcut);
        KeyBindings.Add(binding);
    }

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
        if (Vm is not { } vm || view == ResponseViewModel.PreviewView && !vm.Shown.CanPreview
            || view == ResponseViewModel.VisualizeView && !vm.Shown.HasVisualizer) return; // the tab is hidden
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

    void ExplainWithAssistant_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is MainViewModel main) main.ExplainWithAssistantCommand.Execute(null);
    }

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
        menu.Items.Add(new MenuItem { Header = "Response history…", Command = vm.ShowHistoryCommand, InputGesture = ShortcutKeys.Gesture(AppShortcuts.ResponseHistory) });
        DropDown.Open(button);

        static MenuItem Item(string header, ICommand command, object? parameter, bool isChecked) =>
            new() { Header = header, Command = command, CommandParameter = parameter, ToggleType = MenuItemToggleType.Radio, IsChecked = isChecked };
    }

    /// <summary>JSONPath of the selected tree node, or of the value under the caret in Pretty.</summary>
    void CopyJsonPath_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (vm.BodyView == ResponseViewModel.TreeView && Named<JsonTreeList>("JsonTree")?.SelectedNode is { } node)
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
        ResponseViewModel.Copy(string.Join("\n", rows.OfType<KeyValuePair<string, string>>().Select(h => (sender as MenuItem)?.Tag switch
        {
            "value" => h.Value,
            "name" => h.Key,
            _ => $"{h.Key}: {h.Value}",
        })));
    }

    /// <summary>What the toolbar does with the whole body, on the body's own menu too.</summary>
    void BodyEditor_Loaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not CodeEditor editor) return;
        editor.OwnMenu = menu =>
        {
            if (editor.DataContext is not RequestTabViewModel { Response: { } response } tab) return;
            void Add(string header, ICommand command, FluentIcons.Common.Symbol icon) => menu.Items.Add(new MenuItem { Header = header, Command = command, Icon = CodeEditor.MenuIcon(icon) });
            Add("Copy whole body", response.CopyBodyCommand, FluentIcons.Common.Symbol.CopySelect);
            Add("Save body to a file…", response.SaveBodyCommand, FluentIcons.Common.Symbol.Save);
            Add("Open in external editor", response.OpenExternalCommand, FluentIcons.Common.Symbol.Open);
            Add("Save as example", tab.SaveResponseAsExampleCommand, FluentIcons.Common.Symbol.BookmarkAdd);
        };
    }
}
