using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Sql;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Local session state in .postfree/session.json (gitignored): open tabs with their unsaved drafts, sub-tab and last response,
/// the active tab, tree expansion/selection, the sidebar search and its active collection (<paramref name="AllCollections"/>: the
/// all-collections view). Written atomically ~2s after the last change and on exit.
/// </summary>
public sealed record SessionFile(List<SessionTab> Tabs, int Active, List<Guid> Expanded, Guid? Selected, string Search,
    Guid? Collection = null, bool AllCollections = false)
{
    const string FileName = "session.json";
    public const int MaxResponseBody = 256 * 1024;

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string PathFor(string root) => Path.Combine(root, WorkspaceStore.LocalDir, FileName);

    /// <summary>Null when there is no session yet; throws JsonException when the file is corrupt.</summary>
    public static SessionFile? Read(string root) =>
        File.Exists(PathFor(root)) ? JsonSerializer.Deserialize<SessionFile>(File.ReadAllText(PathFor(root)), Json) : null;

    public void Write(string root)
    {
        var path = PathFor(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WorkspaceViewModel.WriteAtomic(path, JsonSerializer.Serialize(this, Json));
    }
}

/// <param name="Kind">"request", "folder", "environments" or "home".</param>
/// <param name="Draft">Unsaved edits as item JSON (dirty tabs only).</param>
/// <param name="BaseHash">Hash of the saved item the draft was made on: a different saved version on restore means it changed meanwhile.</param>
/// <param name="Database">Database tabs: the database (PostgreSQL); their connection id is <paramref name="ParentId"/>.</param>
/// <param name="Plugin">Plugin document tabs ("plugin"): which document, and what to show if the plugin is gone by the time the session is restored. The argument is in <paramref name="Draft"/>.</param>
public sealed record SessionTab(string Kind, Guid? Id, Guid? ParentId, int SubTab, string? Draft, string? BaseHash, SavedResponse? Response, int? GrpcTimeoutSeconds,
    string? Database = null, SessionPluginTab? Plugin = null);

public sealed record SessionPluginTab(string PluginId, string DocumentId, string Title, string? Icon);

public sealed record SavedResponse(int StatusCode, string ReasonPhrase, List<KeyValuePair<string, string>> Headers, byte[] Body,
    double ElapsedMs, double? TimeToFirstByteMs, string? ContentType, List<TestResult> Tests, List<string> Console, string? Error)
{
    /// <summary>Null when there is nothing to keep or the body is over <see cref="SessionFile.MaxResponseBody"/>.</summary>
    public static SavedResponse? From(ResponseViewModel? r)
    {
        if (r is null || r.Data?.Body.Length > SessionFile.MaxResponseBody) return null;
        var d = r.Data;
        return new(d?.StatusCode ?? 0, d?.ReasonPhrase ?? "", [.. d?.Headers ?? []], d?.Body ?? [], d?.Elapsed.TotalMilliseconds ?? 0,
            d?.TimeToFirstByte?.TotalMilliseconds, d?.ContentType, [.. r.Tests], [.. r.Console], r.Error);
    }

    public ResponseViewModel ToViewModel()
    {
        var data = Error is not null && Body.Length == 0 && StatusCode == 0 ? null
            : new ResponseData(StatusCode, ReasonPhrase, Headers, Body, TimeSpan.FromMilliseconds(ElapsedMs), ContentType)
            {
                TimeToFirstByte = TimeToFirstByteMs is { } t ? TimeSpan.FromMilliseconds(t) : null,
            };
        return new ResponseViewModel(data, Error, Tests, Console);
    }
}

public sealed partial class WorkspaceViewModel
{
    static readonly TimeSpan SessionDelay = TimeSpan.FromSeconds(2);

    IDisposable? _sessionTimer;
    bool _restoring;
    readonly Lock _sessionWrite = new();
    int _sessionCaptured, _sessionWritten;
    bool _keepSessionFile;

    /// <summary>Something the session file captures changed: write it ~2s after the last such change.</summary>
    public void SessionChanged()
    {
        if (_restoring) return;
        StopSessionTimer();
        _sessionTimer = Ui.StartTimer(SessionDelay, () => _ = SaveSessionAsync(), UiPriority.Background);
    }

    void StopSessionTimer()
    {
        _sessionTimer?.Dispose();
        _sessionTimer = null;
    }

    public SessionFile CaptureSession()
    {
        List<SessionTab> tabs = [];
        var active = -1;
        foreach (var tab in Tabs)
        {
            if ((CaptureScriptTab(tab) ?? CaptureTab(tab) ?? CaptureBrokerTab(tab) ?? CaptureProxmoxTab(tab) ?? CaptureAnsibleTab(tab)) is not { } saved) continue;
            if (tab == SelectedTab) active = tabs.Count;
            tabs.Add(saved);
        }
        return new(tabs, active, [.. _nodes.Values.Where(n => n.IsExpanded).Select(n => n.Item.Id)],
            _nodes.Values.FirstOrDefault(n => n.IsSelected)?.Item.Id, SearchText, Sidebar.ActiveState.Id, Sidebar.ActiveState.All);
    }

    static SessionTab? CaptureTab(TabViewModel tab) => tab switch
    {
        RequestTabViewModel r => new("request", r.ItemModel.Id, r.ItemModel.Parent?.Id, r.SubTab, r.DraftJson(), BaseHash(r),
            SavedResponse.From(r.Response), r.GrpcTimeoutSeconds),
        FolderTabViewModel f => new("folder", f.ItemModel.Id, f.ItemModel.Parent?.Id, f.SubTab, f.DraftJson(), BaseHash(f), null, null),
        // NOTE: environment drafts are not persisted: they hold secret current values in plain text.
        EnvironmentsTabViewModel e => new("environments", null, null, e.SubTab, null, null, null, null),
        WorkspaceHomeViewModel => new("home", null, null, 0, null, null, null, null),
        ToolsTabViewModel => new("tools", null, null, 0, null, null, null, null),
        PluginDocumentTabViewModel p => new("plugin", null, null, 0, p.Argument, null, null, null, null, new(p.PluginId, p.DocumentId, p.Title, p.Icon)),
        // Database tabs: the connection by id, the database; a query keeps its unsaved text, data and object tabs their object.
        SqlQueryTabViewModel q => new("sql", q.Saved?.Id ?? q.PendingSavedId, ConnectionIdOf(q), 0, q.IsDirty ? q.Sql : null, null, null, null, q.Database ?? q.RestoredDatabase),
        TableDataTabViewModel t => new("sql-data", null, ConnectionIdOf(t), 0, EncodeObject(t.Table), null, null, null, t.Database),
        DbObjectTabViewModel o => new("sql-object", null, ConnectionIdOf(o), 0, EncodeObject(o.Object), null, null, null, o.Database),
        DbDashboardTabViewModel d => new("sql-dashboard", null, ConnectionIdOf(d), 0, null, null, null, null, d.Database),
        InfraTabViewModel and not InfraItemViewModel and var i => new("infra", null, null, 0, i.View.ToString(), null, null, null),
        HostsTableTabViewModel => new("hosts-table", null, null, 0, null, null, null, null),
        ErdTabViewModel e => new("sql-erd", e.PendingDiagramId ?? e.DiagramId, ConnectionIdOf(e), 0, null, null, null, null, e.Database),
        _ => null,
    };

    static Guid? ConnectionIdOf(DbTabViewModel tab) => tab.Connection?.Id ?? tab.PendingConnectionId;

    // A database object as one line: kind, schema, table, name and detail, unit-separated (names can hold any other character);
    // all five, so a restored tab equals the explorer's object and opening it again focuses the tab.
    const char Unit = (char)0x1f;
    static string EncodeObject(DbObject o) => string.Join(Unit, o.Kind, o.Schema ?? "", o.Table ?? "", o.Name, o.Detail ?? "");

    static DbObject? DecodeObject(string? text) =>
        text?.Split(Unit) is [var kind, var schema, var table, var name, var detail] && Enum.TryParse<DbObjectKind>(kind, out var k)
            ? new DbObject(k, name, schema.Length > 0 ? schema : null, table.Length > 0 ? table : null, detail.Length > 0 ? detail : null) : null;

    /// <summary>A database tab: with its connection when it is read already, else waiting for it (connections load after the session).</summary>
    DbTabViewModel? RestoreDbTab(SessionTab saved)
    {
        var connection = saved.ParentId is { } cid ? Databases.Tree.FindConnection(cid) : null;
        var pending = connection is null ? saved.ParentId : null;
        switch (saved.Kind)
        {
            case "sql":
                var query = saved.Id is { } qid ? Databases.Tree.AllQueries().FirstOrDefault(q => q.Id == qid) : null;
                var tab = new SqlQueryTabViewModel(this, connection, saved.Database, query)
                {
                    PendingConnectionId = pending, RestoredDatabase = saved.Database, PendingSavedId = query is null ? saved.Id : null,
                };
                if (saved.Draft is { } sql) tab.RestoreText(sql);
                return tab;
            case "sql-data" when DecodeObject(saved.Draft) is { } table:
                return new TableDataTabViewModel(this, connection, saved.Database, table) { PendingConnectionId = pending };
            case "sql-object" when DecodeObject(saved.Draft) is { } obj:
                return new DbObjectTabViewModel(this, connection, saved.Database, obj) { PendingConnectionId = pending };
            case "sql-erd" when saved.Id is { } did:
                return Databases.Tree.AllDiagrams().FirstOrDefault(d => d.Id == did) is { } diagram
                    ? new ErdTabViewModel(this, connection, diagram) { PendingConnectionId = pending }
                    : new ErdTabViewModel(this, did);
            case "sql-dashboard" when connection is not null || pending is not null:
                return new DbDashboardTabViewModel(this, connection, saved.Database) { PendingConnectionId = pending };
            default:
                return null;
        }
    }

    /// <summary>Only a draft is compared with its saved item on restore: clean tabs (most of them) skip the hashing.</summary>
    static string? BaseHash(TabViewModel tab) => tab is { IsDirty: true, Item: TreeItem item } ? BaseHash(item) : null;

    static string BaseHash(TreeItem item) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ToJson(item))))[..16];

    /// <summary>Writes .postfree/session.json now (atomically), on this thread: exit and workspace switch. Failures only set a notice.</summary>
    public void SaveSessionNow()
    {
        StopSessionTimer();
        var t = Perf.Now;
        try { WriteSession(CaptureSession(), ++_sessionCaptured); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notice = $"Could not save the session: {ex.Message}";
        }
        Perf.Log("session saved", t);
    }

    /// <summary>Debounced save: captured here (it reads the tabs), serialized and written on the pool.</summary>
    internal async Task SaveSessionAsync()
    {
        StopSessionTimer();
        var (session, version) = (CaptureSession(), ++_sessionCaptured);
        try { await Task.Run(() => WriteSession(session, version)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notice = $"Could not save the session: {ex.Message}";
        }
    }

    /// <summary>One writer at a time, and never an older capture over a newer one.</summary>
    void WriteSession(SessionFile session, int version)
    {
        lock (_sessionWrite)
        {
            if (version <= _sessionWritten) return;
            if (_keepSessionFile) File.Copy(SessionFile.PathFor(Workspace.Root), SessionFile.PathFor(Workspace.Root) + ".bak", overwrite: true);
            _keepSessionFile = false;
            session.Write(Workspace.Root);
            _sessionWritten = version;
        }
    }

    void RestoreSession(SessionFile? session)
    {
        if (session is null) return;
        _restoring = true;
        try
        {
            foreach (var id in session.Expanded ?? []) if (FindItem(id) is { } i && FindNode(i) is { } n) n.IsExpanded = true;
            if (session.Selected is { } sel && FindItem(sel) is { } s && FindNode(s) is { } sn) sn.IsSelected = true;
            SearchText = session.Search ?? "";
            TabViewModel? front = null;
            var saved = session.Tabs ?? [];
            var failed = 0;
            for (var i = 0; i < saved.Count; i++) // some come back later (read from a file) or not at all: the positions shift
            {
                TabViewModel? tab;
                // Whatever is wrong with one saved tab (a draft another build wrote, a damaged file), the others and the workspace still open.
                try { tab = RestoreTab(saved[i], i == session.Active); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    failed++;
                    continue;
                }
                if (tab is null) continue;
                Tabs.Add(tab);
                if (i == session.Active) front = tab;
            }
            SelectedTab = front ?? Tabs.FirstOrDefault();
            if (failed > 0)
            {
                _keepSessionFile = true; // the next save would drop their drafts
                Notice = $"{Notice} {(failed == 1 ? "A tab" : $"{failed} tabs")} could not be restored; the previous session is kept in session.json.bak.".TrimStart();
            }
            // After the tabs: the remembered collection wins over the restored tab's one.
            Sidebar.RestoreActive(session.Collection, session.AllCollections);
        }
        finally { _restoring = false; }
    }

    /// <summary>What reopens a closed database or script tab (<see cref="ReopenTab"/>); null for the tabs reopened by their item.</summary>
    internal SessionTab? CaptureForReopen(TabViewModel tab) => CaptureScriptTab(tab) ?? (tab is DbTabViewModel ? CaptureTab(tab) : null);

    internal void ReopenTab(SessionTab saved)
    {
        if (saved is { Kind: "sql", Id: { } id } && Tabs.OfType<SqlQueryTabViewModel>().FirstOrDefault(t => t.Saved?.Id == id) is { } open) SelectedTab = open;
        else if (RestoreTab(saved, active: true) is { } tab)
        {
            Tabs.Add(tab);
            SelectedTab = tab;
        }
    }

    TabViewModel? RestoreTab(SessionTab saved, bool active)
    {
        if (saved.Kind.StartsWith("sql", StringComparison.Ordinal)) return RestoreDbTab(saved);
        if (saved.Kind.StartsWith("broker", StringComparison.Ordinal)) return RestoreBrokerTab(saved);
        if (saved.Kind.StartsWith("pve-", StringComparison.Ordinal)) return RestoreProxmoxTab(saved);
        if (saved.Kind == "script") return RestoreScriptTab(saved, active);
        if (saved.Kind.StartsWith("ansible-", StringComparison.Ordinal)) return RestoreAnsibleTab(saved);
        if (saved.Kind == "infra") return Enum.TryParse<InfraView>(saved.Draft, out var view) && view != InfraView.Item ? NewInfraTab(view) : null;
        if (saved.Kind == "hosts-table") return new HostsTableTabViewModel(this, Hosts);
        // Whether or not the plugin is still here: the tab says so when it is shown, and this run's session keeps it for when the plugin comes back.
        if (saved.Kind == "plugin") return saved.Plugin is { } p ? new PluginDocumentTabViewModel(this, p.PluginId, p.DocumentId, p.Title, p.Icon, saved.Draft) : null;
        TabViewModel? tab;
        switch (saved.Kind)
        {
            case "request":
                var request = saved.Id is { } rid ? FindItem(rid) as RequestItem : null;
                var orphan = request is null;
                if (orphan)
                {
                    // Deleted while the app was closed: keep the draft as a detached item the user can save as new.
                    if (saved.Draft is null || DetachedParent(saved.ParentId) is not { } parent) return null;
                    request = JsonSerializer.Deserialize<RequestItem>(saved.Draft, WorkspaceStore.Json)!;
                    request.Parent = parent;
                }
                var r = new RequestTabViewModel(this, request!);
                if (saved.GrpcTimeoutSeconds is { } timeout) r.GrpcTimeoutSeconds = timeout;
                if (saved.Response is { } response) r.Response = response.ToViewModel();
                tab = r;
                if (orphan) { r.LoadDraft(saved.Draft!); r.Remote = RemoteState.Deleted; }
                break;
            case "folder":
                if (saved.Id is not { } fid || FindItem(fid) is not Folder folder) return null;
                tab = new FolderTabViewModel(this, folder);
                break;
            case "environments":
                tab = new EnvironmentsTabViewModel(this);
                break;
            case "home":
                tab = new WorkspaceHomeViewModel(this);
                break;
            case "tools":
                tab = new ToolsTabViewModel(this);
                break;
            default:
                return null;
        }
        tab.SubTab = saved.SubTab;
        if (tab.Remote == RemoteState.None && saved.Draft is not null)
        {
            tab.LoadDraft(saved.Draft);
            if (tab.Item is TreeItem item && saved.BaseHash is { } hash && hash != BaseHash(item)) tab.Remote = RemoteState.Changed;
        }
        return tab;
    }

    Folder? DetachedParent(Guid? parentId) =>
        parentId is { } id && FindItem(id) is Folder f ? f : Workspace.Collections.FirstOrDefault();
}
