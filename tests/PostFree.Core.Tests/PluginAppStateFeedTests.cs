using System.Reflection;
using PostFree.Core.Plugins;
using PostFree.Plugins;

namespace PostFree.Core.Tests;

/// <summary>The read-only app state and status bar handles, through the real runtime and a real plugin. The app side is in PluginAppStateTests.</summary>
[Collection(PluginTestCollection.Name)]
public sealed class PluginAppStateFeedTests : IDisposable
{
    const string Contributions = """
        {
          "commands": [
            { "id": "subscribe", "title": "A" }, { "id": "subscribe-bad", "title": "B" }, { "id": "subscribe-slow", "title": "C" },
            { "id": "subscribe-twice-then-dispose", "title": "D" }, { "id": "dispose-one", "title": "E" }
          ],
          "statusBarItems": [{ "id": "status", "title": "S" }]
        }
        """;

    readonly PluginTestFolder _folder = new();
    readonly RecordingBridge _bridge = new();
    readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    readonly string _id = "com.example.t" + Guid.NewGuid().ToString("N");

    public void Dispose() => _folder.Dispose();

    async Task<(PluginRuntime Runtime, PluginActivation Activation)> Activate()
    {
        var catalog = new PluginCatalog(_folder.Root);
        var installed = await catalog.InstallAsync(PluginTestKit.RealPackage(_folder.Path, PluginTestKit.Manifest(id: _id, entryType: "StateModesPlugin", contributions: Contributions)), _ct);
        Assert.True(installed.IsValid, string.Join("; ", installed.Errors));
        var runtime = new PluginRuntime(catalog, await catalog.StartupAsync(ct: _ct), _bridge);
        var activation = await runtime.ActivateAsync(_id, _ct);
        Assert.True(activation.Succeeded, activation.Fault);
        return (runtime, activation);
    }

