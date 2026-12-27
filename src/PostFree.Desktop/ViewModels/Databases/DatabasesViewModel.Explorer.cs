using System.Collections.ObjectModel;
using System.Data.Common;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Sql;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// <see cref="Library"/>: the script library's SQL scripts (scripts/) and its folders, holding <see cref="Script"/> rows.
/// <see cref="Pinned"/>: the section at the top holding the connections this user pinned (copies; each stays in its group too).
/// </summary>
public enum DbNodeKind { Group, Connection, Database, Schema, Folder, Object, Column, Query, Message, Diagram, Library, Script, Pinned }

/// <summary>
/// One row of the database explorer. Groups, connections and saved queries come from the workspace files; databases, schemas,
/// object folders, objects and columns are read from the server the first time their parent expands (<see cref="Children"/> null
/// until then) and kept until Refresh.
/// </summary>
public sealed partial class DbNode(DbNodeKind kind, string name, string icon, DbNode? parent) : ObservableObject
{
    public DbNodeKind Kind { get; } = kind;
    public string Name { get; } = name;
    /// <summary>A Fluent icon name.</summary>
    public string Icon { get; } = icon;
    public DbNode? Parent { get; } = parent;
    public int Depth { get; } = parent is null ? 0 : parent.Depth + 1;
    public double Indent => Depth * 14;
    /// <summary>Secondary text after the name: a column's type, a connection's host, a folder's count.</summary>
    [ObservableProperty] public partial string? Detail { get; set; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial bool IsLoading { get; set; }
    public bool IsError { get; init; }
    public List<DbNode>? Children { get; set; }

    public DbGroup? Group { get; init; }
    public DbConnectionModel? Connection { get; init; }
    public string? Database { get; init; }
    public string? Schema { get; init; }
    public DbObjectKind? Folder { get; init; }
    public DbObject? Object { get; init; }
    public SavedQuery? Query { get; init; }
    public Core.Erd.ErdDiagram? Diagram { get; init; }
    /// <summary>A SQL script's or script folder's path under scripts/ ("" for the library's own row).</summary>
    public string? ScriptPath { get; init; }
    /// <summary>A folder of the script library (not its top row).</summary>
    public bool IsScriptFolder => Kind == DbNodeKind.Library && ScriptPath is { Length: > 0 };

    public bool CanExpand => Kind is not (DbNodeKind.Column or DbNodeKind.Query or DbNodeKind.Message or DbNodeKind.Diagram or DbNodeKind.Script)
        && !(Kind == DbNodeKind.Object && Object?.Kind is not (DbObjectKind.Table or DbObjectKind.View or DbObjectKind.MaterializedView));

    /// <summary>Kinds the context menu offers actions for.</summary>
    public bool IsServerObject => Kind == DbNodeKind.Object;
    public bool IsTableLike => Object?.Kind is DbObjectKind.Table or DbObjectKind.View or DbObjectKind.MaterializedView;
    public bool HasConnection => Connection is not null;
    public bool IsPostgres => Connection?.Engine == DbEngine.Postgres;
    public bool IsGroupOrRoot => Kind == DbNodeKind.Group;
    /// <summary>Starts open and remembers being closed: a group or the script library.</summary>
    public bool IsFolderLike => Kind is DbNodeKind.Group or DbNodeKind.Library or DbNodeKind.Pinned;
    public bool IsEditable => Kind is DbNodeKind.Group or DbNodeKind.Connection or DbNodeKind.Query or DbNodeKind.Diagram or DbNodeKind.Script || IsScriptFolder;
    /// <summary>Rows drag and drop (and Move to) can move: workspace items and script library entries.</summary>
    public bool IsMovable => Kind is DbNodeKind.Group or DbNodeKind.Connection or DbNodeKind.Query or DbNodeKind.Diagram or DbNodeKind.Script || IsScriptFolder;
    /// <summary>A level "Open diagram" draws: a connection, a database or a schema.</summary>
    public bool CanDiagram => Connection is not null && Kind is DbNodeKind.Connection or DbNodeKind.Database or DbNodeKind.Schema;

    /// <summary>
    /// Stable identity across rebuilds (keeps expansion): the chain of kinds and names; groups, connections, queries and diagrams by
    /// id. Only a connection's own row uses its id: the server levels under it carry the connection too, and are named.
    /// </summary>
    public string Key => field ??= (Parent is null ? "" : Parent.Key + "/") + Kind + ":" + (Kind switch
    {
        DbNodeKind.Group => Group?.Id.ToString(),
        DbNodeKind.Connection => Connection?.Id.ToString(),
        DbNodeKind.Query => Query?.Id.ToString(),
        DbNodeKind.Diagram => Diagram?.Id.ToString(),
        DbNodeKind.Script => ScriptPath,
        DbNodeKind.Library when ScriptPath is { Length: > 0 } => ScriptPath,
        _ => null,
    } ?? Name);
}

/// <summary>The explorer: a flat, virtualized list of the visible rows (<see cref="Rows"/>), expanded lazily, filtered by name.</summary>
public sealed partial class DatabasesViewModel
{
    /// <summary>Expanded server levels and collapsed groups (groups start open), by node key.</summary>
    readonly HashSet<string> _expanded = [], _collapsed = [];
    List<DbNode> _roots = [];
    CancellationTokenSource? _filterDelay;

