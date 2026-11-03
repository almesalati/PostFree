using PostFree.Core.Erd;

namespace PostFree.Desktop.ViewModels;

/// <summary>Diagram tabs (<see cref="ErdTabViewModel"/>): one per diagram file.</summary>
public sealed partial class WorkspaceViewModel
{
    public ErdTabViewModel OpenDiagram(ErdDiagram diagram)
    {
        _ = Perf.Rendered("erd tab open → rendered", Perf.Now);
        var tab = Tabs.OfType<ErdTabViewModel>().FirstOrDefault(t => t.DiagramId == diagram.Id);
        if (tab is null)
        {
            var connection = diagram.ConnectionId is { } id ? Databases.Tree.FindConnection(id) : null;
            Tabs.Add(tab = new ErdTabViewModel(this, connection, diagram) { PendingConnectionId = connection is null ? diagram.ConnectionId : null });
        }
        SelectedTab = tab;
        return tab;
    }
}
