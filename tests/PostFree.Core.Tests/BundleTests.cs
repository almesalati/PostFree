using System.IO.Compression;
using PostFree.Core.Brokers;
using PostFree.Core.Model;
using PostFree.Core.Sql;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>PostFree bundles: workspace files in a zip, imported by id into another workspace (added, kept or replaced, placed by folder id).</summary>
public sealed class BundleTests : IDisposable
{
    readonly string _a = Path.Combine(Path.GetTempPath(), "pf-bundle-a-" + Guid.NewGuid().ToString("N"));
    readonly string _b = Path.Combine(Path.GetTempPath(), "pf-bundle-b-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        foreach (var dir in new[] { _a, _b })
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
    }

    [Fact]
    public void A_bundle_round_trips_and_imports_by_id()
    {
        var ws = WorkspaceStore.Create(_a, "A");
        var a = new WorkspaceStore(_a);
        var shop = a.CreateCollection(ws, "Shop");
        var orders = a.CreateFolder(shop, "Orders");
        var list = a.CreateRequest(orders, "List orders");
        a.CreateEnvironment(ws, "Dev", "local");
        var group = new DbGroup { Name = "Prod" };
        a.Save(group, a.DatabasesPath);
        a.Save(new DbConnectionModel { Name = "orders-db", Host = "db" }, group.Path);
        a.Save(new BrokerModel { Name = "bus" });
        a.Save(new HostModel { Name = "web1", Address = "10.0.0.5" }, a.HostsPath);
        a.Save(new HostSnippet { Name = "Uptime", Command = "uptime", Folder = "ops" });
        a.SaveScript("reports/daily.sql", "select 1;\n");
        var state = Http.LocalState.Load(_a);
        state.Set(Guid.NewGuid(), "password", "s3cret", secret: true);
        state.Save();

        var zip = new MemoryStream();
        var count = a.WriteBundle([Path.Combine(_a, "collections"), Path.Combine(_a, "environments"), a.DatabasesPath, a.BrokersPath, a.HostsPath, a.ScriptsPath], zip);
        using (var read = new ZipArchive(new MemoryStream(zip.ToArray())))
        {
            Assert.Equal(count + 1, read.Entries.Count); // + the manifest
            Assert.DoesNotContain(read.Entries, e => e.FullName.StartsWith(".postfree", StringComparison.Ordinal));
            Assert.Contains(read.Entries, e => e.FullName == "collections/Shop/Orders/List orders.req.json");
        }
        Assert.Throws<ArgumentException>(() => a.WriteBundle([a.LocalPath], new MemoryStream()));

        // Into an empty workspace: everything lands, and loads.
        WorkspaceStore.Create(_b, "B");
        var b = new WorkspaceStore(_b);
        var first = b.ImportBundle(new MemoryStream(zip.ToArray()), replace: false);
        Assert.Equal((count, 0, 0), (first.Added, first.Replaced, first.Skipped));
        var loaded = b.Load();
        Assert.Equal("List orders", loaded.Collections.Single().Folders.Single().Requests.Single().Name);
        Assert.Equal("local", loaded.Environments.Single().Folder);
        Assert.Equal("orders-db", b.LoadDatabases().AllConnections().Single().Name);
        Assert.Equal(["bus"], b.LoadBrokers().Brokers.Select(x => x.Name));
        Assert.Equal(("web1", "ops"), (b.LoadHosts().AllHosts().Single().Name, b.LoadHosts().Snippets.Single().Folder));
        Assert.True(File.Exists(b.ScriptFullPath("reports/daily.sql")));

        // Again: everything is here already, so it's kept; with replace, this workspace's edit goes.
        var request = loaded.Collections.Single().Folders.Single().Requests.Single();
        request.Url = "https://edited";
        b.Save(request);
        Assert.Equal((0, 0, count), Counts(b.ImportBundle(new MemoryStream(zip.ToArray()), replace: false)));
        Assert.Equal("https://edited", b.Load().Collections.Single().Folders.Single().Requests.Single().Url);
        Assert.Equal((0, count, 0), Counts(b.ImportBundle(new MemoryStream(zip.ToArray()), replace: true)));
        Assert.Equal("", b.Load().Collections.Single().Folders.Single().Requests.Single().Url);

        // A new request in a folder that is renamed here goes into the renamed folder (matched by its id).
        var here = b.Load();
        b.Rename(here.Collections.Single().Folders.Single(), "Sales orders");
        a.CreateRequest(orders, "Cancel order");
        var second = new MemoryStream();
        a.WriteBundle([Path.Combine(_a, "collections")], second);
        Assert.Equal(1, b.ImportBundle(new MemoryStream(second.ToArray()), replace: false).Added);
        Assert.True(File.Exists(Path.Combine(_b, "collections", "Shop", "Sales orders", "Cancel order.req.json")));
        Assert.False(Directory.Exists(Path.Combine(_b, "collections", "Shop", "Orders")));
    }

    [Fact]
    public void A_bundle_entry_outside_the_item_folders_is_refused()
    {
        WorkspaceStore.Create(_b, "B");
        var zip = new MemoryStream();
        using (var w = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            w.CreateEntry(WorkspaceStore.BundleManifest);
            w.CreateEntry("collections/../../evil.txt");
        }
        Assert.Throws<InvalidDataException>(() => new WorkspaceStore(_b).ImportBundle(new MemoryStream(zip.ToArray()), replace: true));
        Assert.Throws<InvalidDataException>(() => new WorkspaceStore(_b).ImportBundle(new MemoryStream(new byte[] { 1, 2, 3 }), replace: true));
    }

    static (int, int, int) Counts(BundleImportResult r) => (r.Added, r.Replaced, r.Skipped);
}
