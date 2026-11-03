using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PostFree.Core.Brokers;

/// <summary>How a column's value is read and shown: text, a count, a rate per second, a byte size, a flag, a time, JSON or a list.</summary>
public enum RabbitFormat { Text, Count, Rate, Bytes, Bool, Time, Json, List }

/// <summary>A list column: its header and the API field it reads (a dotted path), or a value computed from the item.</summary>
public sealed record RabbitColumn(string Header, string Path, RabbitFormat Format = RabbitFormat.Text, string[]? Needs = null, Func<JsonElement, object?>? Compute = null)
{
    /// <summary>The unit under the header: "/s" for rates.</summary>
    public string Unit => Format switch { RabbitFormat.Rate => "/s", RabbitFormat.Bytes => "bytes", _ => "" };

    /// <summary>The field the server sorts by (paged lists), or null when the column is computed.</summary>
    public string? SortPath => Compute is null ? Path : null;
}

/// <summary>One row: its identity (diffed across refreshes) and its cells.</summary>
public sealed record RabbitRow(string Key, object?[] Values)
{
    /// <summary>The key fields, in the spec's <see cref="RabbitTableSpec.KeyPaths"/> order.</summary>
    public string[] KeyParts => Key.Contains(RabbitTables.Sep) ? Key.Split(RabbitTables.Sep)[..^1] : [Key];
}

/// <summary>
/// A list of the management UI: the endpoint (<see cref="Path"/>, and <see cref="VhostPath"/> for one virtual host), the fields that
/// identify a row, its columns, and whether the server pages it (queues, exchanges, connections, channels). <see cref="Query"/>
/// is added to every read (sample history for a trend column).
/// </summary>
public sealed record RabbitTableSpec(string Title, string Path, string[] KeyPaths, RabbitColumn[] Columns, bool Paged = false, string? VhostPath = null, string? ItemsAt = null,
    string? Query = null)
{
    public string PathFor(string? vhost) => vhost is not null && VhostPath is not null ? string.Format(CultureInfo.InvariantCulture, VhostPath, RabbitApi.E(vhost)) : Path;

    /// <summary>The <c>columns=</c> list: what the columns read, what computed ones need, and the key fields.</summary>
    public IEnumerable<string> RequestColumns => Columns.Where(c => c.Compute is null).Select(c => c.Path)
        .Concat(Columns.SelectMany(c => c.Needs ?? [])).Concat(KeyPaths).Distinct(StringComparer.Ordinal);
}

/// <summary>A trend cell: a count's recent samples, oldest first (equal when the samples are: an unchanged page doesn't repaint).</summary>
public sealed class RabbitTrend(double[] values) : IEquatable<RabbitTrend>
{
    readonly double[] _values = values;
    public IReadOnlyList<double> Values => _values;
    public bool Equals(RabbitTrend? other) => other is not null && _values.AsSpan().SequenceEqual(other._values);
    public override bool Equals(object? obj) => Equals(obj as RabbitTrend);
    public override int GetHashCode() => Values.Count == 0 ? 0 : HashCode.Combine(Values.Count, Values[^1]);
    /// <summary>The samples as text (copy, export).</summary>
    public override string ToString() => string.Join(' ', Values.Select(v => v.ToString(CultureInfo.InvariantCulture)));
}

/// <summary>A chart: a rate or a count with its recent history (oldest first), read from the API's <c>*_details</c> samples.</summary>
public sealed record RabbitSeries(string Name, double Current, double[] History, bool IsRate);

/// <summary>The lists, columns and charts of the management UI, and how API JSON becomes rows (any thread).</summary>
public static class RabbitTables
{
    internal const char Sep = '\u001f';

    static RabbitColumn C(string header, string path, RabbitFormat f = RabbitFormat.Text) => new(header, path, f);

    static RabbitColumn Rate(string header, string stat) => new(header, $"message_stats.{stat}_details.rate", RabbitFormat.Rate);

