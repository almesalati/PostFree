using System.Net;
using System.Text;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The README screenshots (docs/images): the real main window rendered headlessly over a demo workspace, with responses from a
/// local server. Run on demand after a visible change:
/// dotnet test --project tests/PostFree.Avalonia.Tests --filter-class "*ReadmeScreenshots" -- --explicit only
/// </summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class ReadmeScreenshots
{
    /// <summary>docs/images of the repo this file is in (the test output may live anywhere).</summary>
    static string Images => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SourceFile())!, "..", "..", "docs", "images"));

    static string SourceFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    const string AccountJson = """
        {
          "id": "acc_7f3a91",
          "owner": { "name": "Lina Haddad", "email": "lina@example.com" },
          "currency": "EUR",
          "balance": 12480.55,
          "status": "active",
          "limits": { "daily": 5000, "monthly": 50000 },
          "createdAt": "2026-03-14T09:21:07Z",
          "tags": ["premium", "verified"]
        }
        """;

    const string TransferJson = """
        {
          "valid": true,
          "transferId": "trf_20261027_0042",
          "fee": { "amount": 1.5, "currency": "EUR" },
          "estimatedArrival": "2026-10-28T08:00:00Z",
          "checks": [
            { "name": "balance", "passed": true },
            { "name": "limits", "passed": true },
            { "name": "sanctions", "passed": true }
          ]
        }
        """;

    [Fact(Explicit = true)]
    public Task Capture() => Sta.Run(async () =>
    {
        Directory.CreateDirectory(Images);
        var root = Path.Combine(Path.GetTempPath(), "pf-shots-" + Guid.NewGuid().ToString("N"));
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
            await Settle(window, 12);

            foreach (var theme in (ThemeVariant[])[ThemeVariant.Dark, ThemeVariant.Light])
            {
                Application.Current!.RequestedThemeVariant = theme;
                var suffix = theme == ThemeVariant.Dark ? "dark" : "light";

                // Workspace home (light only).
                if (theme == ThemeVariant.Light)
                {
                    ws.OpenHome();
                    await Settle(window, 12);
                    Save(window, "home-light.png");
                }

                // A POST with a JSON body and its response.
                var tab = await Open(ws, window, "Validate transfer");
                tab.SubTab = RequestTabViewModel.BodyTab;
                await tab.SendCommand.ExecuteAsync(null);
                await Settle(window, 12);
                Save(window, $"request-{suffix}.png");
            }

            // Dark only: an account lookup with params, and its response.
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            var get = await Open(ws, window, "Get account");
            get.SubTab = RequestTabViewModel.ParamsTab;
            await get.SendCommand.ExecuteAsync(null);
            await Settle(window, 12);
            Save(window, "params-dark.png");

            await ws.FlushOnExit();
            window.Close();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    static async Task<RequestTabViewModel> Open(WorkspaceViewModel ws, MainWindow window, string name)
    {
        var item = ws.Workspace.AllItems().OfType<RequestItem>().Single(r => r.Name == name);
        _ = ws.Sidebar.RevealAsync(item);
        ws.Open(item);
        await Settle(window, 12);
        return Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
    }

    static void Save(MainWindow window, string file)
    {
        using var frame = window.CaptureRenderedFrame()!;
        frame.Save(Path.Combine(Images, file), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    static async Task Settle(MainWindow window, int frames)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(20);
        }
    }

    /// <summary>Two collections, folders and requests of every method, a Local environment pointing at the test server.</summary>
    static void Generate(string root, int port)
    {
        var ws = WorkspaceStore.Create(root, "Acme Banking");
        var store = new WorkspaceStore(root);
        var payments = store.CreateCollection(ws, "Payments API");
        payments.Description = "Accounts, transfers and statements for the retail banking app.";
        store.Save(payments);

        void Request(Folder parent, string name, string method, string url, string? body = null, params (string, string)[] headers)
        {
            var r = store.CreateRequest(parent, name);
            r.Method = method;
            r.Url = url;
            r.Headers = [.. headers.Select(h => new KeyValue { Key = h.Item1, Value = h.Item2 })];
            if (body is not null) r.Body = new RequestBody { Mode = BodyMode.Json, Raw = body };
            store.Save(r);
        }

        var auth = store.CreateFolder(payments, "Auth");
        Request(auth, "Get token", "POST", "{{base_url}}/oauth/token", """{ "grant_type": "client_credentials" }""");
        var accounts = store.CreateFolder(payments, "Accounts");
        Request(accounts, "List accounts", "GET", "{{base_url}}/accounts?status=active&limit=20");
        Request(accounts, "Get account", "GET", "{{base_url}}/accounts/acc_7f3a91?expand=limits&include=tags", null, ("Accept", "application/json"));
        Request(accounts, "Create account", "POST", "{{base_url}}/accounts", """{ "currency": "EUR" }""");
        Request(accounts, "Update limits", "PATCH", "{{base_url}}/accounts/acc_7f3a91/limits", """{ "daily": 5000 }""");
        Request(accounts, "Close account", "DELETE", "{{base_url}}/accounts/acc_7f3a91");
        var transfers = store.CreateFolder(payments, "Transfers");
        Request(transfers, "Validate transfer", "POST", "{{base_url}}/transfers/validate", """
            {
              "from": "acc_7f3a91",
              "to": "DE89370400440532013000",
              "amount": 250.00,
              "currency": "EUR",
              "reference": "Rent October"
            }
            """, ("Content-Type", "application/json"), ("Idempotency-Key", "{{$guid}}"));
        Request(transfers, "Create transfer", "POST", "{{base_url}}/transfers", """{ "validationId": "trf_20261027_0042" }""");
        Request(transfers, "Transfer status", "GET", "{{base_url}}/transfers/trf_20261027_0042");
        var statements = store.CreateFolder(payments, "Statements");
        Request(statements, "Monthly statement", "GET", "{{base_url}}/accounts/acc_7f3a91/statements/2026-09");

        var notifications = store.CreateCollection(ws, "Notifications");
        notifications.Description = "Push, e-mail and webhook delivery.";
        store.Save(notifications);
        Request(notifications, "Send push", "POST", "{{base_url}}/notify/push", """{ "to": "lina" }""");
        Request(notifications, "List webhooks", "GET", "{{base_url}}/webhooks");
        var identity = store.CreateCollection(ws, "Identity");
        identity.Description = "Customer onboarding and KYC checks.";
        store.Save(identity);
        Request(identity, "Start KYC", "POST", "{{base_url}}/kyc", """{ "customerId": "cus_1" }""");

        var local = store.CreateEnvironment(ws, "Local");
        local.Variables = [new EnvVariable { Key = "base_url", Value = $"http://localhost:{port}/v1" }];
        store.Save(local);
        var staging = store.CreateEnvironment(ws, "Staging");
        staging.Variables = [new EnvVariable { Key = "base_url", Value = "https://staging.acme.example/v1" }];
        store.Save(staging);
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
                var body = Encoding.UTF8.GetBytes(ctx.Request.Url!.AbsolutePath.Contains("transfers", StringComparison.Ordinal) ? TransferJson : AccountJson);
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.Headers["X-Request-Id"] = "req_9d1c2e";
                ctx.Response.Headers["Cache-Control"] = "no-store";
                await Task.Delay(40);
                await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
            }
        });
        return listener;
    }
}
