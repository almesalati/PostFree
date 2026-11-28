using System.Text.Json.Serialization;

namespace PostFree.Core.Sql;

// The database explorer on disk, under <workspace>/databases/ (WorkspaceStore.Databases.cs):
//   <group>/group.json                 a server group (folder); groups nest
//   [<group>/]<name>.conn.json         a connection (never its password: that lives in .postfree/state.json)
//   [<group>/]<name>.sql               a saved query: a "-- postfree:query {...}" header line, then the SQL as typed
//   [<group>/]<name>.erd.json          a diagram: layout, notes and areas, and a model-first or pending design (Erd/ErdModel.cs)
// Property order is the on-disk key order and is pinned by a test: append new properties, never reorder.

public enum DbEngine { Postgres, Sqlite }

/// <summary>PostgreSQL SSL modes (Npgsql's names).</summary>
public enum DbSslMode { Prefer, Disable, Allow, Require, VerifyCA, VerifyFull }

/// <summary>A server group: a folder of connections and other groups. Identity is <see cref="Id"/>; the directory name follows the name.</summary>
public sealed class DbGroup
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public int Seq { get; set; }

    [JsonIgnore] public string Path { get; set; } = "";
    [JsonIgnore] public DbGroup? Parent { get; set; }
    [JsonIgnore] public List<DbGroup> Groups { get; } = [];
    [JsonIgnore] public List<DbConnectionModel> Connections { get; } = [];
    [JsonIgnore] public List<SavedQuery> Queries { get; } = [];
    [JsonIgnore] public List<Erd.ErdDiagram> Diagrams { get; } = [];
}

/// <summary>
/// A database connection. Host, port text, database, user and file may hold <c>{{variables}}</c>, resolved against the active
/// environment, so one connection follows the environment's target. The password is never in this file.
/// </summary>
public sealed class DbConnectionModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public DbEngine Engine { get; set; } = DbEngine.Postgres;
    public string? Host { get; set; }
    public int? Port { get; set; }
    /// <summary>Database to open first (PostgreSQL); the explorer lists the others on the server.</summary>
    public string? Database { get; set; }
    public string? Username { get; set; }
    public DbSslMode? SslMode { get; set; }
    /// <summary>SQLite: the database file (absolute, or relative to the workspace folder).</summary>
    public string? File { get; set; }
    /// <summary>Extra connection-string keywords ("Timeout=30;Application Name=reports").</summary>
    public string? Options { get; set; }
    /// <summary>Queries run in a read-only transaction (PostgreSQL) or with <c>PRAGMA query_only</c> (SQLite); the data editor is off.</summary>
    public bool ReadOnly { get; set; }
    public int Seq { get; set; }
    /// <summary>Advanced settings (timeouts, SSL files, pooling, behaviour, SQLite pragmas); null while all are at their defaults.</summary>
    public DbConnectionSettings? Settings { get; set; }

    [JsonIgnore] public string Path { get; set; } = "";
    [JsonIgnore] public DbGroup? Group { get; set; }

    /// <summary>"db.example.com:5432/orders" or the file name, for the explorer and tab headers.</summary>
    [JsonIgnore]
    public string Summary => Engine == DbEngine.Sqlite
        ? System.IO.Path.GetFileName(File ?? "")
        : $"{Host}{(Port is { } p ? $":{p}" : "")}{(string.IsNullOrEmpty(Database) ? "" : "/" + Database)}";
}

/// <summary>A saved query: SQL plus the connection (and database) it runs against by default.</summary>
public sealed class SavedQuery
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ConnectionId { get; set; }
    public string? Database { get; set; }

    [JsonIgnore] public string Name { get; set; } = "";
    [JsonIgnore] public string Sql { get; set; } = "";
    [JsonIgnore] public string Path { get; set; } = "";
    [JsonIgnore] public DbGroup? Group { get; set; }
}

/// <summary>Everything under databases/: the top level is an unnamed root group (connections and queries outside any group).</summary>
public sealed class DatabaseTree
{
    public DbGroup Root { get; } = new() { Name = "" };
    /// <summary>Files that could not be read (skipped, not fatal).</summary>
    public List<string> Notices { get; } = [];

    public IEnumerable<DbGroup> AllGroups() => Walk(Root).Skip(1);
    public IEnumerable<DbConnectionModel> AllConnections() => Walk(Root).SelectMany(g => g.Connections);
    public IEnumerable<SavedQuery> AllQueries() => Walk(Root).SelectMany(g => g.Queries);
    public IEnumerable<Erd.ErdDiagram> AllDiagrams() => Walk(Root).SelectMany(g => g.Diagrams);

    public DbConnectionModel? FindConnection(Guid id) => AllConnections().FirstOrDefault(c => c.Id == id);

    /// <summary>By name, case-insensitive (scripts: <c>pf.sql.query("orders", ...)</c>).</summary>
    public DbConnectionModel? FindConnection(string name) =>
        AllConnections().FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    static IEnumerable<DbGroup> Walk(DbGroup g) => g.Groups.SelectMany(Walk).Prepend(g);
}