    public ObservableCollection<DbNode> Rows { get; } = [];
    [ObservableProperty] public partial DbNode? Selected { get; set; }
    [ObservableProperty] public partial string Filter { get; set; } = "";

    /// <summary>Rebuilds the file-backed levels (groups, connections, queries), keeping expanded nodes' loaded children.</summary>
    void RebuildRows()
    {
        // Only connections carry their loaded subtree over (names under them may repeat: overloaded functions).
        var old = _roots.SelectMany(Walk).Where(n => n.Kind is DbNodeKind.Connection && n.Children is not null).ToDictionary(n => n.Key);
        _roots = Children(Tree.Root, null);
        if (LibraryNode() is { } library) _roots.Add(library);
        if (PinnedNode() is { } pinned) _roots.Insert(0, pinned);
        foreach (var n in _roots.SelectMany(Walk).ToList())
        {
            if (old.TryGetValue(n.Key, out var was) && n.Kind is DbNodeKind.Connection && was.Children is not null && SameTarget(was, n))
            {
                n.Children = [.. was.Children.Select(c => Reparent(c, n))];
                n.IsExpanded = was.IsExpanded;
            }
            if (n.IsFolderLike) n.IsExpanded = !_collapsed.Contains(n.Key);
        }
        IsEmpty = _roots.Count == 0;
        Flatten();
    }

    /// <summary>
    /// The script library's SQL scripts (Scripts pane) as a folder row, nested by their folders under scripts/. Folders holding only
    /// JavaScript modules are left out; empty ones show (made here to file scripts in). Null when nothing is left.
    /// </summary>
    DbNode? LibraryNode()
    {
        var node = new DbNode(DbNodeKind.Library, "SQL scripts", "Code", null) { ScriptPath = "" };
        node.Children = LibraryChildren(Owner.Scripts.Roots, node);
        if (node.Children.Count == 0) return null;
        node.Detail = Count(node);
        return node;
    }

    static List<DbNode> LibraryChildren(IEnumerable<ScriptNode> entries, DbNode parent)
    {
        List<DbNode> list = [];
        foreach (var e in entries)
        {
            if (e.IsFolder)
            {
                var folder = new DbNode(DbNodeKind.Library, e.Name, "Folder", parent) { ScriptPath = e.Path };
                folder.Children = LibraryChildren(e.Children, folder);
                if (folder.Children.Count == 0 && e.Children.Count > 0) continue; // JavaScript only
                folder.Detail = Count(folder);
                list.Add(folder);
            }
            else if (e.IsSql)
                list.Add(new DbNode(DbNodeKind.Script, System.IO.Path.GetFileNameWithoutExtension(e.Name), "DocumentText", parent) { ScriptPath = e.Path });
        }
        return list;
    }

    /// <summary>A library folder's SQL script count (its subfolders' too), or null for none.</summary>
    static string? Count(DbNode folder) =>
        Walk(folder).Count(n => n.Kind == DbNodeKind.Script) is var n and > 0 ? n.ToString(System.Globalization.CultureInfo.CurrentCulture) : null;

    /// <summary>The connections this user pinned, as a section at the top; null when none.</summary>
    DbNode? PinnedNode()
    {
        var pinned = Tree.AllConnections().Where(c => Owner.Pins.IsPinned(Pins.Connection(c.Id))).OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (pinned.Count == 0) return null;
        var node = new DbNode(DbNodeKind.Pinned, "Pinned", "Pin", null);
        node.Children = [.. pinned.Select(c => new DbNode(DbNodeKind.Connection, c.Name, c.Engine == DbEngine.Sqlite ? "DocumentDatabase" : "Server", node) { Connection = c, Detail = c.Summary })];
        return node;
    }

    public bool IsPinned(DbNode node) => node.Connection is { } c && node.Kind == DbNodeKind.Connection && Owner.Pins.IsPinned(Pins.Connection(c.Id));