    static RabbitColumn Flags(params (string Path, string Label)[] flags) => new("Features", flags[0].Path, Needs: [.. flags.Select(f => f.Path), "arguments", "policy"],
        Compute: e =>
        {
            var sb = new StringBuilder(32);
            foreach (var f in flags)
                if (Get(e, f.Path) is { ValueKind: JsonValueKind.True }) sb.Append(sb.Length > 0 ? " " : "").Append(f.Label);
            if (Get(e, "arguments") is { ValueKind: JsonValueKind.Object } args)
                foreach (var a in args.EnumerateObject())
                    if (!a.NameEquals("x-queue-type"))
                    {
                        var name = a.Name;
                        var skip = name.StartsWith("x-", StringComparison.Ordinal) ? 2 : 0;
                        sb.Append(sb.Length > 0 ? " " : "").Append(name, skip, name.Length - skip);
                    }
            return sb.ToString();
        });

    public static readonly RabbitTableSpec Queues = new("Queues and streams", "queues", ["vhost", "name"],
    [
        C("Virtual host", "vhost"), C("Name", "name"), C("Type", "type"),
        Flags(("durable", "D"), ("auto_delete", "AD"), ("exclusive", "Excl")),
        C("Policy", "policy"), C("State", "state"),
        C("Ready", "messages_ready", RabbitFormat.Count), C("Unacked", "messages_unacknowledged", RabbitFormat.Count), C("Total", "messages", RabbitFormat.Count),
        new("Trend", "messages_details.samples", Needs: ["messages_details.samples"], Compute: e => Trend(e, "messages_details.samples")),
        Rate("Incoming", "publish"), Rate("Deliver / get", "deliver_get"), Rate("Ack", "ack"),
        C("Consumers", "consumers", RabbitFormat.Count), C("Memory", "memory", RabbitFormat.Bytes), C("Node", "node"),
    ], Paged: true, VhostPath: "queues/{0}", Query: TrendHistory);

    /// <summary>
    /// The queue list's trend: total messages over the last ten minutes, one sample a minute (the broker keeps minute samples for an
    /// hour), about 600 bytes a queue; the samples come with the page, no second read.
    /// </summary>
    public const string TrendHistory = "lengths_age=600&lengths_incr=60";

    static object Trend(JsonElement e, string path)
    {
        if (Get(e, path) is not { ValueKind: JsonValueKind.Array } samples) return "";
        var n = samples.GetArrayLength();
        var values = new double[n];
        var i = n; // newest first on the wire
        foreach (var s in samples.EnumerateArray()) values[--i] = s.TryGetProperty("sample", out var v) && v.TryGetDouble(out var d) ? d : 0;
        return new RabbitTrend(values);
    }

    public static readonly RabbitTableSpec Exchanges = new("Exchanges", "exchanges", ["vhost", "name"],
    [
        C("Virtual host", "vhost"), C("Name", "name"), C("Type", "type"),
        Flags(("durable", "D"), ("auto_delete", "AD"), ("internal", "I")),
        C("Policy", "policy"), Rate("Rate in", "publish_in"), Rate("Rate out", "publish_out"),
    ], Paged: true, VhostPath: "exchanges/{0}");

    public static readonly RabbitTableSpec Connections = new("Connections", "connections", ["name"],
    [
        C("Virtual host", "vhost"), C("Name", "name"), C("User", "user"), C("State", "state"), C("TLS", "ssl", RabbitFormat.Bool),
        C("Protocol", "protocol"), C("Channels", "channels", RabbitFormat.Count),
        new("Client", "client_properties.product", Needs: ["client_properties.product", "client_properties.version"],
            Compute: e => $"{Get(e, "client_properties.product")?.ToString()} {Get(e, "client_properties.version")?.ToString()}".Trim()),
        new("From client", "recv_oct_details.rate", RabbitFormat.Rate), new("To client", "send_oct_details.rate", RabbitFormat.Rate),
        C("Connected", "connected_at", RabbitFormat.Time), C("Node", "node"),
    ], Paged: true, VhostPath: "vhosts/{0}/connections");

