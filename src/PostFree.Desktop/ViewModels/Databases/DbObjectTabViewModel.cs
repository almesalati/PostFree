using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Sql;
using DbColumn = PostFree.Core.Sql.DbColumn;

namespace PostFree.Desktop.ViewModels;

/// <summary>A label and its value on the properties tab.</summary>
public sealed record DbFact(string Label, string Value);

/// <summary>
/// An object's properties: facts (owner, size, rows, comment…), columns with types, nullability and defaults, constraints,
/// indexes, and its CREATE script (generated from the catalog on PostgreSQL, as stored on SQLite).
/// </summary>
public sealed partial class DbObjectTabViewModel : DbTabViewModel
{
    public DbObjectTabViewModel(WorkspaceViewModel owner, DbConnectionModel connection, string? database, DbObject obj) : base(owner, connection, database)
    {
        Object = obj;
        Title = obj.Name;
        _ = Refresh();
    }

    public override string Icon => DatabasesViewModel.IconOf(Object.Kind);
    public DbObject Object { get; }
    public string KindName => SqlEngines.KindName(Object.Kind);
    public NetworkJob Job { get; } = new();
    public bool IsTableLike => Object.Kind is DbObjectKind.Table or DbObjectKind.View or DbObjectKind.MaterializedView;

    [ObservableProperty] public partial IReadOnlyList<DbFact> Facts { get; private set; } = [];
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
