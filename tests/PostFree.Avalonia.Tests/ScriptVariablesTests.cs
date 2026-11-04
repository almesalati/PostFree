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
                pm.environment.set("token", "abc");
                pm.globals.set("g", "1");
                pm.collectionVariables.set("c", "2");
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

            // No environment selected: pm.environment.set still lands somewhere a later request can read.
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
}
