using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Erd;
using PostFree.Core.Sql;

namespace PostFree.Desktop.ViewModels;

/// <summary>The designer: selection, moves, styles, model edits, notes and areas, search, and Changes → SQL.</summary>
public sealed partial class ErdTabViewModel
{
    readonly HashSet<string> _selected = new(StringComparer.Ordinal);
    readonly HashSet<Guid> _selectedItems = [];

    // ---- Selection ----

    public bool IsSelected(ErdNode node) => _selected.Contains(node.Key);
    public bool IsSelected(Guid item) => _selectedItems.Contains(item);
    public IReadOnlyCollection<string> SelectedKeys => _selected;
    public IEnumerable<ErdNode> SelectedNodes => Scene is { } s ? _selected.Select(s.Find).OfType<ErdNode>() : [];
    public int SelectionCount => _selected.Count + _selectedItems.Count;

    /// <summary>Selects <paramref name="nodes"/> and <paramref name="items"/> (notes, areas); <paramref name="add"/> keeps the rest, <paramref name="toggle"/> flips them.</summary>
    public void Select(IEnumerable<ErdNode> nodes, IEnumerable<Guid>? items = null, bool add = false, bool toggle = false)
    {
        if (!add && !toggle)
        {
            _selected.Clear();
            _selectedItems.Clear();
        }
        foreach (var n in nodes)
            if (toggle && !_selected.Add(n.Key)) _selected.Remove(n.Key);
            else _selected.Add(n.Key);
        foreach (var i in items ?? [])
            if (toggle && !_selectedItems.Add(i)) _selectedItems.Remove(i);
            else _selectedItems.Add(i);
        SelectionChanged();
    }

    [RelayCommand]
    public void SelectAll()
    {
        if (Scene is not { } s) return;
        Select(s.Nodes.Where(n => !n.Hidden), _diagram.Notes.Select(n => n.Id).Concat(_diagram.Areas.Select(a => a.Id)));
    }

    public void ClearSelection() => Select([]);

    public void SelectKey(string key)
    {
        _selected.Clear();
        _selectedItems.Clear();
        _selected.Add(key);
        SelectionChanged();
    }

    void PruneSelection()
    {
        if (Scene is not { } s) return;
        _selected.RemoveWhere(k => s.Find(k) is not { Hidden: false });
        _selectedItems.RemoveWhere(i => !_diagram.Notes.Exists(n => n.Id == i) && !_diagram.Areas.Exists(a => a.Id == i));
        UpdateEditor();
    }

    void SelectionChanged()
    {
        UpdateEditor();
        OnPropertyChanged(nameof(SelectionCount));
        OnPropertyChanged(nameof(HasSelection));
        Changed?.Invoke();
    }

    public bool HasSelection => SelectionCount > 0;

    /// <summary>The properties panel: the selected table, when exactly one is selected.</summary>
    [ObservableProperty] public partial ErdTableEditor? Editor { get; private set; }

    void UpdateEditor()
    {
        var key = _selected.Count == 1 && _selectedItems.Count == 0 ? _selected.First() : null;
        if (key is null) Editor = null;
        else if (Editor?.Key != key) Editor = Model.Find(key) is { } t ? new ErdTableEditor(this, t.Key) : null;
    }

    internal void EditorRenamed(string key)
    {
        _selected.Clear();
        _selected.Add(key);
    }

    // ---- Moves and styles ----

    /// <summary>The canvas finished dragging (the nodes and items already show where they were dropped): snap, record, save.</summary>
    public void CommitMove(IReadOnlyList<(string Key, double X, double Y)> before, (List<ErdNote> Notes, List<ErdArea> Areas)? items = null)
    {
        if (Scene is not { } s) return;
        List<ErdNode> moved = [];
        foreach (var (key, _, _) in before)
            if (s.Find(key) is { } n)
            {
                if (SnapToGrid) (n.X, n.Y) = (Snap(n.X), Snap(n.Y));
                moved.Add(n);
            }
        if (items is not null && SnapToGrid)
        {
            foreach (var note in _diagram.Notes.Where(n => _selectedItems.Contains(n.Id))) (note.X, note.Y) = ((int)Snap(note.X), (int)Snap(note.Y));
            foreach (var area in _diagram.Areas.Where(a => _selectedItems.Contains(a.Id))) (area.X, area.Y) = ((int)Snap(area.X), (int)Snap(area.Y));
        }
        var after = moved.Select(n => (n.Key, n.X, n.Y)).ToList();
        if (before.Zip(after).All(p => p.First.X == p.Second.X && p.First.Y == p.Second.Y) && items is null) return;
        s.RerouteAround(moved);
        var itemsAfter = items is null ? ((List<ErdNote>, List<ErdArea>)?)null : SnapshotItems();
        Push(new("move", () => { Place(before); if (items is { } b) RestoreItems(b); }, () => { Place(after); if (itemsAfter is { } a) RestoreItems(a); }));
        Changed?.Invoke();
        ScheduleSave();
    }

