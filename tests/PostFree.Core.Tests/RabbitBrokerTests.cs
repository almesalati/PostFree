using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PostFree.Core.Brokers;
using Testcontainers.RabbitMq;

namespace PostFree.Core.Tests;

/// <summary>
/// One RabbitMQ 4 container (management, shovel and federation plugins, statistics every second) for the class; without Docker
/// every test is skipped with the reason.
/// </summary>
public sealed class RabbitFixture : IAsyncLifetime
{
    const string Plugins = "[rabbitmq_management,rabbitmq_prometheus,rabbitmq_shovel,rabbitmq_shovel_management,rabbitmq_federation,rabbitmq_federation_management].\n";

    readonly RabbitMqContainer _container = new RabbitMqBuilder("rabbitmq:4-management")
        .WithPortBinding(15672, true)
        .WithResourceMapping(Encoding.UTF8.GetBytes(Plugins), "/etc/rabbitmq/enabled_plugins")
        .WithResourceMapping(Encoding.UTF8.GetBytes("collect_statistics_interval = 1000\n"), "/etc/rabbitmq/conf.d/90-tests.conf")
        .Build();

    public string? Unavailable { get; private set; }
    public BrokerTarget Target { get; private set; } = null!;
    public RabbitApi Api { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        try
        {
            await _container.StartAsync();
            var amqp = new Uri(_container.GetConnectionString());
            Target = new BrokerTarget(new Uri($"http://{_container.Hostname}:{_container.GetMappedPublicPort(15672)}/api/"),
                new Uri($"amqp://{amqp.Host}:{amqp.Port}"), "rabbitmq", "rabbitmq", false, null);
            Api = new RabbitApi(Target);
            for (var i = 0; ; i++) // the management listener starts a moment after the broker says it is up
            {
                try { using var _ = await Api.GetAsync("overview", CancellationToken.None); break; }
                catch (HttpRequestException) when (i < 60) { await Task.Delay(500); }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Unavailable = $"RabbitMQ container unavailable (Docker needed): {ex.GetType().Name}: {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync()
    {
        Api?.Dispose();
        await _container.DisposeAsync();
    }

    /// <summary>Declares (or deletes) <paramref name="count"/> classic queues "prefix0000"… over one AMQP channel, without waiting for each.</summary>
    public async Task DeclareQueuesAsync(string prefix, int count, CancellationToken ct, bool delete = false)
    {
        var factory = new RabbitMQ.Client.ConnectionFactory { Uri = Target.AmqpUrl, UserName = Target.Username!, Password = Target.Password! };
        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        for (var i = 0; i < count; i++)
        {
            var name = $"{prefix}{i:D4}";
            if (delete) await channel.QueueDeleteAsync(name, false, false, noWait: true, cancellationToken: ct);
            else await channel.QueueDeclareAsync(name, true, false, false, null, passive: false, noWait: true, cancellationToken: ct);
        }
        await channel.QueueDeclareAsync("", false, true, true, cancellationToken: ct); // answered after everything before it
    }
}

/// <summary>The management API and AMQP against a real RabbitMQ 4: every page's reads and actions, tail, publish confirms, firehose, definitions, plugins.</summary>
public sealed class RabbitBrokerTests(RabbitFixture mq) : IClassFixture<RabbitFixture>
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    RabbitApi Api => mq.Api;

    void SkipWithoutDocker() => Assert.SkipWhen(mq.Unavailable is not null, mq.Unavailable ?? "");

    static async Task Until(Func<Task<bool>> done, string what, int seconds = 30)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!await done())
        {
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for {what}");
            await Task.Delay(250);
        }
    }

    async Task<long> Messages(string vhost, string queue)
    {
        using var doc = await Api.GetAsync(RabbitApi.QueuePath(vhost, queue) + "?columns=messages", Ct);
        return RabbitTables.Get(doc.RootElement, "messages") is { } m && m.TryGetInt64(out var n) ? n : 0;
    }

