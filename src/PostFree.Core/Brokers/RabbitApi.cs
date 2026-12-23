using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PostFree.Core.Brokers;

/// <summary>A management API call failed: the HTTP status and the broker's own reason.</summary>
public sealed class RabbitApiException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>A page of a list endpoint (<see cref="RabbitApi.ListAsync"/>): the projected rows and the server's counts.</summary>
public sealed record RabbitRows(IReadOnlyList<RabbitRow> Rows, int Total, int Filtered, int Page, int PageCount);

/// <summary>Server-side paging, filtering and sorting of the list endpoints (queues, exchanges, connections, channels).</summary>
public sealed record RabbitListQuery(string? Filter = null, bool Regex = false, int Page = 1, int PageSize = 100, string? Sort = null, bool Reverse = false);

/// <summary>
/// The RabbitMQ management HTTP API (<c>/api/…</c>): every page of the management UI reads it. One <see cref="HttpClient"/> per broker
/// target, basic authentication, JSON in and out. Lists ask only for the columns they show (<c>columns=</c>) and page on the server;
/// detail reads ask for sample history (<c>lengths_age</c> / <c>msg_rates_age</c>) for the charts. Thread-safe; dispose when the target changes.
/// </summary>
public sealed class RabbitApi : IDisposable
{
    readonly HttpClient _http;

    public RabbitApi(BrokerTarget target)
    {
        Target = target;
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = DecompressionMethods.All,
        };
        if (CertificateValidator(target) is { } validate) handler.SslOptions.RemoteCertificateValidationCallback = validate;
        _http = new HttpClient(handler) { BaseAddress = target.ApiUrl, Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{target.Username}:{target.Password}")));
        // No Accept header: the limits endpoints answer 406 to "Accept: application/json" (they reply without a body).
    }

    public BrokerTarget Target { get; }

    public void Dispose() => _http.Dispose();

    /// <summary>A path segment: virtual hosts ("/"), names with spaces or slashes.</summary>
    public static string E(string segment) => Uri.EscapeDataString(segment);

