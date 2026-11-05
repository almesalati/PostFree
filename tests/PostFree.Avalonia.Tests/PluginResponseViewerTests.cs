using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Plugins' response viewers in the real response pane.</summary>
[Collection(nameof(SmokeTests))]
public sealed class PluginResponseViewerTests : IDisposable
{
    readonly PluginShellKit _kit = new();

    public void Dispose() => _kit.Dispose();

    static ResponseData Data(string? contentType, int bytes = 16) =>
        new(200, "OK", [new("Set-Cookie", "a=b")], Enumerable.Repeat((byte)1, bytes).ToArray(), TimeSpan.FromMilliseconds(1), contentType);

    static ResponseViewModel Response(ResponseData data, ResponseData? original = null, Thread? owner = null) =>
        new(new RunResult(new RequestItem { Name = "R" }, data, [], [], null) { OriginalResponse = original }, owner);

    static TabControl BodyTabs(Visual root) => root.GetVisualDescendants().OfType<TabControl>().First(t => t.Items.OfType<TabItem>().Any(i => Equals(i.Header, "Raw")));

    static bool HasBodyTabs(Visual root) => root.GetVisualDescendants().OfType<TabControl>().Any(t => t.Items.OfType<TabItem>().Any(i => Equals(i.Header, "Raw")));

    static string[] Viewers(TabControl tabs) => [.. tabs.Items.OfType<TabItem>().Skip(ResponseViewModel.FirstPluginView).Select(i => (string)i.Header!)];

    async Task<(MainViewModel Main, Window Window, RequestTabViewModel Tab, TabControl Tabs)> Show(ResponseData data, string plugin = "ExtensionPointsPlugin", string? id = null)
    {
        await _kit.InstallAndStartAsync(id ?? PluginShellKit.NewId(), plugin, PluginShellKit.ExtensionPoints);
        var (main, window) = await PluginShellKit.OpenWindowAsync(_kit.NewWorkspace());
        var (_, tab) = PluginShellKit.OpenRequest(main);
        var ui = Thread.CurrentThread;
        tab.Response = await Task.Run(() => Response(data, owner: ui)); // on the pool, as a send builds it
        await PluginShellKit.Until(() => HasBodyTabs(window), "the response pane");
        await PluginShellKit.Settle(3);
        return (main, window, tab, BodyTabs(window));
    }

    [Fact]
    public Task A_matching_response_offers_the_viewer_and_activates_nothing() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var (_, window, _, tabs) = await Show(Data("application/x-foo; charset=utf-8"), id: id);

