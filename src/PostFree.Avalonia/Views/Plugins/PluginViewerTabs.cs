using Avalonia;
using Avalonia.Controls;
using FluentIcons.Common;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary><c>views:PluginViewerTabs.Response="{Binding Response.Shown}"</c> on the body's TabControl keeps one extra tab per plugin viewer of the shown response, after the built-in views,
/// whose indexes it leaves alone. A tab's content attaches only when it is picked, and that is what activates the plugin. With no viewer this is one empty check per shown response.</summary>
public static class PluginViewerTabs
{
    public static readonly AttachedProperty<ResponseViewModel?> ResponseProperty = AvaloniaProperty.RegisterAttached<TabControl, ResponseViewModel?>("Response", typeof(PluginViewerTabs));

    public static ResponseViewModel? GetResponse(TabControl tabs) => tabs.GetValue(ResponseProperty);
    public static void SetResponse(TabControl tabs, ResponseViewModel? value) => tabs.SetValue(ResponseProperty, value);

    static PluginViewerTabs() => ResponseProperty.Changed.AddClassHandler<TabControl>((tabs, _) =>
    {
        if (GetResponse(tabs) is not { PluginViewers.Count: > 0 } && tabs.ItemCount <= ResponseViewModel.FirstPluginView) return;
        if (tabs.IsInitialized) Sync(tabs);
        else tabs.Initialized += OnInitialized; // the binding comes before the XAML's own tabs
    });

    static void OnInitialized(object? sender, EventArgs e)
    {
        var tabs = (TabControl)sender!;
        tabs.Initialized -= OnInitialized;
        Sync(tabs);
    }

    static void Sync(TabControl tabs)
    {
        const int first = ResponseViewModel.FirstPluginView;
        IReadOnlyList<PluginViewerChoice> viewers = GetResponse(tabs)?.PluginViewers ?? [];
        // A tab about to go must not be the selected one: removing that clears the selection, which the two-way binding would write back. This can run before the selection's own binding has moved on, so go where it is going.
        if (tabs.SelectedIndex >= first + viewers.Count)
            tabs.SelectedIndex = tabs.DataContext is RequestTabViewModel { Response.BodyView: var wanted } && wanted < first + viewers.Count ? wanted : ResponseViewModel.PrettyView;
        while (tabs.ItemCount > first + viewers.Count) tabs.Items.RemoveAt(tabs.ItemCount - 1);
        for (var i = 0; i < viewers.Count; i++)
        {
            var viewer = viewers[i];
            if (first + i >= tabs.ItemCount) tabs.Items.Add(new TabItem());
            var tab = (TabItem)tabs.Items[first + i]!;
            tab.Header = viewer.Title;
            tab.Content = new PluginViewHost(viewer);
            TabIcon.SetSymbol(tab, ShellMenu.Icon(viewer.Icon) ?? Symbol.PuzzlePiece);
            ToolTip.SetTip(tab, $"A view from the plugin {viewer.PluginName}");
        }
        // The tab was rebuilt on a viewer the XAML's tabs alone could not select.
        if (tabs.DataContext is RequestTabViewModel { Response.BodyView: >= first } shown && tabs.SelectedIndex != shown.Response.BodyView) tabs.SelectedIndex = shown.Response.BodyView;
    }
}