    /// <summary>TLS: any certificate when the broker says so, else the system's roots plus the broker's CA file (null: the system's only).</summary>
    public static RemoteCertificateValidationCallback? CertificateValidator(BrokerTarget target)
    {
        if (target.TlsSkipVerify) return (_, _, _, _) => true;
        if (target.CaCertificate is not { } path) return null;
        var ca = X509Certificate2.CreateFromPemFile(path);
        return (_, cert, _, errors) =>
        {
            if (errors == SslPolicyErrors.None) return true;
            if (cert is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(ca);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(cert as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(cert.GetRawCertData()));
        };
    }

    // ---- Transport ----

    public async Task<JsonDocument> GetAsync(string path, CancellationToken ct)
    {
        using var response = await _http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, ct).ConfigureAwait(false);
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, default, ct).ConfigureAwait(false);
    }

    /// <summary>PUT / POST / DELETE with an optional JSON body; the response's JSON (null when it has none).</summary>
    public async Task<JsonDocument?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct, string? reason = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        if (reason is { Length: > 0 }) request.Headers.Add("X-Reason", reason);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, ct).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return bytes.Length == 0 ? null : JsonDocument.Parse(bytes);
    }

    public async Task PutAsync(string path, JsonNode body, CancellationToken ct) => (await SendAsync(HttpMethod.Put, path, body, ct).ConfigureAwait(false))?.Dispose();

    public async Task DeleteAsync(string path, CancellationToken ct, string? reason = null) =>
        (await SendAsync(HttpMethod.Delete, path, null, ct, reason).ConfigureAwait(false))?.Dispose();

    static async Task ThrowIfFailedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        string? reason = null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                reason = doc.RootElement.TryGetProperty("reason", out var r) ? r.ToString() : doc.RootElement.TryGetProperty("error", out var e) ? e.ToString() : null;
        }
        catch (JsonException) { reason = text.Length > 200 ? text[..200] : text; }
        var message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Not authorised: check the user name and password (the user needs a management tag).",
            HttpStatusCode.Forbidden => $"Not allowed: {reason ?? "this user's tags or permissions don't allow it"}.",
            HttpStatusCode.NotFound => $"Not found{(reason is { Length: > 0 } ? $": {reason}" : "")}.",
            _ => $"{(int)response.StatusCode} {response.ReasonPhrase}{(reason is { Length: > 0 } ? $": {reason}" : "")}",
        };
        throw new RabbitApiException(response.StatusCode, message);
    }

    // ---- Lists ----

    /// <summary>
    /// One page (paged specs) or all rows of <paramref name="spec"/>'s endpoint, projected to its columns: only those columns are asked
    /// for (pickers, which need names only, also skip statistics: <see cref="NamesAsync"/>). <paramref name="vhost"/> narrows vhost-scoped endpoints.
    /// </summary>
    public async Task<RabbitRows> ListAsync(RabbitTableSpec spec, string? vhost, RabbitListQuery query, CancellationToken ct, string? path = null)
    {
        path ??= spec.PathFor(vhost);
        List<string> args = [];
        if (spec.ItemsAt is null) args.Add("columns=" + E(string.Join(',', spec.RequestColumns)));
        if (spec.Query is { } extra) args.Add(extra);
        if (spec.Paged)
        {
            args.Add($"page={Math.Max(1, query.Page)}&page_size={Math.Clamp(query.PageSize, 1, 500)}");
            if (query.Filter is { Length: > 0 } f) args.Add($"name={E(f)}&use_regex={(query.Regex ? "true" : "false")}");
            if (query.Sort is { Length: > 0 } s) args.Add($"sort={E(s)}&sort_reverse={(query.Reverse ? "true" : "false")}");
        }
        var url = args.Count == 0 ? path : path + (path.Contains('?') ? "&" : "?") + string.Join('&', args);
        using var doc = await GetAsync(url, ct).ConfigureAwait(false);
        return RabbitTables.Read(doc.RootElement, spec);
    }

    // ---- Overview, cluster, plugins ----

    /// <summary>Sample history for charts: the last ten minutes every ten seconds.</summary>
    // NOTE: one fixed range; the management UI also offers the last minute, hour, 8 hours and day. A range picker would pass its own ages and increments here.
    public const string History = "lengths_age=600&lengths_incr=10&msg_rates_age=600&msg_rates_incr=10&data_rates_age=600&data_rates_incr=10";

    public Task<JsonDocument> OverviewAsync(CancellationToken ct) => GetAsync("overview?" + History, ct);

    /// <summary>The management UI's plugin pages: "shovel" and "federation" when their management plugins are enabled.</summary>
    public async Task<HashSet<string>> ExtensionsAsync(CancellationToken ct)
    {
        using var doc = await GetAsync("extensions", ct).ConfigureAwait(false);
        HashSet<string> found = new(StringComparer.OrdinalIgnoreCase);
        foreach (var ext in doc.RootElement.EnumerateArray())
            if (ext.TryGetProperty("javascript", out var js)) // one file name, or a list of them
                foreach (var file in js.ValueKind == JsonValueKind.Array ? [.. js.EnumerateArray()] : new[] { js })
                    if (file.ValueKind == JsonValueKind.String) found.Add(file.GetString()!.Replace(".js", "", StringComparison.OrdinalIgnoreCase));
        return found;
    }

    /// <summary>Who we are signed in as: "guest (administrator)".</summary>
    public async Task<string> WhoAmIAsync(CancellationToken ct)
    {
        using var doc = await GetAsync("whoami", ct).ConfigureAwait(false);
        var r = doc.RootElement;
        var tags = r.TryGetProperty("tags", out var t) ? t.ValueKind == JsonValueKind.Array ? string.Join(", ", t.EnumerateArray()) : t.ToString() : "";
        return $"{r.GetProperty("name").GetString()}{(tags.Length > 0 ? $" ({tags})" : "")}";
    }

    public async Task<IReadOnlyList<string>> VhostNamesAsync(CancellationToken ct)
    {
        using var doc = await GetAsync("vhosts?columns=name&disable_stats=true", ct).ConfigureAwait(false);
        return [.. doc.RootElement.EnumerateArray().Select(v => v.GetProperty("name").GetString()!)];
    }

    /// <summary>Queue or exchange names of a virtual host (pickers), at most 500.</summary>
    public async Task<IReadOnlyList<string>> NamesAsync(string kind, string vhost, CancellationToken ct)
    {
        using var doc = await GetAsync($"{kind}/{E(vhost)}?columns=name&disable_stats=true&page=1&page_size=500", ct).ConfigureAwait(false);
        return [.. doc.RootElement.GetProperty("items").EnumerateArray().Select(v => v.GetProperty("name").GetString()!)];
    }

    /// <summary>A virtual host's routing map (<see cref="RabbitTopology.Build"/>): its exchanges, queues and bindings, read at once.</summary>
    public async Task<RabbitTopology> TopologyAsync(string vhost, bool all, CancellationToken ct)
    {
        var v = E(vhost);
        var exchanges = GetAsync($"exchanges/{v}?columns={E(RabbitTopology.ExchangeColumns)}", ct);
        var queues = GetAsync($"queues/{v}?columns={E(RabbitTopology.QueueColumns)}", ct);
        var bindings = GetAsync($"bindings/{v}?columns={E(RabbitTopology.BindingColumns)}", ct);
        try
        {
            await Task.WhenAll(exchanges, queues, bindings).ConfigureAwait(false);
            return RabbitTopology.Build(exchanges.Result.RootElement, queues.Result.RootElement, bindings.Result.RootElement, all);
        }
        finally
        {
            foreach (var t in new[] { exchanges, queues, bindings }) if (t.IsCompletedSuccessfully) t.Result.Dispose();
        }
    }

    public Task SetClusterNameAsync(string name, CancellationToken ct) => PutAsync("cluster-name", new JsonObject { ["name"] = name }, ct);

    /// <summary>One health check (<c>health/checks/{path}</c>): 200 passes, 503 fails with a reason; null when the broker doesn't have it (older versions).</summary>
    public async Task<RabbitCheck?> CheckAsync(string path, CancellationToken ct)
    {
        using var response = await _http.GetAsync("health/checks/" + path, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return null;
        if (response.StatusCode != HttpStatusCode.ServiceUnavailable) await ThrowIfFailedAsync(response, ct).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        string? reason = null;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            reason = RabbitTables.Get(doc.RootElement, "reason")?.ToString();
        }
        catch (JsonException) { }
        return new(path, response.IsSuccessStatusCode, reason);
    }

    /// <summary>Every check of <see cref="RabbitHealth.Checks"/> at once (they run on the node that answers the API).</summary>
    public async Task<IReadOnlyList<RabbitCheck>> HealthChecksAsync(CancellationToken ct) =>
        [.. (await Task.WhenAll(RabbitHealth.Checks.Select(c => CheckAsync(c.Path, ct))).ConfigureAwait(false)).OfType<RabbitCheck>()];

    /// <summary>What the health panel reads besides the overview and nodes (the checks, the deepest queues, connections by state), at once.</summary>
    public async Task<RabbitHealthReads> HealthReadsAsync(CancellationToken ct)
    {
        var checks = HealthChecksAsync(ct);
        var queues = GetAsync(RabbitHealth.QueuesPath, ct);
        var connections = GetAsync(RabbitHealth.ConnectionsPath, ct);
        try
        {
            await Task.WhenAll(checks, queues, connections).ConfigureAwait(false);
            return new(checks.Result, queues.Result, connections.Result);
        }
        catch
        {
            foreach (var t in new[] { queues, connections }) if (t.IsCompletedSuccessfully) t.Result.Dispose();
            throw;
        }
    }

    // ---- Cluster operations ----

    /// <summary>Spreads quorum queue and stream leaders evenly over the cluster's nodes.</summary>
    public async Task RebalanceQueuesAsync(CancellationToken ct) => (await SendAsync(HttpMethod.Post, "rebalance/queues", null, ct).ConfigureAwait(false))?.Dispose();

    /// <summary>Clears the collected statistics (rates, samples) of every node; counts and objects stay.</summary>
    public Task ResetStatisticsAsync(CancellationToken ct) => DeleteAsync("reset", ct);

    /// <summary>Starts a virtual host again on a node where it stopped (after a crash of its message store, say).</summary>
    public async Task RestartVhostAsync(string vhost, string node, CancellationToken ct) =>
        (await SendAsync(HttpMethod.Post, $"vhosts/{E(vhost)}/start/{E(node)}", null, ct).ConfigureAwait(false))?.Dispose();

    /// <summary>Closes every connection of a user, with a reason sent to the clients.</summary>
    public Task CloseUserConnectionsAsync(string user, string reason, CancellationToken ct) => DeleteAsync($"connections/username/{E(user)}", ct, reason);

    public async Task<IReadOnlyList<string>> NodeNamesAsync(CancellationToken ct)
    {
        using var doc = await GetAsync("nodes?columns=name", ct).ConfigureAwait(false);
        return [.. doc.RootElement.EnumerateArray().Select(v => v.GetProperty("name").GetString()!)];
    }

    /// <summary>Where a node's memory goes.</summary>
    public async Task<RabbitMemory> NodeMemoryAsync(string node, CancellationToken ct)
    {
        using var doc = await GetAsync($"nodes/{E(node)}/memory", ct).ConfigureAwait(false);
        return RabbitCharts.Memory(doc.RootElement);
    }

    /// <summary>
    /// Every row a filter matches (all pages of a paged list, keys only, 500 a page): what a bulk action acts on.
    /// </summary>
    public async Task<RabbitRows> MatchingAsync(RabbitTableSpec spec, string? vhost, string filter, bool regex, CancellationToken ct)
    {
        var keys = spec with { Columns = [], Query = null };
        List<RabbitRow> rows = [];
        RabbitRows page;
        var n = 1;
        do
        {
            page = await ListAsync(keys, vhost, new RabbitListQuery(filter, regex, n++, 500), ct).ConfigureAwait(false);
            rows.AddRange(page.Rows);
        }
        while (page.Page < page.PageCount);
        return page with { Rows = rows };
    }

    // ---- Queues and exchanges ----

    public static string QueuePath(string vhost, string name) => $"queues/{E(vhost)}/{E(name)}";
    public static string ExchangePath(string vhost, string name) => $"exchanges/{E(vhost)}/{E(name.Length == 0 ? "amq.default" : name)}";

    /// <summary>Declares a queue: <paramref name="type"/> classic, quorum or stream (an x-queue-type argument).</summary>
    public Task DeclareQueueAsync(string vhost, string name, string type, bool durable, bool autoDelete, JsonObject? arguments, CancellationToken ct)
    {
        arguments ??= [];
        arguments["x-queue-type"] = type;
        return PutAsync(QueuePath(vhost, name), new JsonObject { ["durable"] = durable, ["auto_delete"] = autoDelete, ["arguments"] = arguments }, ct);
    }

    public Task DeleteQueueAsync(string vhost, string name, CancellationToken ct, bool ifEmpty = false, bool ifUnused = false) =>
        DeleteAsync(QueuePath(vhost, name) + (ifEmpty || ifUnused ? $"?if-empty={(ifEmpty ? "true" : "false")}&if-unused={(ifUnused ? "true" : "false")}" : ""), ct);

    public Task PurgeQueueAsync(string vhost, string name, CancellationToken ct) => DeleteAsync(QueuePath(vhost, name) + "/contents", ct);

    public Task DeclareExchangeAsync(string vhost, string name, string type, bool durable, bool autoDelete, bool @internal, JsonObject? arguments, CancellationToken ct) =>
        PutAsync(ExchangePath(vhost, name), new JsonObject
        {
            ["type"] = type, ["durable"] = durable, ["auto_delete"] = autoDelete, ["internal"] = @internal, ["arguments"] = arguments ?? [],
        }, ct);

    public Task DeleteExchangeAsync(string vhost, string name, CancellationToken ct) => DeleteAsync(ExchangePath(vhost, name), ct);

    /// <summary>Binds <paramref name="destination"/> (a queue when <paramref name="toQueue"/>, else an exchange) to exchange <paramref name="source"/>.</summary>
    public async Task BindAsync(string vhost, string source, string destination, bool toQueue, string routingKey, JsonObject? arguments, CancellationToken ct) =>
        (await SendAsync(HttpMethod.Post, $"bindings/{E(vhost)}/e/{E(source)}/{(toQueue ? "q" : "e")}/{E(destination)}",
            new JsonObject { ["routing_key"] = routingKey, ["arguments"] = arguments ?? [] }, ct).ConfigureAwait(false))?.Dispose();

    /// <summary>Removes a binding; <paramref name="propertiesKey"/> is the binding's <c>properties_key</c>.</summary>
    public Task UnbindAsync(string vhost, string source, string destination, bool toQueue, string propertiesKey, CancellationToken ct) =>
        DeleteAsync($"bindings/{E(vhost)}/e/{E(source)}/{(toQueue ? "q" : "e")}/{E(destination)}/{E(propertiesKey)}", ct);

    /// <summary>"Get messages": <paramref name="ackMode"/> ack_requeue_true (peek), ack_requeue_false, reject_requeue_true or reject_requeue_false.</summary>
    public async Task<IReadOnlyList<BrokerMessage>> GetMessagesAsync(string vhost, string queue, int count, string ackMode, bool base64, int truncate, CancellationToken ct)
    {
        using var doc = await SendAsync(HttpMethod.Post, QueuePath(vhost, queue) + "/get", new JsonObject
        {
            ["count"] = count, ["ackmode"] = ackMode, ["encoding"] = base64 ? "base64" : "auto", ["truncate"] = truncate,
        }, ct).ConfigureAwait(false);
        return doc is null ? [] : [.. doc.RootElement.EnumerateArray().Select(BrokerMessage.FromApi)];
    }

    /// <summary>Publishes through the API (no confirms; AMQP's <see cref="RabbitAmqp.PublishAsync"/> has them). True when it was routed.</summary>
    public async Task<bool> PublishAsync(string vhost, string exchange, string routingKey, string payload, bool base64, JsonObject properties, CancellationToken ct)
    {
        using var doc = await SendAsync(HttpMethod.Post, ExchangePath(vhost, exchange) + "/publish", new JsonObject
        {
            ["properties"] = properties, ["routing_key"] = routingKey, ["payload"] = payload, ["payload_encoding"] = base64 ? "base64" : "string",
        }, ct).ConfigureAwait(false);
        return doc?.RootElement.TryGetProperty("routed", out var routed) == true && routed.GetBoolean();
    }

    /// <summary>
    /// Moves every message of a queue to another queue of the same virtual host: a dynamic shovel that deletes itself once the
    /// messages there at its start have moved (the management UI's "Move messages"; needs the shovel plugin).
    /// </summary>
    public Task MoveMessagesAsync(string vhost, string from, string to, CancellationToken ct)
    {
        var uri = vhost == "/" ? "amqp://" : "amqp:///" + E(vhost);
        return PutAsync($"parameters/shovel/{E(vhost)}/{E("Move from " + from)}", new JsonObject
        {
            ["value"] = new JsonObject
            {
                ["src-protocol"] = "amqp091", ["src-uri"] = uri, ["src-queue"] = from,
                ["dest-protocol"] = "amqp091", ["dest-uri"] = uri, ["dest-queue"] = to,
                ["src-delete-after"] = "queue-length",
            },
        }, ct);
    }

    // ---- Connections ----

    public Task CloseConnectionAsync(string name, string reason, CancellationToken ct) => DeleteAsync($"connections/{E(name)}", ct, reason);

    // ---- Admin ----

    /// <summary>Creates a user or changes one: a null <paramref name="password"/> keeps the current one (its hash is sent back).</summary>
    public async Task PutUserAsync(string name, string? password, string tags, CancellationToken ct)
    {
        var body = new JsonObject { ["tags"] = tags };
        if (password is not null) body["password"] = password;
        else
        {
            using var doc = await GetAsync($"users/{E(name)}", ct).ConfigureAwait(false);
            var user = doc.RootElement;
            // RabbitMQ 4.4+ says only whether there is a password here; the hash is in the definitions. A PUT without it removes the password.
            if (RabbitTables.Get(user, "password_hash") is null && RabbitTables.Get(user, "has_password") is not { ValueKind: JsonValueKind.False })
            {
                using var definitions = await GetAsync("definitions", ct).ConfigureAwait(false);
                CopyHash(definitions.RootElement.GetProperty("users").EnumerateArray().FirstOrDefault(u => u.GetProperty("name").GetString() == name));
                if (body["password_hash"] is null)
                    throw new InvalidOperationException($"The broker doesn't give the current password hash of {name}, so saving would remove the password. Enter a password to save.");
            }
            else CopyHash(user);
        }
        await PutAsync($"users/{E(name)}", body, ct).ConfigureAwait(false);

        void CopyHash(JsonElement user)
        {
            if (RabbitTables.Get(user, "password_hash") is { } hash) body["password_hash"] = hash.GetString();
            if (RabbitTables.Get(user, "hashing_algorithm") is { } alg) body["hashing_algorithm"] = alg.GetString();
        }
    }

    /// <summary>Creates or updates a virtual host, keeping what the call doesn't change (description, tags, default queue type, tracing).</summary>
    public async Task PutVhostAsync(string name, CancellationToken ct, string? description = null, string? tags = null, string? defaultQueueType = null, bool? tracing = null)
    {
        JsonObject body = [];
        try
        {
            using var doc = await GetAsync($"vhosts/{E(name)}?columns=description,tags,default_queue_type,tracing&disable_stats=true", ct).ConfigureAwait(false);
            var r = doc.RootElement; // [] when none of the columns is set
            if (RabbitTables.Get(r, "description") is { ValueKind: JsonValueKind.String } d) body["description"] = d.GetString();
            if (RabbitTables.Get(r, "tags") is { } t) body["tags"] = t.ValueKind == JsonValueKind.Array ? string.Join(',', t.EnumerateArray()) : t.ToString();
            if (RabbitTables.Get(r, "default_queue_type") is { ValueKind: JsonValueKind.String } q) body["default_queue_type"] = q.GetString();
            if (RabbitTables.Get(r, "tracing") is { ValueKind: JsonValueKind.True or JsonValueKind.False } tr) body["tracing"] = tr.GetBoolean();
        }
        catch (RabbitApiException ex) when (ex.Status == HttpStatusCode.NotFound) { } // a new one
        if (description is not null) body["description"] = description;
        if (tags is not null) body["tags"] = tags;
        if (defaultQueueType is { Length: > 0 }) body["default_queue_type"] = defaultQueueType;
        if (tracing is { } on) body["tracing"] = on;
        await PutAsync($"vhosts/{E(name)}", body, ct).ConfigureAwait(false);
    }

    public Task SetPermissionsAsync(string vhost, string user, string configure, string write, string read, CancellationToken ct) =>
        PutAsync($"permissions/{E(vhost)}/{E(user)}", new JsonObject { ["configure"] = configure, ["write"] = write, ["read"] = read }, ct);

    public Task SetTopicPermissionsAsync(string vhost, string user, string exchange, string write, string read, CancellationToken ct) =>
        PutAsync($"topic-permissions/{E(vhost)}/{E(user)}", new JsonObject { ["exchange"] = exchange, ["write"] = write, ["read"] = read }, ct);

    /// <summary>A policy (<paramref name="operatorPolicy"/>: an operator policy, which caps what policies set).</summary>
    public Task PutPolicyAsync(bool operatorPolicy, string vhost, string name, string pattern, string applyTo, int priority, JsonObject definition, CancellationToken ct) =>
        PutAsync($"{(operatorPolicy ? "operator-policies" : "policies")}/{E(vhost)}/{E(name)}", new JsonObject
        {
            ["pattern"] = pattern, ["apply-to"] = applyTo, ["priority"] = priority, ["definition"] = definition,
        }, ct);

    /// <summary>A virtual host limit (max-connections, max-queues) or, with <paramref name="user"/>, a user limit (max-connections, max-channels).</summary>
    public Task SetLimitAsync(bool user, string owner, string limit, long value, CancellationToken ct) =>
        PutAsync($"{(user ? "user-limits" : "vhost-limits")}/{E(owner)}/{E(limit)}", new JsonObject { ["value"] = value }, ct);

    public Task ClearLimitAsync(bool user, string owner, string limit, CancellationToken ct) => DeleteAsync($"{(user ? "user-limits" : "vhost-limits")}/{E(owner)}/{E(limit)}", ct);

    public Task EnableFeatureFlagAsync(string name, CancellationToken ct) => PutAsync($"feature-flags/{E(name)}/enable", new JsonObject(), ct);

    // ---- Definitions ----

    /// <summary>The broker's definitions (users, vhosts, permissions, policies, queues, exchanges, bindings…), or one virtual host's.</summary>
    public async Task<string> ExportDefinitionsAsync(string? vhost, CancellationToken ct)
    {
        using var doc = await GetAsync(vhost is null ? "definitions" : $"definitions/{E(vhost)}", ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(doc.RootElement, Indented);
    }

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Imports definitions: they add to or update what is there; nothing is deleted.</summary>
    public async Task ImportDefinitionsAsync(string? vhost, string json, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, vhost is null ? "definitions" : $"definitions/{E(vhost)}")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, ct).ConfigureAwait(false);
    }

    // ---- Plugins: shovel and federation ----

    /// <summary>A dynamic shovel between queues or exchanges (any broker: the URIs say which).</summary>
    public Task PutShovelAsync(string vhost, string name, JsonObject value, CancellationToken ct) =>
        PutAsync($"parameters/shovel/{E(vhost)}/{E(name)}", new JsonObject { ["value"] = value }, ct);

    public Task DeleteShovelAsync(string vhost, string name, CancellationToken ct) => DeleteAsync($"parameters/shovel/{E(vhost)}/{E(name)}", ct);

    public Task RestartShovelAsync(string vhost, string name, CancellationToken ct) => DeleteAsync($"shovels/vhost/{E(vhost)}/{E(name)}/restart", ct);

    public Task PutUpstreamAsync(string vhost, string name, JsonObject value, CancellationToken ct) =>
        PutAsync($"parameters/federation-upstream/{E(vhost)}/{E(name)}", new JsonObject { ["value"] = value }, ct);

    public Task DeleteUpstreamAsync(string vhost, string name, CancellationToken ct) => DeleteAsync($"parameters/federation-upstream/{E(vhost)}/{E(name)}", ct);
}
