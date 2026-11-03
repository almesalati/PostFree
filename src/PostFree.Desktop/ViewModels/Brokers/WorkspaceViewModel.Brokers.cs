using System.IO;
using PostFree.Core.Brokers;

namespace PostFree.Desktop.ViewModels;

/// <summary>The workspace's message brokers (<see cref="BrokersViewModel"/>) and the broker tabs.</summary>
public sealed partial class WorkspaceViewModel
{
    BrokersViewModel? _brokers;

    public BrokersViewModel Brokers => _brokers ??= new(this);

    /// <summary>Constructor: reads brokers/ on the pool.</summary>
    void StartBrokers() => _ = Brokers.ReloadAsync();

    /// <summary>The broker's tab (one per broker).</summary>
    public BrokerTabViewModel OpenBroker(BrokerModel broker)
    {
        _ = Perf.Rendered("broker tab open → rendered", Perf.Now);
        var tab = Tabs.OfType<BrokerTabViewModel>().FirstOrDefault(t => t.Broker?.Id == broker.Id);
        if (tab is null) Tabs.Add(tab = new BrokerTabViewModel(this, broker));
        SelectedTab = tab;
        return tab;
    }

    /// <summary>A queue, exchange, connection, channel or node of a broker; one tab per object.</summary>
    public BrokerObjectTabViewModel OpenBrokerObject(BrokerModel broker, BrokerObjectKind kind, string? vhost, string name)
    {
        var tab = Tabs.OfType<BrokerObjectTabViewModel>().FirstOrDefault(t => t.Broker?.Id == broker.Id && t.Kind == kind && t.Vhost == vhost && t.Name == name);
        if (tab is null) Tabs.Add(tab = new BrokerObjectTabViewModel(this, broker, kind, vhost, name));
        SelectedTab = tab;
        return tab;
    }

    /// <summary>A remote change, delete (<paramref name="content"/> null) or move of a file under brokers/; false when it isn't one.</summary>
    bool ApplyRemoteBrokers(string path, string? content, string? movedTo = null) =>
        Store.IsBrokersPath(path) && Path.GetFileName(path).EndsWith(Core.Storage.WorkspaceStore.BrokerExt, StringComparison.OrdinalIgnoreCase)
        && Brokers.ApplyRemote(path, content, movedTo);

    // Broker tabs in the session: the broker by id, the page; an object tab its kind, vhost and name (unit-separated).
    static SessionTab? CaptureBrokerTab(TabViewModel tab) => tab switch
    {
        BrokerTabViewModel b => new("broker", null, b.Broker?.Id ?? b.PendingBrokerId, b.SubTab, null, null, null, null),
        BrokerObjectTabViewModel o => new("broker-object", null, o.Broker?.Id ?? o.PendingBrokerId, 0, string.Join('\u001f', o.Kind, o.Vhost ?? "\u0000", o.Name), null, null, null),
        _ => null,
    };

    TabViewModel? RestoreBrokerTab(SessionTab saved)
    {
        if (saved.ParentId is not { } id) return null;
        var broker = Brokers.List.Find(id);
        var pending = broker is null ? id : (Guid?)null;
        switch (saved.Kind)
        {
            case "broker":
                return new BrokerTabViewModel(this, broker) { PendingBrokerId = pending, SubTab = saved.SubTab };
            case "broker-object" when saved.Draft?.Split('\u001f') is [var kind, var vhost, var name] && Enum.TryParse<BrokerObjectKind>(kind, out var k):
                return new BrokerObjectTabViewModel(this, broker, k, vhost == "\u0000" ? null : vhost, name) { PendingBrokerId = pending };
            default:
                return null;
        }
    }
}
