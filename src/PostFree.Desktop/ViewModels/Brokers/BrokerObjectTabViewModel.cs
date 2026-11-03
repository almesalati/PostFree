using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;

namespace PostFree.Desktop.ViewModels;

public enum BrokerObjectKind { Queue, Exchange, Connection, Channel, Node }

/// <summary>An object's details as the page lists them: readable names ("Message bytes ready", "Arguments › x-max-length") and sizes in bytes as sizes.</summary>
public static class BrokerFacts
{
    public static List<NetworkField> Display(IReadOnlyList<(string Name, string Value)> facts)
    {
        var list = new List<NetworkField>(facts.Count);
        foreach (var (name, value) in facts)
        {
            var parts = name.Split('.');
            var head = parts[0].Replace('_', ' ');
            var label = head.Length == 0 ? name : char.ToUpperInvariant(head[0]) + head[1..] + string.Concat(parts.Skip(1).Select(p => " › " + p));
            var bytes = parts[^1] == "memory" || parts[^1].Contains("bytes", StringComparison.Ordinal) || parts[^1].EndsWith("_oct", StringComparison.Ordinal);
            list.Add(new(label, bytes && long.TryParse(value, out var n) ? RabbitTables.Size(n) : value));
        }
        return list;
    }
}

/// <summary>
/// One queue or stream, exchange, connection, channel or node, as its management UI page: charts of its rates and counts (ten minutes
/// of history from the API), its details, its consumers / bindings / channels, and its actions (get messages, purge, move, publish,
/// bind and unbind, live tail, close). Refreshes every 2 seconds while it shows.
/// </summary>
public sealed partial class BrokerObjectTabViewModel : BrokerTabBase
{
    public BrokerObjectTabViewModel(WorkspaceViewModel owner, BrokerModel? broker, BrokerObjectKind kind, string? vhost, string name) : base(owner, broker, 2)
    {
        (Kind, Vhost, Name) = (kind, vhost, name);
        Title = $"{kind switch { BrokerObjectKind.Queue => "Queue", BrokerObjectKind.Exchange => "Exchange", BrokerObjectKind.Connection => "Connection", BrokerObjectKind.Channel => "Channel", _ => "Node" }} {(name.Length == 0 ? "(default exchange)" : name)}";
        var v = vhost ?? "/";
        switch (kind)
        {
            case BrokerObjectKind.Queue:
                Consumers = new(RabbitTables.Consumers with { ItemsAt = "consumer_details" });
                Bindings = Sub(new(RabbitTables.Bindings, path: RabbitApi.QueuePath(v, name) + "/bindings"));
                Bindings.Actions.AddRange([Act("Bind…", "Link", () => BindAsync(v, null, name, toQueue: true)), Act("Unbind…", "LinkDismiss", () => UnbindAsync(Bindings.SelectedRows()), true)]);
                break;
            case BrokerObjectKind.Exchange:
                Bindings = Sub(new(RabbitTables.Bindings with { Title = "Bindings from this exchange" }, path: RabbitApi.ExchangePath(v, name) + "/bindings/source"));
                BindingsIn = Sub(new(RabbitTables.Bindings with { Title = "Bindings to this exchange" }, path: RabbitApi.ExchangePath(v, name) + "/bindings/destination"));
                Bindings.Actions.AddRange([Act("Bind…", "Link", () => BindAsync(v, name, null, toQueue: true)), Act("Unbind…", "LinkDismiss", () => UnbindAsync(Bindings.SelectedRows()), true)]);
                BindingsIn.Actions.Add(Act("Unbind…", "LinkDismiss", () => UnbindAsync(BindingsIn.SelectedRows()), true));
                break;
            case BrokerObjectKind.Connection:
                Channels = Sub(new(RabbitTables.Channels, r => { if (Broker is { } b) Owner.OpenBrokerObject(b, BrokerObjectKind.Channel, null, r.Key); return Task.CompletedTask; },
                    $"connections/{RabbitApi.E(name)}/channels"));
                break;
            case BrokerObjectKind.Channel:
                Consumers = new(RabbitTables.Consumers with { ItemsAt = "consumer_details" });
                break;
        }
    }

    BrokerTableViewModel Sub(BrokerTableViewModel table)
    {
        table.RefreshRequested += () => _ = Refresh();
        return table;
    }

    static BrokerAction Act(string title, string icon, Func<Task> run, bool danger = false) => new(title, icon, new AsyncRelayCommand(run), danger);

