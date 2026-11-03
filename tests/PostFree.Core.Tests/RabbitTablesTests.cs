using System.Text.Json;
using PostFree.Core.Brokers;

namespace PostFree.Core.Tests;

/// <summary>Management API JSON into rows, charts and facts; x-arguments as typed; the definitions import preview. No broker needed.</summary>
public sealed class RabbitTablesTests
{
    [Fact]
    public void Pages_project_to_typed_cells_with_keys_and_missing_stats_left_empty()
    {
        using var doc = JsonDocument.Parse("""
            {"filtered_count": 2, "item_count": 2, "page": 1, "page_count": 3, "page_size": 2, "total_count": 6, "items": [
              {"vhost": "/", "name": "orders", "type": "quorum", "durable": true, "auto_delete": false, "exclusive": false, "arguments": {"x-queue-type": "quorum", "x-max-length": 10},
               "state": "running", "messages_ready": 5, "messages_unacknowledged": 1, "messages": 6, "consumers": 2, "memory": 2048, "node": "rabbit@a",
               "message_stats": {"publish_details": {"rate": 12.34}}},
              {"vhost": "b", "name": "plain", "type": "classic", "durable": false, "auto_delete": true, "exclusive": true, "arguments": {}, "state": "running"}
            ]}
            """);
        var page = RabbitTables.Read(doc.RootElement, RabbitTables.Queues);
        Assert.Equal((6, 2, 1, 3), (page.Total, page.Filtered, page.Page, page.PageCount));
        var cols = RabbitTables.Queues.Columns.Select(c => c.Header).ToList();
        var orders = page.Rows[0];
        Assert.Equal(["/", "orders"], orders.KeyParts);
        Assert.Equal("D max-length", orders.Values[cols.IndexOf("Features")]);
        Assert.Equal(5L, orders.Values[cols.IndexOf("Ready")]);
        Assert.Equal(12.3, orders.Values[cols.IndexOf("Incoming")]);
        Assert.Equal("2.0 KiB".Replace(".", System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator), orders.Values[cols.IndexOf("Memory")]);
        Assert.Equal("AD Excl", page.Rows[1].Values[cols.IndexOf("Features")]);
        Assert.Equal("", page.Rows[1].Values[cols.IndexOf("Incoming")]); // stats off or none yet: blank, not an error

        var asked = RabbitTables.Queues.RequestColumns.ToList();
        Assert.Contains("message_stats.publish_details.rate", asked);
        Assert.Contains("durable", asked);
        Assert.DoesNotContain("Features", asked);
        Assert.Equal("queues/%2F", RabbitTables.Queues.PathFor("/"));

    }

    [Fact]
    public void Overview_listeners_and_node_usage_read_from_their_objects()
    {
        using var doc = JsonDocument.Parse("""
            {"listeners": [{"node": "rabbit@a", "protocol": "amqp", "ip_address": "::", "port": 5672}], "contexts": []}
            """);
        var listeners = RabbitTables.Read(doc.RootElement, RabbitTables.Listeners);
        Assert.Equal(5672L, Assert.Single(listeners.Rows).Values[2]);
        Assert.Empty(RabbitTables.Read(doc.RootElement, RabbitTables.Contexts).Rows);

        using var nodes = JsonDocument.Parse("""[{"name": "rabbit@a", "fd_used": 40, "fd_total": 1000, "mem_used": 1048576, "mem_limit": 2097152, "mem_alarm": true, "uptime": 90061000}]""");
        var row = Assert.Single(RabbitTables.Read(nodes.RootElement, RabbitTables.Nodes).Rows);
        var cols = RabbitTables.Nodes.Columns.Select(c => c.Header).ToList();
        Assert.StartsWith("ALARM ", (string)row.Values[cols.IndexOf("Memory")]!);
        Assert.Equal("40 / 1,000".Replace(",", System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberGroupSeparator), row.Values[cols.IndexOf("File descriptors")]);
        Assert.Equal("1d 1h", row.Values[cols.IndexOf("Uptime")]);
    }

