using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell commands of the diagram designer (Workspace → Databases, the command palette).</summary>
public sealed partial class MainViewModel
{
    /// <summary>The diagram of the explorer's selected connection, database or schema (else the first connection).</summary>
    [RelayCommand]
    Task OpenDbDiagram()
    {
        if (Workspace is not { } ws) return Task.CompletedTask;
        var node = ws.Databases.Selected;
        if (node is { Kind: DbNodeKind.Diagram } or { CanDiagram: true }) return ws.Databases.OpenDiagramCommand.ExecuteAsync(node);
        if (node?.Connection is { } selected) return ws.Databases.OpenDiagramCommand.ExecuteAsync(new DbNode(DbNodeKind.Connection, selected.Name, "Server", null) { Connection = selected });
        if (ws.Databases.Connections.FirstOrDefault() is { } first)
            return ws.Databases.OpenDiagramCommand.ExecuteAsync(new DbNode(DbNodeKind.Connection, first.Name, "Server", null) { Connection = first });
        return Ui.AlertAsync("Open diagram", "Add a connection first (Workspace → Databases → New connection), or start a model with New diagram.");
    }

    [RelayCommand] Task NewDbDiagram() => Workspace?.Databases.NewDiagramCommand.ExecuteAsync(Workspace.Databases.Selected) ?? Task.CompletedTask;
}