    [Fact]
    public async Task Overview_nodes_and_plugin_pages()
    {
        SkipWithoutDocker();
        using var overview = await Api.OverviewAsync(Ct);
        Assert.StartsWith("4.", overview.RootElement.GetProperty("rabbitmq_version").GetString());
        Assert.NotEmpty(RabbitTables.Read(overview.RootElement, RabbitTables.Listeners).Rows);
        var extensions = await Api.ExtensionsAsync(Ct);
        Assert.Contains("shovel", extensions);
        Assert.Contains("federation", extensions);
        Assert.Equal("rabbitmq (administrator)", await Api.WhoAmIAsync(Ct));

        var procs = RabbitTables.Nodes.Columns.ToList().FindIndex(c => c.Header == "Erlang processes");
        await Until(async () => // node stats arrive a moment after start
            ((string?)Assert.Single((await Api.ListAsync(RabbitTables.Nodes, null, new(), Ct)).Rows).Values[procs])?.Contains(" / ", StringComparison.Ordinal) == true,
            "the node's usage");
        await Api.SetClusterNameAsync("postfree-test", Ct);
        using var name = await Api.GetAsync("cluster-name", Ct);
        Assert.Equal("postfree-test", name.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Queues_declare_page_filter_get_purge_and_delete()
    {
        SkipWithoutDocker();
        await Api.DeclareQueueAsync("/", "qt.classic", "classic", true, false, RabbitArguments.Parse("x-max-length=100"), Ct);
        await Api.DeclareQueueAsync("/", "qt.quorum", "quorum", true, false, RabbitArguments.Parse("x-delivery-limit=5"), Ct);
        await Api.DeclareQueueAsync("/", "qt.stream", "stream", true, false, RabbitArguments.Parse("x-max-age=1h"), Ct);

        var page = await Api.ListAsync(RabbitTables.Queues, "/", new RabbitListQuery("^qt\\.", Regex: true, PageSize: 2, Sort: "name"), Ct);
        Assert.Equal(["qt.classic", "qt.quorum"], page.Rows.Select(r => r.KeyParts[1]));
        Assert.Equal(2, page.PageCount);
        var types = RabbitTables.Queues.Columns.ToList().FindIndex(c => c.Header == "Type");
        Assert.Equal("quorum", page.Rows[1].Values[types]);
        var last = await Api.ListAsync(RabbitTables.Queues, null, new RabbitListQuery("qt.", Page: 2, PageSize: 2, Sort: "name"), Ct);
        Assert.Equal("qt.stream", Assert.Single(last.Rows).KeyParts[1]);

        for (var i = 0; i < 3; i++)
            Assert.True(await Api.PublishAsync("/", "", "qt.classic", "{\"n\": " + i + "}", false, new JsonObject { ["content_type"] = "application/json" }, Ct));
        var peeked = await Api.GetMessagesAsync("/", "qt.classic", 2, "ack_requeue_true", false, 50000, Ct);
        Assert.Equal(2, peeked.Count);
        Assert.Equal(("{\"n\": 0}", 2L), (peeked[0].Payload, peeked[0].Remaining));
        Assert.Contains("application/json", peeked[0].Properties);
        await Until(async () => await Messages("/", "qt.classic") == 3, "the requeued messages counted");

        using var detail = await Api.GetAsync(RabbitApi.QueuePath("/", "qt.classic") + "?" + RabbitApi.History, Ct);
        Assert.Contains(RabbitTables.Facts(detail.RootElement), f => f == ("arguments.x-max-length", "100"));
        await Until(async () =>
        {
            using var d = await Api.GetAsync(RabbitApi.QueuePath("/", "qt.classic") + "?" + RabbitApi.History, Ct);
            return RabbitTables.Series(d.RootElement).Any(s => s.Name == "messages" && s.History.Length > 0);
        }, "message count samples");

        await Api.PurgeQueueAsync("/", "qt.classic", Ct);
        await Until(async () => await Messages("/", "qt.classic") == 0, "the purge");
        await Api.DeleteQueueAsync("/", "qt.classic", Ct);
        var ex = await Assert.ThrowsAsync<RabbitApiException>(() => Api.GetAsync(RabbitApi.QueuePath("/", "qt.classic"), Ct));
        Assert.Equal(HttpStatusCode.NotFound, ex.Status);
    }

    [Fact]
    public async Task Exchanges_bind_publish_with_confirms_tail_and_unbind()
    {
        SkipWithoutDocker();
        await Api.DeclareExchangeAsync("/", "x.events", "topic", true, false, false, null, Ct);
        await Api.DeclareQueueAsync("/", "q.events", "classic", true, false, null, Ct);
        await Api.BindAsync("/", "x.events", "q.events", toQueue: true, "order.*", null, Ct);

        var bindings = await Api.ListAsync(RabbitTables.Bindings, null, new(), Ct, RabbitApi.QueuePath("/", "q.events") + "/bindings");
        var binding = bindings.Rows.Single(r => r.KeyParts[1] == "x.events");
        Assert.Equal("order.*", binding.Values[3]);

        List<BrokerMessage> seen = [];
        await using (var tail = await RabbitAmqp.TailExchangeAsync(mq.Target, "/", "x.events", "#", m => { lock (seen) seen.Add(m); }, Ct))
        {
            Assert.Null(await RabbitAmqp.PublishAsync(mq.Target, "/", "x.events", "order.created", "hello"u8.ToArray(),
                new JsonObject { ["content_type"] = "text/plain", ["delivery_mode"] = 2, ["headers"] = new JsonObject { ["tenant"] = "acme" } }, Ct));
            var unroutable = await RabbitAmqp.PublishAsync(mq.Target, "/", "amq.direct", "nobody", [1, 2, 3], [], Ct);
            Assert.Contains("NO_ROUTE", unroutable);
            await Until(() => Task.FromResult(seen.Count > 0), "the tail");
        }
        var got = seen[0];
        Assert.Equal(("order.created", "hello", false), (got.RoutingKey, got.Payload, got.IsBase64));
        Assert.Contains("\"tenant\":\"acme\"", got.Properties);
        await Until(async () => await Messages("/", "q.events") == 1, "the routed message");

        await Api.UnbindAsync("/", "x.events", "q.events", toQueue: true, binding.KeyParts[4], Ct);
        bindings = await Api.ListAsync(RabbitTables.Bindings, null, new(), Ct, RabbitApi.QueuePath("/", "q.events") + "/bindings");
        Assert.DoesNotContain(bindings.Rows, r => r.KeyParts[1] == "x.events");
        await Api.DeleteExchangeAsync("/", "x.events", Ct);
        await Api.DeleteQueueAsync("/", "q.events", Ct);
    }

    [Fact]
    public async Task Streams_tail_from_an_offset_and_the_firehose_traces_then_turns_off()
    {
        SkipWithoutDocker();
        await Api.DeclareQueueAsync("/", "s.log", "stream", true, false, null, Ct);
        Assert.Null(await RabbitAmqp.PublishAsync(mq.Target, "/", "", "s.log", "line 1"u8.ToArray(), [], Ct));
        List<BrokerMessage> stream = [];
        await using (await RabbitAmqp.TailStreamAsync(mq.Target, "/", "s.log", "first", m => { lock (stream) stream.Add(m); }, Ct))
            await Until(() => Task.FromResult(stream.Count > 0), "the stream tail");
        Assert.Equal("line 1", stream[0].Payload);

        await Api.PutVhostAsync("traced", Ct, description: "for the firehose");
        await Api.SetPermissionsAsync("traced", "rabbitmq", ".*", ".*", ".*", Ct);
        List<BrokerMessage> traced = [];
        await using (await RabbitAmqp.FirehoseAsync(mq.Target, "traced", m => { lock (traced) traced.Add(m); }, Ct))
        {
            using (var vhost = await Api.GetAsync("vhosts/traced", Ct)) Assert.True(vhost.RootElement.GetProperty("tracing").GetBoolean());
            await RabbitAmqp.PublishAsync(mq.Target, "traced", "amq.topic", "a.b", "traced!"u8.ToArray(), [], Ct);
            await Until(() => Task.FromResult(traced.Count > 0), "the firehose");
        }
        Assert.Equal(("publish", "amq.topic", "a.b", "traced!"), (traced[0].Event, traced[0].Exchange, traced[0].RoutingKey, traced[0].Payload));
        using (var vhost = await Api.GetAsync("vhosts/traced", Ct))
        {
            Assert.False(vhost.RootElement.GetProperty("tracing").GetBoolean()); // turned off when the tracer closed
            Assert.Equal("for the firehose", vhost.RootElement.GetProperty("description").GetString()); // the rest kept
        }
    }

    [Fact]
    public async Task Connections_and_channels_list_and_close_with_a_reason()
    {
        SkipWithoutDocker();
        await using var amqp = await RabbitAmqp.OpenAsync(mq.Target, "/", Ct);
        RabbitRow? conn = null;
        await Until(async () =>
        {
            conn = (await Api.ListAsync(RabbitTables.Connections, null, new(), Ct)).Rows.FirstOrDefault();
            return conn is not null;
        }, "the connection in the list");
        var cols = RabbitTables.Connections.Columns.ToList();
        Assert.Equal("rabbitmq", conn!.Values[cols.FindIndex(c => c.Header == "User")]);
        Assert.StartsWith("RabbitMQ", (string)conn.Values[cols.FindIndex(c => c.Header == "Client")]!);
        await Until(async () => (await Api.ListAsync(RabbitTables.Channels, "/", new(), Ct)).Rows.Count > 0, "the channel");

        await Api.CloseConnectionAsync(conn.Key, "closed by the test", Ct);
        await Until(async () => (await Api.ListAsync(RabbitTables.Connections, null, new(), Ct)).Rows.Count == 0, "the close");
    }

    [Fact]
    public async Task Health_cluster_operations_node_memory_trends_and_bulk_matching()
    {
        SkipWithoutDocker();
        var checks = await Api.HealthChecksAsync(Ct);
        Assert.Equal(RabbitHealth.Checks.Length, checks.Count); // RabbitMQ 4 has every one
        Assert.All(checks, c => Assert.True(c.Passed, $"{c.Path}: {c.Reason}"));
        using (var reads = await Api.HealthReadsAsync(Ct))
        using (var overview = await Api.OverviewAsync(Ct))
        using (var nodes = await Api.GetAsync("nodes", Ct))
            Assert.DoesNotContain(reads.Assess(overview.RootElement, nodes.RootElement, []), i => i.Severity == RabbitSeverity.Critical);

        var node = Assert.Single(await Api.NodeNamesAsync(Ct));
        var memory = await Api.NodeMemoryAsync(node, Ct);
        Assert.Contains(memory.Parts, p => p.Title == "Code and atoms" && p.Bytes > 0);
        await Api.RebalanceQueuesAsync(Ct);
        await Api.ResetStatisticsAsync(Ct);
        await Api.RestartVhostAsync("/", node, Ct); // running already: nothing changes

        for (var i = 0; i < 3; i++) await Api.DeclareQueueAsync("/", $"bulk.{i}", "classic", true, false, null, Ct);
        var matching = await Api.MatchingAsync(RabbitTables.Queues, "/", "^bulk\\.", regex: true, Ct);
        Assert.Equal(["bulk.0", "bulk.1", "bulk.2"], matching.Rows.Select(r => r.KeyParts[1]).Order());
        Assert.True(await Api.PublishAsync("/", "", "bulk.0", "x", false, [], Ct));
        var trend = RabbitTables.Queues.Columns.ToList().FindIndex(c => c.Header == "Trend");
        await Until(async () => (await Api.ListAsync(RabbitTables.Queues, "/", new("bulk.0"), Ct)).Rows.Single().Values[trend] is RabbitTrend { Values.Count: > 0 },
            "the queue's samples in the list");
        foreach (var r in matching.Rows) await Api.DeleteQueueAsync(r.KeyParts[0], r.KeyParts[1], Ct);

        await using (await RabbitAmqp.OpenAsync(mq.Target, "/", Ct))
        {
            await Until(async () => (await Api.ListAsync(RabbitTables.Connections, null, new(), Ct)).Rows.Count > 0, "the connection");
            await Api.CloseUserConnectionsAsync("rabbitmq", "closed by the test", Ct);
            await Until(async () => (await Api.ListAsync(RabbitTables.Connections, null, new(), Ct)).Rows.Count == 0, "the user's connections closed");
        }
    }

    [Fact]
    public async Task Admin_users_vhosts_permissions_policies_limits_and_flags()
    {
        SkipWithoutDocker();
        await Api.PutUserAsync("alice", "pa55", "monitoring", Ct);
        await Api.PutUserAsync("alice", null, "management", Ct); // tags only: the password stays
        var alice = (await Api.ListAsync(RabbitTables.Users, null, new(), Ct)).Rows.Single(r => r.Key == "alice");
        Assert.Equal("management", alice.Values[1]);
        using (var who = await new RabbitApi(mq.Target with { Username = "alice", Password = "pa55" }).GetAsync("whoami", Ct))
            Assert.Equal("alice", who.RootElement.GetProperty("name").GetString());
        using (await Api.SendAsync(HttpMethod.Put, "users/nopass", new JsonObject { ["tags"] = "" }, Ct)) { }
        await Api.PutUserAsync("nopass", null, "management", Ct); // a user without a password stays without one
        Assert.Equal("management", (await Api.ListAsync(RabbitTables.Users, null, new(), Ct)).Rows.Single(r => r.Key == "nopass").Values[1]);
        await Api.DeleteAsync("users/nopass", Ct);

        await Api.PutVhostAsync("shop", Ct, description: "the shop", tags: "prod", defaultQueueType: "quorum");
        await Api.SetPermissionsAsync("shop", "alice", "", "^orders", ".*", Ct);
        await Api.SetTopicPermissionsAsync("shop", "alice", "amq.topic", "^eu\\.", ".*", Ct);
        Assert.Contains((await Api.ListAsync(RabbitTables.Permissions, "shop", new(), Ct)).Rows, r => r.Key == "alice\u001fshop\u001f");
        Assert.Single((await Api.ListAsync(RabbitTables.TopicPermissions, "shop", new(), Ct)).Rows);
        var vhost = (await Api.ListAsync(RabbitTables.Vhosts, null, new(), Ct)).Rows.Single(r => r.Key == "shop");
        Assert.Equal(("the shop", "prod", "quorum"), (vhost.Values[1], vhost.Values[2], vhost.Values[3]));

        await Api.PutPolicyAsync(false, "shop", "ttl", "^orders", "queues", 1, new JsonObject { ["message-ttl"] = 60000 }, Ct);
        await Api.PutPolicyAsync(true, "shop", "cap", ".*", "queues", 0, new JsonObject { ["max-length"] = 1000 }, Ct);
        Assert.Equal("""{"message-ttl":60000}""", (await Api.ListAsync(RabbitTables.Policies, "shop", new(), Ct)).Rows.Single().Values[4]);
        Assert.Single((await Api.ListAsync(RabbitTables.OperatorPolicies, null, new(), Ct)).Rows);

        await Api.SetLimitAsync(false, "shop", "max-queues", 10, Ct);
        await Api.SetLimitAsync(true, "alice", "max-connections", 3, Ct);
        Assert.Contains("max-queues", (string)(await Api.ListAsync(RabbitTables.VhostLimits, null, new(), Ct)).Rows.Single(r => r.Key == "shop").Values[1]!);
        Assert.Contains("max-connections", (string)(await Api.ListAsync(RabbitTables.UserLimits, null, new(), Ct)).Rows.Single(r => r.Key == "alice").Values[1]!);
        await Api.ClearLimitAsync(false, "shop", "max-queues", Ct);

        var flags = await Api.ListAsync(RabbitTables.FeatureFlags, null, new(), Ct);
        var enabled = flags.Rows.First(r => (string?)r.Values[1] == "enabled");
        await Api.EnableFeatureFlagAsync(enabled.Key, Ct); // already on: accepted
        Assert.NotEmpty((await Api.ListAsync(RabbitTables.DeprecatedFeatures, null, new(), Ct)).Rows);
        _ = await Api.ListAsync(RabbitTables.DeprecatedInUse, null, new(), Ct);

        await Api.DeleteAsync("users/alice", Ct);
        await Api.DeleteAsync("vhosts/shop", Ct);
    }

    [Fact]
    public async Task Definitions_export_preview_and_import_one_vhost()
    {
        SkipWithoutDocker();
        await Api.PutVhostAsync("defs", Ct);
        await Api.DeclareQueueAsync("defs", "kept", "classic", true, false, null, Ct);
        var current = await Api.ExportDefinitionsAsync("defs", Ct);
        var file = JsonNode.Parse(current)!.AsObject();
        file["queues"]!.AsArray().Add(new JsonObject { ["name"] = "added", ["durable"] = true, ["auto_delete"] = false, ["arguments"] = new JsonObject() });
        var diff = RabbitDefinitions.Diff(current, file.ToJsonString());
        Assert.Contains(new DefinitionChange("queues", "kept", DefinitionChangeKind.Unchanged), diff);
        Assert.Contains(new DefinitionChange("queues", "added", DefinitionChangeKind.Added), diff);

        await Api.ImportDefinitionsAsync("defs", file.ToJsonString(), Ct);
        await Until(async () => (await Api.ListAsync(RabbitTables.Queues, "defs", new(), Ct)).Rows.Count == 2, "the imported queue");
        Assert.Contains("\"rabbit_version\"", await Api.ExportDefinitionsAsync(null, Ct));
        await Api.DeleteAsync("vhosts/defs", Ct);
    }

    [Fact]
    public async Task Shovel_moves_messages_and_federation_upstreams_are_managed()
    {
        SkipWithoutDocker();
        await Api.DeclareQueueAsync("/", "move.from", "classic", true, false, null, Ct);
        await Api.DeclareQueueAsync("/", "move.to", "classic", true, false, null, Ct);
        for (var i = 0; i < 5; i++) await Api.PublishAsync("/", "", "move.from", "m" + i, false, [], Ct);
        await Api.MoveMessagesAsync("/", "move.from", "move.to", Ct);
        await Until(async () => await Messages("/", "move.to") == 5, "the moved messages");
        Assert.Equal(0, await Messages("/", "move.from"));

        await Api.PutShovelAsync("/", "copier", new JsonObject
        {
            ["src-protocol"] = "amqp091", ["src-uri"] = "amqp://", ["src-queue"] = "move.to",
            ["dest-protocol"] = "amqp091", ["dest-uri"] = "amqp://", ["dest-queue"] = "move.from",
        }, Ct);
        await Until(async () => (await Api.ListAsync(RabbitTables.Shovels, null, new(), Ct)).Rows.Any(r => r.KeyParts[1] == "copier"), "the shovel status");
        await Api.DeleteShovelAsync("/", "copier", Ct);

        await Api.PutUpstreamAsync("/", "origin", new JsonObject { ["uri"] = "amqp://elsewhere", ["expires"] = 3600000 }, Ct);
        var upstream = Assert.Single((await Api.ListAsync(RabbitTables.Upstreams, "/", new(), Ct)).Rows);
        Assert.Equal("amqp://elsewhere", upstream.Values[2]);
        _ = await Api.ListAsync(RabbitTables.FederationLinks, null, new(), Ct);
        await Api.DeleteUpstreamAsync("/", "origin", Ct);
    }

    [Fact]
    public async Task Five_thousand_queues_page_fast()
    {
        SkipWithoutDocker();
        await mq.DeclareQueuesAsync("load.", 5000, Ct);
        await Until(async () => (await Api.ListAsync(RabbitTables.Queues, "/", new RabbitListQuery("load.", PageSize: 1), Ct)).Filtered >= 5000, "5,000 queues", 120);

        // A refresh reads the page without trend samples; once a minute with them (BrokerTableViewModel), and the health panel every 15 s.
        async Task<(double Min, double Median)> Time(Func<Task> read)
        {
            var times = new List<double>();
            for (var i = 0; i < 5; i++)
            {
                var t = Stopwatch.StartNew();
                await read();
                times.Add(t.Elapsed.TotalMilliseconds);
            }
            return (times.Min(), times.Order().ElementAt(2));
        }
        RabbitRows page = null!;
        var query = new RabbitListQuery(PageSize: 500, Sort: "messages", Reverse: true);
        var plain = await Time(async () => page = await Api.ListAsync(RabbitTables.Queues with { Query = null }, null, query, Ct));
        Assert.Equal(500, page.Rows.Count);
        Assert.True(page.Total >= 5000);
        var trends = await Time(() => Api.ListAsync(RabbitTables.Queues, null, query, Ct));
        var health = await Time(async () => (await Api.HealthReadsAsync(Ct)).Dispose());
        using var doc = await Api.GetAsync($"queues?page=1&page_size=500&{RabbitTables.TrendHistory}&columns=" + string.Join(',', RabbitTables.Queues.RequestColumns), Ct);
        var p = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++) RabbitTables.Read(doc.RootElement, RabbitTables.Queues);
        var project = p.Elapsed.TotalMilliseconds / 20;
        Console.WriteLine($"[perf] 5,000 queues: page of 500 fetched + projected in {plain.Min:0} ms (median {plain.Median:0} ms), with trend samples {trends.Min:0} ms "
            + $"(median {trends.Median:0} ms); health reads {health.Min:0} ms (median {health.Median:0} ms); projection with trends {project:0.0} ms");
        Assert.True(project < 50, $"projecting 500 rows took {project:0.0} ms");
        await mq.DeclareQueuesAsync("load.", 5000, Ct, delete: true);
    }
}
