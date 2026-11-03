using System.ComponentModel;
using PropertyModels.ComponentModel.DataAnnotations;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Sql;
using DbColumn = PostFree.Core.Sql.DbColumn;

namespace PostFree.Desktop.ViewModels;

/// <summary>A label and its value on the properties tab.</summary>
public sealed record DbFact(string Label, string Value);

/// <summary>An object's facts for the properties tab's read-only property grid, by category.</summary>
public sealed class DbObjectInfo
{
    const string General = "General", Storage = "Storage", Notes = "Notes";

    public DbObjectInfo(DbObject obj, IReadOnlyList<DbFact> facts)
    {
        string V(string label) => facts.FirstOrDefault(f => f.Label == label)?.Value ?? "";
        (Name, Kind, Schema, Table, Owner, Arguments) = (obj.Name, V("Kind"), V("Schema"), V("Table"), V("Owner"), V("Arguments"));
        Rows = V("Rows (estimate)") is { Length: > 0 } estimate ? estimate : V("Rows");
        (TotalSize, TableSize, Tablespace, Options, File, Comment) = (V("Total size"), V("Table size"), V("Tablespace"), V("Options"), V("File"), V("Comment"));
    }

    [Category(General), ReadOnly(true)] public string Name { get; }
    [Category(General), ReadOnly(true)] public string Kind { get; }
    [Category(General), ReadOnly(true), Browsable(true), PropertyVisibilityCondition(nameof(HasSchema), true)] public string Schema { get; }
    [Category(General), ReadOnly(true), PropertyVisibilityCondition(nameof(HasTable), true)] public string Table { get; }
    [Category(General), ReadOnly(true), PropertyVisibilityCondition(nameof(HasOwner), true)] public string Owner { get; }
    [Category(General), ReadOnly(true), PropertyVisibilityCondition(nameof(HasArguments), true)] public string Arguments { get; }
    [Category(Storage), ReadOnly(true), PropertyVisibilityCondition(nameof(HasRows), true), DisplayName("Rows"), Description("An estimate on PostgreSQL (from the last ANALYZE), an exact count on SQLite.")] public string Rows { get; }
    [Category(Storage), ReadOnly(true), PropertyVisibilityCondition(nameof(HasTotalSize), true), DisplayName("Total size"), Description("With indexes and TOAST.")] public string TotalSize { get; }
    [Category(Storage), ReadOnly(true), PropertyVisibilityCondition(nameof(HasTableSize), true), DisplayName("Table size")] public string TableSize { get; }
    [Category(Storage), ReadOnly(true), PropertyVisibilityCondition(nameof(HasTablespace), true)] public string Tablespace { get; }
    [Category(Storage), ReadOnly(true), PropertyVisibilityCondition(nameof(HasOptions), true), DisplayName("Storage options")] public string Options { get; }
    [Category(Storage), ReadOnly(true), PropertyVisibilityCondition(nameof(HasFile), true), DisplayName("Database file")] public string File { get; }
    [Category(Notes), ReadOnly(true), PropertyVisibilityCondition(nameof(HasComment), true)] public string Comment { get; }

    // Facts this engine doesn't report for the object (SQLite: no owner, sizes or tablespace) are left out, not shown blank.
    [Browsable(false), ConditionTarget] public bool HasSchema => Schema.Length > 0;
    [Browsable(false), ConditionTarget] public bool HasTable => Table.Length > 0;
    [Browsable(false), ConditionTarget] public bool HasOwner => Owner.Length > 0;
    [Browsable(false), ConditionTarget] public bool HasArguments => Arguments.Length > 0;
    [Browsable(false), ConditionTarget] public bool HasRows => Rows.Length > 0;
    [Browsable(false), ConditionTarget] public bool HasTotalSize => TotalSize.Length > 0;
    [Browsable(false), ConditionTarget] public bool HasTableSize => TableSize.Length > 0;
    [Browsable(false), ConditionTarget] public bool HasTablespace => Tablespace.Length > 0;
    [Browsable(false), ConditionTarget] public bool HasOptions => Options.Length > 0;
    [Browsable(false), ConditionTarget] public bool HasFile => File.Length > 0;
    [Browsable(false), ConditionTarget] public bool HasComment => Comment.Length > 0;
}

/// <summary>
/// An object's properties: facts (owner, size, rows, comment…), columns with types, nullability and defaults, constraints,
/// indexes, and its CREATE script (generated from the catalog on PostgreSQL, as stored on SQLite).
/// </summary>
public sealed partial class DbObjectTabViewModel : DbTabViewModel
{
    public DbObjectTabViewModel(WorkspaceViewModel owner, DbConnectionModel? connection, string? database, DbObject obj) : base(owner, connection, database)
    {
        Object = obj;
        Title = obj.Name;
        if (connection is not null) _ = Refresh(); // a restored tab loads when its connection is read
    }

    protected override void OnConnectionRestored() => _ = Refresh();

    public override string Icon => DatabasesViewModel.IconOf(Object.Kind);
    public DbObject Object { get; }
    public string KindName => SqlEngines.KindName(Object.Kind);
    public NetworkJob Job { get; } = new();
    public bool IsTableLike => Object.Kind is DbObjectKind.Table or DbObjectKind.View or DbObjectKind.MaterializedView;

    [ObservableProperty] public partial IReadOnlyList<DbFact> Facts { get; private set; } = [];
    /// <summary>The facts as an object for the read-only property grid; null until loaded.</summary>
    [ObservableProperty] public partial DbObjectInfo? Info { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<DbColumn> ObjectColumns { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<DbConstraint> Constraints { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<DbIndex> Indexes { get; private set; } = [];
    [ObservableProperty] public partial string Ddl { get; private set; } = "";

    [RelayCommand]
    Task Refresh() => Job.RunAsync(async ct =>
    {
        var (details, ddl) = await WithSessionAsync(async (e, c, token) =>
            (await e.DescribeAsync(c, Object, token).ConfigureAwait(false), await e.DdlAsync(c, Object, token).ConfigureAwait(false)), ct);
        Facts = [.. details.Facts.Select(f => new DbFact(f.Label, f.Value))];
        Info = new DbObjectInfo(Object, Facts);
        ObjectColumns = details.Columns;
        Constraints = details.Constraints;
        Indexes = details.Indexes;
        Ddl = ddl;
    });

    [RelayCommand] Task CopyDdl() => Ui.CopyTextAsync(Ddl);

    [RelayCommand]
    void OpenDdl()
    {
        if (Ddl.Length > 0) Owner.OpenSqlQuery(Connection, Database, null).Sql = Ddl;
    }

    [RelayCommand]
    void ViewData()
    {
        if (IsTableLike && Connection is { } c) Owner.OpenTableData(c, Database, Object);
    }
}