    [Fact]
    public void Series_turn_counter_samples_into_rates_and_keep_lengths()
    {
        using var doc = JsonDocument.Parse("""
            {"messages": 7, "messages_details": {"rate": 0.5, "samples": [{"sample": 7, "timestamp": 20000}, {"sample": 3, "timestamp": 10000}]},
             "message_stats": {"publish": 300, "publish_details": {"rate": 10.0, "samples": [{"sample": 300, "timestamp": 20000}, {"sample": 200, "timestamp": 10000}, {"sample": 100, "timestamp": 0}]}},
             "name": "q"}
            """);
        var series = RabbitTables.Series(doc.RootElement);
        var messages = series.Single(s => s.Name == "messages");
        Assert.Equal((7d, false), (messages.Current, messages.IsRate));
        Assert.Equal([3d, 7d], messages.History);
        var publish = series.Single(s => s.Name == "publish");
        Assert.Equal([10d, 10d], publish.History);
        Assert.Equal("Deliver / get", RabbitTables.Title("deliver_get"));

        var facts = RabbitTables.Facts(doc.RootElement);
        Assert.Contains(("name", "q"), facts);
        Assert.DoesNotContain(facts, f => f.Name.Contains("details", StringComparison.Ordinal) || f.Name.StartsWith("message_stats", StringComparison.Ordinal));
    }

    [Fact]
    public void Charts_group_series_with_fixed_colour_slots_and_drop_idle_rates()
    {
        static RabbitSeries S(string name, double current, bool rate = true, params double[] history) => new(name, current, history, rate);
        var groups = RabbitCharts.Group(
        [
            S("messages", 6, false, 1, 6), S("messages_ready", 5, false), S("messages_unacknowledged", 1, false),
            S("publish", 10, true, 9, 10), S("confirm", 0, true, 0, 0), S("ack", 4), S("deliver", 0), S("get", 0),
            S("recv_oct", 2048), S("send_oct", 0), S("mem_used", 1048576, false),
        ]);
        Assert.Equal(["Queued messages", "Message rates", "Data rates", "Mem used"], groups.Select(g => g.Title));
        Assert.Equal([("messages_ready", 0), ("messages_unacknowledged", 1), ("messages", 2)], groups[0].Lines.Select(l => (l.Series.Name, l.Slot)));
        Assert.Equal([("publish", 0), ("ack", 3)], groups[1].Lines.Select(l => (l.Series.Name, l.Slot))); // confirm stayed at zero; ack keeps its colour
        Assert.Equal(RabbitUnit.Bytes, groups[3].Unit);
        Assert.Single(groups[2].Lines); // send_oct idle; Deliveries (all zero, optional) left out

        var idle = RabbitCharts.Group([S("publish_in", 0), S("publish_out", 0)]);
        Assert.Equal("publish_in", Assert.Single(Assert.Single(idle).Lines).Series.Name); // an idle exchange still has its chart

        Assert.Equal((50, 10), RabbitCharts.NiceScale(41, 4, bytes: false));
        Assert.Equal((2.5, 0.5), RabbitCharts.NiceScale(2.1, 5, bytes: false));
        Assert.Equal((4096, 1024), RabbitCharts.NiceScale(3500, 4, bytes: true));
        Assert.Equal("1.5k", RabbitCharts.Axis(RabbitUnit.Rate, 1500).Replace(System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator, "."));
    }

    [Fact]
    public void Node_usage_reads_gauges_and_alarms()
    {
        using var doc = JsonDocument.Parse("""
            {"name": "rabbit@a", "type": "disc", "running": true, "uptime": 3723000, "mem_used": 512, "mem_limit": 1024, "mem_alarm": true,
             "disk_free": 1000, "disk_free_limit": 250, "disk_free_alarm": false, "fd_used": 40, "fd_total": 1000, "proc_used": 10, "proc_total": 0}
            """);
        var node = RabbitCharts.NodeUsage(doc.RootElement);
        Assert.Equal(("rabbit@a", "disc", true, "1h 2m"), (node.Name, node.Type, node.Running, node.Uptime));
        Assert.Equal([("Memory", 0.5, true), ("Disk free", 0.25, false), ("File descriptors", 0.04, false)], node.Gauges.Select(g => (g.Title, g.Fraction, g.Alarm)));
    }

