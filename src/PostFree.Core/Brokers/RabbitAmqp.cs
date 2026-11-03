using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace PostFree.Core.Brokers;

/// <summary>
/// A message as the management UI shows it: from "Get messages" (the API), a live tail or the firehose (AMQP). The payload is text
/// when it is UTF-8, else base64 (<see cref="IsBase64"/>).
/// </summary>
public sealed record BrokerMessage(DateTime Received, string Event, string Exchange, string RoutingKey, bool Redelivered, string Properties,
    string Payload, bool IsBase64, long Size, long? Remaining = null)
{
    /// <summary>One line of the payload for lists.</summary>
    public string Preview => Payload.Length > 200 ? Payload[..200].ReplaceLineEndings(" ") + "…" : Payload.ReplaceLineEndings(" ");

    public string Time => Received.ToString("HH:mm:ss.fff", CultureInfo.CurrentCulture);

    /// <summary>A message of the API's "get" answer.</summary>
    public static BrokerMessage FromApi(JsonElement m)
    {
        string S(string name) => m.TryGetProperty(name, out var v) ? v.ToString() : "";
        var props = m.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object && p.EnumerateObject().Any() ? p.GetRawText() : "";
        return new BrokerMessage(DateTime.Now, "get", S("exchange"), S("routing_key"), m.TryGetProperty("redelivered", out var r) && r.GetBoolean(), props,
            S("payload"), S("payload_encoding") == "base64", m.TryGetProperty("payload_bytes", out var b) && b.TryGetInt64(out var n) ? n : 0,
            m.TryGetProperty("message_count", out var c) && c.TryGetInt64(out var left) ? left : null);
    }

    /// <summary>A delivered AMQP message; the body is copied (the client reuses its buffer).</summary>
    public static BrokerMessage FromAmqp(string ev, string exchange, string routingKey, bool redelivered, IReadOnlyBasicProperties props, ReadOnlySpan<byte> body)
    {
        var text = IsText(body);
        return new BrokerMessage(DateTime.Now, ev, exchange, routingKey, redelivered, Describe(props),
            text ? Encoding.UTF8.GetString(body) : Convert.ToBase64String(body), !text, body.Length);
    }

    static bool IsText(ReadOnlySpan<byte> body)
    {
        if (!System.Text.Unicode.Utf8.IsValid(body)) return false;
        foreach (var b in body) if (b < 0x20 && b is not ((byte)'\n' or (byte)'\r' or (byte)'\t')) return false;
        return true;
    }

    /// <summary>The set properties as compact JSON (headers' byte strings as text).</summary>
    public static string Describe(IReadOnlyBasicProperties p)
    {
        JsonObject o = [];
        if (p.IsContentTypePresent()) o["content_type"] = p.ContentType;
        if (p.IsContentEncodingPresent()) o["content_encoding"] = p.ContentEncoding;
        if (p.IsDeliveryModePresent()) o["delivery_mode"] = (int)p.DeliveryMode;
        if (p.IsPriorityPresent()) o["priority"] = p.Priority;
        if (p.IsCorrelationIdPresent()) o["correlation_id"] = p.CorrelationId;
        if (p.IsReplyToPresent()) o["reply_to"] = p.ReplyTo;
        if (p.IsExpirationPresent()) o["expiration"] = p.Expiration;
        if (p.IsMessageIdPresent()) o["message_id"] = p.MessageId;
        if (p.IsTimestampPresent()) o["timestamp"] = p.Timestamp.UnixTime;
        if (p.IsTypePresent()) o["type"] = p.Type;
        if (p.IsUserIdPresent()) o["user_id"] = p.UserId;
        if (p.IsAppIdPresent()) o["app_id"] = p.AppId;
        if (p.Headers is { Count: > 0 } headers) o["headers"] = Table(headers);
        return o.Count == 0 ? "" : o.ToJsonString();
    }

    internal static JsonObject Table(IDictionary<string, object?> table)
    {
        JsonObject o = [];
        foreach (var (k, v) in table) o[k] = Node(v);
        return o;
    }

    internal static JsonNode? Node(object? v) => v switch
    {
        null => null,
        byte[] b => Encoding.UTF8.GetString(b),
        string s => s,
        bool b => b,
        int or long or short or byte or sbyte or uint or ushort => JsonValue.Create(Convert.ToInt64(v, CultureInfo.InvariantCulture)),
        double or float or decimal => JsonValue.Create(Convert.ToDouble(v, CultureInfo.InvariantCulture)),
        AmqpTimestamp t => t.UnixTime,
        IDictionary<string, object?> d => Table(d),
        System.Collections.IEnumerable list => new JsonArray([.. list.Cast<object?>().Select(Node)]),
        _ => v.ToString(),
    };
}

/// <summary>
/// AMQP 0-9-1 (RabbitMQ.Client) for what the management API can't do well: publishing with publisher confirms, a live tail that
/// doesn't take messages from anyone (a server-named exclusive queue bound to an exchange, or a stream read from an offset), and the
/// firehose tracer. Every call runs on the pool; the message callback is called on the client's threads.
/// </summary>
public sealed class RabbitAmqp : IAsyncDisposable
{
    readonly IConnection _connection;
    readonly IChannel _channel;
    Func<Task>? _onDispose;

