using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Brokers;

namespace PostFree.Desktop.ViewModels;

/// <summary>A line of a chart card: its legend entry (title, colour slot, current value) and its history, oldest first.</summary>
public sealed partial class BrokerChartLine(string name, int slot) : ObservableObject
{
    public string Name { get; } = name;
    public string Title { get; } = RabbitTables.Title(name);
    /// <summary>The ChartSeries brush (0-based): fixed per statistic.</summary>
    public int Slot { get; } = slot;
    [ObservableProperty] public partial IReadOnlyList<double> Values { get; set; } = [];
    [ObservableProperty] public partial string Text { get; set; } = "";
}

/// <summary>
/// A chart card: related series on one axis (queued messages, message rates, data rates…) with ten minutes of history, updated
/// in place on each refresh. <see cref="Lines"/> is a new list per refresh, which redraws the chart.
/// </summary>
public sealed partial class BrokerChart(string title, RabbitUnit unit) : ObservableObject
{
    /// <summary>Points across a chart: the API's ten minutes at one sample every ten seconds, both ends included.</summary>
    public const int Samples = 61;

    public string Title { get; } = title;
    public RabbitUnit Unit { get; } = unit;
    [ObservableProperty] public partial IReadOnlyList<BrokerChartLine> Lines { get; private set; } = [];
    /// <summary>Seconds between points: 10 for the API's samples, else the refresh interval (history kept here).</summary>
    [ObservableProperty] public partial int StepSeconds { get; private set; } = 10;
    /// <summary>"Ready 20, Unacked 0" for screen readers.</summary>
    [ObservableProperty] public partial string Summary { get; private set; } = "";

    /// <summary>
    /// Updates the cards from the API's series (adds new ones, keeps the rest in place, drops those gone). A series without
    /// samples (statistics off, or an old broker) gets its history here, one point per refresh of <paramref name="pollSeconds"/>.
    /// </summary>
    /// <summary>Lines gathered elsewhere (Proxmox rrddata): one point per <paramref name="stepSeconds"/>, the newest last.</summary>
    public void Set(IReadOnlyList<BrokerChartLine> lines, int stepSeconds)
    {
        StepSeconds = stepSeconds;
        Lines = lines;
        Summary = string.Join(", ", lines.Select(l => $"{l.Title} {l.Text}"));
    }

    public static void Update(ObservableCollection<BrokerChart> charts, IReadOnlyList<RabbitSeries> series, int pollSeconds)
    {
        var groups = RabbitCharts.Group(series);
        for (var i = charts.Count - 1; i >= 0; i--)
            if (!groups.Any(g => g.Title == charts[i].Title)) charts.RemoveAt(i);
        for (var gi = 0; gi < groups.Count; gi++)
        {
            var g = groups[gi];
            var chart = charts.FirstOrDefault(c => c.Title == g.Title);
            if (chart is null) charts.Insert(Math.Min(gi, charts.Count), chart = new BrokerChart(g.Title, g.Unit));
            var lines = new BrokerChartLine[g.Lines.Count];
            var sampled = false;
            for (var i = 0; i < lines.Length; i++)
            {
                var (s, slot) = (g.Lines[i].Series, g.Lines[i].Slot);
                var line = chart.Lines.FirstOrDefault(l => l.Name == s.Name) ?? new BrokerChartLine(s.Name, slot);
                sampled |= s.History.Length > 0;
                line.Values = s.History.Length > 0 ? s.History : [.. line.Values.Skip(Math.Max(0, line.Values.Count - Samples + 1)), s.Current];
                line.Text = RabbitCharts.Format(g.Unit, s.Current);
                lines[i] = line;
            }
            chart.StepSeconds = sampled ? 10 : Math.Max(1, pollSeconds);
            chart.Lines = lines;
            chart.Summary = string.Join(", ", lines.Select(l => $"{l.Title} {l.Text}"));
        }
    }
}

/// <summary>The actions both kinds of broker tab offer: queues, exchanges, bindings, publishing, connections.</summary>
public abstract partial class BrokerTabBase
{
    /// <summary>A line under the toolbar after an action ("Published and confirmed."); cleared by the next one.</summary>
    [ObservableProperty] public partial string? Notice { get; protected set; }

    IReadOnlyList<string>? _vhostNames;

