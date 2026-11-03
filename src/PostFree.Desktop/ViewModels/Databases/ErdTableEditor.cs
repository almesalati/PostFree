using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Erd;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The properties panel of the selected table: name, comment, columns, foreign keys, indexes and checks. Rows read the table
/// through <see cref="Table"/> every time (edits replace the table with a clone), and each committed field is one undoable edit.
/// Rows are kept while their count is unchanged, so tabbing from field to field keeps focus.
/// </summary>
public sealed partial class ErdTableEditor : ObservableObject
{
    public ErdTableEditor(ErdTabViewModel owner, string key)
    {
        Owner = owner;
        Key = key;
        Refresh();
    }

    public ErdTabViewModel Owner { get; }
    public string Key { get; private set; }
    public ErdTable Table => Owner.Model.Find(Key) ?? new ErdTable();
    public bool IsReadOnly => Table.IsView || !Owner.CanEdit;
    public IReadOnlyList<string> Types => ErdTypes.For(Owner.EngineKind);
    public static IReadOnlyList<ErdFkAction> Actions { get; } = Enum.GetValues<ErdFkAction>();

    public ObservableCollection<ErdColumnRow> Columns { get; } = [];
    public ObservableCollection<ErdForeignKeyRow> ForeignKeys { get; } = [];
    public ObservableCollection<ErdIndexRow> Indexes { get; } = [];
    public ObservableCollection<ErdCheckRow> Checks { get; } = [];

    /// <summary>Re-reads the table after an edit or an undo: rows are added or removed only when counts change.</summary>
    public void Refresh()
    {
        var t = Table;
        Sync(Columns, t.Columns.Count, i => new ErdColumnRow(this, i));
        Sync(ForeignKeys, t.ForeignKeys.Count, i => new ErdForeignKeyRow(this, i));
        Sync(Indexes, t.Indexes.Count, i => new ErdIndexRow(this, i));
        Sync(Checks, t.Checks.Count, i => new ErdCheckRow(this, i));
        OnPropertyChanged(string.Empty);
    }

    static void Sync<T>(ObservableCollection<T> rows, int count, Func<int, T> create) where T : ErdRow
    {
        while (rows.Count > count) rows.RemoveAt(rows.Count - 1);
        while (rows.Count < count) rows.Add(create(rows.Count));
        foreach (var r in rows) r.Refresh();
    }

    internal void Edit(string label, Action<ErdModel, ErdTable> mutate, bool ripple = false) => Owner.EditTable(Key, label, mutate, ripple);

    public string Name
    {
        get => Table.Name;
        set
        {
            value = value.Trim();
            if (value.Length == 0 || value == Table.Name) return;
            var oldKey = Key;
            // The panel follows the new name before the edit lands (the edit refreshes it under its key).
            Key = ErdTable.KeyOf(Table.Schema, value);
            Owner.EditorRenamed(Key);
            Owner.EditTable(oldKey, "rename table", (m, t) => ErdOps.RenameTable(m, t, value), ripple: true);
        }
    }

    public string Schema => Table.Schema;

    public string? Comment
    {
        get => Table.Comment;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? null : value;
            if (v != Table.Comment) Edit("table comment", (_, t) => t.Comment = v);
        }
    }

    [RelayCommand]
    void AddColumn() => Edit("add column", (_, t) => t.Columns.Add(new ErdColumn { Name = ErdOps.UniqueColumnName(t, "column"), Type = ErdTypes.Default(Owner.EngineKind) }));

    [RelayCommand] void UuidKey(string? storage) => Edit("uuid primary key", (m, t) => ErdOps.MakeUuidKey(m, t, Owner.EngineKind, storage == "blob" ? SqliteUuidStorage.Blob : SqliteUuidStorage.Text), ripple: true);

    [RelayCommand]
    void AddIndex()
    {
        var first = Table.Columns.FirstOrDefault(c => !c.PrimaryKey)?.Name ?? Table.Columns.FirstOrDefault()?.Name;
        if (first is null) return;
        Edit("add index", (_, t) => t.Indexes.Add(new ErdIndex { Name = ErdOps.IndexName(t.Name, [first], false), Columns = [first] }));
    }

    [RelayCommand] void AddCheck() => Edit("add check", (_, t) => t.Checks.Add(new ErdCheck { Name = $"ck_{t.Name}_{t.Checks.Count + 1}", Expression = "true" }));
}

/// <summary>A row of the properties panel: the item at <see cref="Index"/> of the table being edited.</summary>
public abstract class ErdRow(ErdTableEditor editor, int index) : ObservableObject
{
    protected ErdTableEditor Editor { get; } = editor;
    public int Index { get; } = index;
    public bool IsReadOnly => Editor.IsReadOnly;
    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed partial class ErdColumnRow(ErdTableEditor editor, int index) : ErdRow(editor, index)
{
    ErdColumn C => Index < Editor.Table.Columns.Count ? Editor.Table.Columns[Index] : new ErdColumn();
    public IReadOnlyList<string> Types => Editor.Types;

    void Set(string label, Action<ErdColumn> set, bool ripple = false) =>
        Editor.Edit(label, (_, t) => { if (Index < t.Columns.Count) set(t.Columns[Index]); }, ripple);

    public string Name
    {
        get => C.Name;
        set
        {
            value = value.Trim();
            if (value.Length == 0 || value == C.Name) return;
            Editor.Edit("rename column", (m, t) => { if (Index < t.Columns.Count) ErdOps.RenameColumn(m, t, t.Columns[Index], value, Editor.Owner.EngineKind); }, ripple: true);
        }
    }

    public string Type
    {
        get => C.Type;
        set
        {
            value = value?.Trim() ?? "";
            if (value.Length > 0 && value != C.Type) Set("column type", c => c.Type = value);
        }
    }

    public bool NotNull
    {
        get => C.NotNull || C.PrimaryKey;
        set { if (value != C.NotNull) Set(value ? "not null" : "nullable", c => c.NotNull = value); }
    }

    public string? Default
    {
        get => C.Default;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (v != C.Default) Set("column default", c => c.Default = v);
        }
    }

