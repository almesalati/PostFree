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
}
