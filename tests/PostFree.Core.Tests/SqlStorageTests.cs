using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PostFree.Core.Http;
using PostFree.Core.Sql;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>The database explorer's workspace files: format, round trip, renames and moves, and no secret on disk outside .postfree/.</summary>
public sealed class SqlStorageTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-sql-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    static readonly JsonSerializerOptions Reference = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NewLine = "\n",
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    [Fact]
    public void Files_are_pinned_lf_and_round_trip()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var prod = new DbGroup { Name = "Production" };
        store.Save(prod, store.DatabasesPath);
        var conn = new DbConnectionModel
        {
            Id = Guid.Parse("11111111-2222-3333-4444-555555555555"), Name = "orders", Host = "{{dbHost}}", Port = 5432, Database = "orders",
            Username = "app", SslMode = DbSslMode.Require, Options = "Timeout=30",
        };
        store.Save(conn, prod.Path);
        var query = new SavedQuery { Name = "Top customers", ConnectionId = conn.Id, Database = "orders", Sql = "select *\r\nfrom customers\nlimit 10" };
        store.Save(query, prod.Path);

        Assert.Equal(Path.Combine(_root, "databases", "Production", "group.json"), Path.Combine(prod.Path, WorkspaceStore.GroupFile));
        Assert.Equal(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(prod, Reference) + "\n"), File.ReadAllBytes(Path.Combine(prod.Path, "group.json")));
        Assert.Equal(Path.Combine(prod.Path, "orders.conn.json"), conn.Path);
        Assert.Equal("""
            {
              "id": "11111111-2222-3333-4444-555555555555",
              "name": "orders",
              "engine": "Postgres",
              "host": "{{dbHost}}",
              "port": 5432,
              "database": "orders",
              "username": "app",
              "sslMode": "Require",
              "options": "Timeout=30",
              "readOnly": false,
              "seq": 0
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(conn.Path));
        Assert.Equal(Path.Combine(prod.Path, "Top customers.sql"), query.Path);
        Assert.Equal($"-- postfree:query {{\"id\":\"{query.Id}\",\"connectionId\":\"{conn.Id}\",\"database\":\"orders\"}}\nselect *\nfrom customers\nlimit 10\n",
            File.ReadAllText(query.Path));
        foreach (var f in Directory.EnumerateFiles(store.DatabasesPath, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain((byte)'\r', File.ReadAllBytes(f));

        var tree = store.LoadDatabases();
        Assert.Empty(tree.Notices);
        var g = Assert.Single(tree.Root.Groups);
        Assert.Equal((prod.Id, "Production"), (g.Id, g.Name));
        var c = Assert.Single(g.Connections);
        Assert.Equal(JsonSerializer.Serialize(conn, Reference), JsonSerializer.Serialize(c, Reference));
        Assert.Same(g, c.Group);
        var q = Assert.Single(g.Queries);
        Assert.Equal((query.Id, "Top customers", conn.Id, "select *\nfrom customers\nlimit 10"), (q.Id, q.Name, q.ConnectionId, q.Sql));
        Assert.Same(c, tree.FindConnection("ORDERS"));
    }

    [Fact]
    public void Rename_and_move_follow_the_name_and_keep_identity()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        List<(StoreMutation, string, string?)> mutations = [];
        store.Mutated += (k, p, o) => mutations.Add((k, Path.GetFileName(p), o is null ? null : Path.GetFileName(o)));
        var a = new DbGroup { Name = "A" };
        store.Save(a, store.DatabasesPath);
        var nested = new DbGroup { Name = "Nested" };
        store.Save(nested, a.Path);
        var b = new DbGroup { Name = "B" };
        store.Save(b, store.DatabasesPath);
        var conn = new DbConnectionModel { Name = "local", Engine = DbEngine.Sqlite, File = "data/app.db" };
        store.Save(conn, nested.Path);

        conn.Name = "local copy";
        store.Save(conn, b.Path); // renamed and moved to B
        Assert.Equal(Path.Combine(b.Path, "local copy.conn.json"), conn.Path);
        a.Name = "Renamed";
        store.Save(a, store.DatabasesPath); // the directory moves, nested group with it
        Assert.Contains((StoreMutation.Moved, "local copy.conn.json", "local.conn.json"), mutations);
        Assert.Contains((StoreMutation.Moved, "Renamed", "A"), mutations);

        var tree = store.LoadDatabases();
        Assert.Equal(["B", "Renamed"], tree.Root.Groups.Select(x => x.Name).Order());
        Assert.Equal("Nested", Assert.Single(tree.Root.Groups.Single(x => x.Name == "Renamed").Groups).Name);
        Assert.Equal(conn.Id, Assert.Single(tree.AllConnections()).Id);

        store.DeleteDatabaseItem(tree.Root.Groups.Single(x => x.Name == "Renamed").Path);
        Assert.Single(store.LoadDatabases().AllGroups());
        Assert.Equal(StoreMutation.Deleted, mutations[^1].Item1);
    }

    [Fact]
    public void Damaged_and_duplicate_files_become_notices()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var conn = new DbConnectionModel { Name = "one" };
        store.Save(conn, store.DatabasesPath);
        File.Copy(conn.Path, Path.Combine(store.DatabasesPath, "copy.conn.json"));
        File.WriteAllText(Path.Combine(store.DatabasesPath, "bad.conn.json"), "{ nope");
        File.WriteAllText(Path.Combine(store.DatabasesPath, "hand made.sql"), "select 1;\n"); // no header: a new id

        var tree = store.LoadDatabases();
        Assert.Single(tree.AllConnections());
        Assert.Equal(2, tree.Notices.Count);
        Assert.Equal(("hand made", "select 1;"), (Assert.Single(tree.AllQueries()).Name, tree.AllQueries().Single().Sql));
    }

    [Fact]
    public void Passwords_stay_in_local_state_never_in_workspace_files()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var conn = new DbConnectionModel { Name = "secret-db", Host = "db", Username = "admin" };
        store.Save(conn, store.DatabasesPath);
        const string password = "Sup3r-s3cret-pa55";
        var state = LocalState.Load(_root);
        state.Set(conn.Id, "password", password, secret: true);
        state.Save();
        store.Save(conn, store.DatabasesPath);

        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(password, File.ReadAllText(file)); // not even in .postfree/: the secret is protected there
        Assert.Equal(password, LocalState.Load(_root).CurrentValues(conn.Id)["password"]);
        Assert.DoesNotContain("password", File.ReadAllText(conn.Path), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Advanced_settings_are_stored_only_when_changed_and_never_hold_the_passphrase()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var plain = new DbConnectionModel { Name = "plain", Settings = new DbConnectionSettings { Engine = DbEngine.Sqlite, ClientKeyPassphrase = "x" }.Stored() };
        Assert.Null(plain.Settings); // all defaults: no settings block
        store.Save(plain, store.DatabasesPath);
        Assert.DoesNotContain("\"settings\"", File.ReadAllText(plain.Path));

        var tuned = new DbConnectionSettings
        {
            Engine = DbEngine.Postgres, ConnectTimeoutSeconds = 30, SearchPath = "app, public", ClientKey = "certs/client.key",
            ClientKeyPassphrase = "s3cret-passphrase", MaxPoolSize = 5, RowsPerFetch = 250, ConfirmDestructive = false,
        };
        var conn = new DbConnectionModel { Name = "tuned", Settings = tuned.Stored() };
        store.Save(conn, store.DatabasesPath);
        var text = File.ReadAllText(conn.Path);
        Assert.DoesNotContain("s3cret-passphrase", text);
        Assert.DoesNotContain("engine\": \"Postgres\",\n    ", text); // the grid's engine switch is not stored inside settings
        Assert.Contains("""
              "settings": {
                "connectTimeoutSeconds": 30,
                "keepAliveSeconds": 0,
                "applicationName": "PostFree",
                "searchPath": "app, public",
                "rootCertificate": "",
                "clientCertificate": "",
                "clientKey": "certs/client.key",
                "poolingEnabled": true,
                "minPoolSize": 0,
                "maxPoolSize": 5,
                "connectionLifetimeSeconds": 0,
                "commandTimeoutSeconds": 0,
                "rowsPerFetch": 250,
                "confirmDestructive": false,
                "journalMode": "Default",
                "foreignKeys": true,
                "busyTimeoutMs": 5000,
                "cacheSizeKb": 0,
                "autoCommit": true
              }
            """.ReplaceLineEndings("\n"), text);
        var loaded = Assert.Single(store.LoadDatabases().AllConnections(), c => c.Name == "tuned");
        Assert.Equal(tuned with { Engine = default, ClientKeyPassphrase = "" }, loaded.Settings);

        // Paths resolve against the workspace; the passphrase comes from local state.
        var target = SqlTarget.From(loaded, null, s => s, _root, "s3cret-passphrase");
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "certs", "client.key")), target.Effective.ClientKey);
        var cs = new Npgsql.NpgsqlConnectionStringBuilder(PostgresEngine.ConnectionString(target, null));
        Assert.Equal((30, "app, public", 5, "s3cret-passphrase"), (cs.Timeout, cs.SearchPath, cs.MaxPoolSize, cs.SslPassword));
    }

    [Fact]
    public void Targets_resolve_variables_and_relative_files()
    {
        var conn = new DbConnectionModel { Engine = DbEngine.Sqlite, File = "{{dir}}/app.db", Host = "{{h}}" };
        var target = SqlTarget.From(conn, "{{pw}}", s => s.Replace("{{dir}}", "data").Replace("{{h}}", "db.local").Replace("{{pw}}", "x"), _root);
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "data", "app.db")), target.File);
        Assert.Equal(("db.local", "x"), (target.Host, target.Password));
    }
}