    /// <summary>
    /// Export… as a PostFree bundle: the selected groups (with everything in them), connections (with their saved queries beside
    /// them), queries, diagrams and SQL scripts. Passwords aren't in the files, so they aren't in the bundle.
    /// </summary>
    [RelayCommand]
    Task ExportItems(DbNode? node)
    {
        if (node is null) return Task.CompletedTask;
        List<string> paths = [];
        foreach (var n in Outermost(Batch(node)))
        {
            switch (n.Kind)
            {
                case DbNodeKind.Group: paths.Add(n.Group!.Path); break;
                case DbNodeKind.Connection:
                    paths.Add(n.Connection!.Path);
                    paths.AddRange(Tree.AllQueries().Where(q => q.ConnectionId == n.Connection.Id && q.Group == n.Connection.Group).Select(q => q.Path));
                    break;
                case DbNodeKind.Query: paths.Add(n.Query!.Path); break;
                case DbNodeKind.Diagram: paths.Add(n.Diagram!.Path); break;
                case DbNodeKind.Script or DbNodeKind.Library when n.ScriptPath is { Length: > 0 } script: paths.Add(Owner.Store.ScriptFullPath(script)); break;
            }
        }
        return Owner.ExportBundleAsync(paths.Count == 1 || Batch(node).Count == 1 ? node.Name : "databases", paths);
    }

    [RelayCommand] void TogglePin(DbNode? node) { if (node is { Kind: DbNodeKind.Connection, Connection: { } c }) Owner.Pins.Toggle(Pins.Connection(c.Id)); }

    /// <summary>The script library was read again (UI thread): its SQL scripts' rows follow.</summary>
    internal void ScriptsChanged() => RebuildRows();

    static bool SameTarget(DbNode a, DbNode b) => a.Connection is { } x && b.Connection is { } y && x.Engine == y.Engine && x.Host == y.Host
        && x.Port == y.Port && x.Database == y.Database && x.Username == y.Username && x.File == y.File;

    /// <summary>A loaded server subtree under a rebuilt connection node (same names, the new parent and connection).</summary>
    static DbNode Reparent(DbNode node, DbNode parent)
    {
        var copy = new DbNode(node.Kind, node.Name, node.Icon, parent)
        {
            Connection = parent.Connection, Database = node.Database, Schema = node.Schema, Folder = node.Folder, Object = node.Object,
            IsError = node.IsError, Detail = node.Detail, IsExpanded = node.IsExpanded,
        };
        if (node.Children is not null) copy.Children = [.. node.Children.Select(c => Reparent(c, copy))];
        return copy;
    }

    static IEnumerable<DbNode> Walk(DbNode n) => (n.Children ?? []).SelectMany(Walk).Prepend(n);

    List<DbNode> Children(DbGroup group, DbNode? parent)
    {
        List<DbNode> list = [];
        foreach (var g in group.Groups)
        {
            var node = new DbNode(DbNodeKind.Group, g.Name, "Folder", parent) { Group = g };
            node.Children = Children(g, node);
            node.Detail = node.Children.Count(c => c.Kind == DbNodeKind.Connection) is var n and > 0 ? n.ToString(System.Globalization.CultureInfo.CurrentCulture) : null;
            list.Add(node);
        }
        foreach (var c in group.Connections)
        {
            list.Add(new DbNode(DbNodeKind.Connection, c.Name, c.Engine == DbEngine.Sqlite ? "DocumentDatabase" : "Server", parent) { Connection = c, Detail = c.Summary });
        }
        foreach (var q in group.Queries)
            list.Add(new DbNode(DbNodeKind.Query, q.Name, "DocumentText", parent)
            {
                Query = q,
                Connection = q.ConnectionId is { } id ? Tree.FindConnection(id) : null,
                Database = q.Database,
                Detail = q.ConnectionId is { } cid ? Tree.FindConnection(cid)?.Name : null,
            });
        foreach (var d in group.Diagrams)
            list.Add(new DbNode(DbNodeKind.Diagram, d.Name, "Organization", parent)
            {
                Diagram = d,
                Connection = d.ConnectionId is { } id ? Tree.FindConnection(id) : null,
                Database = d.Database,
                Detail = d.ConnectionId is { } cid ? Tree.FindConnection(cid)?.Name : SqlEngines.Name(d.Engine) + " model",
            });
        return list;
    }