    RabbitAmqp(IConnection connection, IChannel channel) => (_connection, _channel) = (connection, channel);

    /// <summary>Opens a connection to <paramref name="vhost"/> and one channel (with publisher confirms when <paramref name="confirms"/>).</summary>
    public static async Task<RabbitAmqp> OpenAsync(BrokerTarget target, string vhost, CancellationToken ct, bool confirms = false)
    {
        var factory = new ConnectionFactory
        {
            Uri = target.AmqpUrl,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(10),
            AutomaticRecoveryEnabled = false,
        };
        if (target.Username is { Length: > 0 } user) factory.UserName = user;
        if (target.Password is not null) factory.Password = target.Password;
        factory.VirtualHost = vhost;
        if (factory.Ssl.Enabled && RabbitApi.CertificateValidator(target) is { } validate) factory.Ssl.CertificateValidationCallback = validate;
        var connection = await factory.CreateConnectionAsync("PostFree", ct).ConfigureAwait(false);
        try
        {
            var channel = await connection.CreateChannelAsync(new CreateChannelOptions(confirms, confirms), ct).ConfigureAwait(false);
            return new RabbitAmqp(connection, channel);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Publishes one message and waits for the broker's confirm. <paramref name="properties"/> uses the API's names (content_type,
    /// delivery_mode, headers, correlation_id, message_id, expiration, priority, reply_to, type, app_id, user_id). Mandatory: an
    /// unroutable message comes back as an error.
    /// </summary>
    /// <returns>Null when confirmed; otherwise why not ("returned: NO_ROUTE", "nacked").</returns>
    public static async Task<string?> PublishAsync(BrokerTarget target, string vhost, string exchange, string routingKey, byte[] body, JsonObject properties, CancellationToken ct)
    {
        var amqp = await OpenAsync(target, vhost, ct, confirms: true).ConfigureAwait(false);
        await using var _ = amqp.ConfigureAwait(false);
        try
        {
            await amqp._channel.BasicPublishAsync(exchange, routingKey, mandatory: true, Properties(properties), body, ct).ConfigureAwait(false);
            return null;
        }
        catch (PublishReturnException ex) { return $"Returned by the broker: {ex.ReplyText} (no queue is bound for this routing key)."; }
        catch (PublishException) { return "The broker refused the message (nack)."; }
    }

    /// <summary>API-named properties as AMQP properties.</summary>
    public static BasicProperties Properties(JsonObject p)
    {
        string? S(string name) => p[name] is JsonValue v ? v.ToString() : null;
        var props = new BasicProperties
        {
            ContentType = S("content_type"),
            ContentEncoding = S("content_encoding"),
            CorrelationId = S("correlation_id"),
            MessageId = S("message_id"),
            Expiration = S("expiration"),
            ReplyTo = S("reply_to"),
            Type = S("type"),
            AppId = S("app_id"),
            UserId = S("user_id"),
        };
        if (S("delivery_mode") is "2") props.DeliveryMode = DeliveryModes.Persistent;
        else if (S("delivery_mode") is "1") props.DeliveryMode = DeliveryModes.Transient;
        if (byte.TryParse(S("priority"), CultureInfo.InvariantCulture, out var priority)) props.Priority = priority;
        if (p["headers"] is JsonObject headers)
            props.Headers = headers.ToDictionary(h => h.Key, h => h.Value switch
            {
                JsonValue v when v.TryGetValue<long>(out var n) => (object?)n,
                JsonValue v when v.TryGetValue<bool>(out var b) => b,
                JsonValue v => v.ToString(),
                null => null,
                var other => other.ToJsonString(),
            });
        return props;
    }

    /// <summary>
    /// Tails an exchange: a server-named exclusive, auto-delete queue bound with <paramref name="bindingKey"/> ("#" on a topic exchange:
    /// everything). Other consumers keep every message; the queue goes with the connection.
    /// </summary>
    public static async Task<RabbitAmqp> TailExchangeAsync(BrokerTarget target, string vhost, string exchange, string bindingKey, Action<BrokerMessage> onMessage, CancellationToken ct)
    {
        var amqp = await OpenAsync(target, vhost, ct).ConfigureAwait(false);
        try
        {
            var queue = await amqp._channel.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true, arguments: null, cancellationToken: ct).ConfigureAwait(false);
            await amqp._channel.QueueBindAsync(queue.QueueName, exchange, bindingKey, null, cancellationToken: ct).ConfigureAwait(false);
            await amqp.ConsumeAsync(queue.QueueName, autoAck: true, null, "publish", onMessage, ct).ConfigureAwait(false);
            return amqp;
        }
        catch
        {
            await amqp.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Reads a stream from <paramref name="offset"/> ("first", "last", "next") without taking anything from it.</summary>
    public static async Task<RabbitAmqp> TailStreamAsync(BrokerTarget target, string vhost, string stream, string offset, Action<BrokerMessage> onMessage, CancellationToken ct)
    {
        var amqp = await OpenAsync(target, vhost, ct).ConfigureAwait(false);
        try
        {
            await amqp._channel.BasicQosAsync(0, 200, false, ct).ConfigureAwait(false); // streams need a prefetch and acks
            await amqp.ConsumeAsync(stream, autoAck: false, new Dictionary<string, object?> { ["x-stream-offset"] = offset }, "stream", onMessage, ct).ConfigureAwait(false);
            return amqp;
        }
        catch
        {
            await amqp.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The firehose: turns tracing on for <paramref name="vhost"/> (the API), then reads <c>amq.rabbitmq.trace</c> through a
    /// server-named exclusive, auto-delete queue. Every publish and delivery in the virtual host is copied there, which costs the
    /// broker real throughput. Disposing turns tracing off again unless it was already on.
    /// </summary>
    public static async Task<RabbitAmqp> FirehoseAsync(BrokerTarget target, string vhost, Action<BrokerMessage> onMessage, CancellationToken ct)
    {
        var api = new RabbitApi(target); // the session's own: it must outlive the tab's client to turn tracing off
        bool wasOn;
        try
        {
            using var doc = await api.GetAsync($"vhosts/{RabbitApi.E(vhost)}?columns=tracing&disable_stats=true", ct).ConfigureAwait(false);
            wasOn = RabbitTables.Get(doc.RootElement, "tracing") is { ValueKind: JsonValueKind.True };
            if (!wasOn) await api.PutVhostAsync(vhost, ct, tracing: true).ConfigureAwait(false);
        }
        catch
        {
            api.Dispose();
            throw;
        }
        Func<Task> off = async () =>
        {
            using (api)
                if (!wasOn) await api.PutVhostAsync(vhost, CancellationToken.None, tracing: false).ConfigureAwait(false);
        };
        RabbitAmqp? amqp = null;
        try
        {
            amqp = await OpenAsync(target, vhost, ct).ConfigureAwait(false);
            var queue = await amqp._channel.QueueDeclareAsync("", durable: false, exclusive: true, autoDelete: true, arguments: null, cancellationToken: ct).ConfigureAwait(false);
            await amqp._channel.QueueBindAsync(queue.QueueName, "amq.rabbitmq.trace", "#", null, cancellationToken: ct).ConfigureAwait(false);
            await amqp.ConsumeAsync(queue.QueueName, autoAck: true, null, null, onMessage, ct).ConfigureAwait(false);
            amqp._onDispose = off;
            return amqp;
        }
        catch
        {
            if (amqp is not null) await amqp.DisposeAsync().ConfigureAwait(false);
            await off().ConfigureAwait(false);
            throw;
        }
    }

    /// <param name="kind">The event the messages show as; null: the firehose, whose routing key says "publish.&lt;exchange&gt;" or
    /// "deliver.&lt;queue&gt;" and whose headers carry the real exchange, routing key and properties.</param>
    async Task ConsumeAsync(string queue, bool autoAck, IDictionary<string, object?>? arguments, string? kind, Action<BrokerMessage> onMessage, CancellationToken ct)
    {
        var consumer = new AsyncEventingBasicConsumer(_channel);
        var trace = kind is null;
        consumer.ReceivedAsync += async (_, ea) =>
        {
            var (ev, exchange, rk) = (kind ?? (ea.RoutingKey.StartsWith("deliver.", StringComparison.Ordinal) ? "deliver → " + ea.RoutingKey[8..] : "publish"),
                ea.Exchange, ea.RoutingKey);
            if (trace && ea.BasicProperties.Headers is { } h)
            {
                exchange = h.TryGetValue("exchange_name", out var x) && BrokerMessage.Node(x) is { } xn ? xn.ToString() : exchange;
                rk = h.TryGetValue("routing_keys", out var keys) && BrokerMessage.Node(keys) is JsonArray { Count: > 0 } ka ? ka[0]!.ToString() : rk;
            }
            var props = trace && ea.BasicProperties.Headers?.TryGetValue("properties", out var inner) == true && inner is IDictionary<string, object?> table
                ? BrokerMessage.Table(table).ToJsonString() : null;
            var message = BrokerMessage.FromAmqp(ev, exchange, rk, ea.Redelivered, ea.BasicProperties, ea.Body.Span);
            onMessage(props is null ? message : message with { Properties = props });
            if (!autoAck) await _channel.BasicAckAsync(ea.DeliveryTag, false, CancellationToken.None).ConfigureAwait(false);
        };
        await _channel.BasicConsumeAsync(queue, autoAck, "", false, false, arguments, consumer, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _channel.DisposeAsync().ConfigureAwait(false);
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationInterruptedException or AlreadyClosedException or IOException or ObjectDisposedException) { }
        if (_onDispose is { } off)
        {
            _onDispose = null;
            try { await off().ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or RabbitApiException or TaskCanceledException) { } // the broker is gone: nothing to turn off
        }
    }
}