    public static readonly RabbitTableSpec Channels = new("Channels", "channels", ["name"],
    [
        C("Channel", "name"), C("Virtual host", "vhost"), C("User", "user"),
        new("Mode", "confirm", Needs: ["confirm", "transactional"], Compute: e =>
            Get(e, "transactional") is { ValueKind: JsonValueKind.True } ? "T" : Get(e, "confirm") is { ValueKind: JsonValueKind.True } ? "C" : ""),
        C("State", "state"), C("Unconfirmed", "messages_unconfirmed", RabbitFormat.Count), C("Prefetch", "prefetch_count", RabbitFormat.Count),
        C("Unacked", "messages_unacknowledged", RabbitFormat.Count), C("Consumers", "consumer_count", RabbitFormat.Count),
        Rate("Publish", "publish"), Rate("Confirm", "confirm"), Rate("Deliver / get", "deliver_get"), Rate("Ack", "ack"), C("Node", "node"),
    ], Paged: true, VhostPath: "vhosts/{0}/channels");

    public static readonly RabbitTableSpec Consumers = new("Consumers", "consumers", ["channel_details.name", "consumer_tag"],
    [
        C("Consumer tag", "consumer_tag"), C("Channel", "channel_details.name"), C("Queue", "queue.name"), C("Virtual host", "queue.vhost"),
        C("Ack required", "ack_required", RabbitFormat.Bool), C("Exclusive", "exclusive", RabbitFormat.Bool), C("Prefetch", "prefetch_count", RabbitFormat.Count),
        C("Active", "active", RabbitFormat.Bool), C("Activity", "activity_status"), C("Arguments", "arguments", RabbitFormat.Json),
    ], VhostPath: "consumers/{0}");

    public static readonly RabbitTableSpec Bindings = new("Bindings", "bindings", ["vhost", "source", "destination_type", "destination", "properties_key"],
    [
        C("Source", "source"), C("Destination", "destination"), C("Type", "destination_type"), C("Routing key", "routing_key"),
        C("Arguments", "arguments", RabbitFormat.Json), C("Virtual host", "vhost"),
    ], VhostPath: "bindings/{0}");

    public static readonly RabbitTableSpec Nodes = new("Nodes", "nodes", ["name"],
    [
        C("Name", "name"), C("Type", "type"), C("Running", "running", RabbitFormat.Bool),
        Usage("Memory", "mem_used", "mem_limit", bytes: true, alarm: "mem_alarm"), Usage("Disk free", "disk_free", "disk_free_limit", bytes: true, alarm: "disk_free_alarm"),
        Usage("File descriptors", "fd_used", "fd_total"), Usage("Sockets", "sockets_used", "sockets_total"), Usage("Erlang processes", "proc_used", "proc_total"),
        new("Uptime", "uptime", Needs: ["uptime"], Compute: e => Get(e, "uptime") is { ValueKind: JsonValueKind.Number } u ? Uptime(u.GetInt64()) : ""),
        C("Cores", "processors", RabbitFormat.Count), C("Rates mode", "rates_mode"), C("Partitions", "partitions", RabbitFormat.List),
    ]);

    static RabbitColumn Usage(string header, string used, string limit, bool bytes = false, string? alarm = null) =>
        new(header, used, Needs: alarm is null ? [used, limit] : [used, limit, alarm], Compute: e =>
        {
            if (Get(e, used) is not { ValueKind: JsonValueKind.Number } u) return "";
            string F(long v) => bytes ? Size(v) : v.ToString("N0", CultureInfo.CurrentCulture);
            var text = Get(e, limit) is { ValueKind: JsonValueKind.Number } l ? $"{F(u.GetInt64())} / {F(l.GetInt64())}" : F(u.GetInt64());
            return alarm is not null && Get(e, alarm) is { ValueKind: JsonValueKind.True } ? "ALARM " + text : text;
        });

    public static readonly RabbitTableSpec Listeners = new("Ports and listeners", "overview", ["node", "protocol", "port"],
        [C("Protocol", "protocol"), C("Bound to", "ip_address"), C("Port", "port", RabbitFormat.Count), C("Node", "node")], ItemsAt: "listeners");

