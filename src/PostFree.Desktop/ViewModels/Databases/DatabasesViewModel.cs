using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Data.Common;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Http;
using PostFree.Core.Sql;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The workspace's databases (<see cref="WorkspaceViewModel.Databases"/>): the server groups, connections and saved queries under
/// databases/, the explorer rows, passwords (local state only), and the metadata connections the explorer and autocomplete share.
/// File writes run on the pool one at a time; after each the tree is read again and replaces the old one on the UI thread (a few
/// small files), which is also how git pulls and teammates' changes land.
/// </summary>
public sealed partial class DatabasesViewModel : ObservableObject, IRecipient<WorkspaceChanged>
{
    readonly SemaphoreSlim _gate = new(1, 1);
    Task _tail = Task.CompletedTask;
    /// <summary>Connection name → (model, password) for <c>pf.sql.query</c>, read on script threads: replaced whole, never mutated.</summary>
    volatile IReadOnlyDictionary<string, (DbConnectionModel Connection, string? Password, string? Passphrase)> _scriptTargets =
        new Dictionary<string, (DbConnectionModel, string?, string?)>();

    public DatabasesViewModel(WorkspaceViewModel owner)
    {
        Owner = owner;
        WeakReferenceMessenger.Default.Register(this);
    }

    public WorkspaceViewModel Owner { get; }
    public string Root => Owner.Workspace.Root;
    public DatabaseTree Tree { get; private set; } = new();
    public bool IsLoaded { get; private set; }

    /// <summary>Every connection (pickers), in tree order.</summary>
    [ObservableProperty] public partial IReadOnlyList<DbConnectionModel> Connections { get; private set; } = [];
    [ObservableProperty] public partial bool IsEmpty { get; private set; } = true;

    /// <summary>The tree was replaced (UI thread): tabs re-find their connection by id.</summary>
    public event Action? TreeChanged;

    /// <summary>Completes when queued file work has finished.</summary>
    public Task WhenIdle => _tail;

    T Track<T>(T task) where T : Task
    {
        _tail = _tail.IsCompleted ? task : Task.WhenAll(_tail, task);
        return task;
    }

    // ---- Load ----

    /// <summary>Reads databases/ on the pool and swaps the tree in.</summary>
    public Task ReloadAsync() => Track(Locked(() => Task.CompletedTask));

    public void Receive(WorkspaceChanged m)
    {
        if (m.Workspace == Owner && m.Kind == ChangeKind.Reloaded) _ = ReloadAsync();
    }

    bool _pinsWatched;

    /// <summary>Pinning or unpinning a connection rebuilds the rows (the Pinned section); hooked on the first load.</summary>
    void WatchPins()
    {
        if (_pinsWatched) return;
        _pinsWatched = true;
        Owner.Pins.Changed += key => { if (IsLoaded && key.StartsWith(Pins.ConnectionKind, StringComparison.Ordinal)) RebuildRows(); };
    }