    /// <summary>The broker's virtual hosts (for pickers), read once per tab and again after a change.</summary>
    protected async Task<IReadOnlyList<string>> VhostNamesAsync(bool reload = false)
    {
        if (_vhostNames is null || reload)
        {
            try { _vhostNames = await Api().VhostNamesAsync(CancellationToken.None); }
            catch (Exception ex) when (ex is RabbitApiException or HttpRequestException or InvalidOperationException or TaskCanceledException) { _vhostNames ??= ["/"]; }
        }
        return _vhostNames;
    }

    /// <summary>Names of a vhost's queues or exchanges for a picker; empty when they can't be read.</summary>
    protected async Task<IReadOnlyList<string>> NamesAsync(string kind, string vhost)
    {
        try { return await Api().NamesAsync(kind, vhost, CancellationToken.None); }
        catch (Exception ex) when (ex is RabbitApiException or HttpRequestException or InvalidOperationException or TaskCanceledException) { return []; }
    }

    static string Default(IReadOnlyList<string> vhosts, string? vhost) => vhost is not null && vhosts.Contains(vhost) ? vhost : vhosts.Contains("/") ? "/" : vhosts.FirstOrDefault() ?? "/";

    /// <summary>Add queue: name, type (classic, quorum, stream), durability, x-arguments with help for the type.</summary>
    protected async Task AddQueueAsync(string? vhost)
    {
        var vhosts = await VhostNamesAsync();
        var form = new BrokerFormViewModel("Add a queue", "Add queue")
        {
            BrokerField.Choice("Virtual host", vhosts, Default(vhosts, vhost)),
            BrokerField.Choice("Type", RabbitArguments.QueueTypes),
            BrokerField.Text("Name", "", "orders.created"),
            BrokerField.Check("Durable", true, "Survives a broker restart (quorum queues and streams always are)"),
            BrokerField.Check("Auto delete", false, "Deleted when its last consumer goes (classic only)"),
            BrokerField.Multiline("Arguments", "", "x-max-length = 10000", RabbitArguments.HelpFor("classic")),
        };
        form.Changed = f => f["Arguments"].Help = RabbitArguments.HelpFor(f.Value("Type"));
        form.Validate = f =>
        {
            if (f.Value("Name").Trim().Length == 0) return "Name the queue.";
            try { RabbitArguments.Parse(f.Value("Arguments")); return null; }
            catch (FormatException ex) { return ex.Message; }
        };
        if (!await AskAsync(form)) return;
        var (v, name, type) = (form.Value("Virtual host"), form.Value("Name").Trim(), form.Value("Type"));
        if (await ActAsync("Add queue", (api, ct) => api.DeclareQueueAsync(v, name, type, type != "classic" || form.Checked("Durable"),
            type == "classic" && form.Checked("Auto delete"), RabbitArguments.Parse(form.Value("Arguments")), ct)))
            Notice = $"Queue {name} added to {v}.";
    }

    /// <summary>Add exchange: name, type, durability, internal, alternate exchange and other arguments.</summary>
    protected async Task AddExchangeAsync(string? vhost)
    {
        var vhosts = await VhostNamesAsync();
        var form = new BrokerFormViewModel("Add an exchange", "Add exchange")
        {
            BrokerField.Choice("Virtual host", vhosts, Default(vhosts, vhost)),
            BrokerField.Text("Name", "", "orders"),
            // NOTE: a fixed list of types; plugin exchange types beyond these (x-delayed-message…) would come from the node's exchange_types.
            BrokerField.Choice("Type", ["direct", "fanout", "topic", "headers", "x-local-random", "x-consistent-hash"]),
            BrokerField.Check("Durable", true),
            BrokerField.Check("Auto delete", false, "Deleted when its last binding goes"),
            BrokerField.Check("Internal", false, "Clients can't publish to it directly (only other exchanges)"),
            BrokerField.Multiline("Arguments", "", "alternate-exchange = unrouted", RabbitArguments.HelpFor(null)),
        };
        form.Validate = f =>
        {
            if (f.Value("Name").Trim().Length == 0) return "Name the exchange.";
            try { RabbitArguments.Parse(f.Value("Arguments")); return null; }
            catch (FormatException ex) { return ex.Message; }
        };
        if (!await AskAsync(form)) return;
        var (v, name) = (form.Value("Virtual host"), form.Value("Name").Trim());
        if (await ActAsync("Add exchange", (api, ct) => api.DeclareExchangeAsync(v, name, form.Value("Type"), form.Checked("Durable"), form.Checked("Auto delete"),
            form.Checked("Internal"), RabbitArguments.Parse(form.Value("Arguments")), ct)))
            Notice = $"Exchange {name} added to {v}.";
    }