    /// <summary>Rows = expanded nodes depth-first; with a filter, nodes whose name matches and their ancestors (loaded levels only).</summary>
    void Flatten()
    {
        var filter = Filter.Trim();
        List<DbNode> rows = [];
        void Add(DbNode n)
        {
            rows.Add(n);
            if (n.IsExpanded && n.Children is not null) foreach (var c in n.Children) Add(c);
        }
        bool AddMatching(DbNode n)
        {
            var at = rows.Count;
            rows.Add(n);
            var any = n.Name.Contains(filter, StringComparison.OrdinalIgnoreCase);
            foreach (var c in n.Children ?? []) any |= AddMatching(c);
            if (!any) rows.RemoveRange(at, rows.Count - at);
            return any;
        }
        foreach (var r in _roots)
        {
            if (filter.Length == 0) Add(r);
            else AddMatching(r);
        }
        var selected = Selected;
        Rows.Clear();
        foreach (var r in rows) Rows.Add(r);
        if (selected is not null) Selected = rows.FirstOrDefault(r => r.Key == selected.Key);
    }

    partial void OnFilterChanged(string value)
    {
        _filterDelay?.Cancel();
        var cts = _filterDelay = new CancellationTokenSource();
        _ = Task.Delay(value.Length == 0 ? 0 : 200, cts.Token).ContinueWith(t => { if (!t.IsCanceled) Ui.Post(Flatten); }, TaskScheduler.Default);
    }

    // ---- Expand / collapse ----

    [RelayCommand]
    public async Task Toggle(DbNode? node)
    {
        if (node is null || !node.CanExpand) return;
        if (node.IsExpanded)
        {
            node.IsExpanded = false;
            _expanded.Remove(node.Key);
            if (node.IsFolderLike) _collapsed.Add(node.Key);
            var at = Rows.IndexOf(node);
            if (at >= 0)
                while (at + 1 < Rows.Count && Rows[at + 1].Depth > node.Depth) Rows.RemoveAt(at + 1);
            return;
        }
        node.IsExpanded = true;
        _expanded.Add(node.Key);
        _collapsed.Remove(node.Key);
        if (node.Children is null) await LoadChildrenAsync(node);
        InsertChildren(node);
    }

    void InsertChildren(DbNode node)
    {
        var at = Rows.IndexOf(node);
        if (at < 0 || !node.IsExpanded) return;
        while (at + 1 < Rows.Count && Rows[at + 1].Depth > node.Depth) Rows.RemoveAt(at + 1);
        var i = at + 1;
        void Insert(DbNode n)
        {
            Rows.Insert(i++, n);
            if (n.IsExpanded && n.Children is not null) foreach (var c in n.Children) Insert(c);
        }
        foreach (var c in node.Children ?? []) Insert(c);
    }

    /// <summary>Reads the node's children from the server (metadata connection, on the pool); an error becomes a message row.</summary>
    async Task LoadChildrenAsync(DbNode node)
    {
        if (node.Connection is not { } conn) return;
        node.IsLoading = true;
        try
        {
            var t0 = Perf.Now;
            node.Children = await MetadataAsync(conn, node.Database, async (engine, c, ct) => await ChildrenOf(node, engine, c, ct).ConfigureAwait(false));
            Perf.Log($"explorer: {node.Kind} {node.Name} ({node.Children.Count})", t0);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or System.IO.IOException or TimeoutException or OperationCanceledException or ArgumentException)
        {
            node.Children = [new DbNode(DbNodeKind.Message, ex.Message, "ErrorCircle", node) { IsError = true }];
        }
        finally { node.IsLoading = false; }
    }

    static async Task<List<DbNode>> ChildrenOf(DbNode node, ISqlEngine engine, DbConnection c, CancellationToken ct)
    {
        var conn = node.Connection!;
        switch (node.Kind)
        {
            case DbNodeKind.Connection when conn.Engine == DbEngine.Sqlite:
                return Folders(node, engine, SqliteEngine.Main, null);
            case DbNodeKind.Connection:
                var dbs = await engine.DatabasesAsync(c, ct).ConfigureAwait(false);
                return [.. dbs.Select(d => new DbNode(DbNodeKind.Database, d, "Database", node) { Connection = conn, Database = d })];
            case DbNodeKind.Database:
                var schemas = await engine.SchemasAsync(c, ct).ConfigureAwait(false);
                return [.. schemas.Select(s => new DbNode(DbNodeKind.Schema, s, "BranchFork", node) { Connection = conn, Database = node.Database, Schema = s,
                    Object = new DbObject(DbObjectKind.Schema, s, s) })];
            case DbNodeKind.Schema:
                return Folders(node, engine, node.Schema!, node.Database);
            case DbNodeKind.Folder:
                var objects = await engine.ObjectsAsync(c, node.Schema!, node.Folder!.Value, ct).ConfigureAwait(false);
                node.Detail = objects.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);
                return [.. objects.Select(o => new DbNode(DbNodeKind.Object, o.Name, IconOf(o.Kind), node)
                {
                    Connection = conn, Database = node.Database, Schema = node.Schema, Object = o,
                    Detail = o.Kind is DbObjectKind.Index or DbObjectKind.Trigger ? o.Table : o.Kind == DbObjectKind.Function ? $"({o.Detail})" : null,
                })];
            case DbNodeKind.Object:
                var columns = await engine.ColumnsAsync(c, node.Object!, ct).ConfigureAwait(false);
                return [.. columns.Select(col => new DbNode(DbNodeKind.Column, col.Name, col.PrimaryKey ? "Key" : "TextBulletList", node)
                {
                    Connection = conn, Database = node.Database, Schema = node.Schema, Detail = col.Type + (col.Nullable ? "" : " not null"),
                    Object = new DbObject(DbObjectKind.Column, col.Name, node.Schema, node.Object!.Name, col.Type),
                })];
            default:
                return [];
        }
    }

