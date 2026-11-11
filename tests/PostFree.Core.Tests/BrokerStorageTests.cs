using PostFree.Core.Brokers;
using PostFree.Core.Http;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>The message brokers' workspace files: pinned format, renames, notices, the password only in local state, and how a broker resolves.</summary>
public sealed class BrokerStorageTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-brokers-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void Files_are_pinned_lf_and_round_trip()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var broker = new BrokerModel
        {
            Id = Guid.Parse("11111111-2222-3333-4444-555555555555"), Name = "orders-bus", ApiUrl = "https://{{rabbitHost}}:15671", AmqpUrl = "amqps://{{rabbitHost}}:5671",
            Username = "ops", Vhost = "orders", CaCertificate = "certs/ca.pem",
        };
        store.Save(broker);

        Assert.Equal(Path.Combine(_root, "brokers", "orders-bus.broker.json"), broker.Path);
        Assert.Equal("""
            {
              "id": "11111111-2222-3333-4444-555555555555",
              "name": "orders-bus",
              "apiUrl": "https://{{rabbitHost}}:15671",
              "amqpUrl": "amqps://{{rabbitHost}}:5671",
              "username": "ops",
              "vhost": "orders",
              "tlsSkipVerify": false,
              "caCertificate": "certs/ca.pem",
              "seq": 0
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(broker.Path));

        var list = store.LoadBrokers();
        Assert.Empty(list.Notices);
        var read = Assert.Single(list.Brokers);
        Assert.Equal((broker.Id, "orders-bus", "ops", broker.Path), (read.Id, read.Name, read.Username, read.Path));

        read.Name = "bus";
        store.Save(read); // a rename moves the file
        Assert.Equal(["bus.broker.json"], Directory.GetFiles(store.BrokersPath).Select(Path.GetFileName));
        Assert.True(store.IsBrokersPath(read.Path));
        Assert.False(store.IsBrokersPath(store.BrokersPath));
        store.DeleteBroker(read.Path);
        Assert.Empty(store.LoadBrokers().Brokers);
    }

    [Fact]
    public void Groups_nest_move_with_their_brokers_and_are_pinned()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var prod = new BrokerGroup { Id = Guid.Parse("aaaaaaaa-2222-3333-4444-555555555555"), Name = "Production" };
        store.Save(prod, store.BrokersPath);
        var eu = new BrokerGroup { Name = "EU" };
        store.Save(eu, prod.Path);
        var bus = new BrokerModel { Name = "orders-bus" };
        store.Save(bus, eu.Path);
        store.Save(new BrokerModel { Name = "lab", Seq = 1 });

        Assert.Equal("""
            {
              "id": "aaaaaaaa-2222-3333-4444-555555555555",
              "name": "Production",
              "seq": 0
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(Path.Combine(prod.Path, WorkspaceStore.GroupFile)));
        var list = store.LoadBrokers();
        Assert.Empty(list.Notices);
        Assert.Equal(["orders-bus", "lab"], list.Brokers.Select(b => b.Name)); // groups first, depth-first
        Assert.Equal(["Production", "EU"], list.AllGroups().Select(g => g.Name));
        var read = list.Find(bus.Id)!;
        Assert.Equal(("EU", "Production"), (read.Group!.Name, read.Group.Parent!.Name));

        // An edit keeps the broker where it is; a group moves with everything in it.
        read.Username = "ops";
        store.Save(read);
        Assert.Equal(Path.Combine(eu.Path, "orders-bus.broker.json"), read.Path);
        var euRead = list.AllGroups().Single(g => g.Name == "EU");
        store.Save(euRead, store.BrokersPath);
        Assert.True(File.Exists(Path.Combine(store.BrokersPath, "EU", "orders-bus.broker.json")));
        Assert.Equal(["EU", "Production"], store.LoadBrokers().Root.Groups.Select(g => g.Name).Order());

        // Defaults for new brokers: written only when set, the nearest group's win.
        var prodRead = store.LoadBrokers().AllGroups().Single(g => g.Name == "Production");
        var withDefaults = prodRead.Copy();
        (withDefaults.DefaultUsername, withDefaults.DefaultVhost) = ("ops", "orders");
        store.Save(withDefaults, store.BrokersPath);
        Assert.Contains("\"defaultUsername\": \"ops\"", File.ReadAllText(Path.Combine(withDefaults.Path, WorkspaceStore.GroupFile)));
        Assert.DoesNotContain("defaultApiUrl", File.ReadAllText(Path.Combine(withDefaults.Path, WorkspaceStore.GroupFile)));
        var tree = store.LoadBrokers();
        var inner = new BrokerGroup { Name = "inner", DefaultVhost = "billing", Parent = tree.AllGroups().Single(g => g.Name == "Production") };
        Assert.Equal(("ops", "billing"), (inner.Nearest(g => g.DefaultUsername), inner.Nearest(g => g.DefaultVhost)));

        // Deleting a group deletes what is in it.
        store.DeleteBroker(Path.Combine(store.BrokersPath, "EU"));
        Assert.Equal(["lab"], store.LoadBrokers().Brokers.Select(b => b.Name));
    }

    [Fact]
    public void Damaged_and_duplicate_files_become_notices()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var broker = new BrokerModel { Name = "one" };
        store.Save(broker);
        File.Copy(broker.Path, Path.Combine(store.BrokersPath, "copy.broker.json"));
        File.WriteAllText(Path.Combine(store.BrokersPath, "bad.broker.json"), "{ nope");

        var list = store.LoadBrokers();
        Assert.Single(list.Brokers);
        Assert.Equal(2, list.Notices.Count);
    }

    [Fact]
    public void Password_stays_in_local_state_never_in_workspace_files()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var broker = new BrokerModel { Name = "bus", Username = "admin" };
        store.Save(broker);
        const string password = "R4bb1t-s3cret";
        var state = LocalState.Load(_root);
        state.Set(broker.Id, "password", password, secret: true);
        state.Save();

        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(password, File.ReadAllText(file));
        Assert.Equal(password, LocalState.Load(_root).CurrentValues(broker.Id)["password"]);
    }

    [Fact]
    public void Target_resolves_variables_and_derives_the_amqp_url()
    {
        var broker = new BrokerModel { ApiUrl = "http://{{host}}:15672/api", Username = "{{user}}", CaCertificate = "ca.pem" };
        Dictionary<string, string> vars = new() { ["{{host}}"] = "rabbit.lan", ["{{user}}"] = "ops" };
        string Resolve(string s) => vars.Aggregate(s, (acc, kv) => acc.Replace(kv.Key, kv.Value));

        var t = BrokerTarget.From(broker, "pw", Resolve, _root);
        Assert.Equal("http://rabbit.lan:15672/api/", t.ApiUrl.ToString());
        Assert.Equal("amqp://rabbit.lan:5672/", t.AmqpUrl.ToString());
        Assert.Equal(("ops", "pw"), (t.Username, t.Password));
        Assert.Equal(Path.Combine(_root, "ca.pem"), t.CaCertificate);

        Assert.Equal("amqps://secure:5671/", BrokerTarget.From(new BrokerModel { ApiUrl = "https://secure" }, null, s => s, _root).AmqpUrl.ToString());
        Assert.Throws<ArgumentException>(() => BrokerTarget.From(new BrokerModel { ApiUrl = "localhost:15672" }, null, s => s, _root));
        Assert.Throws<ArgumentException>(() => BrokerTarget.From(new BrokerModel { AmqpUrl = "http://x" }, null, s => s, _root));
    }
}
