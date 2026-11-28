using System.Net;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The HTTP client's request editor and response viewer in their states (response sections and body views, error, cancelled,
/// sending, empty, narrow window, collection runner), rendered headlessly to PNGs in light and dark, for reviewing a visual change.
/// Run on demand: dotnet test --project tests/PostFree.Avalonia.Tests --filter-class "*HttpScreenshots" -- --explicit only
/// Images go to the temp folder's pf-http-shots.
/// </summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class HttpScreenshots
{
    static readonly string Out = Path.Combine(Path.GetTempPath(), "pf-http-shots");

    const string AccountJson = """
        {"id":"acc_7f3a91","owner":{"name":"Lina Haddad","email":"lina@example.com"},"currency":"EUR","balance":12480.55,
         "status":"active","limits":{"daily":5000,"monthly":50000},"tags":["premium","verified"],"note":"<b>café</b> & more"}
        """;

    static async Task Settle(int frames = 8)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(15);
        }
    }

    static async Task Until(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!done() && DateTime.UtcNow < until) await Settle(1);
    }

    static void Save(TopLevel top, string file)
    {
        using var frame = top.CaptureRenderedFrame()!;
        frame.Save(Path.Combine(Out, file), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    [Fact(Explicit = true)]
    public Task Capture() => Sta.Run(async () =>
    {
        Directory.CreateDirectory(Out);
        var root = Path.Combine(Path.GetTempPath(), "pf-http-shots-ws-" + Guid.NewGuid().ToString("N"));
        using var server = Serve(out var port);
        try
        {
            Generate(root, port);
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            var window = new MainWindow(vm, settings) { Width = 1440, Height = 880 };
            window.Show();
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            ws.SelectedEnvironment = ws.EnvironmentOptions.Single(e => e.Name == "Local");
            await Settle(12);

            foreach (var theme in (ThemeVariant[])[ThemeVariant.Light, ThemeVariant.Dark])
            {
                Application.Current!.RequestedThemeVariant = theme;
                var t = theme == ThemeVariant.Dark ? "dark" : "light";

                var empty = await Open(ws, "Get account");
                empty.Response = null;
                await Settle();
                Save(window, $"01-empty-{t}.png");

                await empty.SendCommand.ExecuteAsync(null);
                await Settle();
                Save(window, $"02-json-pretty-{t}.png");
                var r = empty.Response!;
                r.BodyView = ResponseViewModel.RawView;
                await Settle();
                Save(window, $"03-json-raw-{t}.png");
                r.BodyView = ResponseViewModel.TreeView;
                await Until(() => r.Tree is not null);
                await Settle();
                Save(window, $"04-json-tree-{t}.png");
                r.BodyView = ResponseViewModel.PrettyView;
                r.ToggleFilterCommand.Execute(null);
                r.FilterText = "$.limits";
                await Until(() => r.IsFiltered);
                await Settle();
                Save(window, $"05-json-filter-{t}.png");
                r.ToggleFilterCommand.Execute(null);
                foreach (var (section, name) in new[] { (ResponseViewModel.HeadersSection, "headers"), (ResponseViewModel.CookiesSection, "cookies"),
                             (ResponseViewModel.TestsSection, "tests"), (ResponseViewModel.ConsoleSection, "console"), (ResponseViewModel.RequestSection, "request"),
                             (ResponseViewModel.HistorySection, "history") })
                {
                    r.Section = section;
                    if (section == ResponseViewModel.HistorySection) await r.ShowHistoryCommand.ExecuteAsync(null);
                    await Settle();
                    Save(window, $"06-section-{name}-{t}.png");
                }
                r.Section = ResponseViewModel.BodySection;

                var html = await Open(ws, "Status page");
                await html.SendCommand.ExecuteAsync(null);
                await Settle();
                Save(window, $"07-html-{t}.png");
                html.Response!.BodyView = ResponseViewModel.PreviewView;
                await Settle(12);
                Save(window, $"08-html-preview-{t}.png");

                var notFound = await Open(ws, "Missing account");
                await notFound.SendCommand.ExecuteAsync(null);
                await Settle();
                Save(window, $"09-status-404-{t}.png");

                var refused = await Open(ws, "Unreachable");
                await refused.SendCommand.ExecuteAsync(null);
                await Settle();
                Save(window, $"10-error-refused-{t}.png");

                var slow = await Open(ws, "Slow report");
                var sending = slow.SendCommand.ExecuteAsync(null);
                await Until(() => slow.IsSending);
                await Settle();
                Save(window, $"11-sending-{t}.png");
                slow.CancelCommand.Execute(null);
                await sending;
                await Settle();
                Save(window, $"12-cancelled-{t}.png");

                foreach (var sub in new[] { RequestTabViewModel.ParamsTab, RequestTabViewModel.HeadersTab, RequestTabViewModel.BodyTab, RequestTabViewModel.AuthTab,
                             RequestTabViewModel.ScriptsTab, RequestTabViewModel.SettingsTab })
                {
                    var post = await Open(ws, "Create transfer");
                    post.SubTab = sub;
                    await Settle();
                    Save(window, $"13-request-tab{sub}-{t}.png");
                }
            }

            // Narrow window (light), the response under the request.
            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            window.Width = 900;
            window.Height = 700;
            var narrow = await Open(ws, "Get account");
            await narrow.SendCommand.ExecuteAsync(null);
            await Settle(12);
            Save(window, "20-narrow-light.png");
            var refusedNarrow = await Open(ws, "Unreachable");
            await refusedNarrow.SendCommand.ExecuteAsync(null);
            await Settle(12);
            Save(window, "21-narrow-error-light.png");
            window.Width = 1440;
            window.Height = 880;

            // Collection runner (light and dark).
            var collection = ws.Workspace.Collections.Single(c => c.Name == "Payments API");
            CollectionRunnerViewModel.Open(ws, collection);
            await Settle(12);
            var shown = (Dictionary<object, Window>)typeof(Ui).GetField("Shown", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var (runnerVm, runner) = shown.Single(p => p.Key is CollectionRunnerViewModel);
            var runVm = (CollectionRunnerViewModel)runnerVm;
            Save(runner, "30-runner-idle-light.png");
            await runVm.RunCommand.ExecuteAsync(null);
            await Settle(12);
            foreach (var theme in (ThemeVariant[])[ThemeVariant.Light, ThemeVariant.Dark])
            {
                Application.Current!.RequestedThemeVariant = theme;
                await Settle();
                Save(runner, $"31-runner-done-{(theme == ThemeVariant.Dark ? "dark" : "light")}.png");
            }
            runner.Close();

            await ws.FlushOnExit();
            window.Close();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    static async Task<RequestTabViewModel> Open(WorkspaceViewModel ws, string name)
    {
        var item = ws.Workspace.AllItems().OfType<RequestItem>().Single(r => r.Name == name);
        _ = ws.Sidebar.RevealAsync(item);
        ws.Open(item);
        await Settle();
        return Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
    }

    static void Generate(string root, int port)
    {
        var ws = WorkspaceStore.Create(root, "Acme Banking");
        var store = new WorkspaceStore(root);
        var payments = store.CreateCollection(ws, "Payments API");
        store.Save(payments);
        var accounts = store.CreateFolder(payments, "Accounts");

        RequestItem Request(Folder parent, string name, string method, string url, Action<RequestItem>? edit = null)
        {
            var r = store.CreateRequest(parent, name);
            r.Method = method;
            r.Url = url;
            edit?.Invoke(r);
            store.Save(r);
            return r;
        }

        Request(accounts, "Get account", "GET", "{{base_url}}/accounts/acc_7f3a91?expand=limits&include=tags", r =>
        {
            r.Headers = [new() { Key = "Accept", Value = "application/json" }, new() { Key = "X-Trace", Value = "on", Enabled = false }];
            r.Scripts = new ScriptSet
            {
                PreRequest = "console.log('Fetching', pf.request.url.toString());",
                Test = "pf.test('status is 200', () => pf.response.to.have.status(200));\npf.test('balance is a number', () => pf.expect(pf.response.json().balance).to.be.a('number'));\npf.test('currency is USD', () => pf.expect(pf.response.json().currency).to.equal('USD'));",
            };
        });
        Request(accounts, "Missing account", "GET", "{{base_url}}/accounts/nope");
        Request(accounts, "Status page", "GET", "{{base_url}}/status");
        Request(accounts, "Unreachable", "GET", "http://127.0.0.1:9/accounts");
        Request(accounts, "Slow report", "GET", "{{base_url}}/slow");
        Request(accounts, "Create transfer", "POST", "{{base_url}}/transfers?dryRun=true", r =>
        {
            r.Headers = [new() { Key = "Content-Type", Value = "application/json" }, new() { Key = "Idempotency-Key", Value = "{{$guid}}" }];
            r.Body = new RequestBody { Mode = BodyMode.Json, Raw = "{\n  \"from\": \"acc_7f3a91\",\n  \"amount\": 250.00,\n  \"reference\": \"{{reference}}\"\n}" };
            r.Auth = new AuthConfig { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = "{{token}}" } };
        });

        var local = store.CreateEnvironment(ws, "Local");
        local.Variables = [new EnvVariable { Key = "base_url", Value = $"http://localhost:{port}/v1" }, new EnvVariable { Key = "token", Value = "s3cr3t" }];
        store.Save(local);
    }

    static HttpListener Serve(out int port)
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    var path = ctx.Request.Url!.AbsolutePath;
                    try
                    {
                        if (path.EndsWith("/slow", StringComparison.Ordinal)) await Task.Delay(30_000);
                        var (status, type, body) = path.EndsWith("/nope", StringComparison.Ordinal) ? (404, "application/json", """{"error":"not_found","message":"No account acc nope"}""")
                            : path.EndsWith("/status", StringComparison.Ordinal) ? (200, "text/html; charset=utf-8", "<!doctype html><html><head><title>Status</title></head><body><h1>All systems normal</h1><p>Payments, accounts and notifications are <b>up</b>.</p><ul><li>API: 99.99%</li><li>Webhooks: 99.95%</li></ul></body></html>")
                            : (200, "application/json; charset=utf-8", AccountJson);
                        ctx.Response.StatusCode = status;
                        ctx.Response.ContentType = type;
                        ctx.Response.Headers["X-Request-Id"] = "req_9d1c2e";
                        ctx.Response.Headers.Add("Set-Cookie", "session=abc123; Path=/; HttpOnly; Secure; SameSite=Lax");
                        ctx.Response.Headers.Add("Set-Cookie", "theme=dark; Path=/; Max-Age=3600");
                        await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
                        ctx.Response.Close();
                    }
                    catch (Exception) { } // the client cancelled
                });
            }
        });
        return listener;
    }
}