    static List<DbNode> Folders(DbNode parent, ISqlEngine engine, string schema, string? database) =>
        [.. engine.SchemaFolders.Select(k => new DbNode(DbNodeKind.Folder, SqlEngines.KindName(k, plural: true), "Folder", parent)
            { Connection = parent.Connection, Database = database, Schema = schema, Folder = k })];

    public static string IconOf(DbObjectKind kind) => kind switch
    {
        DbObjectKind.Table => "TableSimple",
        DbObjectKind.View or DbObjectKind.MaterializedView => "Eye",
        DbObjectKind.Function => "Braces",
        DbObjectKind.Sequence => "NumberSymbol",
        DbObjectKind.Index => "Flash",
        DbObjectKind.Trigger => "Pulse",
        DbObjectKind.Type => "Shapes",
        _ => "Code",
    };

    /// <summary>Reloads a loaded node's children (and the connection's autocomplete schema).</summary>
    [RelayCommand]
    async Task Refresh(DbNode? node)
    {
        if (node is null)
        {
            Forget(null);
            await ReloadAsync();
            return;
        }
        if (node.Connection is { } c) _schemas.TryRemove((c.Id, node.Database ?? ""), out _);
        if (node.Kind is DbNodeKind.Group or DbNodeKind.Query) { await ReloadAsync(); return; }
        if (node.Kind is DbNodeKind.Library or DbNodeKind.Script) { await Owner.Scripts.ReloadAsync(); return; }
        node.Children = null;
        if (!node.IsExpanded) return;
        await LoadChildrenAsync(node);
        InsertChildren(node);
    }

    [RelayCommand]
    Task CopyName(DbNode? node) => node is null ? Task.CompletedTask
        : Ui.CopyTextAsync(node.Object is { } o && node.Connection is { } c && o.Kind != DbObjectKind.Column ? SqlEngines.For(c.Engine).Qualified(o) : node.Name);

    // ---- Actions (context menu, double-click) ----

    /// <summary>Double-click / Enter: expand a level, open a saved query, view a table's data.</summary>
    [RelayCommand]
    async Task Activate(DbNode? node)
    {
        switch (node)
        {
            case { Kind: DbNodeKind.Query }: OpenQueryNode(node); break;
            case { Kind: DbNodeKind.Script, ScriptPath: { } path }: await Owner.OpenSqlScriptAsync(path); break;
            case { Kind: DbNodeKind.Diagram, Diagram: { } diagram }: Owner.OpenDiagram(diagram); break;
            case { IsTableLike: true }: Owner.OpenTableData(node.Connection!, node.Database, node.Object!); break;
            case { Kind: DbNodeKind.Object }: Owner.OpenDbObject(node.Connection!, node.Database, node.Object!); break;
            case not null: await Toggle(node); break;
        }
    }

    void OpenQueryNode(DbNode node) => Owner.OpenSqlQuery(null, null, node.Query!);

    [RelayCommand]
    void NewQuery(DbNode? node)
    {
        var sql = node?.Object is { Kind: DbObjectKind.Table or DbObjectKind.View or DbObjectKind.MaterializedView } o && node.Connection is { } c
            ? $"SELECT *\nFROM {SqlEngines.For(c.Engine).Qualified(o)}\nLIMIT 100;" : "";
        var tab = Owner.OpenSqlQuery(node?.Connection, node?.Database ?? node?.Connection?.Database, null);
        if (sql.Length > 0) tab.SetGeneratedSql(sql); // a template: not unsaved until edited
    }

    /// <summary>The query tab in front, for the entries that act on it.</summary>
    public SqlQueryTabViewModel? CurrentQuery => Owner.SelectedTab as SqlQueryTabViewModel;

