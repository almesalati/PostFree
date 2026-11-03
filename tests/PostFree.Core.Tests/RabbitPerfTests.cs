using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using PostFree.Core.Brokers;

namespace PostFree.Core.Tests;

/// <summary>
/// Message broker benchmarks: a full page of queues projected to rows, an overview's charts and a vhost's topology, from synthetic
/// management API JSON (no broker). Run in Release:
/// dotnet test --project tests/PostFree.Core.Tests -c Release -- --explicit only --filter-class *RabbitPerfTests
/// Each line: the best of a few runs, and the bytes allocated by it.
/// </summary>
public sealed class RabbitPerfTests
{
    static void Bench(string name, Func<int> action, int runs = 20)
    {
        for (var w = 0; w < 50; w++) action(); // warm-up: past tiered JIT, so the order of benchmarks doesn't matter
        var (best, bytes, n) = (double.MaxValue, 0L, 0);
        for (var i = 0; i < runs; i++)
        {
            GC.Collect();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var t = Stopwatch.GetTimestamp();
            n = action();
            var ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            if (ms < best) (best, bytes) = (ms, GC.GetTotalAllocatedBytes(precise: true) - before);
        }
        var line = $"PERF {name,-44} {Ms(best),9} ms  {bytes / 1048576.0,9:0.00} MB allocated  ({n.ToString("N0", CultureInfo.InvariantCulture)})";
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        Console.WriteLine(line);
        static string Ms(double v) => v.ToString("0.000", CultureInfo.InvariantCulture);
    }

    static string Samples(int from, int step) =>
        string.Join(',', Enumerable.Range(0, 61).Select(i => $$"""{"sample": {{from + i * step}}, "timestamp": {{1_700_000_600_000L - i * 10_000}}}"""));

    internal static string QueuesPage(int n)
    {
        var sb = new StringBuilder($$"""{"filtered_count": {{n}}, "item_count": {{n}}, "page": 1, "page_count": 1, "page_size": {{n}}, "total_count": {{n}}, "items": [""");
        for (var i = 0; i < n; i++)
            sb.Append(i == 0 ? "" : ",").Append(CultureInfo.InvariantCulture, $$$"""
                {"vhost": "/", "name": "orders.{{{i}}}", "type": "quorum", "durable": true, "auto_delete": false, "exclusive": false,
                 "arguments": {"x-queue-type": "quorum", "x-max-length": 1000}, "policy": null, "state": "running", "messages_ready": {{{i}}},
                 "messages_unacknowledged": 1, "messages": {{{i + 1}}}, "consumers": 2, "memory": 55400, "node": "rabbit@a",
                 "message_stats": {"publish_details": {"rate": 12.5}, "deliver_get_details": {"rate": 11.0}, "ack_details": {"rate": 10.0} } }
                """);
        return sb.Append("]}").ToString();
    }

    [Fact(Explicit = true)]
    public void Lists_and_charts()
    {
        using var page = JsonDocument.Parse(QueuesPage(500));
        Bench("queues page 500 rows -> cells", () => RabbitTables.Read(page.RootElement, RabbitTables.Queues).Rows.Count);

        var stats = string.Join(',', new[] { "publish", "confirm", "deliver_get", "ack", "redeliver", "get_no_ack", "deliver_no_ack", "return_unroutable", "drop_unroutable", "disk_reads", "disk_writes" }
            .Select(s => $$"""
                "{{s}}": 1000, "{{s}}_details": {"rate": 5.0, "samples": [{{Samples(1000, -50)}}]}
                """));
        using var overview = JsonDocument.Parse($$$"""
            {"message_stats": { {{{stats}}} }, "queue_totals": {"messages": 40, "messages_details": {"rate": 0, "samples": [{{{Samples(40, 0)}}}]},
             "messages_ready": 40, "messages_ready_details": {"rate": 0, "samples": [{{{Samples(40, 0)}}}]},
             "messages_unacknowledged": 0, "messages_unacknowledged_details": {"rate": 0, "samples": [{{{Samples(0, 0)}}}]} } }
            """);
        Bench("overview charts (14 series x 61 samples)", () => RabbitTables.Series(overview.RootElement).Count);
        Bench("overview charts grouped", () => RabbitCharts.Group(RabbitTables.Series(overview.RootElement)).Count);

        // A topology: 50 exchanges in a chain of 5 hops, 2,000 queues (cut to the 400 drawn), each bound to an exchange
        using var exchanges = JsonDocument.Parse("[" + string.Join(',', Enumerable.Range(0, 50).Select(i => $$"""{"name": "x{{i}}", "type": "topic"}""")) + "]");
        using var queues = JsonDocument.Parse("[" + string.Join(',', Enumerable.Range(0, 2000).Select(i => $$"""{"name": "q{{i:D4}}", "type": "classic", "messages": {{i}}}""")) + "]");
        using var bindings = JsonDocument.Parse("[" + string.Join(',',
            Enumerable.Range(10, 40).Select(i => $$"""{"source": "x{{i - 10}}", "destination": "x{{i}}", "destination_type": "exchange", "routing_key": "k"}""")
            .Concat(Enumerable.Range(0, 2000).Select(i => $$"""{"source": "x{{i % 50}}", "destination": "q{{i:D4}}", "destination_type": "queue", "routing_key": "r.{{i}}"}"""))) + "]");
        Bench("topology 2,050 nodes -> 400 drawn", () => RabbitTopology.Build(exchanges.RootElement, queues.RootElement, bindings.RootElement, false).Nodes.Count);
    }
}
