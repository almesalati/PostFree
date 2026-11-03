using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Erd;
using PostFree.Core.Sql;

namespace PostFree.Desktop.ViewModels;

/// <summary>One undoable edit of a diagram.</summary>
public sealed record ErdUndo(string Label, Action Undo, Action Redo);

/// <summary>A schema in the diagram's Schemas menu: shown or hidden.</summary>
public sealed partial class ErdSchemaToggle(ErdTabViewModel owner, string name) : ObservableObject
{
    public string Name { get; } = name;
    [ObservableProperty] public partial bool IsVisible { get; set; } = true;
    partial void OnIsVisibleChanged(bool value) => owner.SetSchemaVisible(Name, value);
}

/// <summary>
/// A diagram tab: the visualizer and designer of a database (or of a model without one). It keeps a working copy of its
/// <c>.erd.json</c> file, the model read from the database (<see cref="Live"/>), the pending design (the file's model) and the
/// scene the canvas draws. Scenes are built on the pool and swapped in; moves and styles change the scene in place. Every
/// change is undoable and saved through <see cref="DatabasesViewModel.SaveDiagramAsync"/> shortly after the last one.
/// </summary>
public sealed partial class ErdTabViewModel : DbTabViewModel
{
    ErdDiagram _diagram;
    string _savedHash;
    int _buildVersion;
    CancellationTokenSource? _saveDelay;
    int _saving;
    /// <summary>Hashes of the versions this tab wrote: a reload that brings one back is ours, not a remote change.</summary>
    readonly HashSet<string> _written = [];
    readonly List<ErdUndo> _undo = [], _redo = [];
    /// <summary>The last node of every table identity this tab has drawn: positions survive edits, renames and undo.</summary>
    readonly Dictionary<object, ErdNode> _known = new(ReferenceEqualityComparer.Instance);

    public ErdTabViewModel(WorkspaceViewModel owner, DbConnectionModel? connection, ErdDiagram diagram) : base(owner, connection, diagram.Database)
    {
        _diagram = Copy(diagram);
        if (_diagram.IsModelFirst) _diagram.Model ??= new ErdModel();
        _savedHash = diagram.Hash;
        Title = diagram.Name;
        if (_diagram.IsModelFirst) _ = RebuildAsync();
        else if (connection is not null) _ = Refresh();
    }

    /// <summary>A restored tab whose diagram file is read later (the explorer loads after the session).</summary>
    public ErdTabViewModel(WorkspaceViewModel owner, Guid pendingDiagram) : base(owner, null, null)
    {
        _diagram = new ErdDiagram { Id = pendingDiagram };
        _savedHash = "";
        PendingDiagramId = pendingDiagram;
        Title = "Diagram";
    }

    public Guid DiagramId => _diagram.Id;
    public Guid? PendingDiagramId { get; private set; }
    public ErdDiagram Diagram => _diagram;
    public override string Icon => "Organization";
    public NetworkJob Job { get; } = new();

    /// <summary>The model read from the database (null for a model-first diagram, or until it is read).</summary>
    public ErdModel? Live { get; private set; }

    /// <summary>What the canvas draws: the pending design, else the database.</summary>
    public ErdModel Model => _diagram.Model ?? Live ?? Empty;
    static readonly ErdModel Empty = new();

    public bool IsModelFirst => _diagram.IsModelFirst;
    public DbEngine EngineKind => Connection?.Engine ?? _diagram.Engine;
    public bool IsSqlite => EngineKind == DbEngine.Sqlite;
    public bool CanEdit => Scene is not null && (IsModelFirst || Live is not null);