    public static readonly RabbitTableSpec Contexts = new("Web contexts", "overview", ["node", "description", "port"],
        [C("Context", "description"), C("Path", "path"), C("Port", "port"), C("TLS", "ssl", RabbitFormat.Bool), C("Node", "node")], ItemsAt: "contexts");

    // ---- Admin ----

    public static readonly RabbitTableSpec Users = new("Users", "users", ["name"],
        [C("Name", "name"), C("Tags", "tags", RabbitFormat.List), C("Hashing", "hashing_algorithm"), C("Limits", "limits", RabbitFormat.Json)]);

    public static readonly RabbitTableSpec Vhosts = new("Virtual hosts", "vhosts", ["name"],
    [
        C("Name", "name"), C("Description", "description"), C("Tags", "tags", RabbitFormat.List), C("Default queue type", "default_queue_type"),
        C("Tracing", "tracing", RabbitFormat.Bool), C("Ready", "messages_ready", RabbitFormat.Count), C("Unacked", "messages_unacknowledged", RabbitFormat.Count),
        C("Total", "messages", RabbitFormat.Count), Rate("Publish", "publish"), Rate("Deliver / get", "deliver_get"),
    ]);

    public static readonly RabbitTableSpec Permissions = new("Permissions", "permissions", ["user", "vhost"],
        [C("User", "user"), C("Virtual host", "vhost"), C("Configure", "configure"), C("Write", "write"), C("Read", "read")], VhostPath: "vhosts/{0}/permissions");

    public static readonly RabbitTableSpec TopicPermissions = new("Topic permissions", "topic-permissions", ["user", "vhost", "exchange"],
        [C("User", "user"), C("Virtual host", "vhost"), C("Exchange", "exchange"), C("Write", "write"), C("Read", "read")], VhostPath: "vhosts/{0}/topic-permissions");

    public static readonly RabbitTableSpec Policies = new("Policies", "policies", ["vhost", "name"], PolicyColumns, VhostPath: "policies/{0}");

    public static readonly RabbitTableSpec OperatorPolicies = new("Operator policies", "operator-policies", ["vhost", "name"], PolicyColumns, VhostPath: "operator-policies/{0}");

    static RabbitColumn[] PolicyColumns =>
        [C("Virtual host", "vhost"), C("Name", "name"), C("Pattern", "pattern"), C("Apply to", "apply-to"), C("Definition", "definition", RabbitFormat.Json), C("Priority", "priority", RabbitFormat.Count)];

    public static readonly RabbitTableSpec VhostLimits = new("Virtual host limits", "vhost-limits", ["vhost"], [C("Virtual host", "vhost"), C("Limits", "value", RabbitFormat.Json)]);

    public static readonly RabbitTableSpec UserLimits = new("User limits", "user-limits", ["user"], [C("User", "user"), C("Limits", "value", RabbitFormat.Json)]);

    public static readonly RabbitTableSpec FeatureFlags = new("Feature flags", "feature-flags", ["name"],
        [C("Name", "name"), C("State", "state"), C("Stability", "stability"), C("Description", "desc"), C("Provided by", "provided_by")]);

    public static readonly RabbitTableSpec DeprecatedFeatures = new("Deprecated features", "deprecated-features", ["name"],
        [C("Name", "name"), C("Phase", "deprecation_phase"), C("Description", "desc"), C("Documentation", "doc_url"), C("Provided by", "provided_by")]);

    public static readonly RabbitTableSpec DeprecatedInUse = DeprecatedFeatures with { Title = "Deprecated features in use", Path = "deprecated-features/used" };

    // ---- Plugins ----

    public static readonly RabbitTableSpec Shovels = new("Shovels", "shovels", ["vhost", "name"],
    [
        C("Virtual host", "vhost"), C("Name", "name"), C("Type", "type"), C("State", "state"),
        C("Source", "src_uri"), new("From", "src_queue", Needs: ["src_queue", "src_exchange", "src_exchange_key"], Compute: e => Endpoint(e, "src")),
        C("Destination", "dest_uri"), new("To", "dest_queue", Needs: ["dest_queue", "dest_exchange", "dest_exchange_key"], Compute: e => Endpoint(e, "dest")),
        C("Reason", "reason"), C("Since", "timestamp", RabbitFormat.Time), C("Node", "node"),
    ], VhostPath: "shovels/{0}");