    [Fact]
    public void Topology_lays_out_exchanges_by_hops_and_queues_last()
    {
        using var x = JsonDocument.Parse("""
            [{"name": "", "type": "direct"}, {"name": "amq.topic", "type": "topic"}, {"name": "orders", "type": "topic", "message_stats": {"publish_in_details": {"rate": 4}}},
             {"name": "audit", "type": "fanout"}, {"name": "loop", "type": "fanout"}]
            """);
        using var q = JsonDocument.Parse("""
            [{"name": "created", "type": "quorum", "messages": 20, "consumers": 1}, {"name": "shipped", "type": "classic", "messages": 0, "consumers": 0},
             {"name": "log", "type": "stream", "messages": 5}, {"name": "lonely", "type": "classic"}]
            """);
        using var b = JsonDocument.Parse("""
            [{"source": "", "destination": "created", "destination_type": "queue", "routing_key": "created"},
             {"source": "orders", "destination": "created", "destination_type": "queue", "routing_key": "order.created"},
             {"source": "orders", "destination": "created", "destination_type": "queue", "routing_key": "order.new"},
             {"source": "orders", "destination": "shipped", "destination_type": "queue", "routing_key": "order.shipped"},
             {"source": "orders", "destination": "audit", "destination_type": "exchange", "routing_key": "#"},
             {"source": "audit", "destination": "log", "destination_type": "queue", "routing_key": ""},
             {"source": "audit", "destination": "loop", "destination_type": "exchange", "routing_key": ""},
             {"source": "loop", "destination": "audit", "destination_type": "exchange", "routing_key": ""}]
            """);
        var map = RabbitTopology.Build(x.RootElement, q.RootElement, b.RootElement, all: false);
        Assert.Equal(1, map.Hidden); // amq.topic: nothing bound
        TopologyNode N(string key) => map.Nodes.Single(n => n.Key == key);
        Assert.Equal(0, N("e:orders").Column);
        Assert.True(N("e:audit").Column >= 1); // fed by orders (and a loop: the passes stop)
        Assert.Equal(map.Columns - 1, N("q:created").Column);
        Assert.Equal(N("q:lonely").Column, N("q:log").Column);
        Assert.Equal(20, N("q:created").Load);
        var created = map.Edges.Single(e => map.Nodes[e.To].Name == "created");
        Assert.Equal(("orders", "order.created, order.new"), (map.Nodes[created.From].Name, created.Keys)); // merged, default exchange left out
        Assert.Equal("", map.Edges.Single(e => map.Nodes[e.To].Name == "log").Keys);
        var queues = map.Nodes.Where(n => n.IsQueue).OrderBy(n => n.Y).ToList();
        Assert.Equal("lonely", queues[^1].Name); // unbound queues last
        Assert.All(queues.Zip(queues.Skip(1)), p => Assert.True(p.Second.Y - p.First.Y >= 1));
        Assert.Contains(RabbitTopology.Build(x.RootElement, q.RootElement, b.RootElement, all: true).Nodes, n => n.Name == "amq.topic");
    }

    [Fact]
    public void Arguments_parse_from_lines_or_json()
    {
        var args = RabbitArguments.Parse("x-max-length = 1000\n# a comment\nx-overflow=reject-publish\nx-single-active-consumer=true\nx-dead-letter-exchange=\"42\"");
        Assert.Equal("""{"x-max-length":1000,"x-overflow":"reject-publish","x-single-active-consumer":true,"x-dead-letter-exchange":"42"}""", args.ToJsonString());
        Assert.Equal("""{"x-max-age":"7D"}""", RabbitArguments.Parse("""{"x-max-age": "7D"}""").ToJsonString());
        Assert.Empty(RabbitArguments.Parse(""));
        Assert.Throws<FormatException>(() => RabbitArguments.Parse("no equals sign"));
        Assert.Contains("x-max-age", RabbitArguments.HelpFor("stream"));
        Assert.DoesNotContain("x-max-priority", RabbitArguments.HelpFor("quorum"));
    }