    /// <summary>The query tab in front runs on this row's connection and database from now on.</summary>
    [RelayCommand]
    void UseInQuery(DbNode? node)
    {
        if (CurrentQuery is not { CanPickTarget: true } tab || node?.Connection is not { } c) return;
        tab.PickedConnection = c;
        tab.PickedDatabase = DatabaseOf(node);
    }

    [RelayCommand]
    void InsertName(DbNode? node)
    {
        if (CurrentQuery is not { } tab || node?.Connection is not { } c) return;
        tab.InsertText(node.Object is { Kind: not DbObjectKind.Column } o ? SqlEngines.For(c.Engine).Qualified(o) : SqlEngines.For(c.Engine).Quote(node.Name));
    }

    /// <summary>A new query with a statement for the table (<see cref="SqlTemplates"/>).</summary>
    [RelayCommand]
    async Task Template((DbNode Node, SqlTemplate Template) request)
    {
        if (request.Node is not { IsTableLike: true, Connection: { } c, Object: { } o } node) return;
        try
        {
            var columns = await MetadataAsync(c, node.Database, (e, conn, ct) => e.ColumnsAsync(conn, o, ct));
            Owner.OpenSqlQuery(c, DatabaseOf(node), null).SetGeneratedSql(SqlTemplates.Build(SqlEngines.For(c.Engine), o, columns, request.Template));
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or System.IO.IOException or TimeoutException) { _ = Ui.AlertAsync("New query", ex.Message); }
    }

    /// <summary>A copy of the connection next to it, with its password (kept on this computer).</summary>
    [RelayCommand]
    Task DuplicateConnection(DbNode? node)
    {
        if (node is not { Kind: DbNodeKind.Connection, Connection: { } c }) return Task.CompletedTask;
        var copy = Clone(c);
        (copy.Id, copy.Name, copy.Path) = (Guid.NewGuid(), c.Name + " copy", "");
        return SaveConnectionAsync(copy, c.Group == Tree.Root ? null : c.Group, Password(c), passwordChanged: true, Passphrase(c), passphraseChanged: true);
    }

    [RelayCommand] Task CopyQuerySql(DbNode? node) => node?.Query is { } q ? Ui.CopyTextAsync(q.Sql) : Task.CompletedTask;

    [RelayCommand]
    void ViewData(DbNode? node)
    {
        if (node is { IsTableLike: true, Connection: { } c }) Owner.OpenTableData(c, node.Database, node.Object!);
    }

    [RelayCommand]
    void Properties(DbNode? node)
    {
        if (node is { Connection: { } c, Object: { } o }) Owner.OpenDbObject(c, node.Database, o.Kind == DbObjectKind.Column ? node.Parent!.Object! : o);
    }

    [RelayCommand]
    async Task GenerateDdl(DbNode? node)
    {
        if (node is not { Connection: { } c, Object: { } o }) return;
        try
        {
            var ddl = await MetadataAsync(c, node.Database, (e, conn, ct) => e.DdlAsync(conn, o, ct));
            Owner.OpenSqlQuery(c, node.Database, null).Sql = ddl;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or System.IO.IOException) { _ = Ui.AlertAsync("Generate DDL", ex.Message); }
    }

    [RelayCommand]
    async Task Drop(DbNode? node)
    {
        if (node is not { Connection: { } c, Object: { } o, Kind: DbNodeKind.Object or DbNodeKind.Schema }) return;
        var sql = SqlEngines.For(c.Engine).DropSql(o);
        if (!await Ui.ConfirmAsync($"Drop {SqlEngines.KindName(o.Kind).ToLowerInvariant()}", $"Run this on {c.Name}? It can't be undone.\n\n{sql}", "Drop", danger: true)) return;
        try
        {
            await MetadataAsync(c, node.Database, async (_, conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            });
            if (node.Parent is { } parent) await Refresh(parent);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or System.IO.IOException) { _ = Ui.AlertAsync("Drop failed", ex.Message); }
    }

    [RelayCommand]
    void Dashboard(DbNode? node)
    {
        if (node?.Connection is { Engine: DbEngine.Postgres } c) Owner.OpenDbDashboard(c, node.Database);
    }

    [RelayCommand] Task NewGroup(DbNode? node) => NewGroupAsync(node?.Group);

    [RelayCommand] Task NewConnection(DbNode? node) => EditConnectionAsync(null, node?.Group ?? (node?.Connection?.Group is { } g && g != Tree.Root ? g : null));

    [RelayCommand] Task EditConnection(DbNode? node) => node?.Connection is { } c ? EditConnectionAsync(c, c.Group == Tree.Root ? null : c.Group) : Task.CompletedTask;

    [RelayCommand] Task Rename(DbNode? node) => node is null ? Task.CompletedTask : RenameAsync(node);