    public BrokerObjectKind Kind { get; }
    public string? Vhost { get; }
    public string Name { get; }
    public override string Icon => Kind switch
    {
        BrokerObjectKind.Queue => "Mail",
        BrokerObjectKind.Exchange => "ArrowRouting",
        BrokerObjectKind.Connection => "PlugConnected",
        BrokerObjectKind.Channel => "Channel",
        _ => "Server",
    };

    public bool IsQueue => Kind == BrokerObjectKind.Queue;
    public bool IsExchange => Kind == BrokerObjectKind.Exchange;
    public bool IsConnection => Kind == BrokerObjectKind.Connection;
    public bool IsNode => Kind == BrokerObjectKind.Node;

    /// <summary>A node's memory breakdown (read at most every <see cref="MemoryEvery"/>: the node works it out on each read).</summary>
    [ObservableProperty] public partial RabbitMemory Memory { get; private set; } = RabbitMemory.Empty;
    static readonly TimeSpan MemoryEvery = TimeSpan.FromSeconds(10);
    DateTime _memoryDue;
    [ObservableProperty] public partial bool IsStream { get; private set; }
    [ObservableProperty] public partial bool HasShovel { get; private set; }
    [ObservableProperty] public partial bool IsGone { get; private set; }

    /// <summary>"orders · /", "rabbit@node1" for the header.</summary>
    public string Subtitle => Vhost is null ? Broker?.Name ?? "" : $"{Broker?.Name} · virtual host {Vhost}";

    public ObservableCollection<BrokerChart> Charts { get; } = [];
    [ObservableProperty] public partial IReadOnlyList<NetworkField> Facts { get; private set; } = [];
    public BrokerTableViewModel? Consumers { get; }
    public BrokerTableViewModel? Bindings { get; }
    public BrokerTableViewModel? BindingsIn { get; }
    public BrokerTableViewModel? Channels { get; }

    string Path => Kind switch
    {
        BrokerObjectKind.Queue => RabbitApi.QueuePath(Vhost ?? "/", Name),
        BrokerObjectKind.Exchange => RabbitApi.ExchangePath(Vhost ?? "/", Name),
        BrokerObjectKind.Connection => $"connections/{RabbitApi.E(Name)}",
        BrokerObjectKind.Channel => $"channels/{RabbitApi.E(Name)}",
        _ => $"nodes/{RabbitApi.E(Name)}",
    };

    bool _extensionsRead;

