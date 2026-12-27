using System.IO;
using PostFree.Core.Http;
using PostFree.Core.Sql;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>The workspace's databases (<see cref="DatabasesViewModel"/>) and the database tabs.</summary>
public sealed partial class WorkspaceViewModel
{
    DatabasesViewModel? _databases;

    public DatabasesViewModel Databases => _databases ??= new(this);

    /// <summary>Constructor: reads databases/ on the pool and lets scripts reach the connections (<c>pf.sql.query</c>).</summary>
    void StartDatabases()
    {
        Engine.SqlConnections = Databases.ResolveForScript;
        _ = Databases.ReloadAsync();
    }

    /// <summary>A new query tab (or the open tab of <paramref name="saved"/>).</summary>
    public SqlQueryTabViewModel OpenSqlQuery(DbConnectionModel? connection, string? database, SavedQuery? saved)
    {
        _ = Perf.Rendered("sql tab open → rendered", Perf.Now);
        var tab = saved is null ? null : Tabs.OfType<SqlQueryTabViewModel>().FirstOrDefault(t => t.Saved?.Id == saved.Id);
        if (tab is null)
        {
            Guid? pending = null;
            if (saved is not null) (connection, database, pending) = SqlTargetFor(saved);
            else if (connection is null) (connection, database) = DefaultSqlTarget();
            Tabs.Add(tab = new SqlQueryTabViewModel(this, connection, database, saved) { PendingConnectionId = pending, RestoredDatabase = pending is null ? null : database });
        }
        SelectedTab = tab;
        return tab;
    }

    // ---- What a query runs on ----

    const string LastSqlTarget = "last";

    /// <summary>A script by its path (one without a header has no id of its own), a saved query by its id.</summary>
    string SqlTargetKey(SavedQuery q) => Store.IsScriptsPath(q.Path) ? Store.ScriptRelativePath(q.Path) : q.Id.ToString();

    (DbConnectionModel Connection, string? Database)? ReadSqlTarget(string key) =>
        State.CurrentValue(LocalState.SqlTargetScope, key)?.Split(' ', 2) is [var id, .. var rest] && Guid.TryParse(id, out var g) && Databases.Tree.FindConnection(g) is { } c
            ? (c, rest is [{ Length: > 0 } d] ? d : null) : null;

    /// <summary>
    /// The connection and database <paramref name="saved"/> opens on: the ones last picked for it here, else its file's. A file's
    /// connection that isn't in the workspace is waited for (Pending), never replaced by another one: the query could change the wrong data.
    /// </summary>
    internal (DbConnectionModel? Connection, string? Database, Guid? Pending) SqlTargetFor(SavedQuery saved)
    {
        if (ReadSqlTarget(SqlTargetKey(saved)) is { } picked) return (picked.Connection, picked.Database, null);
        if (saved.ConnectionId is { } id) return Databases.Tree.FindConnection(id) is { } c ? (c, saved.Database, null) : (null, saved.Database, id);
        var (connection, database) = DefaultSqlTarget();
        return (connection, database, null);
    }

    /// <summary>Where a query with no connection of its own starts: the selected database tab's, else the last one picked, else the first.</summary>
    internal (DbConnectionModel? Connection, string? Database) DefaultSqlTarget() =>
        SelectedTab is DbTabViewModel { Connection: { } c } tab ? (c, tab.Database)
        : ReadSqlTarget(LastSqlTarget) is { } last ? last : (Databases.Connections.FirstOrDefault(), null);

    /// <summary>The user picked a connection or database in a query tab: kept on this computer, so closing the tab or the app before a save doesn't lose it.</summary>
    internal void RememberSqlTarget(SavedQuery? saved, DbConnectionModel connection, string? database)
    {
        var value = $"{connection.Id} {database}";
        State.Set(LocalState.SqlTargetScope, LastSqlTarget, value);
        if (saved is not null) State.Set(LocalState.SqlTargetScope, SqlTargetKey(saved), value);
        SaveState();
    }

    /// <summary>The file has the pick now (saved), or is gone.</summary>
    internal void ForgetSqlTarget(SavedQuery saved)
    {
        var key = SqlTargetKey(saved);
        if (State.CurrentValue(LocalState.SqlTargetScope, key) is null) return;
        State.Remove(LocalState.SqlTargetScope, key);
        SaveState();
    }

    /// <summary>The data editor of a table or view; one tab per object.</summary>
    public TableDataTabViewModel OpenTableData(DbConnectionModel connection, string? database, DbObject table)
    {
        var tab = Tabs.OfType<TableDataTabViewModel>().FirstOrDefault(t => t.Connection?.Id == connection.Id && t.Database == database && t.Table == table);
        if (tab is null) Tabs.Add(tab = new TableDataTabViewModel(this, connection, database, table));
        SelectedTab = tab;
        return tab;
    }

    /// <summary>An object's properties and DDL; one tab per object.</summary>
    public DbObjectTabViewModel OpenDbObject(DbConnectionModel connection, string? database, DbObject obj)
    {
        var tab = Tabs.OfType<DbObjectTabViewModel>().FirstOrDefault(t => t.Connection?.Id == connection.Id && t.Database == database && t.Object == obj);
        if (tab is null) Tabs.Add(tab = new DbObjectTabViewModel(this, connection, database, obj));
        SelectedTab = tab;
        return tab;
    }

    /// <summary>The PostgreSQL server dashboard; one tab per connection.</summary>
    public DbDashboardTabViewModel OpenDbDashboard(DbConnectionModel connection, string? database)
    {
        var tab = Tabs.OfType<DbDashboardTabViewModel>().FirstOrDefault(t => t.Connection?.Id == connection.Id);
        if (tab is null) Tabs.Add(tab = new DbDashboardTabViewModel(this, connection, database ?? connection.Database));
        SelectedTab = tab;
        return tab;
    }

    /// <summary>A remote change, delete (<paramref name="content"/> null) or move of a file under databases/; false when it isn't one.</summary>
    bool ApplyRemoteDatabases(string path, string? content, string? movedTo = null) =>
        Store.IsDatabasesPath(path) && !string.Equals(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar), Store.DatabasesPath, StringComparison.OrdinalIgnoreCase)
        && Databases.ApplyRemote(path, content, movedTo);
}