    [RelayCommand] Task Delete(DbNode? node) => node is null ? Task.CompletedTask : DeleteAsync(node);

    /// <summary>The pane's selected rows (several with Ctrl or Shift); the view keeps it current.</summary>
    public IReadOnlyList<DbNode> Selection { get; set; } = [];

    /// <summary>What a move of <paramref name="node"/> applies to: the selection's movable rows when the node is one of them, else the node.</summary>
    public IReadOnlyList<DbNode> Batch(DbNode node) =>
        Selection.Count > 1 && Selection.Contains(node) ? [.. Selection.Where(n => n.IsMovable)] : [node];

    /// <summary>The rows not inside another of them (a row in a moved group or script folder goes with it).</summary>
    static List<DbNode> Outermost(IReadOnlyList<DbNode> nodes)
    {
        var keys = nodes.Select(n => n.Key).ToHashSet(StringComparer.Ordinal);
        bool Inside(DbNode n) { for (var p = n.Parent; p is not null; p = p.Parent) if (keys.Contains(p.Key)) return true; return false; }
        return [.. nodes.Where(n => !Inside(n))];
    }

    /// <summary>Rows that move together: all workspace items (groups, connections, queries, diagrams) or all script library rows.</summary>
    static bool OneFamily(IReadOnlyList<DbNode> nodes) =>
        nodes.Count > 0 && nodes.All(n => n.IsMovable) && nodes.All(n => (n.ScriptPath is null) == (nodes[0].ScriptPath is null));

    /// <summary>Workspace items into <paramref name="group"/> (null: the top level): no group into itself, and one at least changes place.</summary>
    bool CanMoveAllTo(IReadOnlyList<DbNode> nodes, DbGroup? group)
    {
        if (!OneFamily(nodes) || nodes[0].ScriptPath is not null) return false;
        if (group == Tree.Root) group = null;
        foreach (var n in nodes)
            if (n.Kind == DbNodeKind.Group)
                for (var g = group; g is not null; g = g.Parent)
                    if (ReferenceEquals(g, n.Group)) return false;
        return Outermost(nodes).Any(n => CanMoveTo(n, group));
    }

    /// <summary>Script library rows into <paramref name="folder"/> (a path under scripts/, "" for the top): no folder into itself, one at least moves.</summary>
    static bool CanMoveAllToFolder(IReadOnlyList<DbNode> nodes, string folder)
    {
        if (!OneFamily(nodes) || nodes[0].ScriptPath is null) return false;
        if (nodes.Any(n => n.IsScriptFolder && (folder == n.ScriptPath || folder.StartsWith(n.ScriptPath + "/", StringComparison.Ordinal)))) return false;
        return Outermost(nodes).Any(n => ParentFolder(n.ScriptPath!) != folder);
    }

    static string ParentFolder(string path) => path.LastIndexOf('/') is var i and >= 0 ? path[..i] : "";

    /// <summary>
    /// Drag and drop. Groups, connections, saved queries and diagrams onto a group (or an item in it) move there; onto empty space, to
    /// the top level. SQL scripts and script folders onto a script folder (or a script in it) move there under scripts/; onto the
    /// library's row, to the top of scripts/. A row inside another dragged group or folder goes with it.
    /// </summary>
    public Task DropOnto(IReadOnlyList<DbNode> dragged, DbNode? target)
    {
        if (!CanDrop(dragged, target)) return Task.CompletedTask;
        return dragged[0].ScriptPath is null ? MoveAllAsync(dragged, GroupOf(target), null) : MoveAllAsync(dragged, null, ScriptFolderOf(target!)!);
    }

    public Task DropOnto(DbNode dragged, DbNode? target) => DropOnto([dragged], target);

    /// <summary>Whether a drop of <paramref name="dragged"/> on <paramref name="target"/> moves anything (the pane's drag feedback).</summary>
    public bool CanDrop(IReadOnlyList<DbNode> dragged, DbNode? target)
    {
        if (!OneFamily(dragged) || target?.Kind == DbNodeKind.Pinned) return false;
        if (dragged[0].ScriptPath is null) return (target is null || target.ScriptPath is null) && CanMoveAllTo(dragged, GroupOf(target));
        return target is not null && ScriptFolderOf(target) is { } folder && CanMoveAllToFolder(dragged, folder); // script rows stay in the library
    }

    public bool CanDrop(DbNode dragged, DbNode? target) => CanDrop([dragged], target);