    protected async Task DeleteQueuesAsync(IReadOnlyList<(string Vhost, string Name)> queues)
    {
        if (queues.Count == 0) return;
        var form = new BrokerFormViewModel(queues.Count == 1 ? $"Delete queue {queues[0].Name}" : $"Delete {queues.Count} queues", "Delete",
            "The queue and every message in it are gone for good.")
        {
            BrokerField.Check("Only if empty", false),
            BrokerField.Check("Only if unused", false, "No consumers"),
        };
        if (!await AskAsync(form)) return;
        if (await ActAsync("Delete queue", async (api, ct) =>
        {
            foreach (var (v, n) in queues) await api.DeleteQueueAsync(v, n, ct, form.Checked("Only if empty"), form.Checked("Only if unused"));
        })) Notice = $"Deleted {string.Join(", ", queues.Select(q => q.Name))}.";
    }

    protected async Task PurgeQueuesAsync(IReadOnlyList<(string Vhost, string Name)> queues)
    {
        if (queues.Count == 0 || !await Ui.ConfirmAsync("Purge", $"Remove every ready message from {string.Join(", ", queues.Select(q => q.Name))}? Unacknowledged messages stay.", "Purge", danger: true)) return;
        if (await ActAsync("Purge", async (api, ct) => { foreach (var (v, n) in queues) await api.PurgeQueueAsync(v, n, ct); }))
            Notice = $"Purged {string.Join(", ", queues.Select(q => q.Name))}.";
    }

    protected async Task DeleteExchangesAsync(IReadOnlyList<(string Vhost, string Name)> exchanges)
    {
        if (exchanges.Count == 0 || !await Ui.ConfirmAsync("Delete exchange", $"Delete {string.Join(", ", exchanges.Select(e => e.Name))} and its bindings?", "Delete", danger: true)) return;
        if (await ActAsync("Delete exchange", async (api, ct) => { foreach (var (v, n) in exchanges) await api.DeleteExchangeAsync(v, n, ct); }))
            Notice = $"Deleted {string.Join(", ", exchanges.Select(e => e.Name))}.";
    }

    protected async Task CloseConnectionsAsync(IReadOnlyList<string> names)
    {
        if (names.Count == 0) return;
        var form = new BrokerFormViewModel(names.Count == 1 ? "Close connection" : $"Close {names.Count} connections", "Close connection", string.Join("\n", names))
        {
            BrokerField.Text("Reason", "Closed via PostFree", help: "Sent to the client with the close"),
        };
        if (!await AskAsync(form)) return;
        if (await ActAsync("Close connection", async (api, ct) => { foreach (var n in names) await api.CloseConnectionAsync(n, form.Value("Reason"), ct); }))
            Notice = $"Closed {names.Count} connection{(names.Count == 1 ? "" : "s")}.";
    }

    /// <summary>
    /// Publish: to an exchange (or a queue through the default exchange) with properties and headers. With "Publisher confirms" the
    /// message goes over AMQP and waits for the broker's confirm (mandatory: an unroutable one is reported); else through the API.
    /// </summary>
    protected async Task PublishAsync(string vhost, string exchange, string routingKey = "")
    {
        var form = new BrokerFormViewModel(exchange.Length == 0 ? $"Publish to queue {routingKey}" : $"Publish to {exchange}", "Publish")
        {
            BrokerField.Text("Routing key", routingKey, mono: true),
            BrokerField.Choice("Delivery mode", ["Non-persistent", "Persistent"]),
            BrokerField.Multiline("Headers", "", "tenant = acme"),
            BrokerField.Multiline("Properties", "", "content_type = application/json",
                "content_type, content_encoding, correlation_id, message_id, reply_to, expiration, priority, type, app_id, user_id"),
            BrokerField.Multiline("Payload", ""),
            BrokerField.Choice("Payload encoding", ["String", "Base64"]),
            BrokerField.Check("Publisher confirms (AMQP)", true, "Wait for the broker to confirm, and report an unroutable message; off: the HTTP API"),
        };
        form.Validate = f =>
        {
            try
            {
                Properties(f);
                if (f.Value("Payload encoding") == "Base64") Convert.FromBase64String(f.Value("Payload"));
                return null;
            }
            catch (FormatException ex) { return ex.Message; }
        };
        if (!await AskAsync(form)) return;
        var props = Properties(form);
        var base64 = form.Value("Payload encoding") == "Base64";
        var (payload, key) = (form.Value("Payload"), form.Value("Routing key"));
        string? outcome = null;
        if (!await ActAsync("Publish", async (api, ct) =>
        {
            if (form.Checked("Publisher confirms (AMQP)"))
                outcome = await Task.Run(() => RabbitAmqp.PublishAsync(api.Target, vhost, exchange, key, base64 ? Convert.FromBase64String(payload) : Encoding.UTF8.GetBytes(payload), props, ct), ct)
                    ?? "Published and confirmed by the broker.";
            else outcome = await api.PublishAsync(vhost, exchange, key, payload, base64, props, ct) ? "Published (routed)." : "Published, but no queue was bound for it (not routed).";
        })) return;
        Notice = outcome;
    }

