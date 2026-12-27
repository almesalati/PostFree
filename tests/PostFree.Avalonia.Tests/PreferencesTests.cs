using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

public sealed class PreferencesTests
{
    /// <summary>A view-model over fresh settings that never writes the real settings.json.</summary>
    static (PreferencesViewModel Vm, MainViewModel Main, AppSettings Settings) Create()
    {
        var settings = new AppSettings();
        var main = new MainViewModel(settings, new ServerSession(settings));
        return (new PreferencesViewModel(main, settings, () => Task.CompletedTask), main, settings);
    }

    [Fact]
    public Task The_mcp_client_setup_shows_no_token_and_copies_it() => Sta.Run(async () =>
    {
        var (vm, _, settings) = Create();
        (settings.Preferences.McpPort, settings.Preferences.McpToken) = (45678, "t0ken");
        List<string> copied = [];
        Ui.CopyOverride = copied.Add;
        try
        {
            foreach (var client in PreferencesViewModel.McpClients)
            {
                vm.McpClient = client;
                await vm.CopyMcpConfigCommand.ExecuteAsync(null);
                Assert.DoesNotContain("t0ken", vm.McpSnippet);
                Assert.Contains("http://localhost:45678/mcp/", vm.McpSnippet);
                Assert.Contains("Bearer t0ken", copied[^1]);
            }
            Assert.Equal("claude mcp add --transport http --scope user postfree http://localhost:45678/mcp/ --header \"Authorization: Bearer t0ken\"", copied[0]);
        }
        finally { Ui.CopyOverride = null; }
    });

    [Fact]
    public Task A_new_mcp_token_replaces_the_old_one_only_when_confirmed() => Sta.Run(async () =>
    {
        var (vm, _, settings) = Create();
        settings.Preferences.McpToken = "old";
        var answer = false;
        Ui.ContentDialogOverride = _ => Task.FromResult(answer ? FluentAvalonia.UI.Controls.FAContentDialogResult.Primary : FluentAvalonia.UI.Controls.FAContentDialogResult.None);
        try
        {
            await vm.NewMcpTokenCommand.ExecuteAsync(null);
            Assert.Equal("old", settings.Preferences.McpToken);
            answer = true;
            await vm.NewMcpTokenCommand.ExecuteAsync(null);
            Assert.Equal("", settings.Preferences.McpToken); // the server is off: made when it is turned on
        }
        finally { Ui.ContentDialogOverride = null; }
    });

    [Fact]
    public Task Preferences_round_trip_through_export_json() => Sta.Run(async () =>
    {
        var (vm, _, settings) = Create();
        vm.BulkHeaderEditor = true;
        vm.EditorFontSize = 15;
        vm.TimeoutMs = 4321;
        vm.HttpVersion = "2";
        vm.ProxyMode = "Manual";
        vm.HttpProxy = "proxy.local:3128";
        vm.ScriptMemoryMb = 64;
        vm.ScriptStrictMode = true;
        vm.ResponseHistoryLimit = 7;
        await Sta.Idle();

        var json = PreferencesViewModel.Serialize(settings.Preferences);
        var (other, _, otherSettings) = Create();
        Assert.True(other.Import(json));

        Assert.True(other.BulkHeaderEditor);
        Assert.Equal(15, other.EditorFontSize);
        Assert.Equal(4321, other.TimeoutMs);
        Assert.Equal("2", other.HttpVersion);
        Assert.Equal("proxy.local:3128", other.HttpProxy);
        Assert.Equal(64, other.ScriptMemoryMb);
        Assert.True(other.ScriptStrictMode);
        Assert.Equal(7, otherSettings.Preferences.ResponseHistoryLimit);
        Assert.Equal(settings.Preferences.Http, otherSettings.Preferences.Http);
        Assert.Equal(settings.Preferences.Scripting, otherSettings.Preferences.Scripting);

        Assert.False(other.Import("[1, 2]"));
        Assert.False(other.Import("not json"));
        // A section nulled out by hand gets its defaults.
        Assert.True(other.Import("""{"http": null, "scripting": null}"""));
        Assert.Equal(Core.Http.HttpOptions.Default, otherSettings.Preferences.Http);
        // A section with some fields (a file from an older version) keeps the defaults of the missing ones.
        Assert.True(other.Import("""{"http": {"timeoutMs": 5}, "scripting": {"memoryMb": 32}}"""));
        Assert.Equal(Core.Http.HttpOptions.Default with { TimeoutMs = 5 }, otherSettings.Preferences.Http);
        Assert.Equal(Core.Scripting.ScriptOptions.Default with { MemoryMb = 32 }, otherSettings.Preferences.Scripting);
    });

