using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using Microsoft.Data.Sqlite;
using PostFree.Core.Brokers;
using PostFree.Core.Git;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Plugins;
using PostFree.Core.Proxmox;
using PostFree.Core.Sql;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The user guide's screenshots (docs/site/images/user-guide): the real windows rendered headlessly over demo workspaces, light
/// theme, main window 1280 x 800 at scale 1. The demo API, RabbitMQ and Proxmox VE servers answer on loopback or in memory; nothing else is
/// contacted. Run on demand after a visible change (ports 15672 and 47615 must be free, or the shots that need them fail):
/// dotnet test --project tests/PostFree.Avalonia.Tests --filter-class "*DocsScreenshots" -- --explicit only
/// </summary>
[Collection(nameof(DatabasesTests))] // runs alone: the static AppSettings.Current, Ui overrides and plugin state
public sealed class DocsScreenshots
{
    static string Images => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SourceFile())!, "..", "..", "docs", "site", "images", "user-guide"));

    static string SourceFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    static readonly GitAuthor Lina = new("Lina Haddad", "lina@example.com"), Omar = new("Omar Saleh", "omar@example.com");

    // ---- Harness ----

    static async Task Settle(int frames = 12)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(15);
        }
    }

    static async Task Until(Func<bool> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for {what}");
            await Settle(1);
        }
        await Settle();
    }

    static async Task Shot(TopLevel top, string name)
    {
        await Settle();
        using var frame = top.CaptureRenderedFrame()!;
        frame.Save(Path.Combine(Images, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    /// <summary>A modeless window opened with <see cref="Ui.Show"/>.</summary>
    static Window WindowOf<T>() =>
        ((Dictionary<object, Window>)typeof(Ui).GetField("Shown", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Single(p => p.Key is T).Value;

    static void Run(MainViewModel main, string path)
    {
        var command = main.Find(path);
        command.Command!.Execute(command.Parameter);
    }

    /// <summary>Runs <paramref name="body"/> in a fresh main window (built-in layout) over an empty folder that is deleted afterwards.</summary>
    static Task Capture(Func<MainWindow, MainViewModel, string, Task> body, int apiPort = 9) => Sta.Run(async () =>
    {
        Directory.CreateDirectory(Images);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        var root = Path.Combine(Path.GetTempPath(), "pf-docs-" + Guid.NewGuid().ToString("N"));
        var settings = new AppSettings { GitName = Lina.Name, GitEmail = Lina.Email };
        settings.Preferences.Http.Proxy.Mode = "Manual"; // every request goes to the demo API, so the shots can show a readable address
        settings.Preferences.Http.Proxy.Http = $"127.0.0.1:{apiPort}";
        settings.Preferences.Http.Proxy.Https = "127.0.0.1:9";
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1280, Height = 800 };
        Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
        try
        {
            window.Show();
            await Settle();
            window.GetVisualDescendants().OfType<DockShell>().FirstOrDefault()?.ResetLayout(); // an earlier capture's panes
            await body(window, main, root);
            if (main.Workspace is { } ws) await ws.FlushOnExit();
        }
        finally
        {
            Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
            try { window.Close(); await Settle(); }
            finally { (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null); }
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    /// <summary>A loopback HTTP server: <paramref name="answer"/> maps "METHOD /path?query" to a status and a body.</summary>
    static TcpListener Serve(int port, Func<string, string, (int Status, string Body)> answer)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { return; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        var buffer = new byte[65536];
                        var read = await stream.ReadAsync(buffer); // NOTE: one read; the demo requests are small
                        if (read == 0) return;
                        var line = Encoding.ASCII.GetString(buffer, 0, read).Split('\r')[0].Split(' ');
                        var url = line[1].StartsWith('/') ? line[1] : new Uri(line[1]).PathAndQuery; // a proxied request has the whole URL
                        var (status, text) = answer(line[0], url);
                        await Task.Delay(35);
                        var body = Encoding.UTF8.GetBytes(text);
                        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 404 ? "Not Found" : (HttpStatusCode)status)}\r\nContent-Type: application/json; charset=utf-8\r\nX-Request-Id: req_9d1c2e\r\n"
                            + $"Cache-Control: no-store\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
                        await stream.WriteAsync(body);
                    }
                });
            }
        });
        return listener;
    }

    static int PortOf(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    static async Task<RequestTabViewModel> OpenRequest(WorkspaceViewModel ws, string name)
    {
        var item = ws.Workspace.AllItems().OfType<RequestItem>().Single(r => r.Name == name);
        _ = ws.Sidebar.RevealAsync(item);
        ws.Open(item);
        await Settle();
        return Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
    }

    /// <summary>Workspace folders show on the cards: the temp folders of this run become tidy example ones.</summary>
    static void ShowExampleFolders(WorkspacesHomeViewModel home)
    {
        for (var i = 0; i < home.Cards.Count; i++) home.Cards[i] = home.Cards[i] with { Root = "~/workspaces/" + home.Cards[i].Name.ToLowerInvariant().Replace(' ', '-') };
    }

    // ---- The demo API and its workspace ----

    const string Account = """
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

    static (int, string) DemoApi(string method, string url) => url.Split('?')[0] switch
    {
        "/users/1" => (200, """{"id": 1, "name": "Lina Haddad", "username": "lina", "email": "lina@example.com", "address": {"city": "Tripoli", "country": "LY"}, "company": {"name": "Acme"}}"""),
        "/users" => (200, """[{"id": 1, "name": "Lina Haddad"}, {"id": 2, "name": "Omar Saleh"}]"""),
        "/v1/transfers/validate" => (200, """{"valid": true, "transferId": "trf_20261027_0042", "fee": {"amount": 1.5, "currency": "EUR"}, "checks": [{"name": "balance", "passed": true}, {"name": "limits", "passed": true}]}"""),
        "/v1/oauth/token" => (200, """{"access_token": "demo", "expires_in": 3600}"""),
        "/v1/transfers" when method == "POST" => (201, """{"id": "trf_20261027_0042", "status": "pending"}"""),
        "/v1/accounts/acc_0000" => (404, """{"error": "not_found", "message": "No account acc_0000"}"""),
        _ => (200, Account),
    };

    static WorkspaceStore GenerateBanking(string root)
    {
        var ws = WorkspaceStore.Create(root, "Acme Banking");
        var store = new WorkspaceStore(root);
        var payments = store.CreateCollection(ws, "Payments API");
        payments.Description = "Accounts, transfers and statements for the retail banking app.";
        payments.Scripts.PreRequest = "pf.request.headers.upsert({ key: 'X-Client', value: 'docs' });";
        store.Save(payments);

        void Request(Folder parent, string name, string method, string url, Action<RequestItem>? edit = null)
        {
            var r = store.CreateRequest(parent, name);
            (r.Method, r.Url) = (method, url);
            edit?.Invoke(r);
            store.Save(r);
        }

        static RequestBody Json(string raw) => new() { Mode = BodyMode.Json, Raw = raw };
        const string Ok = "pf.test('status is 200', () => pf.response.to.have.status(200));";

        var auth = store.CreateFolder(payments, "Auth");
        Request(auth, "Get token", "POST", "{{base_url}}/oauth/token", r => (r.Body, r.Scripts.Test) = (Json("""{ "grant_type": "client_credentials" }"""), Ok));
        var accounts = store.CreateFolder(payments, "Accounts");
        Request(accounts, "List accounts", "GET", "{{base_url}}/accounts?status=active&limit=20", r => r.Scripts.Test = Ok);
        Request(accounts, "Get account", "GET", "{{base_url}}/accounts/{{account_id}}?expand=limits&include=tags", r =>
        {
            r.Headers = [new() { Key = "Accept", Value = "application/json" }];
            r.Scripts.PreRequest = "console.log('Fetching', pf.request.url.toString());";
            r.Scripts.Test = """
                const account = pf.response.json();

                pf.test('status is 200', () => {
                  pf.response.to.have.status(200);
                });

                pf.test('account is active', () => {
                  pf.expect(account.status).to.equal('active');
                });

                pf.test('currency is USD', () => {
                  pf.expect(account.currency).to.equal('USD');
                });

                pf.environment.set('last_balance', account.balance);
                """;
        });
        Request(accounts, "Unknown account", "GET", "{{base_url}}/accounts/acc_0000", r => r.Scripts.Test = "pf.test('unknown accounts are 404', () => pf.response.to.have.status(404));");
        Request(accounts, "Close account", "DELETE", "{{base_url}}/accounts/{{account_id}}");
        var transfers = store.CreateFolder(payments, "Transfers");
        Request(transfers, "Validate transfer", "POST", "{{base_url}}/transfers/validate", r =>
        {
            r.Headers = [new() { Key = "Idempotency-Key", Value = "{{$guid}}" }];
            r.Body = Json("{\n  \"from\": \"{{account_id}}\",\n  \"to\": \"acc_51c0de\",\n  \"amount\": 250.00,\n  \"currency\": \"EUR\",\n  \"reference\": \"Rent October\"\n}");
            r.Scripts.Test = Ok;
        });
        Request(transfers, "Create transfer", "POST", "{{base_url}}/transfers", r => (r.Body, r.Scripts.Test) = (Json("""{ "validationId": "trf_20261027_0042" }"""), "pf.test('created', () => pf.response.to.have.status(201));"));

        var notifications = store.CreateCollection(ws, "Notifications");
        notifications.Description = "Push, e-mail and webhook delivery.";
        store.Save(notifications);
        Request(notifications, "Send push", "POST", "{{base_url}}/notify/push");
        Request(notifications, "List webhooks", "GET", "{{base_url}}/webhooks");
        var identity = store.CreateCollection(ws, "Identity");
        identity.Description = "Customer onboarding and KYC checks.";
        store.Save(identity);
        Request(identity, "Start KYC", "POST", "{{base_url}}/kyc");

        foreach (var (name, url) in new[] { ("Local", "http://api.acme.example/v1"), ("Staging", "http://staging.acme.example/v1") })
        {
            var e = store.CreateEnvironment(ws, name);
            e.Variables = [new() { Key = "base_url", Value = url }, new() { Key = "account_id", Value = "acc_7f3a91" }, new() { Key = "api_key", Secret = true }];
            store.Save(e);
        }
        return store;
    }

    // ---- The captures ----

    /// <summary>getting-started.md, one shot per step, through the commands a new user runs.</summary>
    [Fact(Explicit = true)]
    public async Task Getting_started()
    {
        using var api = Serve(0, DemoApi);
        await Capture(async (window, main, root) =>
        {
            await Shot(window, "getting-started-welcome");

            WorkspaceStore.Create(root, "My workspace");
            await main.OpenRecentCommand.ExecuteAsync(root);
            var ws = main.Workspace!;
            await Until(() => ws.Git is not null, "the repository");
            ws.OpenHome();
            await Shot(window, "getting-started-workspace");

            async Task Name(TreeItem item, string name)
            {
                var node = ws.FindNode(item)!;
                node.EditName = name;
                node.CommitRenameCommand.Execute(null);
                await Until(() => item.Name == name, "the new name");
            }
            var collection = (await ws.NewCollectionAsync())!;
            await Settle();
            await Name(collection, "Users API");
            var request = (await ws.NewRequestAsync(collection, RequestKind.Http))!;
            await Settle();
            await Name(request, "Get user");
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            tab.Url = "http://api.acme.example/users/1";
            await tab.SendCommand.ExecuteAsync(null);
            tab.SaveCommand.Execute(null);
            await Shot(window, "getting-started-send");

            ws.OpenEnvironments();
            var environments = Assert.IsType<EnvironmentsTabViewModel>(ws.SelectedTab);
            environments.CreateCommand.Execute(null);
            var local = environments.Selected!;
            local.Name = "Local";
            local.Variables.Add(new EnvVarViewModel { Key = "base_url", Value = "http://api.acme.example" });
            environments.SaveCommand.Execute(null);
            await Settle();
            ws.SelectedEnvironment = ws.EnvironmentOptions.Single(e => e.Name == "Local");
            await Shot(window, "getting-started-environment");

            ws.SelectedTab = tab;
            tab.Url = "{{base_url}}/users/1";
            tab.SubTab = RequestTabViewModel.ScriptsTab;
            await Settle();
            tab.Scripts.PostResponse.AddCommand.Execute(null);
            await Settle();
            tab.Scripts.PostResponse.SelectedStep!.Code = "pf.test('status is 200', () => {\n  pf.response.to.have.status(200);\n});\n\npf.test('has a name', () => {\n  pf.expect(pf.response.json()).to.have.property('name');\n});";
            tab.SaveCommand.Execute(null);
            await tab.SendCommand.ExecuteAsync(null);
            tab.Response!.Section = ResponseViewModel.TestsSection;
            await Shot(window, "getting-started-test");

            CollectionRunnerViewModel.Open(ws, collection);
            await Settle();
            var runner = WindowOf<CollectionRunnerViewModel>();
            await ((CollectionRunnerViewModel)runner.DataContext!).RunCommand.ExecuteAsync(null);
            await Shot(runner, "getting-started-run");
            runner.Close();
        }, PortOf(api));
    }

    /// <summary>Workspaces, requests, variables, responses, scripts, the runner, the palette, developer tools, preferences and themes.</summary>
    [Fact(Explicit = true)]
    public async Task Requests_and_the_app()
    {
        using var api = Serve(0, DemoApi);
        await Capture(async (window, main, root) =>
        {
            GenerateBanking(root);
            List<string> others = [];
            foreach (var name in new[] { "Shop Platform", "Internal Tools" })
            {
                var other = root + "-" + name.Replace(" ", "");
                others.Add(other);
                var created = WorkspaceStore.Create(other, name);
                var store = new WorkspaceStore(other);
                store.CreateRequest(store.CreateCollection(created, "Orders"), "List orders");
                store.CreateEnvironment(created, "Local");
            }
            AppSettings.Current!.RecentWorkspaces.AddRange([root, .. others]);
            try
            {
                await main.OpenRecentCommand.ExecuteAsync(root);
                var ws = main.Workspace!;
                await Until(() => ws.Git is not null, "the repository");
                ws.SelectedEnvironment = ws.EnvironmentOptions.Single(e => e.Name == "Local");
                ws.OpenHome();
                await Shot(window, "workspace-home");

                Run(main, "Workspace/All workspaces");
                await Until(() => main.ShowWorkspacesHome && main.WorkspacesHome.Cards.Count == 3, "the workspace cards");
                ShowExampleFolders(main.WorkspacesHome);
                await Shot(window, "workspaces-all");
                main.CloseWorkspacesHomeCommand.Execute(null);
                await ws.CloseTabAsync(ws.SelectedTab!);

                var post = await OpenRequest(ws, "Validate transfer");
                post.SubTab = RequestTabViewModel.BodyTab;
                await post.SendCommand.ExecuteAsync(null);
                await Shot(window, "http-request-body");
                Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
                await Shot(window, "theme-dark");
                Application.Current!.RequestedThemeVariant = ThemeVariant.Light;

                var get = await OpenRequest(ws, "Get account");
                get.SubTab = RequestTabViewModel.ParamsTab;
                await get.SendCommand.ExecuteAsync(null);
                await Shot(window, "http-request-params");
                var response = get.Response!;
                response.BodyView = ResponseViewModel.TreeView;
                await Until(() => response.Tree is not null, "the tree");
                await Shot(window, "response-tree");
                response.BodyView = ResponseViewModel.PrettyView;
                response.ToggleFilterCommand.Execute(null);
                response.FilterText = "$.limits";
                await Until(() => response.IsFiltered, "the filter");
                await Shot(window, "response-filter");
                response.ToggleFilterCommand.Execute(null);

                get.SubTab = RequestTabViewModel.ScriptsTab;
                get.Scripts.PostResponse.SelectedStep = get.Scripts.PostResponse.Steps[0];
                response.Section = ResponseViewModel.TestsSection;
                await Shot(window, "scripts-tests");

                ws.OpenEnvironments();
                var environments = Assert.IsType<EnvironmentsTabViewModel>(ws.SelectedTab);
                environments.Edit(environments.Environments.Single(e => e.Name == "Local"));
                environments.Selected!.Variables.Single(v => v.Key == "api_key").Current = "demo-key-not-real";
                await Shot(window, "variables-environment");
                environments.Selected!.Variables.Single(v => v.Key == "api_key").Current = "";

                // Palettes
                ws.SelectedTab = get;
                main.Palette.Open(PaletteMode.Requests);
                main.Palette.Query = "acc";
                await Until(() => !main.Palette.IsFiltering, "the palette");
                await Shot(window, "quick-open");
                main.Palette.Open(PaletteMode.Commands);
                main.Palette.Query = "env";
                await Until(() => !main.Palette.IsFiltering, "the palette");
                await Shot(window, "command-palette");
                main.Palette.IsOpen = false;

                // Collection runner
                CollectionRunnerViewModel.Open(ws, ws.Workspace.Collections.Single(c => c.Name == "Payments API"));
                await Settle();
                var runner = WindowOf<CollectionRunnerViewModel>();
                await ((CollectionRunnerViewModel)runner.DataContext!).RunCommand.ExecuteAsync(null);
                await Shot(runner, "collection-runner");
                runner.Close();

                // Developer tools: the home, and a token decoded (header {"alg":"none"}, a made-up payload)
                Run(main, "Tools/Developer tools");
                var tools = Assert.IsType<ToolsTabViewModel>(ws.SelectedTab).Tools;
                tools.Mode = ToolsViewModel.HomeMode;
                await Shot(window, "developer-tools");
                static string Part(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                tools.OpenWith($"{Part("""{"alg":"HS256","typ":"JWT"}""")}.{Part("""{"sub":"lina","name":"Lina Haddad","role":"admin","iat":1767225600,"exp":1798761600}""")}.{Part("demo-signature")}");
                await Until(() => tools.Session?.Output.Contains("Lina Haddad", StringComparison.Ordinal) == true, "the decoded token");
                await Shot(window, "developer-tools-jwt");

                // Preferences
                var preferences = new PreferencesWindow { DataContext = new PreferencesViewModel(main, AppSettings.Current!, () => Task.CompletedTask) };
                preferences.Show(window);
                await Shot(preferences, "preferences-general");
                var nav = preferences.FindControl<FANavigationView>("Nav")!;
                nav.SelectedItem = nav.MenuItems.OfType<FANavigationViewItem>().Single(i => Equals(i.Tag, "Themes"));
                await Shot(preferences, "preferences-themes");
                preferences.Close();
            }
            finally
            {
                foreach (var other in others) Directory.Delete(other, recursive: true);
            }
        }, PortOf(api));
    }

    /// <summary>Preferences > General > MCP server, turned on with a made-up token (the page doesn't show it).</summary>
    [Fact(Explicit = true)]
    public Task Mcp_server() => Capture(async (window, main, _) =>
    {
        var settings = AppSettings.Current!;
        (settings.Preferences.McpEnabled, settings.Preferences.McpToken) = (true, "not-a-real-token");
        try
        {
            var preferences = new PreferencesWindow { DataContext = new PreferencesViewModel(main, settings, () => Task.CompletedTask) };
            preferences.Show(window);
            await Settle();
            var title = preferences.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "MCP server");
            var scroll = title.FindAncestorOfType<ScrollViewer>()!;
            scroll.Offset = new Vector(0, title.TranslatePoint(default, (Visual)scroll.Content!)!.Value.Y - 8);
            Assert.Contains(preferences.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.StartsWith("Listening on", StringComparison.Ordinal) == true);
            await Shot(preferences, "mcp-server");
            preferences.Close();
        }
        finally { Mcp.Stop(); }
    });

    /// <summary>The Extensions window with the sample plugin (built by the solution into artifacts/plugins) installed and enabled.</summary>
    [Fact(Explicit = true)]
    public async Task Extensions()
    {
        using var kit = new PluginShellKit();
        await Capture(async (window, main, _) =>
        {
            var package = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SourceFile())!, "..", "..", "artifacts", "plugins", "PostFree.Plugins.Sample-1.0.0.pfplugin"));
            var installed = await new PluginCatalog(kit.Root).InstallAsync(package);
            Assert.True(installed.IsValid, string.Join("; ", installed.Errors));
            await kit.StartAsync();
            var vm = new ExtensionsViewModel();
            await vm.RefreshAsync();
            vm.Selected = vm.Plugins.Single();
            var extensions = new ExtensionsWindow { DataContext = vm };
            extensions.Show(window);
            await Shot(extensions, "extensions");
            extensions.Close();
        });
    }

    /// <summary>The Source Control pane with uncommitted edits, a change's diff and the history graph.</summary>
    [Fact(Explicit = true)]
    public Task Git() => Capture(async (window, main, root) =>
    {
        var store = GenerateBanking(root);
        var git = GitSync.Init(root, Lina);
        git.CommitAll("Add the Payments, Notifications and Identity collections", Lina);
        RequestItem Item(string name) => store.Load().AllItems().OfType<RequestItem>().Single(r => r.Name == name);
        void Commit(string name, Action<RequestItem> edit, string message, GitAuthor author)
        {
            var item = Item(name);
            edit(item);
            store.Save(item);
            git.CommitAll(message, author);
        }
        Commit("List webhooks", r => r.Url += "?limit=50", "Page the webhooks list", Omar);
        git.CreateBranch("statements");
        Commit("List accounts", r => r.Url += "&sort=name", "Sort accounts by name", Omar);
        git.Checkout("main");
        Commit("Send push", r => r.Body = new() { Mode = BodyMode.Json, Raw = """{ "to": "lina" }""" }, "Send push has a body", Lina);

        AppSettings.Current!.Preferences.AutoCommit = false;
        await main.OpenRecentCommand.ExecuteAsync(root);
        var ws = main.Workspace!;
        await Until(() => ws.Git is not null, "the repository");
        void Edit(string name, Action<RequestItem> edit)
        {
            var item = ws.Workspace.AllItems().OfType<RequestItem>().Single(r => r.Name == name);
            edit(item);
            ws.Store.Save(item);
            ws.ItemSaved(item, item.Name, ws);
        }
        Edit("Get account", r => { r.Url = "{{base_url}}/accounts/{{account_id}}?expand=limits"; r.Headers.Add(new() { Key = "X-Trace", Value = "on" }); });
        Edit("Close account", r => r.Description = "Closes an account with no balance.");
        await OpenRequest(ws, "Get account");
        var scm = ws.SourceControl;
        main.TogglePanelCommand.Execute(MainViewModel.SourceControlPanel);
        await Until(() => scm.Files.Count == 2 && scm.Recent.Count >= 3, "the changes");
        scm.CommitMessage = "Trace account reads";
        await Shot(window, "source-control");

        scm.OpenFileCommand.Execute(scm.Files.Single(f => f.Name == "Get account"));
        await Settle(40);
        var changes = WindowOf<ChangesViewModel>();
        await Shot(changes, "git-changes");
        changes.Close();
        ws.ShowGraph();
        await Settle(40);
        var graph = WindowOf<CommitGraphViewModel>();
        var graphVm = (CommitGraphViewModel)graph.DataContext!;
        await Until(() => graphVm.Items.Count >= 4, "the graph");
        graphVm.Selected = graphVm.Items[0];
        await Settle(40);
        await Shot(graph, "git-history");
        graph.Close();
    });

    /// <summary>The SQL client and a diagram over a SQLite file.</summary>
    [Fact(Explicit = true)]
    public Task Databases_and_diagrams() => Capture(async (window, main, root) =>
    {
        WorkspaceStore.Create(root, "Shop Platform");
        var file = Path.Combine(root, "data", "shop.db");
        SqliteEngine.CreateFile(file);
        using (var c = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                create table customers (id integer primary key, name text not null, email text not null unique, country text);
                create table addresses (id integer primary key, customer_id integer not null references customers(id), city text, postcode text);
                create table orders (id integer primary key, customer_id integer not null references customers(id), address_id integer references addresses(id), status text, total real, created_at text);
                create table categories (id integer primary key, name text not null, parent_id integer references categories(id));
                create table products (id integer primary key, category_id integer not null references categories(id), sku text not null unique, name text not null, price real);
                create table order_lines (id integer primary key, order_id integer not null references orders(id), product_id integer not null references products(id), qty integer not null);
                create table payments (id integer primary key, order_id integer not null unique references orders(id), method text, paid_at text);
                insert into customers (name, email, country) values ('Lina Haddad', 'lina@example.com', 'LY'), ('Omar Saleh', 'omar@example.com', 'LY'), ('Marta Weiss', 'marta@example.com', 'DE'),
                  ('Jules Martin', 'jules@example.com', 'FR'), ('Ana Costa', 'ana@example.com', 'PT');
                with recursive n(i) as (select 1 union all select i + 1 from n where i < 240)
                insert into orders (customer_id, status, total, created_at)
                select 1 + i % 5, case i % 3 when 0 then 'shipped' when 1 then 'pending' else 'cancelled' end, round(20 + (i * 37 % 480) + 0.45, 2), datetime('2026-01-01', '+' || (i * 7) || ' hours') from n;
                """;
            cmd.ExecuteNonQuery();
        }
        var store = new WorkspaceStore(root);
        var group = new DbGroup { Name = "Local" };
        store.Save(group, store.DatabasesPath);
        store.Save(new DbConnectionModel { Name = "shop", Engine = DbEngine.Sqlite, File = "data/shop.db" }, group.Path);
        await main.OpenRecentCommand.ExecuteAsync(root);
        var ws = main.Workspace!;
        await ws.Databases.WhenIdle;
        Run(main, "View/Panels/Databases");
        var db = ws.Databases;
        await db.ToggleCommand.ExecuteAsync(db.Rows.Single(r => r.Kind == DbNodeKind.Connection));
        await db.ToggleCommand.ExecuteAsync(db.Rows.First(r => r.Kind == DbNodeKind.Folder));

        var tab = ws.OpenSqlQuery(db.Connections.Single(), null, null);
        await Until(() => tab.Schema is not null, "the schema");
        tab.Sql = "select o.id, c.name, c.country, o.status, o.total, o.created_at\nfrom orders o\njoin customers c on c.id = o.customer_id\nwhere o.total > 100\norder by o.total desc;";
        await tab.RunAllCommand.ExecuteAsync(null);
        await Shot(window, "databases-query");
        ws.OpenTableData(db.Connections.Single(), null, new DbObject(DbObjectKind.Table, "orders", "main"));
        await Settle(30);
        await Shot(window, "databases-table");

        await db.OpenDiagramCommand.ExecuteAsync(db.Rows.Single(r => r.Kind == DbNodeKind.Connection));
        var erd = Assert.IsType<ErdTabViewModel>(ws.SelectedTab);
        await Until(() => erd.Scene is { Nodes.Count: 7 }, "the diagram");
        await Settle(30);
        await Shot(window, "erd");
    });

    /// <summary>The Remote hosts pane and table. Reachability is set, not probed: the addresses are examples.</summary>
    [Fact(Explicit = true)]
    public Task Remote_hosts() => Capture(async (window, main, root) =>
    {
        WorkspaceStore.Create(root, "Shop Platform");
        var store = new WorkspaceStore(root);
        HostGroup production = new() { Name = "Production", Seq = 0 }, staging = new() { Name = "Staging", Seq = 1 };
        store.Save(production, store.HostsPath);
        store.Save(staging, store.HostsPath);
        HostModel bastion = new() { Name = "bastion", Address = "bastion.shop.example", User = "deploy", Auth = SshAuthKind.PrivateKey, KeyPath = "~/.ssh/id_ed25519", Labels = ["gateway"], Environment = "prod", Os = HostOs.Linux };
        store.Save(bastion, production.Path);
        for (var i = 1; i <= 3; i++)
            store.Save(new HostModel { Name = $"web{i}", Address = $"web{i}.shop.example", User = "deploy", Labels = ["web", "nginx"], Environment = "prod", Os = HostOs.Linux, Seq = i,
                Description = "Storefront", Tunnels = i == 1 ? [new() { Name = "metrics", BindPort = 9090, TargetHost = "127.0.0.1", TargetPort = 9090 }] : [] }, production.Path);
        store.Save(new HostModel { Name = "db1", Address = "db1.shop.example", User = "postgres", Labels = ["db"], Environment = "prod", Os = HostOs.Linux, Seq = 4 }, production.Path);
        store.Save(new HostModel { Name = "stage-web", Address = "web.staging.shop.example", User = "deploy", Labels = ["web"], Environment = "staging", Os = HostOs.Linux }, staging.Path);
        store.Save(new HostModel { Name = "build-win", Address = "build.staging.shop.example", User = "builder", Labels = ["ci"], Environment = "staging", Os = HostOs.Windows, Protocols = new() { Rdp = new() }, Seq = 1 }, staging.Path);

        await main.OpenRecentCommand.ExecuteAsync(root);
        var hosts = main.Workspace!.Hosts;
        await hosts.WhenIdle;
        Assert.Equal(7, hosts.Hosts.Count); // read before the pane shows, so every host has its result and none is probed
        var setReach = typeof(HostsViewModel).GetMethod("SetReach", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var h in hosts.Hosts) setReach.Invoke(hosts, [h.Id, h.Name == "stage-web" ? ReachState.Down : ReachState.Up, $"{h.Address}:{h.SshPort}", DateTime.UtcNow]);
        main.TogglePanelCommand.Execute(MainViewModel.HostsPanel);
        hosts.OpenTableTab();
        await Settle();
        var pane = window.GetVisualDescendants().OfType<HostsPaneView>().Single(v => v.IsEffectivelyVisible);
        Assert.NotNull(pane);
        await Shot(window, "remote-hosts");

        Ui.ShowDialogOverride = async dialog =>
        {
            dialog.Show(window);
            await Shot(dialog, "remote-hosts-new");
            dialog.Close();
            return false;
        };
        var web = hosts.Hosts.Single(h => h.Name == "web1");
        await hosts.EditHostAsync(web, web.Group);
        Ui.ShowDialogOverride = null;
    });

    /// <summary>The Proxmox VE pane and a guest's details over the tests' in-memory cluster.</summary>
    [Fact(Explicit = true)]
    public Task Proxmox() => Capture(async (window, main, _) =>
    {
        var (root, _) = ProxmoxTests.Workspace();
        try
        {
            await main.OpenRecentCommand.ExecuteAsync(root);
            var ws = main.Workspace!;
            var pve = ws.Proxmox;
            await pve.WhenIdle;
            var api = ProxmoxTests.Cluster();
            api.Guests.AddRange([ProxmoxTests.FakePve.Guest(103, "cache", "lxc", tags: "prod"), ProxmoxTests.FakePve.Guest(104, "ci-runner", cpu: 0.62)]);
            pve.ClientFactory = t => new PveClient(t, api);
            var connection = pve.Connections.Single();
            pve.SetSecret(connection, "not-a-real-secret");
            await pve.PollAsync(pve.Session(connection.Id)!);
            main.TogglePanelCommand.Execute(MainViewModel.ProxmoxPanel);
            await Settle();
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "web"));
            var guest = Assert.IsType<PveGuestTabViewModel>(ws.SelectedTab);
            await guest.RefreshCommand.ExecuteAsync(null);
            await Shot(window, "proxmox-guest");
            pve.OpenNetworkMapCommand.Execute(pve.Rows.Single(r => r.Name == "server"));
            var map = Assert.IsType<PveTopologyTabViewModel>(ws.SelectedTab);
            await map.RefreshCommand.ExecuteAsync(null);
            await Shot(window, "proxmox-network");
            await ws.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    /// <summary>A broker's overview, queues and topology over a stand-in for the management API (no RabbitMQ or Docker needed).</summary>
    [Fact(Explicit = true)]
    public async Task Message_brokers()
    {
        using var api = Serve(15672, Rabbit);
        await Capture(async (window, main, root) =>
        {
            WorkspaceStore.Create(root, "Shop Platform");
            var broker = new BrokerModel { Name = "shop-bus", ApiUrl = "http://localhost:15672", Username = "demo" };
            new WorkspaceStore(root).Save(broker);
            var state = LocalState.Load(root);
            state.Set(broker.Id, "password", "demo", secret: true);
            state.Save();
            await main.OpenRecentCommand.ExecuteAsync(root);
            var ws = main.Workspace!;
            await ws.Brokers.WhenIdle;
            main.TogglePanelCommand.Execute(MainViewModel.BrokersPanel);
            var tab = ws.OpenBroker(ws.Brokers.Brokers.Single());
            await Until(() => tab.Totals.Count > 0 && tab.Charts.Count > 0 && tab.Health.Count > 0, "the overview");
            await Shot(window, "message-brokers-overview");
            tab.SubTab = (int)BrokerPage.Queues;
            await Until(() => tab.Queues.RowCount == 7, "the queues");
            await Shot(window, "message-brokers-queues");
            tab.SubTab = (int)BrokerPage.Topology;
            await Until(() => tab.Topology.Nodes.Count == 10, "the map");
            await Shot(window, "message-brokers-topology");
        });
    }

    /// <summary>The management API's answers for a small shop: two topic-style flows, one queue backing up a little.</summary>
    static (int, string) Rabbit(string method, string url)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        static string N(double d) => d.ToString("0.##", CultureInfo.InvariantCulture);
        // Newest first on the wire; a rate's samples are the running count.
        string Counter(string name, double rate)
        {
            double total = 100_000;
            List<string> samples = [];
            for (var i = 0; i <= 60; i++)
            {
                samples.Insert(0, $$"""{"sample":{{N(total)}},"timestamp":{{now - (60 - i) * 10_000}} }""");
                total += 10 * rate * (1 + 0.35 * Math.Sin(i / 6.0));
            }
            return $"\"{name}\":{N(total)},\"{name}_details\":{{\"rate\":{N(rate)},\"samples\":[{string.Join(',', samples)}]}}";
        }
        string Length(string name, double value, int points = 60) =>
            $"\"{name}\":{N(value)},\"{name}_details\":{{\"rate\":0,\"samples\":[{string.Join(',', Enumerable.Range(0, points + 1).Select(i => $$"""{"sample":{{Math.Round(value * (1 - 0.3 * Math.Sin(i / 7.0)))}},"timestamp":{{now - i * 600_000 / points}} }"""))}]}}";
        string Queue(string name, string type, int ready, int consumers, double rate) =>
            $$"""{"name":"{{name}}","vhost":"/","type":"{{type}}","durable":true,"auto_delete":false,"exclusive":false,"arguments":{},"state":"running","node":"rabbit@shop","consumers":{{consumers}},"memory":{{180_000 + ready * 900}},"messages_ready":{{ready}},"messages_unacknowledged":{{consumers * 2}},{{Length("messages", ready + consumers * 2, 10)}},"message_stats":{"publish_details":{"rate":{{N(rate)}} },"deliver_get_details":{"rate":{{N(rate * 0.98)}} },"ack_details":{"rate":{{N(rate * 0.97)}} } } }""";
        string[] queues =
        [
            Queue("audit", "stream", 18_420, 1, 24), Queue("email", "classic", 12, 2, 8.2), Queue("orders.created", "quorum", 41, 3, 15.6), Queue("orders.shipped", "quorum", 7, 2, 8.2),
            Queue("payments.capture", "quorum", 3, 2, 6.4), Queue("payments.refund", "quorum", 0, 1, 0.6), Queue("sms", "classic", 5, 1, 8.2),
        ];
        static string Exchange(string name, string type, double rate) =>
            $$"""{"name":"{{name}}","vhost":"/","type":"{{type}}","durable":true,"auto_delete":false,"internal":false,"arguments":{},"message_stats":{"publish_in_details":{"rate":{{N(rate)}} },"publish_out_details":{"rate":{{N(rate * 1.4)}} } } }""";
        string[] exchanges = [Exchange("orders", "topic", 24), Exchange("payments", "direct", 7), Exchange("notifications", "fanout", 8.2)];
        static string Binding(string from, string to, string key, string kind = "queue") => $$"""{"source":"{{from}}","vhost":"/","destination":"{{to}}","destination_type":"{{kind}}","routing_key":"{{key}}","properties_key":"{{key}}","arguments":{} }""";
        static string List(string[] items) => $"[{string.Join(',', items)}]";
        static string Page(string[] items) => $$"""{"items":{{List(items)}},"total_count":{{items.Length}},"filtered_count":{{items.Length}},"item_count":{{items.Length}},"page":1,"page_count":1,"page_size":100}""";

        var path = url.Split('?')[0]["/api/".Length..].Replace("/%2F", "", StringComparison.OrdinalIgnoreCase);
        var paged = url.Contains("page=", StringComparison.Ordinal);
        if (path.StartsWith("health/checks", StringComparison.Ordinal)) return (200, """{"status":"ok"}""");
        return path switch
        {
            "overview" => (200, $$"""
                {"cluster_name":"shop-bus","rabbitmq_version":"4.1.2","erlang_version":"27.3","node":"rabbit@shop","rates_mode":"basic",
                 "object_totals":{"connections":6,"channels":14,"exchanges":10,"queues":7,"consumers":12},
                 "queue_totals":{ {{Length("messages", 512)}},{{Length("messages_ready", 488)}},{{Length("messages_unacknowledged", 24)}} },
                 "message_stats":{ {{Counter("publish", 31)}},{{Counter("deliver_get", 29.5)}},{{Counter("ack", 29)}},{{Counter("confirm", 31)}} },
                 "listeners":[{"node":"rabbit@shop","protocol":"amqp","ip_address":"::","port":5672}],
                 "contexts":[{"node":"rabbit@shop","description":"RabbitMQ Management","path":"/","port":15672,"ssl":false}]}
                """),
            "nodes" => (200, """[{"name":"rabbit@shop","type":"disc","running":true,"mem_used":214748364,"mem_limit":3435973836,"mem_alarm":false,"disk_free":68719476736,"disk_free_limit":50000000,"disk_free_alarm":false,"fd_used":92,"fd_total":32768,"sockets_used":6,"sockets_total":29401,"proc_used":618,"proc_total":1048576,"uptime":791400000,"processors":4,"rates_mode":"basic","partitions":[]}]"""),
            "whoami" => (200, """{"name":"demo","tags":["monitoring"]}"""),
            "vhosts" => (200, """[{"name":"/"}]"""),
            "queues" => (200, paged ? Page(queues) : List(queues)),
            "exchanges" => (200, paged ? Page(exchanges) : List(exchanges)),
            "bindings" => (200, List([Binding("orders", "orders.created", "orders.created"), Binding("orders", "orders.shipped", "orders.shipped"), Binding("orders", "audit", "#"),
                Binding("orders", "notifications", "orders.shipped", "exchange"), Binding("notifications", "email", ""), Binding("notifications", "sms", ""),
                Binding("payments", "payments.capture", "capture"), Binding("payments", "payments.refund", "refund"), Binding("payments", "audit", "capture")])),
            _ => (200, paged ? Page([]) : "[]"),
        };
    }
}
