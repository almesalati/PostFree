using System.Text.Json;
using PostFree.Plugins;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>What a plugin reads of the app, in the real shell through a real package. The coalescing and failure rules are in PluginAppStateFeedTests.</summary>
[Collection(nameof(SmokeTests))]
public sealed class PluginAppStateTests : IDisposable
{
    readonly PluginShellKit _kit = new();

    public void Dispose() => _kit.Dispose();

    IEnumerable<string> Notices(string prefix) => _kit.Notices.ToArray().Where(n => n.Message.StartsWith(prefix, StringComparison.Ordinal)).Select(n => n.Message);

    [Fact]
    public Task The_snapshot_holds_what_was_agreed_and_no_secret() => Sta.Run(async () =>
    {
        var root = _kit.NewWorkspace();
        await _kit.InstallAndStartAsync(PluginShellKit.NewId(), "ExtensionPointsPlugin", PluginShellKit.ExtensionPoints);
        var (main, window) = await PluginShellKit.OpenWindowAsync(root);
        var (workspace, tab) = PluginShellKit.OpenRequest(main);
        tab.Headers.Add(new() { Key = "X-Draft", Value = PluginShellKit.SecretValue });
        await PluginShellKit.Settle(2);

        main.Find("Tools/Kit/Refresh").Command!.Execute(null);
        await PluginShellKit.Until(() => Notices("state ").Any(), "the plugin's read");

        var json = Notices("state ").Single();
        var state = JsonSerializer.Deserialize<PluginAppState>(json["state ".Length..])!;
        Assert.Equal(workspace.Name, state.WorkspaceName);
        Assert.Equal("Staging", state.EnvironmentName);
        Assert.Equal(new PluginRequestInfo { Id = tab.ItemModel.Id, Name = "Saved request", Method = "POST", Url = "{{base}}/items?key={{token}}" }, state.SelectedRequest);

        Assert.DoesNotContain(PluginShellKit.SecretValue, json);
        Assert.DoesNotContain("Bearer", json);
        Assert.DoesNotContain("Authorization", json);
        Assert.DoesNotContain("X-Draft", json);
        Assert.DoesNotContain(".postfree", json);
        Assert.DoesNotContain(root.Replace('\\', '/'), json.Replace("\\\\", "/", StringComparison.Ordinal));
        tab.IsDirty = false;
        window.Close();
    });

    [Theory]
    [InlineData("https://user:pa55@example.com/items?a=1", "https://example.com/items?a=1")]
    [InlineData("https://{{user}}:{{pass}}@{{host}}/x", "https://{{host}}/x")]
    [InlineData("user:pa55@example.com/x", "example.com/x")]
    [InlineData("https://a:b@c@example.com", "https://example.com")]
    [InlineData("{{base}}/users/a@b.com?to=c@d.com#e@f", "{{base}}/users/a@b.com?to=c@d.com#e@f")]
    [InlineData("https://example.com?to=c@d.com", "https://example.com?to=c@d.com")]
    [InlineData("", "")]
    [InlineData("https://x/y?access_token=abc123", "https://x/y?access_token=••••••••")]
    [InlineData("https://x/y?page=2&API_KEY=abc&sort=up#top", "https://x/y?page=2&API_KEY=••••••••&sort=up#top")]
    [InlineData("https://x/y?password=a{{b}}", "https://x/y?password=••••••••")]
    [InlineData("https://x/y?token={{token}}", "https://x/y?token={{token}}")]
    [InlineData("https://x/y?token={{a}}{{b}}", "https://x/y?token=••••••••")]
    [InlineData("https://x/y?page=2&flag", "https://x/y?page=2&flag")]
    public void What_is_plainly_a_secret_in_the_url_does_not_reach_a_plugin(string written, string seen) =>
        Assert.Equal(seen, PluginAppStateReader.SafeUrl(written));