    static string Endpoint(JsonElement e, string side) => Get(e, side + "_queue")?.GetString() is { Length: > 0 } q ? "queue " + q
        : Get(e, side + "_exchange")?.GetString() is { } x ? $"exchange {x}{(Get(e, side + "_exchange_key")?.GetString() is { Length: > 0 } k ? $" ({k})" : "")}" : "";

    public static readonly RabbitTableSpec FederationLinks = new("Federation links", "federation-links", ["vhost", "id", "node"],
    [
        C("Upstream", "upstream"), C("Virtual host", "vhost"), C("Type", "type"),
        new("Federated", "exchange", Needs: ["exchange", "queue"], Compute: e => Get(e, "exchange")?.GetString() ?? Get(e, "queue")?.GetString() ?? ""),
        C("Status", "status"), C("Error", "error"), C("Upstream URI", "uri"), C("Local connection", "local_connection"), C("Since", "timestamp", RabbitFormat.Time), C("Node", "node"),
    ], VhostPath: "federation-links/{0}");

    public static readonly RabbitTableSpec Upstreams = new("Federation upstreams", "parameters/federation-upstream", ["vhost", "name"],
    [
        C("Virtual host", "vhost"), C("Name", "name"), C("URI", "value.uri"), C("Exchange", "value.exchange"), C("Queue", "value.queue"),
        C("Max hops", "value.max-hops", RabbitFormat.Count), C("Expires (ms)", "value.expires", RabbitFormat.Count), C("Ack mode", "value.ack-mode"),
    ], VhostPath: "parameters/federation-upstream/{0}");

    // ---- Reading ----