    public bool PrimaryKey
    {
        get => C.PrimaryKey;
        set { if (value != C.PrimaryKey) Set(value ? "primary key" : "not a primary key", c => (c.PrimaryKey, c.NotNull) = (value, value || c.NotNull)); }
    }

    public bool Unique
    {
        get => C.Unique;
        set { if (value != C.Unique) Set(value ? "unique" : "not unique", c => c.Unique = value); }
    }

    public bool Identity
    {
        get => C.Identity;
        set { if (value != C.Identity) Set("identity", c => c.Identity = value); }
    }

    public string? Comment
    {
        get => C.Comment;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? null : value;
            if (v != C.Comment) Set("column comment", c => c.Comment = v);
        }
    }

    public bool IsForeignKey => Editor.Table.ForeignKeys.Exists(f => f.Columns.Contains(C.Name));

    [RelayCommand]
    void Delete() => Editor.Edit("delete column", (m, t) => { if (Index < t.Columns.Count) ErdOps.DeleteColumn(m, t, t.Columns[Index]); }, ripple: true);

    [RelayCommand]
    void MoveUp() => Editor.Edit("move column", (_, t) =>
    {
        if (Index <= 0 || Index >= t.Columns.Count) return;
        (t.Columns[Index - 1], t.Columns[Index]) = (t.Columns[Index], t.Columns[Index - 1]);
    });
}

public sealed partial class ErdForeignKeyRow(ErdTableEditor editor, int index) : ErdRow(editor, index)
{
    ErdForeignKey F => Index < Editor.Table.ForeignKeys.Count ? Editor.Table.ForeignKeys[Index] : new ErdForeignKey();

    public string Text => $"{string.Join(", ", F.Columns)} → {F.RefKey} ({string.Join(", ", F.RefColumns)})";
    public string Name => F.Name;

    void Set(string label, Action<ErdForeignKey> set) => Editor.Edit(label, (_, t) => { if (Index < t.ForeignKeys.Count) set(t.ForeignKeys[Index]); });

    public ErdFkAction OnDelete
    {
        get => F.OnDelete;
        set { if (value != F.OnDelete) Set("ON DELETE", f => f.OnDelete = value); }
    }

    public ErdFkAction OnUpdate
    {
        get => F.OnUpdate;
        set { if (value != F.OnUpdate) Set("ON UPDATE", f => f.OnUpdate = value); }
    }

    [RelayCommand] void Delete() => Editor.Edit("delete relationship", (_, t) => { if (Index < t.ForeignKeys.Count) t.ForeignKeys.RemoveAt(Index); });
}

public sealed partial class ErdIndexRow(ErdTableEditor editor, int index) : ErdRow(editor, index)
{
    ErdIndex X => Index < Editor.Table.Indexes.Count ? Editor.Table.Indexes[Index] : new ErdIndex();

    void Set(string label, Action<ErdIndex> set) => Editor.Edit(label, (_, t) => { if (Index < t.Indexes.Count) set(t.Indexes[Index]); });

    public string Name
    {
        get => X.Name;
        set { if (value.Trim() is { Length: > 0 } v && v != X.Name) Set("index name", i => i.Name = v); }
    }

    /// <summary>Columns (or expressions) separated by commas.</summary>
    public string Columns
    {
        get => string.Join(", ", X.Columns);
        set
        {
            List<string> cols = [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
            if (cols.Count > 0 && !cols.SequenceEqual(X.Columns)) Set("index columns", i => i.Columns = cols);
        }
    }

    public bool Unique
    {
        get => X.Unique;
        set { if (value != X.Unique) Set(value ? "unique index" : "index", i => i.Unique = value); }
    }

    [RelayCommand] void Delete() => Editor.Edit("delete index", (_, t) => { if (Index < t.Indexes.Count) t.Indexes.RemoveAt(Index); });
}

public sealed partial class ErdCheckRow(ErdTableEditor editor, int index) : ErdRow(editor, index)
{
    ErdCheck K => Index < Editor.Table.Checks.Count ? Editor.Table.Checks[Index] : new ErdCheck();

    void Set(string label, Action<ErdCheck> set) => Editor.Edit(label, (_, t) => { if (Index < t.Checks.Count) set(t.Checks[Index]); });

    public string Name
    {
        get => K.Name;
        set { if (value.Trim() is { Length: > 0 } v && v != K.Name) Set("check name", c => c.Name = v); }
    }

    public string Expression
    {
        get => K.Expression;
        set { if (value.Trim() is { Length: > 0 } v && v != K.Expression) Set("check", c => c.Expression = v); }
    }

    [RelayCommand] void Delete() => Editor.Edit("delete check", (_, t) => { if (Index < t.Checks.Count) t.Checks.RemoveAt(Index); });
}