    [Fact]
    public Task A_request_without_a_method_reports_its_protocol() =>
        Sta.Run(() =>
        {
            Assert.Equal("WS", PluginAppStateReader.ToInfo(new() { Name = "n", Kind = Core.Model.RequestKind.WebSocket, Method = "GET", Url = "wss://x" }).Method);
            Assert.Equal("PUT", PluginAppStateReader.ToInfo(new() { Name = "n", Kind = Core.Model.RequestKind.Http, Method = "PUT" }).Method);
            return Task.CompletedTask;
        });

    [Fact]
    public Task With_nothing_open_the_state_is_empty_and_reading_on_the_ui_thread_answers_at_once() => Sta.Run(async () =>
    {
        var (_, window) = await PluginShellKit.OpenWindowAsync();

        var read = PluginHostBridge.Instance.GetAppStateAsync(CancellationToken.None);

        Assert.True(read.IsCompleted); // so a view factory that blocks on it can't deadlock
        Assert.Equal(new PluginAppState(), await read);
        Assert.Equal(new PluginAppState(), await Task.Run(() => PluginHostBridge.Instance.GetAppStateAsync(CancellationToken.None))); // off the UI thread: marshalled, and the UI thread stays free
        window.Close();
    });

    [Fact]
    public Task A_subscriber_hears_of_a_tab_an_environment_and_typing_off_the_ui_thread_as_one_call_per_burst() => Sta.Run(async () =>
    {
        var root = _kit.NewWorkspace();
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id, "ExtensionPointsPlugin", PluginShellKit.ExtensionPoints);
        var (main, window) = await PluginShellKit.OpenWindowAsync(root);
        var (workspace, tab) = PluginShellKit.OpenRequest(main);

        main.Find("Tools/Kit/Subscribe").Command!.Execute(null);
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n.Message == "activated"), "the plugin to start");
        await PluginShellKit.Settle(3);

        foreach (var ch in "abcdefgh") tab.Url += ch; // typing, faster than the coalescing window
        await PluginShellKit.Until(() => Notices("changed ").Any(m => m.Contains("items?key={{token}}abcdefgh", StringComparison.Ordinal)), "the edited URL");
        await Task.Delay(300);
        await PluginShellKit.Settle(2);
        Assert.Single(Notices("changed "));
        Assert.EndsWith("|pool=True", Notices("changed ").Single());
        Assert.DoesNotContain(PluginShellKit.SecretValue, Notices("changed ").Single());

        workspace.SelectedEnvironment = workspace.EnvironmentOptions.First(e => e.Name != "Staging");
        await PluginShellKit.Until(() => Notices("changed ").Count() == 2, "the environment change");
        Assert.DoesNotContain("Staging", Notices("changed ").Last());

        workspace.OpenHome();
        await PluginShellKit.Until(() => Notices("changed ").Count() == 3, "the tab change");
        Assert.Contains("|||", Notices("changed ").Last()); // no environment and no request now

        main.Find("Tools/Kit/Unsubscribe").Command!.Execute(null);
        await PluginShellKit.Settle(3);
        workspace.SelectedTab = tab;
        await Task.Delay(300);
        await PluginShellKit.Settle(2);
        Assert.Equal(3, Notices("changed ").Count());
        tab.IsDirty = false;
        window.Close();
    });

    [Fact]
    public Task The_watcher_leaves_no_handler_behind() => Sta.Run(async () =>
    {
        var root = _kit.NewWorkspace();
        var (main, window) = await PluginShellKit.OpenWindowAsync(root);
        var (workspace, tab) = PluginShellKit.OpenRequest(main);
        var changes = 0;
        var watch = PluginHostBridge.Instance.WatchAppState(() => changes++);
        await PluginShellKit.Settle(2);

        tab.Url += "a";
        Assert.Equal(1, changes);
        workspace.OpenHome();
        Assert.Equal(2, changes);
        workspace.SelectedEnvironment = workspace.EnvironmentOptions.First(e => e.Name != "Staging");
        Assert.Equal(3, changes);
        tab.Url += "b"; // not the selected tab any more
        Assert.Equal(3, changes);

        watch.Dispose();
        await PluginShellKit.Settle(2);
        workspace.SelectedTab = tab;
        tab.Url += "c";
        Assert.Equal(3, changes);
        tab.IsDirty = false;
        window.Close();
    });
}
