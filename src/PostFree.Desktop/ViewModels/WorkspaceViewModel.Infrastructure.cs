using PostFree.Core.Infra;

namespace PostFree.Desktop.ViewModels;

/// <summary>The workspace's infrastructure inventory (<see cref="InfrastructureViewModel"/>) and its tabs.</summary>
public sealed partial class WorkspaceViewModel
{
    public InfrastructureViewModel Infra => field ??= new(this);

    /// <summary>Constructor: reads the inventory on the pool; the tabs fill in when it lands.</summary>
    void StartInfrastructure() => _ = Infra.LoadAsync();

    /// <summary>One tab per view; opening it again focuses it.</summary>
    // NOTE: item editors (and their unsaved edits) are not part of the session file, so they don't come back after a restart: the
    // inventory loads after the session. A pending item id, as the database tabs' PendingConnectionId, with DraftJson is the upgrade.
    public void OpenInfrastructure(InfraView view)
    {
        var tab = Tabs.OfType<InfraTabViewModel>().FirstOrDefault(t => t.View == view && t is not InfraItemViewModel);
        if (tab is null) Tabs.Add(tab = NewInfraTab(view));
        SelectedTab = tab;
    }

    InfraTabViewModel NewInfraTab(InfraView view) => view switch
    {
        InfraView.Rack => new InfraRackViewModel(this),
        InfraView.Map => new InfraMapViewModel(this),
        InfraView.Issues => new InfraIssuesViewModel(this),
        _ => new InfraHomeViewModel(this),
    };

    /// <summary>The item's editor: one tab per item id.</summary>
    public void OpenInfraItem(InfraItem item)
    {
        var tab = Tabs.OfType<InfraItemViewModel>().FirstOrDefault(t => t.Live.Id == item.Id);
        if (tab is null) Tabs.Add(tab = new InfraItemViewModel(this, item));
        SelectedTab = tab;
    }

    /// <summary>Tells the tabs about an inventory item (the editor of that item reloads, flags a conflict or closes).</summary>
    internal void PublishInfra(InfraItem item, ChangeKind kind, bool remote, object? origin = null) => Publish(item, kind, remote, origin);
}
