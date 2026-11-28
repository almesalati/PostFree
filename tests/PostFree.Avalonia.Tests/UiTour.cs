using System.Net;
using System.Net.Sockets;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Storage;
using PostFree.Core.Tools;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>
/// A walk through the shell's newer surfaces against the real engines: workspaces home, collections home, a send with the
/// console, an error hint, the Developer tools tab (a tool, a category, a recipe), the command palette, every Network tab and the
/// Assistant tab. Screenshots of each step go to artifacts/ui-tour/ for review; any unhandled UI exception fails it. Uses the
/// real network (LAN scan, traceroute, DNS), so it only runs on demand:
/// dotnet test --project tests/PostFree.Avalonia.Tests --filter-class "*UiTour" -- --explicit only
/// </summary>
[Collection(nameof(NetworkTabsTests))]
public sealed class UiTour
{
    static async Task Settle(int frames = 4)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    static async Task Until(Func<bool> done, string what, int timeoutMs = 60000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for {what}");
            await Settle(1);
            await Task.Delay(25);
        }
        await Settle();
    }

    /// <summary>A one-route HTTP server on loopback: JSON for every request.</summary>
    static (int Port, CancellationTokenSource Stop) Serve()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var stop = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stop.Token); }
                catch (OperationCanceledException) { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        var buffer = new byte[8192];
                        _ = await stream.ReadAsync(buffer); // one read holds the small GET it answers
                        var body = """{"id":7,"name":"Ann","token":"eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJhbm4ifQ.sig","tags":["a","b"]}""";
                        var response = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(response));
                    }
                });
            }
            listener.Stop();
        });
        return (((IPEndPoint)listener.LocalEndpoint).Port, stop);
    }

    [Fact(Explicit = true)]
    public Task Walk_every_new_surface_and_capture_it() => Sta.Run(async () =>
    {
        var dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SourceFile())!, "..", "..", "artifacts", "ui-tour"));
        Directory.CreateDirectory(dir);
        List<Exception> errors = [];
        void OnError(object? s, DispatcherUnhandledExceptionEventArgs e) { errors.Add(e.Exception); e.Handled = true; }
        Dispatcher.UIThread.UnhandledException += OnError;

        var (port, stop) = Serve();
        var root = Path.Combine(Path.GetTempPath(), "pf-tour-" + Guid.NewGuid().ToString("N"));
        var other = Path.Combine(Path.GetTempPath(), "pf-tour-other-" + Guid.NewGuid().ToString("N"));
        var created = WorkspaceStore.Create(root, "Tour");
        WorkspaceStore.Create(other, "Second workspace");
        var store = new WorkspaceStore(root);
        var col = store.CreateCollection(created, "Demo API");
        var ok = store.CreateRequest(col, "Get user");
        ok.Url = $"http://127.0.0.1:{port}/users/7";
        ok.Scripts.PreRequest = $"console.log('signing'); pf.sendRequest('http://127.0.0.1:{port}/token', () => console.info('token fetched'));";
        ok.Scripts.Test = "pf.test('status 200', () => pf.response.to.have.status(200)); pf.test('has email', () => pf.expect(pf.response.json()).to.have.property('email')); console.warn('done');";
        store.Save(ok);
        var down = store.CreateRequest(col, "Service down");
        down.Url = "http://127.0.0.1:1/health";
        store.Save(down);
        var unresolved = store.CreateRequest(col, "Unresolved variable");
        unresolved.Url = $"http://127.0.0.1:{port}/{{{{tenant}}}}/items";
        store.Save(unresolved);

        var settings = new AppSettings { FilePath = Path.Combine(root, ".postfree", "tour-settings.json") };
        settings.RecentWorkspaces.AddRange([root, other]);
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1500, Height = 950 };
        var step = 0;
        async Task Shot(string name)
        {
            await Settle(8);
            await Task.Delay(120);
            await Settle(6);
            using var frame = window.CaptureRenderedFrame()!;
            frame.Save(Path.Combine(dir, $"{++step:00}-{name}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text?.Contains("view not ported yet") == true);
        }
        void Run(string path)
        {
            var c = main.Find(path);
            c.Command!.Execute(c.Parameter);
        }

        try
        {
            window.Show();
            await Settle();
            await Until(() => main.WorkspacesHome.Cards.Count == 2, "the workspace cards");
            await Shot("workspaces-home");

            await main.WorkspacesHome.OpenCommand.ExecuteAsync(main.WorkspacesHome.Cards.First(c => c.Name == "Tour"));
            await Until(() => main.Workspace?.SelectedTab is WorkspaceHomeViewModel, "the collections home");
            var ws = main.Workspace!;
            await Shot("collections-home");

            Run("Workspace/All workspaces");
            await Until(() => main.ShowWorkspacesHome && main.WorkspacesHome.Cards.Any(c => c.IsOpen), "the workspaces home over the workspace");
            await Shot("workspaces-home-over-open-workspace");
            main.CloseWorkspacesHomeCommand.Execute(null);

            // A send with scripts: console shows pre logs, the script's request, the request, post logs and a failed test.
            ws.Open(ok);
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            await tab.SendCoreAsync(null);
            await Until(() => ws.Console.Count >= 5, "the console entries");
            Assert.Contains(ws.Console.Visible, e => e.IsNetwork && e.FromScript);
            Assert.Contains(ws.Console.Visible, e => e.Text.StartsWith("Test failed: has email", StringComparison.Ordinal));
            main.TogglePanelCommand.Execute(MainViewModel.ConsolePanel);
            ws.Console.Visible.First(e => e.IsNetwork && !e.FromScript).IsExpanded = true;
            await Shot("request-and-console");
            main.TogglePanelCommand.Execute(MainViewModel.ConsolePanel);

            ws.Open(down);
            var downTab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            await downTab.SendCoreAsync(null);
            await Until(() => downTab.Response?.Hint is not null, "the error hint");
            await Shot("error-with-hint");

            ws.Open(unresolved);
            var unresolvedTab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            await unresolvedTab.SendCoreAsync(null);
            await Until(() => unresolvedTab.Response?.Hint?.Contains("tenant", StringComparison.Ordinal) == true, "the unresolved-variable hint");
            await Shot("unresolved-variable-hint");

            // Developer tools: a detected JWT, a category, a recipe.
            Run("Tools/Developer tools");
            var tools = Assert.IsType<ToolsTabViewModel>(ws.SelectedTab).Tools;
            tools.OpenWith("eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIiwibmFtZSI6IkpvaG4gRG9lIiwiaWF0IjoxNTE2MjM5MDIyfQ.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c");
            Assert.Equal("crypto-jwt", tools.Selected?.Tool.Id);
            await Until(() => tools.Session?.Output.Contains("John Doe", StringComparison.Ordinal) == true, "the JWT decode");
            await Shot("developer-tools-jwt");

            tools.Categories.First(c => c.Name == "Security").PickCommand.Execute(null);
            Assert.All(tools.Filtered, t => Assert.Equal("Security", t.Category));
            tools.Selected = tools.Filtered.First(t => t.Tool.Id == "sec-totp");
            tools.Session!.Input = "otpauth://totp/Acme:ann?secret=JBSWY3DPEHPK3PXP&issuer=Acme";
            await Until(() => tools.Session.HasFields, "the TOTP code");
            await Shot("developer-tools-security-totp");
            tools.Categories[0].PickCommand.Execute(null);

            ToolArgs Defaults(string id) => new(Core.Tools.ToolCatalog.Defaults(Core.Tools.ToolCatalog.Find(id)!));
            var gz = (await Core.Tools.ToolCatalog.Find("bytes-compress")!.Run("{\"compressed\":true,\"items\":[1,2,3]}", Defaults("bytes-compress"), default)).Output;
            tools.Recipe.Input = gz;
            tools.Recipe.Add(Core.Tools.ToolCatalog.Find("bytes-decompress")!, Defaults("bytes-decompress"));
            tools.Recipe.Add(Core.Tools.ToolCatalog.Find("data-json-format")!, Defaults("data-json-format"));
            tools.Mode = 1;
            await Until(() => tools.Recipe.Output.Contains("compressed", StringComparison.Ordinal), "the recipe (" + tools.Recipe.Error + ")");
            await Shot("developer-tools-recipe");

            main.Palette.Open(PaletteMode.Commands);
            main.Palette.Query = "network";
            while (main.Palette.IsFiltering) await Settle(1);
            Assert.Contains(main.Palette.Items, i => i.Title == "Devices & map");
            await Shot("palette-network");
            main.Palette.Query = "jwt";
            while (main.Palette.IsFiltering) await Settle(1);
            await Shot("palette-tools");
            main.Palette.IsOpen = false;

            // Network tabs, real engine.
            Run("Tools/Network/Network overview");
            var overview = Assert.IsType<NetworkOverviewTabViewModel>(ws.SelectedTab);
            await Until(() => overview.Adapters.Count > 0, "the adapters");
            await overview.QuickCheckCommand.ExecuteAsync(null);
            await Shot("network-overview");

            Run("Tools/Network/Connectivity & troubleshoot");
            var trouble = Assert.IsType<NetworkTroubleshootTabViewModel>(ws.SelectedTab);
            await trouble.RunCommand.ExecuteAsync(null);
            Assert.NotNull(trouble.Report);
            await Shot("network-troubleshoot");

            Run("Tools/Network/Devices & map");
            var devices = Assert.IsType<NetworkDevicesTabViewModel>(ws.SelectedTab);
            await Until(() => devices.Subnets.Count > 0, "the subnets");
            await devices.ScanCommand.ExecuteAsync(null);
            Assert.NotEmpty(devices.Devices);
            devices.ShowMap = false;
            await Shot("network-devices");
            devices.ShowMap = true;
            await Shot("network-map");

            Run("Tools/Network/VLANs & segments");
            var vlans = Assert.IsType<NetworkVlansTabViewModel>(ws.SelectedTab);
            await Until(() => vlans.Vlans.Count > 0 && !vlans.Detect.IsBusy, "the segments");
            await Shot("network-vlans");

            Run("Tools/Network/DNS & route");
            var dns = Assert.IsType<NetworkDnsTabViewModel>(ws.SelectedTab);
            await dns.RunBenchmarkCommand.ExecuteAsync(null);
            await dns.RunTraceCommand.ExecuteAsync(null);
            await Shot("network-dns-route");

            Run("Tools/Assistant");
            Assert.IsType<AssistantTabViewModel>(ws.SelectedTab);
            await Shot("assistant");

            // Closing every new tab must be clean (the Developer tools tab used to throw here).
            foreach (var t in ws.Tabs.Where(t => t is ToolsTabViewModel or NetworkTabViewModel or AssistantTabViewModel).ToList()) await ws.CloseTabAsync(t);
            await Settle();
            Assert.Empty(errors);
            await ws.FlushOnExit();
        }
        finally
        {
            Dispatcher.UIThread.UnhandledException -= OnError;
            window.Close();
            stop.Cancel();
            foreach (var d in new[] { root, other })
                try { Directory.Delete(d, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    static string SourceFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}