    /// <summary>Runs <paramref name="write"/> on the pool under the gate, then re-reads the tree; file errors become an alert.</summary>
    async Task Locked(Func<Task> write, string? commit = null)
    {
        await _gate.WaitAsync();
        try
        {
            var t0 = Perf.Now;
            DatabaseTree tree;
            try
            {
                await write();
                var before = Tree;
                tree = await Task.Run(() => KeepUnchanged(before, Owner.Store.LoadDatabases()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                _ = Ui.AlertAsync("PostFree", ex.Message);
                return;
            }
            Apply(tree);
            Perf.Log($"databases load + apply ({tree.AllConnections().Count()})", t0);
            if (commit is not null) Owner.Changed(commit);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Pool: puts the connections whose file didn't change back into the new tree as the objects the tabs and pickers hold, so
    /// saving a query (or anything else that re-reads the tree) isn't a change of connection for them.
    /// </summary>
    static DatabaseTree KeepUnchanged(DatabaseTree before, DatabaseTree tree)
    {
        var old = before.AllConnections().ToDictionary(c => c.Id);
        foreach (var group in tree.AllGroups().Prepend(tree.Root))
            for (var i = 0; i < group.Connections.Count; i++)
                if (group.Connections[i] is var read && old.GetValueOrDefault(read.Id) is { } known && known.Path == read.Path && Json(known) == Json(read))
                    group.Connections[i] = known;
        return tree;

        static string Json(DbConnectionModel c) => JsonSerializer.Serialize(c, Core.Storage.WorkspaceStore.Json);
    }

    void Apply(DatabaseTree tree)
    {
        WatchPins();
        Tree = tree;
        IsLoaded = true;
        foreach (var group in tree.AllGroups().Prepend(tree.Root))
            foreach (var c in group.Connections) c.Group = group; // the kept ones still point into the old tree
        List<DbConnectionModel> connections = [.. tree.AllConnections()];
        if (!connections.SequenceEqual(Connections)) Connections = connections; // the pickers keep their list
        if (tree.Notices.Count > 0) Owner.Notice = $"Databases: {string.Join(" ", tree.Notices)}";
        RefreshScriptTargets();
        RebuildRows(); // and IsEmpty
        TreeChanged?.Invoke();
    }

    /// <summary>A remote change (realtime) to a file under databases/: put it on disk as given, then re-read.</summary>
    internal bool ApplyRemote(string path, string? content, string? movedTo = null)
    {
        if (!ApplyRemoteFile(path, content, movedTo)) return false;
        _ = ReloadAsync();
        return true;
    }

    /// <summary>Puts a remote change on disk: a move, a delete (<paramref name="content"/> null) or new content; false when the disk refused.</summary>
    internal static bool ApplyRemoteFile(string path, string? content, string? movedTo = null)
    {
        try
        {
            if (movedTo is not null)
            {
                if (Directory.Exists(path) && !Directory.Exists(movedTo)) Directory.Move(path, movedTo);
                else if (File.Exists(path) && !File.Exists(movedTo))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(movedTo)!);
                    File.Move(path, movedTo);
                }
            }
            else if (content is null)
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                else if (File.Exists(path)) File.Delete(path);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (!File.Exists(path) || File.ReadAllText(path) != content) WorkspaceViewModel.WriteAtomic(path, content);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        return true;
    }

    // ---- Writes ----

    /// <summary>The directory a group's items live in (the top level for null).</summary>
    public string DirOf(DbGroup? group) => group is null || group.Path.Length == 0 ? Owner.Store.DatabasesPath : group.Path;

    public async Task NewGroupAsync(DbGroup? parent)
    {
        if (await Ui.InputAsync("New group", "A folder for connections, such as Production or Staging.", "Group name", "New group", "Create") is not { Length: > 0 } name) return;
        var dir = DirOf(parent);
        await Track(Locked(() => Task.Run(() => Owner.Store.Save(new DbGroup { Name = name.Trim(), Seq = NextSeq(parent) }, dir)), $"Add database group {name}"));
    }

    int NextSeq(DbGroup? parent)
    {
        var g = parent ?? Tree.Root;
        return g.Groups.Select(x => x.Seq).Concat(g.Connections.Select(c => c.Seq)).DefaultIfEmpty(-1).Max() + 1;
    }

    /// <summary>Saves a connection (a copy the dialog edited) into <paramref name="group"/>; the password goes to local state only.</summary>
    public Task SaveConnectionAsync(DbConnectionModel connection, DbGroup? group, string? password, bool passwordChanged, string? passphrase = null, bool passphraseChanged = false)
    {
        if (passwordChanged) SetPassword(connection.Id, password);
        if (passphraseChanged) SetSecret(connection.Id, PassphraseKey, passphrase);
        if (connection.Path.Length == 0) connection.Seq = NextSeq(group);
        var dir = DirOf(group);
        return Track(Locked(() => Task.Run(() => Owner.Store.Save(connection, dir)), $"Save connection {connection.Name}"));
    }

    /// <summary>Moves a connection to another group (drag and drop, Move to); its saved queries in the same folder move with it.</summary>
    public Task MoveAsync(DbConnectionModel connection, DbGroup? target)
    {
        if (ReferenceEquals(connection.Group, target) || connection.Group == Tree.Root && target is null) return Task.CompletedTask;
        var copy = Clone(connection);
        var queries = Tree.AllQueries().Where(q => q.ConnectionId == connection.Id && q.Group == connection.Group).Select(CloneQuery).ToList();
        var dir = DirOf(target);
        copy.Seq = NextSeq(target);
        return Track(Locked(() => Task.Run(() =>
        {
            Owner.Store.Save(copy, dir);
            foreach (var q in queries) Owner.Store.Save(q, dir);
        }), $"Move connection {connection.Name}"));
    }

    /// <summary>
    /// Moves a group, connection, saved query or diagram into <paramref name="target"/> (null: the top level). Nothing happens when
    /// it is already there, or a group would go into itself.
    /// </summary>
    public Task MoveToGroupAsync(DbNode node, DbGroup? target)
    {
        if (target == Tree.Root) target = null;
        if (!CanMoveTo(node, target)) return Task.CompletedTask;
        var dir = DirOf(target);
        switch (node.Kind)
        {
            case DbNodeKind.Connection:
                return MoveAsync(node.Connection!, target);
            case DbNodeKind.Group:
                var g = new DbGroup { Id = node.Group!.Id, Name = node.Group.Name, Seq = NextSeq(target), Path = node.Group.Path };
                return Track(Locked(() => Task.Run(() => Owner.Store.Save(g, dir)), $"Move database group {g.Name}"));
            case DbNodeKind.Query:
                var q = CloneQuery(node.Query!);
                return Track(Locked(() => Task.Run(() => Owner.Store.Save(q, dir)), $"Move query {q.Name}"));
            case DbNodeKind.Diagram:
                return RelocateDiagramAsync(node.Diagram!, node.Diagram!.Name, dir, $"Move diagram {node.Diagram.Name}");
            default:
                return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Puts groups and connections in front of <paramref name="before"/> (a group or connection row), in its group: only the files
    /// whose place changed are written; a connection that changes group takes its saved queries in the same folder along.
    /// </summary>
    public Task PlaceBeforeAsync(IReadOnlyList<DbNode> nodes, DbNode before)
    {
        if (!CanPlaceBefore(nodes, before)) return Task.CompletedTask;
        var target = (before.Kind == DbNodeKind.Group ? before.Group!.Parent : before.Connection!.Group) is { } p && p != Tree.Root ? p : null;
        var parent = target ?? Tree.Root;
        var keys = nodes.Select(n => n.Key).ToHashSet(StringComparer.Ordinal);
        bool Inside(DbNode n) { for (var q = n.Parent; q is not null; q = q.Parent) if (keys.Contains(q.Key)) return true; return false; }
        var outer = nodes.Where(n => !Inside(n)).ToList();
        var groups = outer.Where(n => n.Kind == DbNodeKind.Group).Select(n => n.Group!).ToList();
        var connections = outer.Where(n => n.Kind == DbNodeKind.Connection).Select(n => n.Connection!).ToList();
        var moved = groups.Select(g => g.Id).Concat(connections.Select(c => c.Id)).ToHashSet();
        var beforeId = before.Kind == DbNodeKind.Group ? before.Group!.Id : before.Connection!.Id;
        var groupOrder = SeqOrder.Arrange(parent.Groups, groups, g => g.Id, beforeId);
        var connectionOrder = SeqOrder.Arrange(parent.Connections, connections, c => c.Id, beforeId);
        var queries = connections.Where(c => !ReferenceEquals(c.Group, parent))
            .SelectMany(c => Tree.AllQueries().Where(q => q.ConnectionId == c.Id && q.Group == c.Group)).Select(CloneQuery).ToList();
        var dir = DirOf(target);
        return Track(Locked(() => Task.Run(() =>
        {
            SeqOrder.Renumber(groupOrder, g => g.Id, g => g.Seq, moved, (g, seq) => Owner.Store.Save(new DbGroup { Id = g.Id, Name = g.Name, Seq = seq, Path = g.Path }, dir));
            SeqOrder.Renumber(connectionOrder, c => c.Id, c => c.Seq, moved, (c, seq) =>
            {
                var copy = Clone(c);
                copy.Seq = seq;
                Owner.Store.Save(copy, dir);
            });
            foreach (var q in queries) Owner.Store.Save(q, dir);
        }), outer.Count == 1 ? $"Move {outer[0].Name}" : $"Move {outer.Count} database items"));
    }

    /// <summary>Groups and connections only (the rows with an order), not in front of themselves, no group into itself.</summary>
    public bool CanPlaceBefore(IReadOnlyList<DbNode> nodes, DbNode before)
    {
        if (before.Kind is not (DbNodeKind.Group or DbNodeKind.Connection) || nodes.Count == 0) return false;
        if (nodes.Any(n => n.Kind is not (DbNodeKind.Group or DbNodeKind.Connection) || n.Key == before.Key)) return false;
        var into = before.Kind == DbNodeKind.Group ? before.Group!.Parent : before.Connection!.Group;
        foreach (var n in nodes.Where(n => n.Kind == DbNodeKind.Group))
            for (var g = into; g is not null; g = g.Parent)
                if (ReferenceEquals(g, n.Group)) return false;
        return true;
    }

    /// <summary>Whether <paramref name="node"/> can move into <paramref name="target"/> (null: the top level).</summary>
    public bool CanMoveTo(DbNode node, DbGroup? target)
    {
        var current = node.Kind switch
        {
            DbNodeKind.Group => node.Group!.Parent,
            DbNodeKind.Connection => node.Connection!.Group,
            DbNodeKind.Query => node.Query!.Group,
            DbNodeKind.Diagram => node.Diagram!.Group,
            _ => null,
        };
        if (node.Kind is not (DbNodeKind.Group or DbNodeKind.Connection or DbNodeKind.Query or DbNodeKind.Diagram)) return false;
        if (current == Tree.Root) current = null;
        if (target == Tree.Root) target = null;
        if (ReferenceEquals(current, target)) return false;
        if (node.Kind == DbNodeKind.Group) // not into itself or a group inside it
            for (var g = target; g is not null; g = g.Parent)
                if (ReferenceEquals(g, node.Group)) return false;
        return true;
    }

    /// <summary>Every group, depth-first with its path ("Production / EU"), for the Move to menu.</summary>
    public IEnumerable<(DbGroup Group, string Label)> AllGroups()
    {
        IEnumerable<(DbGroup, string)> Walk(DbGroup g, string prefix) =>
            g.Groups.SelectMany(c => Walk(c, prefix + c.Name + " / ").Prepend((c, prefix + c.Name)));
        return Walk(Tree.Root, "");
    }

    /// <summary>Saves a query (new: in its connection's folder); returns the saved copy (its path and id), or null on failure.</summary>
    public async Task<SavedQuery?> SaveQueryAsync(SavedQuery query)
    {
        var dir = query.Path.Length > 0 ? Path.GetDirectoryName(query.Path)! : DirOf(query.ConnectionId is { } id ? Tree.FindConnection(id)?.Group : null);
        var copy = CloneQuery(query);
        var ok = false;
        await Track(Locked(() => Task.Run(() =>
        {
            Owner.Store.Save(copy, dir);
            ok = true;
        }), $"Save query {query.Name}"));
        return ok ? copy : null;
    }

    public async Task RenameAsync(DbNode node)
    {
        if (node.ScriptPath is { } scriptPath) // the script library's own rename (open tabs follow)
        {
            if (Owner.Scripts.Find(scriptPath) is { } entry) await Owner.Scripts.RenameCommand.ExecuteAsync(entry);
            return;
        }
        var current = node.Kind == DbNodeKind.Diagram ? node.Diagram?.Name : node.Group?.Name ?? node.Connection?.Name ?? node.Query?.Name;
        if (current is null || !node.IsEditable) return;
        if (await Ui.InputAsync("Rename", "New name:", "Name", current, "Rename") is not { Length: > 0 } name || name == current) return;
        name = name.Trim();
        switch (node.Kind)
        {
            case DbNodeKind.Group:
                var g = new DbGroup { Id = node.Group!.Id, Name = name, Seq = node.Group.Seq, Path = node.Group.Path };
                var parentDir = Path.GetDirectoryName(g.Path)!;
                await Track(Locked(() => Task.Run(() => Owner.Store.Save(g, parentDir)), $"Rename database group {name}"));
                break;
            case DbNodeKind.Diagram:
                await RenameDiagramAsync(node.Diagram!, name);
                break;
            case DbNodeKind.Connection:
                var c = Clone(node.Connection!);
                c.Name = name;
                await Track(Locked(() => Task.Run(() => Owner.Store.Save(c, Path.GetDirectoryName(c.Path)!)), $"Rename connection {name}"));
                break;
            default:
                var q = CloneQuery(node.Query!);
                q.Name = name;
                await Track(Locked(() => Task.Run(() => Owner.Store.Save(q, Path.GetDirectoryName(q.Path)!)), $"Rename query {name}"));
                break;
        }
    }

    public async Task DeleteAsync(DbNode node)
    {
        if (node.ScriptPath is { Length: > 0 } scriptPath)
        {
            if (Owner.Scripts.Find(scriptPath) is { } entry) await Owner.Scripts.DeleteCommand.ExecuteAsync(entry);
            return;
        }
        var (what, name, path) = node.Kind switch
        {
            DbNodeKind.Group => ("group", node.Group!.Name, node.Group.Path),
            DbNodeKind.Connection => ("connection", node.Connection!.Name, node.Connection.Path),
            DbNodeKind.Query => ("saved query", node.Query!.Name, node.Query.Path),
            DbNodeKind.Diagram => ("diagram", node.Diagram!.Name, node.Diagram.Path),
            _ => ("", "", ""),
        };
        if (path.Length == 0) return;
        var extra = node.Kind == DbNodeKind.Group ? " and every connection and query in it" : "";
        if (!await Ui.ConfirmAsync($"Delete {what}", $"Delete \"{name}\"{extra} from the workspace? The database itself is not touched.", "Delete", danger: true)) return;
        if (node.Connection is { } conn && node.Kind == DbNodeKind.Connection)
        {
            SetPassword(conn.Id, null);
            SetSecret(conn.Id, PassphraseKey, null);
        }
        await Track(Locked(() => Task.Run(() => Owner.Store.DeleteDatabaseItem(path)), $"Delete {what} {name}"));
    }

    public static DbConnectionModel Clone(DbConnectionModel c)
    {
        var copy = JsonSerializer.Deserialize<DbConnectionModel>(JsonSerializer.Serialize(c, Core.Storage.WorkspaceStore.Json), Core.Storage.WorkspaceStore.Json)!;
        (copy.Path, copy.Group) = (c.Path, c.Group);
        return copy;
    }

    static SavedQuery CloneQuery(SavedQuery q) => new() { Id = q.Id, ConnectionId = q.ConnectionId, Database = q.Database, Name = q.Name, Sql = q.Sql, Path = q.Path, Group = q.Group };

    // ---- Passwords and targets ----

    const string PasswordKey = "password", PassphraseKey = "sslKeyPassphrase";

    public string? Password(DbConnectionModel c) => Owner.State.CurrentValues(c.Id).GetValueOrDefault(PasswordKey);

    /// <summary>The SSL client key's passphrase (local state, like the password).</summary>
    public string? Passphrase(DbConnectionModel c) => Owner.State.CurrentValues(c.Id).GetValueOrDefault(PassphraseKey);

    public void SetPassword(Guid id, string? password) => SetSecret(id, PasswordKey, password);

    void SetSecret(Guid id, string key, string? value)
    {
        if (string.IsNullOrEmpty(value)) Owner.State.Remove(id, key);
        else Owner.State.Set(id, key, value, secret: true);
        Owner.SaveState();
        RefreshScriptTargets();
    }

    /// <summary>Globals, the inventory's values, then the active environment with its current values: what <c>{{…}}</c> in a connection means.</summary>
    public VariableContext Variables()
    {
        var vars = new VariableContext();
        foreach (var kv in Owner.Workspace.Info.Globals.Where(k => k.Enabled)) vars.Globals[kv.Key] = kv.Value;
        vars.AddInfra(Owner.Workspace);
        if (Owner.ActiveEnvironment is { } env) vars.AddEnvironment(env, Owner.State.CurrentValues(env.Id));
        return vars;
    }

    /// <summary>The connection as it opens now (UI thread: reads the active environment and the password).</summary>
    public SqlTarget Target(DbConnectionModel c) => SqlTarget.From(c, Password(c), Variables().Resolve, Root, Passphrase(c));

    void RefreshScriptTargets()
    {
        Dictionary<string, (DbConnectionModel, string?, string?)> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (var c in Tree.AllConnections()) map.TryAdd(c.Name, (c, Password(c), Passphrase(c)));
        _scriptTargets = map;
    }

    /// <summary><see cref="Core.Http.HttpEngine.SqlConnections"/>: any thread.</summary>
    public SqlTarget? ResolveForScript(string name, Func<string, string> resolve) =>
        _scriptTargets.TryGetValue(name, out var t) ? SqlTarget.From(t.Connection, t.Password, resolve, Root, t.Passphrase) : null;

    // ---- Metadata connections (explorer, autocomplete, properties) ----

    sealed class MetaSession
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public DbConnection? Connection;
        public SqlTarget? Target;
    }

    readonly ConcurrentDictionary<(Guid, string), MetaSession> _sessions = new();
    readonly ConcurrentDictionary<(Guid, string), Task<SqlSchema>> _schemas = new();

    /// <summary>
    /// Runs <paramref name="work"/> on the pool with the metadata connection of (connection, database), opened on first use and
    /// reopened when the target changed (another environment) or the connection broke. One call at a time per connection.
    /// </summary>
    public async Task<T> MetadataAsync<T>(DbConnectionModel c, string? database, Func<ISqlEngine, DbConnection, CancellationToken, Task<T>> work, CancellationToken ct = default)
    {
        var target = Target(c);
        var engine = SqlEngines.For(c.Engine);
        var session = _sessions.GetOrAdd((c.Id, database ?? ""), _ => new MetaSession());
        return await Task.Run(async () =>
        {
            await session.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (session.Connection is { State: System.Data.ConnectionState.Open } open && session.Target == target)
                {
                    try { return await work(engine, open, ct).ConfigureAwait(false); }
                    catch (DbException) when (open.State != System.Data.ConnectionState.Open) { } // broke: reopen once below
                }
                if (session.Connection is { } stale) await stale.DisposeAsync().ConfigureAwait(false);
                session.Connection = null;
                session.Connection = await engine.OpenAsync(target, database, ct).ConfigureAwait(false);
                session.Target = target;
                return await work(engine, session.Connection, ct).ConfigureAwait(false);
            }
            finally { session.Gate.Release(); }
        }, ct);
    }

    /// <summary>What autocomplete knows about (connection, database), loaded once (Refresh in the explorer reloads it).</summary>
    public Task<SqlSchema> SchemaAsync(DbConnectionModel c, string? database, bool refresh = false)
    {
        var key = (c.Id, database ?? "");
        if (refresh) _schemas.TryRemove(key, out _);
        var task = _schemas.GetOrAdd(key, _ => MetadataAsync(c, database, (e, conn, ct) => e.SchemaAsync(conn, ct)));
        if (task.IsFaulted) _schemas.TryRemove(key, out _); // retried next time
        return task;
    }

    /// <summary>Forgets cached schemas and closes the metadata connections of <paramref name="c"/> (all of them when null).</summary>
    public void Forget(DbConnectionModel? c)
    {
        foreach (var key in _schemas.Keys.Where(k => c is null || k.Item1 == c.Id)) _schemas.TryRemove(key, out _);
        foreach (var (key, session) in _sessions.Where(s => c is null || s.Key.Item1 == c.Id).ToList())
        {
            _sessions.TryRemove(key, out _);
            _ = Task.Run(async () =>
            {
                await session.Gate.WaitAsync().ConfigureAwait(false);
                if (session.Connection is { } conn) await conn.DisposeAsync().ConfigureAwait(false);
            });
        }
    }

    /// <summary>The workspace closes: every metadata connection.</summary>
    internal void Close()
    {
        Forget(null);
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }
}
