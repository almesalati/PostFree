using System.Text.Json;
using PostFree.Core.Brokers;

namespace PostFree.Core.Tests;

/// <summary>The broker health panel from checks, overview, nodes, the deepest queues and connections. No broker needed.</summary>
public sealed class RabbitHealthTests
{
    static List<RabbitHealthItem> Assess(string overview = "{}", string nodes = "[]", string queues = """{"items": []}""", string connections = """{"items": []}""",
        RabbitCheck[]? checks = null, string[]? deprecated = null)
    {
        using var o = JsonDocument.Parse(overview);
        using var n = JsonDocument.Parse(nodes);
        using var q = JsonDocument.Parse(queues);
        using var c = JsonDocument.Parse(connections);
        return RabbitHealth.Assess(o.RootElement, n.RootElement, q.RootElement, c.RootElement, checks ?? [], deprecated ?? []);
    }

    [Fact]
    public void A_quiet_broker_is_healthy()
    {
        var item = Assess(nodes: """[{"name": "rabbit@a", "running": true, "partitions": [], "mem_used": 10, "mem_limit": 100}]""",
            checks: [new("virtual-hosts", true, null)]).Single();
        Assert.Equal(RabbitSeverity.Ok, item.Severity);
        Assert.Contains("1 health checks pass", item.Detail);
    }

    [Fact]
    public void Problems_come_worst_first_with_the_list_to_look_at()
    {
        var items = Assess(
            overview: """{"node": "rabbit@a", "message_stats": {"return_unroutable_details": {"rate": 2.0}, "drop_unroutable_details": {"rate": 0.0}}}""",
            nodes: """
                [{"name": "rabbit@a", "running": true, "partitions": ["rabbit@c"], "mem_used": 85, "mem_limit": 100, "disk_free": 15, "disk_free_limit": 10, "fd_used": 95, "fd_total": 100},
                 {"name": "rabbit@b", "running": true, "mem_used": 120, "mem_limit": 100, "mem_alarm": true},
                 {"name": "rabbit@c", "running": false}]
                """,
            queues: """
                {"items": [{"name": "orders", "type": "quorum", "state": "running", "messages": 1200, "consumers": 0},
                           {"name": "audit", "type": "stream", "state": "running", "messages": 900, "consumers": 0},
                           {"name": "busy", "type": "classic", "state": "running", "messages": 50, "consumers": 2},
                           {"name": "broken", "type": "classic", "state": "crashed", "messages": 3, "consumers": 0}]}
                """,
            connections: """{"items": [{"name": "c1", "state": "blocked"}, {"name": "c2", "state": "blocking"}, {"name": "c3", "state": "flow"}, {"name": "c4", "state": "running"}]}""",
            checks: [new("virtual-hosts", true, null), new("certificate-expiration/1/months", false, "listener 5671 expires soon")],
            deprecated: ["transient_nonexcl_queues"]);
        string[] titles = [.. items.Select(i => i.Title)];

        Assert.True(items.Zip(items.Skip(1)).All(p => p.First.Severity >= p.Second.Severity), "worst first");
        Assert.Contains("Node rabbit@c is down", titles);
        Assert.Contains("Network partition on rabbit@a", titles);
        Assert.Contains("Memory alarm on rabbit@b", titles);
        Assert.Contains(titles, t => t.StartsWith("Memory on rabbit@a is at", StringComparison.Ordinal));
        Assert.Contains("Disk space on rabbit@a is low", titles);
        Assert.Contains(titles, t => t.StartsWith("File descriptors on rabbit@a", StringComparison.Ordinal));
        Assert.Contains("A TLS certificate expires within a month", titles);
        Assert.Contains(items, i => i.Detail.Contains("listener 5671 expires soon (checked on rabbit@a)", StringComparison.Ordinal));

        var idle = items.Single(i => i.Title.EndsWith("messages with no consumer", StringComparison.Ordinal));
        Assert.Equal((RabbitSeverity.Warning, RabbitHealthLink.Queues), (idle.Severity, idle.Link));
        Assert.StartsWith("1 queue holds", idle.Title); // the stream and the consumed queue are fine; the crashed one is listed apart
        Assert.Contains("orders (1", idle.Detail);
        Assert.Contains(items, i => i.Title == "1 queue is not running" && i.Detail.StartsWith("broken (crashed)", StringComparison.Ordinal));

        Assert.Contains(items, i => i.Title == "2 connections are blocked" && i.Severity == RabbitSeverity.Critical && i.Link == RabbitHealthLink.Connections);
        Assert.Contains(items, i => i.Title == "1 connection is in flow control" && i.Severity == RabbitSeverity.Warning);
        Assert.Contains(items, i => i.Title == "Messages are unroutable" && i.Link == RabbitHealthLink.Exchanges);
        Assert.Contains(items, i => i.Title == "Deprecated features in use" && i.Link == RabbitHealthLink.DeprecatedFeatures);
        Assert.DoesNotContain(items, i => i.Severity == RabbitSeverity.Ok);
    }

    [Fact]
    public void Every_queue_counts_deepest_first_and_a_full_page_of_connections_says_or_more()
    {
        // 6,000 queues, unsorted as the broker lists them: an empty crashed one at the end, the deepest unread one in the middle.
        var queues = string.Join(',', Enumerable.Range(0, 6000).Select(i => i switch
        {
            5999 => """{"name": "late", "type": "classic", "state": "crashed", "messages": 0, "consumers": 0}""",
            3000 => """{"name": "deepest", "type": "classic", "state": "running", "messages": 9000, "consumers": 0}""",
            _ => $$"""{"name": "q{{i}}", "type": "classic", "state": "running", "messages": {{i % 7}}, "consumers": {{(i % 2 == 0 ? 1 : 0)}}}""",
        }));
        var blocked = string.Join(',', Enumerable.Range(0, 500).Select(i => $$"""{"name": "c{{i}}", "state": "blocked"}"""));
        var items = Assess(queues: $"[{queues}]", connections: $$"""{"items": [{{blocked}}]}""");

        Assert.Contains(items, i => i.Title == "1 queue is not running" && i.Detail.StartsWith("late (crashed)", StringComparison.Ordinal));
        Assert.StartsWith("deepest (9", items.Single(i => i.Title.EndsWith("messages with no consumer", StringComparison.Ordinal)).Detail);
        Assert.Contains(items, i => i.Title == "500 or more connections are blocked");
        Assert.Contains(Assess(connections: """{"items": [{"name": "c", "state": "blocked"}, {"name": "d", "state": "running"}]}"""), i => i.Title == "1 connection is blocked");
    }
}