    [Fact]
    public void Definitions_diff_lists_added_changed_and_unchanged()
    {
        const string broker = """
            {"rabbit_version": "4.1.0", "queues": [{"name": "a", "vhost": "/", "durable": true, "arguments": {}}, {"name": "b", "vhost": "/", "durable": true, "arguments": {}}],
             "users": [{"name": "guest", "tags": ["administrator"], "limits": {}, "hashing_algorithm": "rabbit_password_hashing_sha256"}]}
            """;
        const string file = """
            {"queues": [{"name": "a", "vhost": "/", "durable": true, "arguments": {}}, {"name": "b", "vhost": "/", "durable": false, "arguments": {}}, {"name": "c", "vhost": "/", "durable": true, "arguments": {}}],
             "users": [{"name": "guest", "tags": ["administrator"]}],
             "bindings": [{"source": "x", "vhost": "/", "destination": "a", "destination_type": "queue", "routing_key": "k", "arguments": {}}]}
            """;
        var diff = RabbitDefinitions.Diff(broker, file);
        Assert.Equal([
            new DefinitionChange("users", "guest", DefinitionChangeKind.Unchanged),
            new DefinitionChange("queues", "/ · a", DefinitionChangeKind.Unchanged),
            new DefinitionChange("queues", "/ · b", DefinitionChangeKind.Changed),
            new DefinitionChange("queues", "/ · c", DefinitionChangeKind.Added),
            new DefinitionChange("bindings", "/ · x · queue · a · k", DefinitionChangeKind.Added),
        ], diff);
        Assert.Throws<JsonException>(() => RabbitDefinitions.Diff(broker, "[1]"));
    }

    [Fact]
    public void Queue_trend_reads_samples_oldest_first_and_compares_by_value()
    {
        using var doc = JsonDocument.Parse("""
            {"items": [{"vhost": "/", "name": "q", "messages": 3, "messages_details": {"samples": [{"sample": 3, "timestamp": 3000}, {"sample": 1, "timestamp": 2000}, {"sample": 0, "timestamp": 1000}]}},
                       {"vhost": "/", "name": "r"}]}
            """);
        var trend = RabbitTables.Queues.Columns.ToList().FindIndex(c => c.Header == "Trend");
        var rows = RabbitTables.Read(doc.RootElement, RabbitTables.Queues).Rows;
        var t = Assert.IsType<RabbitTrend>(rows[0].Values[trend]);
        Assert.Equal([0d, 1, 3], t.Values);
        Assert.Equal(t, new RabbitTrend([0, 1, 3])); // an unchanged page compares equal: no repaint
        Assert.Equal("", rows[1].Values[trend]); // stats off: blank
        Assert.Contains("messages_details.samples", RabbitTables.Queues.RequestColumns);
    }

    [Fact]
    public void Node_memory_groups_its_parts_largest_first_with_unused_last()
    {
        using var doc = JsonDocument.Parse("""
            {"memory": {"connection_readers": 100, "connection_other": 300, "queue_procs": 200, "quorum_queue_procs": 50, "binary": 1000, "code": 500,
                        "allocated_unused": 2000, "strategy": "rss", "total": {"erlang": 3000, "rss": 4194304, "allocated": 5000}}}
            """);
        var m = RabbitCharts.Memory(doc.RootElement);
        Assert.Equal(["Binaries", "Code and atoms", "Connections", "Queues", "Allocated, unused"], m.Parts.Select(p => p.Title));
        Assert.Equal((400L, 0), (m.Parts[2].Bytes, m.Parts[2].Slot));
        Assert.Equal(-1, m.Parts[^1].Slot);
        Assert.Equal(1, m.Parts.Sum(p => p.Fraction), 6);
        Assert.StartsWith("4.0", m.Total.Replace(',', '.'));
        Assert.EndsWith("(rss)", m.Total);
        using var none = JsonDocument.Parse("{}");
        Assert.Empty(RabbitCharts.Memory(none.RootElement).Parts);
    }

    [Fact]
    public void Policy_presets_parse_and_operator_ones_use_operator_keys()
    {
        string[] operatorKeys = ["expires", "message-ttl", "max-length", "max-length-bytes", "max-in-memory-length", "max-in-memory-bytes", "delivery-limit", "overflow", "queue-version", "target-group-size"];
        foreach (var p in RabbitArguments.PolicyPresets)
        {
            var definition = RabbitArguments.Parse(p.Definition);
            Assert.NotEmpty(definition);
            if (p.Operator) Assert.All(definition.Select(kv => kv.Key), k => Assert.Contains(k, operatorKeys));
        }
        Assert.Equal(10000L, (long)RabbitArguments.Parse(RabbitArguments.PolicyPresets.First(p => p.Title.StartsWith("Max length, drop", StringComparison.Ordinal)).Definition)["max-length"]!);
    }
}