    protected override async Task RefreshAsync(RabbitApi api, CancellationToken ct)
    {
        if (!_extensionsRead && IsQueue)
        {
            HasShovel = (await api.ExtensionsAsync(ct)).Contains("shovel");
            _extensionsRead = true;
        }
        // The object and its lists at once: one round trip of waiting per refresh, not up to four.
        var lists = Task.WhenAll(new[] { Bindings, BindingsIn, Channels }.OfType<BrokerTableViewModel>().Select(t => t.RefreshAsync(api, null, ct)));
        var memory = IsNode && DateTime.UtcNow >= _memoryDue ? ReadMemoryAsync(api, ct) : Task.CompletedTask;
        JsonDocument doc;
        try { doc = await api.GetAsync(Path + "?" + RabbitApi.History, ct); }
        catch (RabbitApiException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
        {
            IsGone = true;
            await lists.ContinueWith(static _ => { }, TaskScheduler.Default); // they fail the same way: observed, not rethrown
            throw new InvalidOperationException($"{Title} no longer exists.", ex);
        }
        using (doc)
        {
            var r = doc.RootElement;
            IsGone = false;
            IsStream = IsQueue && RabbitTables.Get(r, "type")?.ToString() == "stream";
            BrokerChart.Update(Charts, RabbitTables.Series(r), Interval.Seconds);
            var facts = BrokerFacts.Display(RabbitTables.Facts(r));
            if (!facts.SequenceEqual(Facts)) Facts = facts;
            Consumers?.Apply(RabbitTables.Read(r, Consumers.Spec));
        }
        await Task.WhenAll(lists, memory);
    }

    async Task ReadMemoryAsync(RabbitApi api, CancellationToken ct)
    {
        _memoryDue = DateTime.UtcNow + MemoryEvery;
        try
        {
            var memory = await api.NodeMemoryAsync(Name, ct);
            if (!memory.Parts.SequenceEqual(Memory.Parts)) Memory = memory;
        }
        catch (RabbitApiException) { Memory = RabbitMemory.Empty; } // a user without the monitoring tag, or an old broker
    }

    // ---- Actions ----

    (string, string) Me => (Vhost ?? "/", Name);

    [RelayCommand] Task Purge() => PurgeQueuesAsync([Me]);

    [RelayCommand]
    async Task Delete()
    {
        if (IsQueue) await DeleteQueuesAsync([Me]);
        else if (IsExchange) await DeleteExchangesAsync([Me]);
    }

    [RelayCommand] Task Publish() => IsExchange ? PublishAsync(Vhost ?? "/", Name) : PublishAsync(Vhost ?? "/", "", Name);

    [RelayCommand] Task MoveMessages() => MoveMessagesAsync(Vhost ?? "/", Name);

    [RelayCommand] Task CloseConnection() => CloseConnectionsAsync([Name]);

    // ---- Get messages ----

    public BrokerMessagesViewModel Messages { get; } = new();
    public IReadOnlyList<string> AckModes { get; } = ["Nack message requeue true", "Automatic ack", "Reject requeue true", "Reject requeue false"];
    [ObservableProperty] public partial string AckMode { get; set; } = "Nack message requeue true";
    [ObservableProperty] public partial string Encoding { get; set; } = "Auto string / base64";
    public IReadOnlyList<string> Encodings { get; } = ["Auto string / base64", "base64"];
    [ObservableProperty] public partial string Count { get; set; } = "1";
    [ObservableProperty] public partial string Truncate { get; set; } = "50000";

    /// <summary>
    /// Get messages, as the management UI does: <c>basic.get</c> through the API. "Nack message requeue true" puts them back
    /// (redelivered); "Automatic ack" removes them.
    /// </summary>
    [RelayCommand]
    async Task GetMessages()
    {
        var mode = AckMode switch
        {
            "Automatic ack" => "ack_requeue_false",
            "Reject requeue true" => "reject_requeue_true",
            "Reject requeue false" => "reject_requeue_false",
            _ => "ack_requeue_true",
        };
        if (mode is "ack_requeue_false" or "reject_requeue_false"
            && !await Ui.ConfirmAsync("Get messages", "This mode removes the messages it gets from the queue.", "Get messages", danger: true)) return;
        var count = int.TryParse(Count, out var c) ? Math.Clamp(c, 1, 1000) : 1;
        var truncate = int.TryParse(Truncate, out var t) ? Math.Max(1, t) : 50000;
        IReadOnlyList<BrokerMessage> got = [];
        if (await ActAsync("Get messages", async (api, ct) => got = await api.GetMessagesAsync(Vhost ?? "/", Name, count, mode, Encoding == "base64", truncate, ct)))
            Messages.Show(got);
    }

    // ---- Live tail ----

    public BrokerMessagesViewModel Tail { get; } = new();
    [ObservableProperty] public partial string BindingKey { get; set; } = "#";
    public IReadOnlyList<string> Offsets { get; } = ["next", "first", "last"];
    [ObservableProperty] public partial string Offset { get; set; } = "next";
    public bool CanTail => IsExchange && Name.Length > 0 || IsQueue;

    /// <summary>
    /// Live tail without taking anything from anyone: an exchange through a temporary exclusive queue bound with <see cref="BindingKey"/>,
    /// a stream from <see cref="Offset"/>.
    /// </summary>
    // NOTE: a classic or quorum queue isn't tailed (any consumer would take its messages); the exchange's tail, Get messages with
    // requeue or the firehose cover it.
    [RelayCommand]
    async Task StartTail()
    {
        if (IsQueue && !IsStream)
        {
            _ = Ui.AlertAsync("Live tail", "A classic or quorum queue hands each message to one consumer, so tailing it would take its messages. "
                + "Tail the exchange that feeds it instead, use Get messages (requeue), or the firehose.");
            return;
        }
        RabbitApi api;
        try { api = Api(); }
        catch (InvalidOperationException ex) { _ = Ui.AlertAsync("Live tail", ex.Message); return; }
        var (target, vhost, name, key, offset) = (api.Target, Vhost ?? "/", Name, BindingKey, Offset);
        if (IsStream) await Tail.StartAsync((on, ct) => RabbitAmqp.TailStreamAsync(target, vhost, name, offset, on, ct), $"stream {name} from {offset}");
        else await Tail.StartAsync((on, ct) => RabbitAmqp.TailExchangeAsync(target, vhost, name, key, on, ct), $"{name} with binding key {key}");
    }

    public override void OnClosed()
    {
        _ = Tail.StopAsync();
        base.OnClosed();
    }
}