    [Fact]
    public Task Changes_reach_the_open_workspace_engine_and_invalid_proxies_do_not() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-prefs-" + Guid.NewGuid().ToString("N"));
        var current = AppSettings.Current;
        try
        {
            WorkspaceStore.Create(root, "prefs");
            var (vm, main, settings) = Create();
            vm.ScriptTimeoutMs = 2500;
            // At load: a new workspace takes the app's preferences.
            AppSettings.Current = settings;
            var ws = main.Workspace = new WorkspaceViewModel(await Task.Run(() => WorkspaceViewModel.Load(root)));
            Assert.Equal(2500, ws.Engine.ScriptOptions.TimeoutMs);
            Assert.Equal(ws.Workspace.Root, ws.Engine.WorkspaceRoot); // scripts' file paths resolve against it
            Assert.False(ws.Engine.ScriptOptions.AllowFilesOutsideWorkspace);

            // On change.
            vm.TimeoutMs = 1234;
            vm.ValidateCertificates = false;
            vm.AllowSendRequest = false;
            vm.AllowFilesOutsideWorkspace = true;
            vm.ProxyMode = "Manual";
            vm.HttpsProxy = "https://proxy.local:8443";
            Assert.Equal(1234, ws.Engine.Options.TimeoutMs);
            Assert.False(ws.Engine.Options.ValidateCertificates);
            Assert.False(ws.Engine.ScriptOptions.AllowSendRequest);
            Assert.True(ws.Engine.ScriptOptions.AllowFilesOutsideWorkspace);
            Assert.Equal("https://proxy.local:8443", ws.Engine.Options.Proxy.Https);

            vm.HttpsProxy = "proxy.local"; // no port: shown as an error, the last valid value stays in effect
            Assert.NotNull(vm.HttpsProxyError);
            Assert.Equal("https://proxy.local:8443", ws.Engine.Options.Proxy.Https);
            vm.NoProxy = "localhost, bad host";
            Assert.NotNull(vm.NoProxyError);
            Assert.Equal(new Core.Http.ProxyOptions().NoProxy, ws.Engine.Options.Proxy.NoProxy); // unchanged: the invalid list never applied

            vm.TimeoutMs = -5; // clamped
            Assert.Equal(0, ws.Engine.Options.TimeoutMs);
            await Sta.Idle();
        }
        finally
        {
            AppSettings.Current = current;
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    });

    [Theory]
    [InlineData("proxy.local:8080", true)]
    [InlineData("10.0.0.1:3128", true)]
    [InlineData("[::1]:8080", true)]
    [InlineData("http://proxy.local:8080", true)]
    [InlineData("socks5://127.0.0.1:1080", true)]
    [InlineData("", true)]
    [InlineData("proxy.local", false)]
    [InlineData("proxy.local:99999", false)]
    [InlineData("http://proxy.local/path", false)]
    [InlineData("ftp://proxy.local:21", false)]
    [InlineData("proxy local:8080", false)]
    public void Proxy_addresses_are_validated(string address, bool valid) =>
        Assert.Equal(valid, PreferencesViewModel.ProxyAddressError(address) is null);
}