    async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(10, _ct);
        Assert.True(done(), "Timed out waiting for: " + what);
    }

    int Logged(string text) => _bridge.Logs.ToArray().Count(l => l.Contains(text, StringComparison.Ordinal));

    [Fact]
    public async Task Nothing_watches_or_reads_until_a_plugin_subscribes_and_stops_when_the_last_one_leaves()
    {
        var (_, activation) = await Activate();
        Assert.Equal(0, _bridge.ActiveWatches);
        await Task.Delay(PluginAppStateFeed.Coalesce * 2, _ct);
        Assert.Equal(0, _bridge.Reads);

        await activation.Commands["subscribe-twice-then-dispose"](_ct);
        Assert.Equal(1, _bridge.ActiveWatches);
        await activation.Commands["dispose-one"](_ct);
        Assert.Equal(1, _bridge.ActiveWatches);
        await activation.Commands["dispose-one"](_ct);
        Assert.Equal(0, _bridge.ActiveWatches);
    }

    [Fact]
    public async Task A_burst_of_changes_is_one_read_and_one_call_with_the_latest_state()
    {
        var (_, activation) = await Activate();
        await activation.Commands["subscribe"](_ct);

        for (var i = 0; i < 10_000; i++) _bridge.Change(new() { WorkspaceName = "w" + i });
        await Until(() => Logged("good w9999") == 1, "the latest state");
        await Task.Delay(PluginAppStateFeed.Coalesce * 3, _ct);

        Assert.InRange(_bridge.Reads, 1, 3); // the burst can straddle a coalescing window on a loaded machine, but never approaches one per change
        Assert.InRange(Logged("good "), 1, 3);
        Assert.Contains("status: w9999", _bridge.StatusTexts);
    }

    [Fact]
    public async Task A_state_equal_to_the_last_one_is_not_delivered_again()
    {
        var (_, activation) = await Activate();
        await activation.Commands["subscribe"](_ct);

        _bridge.Change(new() { WorkspaceName = "same", SelectedRequest = new() { Name = "n", Method = "GET", Url = "{{u}}" } });
        await Until(() => Logged("good same") == 1, "the first state");
        var reads = _bridge.Reads;
        _bridge.Change(new() { WorkspaceName = "same", SelectedRequest = new() { Name = "n", Method = "GET", Url = "{{u}}" } });
        await Until(() => _bridge.Reads > reads, "the second read");
        await Task.Delay(PluginAppStateFeed.Coalesce, _ct);

        Assert.Equal(1, Logged("good same"));
    }

    [Theory]
    [InlineData("throw", "subscriber exploded")]
    [InlineData("null", "failed")]
    public async Task A_subscriber_that_fails_is_logged_and_the_others_still_get_the_change(string mode, string logged)
    {
        var (_, activation) = await Activate();
        await activation.Commands["subscribe-bad"](_ct);
        await activation.Commands["subscribe"](_ct);

        _bridge.Change(new() { WorkspaceName = mode });
        await Until(() => Logged("good " + mode) == 1, "the other subscriber");
        await Until(() => Logged(logged) >= 1, "the failure in the log");

        _bridge.Change(new() { WorkspaceName = "after" });
        await Until(() => Logged("good after") == 1, "the next change");
    }

    [Fact]
    public async Task A_subscriber_that_never_returns_holds_up_nobody_and_gets_no_more_calls()
    {
        var (_, activation) = await Activate();
        await activation.Commands["subscribe-bad"](_ct);
        await activation.Commands["subscribe"](_ct);

        _bridge.Change(new() { WorkspaceName = "ignore-token" });
        await Until(() => Logged("good ignore-token") == 1, "the other subscriber, while this one hangs");
        await Until(() => Logged("did not finish") == 1, "the timeout in the log");

        _bridge.Change(new() { WorkspaceName = "after" });
        await Until(() => Logged("good after") == 1, "the next change");
        Assert.Equal(1, Logged("did not finish")); // no second call, so no second timeout
    }

    [Fact]
    public async Task A_slow_subscriber_gets_one_call_at_a_time_then_the_latest_state()
    {
        var (_, activation) = await Activate();
        await activation.Commands["subscribe-slow"](_ct);

        _bridge.Change(new() { WorkspaceName = "first" });
        await Until(() => Logged("slow start first") == 1, "the first call");
        _bridge.Change(new() { WorkspaceName = "second" });
        await Task.Delay(PluginAppStateFeed.Coalesce * 2, _ct);
        _bridge.Change(new() { WorkspaceName = "third" });
        await Until(() => Logged("slow end third") == 1, "the latest state after the slow call");

        var calls = _bridge.Logs.ToArray().Where(l => l.Contains("slow ", StringComparison.Ordinal)).Select(l => l[(l.IndexOf("slow ", StringComparison.Ordinal) + 5)..]).ToList();
        Assert.Equal(["start first", "end first", "start third", "end third"], calls);
    }

    [Fact]
    public async Task A_status_item_has_the_registration_rules_of_every_other_contribution()
    {
        await Activate();
        Assert.Equal(1, Logged("undeclared: ArgumentException"));
        Assert.Equal(1, Logged("duplicate: ArgumentException"));
        Assert.DoesNotContain(_bridge.Logs, l => l.Contains("not registered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_declared_contribution_of_each_new_kind_left_unregistered_is_reported()
    {
        const string contributions = """
            {
              "commands": [{ "id": "say", "title": "Say" }],
              "statusBarItems": [{ "id": "status", "title": "S" }],
              "requestMenuItems": [{ "id": "menu", "title": "M" }],
              "responseViewers": [{ "id": "viewer", "title": "V", "contentTypes": ["image/*"] }]
            }
            """;
        var catalog = new PluginCatalog(_folder.Root);
        Assert.True((await catalog.InstallAsync(PluginTestKit.RealPackage(_folder.Path, PluginTestKit.Manifest(id: _id, entryType: "PartialPlugin", contributions: contributions)), _ct)).IsValid);
        var runtime = new PluginRuntime(catalog, await catalog.StartupAsync(ct: _ct), _bridge);

        var activation = await runtime.ActivateAsync(_id, _ct);

        Assert.True(activation.Succeeded);
        Assert.Contains("Status bar item 'status' is declared in plugin.json but was not registered.", activation.Errors);
        Assert.Contains("Request menu entry 'menu' is declared in plugin.json but was not registered.", activation.Errors);
        Assert.Contains("Response viewer 'viewer' is declared in plugin.json but was not registered.", activation.Errors);
    }

    [Fact]
    public async Task The_full_example_registers_the_new_kinds_and_its_handle_reaches_the_bridge()
    {
        var catalog = new PluginCatalog(_folder.Root);
        Assert.True((await catalog.InstallAsync(PluginTestKit.RealPackage(_folder.Path, PluginTestKit.Manifest(id: _id, contributions: PluginTestKit.AllContributions)), _ct)).IsValid);
        var runtime = new PluginRuntime(catalog, await catalog.StartupAsync(ct: _ct), _bridge);

        var activation = await runtime.ActivateAsync(_id, _ct);

        Assert.Empty(activation.Errors);
        Assert.Contains("status: registered", _bridge.StatusTexts);
        Assert.Single(activation.RequestMenuItems);
        var response = new PluginResponse { StatusCode = 200 };
        Assert.Same(response, activation.ResponseViewers["viewer"](response));
    }

    /// <summary>The DTOs are the promise: what they can hold is pinned here by name, so a field can't arrive without someone asking whether a plugin may see it.</summary>
    [Fact]
    public void The_state_dtos_expose_only_what_was_agreed()
    {
        static string[] Names(Type t) => [.. t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.Name != "EqualityContract").Select(p => p.Name).Order(StringComparer.Ordinal)];

        Assert.Equal(["EnvironmentName", "SelectedRequest", "WorkspaceName"], Names(typeof(PluginAppState)));
        Assert.Equal(["Id", "Method", "Name", "Url"], Names(typeof(PluginRequestInfo)));
    }
}