    /// <summary>A page envelope (<c>items</c>, counts) or a plain array, projected to <paramref name="spec"/>'s columns.</summary>
    public static RabbitRows Read(JsonElement root, RabbitTableSpec spec)
    {
        var items = spec.ItemsAt is { } at ? Get(root, at) ?? default : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var i) ? i : root;
        List<RabbitRow> rows = items.ValueKind == JsonValueKind.Array ? new(items.GetArrayLength()) : [];
        if (items.ValueKind == JsonValueKind.Array)
            foreach (var item in items.EnumerateArray())
            {
                var values = new object?[spec.Columns.Length];
                for (var c = 0; c < values.Length; c++) values[c] = Value(item, spec.Columns[c]);
                rows.Add(new RabbitRow(Key(item, spec.KeyPaths), values));
            }
        int Int(string name, int fallback) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : fallback;
        var total = Int("total_count", rows.Count);
        return new RabbitRows(rows, total, Int("filtered_count", total), Int("page", 1), Math.Max(1, Int("page_count", 1)));
    }

    public static string Key(JsonElement item, string[] paths)
    {
        if (paths.Length == 1) return Get(item, paths[0])?.ToString() ?? "";
        var sb = new StringBuilder();
        foreach (var p in paths) sb.Append(Get(item, p)?.ToString()).Append(Sep);
        return sb.ToString();
    }

    /// <summary>A cell: numbers as long / double, flags as bool, the rest as text; a missing field is empty text (stats may be off).</summary>
    public static object? Value(JsonElement item, RabbitColumn column)
    {
        if (column.Compute is { } compute) return compute(item);
        if (Get(item, column.Path) is not { } v || v.ValueKind == JsonValueKind.Null) return "";
        return column.Format switch
        {
            RabbitFormat.Count when v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) => n,
            RabbitFormat.Rate when v.ValueKind == JsonValueKind.Number => Math.Round(v.GetDouble(), 1),
            RabbitFormat.Bytes when v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var b) => Size(b),
            RabbitFormat.Bool when v.ValueKind is JsonValueKind.True or JsonValueKind.False => v.GetBoolean(),
            RabbitFormat.Time => Time(v),
            RabbitFormat.Json => v.ValueKind == JsonValueKind.Object && !v.EnumerateObject().Any() ? "" : v.GetRawText(),
            RabbitFormat.List when v.ValueKind == JsonValueKind.Array => string.Join(", ", v.EnumerateArray().Select(x => x.ToString())),
            _ => v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText(),
        };
    }

    /// <summary>A dotted path into an object ("message_stats.publish_details.rate"); null when any step is missing.</summary>
    public static JsonElement? Get(JsonElement e, string path)
    {
        var rest = path.AsSpan(); // walked in place: a page of 500 rows reads ~10,000 paths
        while (true)
        {
            var dot = rest.IndexOf('.');
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(dot < 0 ? rest : rest[..dot], out e)) return null;
            if (dot < 0) return e;
            rest = rest[(dot + 1)..];
        }
    }

    /// <summary>Epoch milliseconds or an API time text ("2024-05-01 10:00:00", ISO 8601) as local time.</summary>
    static string Time(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var ms)) return DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var text = v.ToString();
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? t.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : text;
    }

    public static string Size(long n) => n switch
    {
        < 1024 => $"{n} B",
        < 1024 * 1024 => (n / 1024d).ToString("0.0 'KiB'", CultureInfo.CurrentCulture),
        < 1024L * 1024 * 1024 => (n / 1048576d).ToString("0.0 'MiB'", CultureInfo.CurrentCulture),
        _ => (n / 1073741824d).ToString("0.0 'GiB'", CultureInfo.CurrentCulture),
    };

    internal static string Uptime(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h" : t.TotalHours >= 1 ? $"{t.Hours}h {t.Minutes}m" : $"{t.Minutes}m {t.Seconds}s";
    }

    // ---- Charts and facts ----

    /// <summary>Lengths whose samples are values; every other <c>*_details</c> counts up, so its samples are turned into rates.</summary>
    static readonly HashSet<string> Lengths = new(StringComparer.Ordinal) { "messages", "messages_ready", "messages_unacknowledged" };

    /// <summary>
    /// The charts of an object (overview, queue, exchange, connection, channel, node): every <c>*_details</c> with a rate, its samples
    /// (asked for with <see cref="RabbitApi.History"/>) as history, oldest first. Without samples (stats off) a series has an empty history.
    /// </summary>
    public static List<RabbitSeries> Series(JsonElement obj)
    {
        List<RabbitSeries> list = [];
        void Scan(JsonElement e, int depth)
        {
            if (e.ValueKind != JsonValueKind.Object || depth > 1) return;
            foreach (var p in e.EnumerateObject())
            {
                if (p.Name.EndsWith("_details", StringComparison.Ordinal) && p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("rate", out var rate))
                {
                    var name = p.Name[..^"_details".Length];
                    var isLength = Lengths.Contains(name) || name.EndsWith("_used", StringComparison.Ordinal) || name == "disk_free";
                    var current = isLength && e.TryGetProperty(name, out var len) && len.TryGetDouble(out var l) ? l : rate.TryGetDouble(out var r) ? r : 0;
                    if (name != "reductions") list.Add(new RabbitSeries(name, current, History(p.Value, isLength), !isLength)); // reductions: Erlang scheduler work, not messages
                }
                else if (p.Name is "message_stats" or "queue_totals") Scan(p.Value, depth + 1);
            }
        }
        Scan(obj, 0);
        return [.. list.OrderBy(s => Array.IndexOf(Order, s.Name) is var i and >= 0 ? i : Order.Length)];
    }

    static double[] History(JsonElement details, bool isLength)
    {
        if (!details.TryGetProperty("samples", out var samples) || samples.ValueKind != JsonValueKind.Array) return [];
        var points = samples.EnumerateArray()
            .Select(s => (Value: s.TryGetProperty("sample", out var v) && v.TryGetDouble(out var d) ? d : 0, At: s.TryGetProperty("timestamp", out var t) && t.TryGetInt64(out var ts) ? ts : 0))
            .OrderBy(p => p.At).ToArray(); // newest first on the wire
        if (isLength) return [.. points.Select(p => p.Value)];
        var rates = new double[Math.Max(0, points.Length - 1)];
        for (var i = 1; i < points.Length; i++)
        {
            var seconds = (points[i].At - points[i - 1].At) / 1000.0;
            rates[i - 1] = seconds > 0 ? Math.Max(0, (points[i].Value - points[i - 1].Value) / seconds) : 0;
        }
        return rates;
    }

    /// <summary>Chart order: queued messages, then the rates the management UI leads with; the rest after, as the API lists them.</summary>
    static readonly string[] Order =
    [
        "messages", "messages_ready", "messages_unacknowledged", "publish", "publish_in", "publish_out", "deliver_get", "ack", "confirm", "redeliver",
        "get_no_ack", "deliver_no_ack", "return_unroutable", "drop_unroutable", "recv_oct", "send_oct",
    ];

    /// <summary>"deliver_get" → "Deliver / get" for chart titles.</summary>
    public static string Title(string stat) => stat switch
    {
        "publish" => "Publish",
        "publish_in" => "Publish in",
        "publish_out" => "Publish out",
        "deliver_get" => "Deliver / get",
        "deliver_no_ack" => "Deliver (auto ack)",
        "get_no_ack" => "Get (auto ack)",
        "redeliver" => "Redelivered",
        "return_unroutable" => "Unroutable (return)",
        "drop_unroutable" => "Unroutable (drop)",
        "disk_reads" => "Disk reads",
        "disk_writes" => "Disk writes",
        "recv_oct" => "Received bytes",
        "send_oct" => "Sent bytes",
        "recv_cnt" => "Received packets",
        "send_cnt" => "Sent packets",
        "messages" => "Total",
        "messages_ready" => "Ready",
        "messages_unacknowledged" => "Unacked",
        _ => char.ToUpperInvariant(stat[0]) + stat[1..].Replace('_', ' '),
    };

    static readonly HashSet<string> Skipped = new(StringComparer.Ordinal)
    {
        "message_stats", "garbage_collection", "backing_queue_status", "deliveries", "incoming", "publishes", "slave_nodes", "synchronised_slave_nodes",
        "applications", "auth_mechanisms", "exchange_types", "contexts", "listeners", "log_files", "config_files", "metrics_gc_queue_length", "cluster_links",
    };

    /// <summary>The object's own fields as (name, value) lines for a details pane: scalars and one level of nested objects; stats, samples and lists of objects left out.</summary>
    // NOTE: deeper objects show as one line of JSON, and lists of objects (a channel's per-exchange publishes, a node's memory
    // breakdown) are left out; they would need their own tables on the object's page.
    public static List<(string Name, string Value)> Facts(JsonElement obj)
    {
        List<(string, string)> facts = [];
        void Add(string prefix, JsonElement e, int depth)
        {
            foreach (var p in e.EnumerateObject())
            {
                var name = prefix + p.Name;
                if (p.Name.EndsWith("_details", StringComparison.Ordinal) || Skipped.Contains(p.Name) || p.Name == "memory" && p.Value.ValueKind == JsonValueKind.Object) continue;
                switch (p.Value.ValueKind)
                {
                    case JsonValueKind.Object when depth == 0 && p.Value.EnumerateObject().Any():
                        Add(name + ".", p.Value, depth + 1);
                        break;
                    case JsonValueKind.Object:
                        facts.Add((name, p.Value.GetRawText()));
                        break;
                    case JsonValueKind.Array when p.Value.EnumerateArray().All(x => x.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)):
                        facts.Add((name, string.Join(", ", p.Value.EnumerateArray().Select(x => x.ToString()))));
                        break;
                    case JsonValueKind.Array:
                        break;
                    case JsonValueKind.Null:
                        facts.Add((name, ""));
                        break;
                    default:
                        facts.Add((name, p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText()));
                        break;
                }
            }
        }
        if (obj.ValueKind == JsonValueKind.Object) Add("", obj, 0);
        return facts;
    }
}