    [ObservableProperty] public partial ErdScene? Scene { get; private set; }
    /// <summary>A connected diagram has changes the database doesn't have yet.</summary>
    [ObservableProperty] public partial bool HasDesign { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";
    public ObservableCollection<ErdSchemaToggle> Schemas { get; } = [];
    [ObservableProperty] public partial IReadOnlyList<string> EngineChoices { get; private set; } = ["PostgreSQL", "SQLite"];

    /// <summary>The scene changed in place (a move, a style, the selection): redraw.</summary>
    public event Action? Changed;
    /// <summary>Bring a table into view (search, a new table).</summary>
    public event Action<ErdNode>? RevealRequested;

    internal void RaiseChanged() => Changed?.Invoke();

    public bool ColorBySchema
    {
        get => _diagram.ColorBy == ErdColorBy.Schema;
        set
        {
            if (value == ColorBySchema) return;
            _diagram.ColorBy = value ? ErdColorBy.Schema : ErdColorBy.Table;
            OnPropertyChanged();
            Changed?.Invoke();
            ScheduleSave();
        }
    }

    public bool SnapToGrid
    {
        get => _diagram.SnapToGrid;
        set
        {
            if (value == SnapToGrid) return;
            _diagram.SnapToGrid = value;
            OnPropertyChanged();
            ScheduleSave();
        }
    }

    /// <summary>Model-first: the engine the DDL is written for.</summary>
    public int TargetEngine
    {
        get => _diagram.Engine == DbEngine.Sqlite ? 1 : 0;
        set
        {
            var engine = value == 1 ? DbEngine.Sqlite : DbEngine.Postgres;
            if (engine == _diagram.Engine || !IsModelFirst) return;
            _diagram.Engine = engine;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EngineKind));
            OnPropertyChanged(nameof(IsSqlite));
            Editor?.Refresh();
            ScheduleSave();
        }
    }

    static ErdDiagram Copy(ErdDiagram d) => new()
    {
        Id = d.Id, ConnectionId = d.ConnectionId, Database = d.Database, Engine = d.Engine, Schemas = d.Schemas?.ToList(),
        HiddenSchemas = d.HiddenSchemas?.ToList(), ColorBy = d.ColorBy, SnapToGrid = d.SnapToGrid,
        Tables = [.. d.Tables.Select(p => new ErdPlacement { Table = p.Table, X = p.X, Y = p.Y, Color = p.Color, Collapsed = p.Collapsed })],
        Notes = [.. d.Notes.Select(n => n.Clone())], Areas = [.. d.Areas.Select(a => a.Clone())], Model = d.Model?.Clone(),
        Name = d.Name, Path = d.Path, Group = d.Group, Hash = d.Hash,
    };

    // ---- Load and build ----

    /// <summary>Reads the database's tables (connected diagrams) and rebuilds the scene.</summary>
    [RelayCommand]
    Task Refresh() => IsModelFirst ? RebuildAsync() : Job.RunAsync(async ct =>
    {
        var t0 = Perf.Now;
        var schemas = _diagram.Schemas;
        var engine = EngineKind;
        var live = await WithSessionAsync((_, c, token) => ErdReader.ReadAsync(engine, c, schemas, token), ct);
        Perf.Log($"erd read ({live.Tables.Count} tables)", t0);
        Live = live;
        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(CanEdit));
        await RebuildAsync();
    });

    protected override void OnConnectionRestored() => _ = Refresh();

    /// <summary>Builds the scene of <see cref="Model"/> on the pool and swaps it in (a newer build wins).</summary>
    internal async Task RebuildAsync()
    {
        var version = ++_buildVersion;
        var model = Model;
        var shape = new ErdDiagram { Tables = Scene?.Placements() ?? _diagram.Tables, HiddenSchemas = _diagram.HiddenSchemas?.ToList() };
        var known = new Dictionary<object, ErdNode>(_known, ReferenceEqualityComparer.Instance);
        var firstLayout = Scene is null && _diagram.Tables.Count == 0;
        var t0 = Perf.Now;
        var scene = await Task.Run(() => ErdScene.Build(model, shape, known));
        if (version != _buildVersion) return;
        // A table moved while this was building: keep where it is now.
        List<ErdNode> moved = [];
        foreach (var n in scene.Nodes)
            if (known.TryGetValue(n.Table.Identity, out var was) && _known.TryGetValue(n.Table.Identity, out var now) && ReferenceEquals(was, now) && (n.X != now.X || n.Y != now.Y))
            {
                (n.X, n.Y) = (now.X, now.Y);
                moved.Add(n);
            }
        if (moved.Count > 0) scene.RerouteAround(moved);
        foreach (var n in scene.Nodes) _known[n.Table.Identity] = n;
        Scene = scene;
        Perf.Log($"erd scene ({scene.Nodes.Count} tables, {scene.Edges.Count} relationships)", t0);
        TableKeys = [.. scene.Nodes.Select(n => n.Key)];
        if (RevealPending is { } reveal && scene.Find(reveal) is { } pending)
        {
            RevealPending = null;
            RevealRequested?.Invoke(pending);
        }
        PendingFit = firstLayout || PendingFit;
        UpdateSchemas();
        UpdateStatus();
        PruneSelection();
        Editor?.Refresh();
        OnPropertyChanged(nameof(CanEdit));
        Changed?.Invoke();
        if (firstLayout && scene.Nodes.Count > 0) ScheduleSave(); // the first layout is kept: a new table later doesn't move the others
    }

    /// <summary>A table to bring into view once the next scene has it (a new table).</summary>
    internal string? RevealPending { get; set; }

    /// <summary>The next scene is new to the view: fit it in.</summary>
    public bool PendingFit { get; set; } = true;

    void UpdateSchemas()
    {
        var names = Scene?.Schemas ?? [];
        if (Schemas.Select(s => s.Name).SequenceEqual(names)) return;
        var hidden = _diagram.HiddenSchemas ?? [];
        Schemas.Clear();
        foreach (var name in names) Schemas.Add(new ErdSchemaToggle(this, name) { IsVisible = !hidden.Contains(name) });
        OnPropertyChanged(nameof(HasSchemas));
    }

    public bool HasSchemas => Schemas.Count > 1;

    internal void SetSchemaVisible(string schema, bool visible)
    {
        var hidden = _diagram.HiddenSchemas ?? [];
        if (visible == !hidden.Contains(schema)) return;
        if (visible) hidden.Remove(schema);
        else hidden.Add(schema);
        _diagram.HiddenSchemas = hidden.Count > 0 ? hidden : null;
        ScheduleSave();
        _ = RebuildAsync();
    }

    void UpdateStatus()
    {
        var s = Scene;
        var tables = s?.Nodes.Count(n => !n.Table.IsView) ?? 0;
        var views = s?.Nodes.Count(n => n.Table.IsView) ?? 0;
        Status = s is null ? "" : $"{tables} table{(tables == 1 ? "" : "s")}{(views > 0 ? $", {views} view{(views == 1 ? "" : "s")}" : "")}, {s.Edges.Count} relationship{(s.Edges.Count == 1 ? "" : "s")}"
            + (HasDesign ? " · changes not applied" : "");
    }

    // ---- Undo ----

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string UndoTip => _undo.Count > 0 ? $"Undo {_undo[^1].Label}" : "Nothing to undo";
    public string RedoTip => _redo.Count > 0 ? $"Redo {_redo[^1].Label}" : "Nothing to redo";

    internal void Push(ErdUndo edit)
    {
        _undo.Add(edit);
        if (_undo.Count > 200) _undo.RemoveAt(0);
        _redo.Clear();
        UndoChanged();
    }

    /// <summary>Replaces the last edit (consecutive nudges are one undo step).</summary>
    internal bool TryMergeLast(string label, Func<ErdUndo, ErdUndo?> merge)
    {
        if (_undo.Count == 0 || _redo.Count > 0 || _undo[^1].Label != label || merge(_undo[^1]) is not { } merged) return false;
        _undo[^1] = merged;
        return true;
    }

    void UndoChanged()
    {
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(UndoTip));
        OnPropertyChanged(nameof(RedoTip));
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    public void Undo()
    {
        if (_undo.Count == 0) return;
        var edit = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        edit.Undo();
        _redo.Add(edit);
        UndoChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    public void Redo()
    {
        if (_redo.Count == 0) return;
        var edit = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        edit.Redo();
        _undo.Add(edit);
        UndoChanged();
    }

    // ---- Save ----

    /// <summary>Writes the diagram ~0.6 s after the last change (one file write for a burst of nudges).</summary>
    internal void ScheduleSave()
    {
        _saveDelay?.Cancel();
        var cts = _saveDelay = new CancellationTokenSource();
        _ = Task.Delay(600, cts.Token).ContinueWith(t => { if (!t.IsCanceled) Ui.Post(() => _ = SaveNowAsync()); }, TaskScheduler.Default);
    }

    /// <summary>Saves now (UI thread: snapshots the diagram; the pool serializes and writes it).</summary>
    public async Task SaveNowAsync()
    {
        if (PendingDiagramId is not null) return;
        _saveDelay?.Cancel();
        var copy = new ErdDiagram
        {
            Id = _diagram.Id, ConnectionId = _diagram.ConnectionId, Database = _diagram.Database, Engine = EngineKind, Schemas = _diagram.Schemas?.ToList(),
            HiddenSchemas = _diagram.HiddenSchemas?.ToList(), ColorBy = _diagram.ColorBy, SnapToGrid = _diagram.SnapToGrid,
            Tables = Scene?.Placements() ?? [.. _diagram.Tables], Notes = [.. _diagram.Notes.Select(n => n.Clone())], Areas = [.. _diagram.Areas.Select(a => a.Clone())],
            // The design's tables are never changed in place (edits clone them): a new list of the same tables is a snapshot.
            Model = _diagram.Model?.Shallow(), Name = _diagram.Name, Path = _diagram.Path, Group = _diagram.Group,
        };
        _diagram.Tables = [.. copy.Tables]; // the copy is sorted on the pool: not a list the UI thread reads
        _saving++;
        try
        {
            if (await Databases.SaveDiagramAsync(copy) is { } saved)
            {
                (_diagram.Path, _savedHash) = (saved.Path, saved.Hash);
                if (_written.Count > 64) _written.Clear();
                _written.Add(saved.Hash);
            }
        }
        finally { _saving--; }
    }

    // ---- Explorer and remote changes ----

    protected override void OnTreeRead()
    {
        var found = Databases.Tree.AllDiagrams().FirstOrDefault(d => d.Id == _diagram.Id);
        if (PendingDiagramId is not null)
        {
            if (found is null) return;
            PendingDiagramId = null;
            _diagram = Copy(found);
            if (_diagram.IsModelFirst) _diagram.Model ??= new ErdModel();
            _savedHash = found.Hash;
            Title = found.Name;
            Connection = found.ConnectionId is { } cid ? Databases.Tree.FindConnection(cid) : null;
            Database = found.Database;
            Notify();
            _ = Refresh();
            return;
        }
        if (found is null)
        {
            // Deleted (here or by a teammate) while open: the tab goes too, unless it was never saved.
            if (_diagram.Path.Length > 0 && _saving == 0) _ = Owner.CloseTabAsync(this);
            return;
        }
        (_diagram.Name, _diagram.Path, _diagram.Group) = (found.Name, found.Path, found.Group);
        Title = found.Name;
        if (_saving > 0 || found.Hash == _savedHash || _written.Contains(found.Hash)) return;
        // Someone else's version (a pull, a teammate): take it; the history no longer applies.
        var targetChanged = found.Database != _diagram.Database || !(found.Schemas ?? []).SequenceEqual(_diagram.Schemas ?? []);
        _diagram = Copy(found);
        if (_diagram.IsModelFirst) _diagram.Model ??= new ErdModel();
        _savedHash = found.Hash;
        _known.Clear();
        _undo.Clear();
        _redo.Clear();
        UndoChanged();
        Notify();
        Scene = null;
        _ = targetChanged ? Refresh() : RebuildAsync();
    }

    void Notify()
    {
        HasDesign = !IsModelFirst && _diagram.Model is not null;
        OnPropertyChanged(nameof(ColorBySchema));
        OnPropertyChanged(nameof(SnapToGrid));
        OnPropertyChanged(nameof(TargetEngine));
        OnPropertyChanged(nameof(IsModelFirst));
        OnPropertyChanged(nameof(EngineKind));
        OnPropertyChanged(nameof(IsSqlite));
        OnPropertyChanged(nameof(Model));
    }

    public override void OnClosed()
    {
        // A pending save still runs: closing the tab right after a move keeps the move.
        if (_saveDelay is { IsCancellationRequested: false }) _ = SaveNowAsync();
        base.OnClosed();
    }
}