        Assert.Equal(["Byte summary", "Broken view"], Viewers(tabs));
        await PluginShellKit.Settle(5);
        Assert.False(PluginShellKit.Loaded(id));
        Assert.DoesNotContain(_kit.Notices, n => n.Message == "activated");
        window.Close();
    });

    [Fact]
    public Task An_ordinary_response_gets_no_tab_and_no_plugin() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var (_, window, tab, tabs) = await Show(Data("application/json"), id: id);

        Assert.Empty(Viewers(tabs));
        Assert.Empty(tab.Response!.PluginViewers);
        Assert.False(PluginShellKit.Loaded(id));
        window.Close();
    });

    [Fact]
    public Task With_no_plugins_there_is_no_viewer_and_the_views_are_as_they_were() => Sta.Run(async () =>
    {
        await _kit.StartAsync();
        var (main, window) = await PluginShellKit.OpenWindowAsync(_kit.NewWorkspace());
        var (_, tab) = PluginShellKit.OpenRequest(main);
        tab.Response = Response(Data("application/x-foo"));
        await PluginShellKit.Until(() => HasBodyTabs(window), "the response pane");

        Assert.Equal(ResponseViewModel.FirstPluginView, BodyTabs(window).ItemCount);
        Assert.Empty(tab.Response.PluginViewers);
        window.Close();
    });

    [Fact]
    public async Task Asking_for_viewers_with_none_declared_allocates_nothing()
    {
        var service = await _kit.StartAsync();
        var data = Data("application/x-foo");
        service.ViewersFor(data); // the list from the manifests, once

        var count = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100_000; i++) count += service.ViewersFor(data).Count;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, count);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public Task Picking_it_activates_once_and_builds_the_view_once_with_the_body_read_off_the_ui_thread() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var (_, window, tab, _) = await Show(Data("application/x-foo", 1000), id: id);

        tab.Response!.BodyView = ResponseViewModel.FirstPluginView;
        await PluginShellKit.Until(() => PluginShellKit.Texts(window).Contains("200: 1,000 bytes, sum 1000"), "the viewer's text");
        Assert.Single(_kit.Notices, n => n.Message == "activated");

        tab.Response.BodyView = ResponseViewModel.RawView;
        await PluginShellKit.Settle(3);
        tab.Response.BodyView = ResponseViewModel.FirstPluginView;
        await PluginShellKit.Until(() => PluginShellKit.Texts(window).Contains("200: 1,000 bytes, sum 1000"), "the same view again");
        Assert.Single(_kit.Notices, n => n.Message == "viewer built");
        tab.Response.BodyView = ResponseViewModel.PrettyView; // the last picked view is static
        window.Close();
    });

    [Fact]
    public Task A_viewer_is_not_the_next_responses_view() => Sta.Run(async () =>
    {
        var (_, window, tab, tabs) = await Show(Data("application/x-foo"));
        tab.Response!.BodyView = ResponseViewModel.RawView;
        tab.Response.BodyView = ResponseViewModel.FirstPluginView;
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n.Message == "viewer built"), "the viewer");

        tab.Response = Response(Data("application/json"));
        await PluginShellKit.Settle(3);

        Assert.Empty(Viewers(tabs));
        Assert.Equal(ResponseViewModel.RawView, tab.Response.BodyView); // the last built-in view picked
        Assert.Equal(ResponseViewModel.RawView, tabs.SelectedIndex);
        tab.Response.BodyView = ResponseViewModel.PrettyView; // the last picked view is static, and the next test starts from it
        window.Close();
    });

    [Fact]
    public Task A_throwing_viewer_shows_an_error_in_place_and_the_shell_carries_on() => Sta.Run(async () =>
    {
        var (_, window, tab, _) = await Show(Data("application/x-foo"));

        tab.Response!.BodyView = ResponseViewModel.FirstPluginView + 1;
        await PluginShellKit.Until(() => window.GetVisualDescendants().OfType<SelectableTextBlock>().Any(t => t.Text?.Contains("viewer exploded", StringComparison.Ordinal) == true), "the error in place of the view");

        tab.Response.BodyView = ResponseViewModel.PrettyView;
        await PluginShellKit.Settle(3);
        Assert.True(window.IsVisible);
        window.Close();
    });

    [Fact]
    public Task A_viewer_whose_plugin_cannot_activate_says_so_in_place() => Sta.Run(async () =>
    {
        var (_, window, tab, _) = await Show(Data("application/x-foo"), "ThrowingPlugin");

        tab.Response!.BodyView = ResponseViewModel.FirstPluginView;
        await PluginShellKit.Until(() => window.GetVisualDescendants().OfType<SelectableTextBlock>().Any(t => t.Text?.Contains("activation exploded", StringComparison.Ordinal) == true), "the fault in place of the view");
        Assert.True(window.IsVisible);
        window.Close();
    });

    [Fact]
    public Task A_large_body_is_not_copied_and_asks_before_a_viewer_runs_on_the_ui_thread() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var data = Data("image/png", 64 * 1024 * 1024);
        var (_, window, tab, tabs) = await Show(data, id: id);

        var clock = Stopwatch.StartNew();
        var dto = PluginService.ToPluginResponse(data);
        clock.Stop();
        Assert.True(MemoryMarshal.TryGetArray(dto.Body, out var segment) && ReferenceEquals(segment.Array, data.Body), "the body must not be copied");
        Assert.InRange(clock.ElapsedMilliseconds, 0, 50);

        tab.Response!.BodyView = ResponseViewModel.FirstPluginView;
        await PluginShellKit.Until(() => PluginShellKit.Texts(window).Contains("Large response (64.0 MB)"), "the question");
        Assert.False(PluginShellKit.Loaded(id));

        var open = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Open anyway"));
        open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await PluginShellKit.Until(() => PluginShellKit.Texts(window).Contains("200: 67,108,864 bytes, sum 67108864"), "the viewer's text");
        Assert.Single(_kit.Notices, n => n.Message == "viewer built");
        window.Close();
    });

    [Fact]
    public Task A_small_body_does_not_ask() => Sta.Run(async () =>
    {
        var (_, window, tab, _) = await Show(Data("image/png", ResponseViewModel.LargeBody));
        tab.Response!.BodyView = ResponseViewModel.FirstPluginView;
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n.Message == "viewer built"), "the viewer");
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Open anyway"));
        window.Close();
    });

    [Fact]
    public Task Showing_the_original_leaves_a_viewer_it_does_not_have_and_changes_the_selection_to_a_real_view() => Sta.Run(async () =>
    {
        var (_, window, tab, tabs) = await Show(Data("application/x-foo"));
        tab.Response = Response(Data("application/x-foo"), original: Data("application/json"));
        await PluginShellKit.Settle(3);
        tab.Response.BodyView = ResponseViewModel.FirstPluginView;
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n.Message == "viewer built"), "the viewer");

        tab.Response.ShowOriginal = true;
        await PluginShellKit.Settle(3);
        Assert.Empty(Viewers(tabs));
        Assert.InRange(tab.Response.BodyView, ResponseViewModel.PrettyView, ResponseViewModel.VisualizeView - 1);
        Assert.Equal(tab.Response.BodyView, tabs.SelectedIndex);

        tab.Response.ShowOriginal = false;
        await PluginShellKit.Settle(3);
        Assert.Equal(["Byte summary", "Broken view"], Viewers(tabs));
        window.Close();
    });

    [Fact]
    public Task A_rebuilt_pane_stays_on_the_viewer_and_keeps_its_view() => Sta.Run(async () =>
    {
        var (_, window, tab, _) = await Show(Data("application/x-foo"));
        tab.Response!.BodyView = ResponseViewModel.FirstPluginView;
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n.Message == "viewer built"), "the viewer");
        await PluginShellKit.Until(() => tab.Response!.PluginViewers[0].View is not null, "the kept view");
        var view = tab.Response.PluginViewers[0].View;

        // What the shell does with a tab evicted from its built window and shown again: new views over the same view-model.
        var rebuilt = new ResponseView { DataContext = tab };
        var other = new Window { Content = rebuilt };
        other.Show();
        await PluginShellKit.Until(() => HasBodyTabs(other) && BodyTabs(other).SelectedIndex == ResponseViewModel.FirstPluginView, "the viewer's tab in the new pane");
        await PluginShellKit.Until(() => other.GetVisualDescendants().OfType<Control>().Contains((Control)view!), "the same view in the new pane");

        Assert.Equal(ResponseViewModel.FirstPluginView, tab.Response.BodyView);
        Assert.Single(_kit.Notices, n => n.Message == "viewer built");
        other.Close();
        window.Close();
    });
}