    /// <summary>Moves the rows that change place, one after another (their commits are merged into one).</summary>
    async Task MoveAllAsync(IReadOnlyList<DbNode> nodes, DbGroup? group, string? folder)
    {
        foreach (var n in Outermost(nodes))
        {
            if (folder is not null)
            {
                if (ParentFolder(n.ScriptPath!) == folder || Owner.Scripts.Find(n.ScriptPath!) is not { } entry) continue;
                await Owner.Scripts.MoveAsync(entry, folder.Length == 0 ? null : Owner.Scripts.Find(folder));
            }
            else if (CanMoveTo(n, group)) await MoveToGroupAsync(n, group);
        }
    }

    /// <summary>The group a drop on <paramref name="target"/> means: the group row itself, or the group an item there is in.</summary>
    DbGroup? GroupOf(DbNode? target) => target switch
    {
        { Kind: DbNodeKind.Group } => target.Group,
        { Kind: DbNodeKind.Connection } => target.Connection!.Group,
        { Kind: DbNodeKind.Query } => target.Query!.Group,
        { Kind: DbNodeKind.Diagram } => target.Diagram!.Group,
        { Parent: { } p } => GroupOf(p), // a row under a connection
        _ => null,
    };

    /// <summary>The script folder (path under scripts/, "" for the top) a library row stands for; null outside the library.</summary>
    static string? ScriptFolderOf(DbNode node) => node.Kind switch
    {
        DbNodeKind.Library => node.ScriptPath ?? "",
        DbNodeKind.Script when node.ScriptPath is { } p => p.LastIndexOf('/') is var i and >= 0 ? p[..i] : "",
        _ => null,
    };

    /// <summary>A SQL script in the script library: in the chosen script folder, else at the top of scripts/.</summary>
    [RelayCommand] Task NewSqlScript(DbNode? node) => Owner.Scripts.CreateAsync(node is null ? "" : ScriptFolderOf(node) ?? "", sql: true);

    /// <summary>A folder in the script library for SQL scripts: in the chosen script folder, else at the top of scripts/.</summary>
    [RelayCommand] Task NewScriptFolder(DbNode? node) => Owner.Scripts.NewFolderAsync(node is null ? "" : ScriptFolderOf(node) ?? "");

    /// <summary>Move to ▸ (the keyboard way to drag): the rows and their destination (a group, or a script folder for script rows).</summary>
    public sealed record MoveRequest(IReadOnlyList<DbNode> Nodes, DbGroup? Group, string? ScriptFolder);

    [RelayCommand]
    Task MoveTo(MoveRequest? request) => request is null ? Task.CompletedTask : MoveAllAsync(request.Nodes, request.Group, request.ScriptFolder);

    /// <summary>Where Move to can send <paramref name="nodes"/>: "Top level" and every group, or the library's folders for script rows.</summary>
    public IReadOnlyList<(string Label, MoveRequest Request)> MoveTargets(IReadOnlyList<DbNode> nodes)
    {
        if (!OneFamily(nodes)) return [];
        if (nodes[0].ScriptPath is not null)
        {
            var library = _roots.FirstOrDefault(r => r.Kind == DbNodeKind.Library);
            var folders = library is null ? [] : Walk(library).Where(n => n.IsScriptFolder).Select(n => n.ScriptPath!);
            return [.. folders.Prepend("").Where(f => CanMoveAllToFolder(nodes, f))
                .Select(f => (f.Length > 0 ? f : "SQL scripts (top)", new MoveRequest(nodes, null, f)))];
        }
        return [.. AllGroups().Select(g => (Group: (DbGroup?)g.Group, g.Label)).Prepend((Group: null, Label: "Top level"))
            .Where(g => CanMoveAllTo(nodes, g.Group)).Select(g => (g.Label, new MoveRequest(nodes, g.Group, null)))];
    }

    public IReadOnlyList<(string Label, MoveRequest Request)> MoveTargets(DbNode node) => MoveTargets([node]);

    /// <summary>The New / Edit connection dialog; saves when it closes with Save.</summary>
    public async Task EditConnectionAsync(DbConnectionModel? existing, DbGroup? group)
    {
        var vm = new ConnectionDialogViewModel(this, existing, group);
        if (await Ui.ShowDialogAsync(vm) != true) return;
        var (model, password, changed) = vm.Result();
        if (existing is not null && !SameTarget(model, existing)) Forget(existing);
        var (passphrase, passphraseChanged) = vm.PassphraseResult();
        await SaveConnectionAsync(model, vm.Group, password, changed, passphrase, passphraseChanged);
    }

    static bool SameTarget(DbConnectionModel x, DbConnectionModel y) => x.Engine == y.Engine && x.Host == y.Host && x.Port == y.Port
        && x.Database == y.Database && x.Username == y.Username && x.File == y.File && x.SslMode == y.SslMode && x.Options == y.Options && x.ReadOnly == y.ReadOnly
        && x.Settings == y.Settings;
}