    static JsonObject Properties(BrokerFormViewModel f)
    {
        var props = RabbitArguments.Parse(f.Value("Properties"));
        props["delivery_mode"] = f.Value("Delivery mode") == "Persistent" ? 2 : 1;
        if (RabbitArguments.Parse(f.Value("Headers")) is { Count: > 0 } headers) props["headers"] = headers;
        return props;
    }

    /// <summary>Bind: a queue (or exchange) to an exchange with a routing key and arguments.</summary>
    protected async Task BindAsync(string vhost, string? source, string? destination, bool toQueue)
    {
        var exchanges = await NamesAsync("exchanges", vhost);
        var form = new BrokerFormViewModel("Add a binding", "Bind");
        if (source is null) form.Add(BrokerField.Choice("From exchange", [.. exchanges.Where(e => e.Length > 0)]));
        if (destination is null)
        {
            form.Add(BrokerField.Choice("To", ["Queue", "Exchange"]));
            form.Add(BrokerField.Text("Destination", "", "orders.created"));
        }
        form.Add(BrokerField.Text("Routing key", "", "order.* (topic), a key (direct); headers exchanges use the arguments", mono: true));
        form.Add(BrokerField.Multiline("Arguments", "", "x-match = all"));
        form.Validate = f =>
        {
            if (destination is null && f.Value("Destination").Trim().Length == 0) return "Name the destination.";
            try { RabbitArguments.Parse(f.Value("Arguments")); return null; }
            catch (FormatException ex) { return ex.Message; }
        };
        if (!await AskAsync(form)) return;
        var src = source ?? form.Value("From exchange");
        var dest = destination ?? form.Value("Destination").Trim();
        var queue = destination is null ? form.Value("To") == "Queue" : toQueue;
        if (await ActAsync("Bind", (api, ct) => api.BindAsync(vhost, src, dest, queue, form.Value("Routing key"), RabbitArguments.Parse(form.Value("Arguments")), ct)))
            Notice = $"Bound {dest} to {src}.";
    }

    /// <summary>Removes bindings (rows of a bindings list: vhost, source, destination type, destination, properties key).</summary>
    protected async Task UnbindAsync(IReadOnlyList<RabbitRow> bindings)
    {
        var rows = bindings.Where(b => b.KeyParts is [_, { Length: > 0 }, ..]).ToList(); // the default exchange's implicit bindings can't go
        if (rows.Count == 0 || !await Ui.ConfirmAsync("Unbind", $"Remove {rows.Count} binding{(rows.Count == 1 ? "" : "s")}?", "Unbind", danger: true)) return;
        if (await ActAsync("Unbind", async (api, ct) =>
        {
            foreach (var r in rows)
                if (r.KeyParts is [var v, var src, var type, var dest, var props]) await api.UnbindAsync(v, src, dest, type == "queue", props, ct);
        })) Notice = $"Removed {rows.Count} binding{(rows.Count == 1 ? "" : "s")}.";
    }

    /// <summary>Move messages: a one-off shovel to another queue of the virtual host (needs the shovel plugin).</summary>
    protected async Task MoveMessagesAsync(string vhost, string queue)
    {
        var queues = (await NamesAsync("queues", vhost)).Where(q => q != queue).ToList();
        var form = new BrokerFormViewModel($"Move messages from {queue}", "Move messages",
            "A shovel moves the messages that are in the queue now to the destination, then removes itself.")
        {
            BrokerField.Choice("Destination queue", queues),
        };
        form.Validate = f => f.Value("Destination queue").Length == 0 ? "Pick the queue to move them to." : null;
        if (!await AskAsync(form)) return;
        var to = form.Value("Destination queue");
        if (await ActAsync("Move messages", (api, ct) => api.MoveMessagesAsync(vhost, queue, to, ct)))
            Notice = $"Moving the messages of {queue} to {to}.";
    }
}
