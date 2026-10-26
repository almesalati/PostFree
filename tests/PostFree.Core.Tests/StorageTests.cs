using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

public sealed class StorageTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Tree_round_trips_through_disk_including_rename_and_move()
    {
        var ws = WorkspaceStore.Create(_root, "Test");
        var store = new WorkspaceStore(_root);
        var col = store.CreateCollection(ws, "Users: API");
        col.Variables.Add(new KeyValue { Key = "base", Value = "http://x" });
        store.Save(col);
        var admin = store.CreateFolder(col, "Admin");
        var get = store.CreateRequest(col, "Get user");
        get.Url = "{{base}}/users/1";
        store.Save(get);
        store.CreateRequest(admin, "Delete user");
        store.Rename(admin, "Admins");
        store.Move(get, admin);

        var loaded = store.Load();
        var lc = Assert.Single(loaded.Collections);
        Assert.Equal("Users: API", lc.Name);
        Assert.Equal("Users_ API", Path.GetFileName(lc.Path));
        var la = Assert.Single(lc.Folders);
        Assert.Equal("Admins", la.Name);
        Assert.Equal(["Delete user", "Get user"], la.Requests.Select(r => r.Name));
        Assert.Same(la, la.Requests[1].Parent);
        Assert.Throws<InvalidOperationException>(() => store.Move(la, la));
    }

    [Fact]
    public void Variables_resolve_narrowest_scope_first_and_auth_inherits()
    {
        var ws = WorkspaceStore.Create(_root, "Test");
        var store = new WorkspaceStore(_root);
        var col = store.CreateCollection(ws, "C");
        col.Auth = new AuthConfig { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = "{{tok}}" } };
        col.Variables.Add(new KeyValue { Key = "host", Value = "col" });
        var req = store.CreateRequest(store.CreateFolder(col, "F"), "R");
        ws.Info.Globals.Add(new KeyValue { Key = "host", Value = "global" });
        ws.Info.Globals.Add(new KeyValue { Key = "tok", Value = "g-{{host}}" });
        var env = new EnvironmentModel { Variables = { new EnvVariable { Key = "host", Value = "env" } } };

        var vars = VariableContext.For(ws, req, env, new Dictionary<string, string> { ["host"] = "current" });
        Assert.Equal("current/x/{{missing}}", vars.Resolve("{{host}}/x/{{missing}}"));
        Assert.Equal("g-current", vars.Resolve(req.EffectiveAuth().Get(AuthKeys.Token)));
        Assert.Matches("^[0-9a-f-]{36}$", vars.Resolve("{{$guid}}"));
    }
}