    string? _lastNudge;

    static double Snap(double v) => Math.Round(v / ErdMetrics.Grid) * ErdMetrics.Grid;

    void Place(IReadOnlyList<(string Key, double X, double Y)> positions)
    {
        if (Scene is not { } s) return;
        List<ErdNode> moved = [];
        foreach (var (key, x, y) in positions)
            if (s.Find(key) is { } n)
            {
                (n.X, n.Y) = (x, y);
                moved.Add(n);
            }
        s.RerouteAround(moved);
        Changed?.Invoke();
        ScheduleSave();
    }

    /// <summary>Arrow keys: moves the selection by <paramref name="dx"/>, <paramref name="dy"/>; a run of nudges is one undo step.</summary>
    public void Nudge(double dx, double dy)
    {
        if (Scene is not { } s) return;
        var nodes = SelectedNodes.ToList();
        var notes = _diagram.Notes.Where(n => _selectedItems.Contains(n.Id)).ToList();
        var areas = _diagram.Areas.Where(a => _selectedItems.Contains(a.Id)).ToList();
        if (nodes.Count == 0 && notes.Count == 0 && areas.Count == 0) return;
        var before = nodes.Select(n => (n.Key, n.X, n.Y)).ToList();
        var itemsBefore = SnapshotItems();
        foreach (var n in nodes) (n.X, n.Y) = (n.X + dx, n.Y + dy);
        foreach (var n in notes) (n.X, n.Y) = (n.X + (int)dx, n.Y + (int)dy);
        foreach (var a in areas) (a.X, a.Y) = (a.X + (int)dx, a.Y + (int)dy);
        s.RerouteAround(nodes);
        var after = nodes.Select(n => (n.Key, n.X, n.Y)).ToList();
        var itemsAfter = SnapshotItems();
        var selection = string.Join("\u001f", nodes.Select(n => n.Key).Concat(notes.Select(n => n.Id.ToString())).Concat(areas.Select(a => a.Id.ToString())));
        var same = selection == _lastNudge;
        _lastNudge = selection;
        if (!same || !TryMergeLast("nudge", last => new ErdUndo("nudge", last.Undo, () => { Place(after); RestoreItems(itemsAfter); })))
            Push(new("nudge", () => { Place(before); RestoreItems(itemsBefore); }, () => { Place(after); RestoreItems(itemsAfter); }));
        Changed?.Invoke();
        ScheduleSave();
    }

    /// <summary>Aligns the selected tables: "left", "right", "top", "bottom", "center" (vertical axis) or "middle" (horizontal axis).</summary>
    [RelayCommand]
    public void Align(string edge)
    {
        var nodes = SelectedNodes.ToList();
        if (nodes.Count < 2) return;
        var before = nodes.Select(n => (n.Key, n.X, n.Y)).ToList();
        var left = nodes.Min(n => n.X);
        var right = nodes.Max(n => n.X + n.Width);
        var top = nodes.Min(n => n.Y);
        var bottom = nodes.Max(n => n.Y + n.Height);
        foreach (var n in nodes)
            (n.X, n.Y) = edge switch
            {
                "left" => (left, n.Y),
                "right" => (right - n.Width, n.Y),
                "top" => (n.X, top),
                "bottom" => (n.X, bottom - n.Height),
                "center" => ((left + right) / 2 - n.Width / 2, n.Y),
                _ => (n.X, (top + bottom) / 2 - n.Height / 2),
            };
        CommitMove(before);
    }

