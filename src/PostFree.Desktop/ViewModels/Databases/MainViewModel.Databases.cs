using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell commands of the SQL client (Workspace → Databases, the command palette).</summary>
public sealed partial class MainViewModel
{
    /// <summary>Dock content id of the Databases sidebar pane.</summary>
    public const string DatabasesPanel = "databasespane";

    [RelayCommand]
    void NewSqlQuery()
    {
        if (Workspace is not { } ws) return;
        // On what the user works with: the open database tab's connection, else the explorer's selection.
        var selected = ws.SelectedTab is DbTabViewModel { Connection: not null } ? null : ws.Databases.Selected;
        ws.OpenSqlQuery(selected?.Connection, selected?.Database, null);
    }

    [RelayCommand] Task NewDbConnection() => Workspace?.Databases.EditConnectionAsync(null, null) ?? Task.CompletedTask;

    [RelayCommand] Task NewDbGroup() => Workspace?.Databases.NewGroupAsync(null) ?? Task.CompletedTask;

    [RelayCommand]
    void OpenDbDashboard()
    {
        if (Workspace is not { } ws) return;
        var c = ws.Databases.Selected?.Connection ?? ws.Databases.Connections.FirstOrDefault(c => c.Engine == Core.Sql.DbEngine.Postgres);
        if (c is { Engine: Core.Sql.DbEngine.Postgres }) ws.OpenDbDashboard(c, ws.Databases.Selected?.Database);
        else _ = Ui.AlertAsync("Server dashboard", "Add a PostgreSQL connection first (Workspace → Databases → New connection).");
    }
}
