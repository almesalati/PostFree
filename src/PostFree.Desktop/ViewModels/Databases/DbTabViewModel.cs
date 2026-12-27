using System.Data.Common;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Sql;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Base of the database tabs (query, table data, object properties, dashboard): the connection and database they work on, and the
/// tab's own database session, opened on first use and reused (a query tab's transaction spans runs), closed with the tab.
/// Restored with the session (WorkspaceViewModel.Session.cs) by connection id; the connection may load after the tab.
/// </summary>
public abstract partial class DbTabViewModel : TabViewModel
{
    readonly SemaphoreSlim _sessionGate = new(1, 1);
    DbConnection? _session;
    SqlTarget? _sessionTarget;
    string? _sessionDatabase;

    protected DbTabViewModel(WorkspaceViewModel owner, DbConnectionModel? connection, string? database) : base(owner)
    {
        Connection = connection;
        Database = database;
        Databases.TreeChanged += OnTreeChanged;
    }

    public DatabasesViewModel Databases => Owner.Databases;

    /// <summary>A Fluent icon name for the tab header.</summary>
    public abstract string Icon { get; }

    [ObservableProperty] public partial DbConnectionModel? Connection { get; set; }
    [ObservableProperty] public partial string? Database { get; set; }

    /// <summary>The connection's engine (PostgreSQL when none is picked).</summary>
    public ISqlEngine Engine => SqlEngines.For(Connection?.Engine ?? DbEngine.Postgres);

    partial void OnConnectionChanged(DbConnectionModel? value) => OnTargetChanged();
    partial void OnDatabaseChanged(string? value) => OnTargetChanged();

    /// <summary>The workspace's connections, groups and saved queries were (re)read.</summary>
    protected virtual void OnTreeRead() { }

    /// <summary>A restored tab found its connection (<see cref="PendingConnectionId"/>): load what it shows.</summary>
    protected virtual void OnConnectionRestored() { }

    /// <summary>The connection or database changed (or the connection was re-read): the next use reopens the session if its target differs.</summary>
    protected virtual void OnTargetChanged() { }

    /// <summary>The connection isn't in the workspace any more (deleted, another branch, a file that couldn't be read): called before it is dropped.</summary>
    protected virtual void OnConnectionLost() { }

    /// <summary>The connection the tab waits for: a restored tab's until the workspace's connections are read (they load after the
    /// session), or one that went away, so the tab gets it back when it returns.</summary>
    public Guid? PendingConnectionId { get; set; }

    /// <summary>The workspace's connections were re-read: keep following ours by id (a rename, an edit), or wait for it when it is gone.</summary>
    void OnTreeChanged()
    {
        OnTreeRead();
        if (Connection is null && PendingConnectionId is { } pending && Databases.Tree.FindConnection(pending) is { } found)
        {
            Connection = found;
            OnConnectionRestored();
            return;
        }
        if (Connection is not { } c) return;
        var now = Databases.Tree.FindConnection(c.Id);
        if (ReferenceEquals(now, c)) return;
        if (now is null)
        {
            PendingConnectionId = c.Id;
            OnConnectionLost();
        }
        Connection = now;
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the pool with this tab's session, opened (or reopened: another environment, a broken
    /// connection) as needed. One call at a time; <paramref name="ct"/> cancels the database work too.
    /// </summary>
    protected async Task<T> WithSessionAsync<T>(Func<ISqlEngine, DbConnection, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        if (Connection is not { } c) throw new InvalidOperationException("Pick a connection first.");
        var target = Databases.Target(c);
        var engine = SqlEngines.For(c.Engine);
        var database = c.Engine == DbEngine.Postgres ? Database : null;
        return await Task.Run(async () =>
        {
            await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_session is not { State: System.Data.ConnectionState.Open } || _sessionTarget != target || _sessionDatabase != database)
                {
                    await BeforeSessionClosedAsync().ConfigureAwait(false);
                    if (_session is { } stale) await stale.DisposeAsync().ConfigureAwait(false);
                    _session = null;
                    _session = await engine.OpenAsync(target, database, ct).ConfigureAwait(false);
                    (_sessionTarget, _sessionDatabase) = (target, database);
                }
                return await work(engine, _session, ct).ConfigureAwait(false);
            }
            finally { _sessionGate.Release(); }
        }, ct);
    }

    /// <summary>Closes the session (on the pool, after any running work).</summary>
    protected void CloseSession() => _ = Task.Run(async () =>
    {
        await _sessionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await BeforeSessionClosedAsync().ConfigureAwait(false);
            if (_session is { } s) await s.DisposeAsync().ConfigureAwait(false);
            _session = null;
        }
        finally { _sessionGate.Release(); }
    });

    /// <summary>Pool, under the session gate: release what holds the session (an open reader).</summary>
    protected virtual Task BeforeSessionClosedAsync() => Task.CompletedTask;

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();

    public override void OnClosed()
    {
        Databases.TreeChanged -= OnTreeChanged;
        CloseSession();
        base.OnClosed();
    }

    /// <summary>"orders · app" for headers and the status line.</summary>
    public string TargetName => Connection is null ? "No connection" : Database is { Length: > 0 } d && Connection.Engine == DbEngine.Postgres ? $"{Connection.Name} · {d}" : Connection.Name;
}