    /// <summary>Spreads the selected tables evenly: "horizontal" or "vertical" (equal gaps between boxes).</summary>
    [RelayCommand]
    public void Distribute(string axis)
    {
        var nodes = SelectedNodes.ToList();
        if (nodes.Count < 3) return;
        var before = nodes.Select(n => (n.Key, n.X, n.Y)).ToList();
        var horizontal = axis == "horizontal";
        nodes.Sort((a, b) => horizontal ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        var start = horizontal ? nodes[0].X : nodes[0].Y;
        var end = horizontal ? nodes[^1].X + nodes[^1].Width : nodes[^1].Y + nodes[^1].Height;
        var gap = (end - start - nodes.Sum(n => horizontal ? n.Width : n.Height)) / (nodes.Count - 1);
        var at = start;
        foreach (var n in nodes)
        {
            if (horizontal) n.X = at;
            else n.Y = at;
            at += (horizontal ? n.Width : n.Height) + gap;
        }
        CommitMove(before);
    }

    /// <summary>Colours the selection (tables, notes, areas) with a palette colour; null: the default.</summary>
    [RelayCommand]
    public void SetColor(string? color)
    {
        if (color is { Length: 0 }) color = null;
        var nodes = SelectedNodes.ToList();
        var before = nodes.Select(n => (n.Key, n.Color, n.Collapsed)).ToList();
        var items = SnapshotItems();
        foreach (var n in nodes) ErdScene.Style(n, color, n.Collapsed);
        foreach (var n in _diagram.Notes.Where(n => _selectedItems.Contains(n.Id))) n.Color = color;
        foreach (var a in _diagram.Areas.Where(a => _selectedItems.Contains(a.Id))) a.Color = color;
        var after = nodes.Select(n => (n.Key, n.Color, n.Collapsed)).ToList();
        var itemsAfter = SnapshotItems();
        if (nodes.Count > 0 && color is not null) ColorBySchema = false; // a picked colour shows
        Push(new("colour", () => { Restyle(before); RestoreItems(items); }, () => { Restyle(after); RestoreItems(itemsAfter); }));
        Changed?.Invoke();
        ScheduleSave();
    }

    /// <summary>Collapses the selected tables to their keys, or expands them again.</summary>
    [RelayCommand]
    public void ToggleCollapsed()
    {
        var nodes = SelectedNodes.ToList();
        if (nodes.Count == 0 || Scene is not { } s) return;
        var collapse = !nodes.All(n => n.Collapsed);
        var before = nodes.Select(n => (n.Key, n.Color, n.Collapsed)).ToList();
        foreach (var n in nodes) ErdScene.Style(n, n.Color, collapse);
        s.RerouteAround(nodes);
        var after = nodes.Select(n => (n.Key, n.Color, n.Collapsed)).ToList();
        Push(new(collapse ? "collapse" : "expand", () => Restyle(before), () => Restyle(after)));
        Changed?.Invoke();
        ScheduleSave();
    }

    void Restyle(List<(string Key, string? Color, bool Collapsed)> styles)
    {
        if (Scene is not { } s) return;
        List<ErdNode> nodes = [];
        foreach (var (key, color, collapsed) in styles)
            if (s.Find(key) is { } n)
            {
                ErdScene.Style(n, color, collapsed);
                nodes.Add(n);
            }
        s.RerouteAround(nodes);
        Changed?.Invoke();
        ScheduleSave();
    }

    /// <summary>Lays every table out again (one undo step).</summary>
    [RelayCommand]
    public void AutoLayout()
    {
        if (Scene is not { } s) return;
        var before = s.Nodes.Select(n => (n.Key, n.X, n.Y)).ToList();
        var t0 = Perf.Now;
        s.LayoutAll();
        Perf.Log($"erd auto layout ({s.Nodes.Count})", t0);
        var after = s.Nodes.Select(n => (n.Key, n.X, n.Y)).ToList();
        Push(new("auto layout", () => Place(before), () => Place(after)));
        PendingFit = true;
        Changed?.Invoke();
        ScheduleSave();
    }

    // ---- Notes and areas ----

    public IReadOnlyList<ErdNote> Notes => _diagram.Notes;
    public IReadOnlyList<ErdArea> Areas => _diagram.Areas;

    public (List<ErdNote> Notes, List<ErdArea> Areas) SnapshotItems() => ([.. _diagram.Notes.Select(n => n.Clone())], [.. _diagram.Areas.Select(a => a.Clone())]);

    void RestoreItems((List<ErdNote> Notes, List<ErdArea> Areas) snapshot)
    {
        _diagram.Notes = [.. snapshot.Notes.Select(n => n.Clone())];
        _diagram.Areas = [.. snapshot.Areas.Select(a => a.Clone())];
        _selectedItems.RemoveWhere(i => !_diagram.Notes.Exists(n => n.Id == i) && !_diagram.Areas.Exists(a => a.Id == i));
        Changed?.Invoke();
        ScheduleSave();
    }

    /// <summary>Records a change the canvas made to notes or areas (a resize, edited text) against the snapshot taken before it.</summary>
    public void CommitItems(string label, (List<ErdNote> Notes, List<ErdArea> Areas) before)
    {
        var after = SnapshotItems();
        Push(new(label, () => RestoreItems(before), () => RestoreItems(after)));
        Changed?.Invoke();
        ScheduleSave();
    }

    public void SetNoteText(Guid id, string text)
    {
        if (_diagram.Notes.Find(n => n.Id == id) is not { } note || note.Text == text) return;
        var before = SnapshotItems();
        note.Text = text;
        CommitItems("note text", before);
    }

    public void SetAreaTitle(Guid id, string title)
    {
        if (_diagram.Areas.Find(a => a.Id == id) is not { } area || area.Title == title) return;
        var before = SnapshotItems();
        area.Title = title;
        CommitItems("area title", before);
    }

    public ErdNote AddNote(double x, double y, string text = "")
    {
        var before = SnapshotItems();
        var note = new ErdNote { X = (int)Snap(x), Y = (int)Snap(y), Text = text };
        _diagram.Notes.Add(note);
        CommitItems("add note", before);
        Select([], [note.Id]);
        return note;
    }

    public ErdArea AddArea(double x, double y, string title = "Area")
    {
        var before = SnapshotItems();
        // Around the selected tables when there are some.
        var nodes = SelectedNodes.ToList();
        var area = nodes.Count > 0
            ? new ErdArea
            {
                X = (int)Snap(nodes.Min(n => n.X) - 30), Y = (int)Snap(nodes.Min(n => n.Y) - 50),
                Width = (int)Snap(nodes.Max(n => n.X + n.Width) - nodes.Min(n => n.X) + 60), Height = (int)Snap(nodes.Max(n => n.Y + n.Height) - nodes.Min(n => n.Y) + 80),
            }
            : new ErdArea { X = (int)Snap(x), Y = (int)Snap(y) };
        area.Title = title;
        _diagram.Areas.Add(area);
        CommitItems("add area", before);
        Select([], [area.Id]);
        return area;
    }

    // ---- Model edits ----

    /// <summary>
    /// The one funnel for model edits: clones the tables <paramref name="touches"/> picks (the first edit of a connected diagram
    /// starts the design from the database), runs <paramref name="mutate"/>, records undo, rebuilds the scene and saves.
    /// </summary>
    public void EditModel(string label, Func<ErdTable, bool> touches, Action<ErdModel> mutate)
    {
        if (!CanEdit) return;
        var before = _diagram.Model;
        var after = before is null ? (Live ?? new ErdModel()).AsDesign() : new ErdModel { Tables = [.. before.Tables.Select(t => touches(t) ? t.Clone() : t)] };
        mutate(after);
        SetModel(after);
        Push(new(label, () => SetModel(before), () => SetModel(after)));
    }

    void SetModel(ErdModel? model)
    {
        // A reviewed script no longer describes the design: review again before applying.
        _script = null;
        CanApply = false;
        _diagram.Model = IsModelFirst ? model ?? new ErdModel() : model;
        HasDesign = !IsModelFirst && _diagram.Model is not null;
        OnPropertyChanged(nameof(Model));
        UpdateStatus();
        if (Editor is { } e && Model.Find(e.Key) is null) Editor = null;
        Editor?.Refresh();
        _ = RebuildAsync();
        ScheduleSave();
    }

    /// <summary>Edits one table (<paramref name="ripple"/>: also those with foreign keys to it, for renames).</summary>
    public void EditTable(string key, string label, Action<ErdModel, ErdTable> mutate, bool ripple = false)
    {
        var touches = ripple ? ErdOps.Touches(key) : t => t.Key == key;
        EditModel(label, touches, m =>
        {
            if (m.Find(key) is { } t) mutate(m, t);
        });
    }

    public string DefaultSchema => Scene?.Schemas.FirstOrDefault(s => _diagram.HiddenSchemas?.Contains(s) != true) ?? (IsSqlite ? SqliteEngine.Main : "public");

    /// <summary>A new table at a canvas point, with an id key (an identity on PostgreSQL, the rowid on SQLite).</summary>
    public void AddTable(double x, double y)
    {
        if (!CanEdit) return;
        var schema = DefaultSchema;
        var table = new ErdTable { Schema = schema };
        _known[table.Identity] = new ErdNode(table) { X = Snap(x), Y = Snap(y) };
        EditModel("add table", _ => false, m =>
        {
            table.Name = ErdOps.UniqueTableName(m, schema, "new_table");
            table.Columns.Add(IsSqlite
                ? new ErdColumn { Name = "id", Type = "INTEGER", PrimaryKey = true, NotNull = true }
                : new ErdColumn { Name = "id", Type = "bigint", PrimaryKey = true, NotNull = true, Identity = true });
            m.Tables.Add(table);
        });
        SelectKey(table.Key);
        if (Scene is not null) RevealPending = table.Key;
    }

    /// <summary>Deletes the selected tables (views stay: they aren't designed here), notes and areas.</summary>
    [RelayCommand]
    public void DeleteSelection()
    {
        var keys = SelectedNodes.Where(n => !n.Table.IsView).Select(n => n.Key).ToHashSet();
        if (keys.Count > 0)
            EditModel(keys.Count == 1 ? "delete table" : $"delete {keys.Count} tables", t => keys.Contains(t.Key) || t.ForeignKeys.Exists(f => keys.Contains(f.RefKey)), m =>
            {
                foreach (var key in keys) if (m.Find(key) is { } t) ErdOps.DeleteTable(m, t);
            });
        if (_selectedItems.Count > 0)
        {
            var before = SnapshotItems();
            _diagram.Notes.RemoveAll(n => _selectedItems.Contains(n.Id));
            _diagram.Areas.RemoveAll(a => _selectedItems.Contains(a.Id));
            CommitItems("delete", before);
        }
        Select([]);
    }

    /// <summary>A foreign key drawn from a column to another table's column (or its key); the column takes the referenced type.</summary>
    public string? Connect(string fromKey, string column, string toKey, string? refColumn)
    {
        var target = Model.Find(toKey);
        var source = Model.Find(fromKey);
        if (target is null || source is null || source.IsView) return "Foreign keys start on a table.";
        var refCol = refColumn ?? (target.Columns.Count(c => c.PrimaryKey) == 1 ? target.Columns.First(c => c.PrimaryKey).Name : null);
        if (refCol is null) return $"{target.Name} has no single-column primary key: drop on the column to reference.";
        if (fromKey == toKey && refCol == column) return "A column can't reference itself.";
        EditTable(fromKey, "add relationship", (m, t) =>
        {
            if (t.Column(column) is { } c && m.Find(toKey) is { } r && r.Column(refCol) is { } rc) ErdOps.AddForeignKey(t, c, r, rc);
        });
        return null;
    }

    /// <summary>Removes a relationship (the foreign key of <paramref name="edge"/>).</summary>
    public void DeleteRelationship(ErdEdge edge) =>
        EditTable(edge.From.Key, "delete relationship", (_, t) => t.ForeignKeys.RemoveAll(f => f.Name == edge.ForeignKey.Name && f.Columns.SequenceEqual(edge.ForeignKey.Columns)));

    public void SetRelationshipAction(ErdEdge edge, bool onDelete, ErdFkAction action) =>
        EditTable(edge.From.Key, onDelete ? "ON DELETE" : "ON UPDATE", (_, t) =>
        {
            if (t.ForeignKeys.Find(f => f.Name == edge.ForeignKey.Name && f.Columns.SequenceEqual(edge.ForeignKey.Columns)) is { } fk)
            {
                if (onDelete) fk.OnDelete = action;
                else fk.OnUpdate = action;
            }
        });

    /// <summary>The uuid primary key quick action on the selected table(s).</summary>
    [RelayCommand]
    public void UuidKey(string? storage)
    {
        var keys = SelectedNodes.Where(n => !n.Table.IsView).Select(n => n.Key).ToHashSet();
        if (keys.Count == 0) return;
        var blob = storage == "blob";
        EditModel("uuid primary key", t => keys.Contains(t.Key) || t.ForeignKeys.Exists(f => keys.Contains(f.RefKey)), m =>
        {
            foreach (var key in keys)
                if (m.Find(key) is { } t) ErdOps.MakeUuidKey(m, t, EngineKind, blob ? SqliteUuidStorage.Blob : SqliteUuidStorage.Text);
        });
    }

    /// <summary>Drops the pending design: the diagram shows the database again (undoable).</summary>
    [RelayCommand]
    public void DiscardDesign()
    {
        if (IsModelFirst || _diagram.Model is null) return;
        var before = _diagram.Model;
        SetModel(null);
        Push(new("discard changes", () => SetModel(before), () => SetModel(null)));
    }

    // ---- Search ----

    /// <summary>Every table's key, for the search box (it filters as you type).</summary>
    [ObservableProperty] public partial IReadOnlyList<string> TableKeys { get; private set; } = [];

    /// <summary>Selects a table and brings it into view (its schema is shown if it was hidden).</summary>
    [RelayCommand]
    public void Reveal(string? key)
    {
        if (key is null || Scene?.Find(key) is not { } node) return;
        if (node.Hidden) SetSchemaVisible(node.Table.Schema, true);
        Select([node]);
        RevealRequested?.Invoke(node);
    }

    // ---- Changes → SQL ----

    [ObservableProperty] public partial string ScriptText { get; private set; } = "";
    [ObservableProperty] public partial bool IsScriptOpen { get; set; }
    [ObservableProperty] public partial bool CanApply { get; private set; }
    ErdScript? _script;

    /// <summary>
    /// Connected: the migration from the database to the design. Model-first: the CREATE script for the target engine.
    /// Generated on the pool; shown for review (Copy, Open in a query tab, Apply).
    /// </summary>
    [RelayCommand]
    public async Task ReviewChanges()
    {
        var live = Live ?? new ErdModel();
        var design = Model;
        var engine = EngineKind;
        var modelFirst = IsModelFirst;
        var t0 = Perf.Now;
        var script = await Task.Run(() => modelFirst ? ErdSql.Create(design, engine) : ErdSql.Migration(live, design, engine));
        Perf.Log($"erd script ({script.Steps.Count} statements)", t0);
        _script = script;
        ScriptText = script.ToText(transaction: !modelFirst);
        CanApply = !modelFirst && Connection is not null && script.Errors.Count == 0 && !script.IsEmpty;
        IsScriptOpen = true;
    }

    [RelayCommand] Task CopyScript() => Ui.CopyTextAsync(ScriptText);

    [RelayCommand]
    void OpenScript()
    {
        if (ScriptText.Length > 0) Owner.OpenSqlQuery(Connection, Database, null).Sql = ScriptText;
    }

    /// <summary>Runs the migration in one transaction; destructive steps ask first. On success the diagram shows the database again.</summary>
    [RelayCommand]
    public async Task ApplyChanges()
    {
        if (_script is not { } script || !CanApply) return;
        var destructive = script.Destructive.Select(s => "• " + s.Comment).ToList();
        if (destructive.Count > 0 && !await Ui.ConfirmAsync("Apply changes",
                $"These steps delete data on {TargetName} and can't be undone:\n\n{string.Join("\n", destructive)}\n\nApply the migration?", "Apply", danger: true))
            return;
        await Job.RunAsync(async ct =>
        {
            var t0 = Perf.Now;
            try { await WithSessionAsync(async (_, c, token) => { await ErdMigrator.ApplyAsync(c, script, token).ConfigureAwait(false); return 0; }, ct); }
            catch (ErdMigrationException ex)
            {
                _ = Ui.AlertAsync("Migration rolled back", $"Nothing was changed.\n\n{ex.Message}");
                return;
            }
            Perf.Log($"erd apply ({script.Steps.Count} statements)", t0);
            Databases.Forget(Connection); // autocomplete and the explorer read the new tables
            _diagram.Model = null;
            HasDesign = false;
            _undo.Clear();
            _redo.Clear();
            UndoChanged();
            IsScriptOpen = false;
            _script = null;
            await Refresh();
            ScheduleSave();
            Owner.Notice = $"Applied {script.Steps.Count} statement{(script.Steps.Count == 1 ? "" : "s")} to {TargetName}.";
        });
    }

    /// <summary>CREATE statements of the selected tables (all when none is selected), for the clipboard.</summary>
    public string SelectionDdl()
    {
        var keys = _selected.ToHashSet();
        var tables = Model.Tables.Where(t => keys.Count == 0 || keys.Contains(t.Key)).ToList();
        return ErdSql.Create(Model, EngineKind, tables).ToText(transaction: false);
    }

    [RelayCommand] Task CopyDdl() => Ui.CopyTextAsync(SelectionDdl());

    /// <summary>Writes an exported file on the pool; the notice says where.</summary>
    public async Task WriteExportAsync(string path, byte[] bytes)
    {
        try
        {
            await Task.Run(() => File.WriteAllBytes(path, bytes));
            Owner.Notice = $"Exported {Path.GetFileName(path)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _ = Ui.AlertAsync("Export", ex.Message); }
    }
}
