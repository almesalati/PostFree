using System.IO;
using PostFree.Core.Sql;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>The workspace's databases (<see cref="DatabasesViewModel"/>) and the database tabs.</summary>
public sealed partial class WorkspaceViewModel
{
    DatabasesViewModel? _databases;

    public DatabasesViewModel Databases => _databases ??= new(this);

    /// <summary>Constructor: reads databases/ on the pool and lets scripts reach the connections (<c>pm.sql.query</c>).</summary>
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
        if (tab is null) Tabs.Add(tab = new SqlQueryTabViewModel(this, connection ?? Databases.Connections.FirstOrDefault(), database, saved));
        SelectedTab = tab;
        return tab;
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
