using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>Missing and unused variables: per request with what resolves for it; scripts, values and other panes count as uses.</summary>
public sealed class VariableUsageTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-varuse-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void Missing_and_unused_variables_are_found()
    {
        var ws = WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        ws.Info.Globals.Add(new KeyValue { Key = "unusedGlobal", Value = "x" });
        var shop = store.CreateCollection(ws, "Shop");
        shop.Variables.AddRange([new KeyValue { Key = "api", Value = "{{baseUrl}}/v1" }, new KeyValue { Key = "colOld", Value = "1" }]);
        var get = store.CreateRequest(shop, "Get");
        get.Url = "{{api}}/orders/{{orderId}}?t={{$timestamp}}";
        get.Scripts.PreRequest = "pf.environment.set(\"orderId\", 42); pf.environment.get('fromScript');";
        var post = store.CreateRequest(shop, "Post");
        post.Url = "{{api}}/orders?k={{missingKey}}";
        var dev = store.CreateEnvironment(ws, "Dev");
        dev.Variables.AddRange([new EnvVariable { Key = "baseUrl", Value = "https://dev" }, new EnvVariable { Key = "old", Value = "1" },
            new EnvVariable { Key = "fromScript", Value = "" }, new EnvVariable { Key = "dbHost", Value = "db" }]);
        var group = new Core.Sql.DbGroup { Name = "g" };
        store.Save(group, store.DatabasesPath);
        store.Save(new Core.Sql.DbConnectionModel { Name = "c", Host = "{{dbHost}}" }, group.Path);

        var report = VariableUsage.Analyze(ws, dev, null);

        Assert.Equal(["missingKey", "orderId"], report.Missing.Select(m => m.Name)); // api via the collection, baseUrl via the environment; $timestamp is dynamic
        Assert.Equal(("Post", false), (report.Missing[0].UsedIn.Single().Name, report.Missing[0].MaybeSetByScript));
        Assert.True(report.Missing[1].MaybeSetByScript); // a script sets it
        Assert.Equal([("old", "Environment Dev"), ("unusedGlobal", "Globals"), ("colOld", "Collection Shop")],
            report.Unused.Select(u => (u.Name, u.Scope))); // baseUrl: in api's value; fromScript: in a script; dbHost: a connection
    }
}
