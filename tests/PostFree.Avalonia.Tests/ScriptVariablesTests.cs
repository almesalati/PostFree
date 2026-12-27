using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

public sealed class ScriptVariablesTests
{
    [Fact]
    public Task Script_set_environment_globals_and_collection_variables_persist_after_a_send() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-scriptvars-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Vars");
            var store = new WorkspaceStore(root);
            var env = store.CreateEnvironment(created, "Dev");
            var request = store.CreateRequest(store.CreateCollection(created, "C"), "R");
            request.Url = "http://127.0.0.1:1/";
            request.Scripts.PreRequest = """
                pf.environment.set("token", "abc");
                pf.globals.set("g", "1");
                pf.collectionVariables.set("c", "2");
                """;
            store.Save(request);
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            ws.SelectedEnvironment = ws.EnvironmentOptions.Single(e => e.Id == env.Id);
            ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().Single());
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);

            await tab.SendCoreAsync(null);

            Assert.Equal("abc", ws.State.CurrentValues(env.Id)["token"]);
            ws.State.Flush();
            Assert.Equal("abc", LocalState.Load(root).CurrentValues(env.Id)["token"]);
            var next = ws.CreateVariableContext(ws.Workspace.AllItems().OfType<RequestItem>().Single());
            Assert.Equal("abc", next.Get("token"));
            Assert.Equal("1", next.Get("g"));
            Assert.Equal("2", next.Get("c"));
            // Visible: the peek lists the script-only key, and the console says what was set where.
            Assert.Contains(vm.PeekEnvironment(), r => r is { Key: "token", Value: "abc" });
            var line = ws.Console.Visible.Last().Text;
            Assert.Contains("Environment \"Dev\": token = abc", line);
            Assert.Contains("Globals: g = 1", line);

            // No environment selected: pf.environment.set still lands somewhere a later request can read.
            ws.SelectedEnvironment = ws.EnvironmentOptions[0];
            await tab.SendCoreAsync(null);
            next = ws.CreateVariableContext(ws.Workspace.AllItems().OfType<RequestItem>().Single());
            Assert.Equal("abc", next.Get("token"));
            Assert.Contains(vm.PeekEnvironment(), r => r is { Key: "token", Value: "abc" });
            await ws.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    });

    [Fact]
    public Task Post_response_environment_set_reaches_the_environment_editor_survives_its_save_and_can_update_initial_values() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-scriptvars-" + Guid.NewGuid().ToString("N"));
        var port = FreePort();
        using var listener = new System.Net.HttpListener { Prefixes = { $"http://localhost:{port}/" } };
        listener.Start();
        var sent = 0;
        var server = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                System.Net.HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (Exception ex) when (ex is System.Net.HttpListenerException or ObjectDisposedException) { return; }
                var body = System.Text.Encoding.UTF8.GetBytes($$"""{"token":"fresh{{++sent}}"}""");
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
            }
        });
        try
        {
            var created = WorkspaceStore.Create(root, "Vars");
            var store = new WorkspaceStore(root);
            var env = store.CreateEnvironment(created, "Dev");
            env.Variables = [new EnvVariable { Key = "token", Value = "old" }];
            store.Save(env);
            var request = store.CreateRequest(store.CreateCollection(created, "C"), "R");
            request.Url = $"http://localhost:{port}/";
            request.Scripts.Test = """pf.environment.set("token", pf.response.json().token);""";
            store.Save(request);
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            ws.SelectedEnvironment = ws.EnvironmentOptions.Single(e => e.Id == env.Id);
            ws.OpenEnvironments();
            var envs = Assert.IsType<EnvironmentsTabViewModel>(ws.SelectedTab);
            ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().Single());
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);

            var result = await tab.SendCoreAsync(null);

            Assert.Null(result!.Error);
            Assert.Equal("fresh1", ws.State.CurrentValues(env.Id)["token"]);
            Assert.Equal("fresh1", ws.CreateVariableContext(ws.Workspace.AllItems().OfType<RequestItem>().Single()).Get("token"));
            Assert.False(envs.IsDirty);
            Assert.Equal("fresh1", envs.Selected!.Variables.Single(v => v.Key == "token").Current);

            // Edits pending in the editor: the script value still shows, and saving the editor keeps it.
            envs.Selected!.Variables.Add(new EnvVarViewModel { Key = "other", Current = "mine" });
            Assert.True(envs.IsDirty);
            await tab.SendCoreAsync(null);
            Assert.Equal("fresh2", envs.Selected!.Variables.Single(v => v.Key == "token").Current);
            envs.Save();
            Assert.Equal("fresh2", ws.State.CurrentValues(env.Id)["token"]);
            Assert.Equal("mine", ws.State.CurrentValues(env.Id)["other"]);
            Assert.Equal("old", LoadEnv().Variables.Single(v => v.Key == "token").Value); // initial value untouched by default

            // Preferences → Scripting "Scripts update initial values": the shared file gets the value, new keys too.
            ws.Engine.ScriptOptions = ws.Engine.ScriptOptions with { PersistToInitialValues = true };
            tab.Scripts.PostResponse.Steps[0].Code += "\npf.environment.set('added', 'x');";
            await tab.SendCoreAsync(null);
            var saved = LoadEnv();
            Assert.Equal("fresh3", saved.Variables.Single(v => v.Key == "token").Value);
            Assert.Equal("x", saved.Variables.Single(v => v.Key == "added").Value);
            Assert.Equal("fresh3", envs.Selected!.Variables.Single(v => v.Key == "token").Value);
            await ws.FlushOnExit();

            EnvironmentModel LoadEnv() => new WorkspaceStore(root).Load().Environments.Single(e => e.Id == env.Id);
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    });

    static int FreePort()
    {
        using var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        return ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
    }
}
